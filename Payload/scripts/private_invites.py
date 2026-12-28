"""Portable bearer invitations for PC-hosted private rooms; no directory service.

The versioned code contains a numeric endpoint and admission secret. Decoding
derives player-admission credentials, never host ownership. Hosts must create
and retain a separate 256-bit owner token. This module performs no networking,
process launches, file writes, logging or command-line printing.
"""
from __future__ import annotations

import base64
import binascii
import hashlib
import hmac
import ipaddress
import re
import secrets
import struct

PREFIX = 'CSE1:'
ROOM_DOMAIN = b'CSE-INVITE-ROOM-1\n'
SIGNING_DOMAIN = b'CSE-INVITE-SIGNING-1\n'
_ENCODING = re.compile(r'[A-Za-z0-9_-]+\Z', re.ASCII)
_ADDRESS_BYTES = {0x11: 4, 0x12: 16}


def _endpoint(address, port):
    if not isinstance(address, str) or '%' in address:
        raise ValueError('Invitation endpoint must be a numeric IP address without a zone.')
    try:
        parsed = ipaddress.ip_address(address)
    except ValueError:
        raise ValueError('Invitation endpoint must be a numeric IP address.') from None
    # IPv4-mapped IPv6 must obey the same host-address restrictions as IPv4.
    host = parsed.ipv4_mapped if isinstance(parsed, ipaddress.IPv6Address) else parsed
    host = host or parsed
    if (parsed.is_unspecified or parsed.is_multicast
            or (isinstance(parsed, ipaddress.IPv6Address) and parsed.is_link_local)
            or host.is_unspecified or host.is_multicast
            or host == ipaddress.IPv4Address('255.255.255.255')):
        raise ValueError('Invitation endpoint must be a unicast host address.')
    if type(port) is not int or not 1024 <= port <= 65535:
        raise ValueError('Invitation UDP port must be an integer from 1024 through 65535.')
    return parsed


def create(address, port):
    """Create a fresh invitation, suitable for explicit sharing with players."""
    parsed = _endpoint(address, port)
    tag = 0x11 if parsed.version == 4 else 0x12
    body = bytes((tag,)) + parsed.packed + struct.pack('>H', port) + secrets.token_bytes(16)
    packed = body + hashlib.sha256(body).digest()[:4]
    return PREFIX + base64.urlsafe_b64encode(packed).decode('ascii').rstrip('=')


def decode(invite):
    """Strictly decode one canonical code into endpoint/admission credentials.

    Case, whitespace, separators and padding are never normalized. The checksum
    detects transcription damage; invitation possession authorizes admission.
    Returned values must not be used as or substituted for a host owner token.
    """
    if not isinstance(invite, str) or len(invite) not in (41, 57) or not invite.startswith(PREFIX):
        raise ValueError('Invalid private invitation format.')
    encoded = invite[len(PREFIX):]
    if not _ENCODING.fullmatch(encoded):
        raise ValueError('Invalid private invitation encoding.')
    try:
        packed = base64.b64decode(encoded, altchars=b'-_', validate=True)
    except (ValueError, binascii.Error):
        raise ValueError('Invalid private invitation encoding.') from None
    if base64.urlsafe_b64encode(packed).decode('ascii').rstrip('=') != encoded:
        raise ValueError('Private invitation encoding is not canonical.')
    address_size = _ADDRESS_BYTES.get(packed[0])
    if address_size is None or len(packed) != 1 + address_size + 2 + 16 + 4:
        raise ValueError('Unsupported private invitation version or address size.')
    body, checksum = packed[:-4], packed[-4:]
    if not hmac.compare_digest(hashlib.sha256(body).digest()[:4], checksum):
        raise ValueError('Private invitation checksum does not match.')
    address = str(ipaddress.ip_address(body[1:1 + address_size]))
    port = struct.unpack('>H', body[1 + address_size:3 + address_size])[0]
    parsed = _endpoint(address, port)
    secret = body[-16:]
    return {'address': str(parsed), 'port': port,
            'roomId': hashlib.sha256(ROOM_DOMAIN + secret).digest()[:16].hex(),
            'signingKey': hashlib.sha256(SIGNING_DOMAIN + body).hexdigest()}
