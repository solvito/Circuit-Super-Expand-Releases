"""Persistent PC-hosted private-room controller, separate from the main game.

The frontend explicitly retrieves the shareable invitation; snapshots and local
status records contain no invitation/admission secrets. Importing this module
starts no processes, listeners, router changes or UI.
"""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack, nullcontext
import copy
import ipaddress
import math
from pathlib import Path
import re
import secrets
import threading
import time
import uuid

import private_host_cpu
import private_host_network
import private_invites
import private_room_codes
import public_lobbies
import standalone_game as game
import standalone_tracks as tracks
import steam_room_transport as steam


def player_instance(root, slot=1):
    """Persist a distinct native identity for each explicitly selected PC player."""
    if type(slot) is not int or slot not in (1,2):
        raise ValueError('Local private player slot must be 1 or 2.')
    root = game.ordinary(root)
    path = game.owned(root, game.base(root) / ('private-player.json' if slot == 1 else 'private-player-2.json'))
    with game.lock(root, path.with_suffix('.lock')):
        if path.exists():
            value = game.read(path)
            instance = value.get('instanceId')
            if value.get('schemaVersion') != 1 or not isinstance(instance, str) or not re.fullmatch(r'live-player-[0-9a-f]{16}', instance):
                raise ValueError('Private player identity is invalid; its existing profile was preserved.')
            return instance
        instance = 'live-player-' + secrets.token_hex(8)
        game.write(path, {'schemaVersion': 1, 'instanceId': instance})
        return instance


def _package(root, package, invitation=None):
    if package is None:
        if invitation is None:
            raise ValueError('Choose an exported circuit to host.')
        candidates = [root / 'build/tracks' / invitation['trackId'],
                      game.base(root) / 'game' / game.TRACKS / invitation['trackId']]
    else:
        candidates = [Path(package)]
    for candidate in candidates:
        try:
            source, manifest, _ = tracks.capture_export(root, candidate)
        except (OSError, ValueError):
            if package is not None:
                raise
            continue
        if invitation and (manifest['trackId'] != invitation['trackId'] or manifest['contentSha256'] != invitation['trackContentSha256']):
            if package is not None:
                raise ValueError('Selected circuit does not match this room invitation.')
            continue
        return source, manifest
    raise ValueError('The room circuit is not available locally with the matching content. Import or export that circuit first.')


def multiplayer_package(root, package):
    source,manifest,payloads=tracks.capture_export(root,package)
    if manifest['trackId'] in tracks.RETIRED_CIRCUITS:
        raise ValueError('This retired Starter Oval test circuit is unavailable for Online.')
    data=__import__('json').loads(payloads['track.json'])
    if not isinstance(data.get('spawns'),list) or len(data['spawns'])<2:
        raise ValueError('This circuit needs at least two grid positions for a private race. Choose Monza or another multiplayer circuit.')
    return source,manifest


def _installed_package_matches(receipt, manifest, payloads):
    track_id = manifest['trackId']
    prefix = game.TRACKS + track_id + '/'
    return (receipt.get('tracks', {}).get(track_id, {}).get('contentSha256') == manifest['contentSha256']
            and all(receipt['files'].get(prefix + name, {}).get('sha256') == game.bytes_digest(data)
                    for name, data in payloads.items()))


class PrivateRoomController:
    """One owned Host/Join session. Startup and shutdown are asynchronous."""
    def __init__(self, root=game.ROOT, *, player_slot=1, attached_client=None,native_setup=False,
                 steam_join_scope=None, handoff_probe=False):
        if type(player_slot) is not int or player_slot not in (1,2):
            raise ValueError('Local private player slot must be 1 or 2.')
        self.root = game.ordinary(root)
        if type(native_setup) is not bool:raise ValueError('Native tournament setup must be boolean.')
        self._native_setup=native_setup
        self._handoff_probe=handoff_probe is True and native_setup and attached_client is None
        self._track_catalogue=None
        # Check the live owner here; full byte verification runs in the worker
        # so reopening Host/Join cannot block the five-second menu HTTP request.
        self._attached = None if attached_client is None else game.validate_attached_client(self.root,attached_client,verify_bytes=False)
        self._attachment_available = False
        self._attachment_stopped = threading.Event()
        self._player_slot = player_slot
        self._mutex = threading.RLock()
        self._close = threading.Event()
        self._wake = threading.Event()
        self._thread = None
        self._session = None
        self._server = None
        self._player = None
        self._public_invitation = None
        self._secrets = []
        self._server_config = None
        self._steam_broker = None
        self._steam_join_scope = steam_join_scope
        self._steam_invite_request = None
        self._start_pending = False
        self._snapshot = {'state': 'idle', 'role': None, 'players': [], 'error': None, 'canStartRace': False,
                          'networkPlan': None, 'track': None, 'sessionDirectory': None, 'instances': [],
                          'statuses': {}, 'invitationAvailable': False, 'attachmentAvailable':False,'nativeSetup':self._native_setup}

    def _set(self, **values):
        with self._mutex:
            self._snapshot.update(values)

    def snapshot(self):
        with self._mutex:
            return copy.deepcopy(self._snapshot)

    def _redact(self, error):
        text = str(error)
        for secret in self._secrets:
            text = text.replace(secret, '[private credential]')
        return text

    def host(self, package, *, display_name='Private Driver', bind_address='0.0.0.0', bind_port=39777,
             advertised_address=None, advertised_port=None, network_mode='automatic', live_test=False,catalogue=None,
             visibility='private'):
        name = game.display_name(display_name)
        if visibility not in ('private', 'public'):
            raise ValueError('Choose Private or Public.')
        if visibility == 'public':
            if not self._attached or not self._native_setup or live_test or network_mode not in ('lan', 'steam'):
                raise ValueError('Host public rooms from Online using Local LAN or Steam.')
            if not name.isprintable():
                raise ValueError('Choose a printable driver name before hosting a public room.')
            if network_mode == 'lan':
                import lan_lobby_discovery as lan
                if bind_port == lan.PORT:
                    raise ValueError(f'UDP {lan.PORT} is reserved for LAN discovery. Choose a different game port.')
                if advertised_address not in lan.local_addresses():
                    raise ValueError('Choose an active LAN address on this PC for public hosting.')
        if type(live_test) is not bool:
            raise ValueError('Live-test selection must be boolean.')
        source, manifest = multiplayer_package(self.root, package)
        if self._native_setup and live_test and not self._handoff_probe:raise ValueError('Native tournament settings are an interactive capability.')
        if catalogue is not None and not self._native_setup:raise ValueError('A room catalogue requires native tournament setup.')
        room_packages=[]
        if self._native_setup:
            if catalogue is None:catalogue=[source]
            if not isinstance(catalogue,list) or not 1<=len(catalogue)<=private_room_codes.MAX_CATALOGUE_TRACKS:
                raise ValueError(f'Choose 1–{private_room_codes.MAX_CATALOGUE_TRACKS} installed tournament circuits.')
            for candidate in catalogue:
                path,item=multiplayer_package(self.root,candidate);room_packages.append((path,item))
            authorized=private_room_codes.canonical_catalogue([{'trackId':item['trackId'],'contentSha256':item['contentSha256']} for _,item in room_packages])
            if {'trackId':manifest['trackId'],'contentSha256':manifest['contentSha256']} not in authorized:
                raise ValueError('The room anchor must be in the tournament catalogue.')
        if self._attached and live_test:
            raise ValueError('An interactive attached client cannot run an automated live test.')
        if network_mode == 'steam':
            if not self._attached or not self._native_setup or live_test or not steam.enabled():
                raise ValueError('Start Circuit Superstars with Steam Play and load Expand to host a Steam room.')
            plan = private_host_network.plan('127.0.0.1', bind_port, '127.0.0.1', bind_port, mode='lab')
            plan['mode'] = 'steam'
        elif network_mode == 'automatic':
            if live_test or bind_address != '0.0.0.0' or advertised_address is not None or advertised_port is not None:
                raise ValueError('Automatic hosting chooses its advertised endpoint and requires an IPv4 wildcard listener.')
            if type(bind_port) is not int or not 1024 <= bind_port <= 65535:
                raise ValueError('UDP port must be from 1024 through 65535.')
            plan = None
        else:
            plan = private_host_network.plan(bind_address, bind_port, advertised_address, advertised_port, mode=network_mode)
            if bind_address not in ('0.0.0.0', '127.0.0.1', '::', '::1'):
                raise ValueError('Private hosting requires a wildcard or loopback listener for its local player.')
            game.live_address(plan['bind']['address'], server=True, test=live_test)
            game.live_address(plan['advertised']['address'], test=live_test)
            if live_test and network_mode != 'lab':
                raise ValueError('Automated live tests must use loopback lab mode.')
        return self._begin('host', source, manifest, name, live_test, plan=plan, visibility=visibility,
                           automatic=network_mode == 'automatic',
                           steam_host=network_mode == 'steam', bind_port=bind_port, room_packages=room_packages)

    def join(self, invitation, package=None, *, display_name='Private Driver', live_test=False, expected_listing=None):
        name = game.display_name(display_name)
        if type(live_test) is not bool:
            raise ValueError('Live-test selection must be boolean.')
        decoded = private_room_codes.decode(invitation)
        if expected_listing is not None:
            self._check_selection(expected_listing, decoded)
        source, manifest, room_packages = self._join_packages(decoded, package, live_test)
        return self._begin('join', source, manifest, name, live_test, invitation=invitation, decoded=decoded,
                           room_packages=room_packages, expected_listing=expected_listing)

    @staticmethod
    def _check_selection(listing, decoded):
        public_lobbies.validate_listing(listing)
        if (listing['roomId'] != decoded['roomId'] or listing['fingerprint'] != decoded['contentFingerprint']
                or not decoded.get('nativeSetup')):
            raise ValueError('The host changed rooms. Refresh the public room list.')

    def join_steam(self, invitation, *, display_name='Private Driver', expected_listing=None, seats=1):
        if not self._attached or not self._native_setup or not steam.enabled():
            raise ValueError('Start Circuit Superstars with Steam Play and load Expand to join a Steam room.')
        if not isinstance(invitation, str) or not invitation.startswith(steam.PREFIX):
            raise ValueError('Invalid Expand Steam room code.')
        lobby = steam.lobby_id(invitation[len(steam.PREFIX):])
        self._begin('join', None, None, game.display_name(display_name), False,
                    steam_lobby=lobby, invitation=invitation, plan={'mode': 'steam'},
                    expected_listing=expected_listing, seats=seats)

    def _join_packages(self, decoded, package, live_test):
        if bool(decoded.get('nativeSetup',False))!=self._native_setup:
            raise ValueError('The room uses a different private setup protocol. Use matching game builds.')
        game.live_address(decoded['address'], test=live_test)
        source, manifest = _package(self.root, package, decoded)
        multiplayer_package(self.root,source)
        room_packages=[]
        if self._native_setup:
            for item in decoded['trackCatalogue']:
                if item['trackId']==manifest['trackId']:candidate=source
                elif self._attached:candidate=game.base(self.root,self._attached['instanceId'])/'game'/game.TRACKS/item['trackId']
                else:
                    candidate=self.root/'build/tracks'/item['trackId']
                    if not candidate.exists():candidate=game.base(self.root)/'game'/game.TRACKS/item['trackId']
                path,metadata=multiplayer_package(self.root,candidate)
                if metadata['trackId']!=item['trackId'] or metadata['contentSha256']!=item['contentSha256']:
                    raise ValueError('An installed tournament circuit differs from the host. Install the matching room catalogue first.')
                room_packages.append((path,metadata))
        return source, manifest, room_packages

    def _begin(self, role, package, manifest, name, live_test, **options):
        with self._mutex:
            if self._snapshot['state'] != 'idle':
                raise ValueError('This controller already owns a session; create a new controller after closing it.')
            visibility = 'public' if options.get('expected_listing') else options.get('visibility')
            self._snapshot.update(state='preparing', role=role, networkPlan=options.get('plan'),
                                  visibility=visibility, listed=False)
            if manifest is not None:
                self._set_track(manifest)
            if role == 'join':
                self._secrets.append(options['invitation'])
                if 'decoded' in options:
                    self._secrets.extend([options['decoded']['invitation'], options['decoded']['signingKey']])
            self._thread = threading.Thread(target=self._run, args=(role, package, manifest, name, live_test, options),
                                            name='CSE private room supervisor', daemon=False)
            self._thread.start()
        return self

    def _set_track(self, manifest):
        self._track = manifest
        self._set(track={'trackId': manifest['trackId'], 'displayName': manifest['displayName'],
                         'contentSha256': manifest['contentSha256']})

    def _steam_transport(self, role, **options):
        directory = game.owned(self.root, game.base(self.root, self._attached['instanceId']) / 'game')
        return steam.SteamRoomTransport(self.root, directory, self._session, role, **options)

    def invitation_for_display(self):
        with self._mutex:
            if not self._snapshot['invitationAvailable'] or not self._public_invitation:
                raise ValueError('The hosted room is not ready to share.')
            return self._public_invitation

    def steam_friends(self):
        with self._mutex:
            if self._steam_broker is None or self._close.is_set():
                raise ValueError('Host an Expand Steam room before inviting friends.')
            broker = self._steam_broker
        friends = broker.friends(uuid.uuid4().hex, self._close)
        if not isinstance(friends, list):
            return []
        return [item for item in friends[:40] if isinstance(item, dict)
                and isinstance(item.get('name'), str) and isinstance(item.get('steamId'), str)]

    def invite_steam_friend(self, account):
        with self._mutex:
            if self._steam_broker is None or self._close.is_set():
                raise ValueError('Host an Expand Steam room before inviting friends.')
            request_id = uuid.uuid4().hex
            self._set(steamInviteResult=None)
            self._steam_broker.invite(account, request_id)
            self._steam_invite_request = request_id

    def attachment_for_display(self):
        with self._mutex:
            if self._attached is None or not self._attachment_available or self._close.is_set():
                raise ValueError('The private room is not ready for the existing game client.')
            result={'schemaVersion':1,**self._attached,'sessionDirectory':str(self._session),
                    'trackId':self._track['trackId'],'trackContentSha256':self._track['contentSha256'],
                    'contentFingerprint':self._fingerprint,'roomId':self._room['roomId']}
            if self._native_setup:
                result.update(nativeSetup=True,trackCatalogue=self._track_catalogue,role=self._snapshot['role'])
                if self._snapshot['role']=='host':result['ownerProofKey']=self._owner_token
            return result

    def start_race(self):
        with self._mutex:
            if self._snapshot['role'] != 'host' or not self._snapshot['canStartRace'] or self._close.is_set():
                raise ValueError('Only the host can start when both players are ready in the room.')
            status = self._status(self._server, 'server')
            if not self._can_start(status):
                raise ValueError('The native server is not ready to start this race.')
            self._signal(self._server, 'start-race')
            self._start_pending = True
            self._snapshot.update(canStartRace=False, state='racing')
        self._wake.set()

    def close(self):
        with self._mutex:
            if self._snapshot['state'] == 'idle':
                self._snapshot['state'] = 'closed'
            elif self._snapshot['state'] not in ('closed', 'failed'):
                self._snapshot.update(state='closing', canStartRace=False, invitationAvailable=False)
        self._close.set()
        self._wake.set()

    def wait_closed(self, timeout=20):
        if type(timeout) not in (int, float) or not math.isfinite(timeout) or not 0 <= timeout <= 30:
            raise ValueError('Shutdown wait must be between 0 and 30 seconds.')
        thread = self._thread
        if thread is not None:
            thread.join(timeout)
        return thread is None or not thread.is_alive()

    def _signal(self, instance, command):
        path = game.owned(self.root, self._session / (instance + '-' + command))
        if command == 'start-race' and path.exists():
            raise ValueError('A race start is already pending.')
        # Publish only after closing the writer. The native server consumes
        # start-race by deleting it and must never race an open text writer.
        game.write(path, {'command':command})

    def _status(self, instance, role):
        path = self._session / (instance + '-status.json')
        if not path.exists():
            return None
        value = game.read(path)
        players = value.get('players')
        if (value.get('instanceId') != instance or value.get('role') != role or value.get('roomId') != self._room['roomId']
                or value.get('trackId') != self._track['trackId'] or value.get('trackContentSha256') != self._track['contentSha256']
                or type(value.get('pid')) is not int or value['pid'] <= 0 or not isinstance(players, list)
                or any(not isinstance(player, str) or not re.fullmatch(r'[0-9a-f]{32}', player) for player in players)):
            raise ValueError('Private runtime status does not match its owned session.')
        if self._attached and instance==self._player and value['pid']!=self._attached['pid']:
            raise ValueError('Private runtime status came from a different attached process.')
        try:
            if time.time() - path.stat().st_mtime > 5:
                return None
        except (FileNotFoundError, PermissionError):
            # A concurrent status replacement can race this freshness-only
            # stat even after a complete validated read. Poll again next tick.
            return None
        safe = {key: value.get(key) for key in ('status', 'phase', 'instanceId', 'role', 'players', 'playerCount',
                    'acceptedCount', 'acceptedDriverCount', 'readyPlayerCount', 'state', 'stateValid', 'transitioning', 'stage',
                    'canStartRace', 'completedRaces', 'completionState', 'serverActive', 'clientActive','startRequest','reason','roomEvent')}
        waiting = value.get('waitingDrivers', 0)
        if type(waiting) is not int or not 0 <= waiting <= public_lobbies.CAPACITY:
            raise ValueError('Invalid number of waiting room drivers.')
        safe['waitingDrivers'] = waiting
        return safe

    def _can_start(self,status):
        if not status:
            return False
        players = status.get('players')
        accepted = status.get('acceptedCount')
        accepted_drivers = status.get('acceptedDriverCount')
        if accepted_drivers is None:
            accepted_drivers = accepted  # Single-driver receipts from existing diagnostic builds.
        return (status.get('status') == 'running' and status.get('phase') == 'room'
                and status.get('waitingDrivers', 0) == 0
                and status.get('canStartRace') is True and status.get('stateValid') is True
                and status.get('transitioning') is False and status.get('serverActive') is True
                and type(status.get('playerCount')) is int and (1<=status['playerCount']<=12 if self._native_setup else status['playerCount']==2)
                and type(accepted) is int and type(accepted_drivers) is int and accepted_drivers == status['playerCount']
                and (1 <= accepted <= accepted_drivers <= 4 * accepted if self._native_setup else accepted == accepted_drivers)
                and isinstance(players, list) and len(players) == status['playerCount']
                and all(isinstance(player, str) and re.fullmatch(r'[0-9a-f]{32}', player) and int(player, 16) != 0 for player in players)
                and len(set(players)) == len(players))

    def _ready(self):
        path = self._session / (self._server + '-ready.json')
        if not path.exists():
            return False
        ready = game.read(path)
        if (ready.get('instanceId') != self._server or ready.get('role') != 'server'
                or type(ready.get('pid')) is not int or ready['pid'] <= 0
                or ready.get('roomId') != self._room['roomId']
                or ready.get('contentFingerprint') != self._fingerprint
                or ready.get('trackId') != self._track['trackId'] or ready.get('trackContentSha256') != self._track['contentSha256']
                or ready.get('address') != self._server_config['address'] or ready.get('port') != self._server_config['port']
                or ready.get('serverActive') is not True or ready.get('networkClientActive') is not False):
            raise ValueError('Private server did not prove its configured listening endpoint.')
        return True

    def _client_ready(self):
        path = self._session / (self._player + '-ready.json')
        if not path.exists():
            return False
        ready = game.read(path)
        if (ready.get('instanceId') != self._player or ready.get('role') != 'client' or ready.get('connected') is not True
                or type(ready.get('pid')) is not int or ready['pid'] <= 0
                or ready.get('roomId') != self._room['roomId'] or ready.get('contentFingerprint') != self._fingerprint
                or ready.get('trackId') != self._track['trackId'] or ready.get('trackContentSha256') != self._track['contentSha256']):
            raise ValueError('Private client readiness does not match its session.')
        return True

    def _prepare_catalogue(self, instance, room_packages):
        # Compare both files. Validate and archive changed packages together,
        # including a first host where the server may need the whole catalogue.
        pinned = {'attached_client': self._attached} if self._attached else {}
        game.prepare(self.root, instance=instance, **pinned)
        changed = []
        with game.lock(self.root, game.base(self.root, instance) / 'installation.lock'):
            existing = game.verify_install(self.root, instance=instance)
            for index, (candidate, metadata) in enumerate(room_packages, 1):
                if self._close.is_set():
                    return None
                self._set(preparationDetail=f"Checking circuit {index} / {len(room_packages)}: {metadata['displayName']}")
                source, captured, payloads = tracks.capture_export(self.root, candidate)
                if captured['trackId'] != metadata['trackId'] or captured['contentSha256'] != metadata['contentSha256']:
                    raise ValueError('A tournament export changed during preparation. Export again before hosting.')
                if not _installed_package_matches(existing, captured, payloads):
                    changed.append((source, captured, payloads))
        if not changed:
            return existing
        if self._close.is_set():
            return None
        self._set(preparationDetail=('Updating ' + changed[0][1]['displayName'] if len(changed) == 1
                                     else f'Updating {len(changed)} circuits'))
        installed = tracks.deploy_room_batch(self.root, changed, instance=instance, **pinned)
        for _, metadata, payloads in changed:
            if not _installed_package_matches(installed, metadata, payloads):
                raise ValueError('The installed circuit does not match the prepared export.')
        return installed

    def _run(self, role, package, manifest, name, live_test, options):
        placement = None
        mapping = None
        steam_transport = None
        lan_advertiser = None
        public_host = role == 'host' and options.get('visibility') == 'public'
        host_listing = None
        previous_listing = None
        selected = options.get('expected_listing')
        steam_admission = None
        steam_guest_port = None
        pool = None
        preparation=ExitStack()
        futures, cancellations, results = {}, {}, {}
        private_configs = []
        failure = None
        session_id=uuid.uuid4().hex
        startup_started=time.monotonic()
        startup_timings={}
        def timed(stage,since):
            startup_timings[stage]=round((time.monotonic()-since)*1000,1)
            self._set(startupTimingsMs=dict(startup_timings))
        try:
            room_packages = options.get('room_packages') or [(package, manifest)]
            if options.get('steam_lobby'):
                self._set(preparationDetail='Joining the Expand Steam lobby')
                game.validate_attached_client(self.root, self._attached)
                self._session = game.owned(self.root, game.base(self.root) / 'labs' / session_id)
                self._session.mkdir(parents=True)
                settings = {}
                if selected is not None:
                    settings['expected_listing'] = selected
                    if options['seats'] > 1:
                        settings['seats'] = options['seats']
                def retrying():
                    self._set(preparationDetail='Reconnecting to the Steam host (attempt 2 of 2)',
                              steamJoinRetried=True)

                with self._steam_join_scope(self._close) if self._steam_join_scope else nullcontext():
                    if self._close.is_set():
                        return
                    steam_transport = self._steam_transport('join', lobby=options['steam_lobby'], **settings)
                    relay = steam_transport.wait_ready(self._close, on_retry=retrying)
                if relay is None:
                    return
                steam_admission = relay['joinData']
                self._secrets.append(steam_admission)
                decoded = private_room_codes.decode(steam_admission)
                if (decoded['contentFingerprint'] != relay['fingerprint']
                        or decoded['address'] != '127.0.0.1'):
                    raise ValueError('Steam room admission did not match the lobby.')
                if selected is not None:
                    self._check_selection(selected, decoded)
                self._secrets.extend([decoded['invitation'], decoded['signingKey']])
                options['decoded'] = decoded
                steam_guest_port = relay['listenPort']
                candidate = game.owned(self.root, game.base(self.root, self._attached['instanceId']) /
                                       'game' / game.TRACKS / decoded['trackId'])
                package, manifest, room_packages = self._join_packages(decoded, candidate, False)
                self._set_track(manifest)
            if self._native_setup:
                self._track_catalogue = private_room_codes.canonical_catalogue([
                    {'trackId': item['trackId'], 'contentSha256': item['contentSha256']} for _, item in room_packages])
                self._set(trackCatalogue=self._track_catalogue)
            # Discover reachability before expensive installation preparation.
            # An unusable CGNAT/no-IPv6 route must fail promptly, and every
            # successfully owned mapping is still released by the finally block.
            if role=='host' and options['automatic']:
                import private_auto_network
                self._set(preparationDetail='Checking Internet and router access')
                mapping=private_auto_network.open_mapping(options['bind_port'],session_id,allow_ipv6=True)
                bind_address='::' if ipaddress.ip_address(mapping.public_address).version==6 else '0.0.0.0'
                options['plan']=private_host_network.plan(bind_address,options['bind_port'],mapping.public_address,
                                                          mapping.external_port,mode='internet')
                network_status=mapping.status()
                self._set(automaticNetwork=network_status,networkPlan=options['plan'])
                if network_status.get('endpoint_verified') is not True:
                    raise ValueError('Automatic hosting could not verify its selected endpoint.')
            timed('networkRoute',startup_started)
            preparation_started=time.monotonic()
            preparation.enter_context(game.verification_batch())
            self._server = 'live-test-server' if live_test else 'live-server'
            self._player = self._attached['instanceId'] if self._attached else ('live-test-client-1' if role == 'host' else 'live-test-client-2') if live_test else player_instance(self.root,self._player_slot)
            instances = [self._server, self._player] if role == 'host' else [self._player]
            self._set(instances=instances)
            receipts = {}
            for instance in instances:
                if self._close.is_set():
                    return
                self._set(preparationDetail='Checking '+('your running game' if self._attached and instance==self._player else 'the private server')+' files')
                if self._attached and instance==self._player:
                    _, receipts[instance] = game.attached_installation(self.root, self._attached)
                    for _,metadata in room_packages:
                        installed=receipts[instance].get('tracks',{}).get(metadata['trackId'],{})
                        if installed.get('contentSha256')!=metadata['contentSha256']:
                            raise ValueError('The running game does not have this circuit revision installed. Close and prepare the game first.')
                else:
                    receipts[instance] = self._prepare_catalogue(instance, room_packages)
                    if self._close.is_set():
                        return
            fingerprints = {(game.content_fingerprint(receipt,track_ids=[item['trackId'] for item in self._track_catalogue],root=self.root) if self._native_setup
                             else game.content_fingerprint(receipt, track_id=manifest['trackId'],root=self.root)) for receipt in receipts.values()}
            if len(fingerprints) != 1:
                raise ValueError('The private copies have different installed content or runtime builds.')
            self._fingerprint = fingerprints.pop()
            version = game.online_version(self.root, receipts[self._player])
            self._set(version=version)
            if selected is not None and selected['version'] != version:
                raise ValueError('The listed Expand version does not match this installation.')
            if role == 'join' and self._fingerprint != options['decoded']['contentFingerprint']:
                raise ValueError('Installed circuits or runtime build differ from this room. Match the Expand version, handling and circuits.')
            timed('installationPreparation',preparation_started)
            if self._close.is_set():
                return
            if self._session is None:
                self._session = game.owned(self.root, game.base(self.root) / 'labs' / session_id)
                self._session.mkdir(parents=True)
            self._set(sessionDirectory=str(self._session))
            if role == 'host':
                plan = options['plan']
                self._set(networkPlan=plan)
                if not live_test and plan['mode'] not in ('lab', 'steam'):
                    import private_host_firewall
                    self._set(state='firewall')
                    firewall_started=time.monotonic()
                    if public_host:
                        private_host_firewall.ensure(self.root, self._server, plan['bind']['port'], discovery=True)
                    else:
                        private_host_firewall.ensure(self.root, self._server, plan['bind']['port'])
                    timed('windowsFirewall',firewall_started)
                    if self._close.is_set():
                        return
                inner = private_invites.create(plan['advertised']['address'], plan['advertised']['port'])
                self._room = private_invites.decode(inner)
                if public_host:
                    host_listing = public_lobbies.HostListing(name, version, self._room['roomId'], self._fingerprint)
                self._public_invitation = (private_room_codes.encode_catalogue(inner,manifest['trackId'],manifest['contentSha256'],self._fingerprint,self._track_catalogue)
                                           if self._native_setup else private_room_codes.encode(inner, manifest['trackId'], manifest['contentSha256'], self._fingerprint))
                self._owner_token = secrets.token_hex(32)  # Native setup owner only; never in invitations/guest configuration.
                self._secrets.extend([inner, self._public_invitation, self._room['signingKey'], self._owner_token])
                if options.get('steam_host'):
                    steam_admission, self._public_invitation = self._public_invitation, None
                elif public_host:
                    import lan_lobby_discovery
                    lan_advertiser = lan_lobby_discovery.LanAdvertiser(self._room['address'], self._public_invitation)
                client_address = '::1' if plan['addressFamily'] == 'ipv6' else '127.0.0.1'
                client_port = plan['bind']['port']
                self._server_config = {'address': plan['bind']['address'], 'port': plan['bind']['port'],
                                       'roomId': self._room['roomId'], 'signingKey': self._room['signingKey'],
                                       'contentFingerprint': self._fingerprint, 'invitation': True, 'expiresAt': int(time.time()) + 60}
                if self._native_setup:self._server_config['ownerProofKey']=self._owner_token
                if public_host:self._server_config['publicRoom']=True
                private_configs.append(self._server)
                game.write(self._session / (self._server + '.json'), self._server_config)
                if self._public_invitation is not None:
                    self._set(invitationFingerprint=game.bytes_digest(self._public_invitation.encode('ascii')),
                              invitationLength=len(self._public_invitation))
            else:
                self._room = options['decoded']
                self._secrets.extend([options['invitation'], self._room['invitation'], self._room['signingKey']])
                client_address, client_port = self._room['address'], self._room['port']
                if steam_guest_port is not None:
                    client_port = steam_guest_port
            record = {'schemaVersion': 1, 'instances': instances, 'contentFingerprint': self._fingerprint,
                      'trackId': manifest['trackId'], 'trackContentSha256': manifest['contentSha256'],
                      'live': True, 'invitation': True, 'headlessClients': live_test, 'liveTest': live_test}
            if self._handoff_probe and live_test:record['handoffProbe']=True
            if self._attached:record['embeddedClient']=self._attached
            if self._native_setup:record.update(nativeSetup=True,trackCatalogue=self._track_catalogue)
            game.write(self._session / 'session.json', record)
            client_config={'address': client_address, 'port': client_port,
                       'roomId': self._room['roomId'], 'invitationKey': self._room['signingKey'],
                       'clientNonce': secrets.token_hex(16), 'contentFingerprint': self._fingerprint, 'invitation': True}
            if self._native_setup and role=='host':client_config['ownerProofKey']=self._owner_token
            if steam_guest_port is not None:
                client_config['steamRelay'] = True
            private_configs.append(self._player)
            game.write(self._session / (self._player + '.json'),client_config)
            if self._close.is_set():
                return
            # Firewall inspection re-verifies this same installation. Reuse the
            # still-protected bytes through that check, then release every
            # handle before any game launch or long-lived room wait.
            preparation.close()
            pool = ThreadPoolExecutor(max_workers=len(instances), thread_name_prefix='CSE private child')

            if role == 'host' and not live_test:
                attached = ((self._attached['pid'], game.base(self.root, self._player) / 'game' / game.EXE)
                            if self._attached else None)
                placement = private_host_cpu.HostCpuPlacement(attached)

            def place_child(mode, pid, image):
                report = placement.started(mode, pid, image)
                self._set(cpuPlacement=dict(report))
                return report

            def start(instance, mode):
                cancellations[instance] = threading.Event()
                if self._attached and instance==self._player:
                    self._attachment_available=True;self._set(attachmentAvailable=True)
                    futures[instance]=pool.submit(self._wait_attached_client,cancellations[instance])
                else:futures[instance] = pool.submit(game.launch, self.root, mode=mode, instance=instance, session=self._session,
                                                name=name, execute=True, timeout=330 if live_test else 90,
                                                cancel_event=cancellations[instance],
                                                on_private_started=place_child if placement is not None else None)

            self._set(state='starting')
            start(self._server if role == 'host' else self._player, 'private-server' if role == 'host' else 'private-client')
            started = time.monotonic()
            client_started = started if role == 'join' else None
            watching = False
            heartbeat = started + 10
            renewal = started + (getattr(mapping, 'renewal_interval', 60) if mapping else 60)
            stopped = set()
            while True:
                for instance, future in list(futures.items()):
                    if future.done() and instance not in results:
                        try:
                            results[instance] = future.result()
                        except BaseException as error:
                            failure = failure or self._redact(error)
                            results[instance] = {'status': 'failed'}
                        self._close.set()  # Leaving a player/server closes only this controller's children.
                if self._close.is_set():
                    if previous_listing is not None:
                        if lan_advertiser is not None:
                            lan_advertiser.update(None)
                        else:
                            steam_transport.update_listing(None)
                        previous_listing = None
                    self._set(state='closing', canStartRace=False, invitationAvailable=False, listed=False)
                    for instance in list(futures):
                        if instance == self._server and self._player in futures and not futures[self._player].done():
                            continue
                        if instance not in stopped:
                            self._signal(instance, 'stop')
                            cancellations[instance].set()
                            stopped.add(instance)
                    if all(future.done() for future in futures.values()):
                        for instance, future in futures.items():
                            if instance not in results:
                                try:
                                    results[instance] = future.result()
                                except BaseException as error:
                                    failure = failure or self._redact(error)
                                    results[instance] = {'status': 'failed'}
                        break
                else:
                    now = time.monotonic()
                    if steam_transport is not None:
                        steam_transport.check()
                        steam_status = steam_transport.status()
                        relay = steam_status.get('relayUsed')
                        self._set(steamRelayUsed=relay if type(relay) is bool else None)
                        invitation_result = steam_status.get('invite')
                        if (isinstance(invitation_result, dict) and self._steam_invite_request
                                and invitation_result.get('requestId') == self._steam_invite_request
                                and type(invitation_result.get('ok')) is bool):
                            self._set(steamInviteResult=invitation_result['ok'])
                    if role == 'host':
                        if now >= heartbeat:
                            self._server_config['expiresAt'] = int(time.time()) + 60
                            game.write(self._session / (self._server + '.json'), self._server_config)
                            heartbeat = now + 10
                        if mapping is not None and now >= renewal:
                            network_status = mapping.renew()
                            self._set(automaticNetwork=network_status)
                            if network_status.get('endpoint_verified') is not True:
                                raise ValueError('Automatic hosting lost its verified endpoint.')
                            renewal = now + getattr(mapping, 'renewal_interval', 60)
                        if self._player not in futures and self._ready():
                            if options.get('steam_host'):
                                self._set(preparationDetail='Opening the Expand lobby on Steam')
                                steam_transport = self._steam_transport(
                                    'host', port=options['bind_port'], fingerprint=self._fingerprint,
                                    invitation=steam_admission, **({'public':True} if public_host else {}))
                                relay = steam_transport.wait_ready(self._close)
                                if relay is None:
                                    continue
                                self._public_invitation = steam.PREFIX + relay['lobbyId']
                                self._secrets.append(self._public_invitation)
                                self._steam_broker = steam_transport
                            timed('serverStartup',started)
                            start(self._player, 'private-client')
                            client_started = now
                            self._set(invitationAvailable=True)
                        if self._player not in futures and now - started > 90:
                            raise TimeoutError('Private server did not become ready within 90 seconds.')
                    client_ready = client_started is not None and self._client_ready()
                    if client_ready and 'clientAdmission' not in startup_timings:
                        timed('clientAdmission',client_started)
                        timed('readyTotal',startup_started)
                    statuses = {}
                    for instance in futures:
                        status = self._status(instance, 'server' if instance == self._server else 'client')
                        if status:
                            statuses[instance] = status
                            if status['status'] == 'failed':
                                raise ValueError('Private runtime reported a failed session; inspect its local evidence.')
                    primary = statuses.get(self._server if role == 'host' else self._player) or {}
                    if primary and (primary.get('phase') != 'room' or str(primary.get('startRequest','')).startswith('rejected')):
                        self._start_pending = False
                    can_start = role == 'host' and self._can_start(primary) and not self._start_pending
                    phase = primary.get('phase')
                    client_status=statuses.get(self._player) or {}
                    client_admitted = (client_ready and client_status.get('status') == 'running'
                                       and client_status.get('clientActive') is True and client_status.get('acceptedCount') == 1
                                       and client_status.get('stateValid') is True and client_status.get('transitioning') is False)
                    # A verified spectator is already connected. Native driver
                    # registration and the ready file follow the race, possibly
                    # minutes later. Keep the reservation across loading gaps.
                    if client_admitted:
                        watching = False
                    elif (not watching and self._native_setup and role == 'join' and phase == 'watching'
                          and client_status.get('status') == 'running' and client_status.get('clientActive') is True
                          and client_status.get('acceptedCount') == 0):
                        watching = True
                        timed('watchAdmission', client_started)
                    if client_started is not None and not client_ready and not watching and now - client_started > 90:
                        raise TimeoutError('Could not authenticate with the host within 90 seconds. Entering a code did not establish a room connection.')
                    connected_guest = role == 'join' and client_admitted and phase == 'room'
                    state = ('watching' if watching else 'ready' if can_start or connected_guest else
                             'racing' if phase in ('vehicle-select', 'racing', 'post-race') else
                             'connecting' if role == 'join' else 'waiting')
                    players = primary.get('players') or []
                    if host_listing is not None and not self._close.is_set():
                        # A host can start the race before the controller's
                        # first poll of its completed native roster.
                        in_event = phase in ('vehicle-select', 'racing', 'post-race')
                        listing = host_listing.update(primary, client_status, start_pending=self._start_pending,
                            ready=(can_start and client_admitted) or (client_ready and in_event))
                        if listing != previous_listing:
                            if lan_advertiser is not None:
                                lan_advertiser.update(listing)
                            else:
                                steam_transport.update_listing(listing)
                            previous_listing = listing
                    # Each registered driver passed the same version-bound content
                    # proof. Never display a peer's self-reported version as verified.
                    verified = (self._can_start(primary) if role == 'host' else client_admitted and phase == 'room')
                    self._set(state=state, statuses=statuses, players=players, canStartRace=can_start,
                              driverVersions={p:version for p in players} if verified else {},
                              listed=previous_listing is not None, waitingDrivers=primary.get('waitingDrivers', 0),
                              clientAdmitted=client_admitted,
                              startRequest=primary.get('startRequest'))
                    if live_test and now - started >= 330:
                        raise TimeoutError('Bounded live-session test timed out.')
                self._wake.wait(0.2)
                self._wake.clear()
        except BaseException as error:
            if 'readyTotal' not in startup_timings:timed('failedAfter',startup_started)
            failure = failure or self._redact(error)
        finally:
            preparation.close()
            self._close.set()
            if lan_advertiser is not None:
                lan_advertiser.close()
            if steam_transport is not None and previous_listing is not None:
                try:
                    steam_transport.update_listing(None)
                except (OSError, ValueError, RuntimeError):
                    pass  # A failed broker is closed below, even if it can't unlist.
            for instance, cancellation in cancellations.items():
                try:
                    if instance in futures and not futures[instance].done():
                        self._signal(instance, 'abort')
                except (OSError, ValueError) as error:
                    failure = failure or self._redact(error)
                cancellation.set()
            try:
                if pool is not None:
                    pool.shutdown(wait=True)
            except BaseException as error:
                failure = failure or self._redact(error)
            finally:
                # A launched child's future includes process exit and receipt
                # verification. The persistent frontend instead proves detach
                # with its own stopped receipt or by exiting.
                for instance in private_configs:
                    if ((instance in futures and not futures[instance].done())
                            or (instance == self._player and self._attachment_available
                                and not self._attachment_stopped.is_set())):
                        self._set(privateConfigCleanup='deferred')
                        failure = failure or 'Private room shutdown was not confirmed.'
                        continue
                    try:
                        self._retire_config(instance)
                    except (OSError, ValueError) as error:
                        self._set(privateConfigCleanup='failed')
                        failure = failure or self._redact(error)
                if placement is not None:
                    self._set(cpuPlacement=placement.close())
                if steam_transport is not None:
                    try:
                        with self._mutex:
                            self._steam_broker = None
                        steam_transport.close()
                    except (OSError, ValueError) as error:
                        failure = failure or self._redact(error)
                if mapping is not None:
                    try:
                        self._set(automaticNetwork=mapping.close())
                    except BaseException as error:
                        failure = failure or self._redact(error)
            self._set(state='failed' if failure else 'closed', error=failure, canStartRace=False, listed=False,
                      invitationAvailable=False, attachmentAvailable=False, results=results)
            if self._session is not None:
                try:
                    game.write(self._session / 'controller-result.json', self.snapshot())
                except (OSError, ValueError) as error:
                    self._set(state='failed', error=self._redact(error))

    def _retire_config(self, instance):
        # The post-run verifier still reads roomId. Retain only that public
        # identifier, never the endpoint, nonce, invitation or owner key.
        path = game.owned(self.root, self._session / (instance + '.json'))
        try:
            if path.exists():
                try:
                    game.write(path, {'roomId': self._room['roomId'], 'closed': True})
                except OSError:
                    # Even a full volume must not leave the old credentials.
                    path.unlink(missing_ok=True)
        finally:
            # An interrupted atomic write can leave its unique temporary file.
            # Limit cleanup to this session and this exact role's writer names.
            pattern = re.compile(re.escape(path.name) + r'\.[0-9a-f]{32}\.tmp')
            for item in self._session.iterdir():
                if pattern.fullmatch(item.name):
                    game.owned(self.root, item).unlink(missing_ok=True)

    def _wait_attached_client(self,cancellation):
        deadline=None
        while True:
            if cancellation.is_set() and deadline is None:deadline=time.monotonic()+20
            path=self._session/(self._player+'-stopped.json')
            if path.exists():
                value=game.read(path)
                if (value.get('instanceId')!=self._player or value.get('pid')!=self._attached['pid']
                        or value.get('roomId')!=self._room['roomId'] or value.get('role')!='client'
                        or value.get('trackId')!=self._track['trackId'] or value.get('trackContentSha256')!=self._track['contentSha256']
                        or value.get('serverActive') is not False or value.get('clientActive') is not False):
                    raise ValueError('Attached client shutdown does not match its private room.')
                self._attachment_stopped.set()
                if value.get('status')!='passed':
                    if value.get('reason')=='private-admission-rejected':
                        stage=value.get('admissionStage')
                        if stage=='waiting-for-server':
                            raise ConnectionError('The host did not answer. Keep the room open and use a fresh code. For Internet play, launch Expand through Steam. For Local LAN, connect both PCs to the same network.')
                        if stage in ('transport-connected','server-verified','answer-sent','authenticated'):
                            raise ConnectionError('The host answered, but admission did not finish ('+stage+'). Use a fresh code and matching game builds. Keep the host room open until everyone joins.')
                        raise ConnectionError('The room connection failed. Keep the host room open and use a fresh code. For PCs on the same router, use Local LAN. This build has no handshake-stage report.')
                    raise ValueError('The attached private client left with an error: '+str(value.get('reason','unknown')))
                if value.get('reason')=='private-room-disconnected':
                    raise ConnectionError('The game lost its connection to the private server.')
                return {'status':'passed','instanceId':self._player,'attached':True,'pid':self._attached['pid'],
                        'reason':value.get('reason')}
            if game.process_image(self._attached['pid']) is None:
                self._attachment_stopped.set()
                return {'status':'passed','instanceId':self._player,'attached':True,'reason':'owning-game-exited'}
            if deadline is not None and time.monotonic()>deadline:
                raise TimeoutError('The game did not leave its private room; the existing game process was preserved.')
            time.sleep(.1)
