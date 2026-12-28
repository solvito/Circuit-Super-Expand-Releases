"""The Windows Steam flat ABI shipped with the supported Circuit Superstars build."""

from __future__ import annotations

import ctypes as abi
import os
import time
import unicodedata


APP_ID = 1097130
CONTROL_CHANNEL = 61
RACE_CHANNEL = 62
FRIENDS_ONLY = 1
PUBLIC = 2
WORLDWIDE = 3
EQUAL = 0
MAX_RESULTS = 50
# Steam EPersonaState: Online, Busy, Away, Snooze, LookingToTrade, LookingToPlay.
# Game activity is independent of presence. Treat unknown states as unavailable.
ONLINE_PERSONA_STATES = frozenset((1, 2, 3, 4, 5, 6))
MAX_INVITE_FRIENDS = 40


class SteamRelayError(RuntimeError):
    pass


class LobbyCreated(abi.Structure):
    _pack_ = 8
    _fields_ = [('result', abi.c_int), ('lobby', abi.c_uint64)]


class LobbyEntered(abi.Structure):
    _pack_ = 8
    _fields_ = [('lobby', abi.c_uint64), ('permissions', abi.c_uint32),
                ('locked', abi.c_bool), ('response', abi.c_uint32)]


class LobbyMatchList(abi.Structure):
    _fields_ = [('count', abi.c_uint32)]


class PeerState(abi.Structure):
    _pack_ = 8
    _fields_ = [('active', abi.c_uint8), ('connecting', abi.c_uint8),
                ('error', abi.c_uint8), ('using_relay', abi.c_uint8),
                ('queued_bytes', abi.c_int), ('queued_packets', abi.c_int),
                ('remote_ip', abi.c_uint32), ('remote_port', abi.c_uint16)]


def steam_launch_context(environment=None):
    environment = os.environ if environment is None else environment
    app_ids = [environment[key] for key in ('SteamAppId', 'SteamGameId') if environment.get(key)]
    return bool(app_ids) and all(app_id == str(APP_ID) for app_id in app_ids)


class SteamApi:
    """Use legacy Steam P2P with relay enabled, as exported by the owned game DLL."""

    def __init__(self, dll_path, *, networking=True):
        if os.name != 'nt' or abi.sizeof(abi.c_void_p) != 8 or not steam_launch_context():
            raise SteamRelayError('Start Circuit Superstars with Steam Play and load Expand.')
        if not dll_path.is_absolute() or dll_path.name.lower() != 'steam_api64.dll' or not dll_path.is_file():
            raise SteamRelayError('The verified Circuit Superstars Steam library is missing.')
        if (dll_path.parent / 'steam_appid.txt').exists() or os.path.exists('steam_appid.txt'):
            raise SteamRelayError('Steam relay requires the real game launch context.')
        try:
            self._dll = abi.CDLL(str(dll_path))
            self._bind()
        except (OSError, AttributeError):
            raise SteamRelayError('The installed game Steam library is incompatible.') from None
        if not self._init():
            raise SteamRelayError('Steam could not initialize Circuit Superstars for Expand.')
        try:
            self._connect_interfaces(networking=networking)
        except Exception:
            self._shutdown()
            raise

    def _export(self, name, returns, *arguments):
        function = getattr(self._dll, name)
        function.restype = returns
        function.argtypes = arguments
        return function

    def _method(self, name, returns, *arguments):
        return self._export('SteamAPI_ISteam' + name, returns, abi.c_void_p, *arguments)

    def _bind(self):
        flag, number, word = abi.c_bool, abi.c_int, abi.c_uint32
        identifier, pointer, string = abi.c_uint64, abi.c_void_p, abi.c_char_p
        self._init = self._export('SteamAPI_Init', flag)
        self._shutdown = self._export('SteamAPI_Shutdown', None)
        self._pump = self._export('SteamAPI_RunCallbacks', None)
        self._steam_pipe = self._export('SteamAPI_GetHSteamPipe', number)
        self._steam_user = self._export('SteamAPI_GetHSteamUser', number)
        self._client_interface = self._export('SteamInternal_CreateInterface', pointer, string)
        self._get_interface = {
            name: self._method('Client_GetISteam' + name, pointer, number, number, string)
            for name in ('User', 'Apps', 'Matchmaking', 'Networking', 'Friends')
        }
        self._get_utils = self._method('Client_GetISteamUtils', pointer, number, string)
        self._app_id = self._method('Utils_GetAppID', word)
        self._logged_on = self._method('User_BLoggedOn', flag)
        self._owns_app = self._method('Apps_BIsSubscribedApp', flag, word)
        self._get_steam_id = self._method('User_GetSteamID', identifier)
        self._completed = self._method('Utils_IsAPICallCompleted', flag, identifier, abi.POINTER(flag))
        self._result = self._method('Utils_GetAPICallResult', flag, identifier, pointer, number, number, abi.POINTER(flag))
        self._create = self._method('Matchmaking_CreateLobby', identifier, number, number)
        self._set_type = self._method('Matchmaking_SetLobbyType', flag, identifier, number)
        self._filter_string = self._method('Matchmaking_AddRequestLobbyListStringFilter', None, string, string, number)
        self._filter_distance = self._method('Matchmaking_AddRequestLobbyListDistanceFilter', None, number)
        self._filter_count = self._method('Matchmaking_AddRequestLobbyListResultCountFilter', None, number)
        self._list = self._method('Matchmaking_RequestLobbyList', identifier)
        self._by_index = self._method('Matchmaking_GetLobbyByIndex', identifier, number)
        self._join = self._method('Matchmaking_JoinLobby', identifier, identifier)
        self._leave = self._method('Matchmaking_LeaveLobby', None, identifier)
        self._make_joinable = self._method('Matchmaking_SetLobbyJoinable', flag, identifier, flag)
        self._set_lobby_data = self._method('Matchmaking_SetLobbyData', flag, identifier, string, string)
        self._get_lobby_data = self._method('Matchmaking_GetLobbyData', string, identifier, string)
        self._request_lobby_data = self._method('Matchmaking_RequestLobbyData', flag, identifier)
        self._get_owner = self._method('Matchmaking_GetLobbyOwner', identifier, identifier)
        self._member_count = self._method('Matchmaking_GetNumLobbyMembers', number, identifier)
        self._get_member = self._method('Matchmaking_GetLobbyMemberByIndex', identifier, identifier, number)
        self._invite = self._method('Matchmaking_InviteUserToLobby', flag, identifier, identifier)
        self._friend_relationship = self._method('Friends_GetFriendRelationship', number, identifier)
        self._friend_count = self._method('Friends_GetFriendCount', number, number)
        self._friend_by_index = self._method('Friends_GetFriendByIndex', identifier, number, number)
        self._friend_state = self._method('Friends_GetFriendPersonaState', number, identifier)
        self._friend_name = self._method('Friends_GetFriendPersonaName', string, identifier)
        self._allow_relay = self._method('Networking_AllowP2PPacketRelay', flag, flag)
        self._close_peer = self._method('Networking_CloseP2PSessionWithUser', flag, identifier)
        self._peer_state = self._method('Networking_GetP2PSessionState', flag, identifier, abi.POINTER(PeerState))
        self._send_packet = self._method('Networking_SendP2PPacket', flag, identifier, pointer, word, number, number)
        self._available = self._method('Networking_IsP2PPacketAvailable', flag, abi.POINTER(word), number)
        self._read_packet = self._method('Networking_ReadP2PPacket', flag, pointer, word,
                                         abi.POINTER(word), abi.POINTER(identifier), number)
        # A reliable WELCOME carries the full signed tournament catalogue.
        # The broker still enforces the race channel's separate KCP MTU.
        self._packet = abi.create_string_buffer(16384)

    def _connect_interfaces(self, *, networking=True):
        client = self._client_interface(b'SteamClient017')
        pipe, user = self._steam_pipe(), self._steam_user()
        if not client or not pipe or not user:
            raise SteamRelayError('Steam did not supply the game client context.')
        self._interfaces = {
            name: self._get_interface[name](client, user, pipe, version)
            for name, version in (
                ('User', b'SteamUser019'), ('Apps', b'STEAMAPPS_INTERFACE_VERSION008'),
                ('Matchmaking', b'SteamMatchMaking009'), ('Networking', b'SteamNetworking005'),
                ('Friends', b'SteamFriends015'),
            )
            if networking or name != 'Networking'
        }
        self._utils = self._get_utils(client, pipe, b'SteamUtils009')
        if not self._utils or not all(self._interfaces.values()):
            raise SteamRelayError('Steam did not supply the required game interfaces.')
        self._match = self._interfaces['Matchmaking']
        self._net = self._interfaces.get('Networking')
        if (self._app_id(self._utils) != APP_ID or not self._logged_on(self._interfaces['User'])
                or not self._owns_app(self._interfaces['Apps'], APP_ID)):
            raise SteamRelayError('Steam relay requires an online Steam account that owns Circuit Superstars.')
        self.steam_id = self._get_steam_id(self._interfaces['User'])
        if not self.steam_id or (networking and not self._allow_relay(self._net, True)):
            raise SteamRelayError('Steam did not enable its relay fallback for Expand.')

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self._shutdown()

    def pump(self):
        self._pump()

    def _wait_result(self, call, result, callback, stop):
        if not call:
            raise SteamRelayError('Steam refused the lobby request.')
        failed = abi.c_bool()
        deadline = time.monotonic() + 25
        while not stop.is_set() and time.monotonic() < deadline:
            if self._completed(self._utils, call, abi.byref(failed)):
                if failed.value or not self._result(self._utils, call, abi.byref(result), abi.sizeof(result),
                                                    callback, abi.byref(failed)) or failed.value:
                    raise SteamRelayError('Steam could not complete the lobby request.')
                return result
            self.pump()
            stop.wait(0.01)
        if stop.is_set():
            raise InterruptedError
        raise SteamRelayError('Steam did not answer the lobby request in time.')

    def create_lobby(self, stop):
        # Start unlisted, including for public hosts while their game connects.
        result = self._wait_result(self._create(self._match, FRIENDS_ONLY, 12), LobbyCreated(), 513, stop)
        if result.result != 1 or not result.lobby:
            raise SteamRelayError('Steam could not create an Expand room.')
        return result.lobby

    def make_public(self, lobby):
        return self._set_type(self._match, lobby, PUBLIC)

    def find_lobbies(self, key, value, stop):
        # Each request consumes the filters. Keep other versions visible for
        # diagnosis, but never ask Steam for unrelated Circuit Superstars rooms.
        self._filter_string(self._match, key, value, EQUAL)
        self._filter_distance(self._match, WORLDWIDE)
        self._filter_count(self._match, MAX_RESULTS)
        result = self._wait_result(self._list(self._match), LobbyMatchList(), 510, stop)
        return [self._by_index(self._match, i) for i in range(min(result.count, MAX_RESULTS))]

    def join_lobby(self, lobby, stop):
        result = self._wait_result(self._join(self._match, lobby), LobbyEntered(), 504, stop)
        if result.response != 1 or result.lobby != lobby:
            raise SteamRelayError('Steam could not join the Expand room. Ask the host for a fresh invite.')

    def leave_lobby(self, lobby):
        self._leave(self._match, lobby)

    def set_joinable(self, lobby, joinable):
        return self._make_joinable(self._match, lobby, joinable)

    def set_lobby_data(self, lobby, key, value):
        return self._set_lobby_data(self._match, lobby, key, value)

    def lobby_data(self, lobby, key):
        return self._get_lobby_data(self._match, lobby, key)

    def request_lobby_data(self, lobby):
        return self._request_lobby_data(self._match, lobby)

    def lobby_owner(self, lobby):
        return self._get_owner(self._match, lobby)

    def members(self, lobby):
        count = self._member_count(self._match, lobby)
        return {self._get_member(self._match, lobby, index) for index in range(min(count, 12))} - {0}

    def invite_friend(self, lobby, peer):
        # A friend may have signed out since the host opened the invite menu.
        interface = self._interfaces['Friends']
        return (self._friend_relationship(interface, peer) == 3
                and self._friend_state(interface, peer) in ONLINE_PERSONA_STATES
                and self._invite(self._match, lobby, peer))

    def friends(self):
        interface = self._interfaces['Friends']
        immediate = 4
        count = self._friend_count(interface, immediate)
        friends = []
        for index in range(count):
            peer = self._friend_by_index(interface, index, immediate)
            if peer and self._friend_state(interface, peer) in ONLINE_PERSONA_STATES:
                raw_name = self._friend_name(interface, peer) or b''
                name = ''.join(character for character in raw_name.decode('utf-8', 'replace')
                               if character not in '<>' and not unicodedata.category(character).startswith('C'))
                friends.append({'steamId': str(peer), 'name': name.strip()[:50] or 'Steam friend'})
                if len(friends) == MAX_INVITE_FRIENDS:
                    break
        return sorted(friends, key=lambda friend: (friend['name'].casefold(), friend['steamId']))

    def close_peer(self, peer):
        self._close_peer(self._net, peer)

    def forwarding_state(self, peer):
        state = PeerState()
        if self._peer_state(self._net, peer, abi.byref(state)) and state.active:
            return bool(state.using_relay), state.queued_packets, state.queued_bytes
        return None

    def send(self, peer, data, channel):
        # KCP carries its own reliability. Reliable Steam packets are only for admission control.
        send_type = 2 if channel == CONTROL_CHANNEL else 1
        return self._send_packet(self._net, peer, data, len(data), send_type, channel)

    def receive(self, channel):
        size = abi.c_uint32()
        if not self._available(self._net, abi.byref(size), channel):
            return None
        oversized = size.value > abi.sizeof(self._packet)
        peer = abi.c_uint64()
        if not self._read_packet(self._net, self._packet, abi.sizeof(self._packet),
                                 abi.byref(size), abi.byref(peer), channel):
            return None
        return peer.value, b'' if oversized else self._packet[:size.value]
