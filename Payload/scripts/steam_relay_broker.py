"""Run an Expand Steam lobby and bridge Steam P2P datagrams to native KCP."""

from __future__ import annotations

import argparse
from collections import namedtuple
from contextlib import contextmanager, suppress
import hashlib
import json
import os
from pathlib import Path
from queue import Empty, Full, Queue
import re
import secrets
import socket
import struct
import sys
import tempfile
from threading import Condition, Event, Thread
import time

import private_room_codes
from public_lobbies import validate_listing
from steam_relay_api import CONTROL_CHANNEL, RACE_CHANNEL, SteamApi, SteamRelayError
from steam_room_transport import WELCOME_TIMEOUT_EXIT, listing_token


MODE_KEY = b'cse_mode'
MODE_VALUE = b'expand-private-v1'
PUBLIC_MODE = b'expand-public-v1'
LISTING_KEY = b'cse_listing'
FINGERPRINT_KEY = b'cse_fingerprint'
KCP_MTU = 1200
LOOPBACK = '127.0.0.1'
HELLO = b'CSE-RELAY-1-H'
WELCOME = b'CSE-RELAY-1-W'
PROBE = b'CSE-RELAY-1-P'
NONCE_SIZE = 16
MAX_READS = 64
PUMP_INTERVAL = 0.003
PublicIdentity = namedtuple('PublicIdentity', 'token owner_tag room_id')
JoinTarget = namedtuple('JoinTarget', 'guest owner fingerprint identity')


class WelcomeTimeout(SteamRelayError):
    """Only this failure, before any game connection exists, can be retried."""
    target = None


def owner_tag(room_id, steam_id):
    # Check Steam's actual owner after joining without broadcasting the account
    # number or a stable cross-room identifier in public search metadata.
    return hashlib.sha256(f'{room_id}:{steam_id}'.encode('ascii')).hexdigest()


class ForwardingStats:
    def __init__(self):
        self.rows = {}
        self.labels = {}
        self.departed = {}
        self.next_label = 1
        self.last_pump = None
        self.max_gap = 0.
        self.pumps = 0
        self.admission = dict(helloAttempts=0, helloSendFailures=0, welcomeAttempts=0,
                              welcomeSendFailures=0, welcomeTimeouts=0, retries=0)

    def send_control(self, steam, peer, message, kind):
        self.admission[kind + 'Attempts'] += 1
        if not steam.send(peer, message, CONTROL_CHANNEL):
            self.admission[kind + 'SendFailures'] += 1

    def pump(self, now):
        if self.last_pump is not None:
            self.max_gap = max(self.max_gap, now - self.last_pump)
        self.last_pump = now
        self.pumps += 1

    def row(self, peer):
        if peer not in self.labels:
            self.labels[peer] = self.next_label
            self.next_label += 1
        label = self.labels[peer]
        if label not in self.rows:
            self.rows[label] = dict(toSteam=0, toUdp=0, steamSendFailures=0, udpSendFailures=0,
                                    peakQueuedPackets=0, peakQueuedBytes=0, maxLocalSendMs=0.)
        return self.rows[label]

    def retire(self, peer):
        label = self.labels.pop(peer, None)
        if label is None:
            return
        for key, value in self.rows.pop(label).items():
            previous = self.departed.get(key, 0)
            self.departed[key] = max(previous, value) if key.startswith(('peak', 'max')) else previous + value

    def send_steam(self, steam, peer, message):
        row = self.row(peer)
        started = time.perf_counter_ns()
        key = 'toSteam' if steam.send(peer, message, RACE_CHANNEL) else 'steamSendFailures'
        row['maxLocalSendMs'] = max(row['maxLocalSendMs'], (time.perf_counter_ns() - started) / 1e6)
        row[key] += 1

    def send_udp(self, link, peer, message, address=None):
        row = self.row(peer)
        try:
            if address is None:
                link.send(message)
            else:
                link.sendto(message, address)
            row['toUdp'] += 1
        except (BlockingIOError, ConnectionResetError, ConnectionRefusedError):
            row['udpSendFailures'] += 1

    def snapshot(self):
        return {'pumpCount': self.pumps, 'maxPumpGapMs': round(1000 * self.max_gap, 3),
                'peers': {str(label): row.copy() for label, row in self.rows.items()},
                'departed': self.departed.copy(), 'admission': self.admission.copy()}


def parse_id(value):
    if not isinstance(value, str) or not re.fullmatch(r'[1-9][0-9]{0,19}', value):
        raise ValueError('Expected a Steam ID.')
    identifier = int(value)
    if identifier >= 1 << 64:
        raise ValueError('Invalid Steam ID.')
    return identifier


def parse_fingerprint(value):
    if not isinstance(value, str) or not re.fullmatch(r'[0-9a-f]{64}', value):
        raise ValueError('Invalid Expand content fingerprint.')
    return value


def parse_port(value):
    port = int(value)
    if not 1024 <= port <= 65535:
        raise ValueError('Invalid KCP port.')
    return port


def atomic_json(path, data):
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(mode='w', encoding='utf-8', dir=path.parent, delete=False) as handle:
            temporary = Path(handle.name)
            json.dump(data, handle, ensure_ascii=False)
        os.replace(temporary, path)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def read_commands(stream, stop, commands):
    """Stdin belongs to the supervising controller. EOF also handles parent exit."""
    buffered = b''
    overflow = False
    try:
        # A daemon blocked in Python's buffered stdin reader can abort interpreter shutdown.
        descriptor = stream.fileno()
        while chunk := os.read(descriptor, 1024):
            pieces = chunk.split(b'\n')
            for piece in pieces[:-1]:
                if not overflow and len(buffered) + len(piece) <= 1024:
                    with suppress(ValueError):
                        data = json.loads(buffered + piece)
                        # Never silently drop a hide command behind invitations.
                        if isinstance(data, dict) and data.get('command') == 'listing':
                            commands.put(data, timeout=1)
                        else:
                            with suppress(Full):
                                commands.put_nowait(data)
                buffered, overflow = b'', False
            buffered += pieces[-1]
            if len(buffered) > 1024:
                buffered, overflow = b'', True
    except (OSError, Full):
        pass
    finally:
        stop.set()


def decode_code(raw, fingerprint, port=None):
    if not isinstance(raw, str) or len(raw) > private_room_codes.MAX_CATALOGUE_CODE_LENGTH:
        raise SteamRelayError('The Expand relay received an invalid room invitation.')
    try:
        decoded = private_room_codes.decode(raw)
    except ValueError:
        raise SteamRelayError('The Expand relay received an invalid room invitation.') from None
    if (decoded['contentFingerprint'] != fingerprint or decoded['address'] != LOOPBACK
            or (port is not None and decoded['port'] != port)):
        raise SteamRelayError('The Expand relay invitation does not match the room.')
    return raw


def read_code(path, fingerprint, port, stop):
    deadline = time.monotonic() + 5
    while True:
        try:
            with path.open(encoding='ascii') as stream:
                code = stream.read(private_room_codes.MAX_CATALOGUE_CODE_LENGTH + 2).strip()
            break
        except (FileNotFoundError, PermissionError):
            if stop.wait(0.01):
                raise InterruptedError from None
            if time.monotonic() >= deadline:
                raise SteamRelayError('The room controller did not supply a Steam admission code.') from None
    path.unlink(missing_ok=True)
    if code.startswith('{'):
        document = json.loads(code)
        code = document.get('joinData') if isinstance(document, dict) else None
    return decode_code(code, fingerprint, port)


@contextmanager
def loopback_socket(port=0):
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as link:
        if hasattr(socket, 'SO_EXCLUSIVEADDRUSE'):
            link.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        link.bind((LOOPBACK, port))
        link.setblocking(False)
        yield link


def steam_packets(steam, channel):
    for _ in range(MAX_READS):
        packet = steam.receive(channel)
        if packet is None:
            return
        yield packet


def lobby_header(lobby):
    return struct.pack('>Q', lobby)


class Output:
    def __init__(self, ready_path, status_path):
        self.ready_path = ready_path
        self.status_path = status_path
        self.ready = False
        self.last_status = None
        self.invite = None
        self.friends_request = None
        self.stats = ForwardingStats()
        self.next_metrics = 0.
        self.condition = Condition()
        self.pending_files = {}
        self.closing = False
        self.worker = None

    def queue_file(self, path, payload):
        # Status readers need the newest value; disk latency must never hold a packet.
        with self.condition:
            if self.worker is None:
                self.worker = Thread(target=self.write_files, name='relay-status', daemon=True)
                self.worker.start()
            self.pending_files[path] = payload
            self.condition.notify()

    def write_files(self):
        while True:
            with self.condition:
                self.condition.wait_for(lambda: self.pending_files or self.closing)
                batch, self.pending_files = self.pending_files, {}
                if not batch and self.closing:
                    return
            for path, payload in batch.items():
                try:
                    atomic_json(path, payload)
                except OSError:
                    with self.condition:
                        if not self.closing:
                            self.pending_files.setdefault(path, payload)
                    time.sleep(.025)

    def publish_ready(self, lobby, local_id, fingerprint, port, join_data=None):
        data = dict(lobbyId=str(lobby), steamId=str(local_id), fingerprint=fingerprint, listenPort=port)
        if join_data is not None:
            data['joinData'] = join_data
        atomic_json(self.ready_path, data)
        self.ready = True

    def publish_recovery(self):
        if self.status_path is not None:
            self.last_status = {'retryingJoin': True}
            self.queue_file(self.status_path, self.last_status)

    def publish_status(self, steam, peers, friends=None):
        if self.status_path is None:
            return
        active = []
        for peer in peers:
            state = steam.forwarding_state(peer)
            if state is None:
                continue
            relay, packets, size = state
            active.append(relay)
            row = self.stats.row(peer)
            row['peakQueuedPackets'] = max(row['peakQueuedPackets'], packets)
            row['peakQueuedBytes'] = max(row['peakQueuedBytes'], size)
        status = {'relayUsed': any(active) if active else None, 'connectedPeers': len(active)}
        if self.invite is not None:
            status['invite'] = self.invite
        if friends is not None:
            status['friends'] = friends
            status['friendsRequest'] = self.friends_request
        if status != self.last_status:
            self.queue_file(self.status_path, status)
            self.last_status = status
        now = time.monotonic()
        if now >= self.next_metrics:
            self.next_metrics = now + 2
            self.queue_file(self.status_path.with_suffix('.performance.json'), self.stats.snapshot())

    def finish(self):
        if self.worker is not None:
            self.queue_file(self.status_path.with_suffix('.performance.json'), self.stats.snapshot())
            with self.condition:
                self.closing = True
                self.condition.notify()
            self.worker.join()
            self.worker = None
        with suppress(OSError):
            if self.ready:
                self.ready_path.unlink(missing_ok=True)
        with suppress(OSError):
            if self.status_path is not None and self.last_status is not None:
                self.status_path.unlink(missing_ok=True)


def process_commands(commands, host, output, friends):
    while True:
        try:
            data = commands.get_nowait()
        except Empty:
            return friends
        if not isinstance(data, dict):
            continue
        if data.get('command') == 'listing':
            host.update_listing(data.get('listing'))
            continue
        request_id = data.get('requestId')
        if not isinstance(request_id, str) or not re.fullmatch(r'[A-Za-z0-9_-]{1,80}', request_id):
            continue
        if data.get('command') == 'friends':
            friends = host.steam.friends()
            output.friends_request = request_id
            continue
        if data.get('command') != 'invite':
            continue
        invited = False
        with suppress(ValueError):
            invited = host.steam.invite_friend(host.lobby, parse_id(data.get('steamId')))
        output.invite = {'requestId': request_id, 'ok': invited}


class Host:
    def __init__(self, steam, lobby, kcp_port, code, public=False):
        self.steam = steam
        self.lobby = lobby
        self.endpoint = (LOOPBACK, kcp_port)
        self.invitation = code.encode('ascii')
        self.lobby_header = lobby_header(lobby)
        self.members = set()
        self.links = {}
        self.public = public
        self.listed = False
        if public:
            decoded = private_room_codes.decode(code)
            self.room_id = decoded['roomId']
            self.fingerprint = decoded['contentFingerprint']

    def update_listing(self, listing):
        if not self.public:
            return
        if listing is not None:
            listing = validate_listing(listing)
            if listing['roomId'] != self.room_id or listing['fingerprint'] != self.fingerprint:
                raise SteamRelayError('Public room details differ from the Steam invitation.')
        if listing is None or listing['players'] == listing['capacity']:
            # Existing peers still receive race traffic through their original links.
            self.listed = False
            if not (self.steam.set_joinable(self.lobby, False)
                    and self.steam.set_lobby_data(self.lobby, LISTING_KEY, b'closed')):
                raise SteamRelayError('Steam could not hide the public room.')
            return
        payload = json.dumps({**listing, 'ownerTag': owner_tag(self.room_id, self.steam.steam_id)},
                             separators=(',', ':'))
        if (not self.steam.set_lobby_data(self.lobby, LISTING_KEY, payload.encode('ascii'))
                or (not self.listed and not self.steam.set_joinable(self.lobby, True))):
            raise SteamRelayError('Steam could not update the public room.')
        self.listed = True

    def refresh_members(self, stats):
        if self.steam.lobby_owner(self.lobby) != self.steam.steam_id:
            raise SteamRelayError('This PC no longer owns the Expand room.')
        current = self.steam.members(self.lobby) - {self.steam.steam_id}
        for peer in self.members - current:
            stats.retire(peer)
            if peer in self.links:
                self.links.pop(peer).close()
            self.steam.close_peer(peer)
        # A send accepts the legacy P2P session. Only open it for actual lobby members.
        for peer in current - self.members:
            self.steam.send(peer, PROBE + self.lobby_header, CONTROL_CHANNEL)
        self.members = current

    def _hello(self, peer, message, stats):
        if self.public and not self.listed:
            return
        prefix = HELLO + self.lobby_header
        if not message.startswith(prefix) or len(message) != len(prefix) + NONCE_SIZE:
            return
        if peer not in self.members or peer not in self.steam.members(self.lobby):
            return
        if peer not in self.links:
            link = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            try:
                link.bind((LOOPBACK, 0))
                link.connect(self.endpoint)
                link.setblocking(False)
            except BaseException:
                link.close()
                raise
            self.links[peer] = link
        stats.send_control(self.steam, peer, WELCOME + self.lobby_header + message[-NONCE_SIZE:] + self.invitation,
                           'welcome')

    def forward(self, stats):
        for peer, message in steam_packets(self.steam, CONTROL_CHANNEL):
            self._hello(peer, message, stats)
        for peer, message in steam_packets(self.steam, RACE_CHANNEL):
            link = self.links.get(peer)
            if link is not None and 0 < len(message) <= KCP_MTU:
                stats.send_udp(link, peer, message)
        for peer, link in self.links.items():
            for _ in range(MAX_READS):
                try:
                    message = link.recv(65535)
                except (BlockingIOError, ConnectionResetError, ConnectionRefusedError):
                    break
                if 0 < len(message) <= KCP_MTU:
                    stats.send_steam(self.steam, peer, message)

    def close(self):
        for link in self.links.values():
            link.close()
        for peer in self.members:
            self.steam.close_peer(peer)


def serve(steam, fingerprint, port, code, output, stop, commands, public=False):
    lobby = steam.create_lobby(stop)
    host = Host(steam, lobby, port, code, public)
    try:
        if public and not (steam.set_joinable(lobby, False) and steam.make_public(lobby)):
            raise SteamRelayError('Steam could not open a public room.')
        if not (steam.set_lobby_data(lobby, FINGERPRINT_KEY, fingerprint.encode('ascii'))
                and steam.set_lobby_data(lobby, MODE_KEY, PUBLIC_MODE if public else MODE_VALUE)):
            raise SteamRelayError('Steam could not publish the Expand room details.')
        output.publish_ready(lobby, steam.steam_id, fingerprint, port)
        next_refresh = 0.0
        friends = []
        while not stop.is_set():
            steam.pump()
            now = time.monotonic()
            output.stats.pump(time.perf_counter())
            host.forward(output.stats)
            if now >= next_refresh:
                host.refresh_members(output.stats)
                friends = process_commands(commands, host, output, friends)
                output.publish_status(steam, host.links, friends)
                next_refresh = now + 0.25
            # CPython 3.12 uses a high-resolution waitable timer for sleep on Windows.
            time.sleep(PUMP_INTERVAL)
    finally:
        host.close()
        steam.set_joinable(lobby, False)
        steam.leave_lobby(lobby)


def public_details(steam, lobby):
    """Ignore malformed, full, stale or foreign listings from Steam's shared app ID."""
    if steam.lobby_data(lobby, MODE_KEY) != PUBLIC_MODE:
        return None
    raw = steam.lobby_data(lobby, LISTING_KEY)
    if not raw or len(raw) > 1024:
        return None
    try:
        data = json.loads(raw)
        if not isinstance(data, dict):
            return None
        tag = parse_fingerprint(data.pop('ownerTag', None))
        listing = validate_listing(data)
    except (ValueError, RecursionError):
        return None
    if (tag == owner_tag(listing['roomId'], steam.steam_id) or listing['players'] >= listing['capacity']
            or listing['fingerprint'].encode('ascii') != steam.lobby_data(lobby, FINGERPRINT_KEY)):
        return None
    return listing, tag


def discover(steam, stop):
    results = []
    for lobby in steam.find_lobbies(MODE_KEY, PUBLIC_MODE, stop):
        details = public_details(steam, lobby) if lobby else None
        if details is not None:
            results.append((details[0], str(lobby)))
    return results


def lobby_details(steam, lobby, expected, stop, selection=None, *, seats=1, joined=False):
    # Steam keeps member metadata current. Request a refresh only before entry.
    if not joined:
        steam.request_lobby_data(lobby)
    deadline = time.monotonic() + 5
    while not stop.is_set() and time.monotonic() < deadline:
        steam.pump()
        mode = steam.lobby_data(lobby, MODE_KEY)
        fingerprint = steam.lobby_data(lobby, FINGERPRINT_KEY)
        if mode and mode not in (MODE_VALUE, PUBLIC_MODE):
            break
        if mode and fingerprint:
            validated = parse_fingerprint(fingerprint.decode('ascii'))
            if expected is not None and expected != validated:
                raise SteamRelayError('This Steam room uses different Expand files.')
            if mode == PUBLIC_MODE:
                details = public_details(steam, lobby)
                if details is None:
                    raise SteamRelayError('This public Steam room is no longer open.')
                listing, tag = details
                if listing['players'] + seats > listing['capacity']:
                    raise SteamRelayError('This Steam room no longer has enough seats.')
                token = listing_token(listing)
                if selection is not None and token != selection:
                    raise SteamRelayError('The selected Steam room changed. Refresh the room list.')
                return validated, PublicIdentity(token, tag, listing['roomId'])
            if selection is not None:
                raise SteamRelayError('The selected Steam room is no longer public.')
            return validated, None
        stop.wait(0.025)
    if stop.is_set():
        raise InterruptedError
    raise SteamRelayError('This Steam lobby is unavailable or is not an Expand room.')


def receive_join_code(steam, lobby, owner, fingerprint, stop, *, timeout=25, stats=None):
    stats = stats if stats is not None else ForwardingStats()
    nonce = secrets.token_bytes(NONCE_SIZE)
    hello = HELLO + lobby_header(lobby) + nonce
    welcome = WELCOME + lobby_header(lobby) + nonce
    deadline = time.monotonic() + timeout
    next_hello = 0.0
    while not stop.is_set() and time.monotonic() < deadline:
        steam.pump()
        now = time.monotonic()
        if now >= next_hello:
            if steam.lobby_owner(lobby) != owner:
                raise SteamRelayError('The original Expand host left the lobby.')
            stats.send_control(steam, owner, hello, 'hello')
            next_hello = now + 1
        for peer, message in steam_packets(steam, CONTROL_CHANNEL):
            if peer == owner and message.startswith(welcome):
                return decode_code(message[len(welcome):].decode('ascii'), fingerprint)
        stop.wait(0.01)
    if stop.is_set():
        raise InterruptedError
    stats.admission['welcomeTimeouts'] += 1
    raise WelcomeTimeout('The Steam P2P connection to the Expand host timed out.')


def join(steam, lobby, expected_fingerprint, output, stop, selection=None, seats=1, *,
         welcome_timeout=25, retry_target=None):
    if retry_target is not None and steam.steam_id != retry_target.guest:
        raise SteamRelayError('The Steam account changed while joining.')
    fingerprint, identity = lobby_details(steam, lobby, expected_fingerprint, stop, selection, seats=seats)
    if retry_target is not None and (fingerprint, identity) != (retry_target.fingerprint, retry_target.identity):
        raise SteamRelayError('The original Expand room changed while reconnecting.')
    steam.join_lobby(lobby, stop)
    connected_peer = None
    try:
        _, current = lobby_details(steam, lobby, fingerprint, stop, selection, seats=seats, joined=True)
        owner = steam.lobby_owner(lobby)
        if current != identity or (identity is not None and owner_tag(identity.room_id, owner) != identity.owner_tag):
            raise SteamRelayError('The original Expand host or public room changed.')
        if not owner or owner == steam.steam_id or owner not in steam.members(lobby):
            raise SteamRelayError('Steam did not supply a remote Expand host.')
        target = JoinTarget(steam.steam_id, owner, fingerprint, identity)
        if retry_target is not None and target != retry_target:
            raise SteamRelayError('The original Expand host changed while reconnecting.')
        connected_peer = owner
        try:
            code = receive_join_code(steam, lobby, owner, fingerprint, stop, timeout=welcome_timeout,
                                     stats=output.stats if output is not None else None)
        except WelcomeTimeout as error:
            error.target = target
            raise
        if stop.is_set():
            raise InterruptedError
        if steam.lobby_owner(lobby) != owner:
            raise SteamRelayError('The original Expand host left the lobby.')
        if identity is not None and private_room_codes.decode(code)['roomId'] != identity.room_id:
            raise SteamRelayError('The Steam invitation does not match the selected public room.')
        with loopback_socket() as link:
            output.publish_ready(lobby, steam.steam_id, fingerprint, link.getsockname()[1], code)
            native_client = None
            next_refresh = 0.0
            while not stop.is_set():
                steam.pump()
                now = time.monotonic()
                output.stats.pump(time.perf_counter())
                for _ in range(MAX_READS):
                    try:
                        message, sender = link.recvfrom(65535)
                    except (BlockingIOError, ConnectionResetError):
                        break
                    if 0 < len(message) <= KCP_MTU and native_client in (None, sender):
                        native_client = sender
                        output.stats.send_steam(steam, owner, message)
                for peer, message in steam_packets(steam, RACE_CHANNEL):
                    if native_client is not None and peer == owner and 0 < len(message) <= KCP_MTU:
                        output.stats.send_udp(link, owner, message, native_client)
                if now >= next_refresh:
                    if steam.lobby_owner(lobby) != owner:
                        raise SteamRelayError('The original Expand host left the lobby.')
                    output.publish_status(steam, (owner,))
                    next_refresh = now + 0.25
                time.sleep(PUMP_INTERVAL)
    finally:
        # Steam can transfer ownership to a guest if the original PC disappears.
        # No guest runs the race server, so prevent further search results.
        if identity is not None and steam.lobby_owner(lobby) == steam.steam_id:
            steam.set_joinable(lobby, False)
        if connected_peer is not None:
            steam.close_peer(connected_peer)
        steam.leave_lobby(lobby)


def join_with_recovery(dll_path, lobby, expected_fingerprint, output, stop, selection=None, seats=1):
    # On timeout join() closes only our peer and leaves the lobby. Exit the API
    # context as well, so the next attempt starts with fresh Steam interfaces.
    # The supervisor's original 60 s deadline covers both attempts together.
    target = None
    for timeout in (10, 25):
        if stop.is_set():
            raise InterruptedError
        try:
            with SteamApi(dll_path) as steam:
                return join(steam, lobby, expected_fingerprint, output, stop, selection, seats,
                            welcome_timeout=timeout, retry_target=target)
        except WelcomeTimeout as error:
            if target is not None or error.target is None or output.ready:
                raise
            target = error.target
        # Allow several host membership polls (250 ms) to retire the old link.
        # The next join revalidates the destination and generates a fresh nonce.
        output.stats.admission['retries'] += 1
        output.publish_recovery()
        if stop.wait(1):
            raise InterruptedError


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--steam-dll', type=Path, required=True)
    parser.add_argument('--ready', type=Path)
    parser.add_argument('--status', type=Path)
    modes = parser.add_subparsers(dest='mode', required=True)
    host = modes.add_parser('host')
    host.add_argument('--kcp-port', type=parse_port, required=True)
    host.add_argument('--fingerprint', type=parse_fingerprint, required=True)
    host.add_argument('--join-data-file', type=Path, required=True)
    host.add_argument('--public', action='store_true')
    guest = modes.add_parser('join')
    guest.add_argument('--lobby-id', type=parse_id, required=True)
    guest.add_argument('--fingerprint', type=parse_fingerprint)
    guest.add_argument('--selection', type=parse_fingerprint)
    guest.add_argument('--seats', type=int, choices=range(1, 5), default=1)
    modes.add_parser('discover')
    arguments = parser.parse_args(argv)
    if arguments.mode == 'discover':
        try:
            with SteamApi(arguments.steam_dll, networking=False) as steam:
                results = discover(steam, Event())
            print(json.dumps(results, separators=(',', ':')))
            return 0
        except (OSError, ValueError, SteamRelayError):
            print('Steam could not search for public rooms.', file=sys.stderr)
            return 1
    if arguments.ready is None:
        parser.error('--ready is required for hosting and joining')
    paths = [path for path in (arguments.ready, arguments.status) if path is not None]
    if len(set(paths)) != len(paths) or any(path.exists() or not path.is_absolute() for path in paths):
        print('Expand Steam relay needs fresh, distinct absolute status paths.', file=sys.stderr)
        return 1
    output = Output(arguments.ready, arguments.status)
    stop = Event()
    commands = Queue(8)
    Thread(target=read_commands, args=(sys.stdin, stop, commands), daemon=True).start()
    try:
        if arguments.mode == 'host':
            with SteamApi(arguments.steam_dll) as steam:
                code = read_code(arguments.join_data_file, arguments.fingerprint, arguments.kcp_port, stop)
                serve(steam, arguments.fingerprint, arguments.kcp_port, code, output, stop, commands, arguments.public)
        else:
            join_with_recovery(arguments.steam_dll, arguments.lobby_id, arguments.fingerprint, output,
                               stop, arguments.selection, arguments.seats)
    except InterruptedError:
        return 0
    except WelcomeTimeout:
        return WELCOME_TIMEOUT_EXIT
    except SteamRelayError as error:
        print(error, file=sys.stderr)
        return 1
    except (OSError, ValueError):
        # Runtime data may include credentials. Never echo paths, packets or input values.
        print('Expand Steam relay encountered invalid room data or a system error.', file=sys.stderr)
        return 1
    finally:
        output.finish()
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
