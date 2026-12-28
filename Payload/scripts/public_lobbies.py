"""Public listings contain display metadata only. Admission still uses a verified room code."""
import json
import re
import secrets
import threading
import time


CAPACITY = 12
FIELDS = {'host', 'version', 'players', 'capacity', 'fingerprint', 'roomId'}
IDENTITY = FIELDS - {'players'}


def valid_event(value):
    return (isinstance(value, str) and 1 <= len(value) <= 48 and value.isprintable()
            and value == value.strip() and len(json.dumps(value)) <= 240)


def validate_listing(listing):
    """Validate untrusted discovery data before caching it or presenting it to Unity."""
    if (not isinstance(listing, dict) or set(listing) - {'event', 'phase'} != FIELDS
            or listing.get('phase', 'room') not in ('room', 'racing')
            or ('event' in listing and not valid_event(listing['event']))):
        raise ValueError('Unexpected public room fields.')
    host = listing['host']
    if (not isinstance(host, str) or not 1 <= len(host) <= 25 or not host.isprintable()
            or host != host.strip() or not isinstance(listing['version'], str)
            or not re.fullmatch(r'[0-9A-Za-z.-]{3,49}', listing['version'])
            or type(listing['capacity']) is not int or listing['capacity'] != CAPACITY
            or type(listing['players']) is not int or not 1 <= listing['players'] <= CAPACITY
            or not isinstance(listing['fingerprint'], str) or not re.fullmatch('[0-9a-f]{64}', listing['fingerprint'])
            or not isinstance(listing['roomId'], str) or not re.fullmatch('[0-9a-f]{32}', listing['roomId'])):
        raise ValueError('Invalid public room details.')
    return dict(listing)


def match_selection(selected, current):
    """A race can start or end between a browser refresh and a click."""
    current = validate_listing(current)
    if (any(current[key] != selected[key] for key in IDENTITY)
            or current['players'] >= current['capacity']):
        raise ValueError('This room changed or filled up. Refresh the room list.')


class HostListing:
    """Keep the same public room visible while its native tournament changes scenes."""

    def __init__(self, host, version, room_id, fingerprint):
        self.details = dict(host=host, version=version, roomId=room_id, fingerprint=fingerprint, capacity=CAPACITY)
        self.active = False
        self.drivers = 0
        self.waiting = 0
        self.event = None
        self.phase = 'room'
        self.last_status = None

    def update(self, server, client, *, ready, start_pending=False):
        # A client must have joined the host's server before its first listing.
        # GameState and scene readiness can subsequently vanish during a load.
        if not self.active and not ready:
            return None
        if any(s and (s.get('status') != 'running' or s.get('phase') in ('stopping', 'stopped'))
               for s in (server, client)) or (server and server.get('serverActive') is not True):
            self.active = False
            return None
        if server:
            self.active = True
            self.last_status = time.monotonic()
            in_room = (server.get('phase') == 'room' and server.get('stateValid') is True
                       and server.get('transitioning') is False and not start_pending)
            self.phase = 'room' if in_room else 'racing'
            # Accepted drivers survive native registry rebuilds. The separate
            # waiting count reserves all split-screen seats, even before spawn.
            drivers = server.get('acceptedDriverCount')
            if drivers is None:
                drivers = server.get('playerCount')
            if type(drivers) is not int or not 0 <= drivers <= CAPACITY:
                return None
            if drivers or in_room:
                self.drivers = drivers
            self.waiting = server.get('waitingDrivers', 0)
        elif self.last_status is None or time.monotonic() - self.last_status > 60:
            # The controller separately closes on either process exiting.
            # Bridge a loading stall for at most one server lease.
            return None
        if type(self.waiting) is not int or self.waiting < 0 or not self.drivers:
            return None
        count = self.drivers + self.waiting
        if count >= CAPACITY:
            return None
        if client and (self.phase == 'room' or valid_event(client.get('roomEvent'))):
            self.event = client.get('roomEvent')
        listing = dict(self.details, phase=self.phase, players=count)
        if valid_event(self.event):
            listing['event'] = self.event
        return listing


class Browser:
    """One bounded search per transport, scoped to a single authenticated menu.

    Steam searches can exceed the HTTP deadline. A poll only reads a snapshot.
    Neither Steam lobby IDs nor network addresses cross into the menu.
    """
    lifetime = 45

    def __init__(self, root, game_directory, mode, version, fingerprint):
        self.root, self.directory, self.mode = root, game_directory, mode
        self.version, self.fingerprint = version, fingerprint
        self._lock = threading.Lock()
        self._rooms = {}
        self._pending = False
        self._finished = None
        self._error = None

    def _reason(self, listing):
        if listing['version'] != self.version:
            return 'version'
        if listing['fingerprint'] != self.fingerprint:
            return 'content'
        if listing['players'] >= listing['capacity']:
            return 'full'
        return None

    def wait_for_search(self, stopping):
        # The menu blocks new searches once a join starts. Wait on its worker
        # thread for any already launched discovery process to exit.
        deadline = time.monotonic() + 26  # discover() has a 25-second limit
        while not stopping.is_set():
            with self._lock:
                if not self._pending:
                    return
            if time.monotonic() >= deadline:
                raise ValueError('Steam room search is still running. Try joining again.')
            stopping.wait(.05)

    def poll(self, refresh=False):
        with self._lock:
            age = time.monotonic() - self._finished if self._finished is not None else self.lifetime
            if age >= self.lifetime:
                self._rooms.clear()
            if not self._pending and (age >= self.lifetime or (refresh and age >= 1)):
                self._pending = True
                self._error = None
                threading.Thread(target=self._search, name='Expand room search', daemon=True).start()
            rooms = [dict(id=key, host=row['host'], version=row['version'], players=row['players'],
                          capacity=row['capacity'], reason=self._reason(row), event=row.get('event'),
                          phase=row.get('phase', 'room'))
                     for key, (row, _) in self._rooms.items()]
            rooms.sort(key=lambda r: (r['reason'] is not None, r['host'].casefold(), r['id']))
            return dict(networkMode=self.mode, rooms=rooms, searching=self._pending, error=self._error)

    def _search(self):
        found = {}
        error = None
        try:
            if self.mode == 'steam':
                import steam_room_transport
                results = steam_room_transport.discover(self.root, self.directory)
            else:
                import lan_lobby_discovery
                results = lan_lobby_discovery.discover()
            for metadata, target in results:
                try:
                    row = validate_listing(metadata)
                except ValueError:
                    continue
                found.setdefault(row['roomId'], (row, target))
                if len(found) >= 50:
                    break
        except Exception:
            # Never expose peer data, broker output or local paths in a menu error.
            error = ('Steam search failed. Check Steam is online and refresh.' if self.mode == 'steam'
                     else 'LAN search failed. Check your network connection and refresh.')
        with self._lock:
            # Reuse an opaque button ID only if it still identifies the same
            # endpoint and identity. Seats, event and race phase may change.
            previous = {row['roomId']: (key, row, target) for key, (row, target) in self._rooms.items()}
            self._rooms = {}
            if not error:
                for room, (row, target) in found.items():
                    old = previous.get(room)
                    same = old and old[2] == target and all(row[k] == old[1][k] for k in IDENTITY)
                    self._rooms[old[0] if same else secrets.token_hex(16)] = row, target
            self._pending = False
            self._finished = time.monotonic()
            self._error = error

    def select(self, key, seats=1):
        with self._lock:
            if (not isinstance(key, str) or key not in self._rooms
                    or time.monotonic() - self._finished >= self.lifetime):
                raise ValueError('Room no longer listed. Refresh the room list.')
            row, target = self._rooms[key]
        if self._reason(row):
            raise ValueError('This room is full or requires a different Expand version or content.')
        if type(seats) is not int or not 1 <= seats <= 4 or row['players'] + seats > row['capacity']:
            raise ValueError('There are too few places for your local drivers.')
        if self.mode == 'steam':
            import steam_room_transport as steam
            return row, steam.PREFIX + steam.lobby_id(target)
        import lan_lobby_discovery
        import private_room_codes
        try:
            current, code = lan_lobby_discovery.resolve(target)
            match_selection(row, current)
            if current['players'] + seats > current['capacity']:
                raise ValueError('Not enough seats.')
            decoded = private_room_codes.decode(code)
            if (not decoded.get('nativeSetup') or decoded['roomId'] != row['roomId']
                    or decoded['contentFingerprint'] != row['fingerprint']):
                raise ValueError('Different room.')
        except (OSError, ValueError, RuntimeError):
            raise ValueError('This LAN room is no longer available. Refresh the room list.') from None
        return row, code
