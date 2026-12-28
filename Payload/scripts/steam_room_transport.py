"""Search or connect to Steam rooms from the supervised Expand game menu."""
from __future__ import annotations

import hashlib
import json
import os
import re
import subprocess
import sys
import time

from public_lobbies import IDENTITY, validate_listing


APP_ID = '1097130'
STEAM_DLL = 'circuit-superstars_Data/Plugins/x86_64/steam_api64.dll'
PREFIX = 'CSEST1:'
# A private broker exit code communicates this specific phase without exposing
# Steam IDs, lobby metadata or the admission payload through stderr.
WELCOME_TIMEOUT_EXIT = 17
LOBBY_ID = re.compile(r'[1-9][0-9]{0,19}\Z', re.ASCII)
FINGERPRINT = re.compile(r'[0-9a-f]{64}\Z', re.ASCII)


def enabled(environment=None):
    env = os.environ if environment is None else environment
    ids = [env.get(key) for key in ('SteamAppId', 'SteamGameId') if env.get(key)]
    return env.get('CSE_STEAM_EXPAND') == '1' and bool(ids) and all(value == APP_ID for value in ids)


def lobby_id(value):
    if not isinstance(value, str) or not LOBBY_ID.fullmatch(value) or int(value) > (1 << 64) - 1:
        raise ValueError('Invalid Expand Steam lobby ID.')
    return value


def launch_invitation():
    value = os.environ.get('CSE_STEAM_EXPAND_LOBBY')
    return PREFIX + lobby_id(value) if enabled() and value else None


def _broker_args(root, game_directory):
    if not enabled():
        raise ValueError('Start Circuit Superstars with Steam Play and load Expand to use Steam rooms.')
    library = game_directory / STEAM_DLL
    script = root / 'scripts' / 'steam_relay_broker.py'
    if not script.is_file() or not library.is_file():
        raise ValueError('The Steam room broker or the owned Steam API library is missing.')
    return [sys.executable, str(script), '--steam-dll', str(library)]


def discover(root, game_directory):
    """Run one Steam search in isolation, without joining or requesting a code."""
    args = _broker_args(root, game_directory) + ['discover']
    try:
        result = subprocess.run(args, cwd=game_directory, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                stderr=subprocess.DEVNULL, timeout=25, shell=False,
                                creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    except subprocess.TimeoutExpired:
        raise ValueError('Steam search timed out. Refresh the room list to try again.') from None
    if result.returncode or len(result.stdout) > 65536:
        raise ValueError('Steam search failed. Check that Steam is online and refresh the room list.')
    try:
        rows = json.loads(result.stdout)
        if not isinstance(rows, list) or len(rows) > 50:
            raise ValueError
        return [(validate_listing(row), lobby_id(lobby)) for row, lobby in rows]
    except (TypeError, ValueError, RecursionError):
        raise ValueError('Steam returned invalid room details. Refresh the room list.') from None


def listing_token(listing):
    # Bind the click to the advertised host and build. Race settings and seats can change
    # during a join. Keep the driver's name out of the process command line.
    identity = {key: listing[key] for key in IDENTITY}
    return hashlib.sha256(json.dumps(identity, sort_keys=True).encode('ascii')).hexdigest()


class SteamRoomTransport:
    def __init__(self, root, game_directory, session, role, *, lobby=None, port=None, fingerprint=None,
                 invitation=None, public=False, expected_listing=None, seats=1):
        args = _broker_args(root, game_directory)
        self.ready = session / 'steam-relay-ready.json'
        self.status_file = session / 'steam-relay-status.json'
        self.credential = session / 'steam-relay-invitation.txt' if role == 'host' else None
        if self.ready.exists() or (self.credential is not None and self.credential.exists()):
            raise ValueError('Steam room files already exist for this session.')
        self.lobby = lobby
        self.port = port
        self.fingerprint = fingerprint
        self.role = role
        self.public = public
        self._listing = None
        self._joining_public = expected_listing is not None
        args.extend(['--ready', str(self.ready), '--status', str(self.status_file), role])
        if role == 'host':
            args.extend(['--kcp-port', str(port), '--fingerprint', fingerprint,
                         '--join-data-file', str(self.credential)])
            if public:
                args.append('--public')
        else:
            args.extend(['--lobby-id', lobby_id(lobby)])
            if expected_listing is not None:
                args.extend(['--selection', listing_token(validate_listing(expected_listing))])
                if type(seats) is not int or not 1 <= seats <= 4:
                    raise ValueError('Choose one to four local drivers.')
                if seats > 1:
                    args.extend(['--seats', str(seats)])
        try:
            if role == 'host':
                self._publish(invitation)
            self.process = subprocess.Popen(
                args, cwd=game_directory, stdin=subprocess.PIPE, stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL, shell=False, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        except BaseException:
            if self.credential is not None:
                self.credential.unlink(missing_ok=True)
            raise

    def _publish(self, invitation):
        # Publish the signed admission payload only to the supervised local broker.
        # It sends this to the authenticated lobby peer, never into lobby metadata.
        staging = self.credential.with_suffix('.tmp')
        try:
            with staging.open('xb') as output:
                output.write(invitation.encode('ascii'))
            staging.replace(self.credential)
        finally:
            staging.unlink(missing_ok=True)

    def wait_ready(self, stopping, timeout=60, *, on_retry=None):
        deadline = time.monotonic() + timeout
        while not stopping.wait(0.1):
            self.check()
            if on_retry is not None and self.status().get('retryingJoin') is True:
                on_retry()
                on_retry = None
            try:
                with self.ready.open('rb') as stream:
                    raw = stream.read(16385)
            except (FileNotFoundError, PermissionError):
                # Windows can briefly deny reads while the broker publishes by rename.
                pass
            else:
                self.ready.unlink(missing_ok=True)
                if len(raw) > 16384:
                    raise ValueError('Steam room readiness data exceeds its limit.')
                value = json.loads(raw)
                self._validate_ready(value)
                self._joining_public = False
                return value
            if time.monotonic() >= deadline:
                raise TimeoutError('Steam did not open the room in time. Check that both players are online in Steam.')
        return None

    def _validate_ready(self, value):
        if not isinstance(value, dict):
            raise ValueError('Invalid Steam room readiness data.')
        lobby = lobby_id(value.get('lobbyId'))
        fingerprint = value.get('fingerprint')
        port = value.get('listenPort')
        if (not isinstance(fingerprint, str) or not FINGERPRINT.fullmatch(fingerprint)
                or type(port) is not int or not 1024 <= port <= 65535):
            raise ValueError('The Steam broker returned an invalid connection.')
        if self.role == 'host':
            if port != self.port or fingerprint != self.fingerprint:
                raise ValueError('The Steam lobby does not match this race server.')
        elif lobby != self.lobby or not isinstance(value.get('joinData'), str):
            raise ValueError('The Steam broker returned a different room.')

    def check(self):
        result = self.process.poll()
        if result is not None:
            if self.role == 'join' and result == WELCOME_TIMEOUT_EXIT:
                raise ValueError('No Steam reply from the host after reconnecting. Try joining the room again.')
            if self._joining_public:
                raise ValueError('The public Steam room changed or is unavailable. Refresh the room list.')
            raise ValueError('The Steam room connection closed. Check that Steam is online and you launched the Expand edition.')

    def status(self):
        try:
            with self.status_file.open('rb') as stream:
                raw = stream.read(16385)
            if len(raw) <= 16384:
                value = json.loads(raw)
                if isinstance(value, dict):
                    return value
        except (OSError, ValueError):
            pass
        return {}

    def command(self, body):
        self.check()
        self.process.stdin.write(json.dumps(body).encode('ascii') + b'\n')
        self.process.stdin.flush()

    def update_listing(self, listing):
        if self.role != 'host' or not self.public:
            raise ValueError('Only public Steam hosts can publish a room.')
        if listing is not None:
            listing = validate_listing(listing)
        if listing != self._listing:
            self.command({'command': 'listing', 'listing': listing})
            self._listing = listing

    def invite(self, account, request_id):
        self.command({'command': 'invite', 'steamId': lobby_id(account), 'requestId': request_id})

    def friends(self, request_id, closing):
        self.command({'command': 'friends', 'requestId': request_id})
        deadline = time.monotonic() + 3
        while not closing.wait(.04):
            status = self.status()
            if status.get('friendsRequest') == request_id:
                return status.get('friends', [])
            self.check()
            if time.monotonic() >= deadline:
                raise ValueError('Steam did not return the friends list in time. Open the invite menu again.')
        return []

    def close(self):
        try:
            if self.process.stdin is not None:
                self.process.stdin.close()
            try:
                self.process.wait(timeout=3)
            except subprocess.TimeoutExpired:
                self.process.terminate()
                try:
                    self.process.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    self.process.kill()
                    self.process.wait()
        finally:
            self.ready.unlink(missing_ok=True)
            self.status_file.unlink(missing_ok=True)
            if self.credential is not None:
                self.credential.unlink(missing_ok=True)
