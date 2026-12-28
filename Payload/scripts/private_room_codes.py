"""Shareable room invitations with exact circuit/build metadata; no networking.

The inner CSE1 code remains the admission credential. Metadata helps the launcher
find compatible local content before starting a game; the actual server still
enforces its own content fingerprint. No host-control credential is included.
"""
import base64
import binascii
import hashlib
import hmac
import re

import private_invites

PREFIX = 'CSER1:'
DOMAIN = b'CSE-ROOM-CONTENT-1\n'
CATALOGUE_PREFIX = 'CSER2:'
CATALOGUE_DOMAIN = b'CSE-ROOM-CATALOGUE-2\n'
# CSER2 already uses a byte for the count. Keep the existing wire format,
# ordering and signature unchanged. Longest IPv6 code is 8,770 characters.
MAX_CATALOGUE_TRACKS = 64
MAX_CATALOGUE_CODE_LENGTH = 9000


def canonical_catalogue(catalogue):
    """Bounded exact custom-package capabilities; stock content is in game hash."""
    if not isinstance(catalogue,list) or not 1<=len(catalogue)<=MAX_CATALOGUE_TRACKS:
        raise ValueError(f'A private tournament needs 1–{MAX_CATALOGUE_TRACKS} authorized custom circuits.')
    result=[];seen=set()
    for item in catalogue:
        if not isinstance(item,dict) or set(item)!={'trackId','contentSha256'}:
            raise ValueError('Invalid room circuit catalogue entry.')
        _metadata(item['trackId'],item['contentSha256'],'0'*64)
        if item['trackId'] in seen:raise ValueError('Room circuit catalogue IDs must be unique.')
        seen.add(item['trackId']);result.append(dict(item))
    return sorted(result,key=lambda item:item['trackId'])


def encode_catalogue(invitation,track_id,track_hash,fingerprint,catalogue):
    endpoint=private_invites.decode(invitation);_metadata(track_id,track_hash,fingerprint)
    catalogue=canonical_catalogue(catalogue)
    primary=[i for i,item in enumerate(catalogue) if item=={'trackId':track_id,'contentSha256':track_hash}]
    if len(primary)!=1:raise ValueError('The anchor circuit must match the authorized room catalogue.')
    inner=invitation.encode('ascii')
    body=bytes((2,len(inner)))+inner+bytes((len(catalogue),primary[0]))+bytes.fromhex(fingerprint)
    for item in catalogue:
        identifier=item['trackId'].encode('ascii')
        body+=bytes((len(identifier),))+identifier+bytes.fromhex(item['contentSha256'])
    tag=hmac.new(bytes.fromhex(endpoint['signingKey']),CATALOGUE_DOMAIN+body,hashlib.sha256).digest()[:16]
    code=CATALOGUE_PREFIX+base64.urlsafe_b64encode(body+tag).decode('ascii').rstrip('=')
    if len(code)>MAX_CATALOGUE_CODE_LENGTH:raise ValueError('The room circuit catalogue invitation is too large.')
    return code


def _decode_catalogue(code):
    if not 180<=len(code)<=MAX_CATALOGUE_CODE_LENGTH:raise ValueError('Invalid tournament invitation length.')
    encoded=code[len(CATALOGUE_PREFIX):]
    if not re.fullmatch(r'[A-Za-z0-9_-]+',encoded):raise ValueError('Invalid tournament invitation encoding.')
    try:
        raw=base64.b64decode(encoded+'='*(-len(encoded)%4),altchars=b'-_',validate=True)
        if base64.urlsafe_b64encode(raw).decode('ascii').rstrip('=')!=encoded or raw[0]!=2:
            raise ValueError('Unsupported or noncanonical tournament invitation.')
        length=raw[1]
        if length not in (41,57):raise ValueError('Invalid tournament admission invitation.')
        inner=raw[2:2+length].decode('ascii');endpoint=private_invites.decode(inner)
        offset=2+length;count,primary=raw[offset:offset+2];offset+=2
        if not 1<=count<=MAX_CATALOGUE_TRACKS or primary>=count:raise ValueError('Invalid tournament circuit count.')
        fingerprint=raw[offset:offset+32].hex();offset+=32;catalogue=[]
        for _ in range(count):
            size=raw[offset];offset+=1
            if not 6<=size<=68:raise ValueError('Invalid tournament circuit ID length.')
            identifier=raw[offset:offset+size].decode('ascii');offset+=size
            digest=raw[offset:offset+32].hex();offset+=32
            catalogue.append({'trackId':identifier,'contentSha256':digest})
        if offset+16!=len(raw):raise ValueError('Invalid tournament invitation size.')
        if canonical_catalogue(catalogue)!=catalogue:raise ValueError('Tournament circuits must use canonical ordering.')
        expected=hmac.new(bytes.fromhex(endpoint['signingKey']),CATALOGUE_DOMAIN+raw[:-16],hashlib.sha256).digest()[:16]
        if not hmac.compare_digest(raw[-16:],expected):raise ValueError('Tournament invitation content check failed.')
    except (UnicodeError,IndexError,binascii.Error):
        raise ValueError('Malformed tournament invitation.') from None
    anchor=catalogue[primary]
    return {**endpoint,'invitation':inner,'trackId':anchor['trackId'],'trackContentSha256':anchor['contentSha256'],
            'contentFingerprint':fingerprint,'nativeSetup':True,'trackCatalogue':catalogue}


def _metadata(track_id, track_hash, fingerprint):
    if not isinstance(track_id, str) or not re.fullmatch(r'cse\.[a-z0-9][a-z0-9.-]{2,63}', track_id):
        raise ValueError('Invalid invitation circuit ID.')
    for value in (track_hash, fingerprint):
        if not isinstance(value, str) or not re.fullmatch(r'[0-9a-f]{64}', value):
            raise ValueError('Invalid invitation content hash.')


def encode(invitation, track_id, track_hash, fingerprint):
    endpoint = private_invites.decode(invitation)
    _metadata(track_id, track_hash, fingerprint)
    inner, track = invitation.encode('ascii'), track_id.encode('ascii')
    body = bytes((1, len(inner))) + inner + bytes((len(track),)) + track + bytes.fromhex(track_hash + fingerprint)
    tag = hmac.new(bytes.fromhex(endpoint['signingKey']), DOMAIN + body, hashlib.sha256).digest()[:16]
    return PREFIX + base64.urlsafe_b64encode(body + tag).decode('ascii').rstrip('=')


def decode(code):
    if isinstance(code,str) and code.startswith(CATALOGUE_PREFIX):return _decode_catalogue(code)
    if not isinstance(code, str) or not code.startswith(PREFIX) or not 160 <= len(code) <= 290:
        raise ValueError('Invalid room code. Paste the complete private room invitation.')
    encoded = code[len(PREFIX):]
    if not re.fullmatch(r'[A-Za-z0-9_-]+', encoded):
        raise ValueError('Invalid room-code encoding.')
    try:
        raw = base64.b64decode(encoded + '=' * (-len(encoded) % 4), altchars=b'-_', validate=True)
        if base64.urlsafe_b64encode(raw).decode('ascii').rstrip('=') != encoded or raw[0] != 1:
            raise ValueError('Unsupported or noncanonical room code.')
        inner_length = raw[1]
        if inner_length not in (41, 57):
            raise ValueError('Invalid inner invitation.')
        invitation = raw[2:2+inner_length].decode('ascii')
        endpoint = private_invites.decode(invitation)
        track_length = raw[2+inner_length]
        start = 3 + inner_length
        if len(raw) != start + track_length + 64 + 16:
            raise ValueError('Invalid room-code length.')
        track_id = raw[start:start+track_length].decode('ascii')
        offset = start + track_length
        track_hash, fingerprint = raw[offset:offset+32].hex(), raw[offset+32:offset+64].hex()
        _metadata(track_id, track_hash, fingerprint)
        expected = hmac.new(bytes.fromhex(endpoint['signingKey']), DOMAIN + raw[:-16], hashlib.sha256).digest()[:16]
        if not hmac.compare_digest(raw[-16:], expected):
            raise ValueError('Room-code content check failed.')
    except (UnicodeError, IndexError, binascii.Error):
        raise ValueError('Malformed private room code.') from None
    return {**endpoint, 'invitation':invitation, 'trackId':track_id,
            'trackContentSha256':track_hash, 'contentFingerprint':fingerprint}
