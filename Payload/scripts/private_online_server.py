"""Owned loopback control backend for the game's built-in Online menu.

The client is the already-running game; this service never launches a replacement
window or writes to its active installation. Only an optional dedicated server
is started for hosting. Invitation credentials are returned only explicitly.
"""
import argparse
from contextlib import contextmanager
import ctypes
import hmac
from http.server import BaseHTTPRequestHandler,ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import threading

import private_room_codes
import private_host_network
import public_lobbies
from private_room_launcher import PrivateRoomController,multiplayer_package
import standalone_game as game
import steam_room_transport as steam
from steam_invites import InviteInbox


def installed_circuits(root,instance):
    return _verified_circuits(root, game.verify_install(root,instance=instance))


def _verified_circuits(root, receipt):
    result=[]
    for track_id,row in receipt.get('tracks',{}).items():
        if any(marker in track_id for marker in ('editor-check','feature-check','camera-check','runtime-check','test-fixture')):
            continue
        package=game.owned(root,Path(receipt['gameDirectory'])/game.TRACKS/track_id)
        try:
            _,manifest=multiplayer_package(root,package)
        except (OSError,ValueError,KeyError,TypeError):continue
        if manifest['contentSha256']!=row.get('contentSha256'):continue
        result.append({'trackId':track_id,'name':manifest['displayName'],'package':str(package)})
    return sorted(result,key=lambda item:(item['trackId']!='cse.track.20b4c410cb60',item['name'].casefold()))


class OnlineControlServer(ThreadingHTTPServer):
    daemon_threads=True
    def __init__(self,root,attached_client,*,controller=None,circuits=None):
        self.root=game.ordinary(root)
        self.attached_client, receipt = game.attached_installation(root, attached_client)
        self.controller=controller or self._new_controller()
        self.circuits=_verified_circuits(root, receipt) if circuits is None else circuits
        self.version = game.online_version(self.root, receipt)
        self.invites = InviteInbox()
        self.browsers = {}
        if 1 <= len(self.circuits) <= private_room_codes.MAX_CATALOGUE_TRACKS:
            fingerprint = game.content_fingerprint(receipt, root=self.root,
                                                   track_ids=[row['trackId'] for row in self.circuits])
            directory = game.base(self.root, self.attached_client['instanceId']) / 'game'
            for mode in ('lan', 'steam') if steam.enabled() else ('lan',):
                self.browsers[mode] = public_lobbies.Browser(self.root, directory, mode, self.version, fingerprint)
        self.token=secrets.token_hex(32)
        self.commands=threading.Lock();self.closing=threading.Event()
        # These are guest destinations, never host grants or client nonces.
        # They live only in this menu helper and never in controller receipts.
        self._pending_guest = self._last_guest = None
        super().__init__(('127.0.0.1',0),Handler)

    def _new_controller(self):
        return PrivateRoomController(self.root, attached_client=self.attached_client, native_setup=True,
                                     steam_join_scope=self._steam_join_scope)

    @contextmanager
    def _steam_join_scope(self, stopping):
        browser = self.browsers.get('steam')
        if browser is not None:
            browser.wait_for_search(stopping)
        if stopping.is_set():
            yield
            return
        with self.invites.paused_for_join():
            yield

    def _observe_controller(self):
        """Called under commands. Keep the last successful guest, even if a later attempt fails."""
        current = self.controller.snapshot()
        if self._pending_guest is not None:
            timings = current.get('startupTimingsMs') or {}
            if current.get('role') == 'join' and (current.get('clientAdmitted') is True
                    or current.get('state') == 'watching' or 'clientAdmission' in timings or 'watchAdmission' in timings):
                self._last_guest = self._pending_guest
                self._pending_guest = None
            elif current.get('state') in ('closed', 'failed'):
                self._pending_guest = None
        return current

    def _reconnect_network(self, current):
        if self.closing.is_set() or self._last_guest is None or current.get('state') not in ('idle', 'closed', 'failed'):
            return None
        if self._last_guest[0].startswith(steam.PREFIX):
            return 'steam' if steam.enabled() else None
        return 'lan'

    def menu_status(self):
        with self.commands:
            current = self._observe_controller()
            network = self._reconnect_network(current)
            return dict(current, reconnectAvailable=network is not None, reconnectNetwork=network)

    def reconnect_target(self):
        if self._reconnect_network(self._observe_controller()) is None:
            raise ValueError('There is no previous guest room available to reconnect to.')
        return self._last_guest

    def controller_for_start(self):
        current=self._observe_controller()
        if current.get('state') in ('closed','failed'):
            if not self.controller.wait_closed(timeout=0):raise ValueError('The previous room is still closing.')
            self.controller=self._new_controller()
        return self.controller

    def browser(self, mode):
        if self.closing.is_set() or self.controller.snapshot().get('state') not in ('idle', 'closed', 'failed'):
            raise ValueError('Leave your current room before browsing.')
        if mode == 'steam' and not steam.enabled():
            raise ValueError('Launch Expand through Steam Play to browse Steam rooms.')
        if mode not in self.browsers:
            raise ValueError('Choose an available network and install compatible circuits first.')
        return self.browsers[mode]

    def stop(self):
        if self.closing.is_set():return
        self.closing.set()
        try:
            self.controller.close();self.controller.wait_closed(timeout=30)
        finally:self.shutdown()

    def server_close(self):
        self._pending_guest = self._last_guest = None
        self.invites.close()
        super().server_close()


class Handler(BaseHTTPRequestHandler):
    def log_message(self,*_):pass
    def setup(self):
        super().setup();self.connection.settimeout(5)
    def authorized(self):
        return (self.headers.get('Host')=='127.0.0.1:'+str(self.server.server_port)
                and not self.headers.get('Origin')
                and hmac.compare_digest(self.headers.get('X-CSE-Control',''),self.server.token))
    def reply(self,status,value):
        body=json.dumps(value).encode('utf-8')
        self.send_response(status);self.send_header('Content-Type','application/json; charset=utf-8')
        self.send_header('Content-Length',str(len(body)));self.send_header('Cache-Control','no-store')
        self.send_header('Connection','close');self.end_headers();self.wfile.write(body)
    def do_GET(self):
        if not self.authorized():self.reply(403,{'error':'Private game-menu authorization required.'});return
        try:
            if self.path=='/status':value=self.server.menu_status()
            elif self.path=='/circuits':
                import lan_lobby_discovery
                value={'circuits':[{k:v for k,v in item.items() if k!='package'} for item in self.server.circuits],
                       'version':self.server.version, 'lanAddresses':lan_lobby_discovery.local_addresses()}
            elif self.path=='/steam-join':
                value={'steamInvite':self.server.invites.take() if steam.enabled() else None}
            elif self.path in ('/rooms/lan','/rooms/steam','/rooms/lan/refresh','/rooms/steam/refresh'):
                # Check the controller state and schedule discovery atomically
                # with respect to a Join request. poll() never waits on Steam.
                with self.server.commands:
                    value=self.server.browser(self.path.split('/')[2]).poll(self.path.endswith('/refresh'))
            elif self.path=='/invitation':value={'code':self.server.controller.invitation_for_display()}
            elif self.path=='/attachment':value=self.server.controller.attachment_for_display()
            else:self.reply(404,{'error':'Unknown game-menu action.'});return
            self.reply(200,value)
        except (OSError,ValueError,RuntimeError) as error:self.reply(409,{'error':str(error)})
    def do_POST(self):
        if not self.authorized():self.reply(403,{'error':'Private game-menu authorization required.'});return
        with self.server.commands:
            try:
                if self.server.closing.is_set():raise ValueError('The game-menu backend is closing.')
                length=int(self.headers.get('Content-Length','0'))
                limit=16384 if self.path=='/join' else 8192
                if not 0<length<=limit or self.headers.get_content_type()!='application/json':raise ValueError('Invalid game-menu request.')
                body=json.loads(self.rfile.read(length))
                if not isinstance(body,dict):raise ValueError('Expected a game-menu action object.')
                controller=self.server.controller
                if self.path=='/host':
                    matching=[item for item in self.server.circuits if item['trackId']==body.get('trackId')]
                    if len(matching)!=1:raise ValueError('Choose an installed circuit with at least two grid positions.')
                    mode=body.get('networkMode','lan')
                    if mode not in ('lan','steam'):raise ValueError('Choose a supported hosting mode.')
                    visibility=body.get('visibility','private')
                    if visibility not in ('private','public'):raise ValueError('Choose Private or Public.')
                    options={'visibility':visibility}
                    port=body.get('port',39777)
                    if type(port) is not int or not 1024<=port<=65535:raise ValueError('UDP port must be from 1024 through 65535.')
                    if mode == 'steam':
                        if any(key in body for key in ('publicAddress','publicIpv4','addressFamily')):
                            raise ValueError('Steam chooses the room address.')
                        controller=self.server.controller_for_start()
                        controller.host(matching[0]['package'],display_name=body.get('name','Private Driver'),
                                        network_mode=mode,bind_port=port,
                                        catalogue=[item['package'] for item in self.server.circuits], **options)
                        self.reply(200,{'status':'accepted'});return
                    address=private_host_network.lan_ipv4(body.get('publicAddress',body.get('publicIpv4','')))
                    if body.get('addressFamily','ipv4')!='ipv4':
                        raise ValueError('Local LAN hosting requires IPv4.')
                    bind='0.0.0.0'
                    controller=self.server.controller_for_start()
                    controller.host(matching[0]['package'],display_name=body.get('name','Private Driver'),network_mode=mode,
                                    bind_address=bind,bind_port=port,
                                    advertised_address=address,advertised_port=port,
                                    catalogue=[item['package'] for item in self.server.circuits], **options)
                elif self.path in ('/join','/join-public','/reconnect'):
                    options={}
                    seats = body.get('seats', 1)
                    listing = None
                    if self.path=='/reconnect':
                        if set(body) - {'name', 'seats'} or type(seats) is not int or not 1 <= seats <= 4:
                            raise ValueError('Reconnect accepts a driver name and one to four local drivers.')
                        code, listing = self.server.reconnect_target()
                    elif self.path=='/join-public':
                        browser=self.server.browser(body['networkMode'])
                        listing, code=browser.select(body['id'], seats)
                    else:
                        code=body['code']
                    if listing is not None:
                        options['expected_listing']=listing
                    if isinstance(code, str) and code.startswith(steam.PREFIX):
                        if listing is not None and seats>1:
                            options['seats']=seats
                        controller=self.server.controller_for_start()
                        controller.join_steam(code, display_name=body.get('name','Private Driver'), **options)
                    else:
                        decoded=private_room_codes.decode(code)
                        private_host_network.lan_ipv4(decoded['address'])
                        # Full installation hashing belongs to the controller's
                        # worker. Doing it here exceeded the game's five-second
                        # HTTP timeout even when admission could succeed afterward.
                        package=game.owned(self.server.root,game.base(self.server.root,self.server.attached_client['instanceId'])/'game'/game.TRACKS/decoded['trackId'])
                        controller=self.server.controller_for_start()
                        controller.join(code,package,display_name=body.get('name','Private Driver'), **options)
                    self.server._pending_guest = (code, listing)
                elif self.path=='/steam-friends':
                    self.reply(200,{'friends':controller.steam_friends()});return
                elif self.path=='/steam-invite':
                    controller.invite_steam_friend(body['steamId'])
                elif self.path=='/start-race':controller.start_race()
                elif self.path=='/close-room':controller.close()
                elif self.path=='/shutdown':threading.Thread(target=self.server.stop,daemon=True).start()
                else:self.reply(404,{'error':'Unknown game-menu action.'});return
                self.reply(200,{'status':'accepted'})
            except (OSError,ValueError,RuntimeError,KeyError,TypeError) as error:self.reply(409,{'error':str(error)})


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--owner-pid',required=True,type=int)
    parser.add_argument('--instance',required=True,type=game.instance_id)
    parser.add_argument('--run-id',required=True)
    args=parser.parse_args()
    binding={'instanceId':args.instance,'pid':args.owner_pid,'runId':args.run_id}
    with game.verification_batch():
        # Validate the owner before constructing any path. OnlineControlServer
        # checks the complete installation once and uses that same inventory.
        binding=game.validate_attached_client(game.ROOT,binding,verify_bytes=False)
        run=game.owned(game.ROOT,game.base(game.ROOT,args.instance)/'runs'/args.run_id)
        ready=run/'online-controller.json'
        if ready.exists():raise ValueError('The game already owns an Online controller.')
        server=OnlineControlServer(game.ROOT,binding)
    kernel=ctypes.WinDLL('kernel32',use_last_error=True)
    kernel.OpenProcess.argtypes=[ctypes.c_uint32,ctypes.c_int,ctypes.c_uint32];kernel.OpenProcess.restype=ctypes.c_void_p
    kernel.WaitForSingleObject.argtypes=[ctypes.c_void_p,ctypes.c_uint32];kernel.CloseHandle.argtypes=[ctypes.c_void_p]
    owner=kernel.OpenProcess(0x00100000,False,args.owner_pid)
    if not owner:server.server_close();raise OSError('Cannot supervise the owning game.')
    def watch():
        try:
            while not server.closing.is_set():
                if kernel.WaitForSingleObject(owner,1000)==0:server.stop();return
        finally:kernel.CloseHandle(owner)
    threading.Thread(target=watch,daemon=True).start()
    game.write(ready,{'port':server.server_port,'token':server.token,'pid':args.owner_pid,'helperPid':os.getpid()})
    try:
        server.invites.start(game.ROOT, game.base(game.ROOT,args.instance)/'game')
        server.serve_forever(poll_interval=.2)
    finally:
        server.controller.close();server.controller.wait_closed(timeout=30);server.server_close();ready.unlink(missing_ok=True)


if __name__=='__main__':main()
