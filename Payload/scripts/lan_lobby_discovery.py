"""Local IPv4 public rooms. Only an explicit Join fetches a room credential.

Each scan asks once per LAN and retries once. A small unicast answer contains
the listing and an opaque cookie bound to the browser's source IP. Only a
browser that received the answer can request the larger signed catalogue.
"""
from __future__ import annotations

from contextlib import ExitStack
import ctypes
from dataclasses import dataclass
import hmac
import ipaddress
import json
import secrets
import select
import socket
import struct
import threading
import time

import private_host_network
import private_room_codes
from public_lobbies import validate_listing


PORT = 39779
_LISTEN = ''
# Keep unauthenticated responses smaller than the probe to avoid amplification.
_QUERY = b'CSE-LAN-1?'.ljust(896, b'\0')
_OFFER = b'CSE-LAN-1!'
_JOIN = b'CSE-LAN-1+'
_PART = b'CSE-LAN-1='
_NONCE = 16
_CHUNK = 1024
_MAX_PARTS = 1 + (private_room_codes.MAX_CATALOGUE_CODE_LENGTH + _CHUNK - 1) // _CHUNK
_RETRY = .4
_STALE = 'This LAN room is no longer available. Refresh the list and try again.'


def _interfaces():
    """Return private IPv4 interfaces in route preference order, without DNS or probing."""
    if not hasattr(ctypes, 'WinDLL'):
        return []
    # Windows IP Helper MIB_IPADDRTABLE: count followed by MIB_IPADDRROWs.
    # Address and subnet mask are already in network order.
    api = ctypes.WinDLL('iphlpapi.dll')
    data = ctypes.create_string_buffer(65536)
    size = ctypes.c_ulong(len(data))
    if api.GetIpAddrTable(data, ctypes.byref(size), False):
        return []
    best = ctypes.c_ulong()
    # Local route-table lookup only. No packet is sent to this documentation address.
    api.GetBestInterface(ctypes.c_ulong(int.from_bytes(socket.inet_aton('192.0.2.1'), 'little')),
                         ctypes.byref(best))
    rows = []
    row = struct.Struct('<4sI4s10xH')
    for index in range(struct.unpack_from('<I', data)[0]):
        addr, adapter, mask, flags = row.unpack_from(data, 4 + index * row.size)
        if flags & (0x0008 | 0x0040):  # disconnected or deleted
            continue
        try:
            ip = private_host_network.lan_ipv4(socket.inet_ntoa(addr))
            interface = ipaddress.IPv4Interface((ip, socket.inet_ntoa(mask)))
            network = interface.network
            private_host_network.lan_ipv4(str(network.network_address))
            private_host_network.lan_ipv4(str(network.broadcast_address))
        except ValueError:
            continue
        if network.prefixlen <= 30 and _on_lan(ip, network):
            rows.append((adapter != best.value, interface))
    return [interface for _, interface in sorted(rows)]


def local_addresses():
    try:
        return [str(interface.ip) for interface in _interfaces()]
    except OSError:
        return []


def _on_lan(address, network):
    ip = ipaddress.IPv4Address(address)
    return network.network_address < ip < network.broadcast_address


def _udp():
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        sock.setsockopt(socket.IPPROTO_IP, socket.IP_TTL, 1)
        return sock
    except OSError:
        sock.close()
        raise


class LanAdvertiser:
    """One listener for an explicitly public, local native race server."""
    def __init__(self, address, invitation):
        address = private_host_network.lan_ipv4(address)
        decoded = private_room_codes.decode(invitation)
        if not decoded.get('nativeSetup') or decoded['address'] != address:
            raise ValueError('The public LAN invitation does not match this host.')
        self._network = next((i.network for i in _interfaces() if str(i.ip) == address), None)
        if not self._network:
            raise ValueError('Choose the address of an active LAN adapter on this PC.')
        self._room = decoded['roomId']
        self._fingerprint = decoded['contentFingerprint']
        code = invitation.encode('ascii')
        self._parts = tuple(code[i:i + _CHUNK] for i in range(0, len(code), _CHUNK))
        self._key = secrets.token_bytes(32)
        self._listing = None
        self._stop = threading.Event()
        self._sock = _udp()
        try:
            # A wildcard listener receives subnet broadcasts. Only the selected
            # adapter's subnet is eligible for a unicast reply.
            if hasattr(socket, 'SO_EXCLUSIVEADDRUSE'):
                self._sock.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            self._sock.bind((_LISTEN, PORT))
            self._sock.settimeout(.1)
            self._thread = threading.Thread(target=self._run, daemon=True, name='CSE LAN discovery')
            self._thread.start()
        except (OSError, RuntimeError):
            self._sock.close()
            raise ValueError(f'Cannot advertise on LAN UDP {PORT}. Close other public hosts or host privately.') from None

    def update(self, listing):
        if listing is None:
            self._listing = None
            return
        row = validate_listing(listing)
        if row['roomId'] != self._room or row['fingerprint'] != self._fingerprint:
            raise ValueError('The public LAN listing does not match the running room.')
        self._listing = (json.dumps(row, separators=(',', ':')).encode('ascii'),
                         row['players'] < row['capacity'])

    def close(self):
        self._listing = None
        self._stop.set()
        self._sock.close()
        self._thread.join(timeout=.5)

    def _run(self):
        while not self._stop.is_set():
            try:
                packet, peer = self._sock.recvfrom(1024)
                if not self._listing or peer[1] < 1024 or not _on_lan(peer[0], self._network):
                    continue
                self._answer(packet, peer)
            except OSError:  # timeout, oversized datagram or disconnected client
                continue

    def _answer(self, packet, peer):
        current = self._listing
        if current is None:
            return
        details, open_seats = current
        cookie = hmac.digest(self._key, socket.inet_aton(peer[0]), 'sha256')[:_NONCE]
        if packet.startswith(_QUERY) and len(packet) == len(_QUERY) + _NONCE:
            self._sock.sendto(_OFFER + packet[len(_QUERY):] + cookie + details, peer)
        elif (open_seats and packet.startswith(_JOIN) and len(packet) == len(_JOIN) + 2 * _NONCE
              and hmac.compare_digest(cookie, packet[-_NONCE:])):
            # Keep changing player counts separate so retries can fill a missing
            # part without shifting any of the signed invitation bytes.
            prefix = _PART + packet[len(_JOIN):-_NONCE]
            parts = (details,) + self._parts
            for i, contents in enumerate(parts):
                self._sock.sendto(prefix + bytes((i, len(parts))) + contents, peer)


@dataclass(frozen=True, repr=False)
class _Target:
    local: str
    host: str
    room: str
    fingerprint: str
    cookie: bytes


def _destinations(interface):
    # Some Windows adapters don't loop broadcasts back to the sending machine.
    return (str(interface.network.broadcast_address), str(interface.ip))


def _replies(links, query, prefix):
    for _ in range(2):
        deadline = time.monotonic() + _RETRY
        for sock, (_, destinations) in links.items():
            for address in destinations:
                try:
                    sock.sendto(query, (address, PORT))
                except OSError:
                    continue
        while (remaining := deadline - time.monotonic()) > 0:
            ready, _, _ = select.select(list(links), [], [], remaining)
            for sock in ready:
                try:
                    data, (source, port) = sock.recvfrom(1200)
                except OSError:
                    continue
                interface, _ = links[sock]
                if port == PORT and data.startswith(prefix) and _on_lan(source, interface.network):
                    yield interface, source, data[len(prefix):]


def discover():
    """Return bounded (public listing, private controller target) pairs."""
    found = {}
    nonce = secrets.token_bytes(_NONCE)
    with ExitStack() as sockets:
        links = {}
        for interface in _interfaces()[:32]:
            try:
                sock = sockets.enter_context(_udp())
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
                sock.bind((str(interface.ip), 0))
                sock.setblocking(False)
            except OSError:
                continue
            links[sock] = (interface, _destinations(interface))
        if not links:
            raise ValueError('Connect to a local IPv4 network to browse LAN rooms.')
        for interface, source, data in _replies(links, _QUERY + nonce, _OFFER + nonce):
            try:
                row = validate_listing(json.loads(data[_NONCE:].decode('ascii')))
            except (ValueError, RecursionError):
                continue
            target = _Target(str(interface.ip), source, row['roomId'], row['fingerprint'], data[:_NONCE])
            found[source, target.room] = row, target
            if len(found) == 64:
                break
    return list(found.values())


def resolve(target):
    """Recheck this room at its observed source and obtain the signed join code."""
    if not isinstance(target, _Target):
        raise ValueError(_STALE)
    interface = next((i for i in _interfaces() if str(i.ip) == target.local), None)
    if not interface or not _on_lan(target.host, interface.network):
        raise ValueError(_STALE)
    with _udp() as sock:
        sock.bind((target.local, 0))
        sock.setblocking(False)
        links = {sock: (interface, (target.host,))}
        nonce = secrets.token_bytes(_NONCE)
        parts = {}
        for _, source, data in _replies(links, _JOIN + nonce + target.cookie, _PART + nonce):
            if source != target.host or not 2 < len(data) <= 2 + _CHUNK:
                continue
            index, count = data[:2]
            if count < 2 or not index < count <= _MAX_PARTS:
                continue
            parts[index] = data[2:]
            if all(i in parts for i in range(count)):
                break
        else:
            raise ValueError(_STALE)
    try:
        row = validate_listing(json.loads(parts[0].decode('ascii')))
        code = b''.join(parts[i] for i in range(1, count)).decode('ascii')
        decoded = private_room_codes.decode(code)
        if (decoded.get('nativeSetup') and decoded['address'] == target.host
                and decoded['roomId'] == row['roomId'] == target.room
                and decoded['contentFingerprint'] == row['fingerprint'] == target.fingerprint
                and row['players'] < row['capacity']):
            return row, code
    except (ValueError, RecursionError):
        pass
    raise ValueError(_STALE)
