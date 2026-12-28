"""Validate PC-hosted UDP plans, with a separate bounded read-only preflight.

A numeric advertised endpoint is a candidate address, not reachability evidence.
Only one advertised endpoint is supported. Interface ownership, firewall rules,
router mappings, carrier NAT and remote connectivity must be checked separately.
"""
from __future__ import annotations

import ipaddress
import json
from pathlib import Path
import subprocess
import sys

import private_invites

_PRIVATE_V4 = tuple(ipaddress.ip_network(value) for value in ('10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16'))
_PRIVATE_V6 = ipaddress.ip_network('fc00::/7')
_SHARED_V4 = ipaddress.ip_network('100.64.0.0/10')


def _scope(address):
    host = address.ipv4_mapped if isinstance(address, ipaddress.IPv6Address) else None
    host = host or address
    if host.is_unspecified:
        return 'wildcard'
    if host.is_loopback:
        return 'loopback'
    if host.is_link_local:
        return 'link-local'
    if host.version == 4:
        if host in _SHARED_V4:
            return 'shared-cgnat'
        if any(host in network for network in _PRIVATE_V4):
            return 'private'
    elif host in _PRIVATE_V6:
        return 'private'
    if host.is_global and not host.is_reserved and not getattr(host, 'is_site_local', False):
        return 'global-unicast'
    return 'non-global'


def _address(value, *, wildcard=False):
    if not isinstance(value, str) or '%' in value:
        raise ValueError('Use a numeric IP address without a zone or hostname.')
    try:
        address = ipaddress.ip_address(value)
    except ValueError:
        raise ValueError('Use a numeric IP address without a zone or hostname.') from None
    mapped = address.ipv4_mapped if isinstance(address, ipaddress.IPv6Address) else None
    host = mapped or address
    if (host.is_multicast or host == ipaddress.IPv4Address('255.255.255.255')
            or (address.version == 6 and address.is_link_local)
            or (mapped is not None and mapped.is_unspecified)):
        raise ValueError('Endpoint must identify a supported unicast host.')
    scope = _scope(address)
    if scope == 'non-global' or (scope == 'wildcard' and not wildcard):
        raise ValueError('Endpoint must identify a supported unicast host.')
    return address, scope


def lan_ipv4(value):
    try:
        address = ipaddress.IPv4Address(value.strip()) if isinstance(value, str) else None
    except ValueError:
        address = None
    if address is None or _scope(address) != 'private':
        raise ValueError("Local LAN rooms need the host PC's private IPv4 address. For Internet play, use a Steam room code.")
    return str(address)


def _port(value):
    if type(value) is not int or not 1024 <= value <= 65535:
        raise ValueError('UDP ports must be integers from 1024 through 65535.')
    return value


def plan(bind_address, bind_port, advertised_address, advertised_port=None, *, mode='lan'):
    """Return a validated lab/LAN/Internet plan; perform no I/O.

    Advertised and listening ports may differ for router UDP translation. A
    wildcard listener needs an actual interface address selected for forwarding.
    The returned guidance describes requirements, never changes already made.
    """
    if mode not in ('lab', 'lan', 'internet'):
        raise ValueError('Hosting mode must be lab, lan or internet.')
    bind_port = _port(bind_port)
    advertised_port = bind_port if advertised_port is None else _port(advertised_port)
    bind, bind_scope = _address(bind_address, wildcard=True)
    advertised, advertised_scope = _address(advertised_address)
    if bind.version != advertised.version:
        raise ValueError('Listener and advertised endpoint must use the same IP family.')
    if mode == 'lab':
        if bind_scope != 'loopback' or advertised_scope != 'loopback' or bind != advertised or bind_port != advertised_port:
            raise ValueError('Lab mode requires one identical loopback address and UDP port.')
    else:
        if bind_scope == 'loopback' or advertised_scope == 'loopback':
            raise ValueError('Loopback endpoints require explicit lab mode.')
        if mode == 'internet' and (advertised_scope != 'global-unicast' or bind_scope == 'link-local'):
            raise ValueError('Internet mode needs a global unicast advertisement and a usable host listener.')
    forwarding = None
    guidance = []
    if mode == 'lab':
        guidance.append('This listener is loopback only; no router forwarding is needed for the local lab.')
    else:
        guidance.append(f'Allow inbound UDP {bind_port} to the game process in the host firewall for the intended peers.')
        if bind.version == 6:
            if bind_port != advertised_port:
                raise ValueError('Direct IPv6 hosting requires identical advertised and listening ports.')
            guidance.append('IPv6-only endpoint: peers need IPv6 connectivity. Allow inbound UDP through the router IPv6 firewall; IPv4 NAT forwarding is not used. Router firewall access remains unverified.')
        elif mode == 'internet' or bind_port != advertised_port:
            forwarding = {'protocol': 'udp', 'externalAddress': str(advertised), 'externalPort': advertised_port,
                          'internalAddress': None if bind_scope == 'wildcard' else str(bind), 'internalPort': bind_port,
                          'condition': ('required-for-port-translation' if bind_port != advertised_port
                                        else 'if-router-or-nat-owns-advertised-address')}
            guidance.append(f'If a router/NAT owns the advertised endpoint, map inbound UDP {advertised_port} to the host interface on UDP {bind_port}; allow it through applicable router firewalls.')
            if bind_port != advertised_port:
                guidance.append('The different advertised and listening ports require an explicit UDP port mapping.')
            if bind_scope == 'wildcard':
                guidance.append('Choose the host interface address as the forwarding destination; an unspecified bind address is not a router destination.')
        elif mode == 'lan':
            guidance.append('Peers need a route to this address on the LAN or private routed network; Internet forwarding is not assumed.')
    if mode == 'internet':
        guidance.append('A public address does not prove reachability. Verify from another network; carrier NAT or upstream filtering may prevent inbound connections.')
    return {'protocol': 'udp', 'mode': mode, 'networkScope': mode, 'addressFamily': 'ipv4' if bind.version == 4 else 'ipv6',
            'bind': {'address': str(bind), 'port': bind_port},
            'advertised': {'address': str(advertised), 'port': advertised_port},
            'advertisedScope': advertised_scope, 'requiredInboundUdpPort': bind_port,
            'forwarding': forwarding, 'reachability': 'not-tested', 'guidance': guidance,
            'limitations': 'One advertised endpoint; interface ownership, routing, firewall/router configuration and remote reachability are unverified.'}


def plan_invitation(bind_address, bind_port, invitation, *, mode='lan'):
    """Plan for an existing invitation without returning its code or credentials."""
    endpoint = private_invites.decode(invitation)
    return plan(bind_address, bind_port, endpoint['address'], endpoint['port'], mode=mode)


def preflight(host_plan, *, timeout_seconds=6):
    """Inspect a manual Internet route without creating mappings or a listener.

    A separate process bounds native router discovery and Windows CIM reads;
    timeout kills only this read-only helper. Unknown results never assert a
    failure: manual forwarding can work on routers that do not offer UPnP.
    Even a matching candidate remains externally untested. Callers may offer
    this as a background/preflight check without delaying LAN/lab startup.
    """
    validated = plan(host_plan['bind']['address'], host_plan['bind']['port'],
                     host_plan['advertised']['address'], host_plan['advertised']['port'],
                     mode=host_plan['mode'])
    if type(timeout_seconds) not in (int, float) or not 0 < timeout_seconds <= 10:
        raise ValueError('Network preflight timeout must be greater than zero and at most ten seconds.')
    family = validated['addressFamily']
    result = {'status': 'not-required', 'addressFamily': family, 'code': 'local-network',
              'message': 'Local-network rooms do not require a public Internet route.',
              'remoteReachability': 'not-tested'}
    if validated['mode'] != 'internet':
        return result
    result.update(status='unverified', code='route-check-unavailable',
                  message='The public route could not be checked. Manual router/firewall setup and an external join test are still required.')
    try:
        process = subprocess.run([sys.executable, str(Path(__file__).with_name('private_auto_network.py')),
                                  '--inspect-route', family, validated['advertised']['address']],
                                 capture_output=True, text=True, encoding='utf-8-sig', check=True,
                                 timeout=timeout_seconds,
                                 creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        if len(process.stdout) > 16384:
            return result
        checked = json.loads(process.stdout)
        if (not isinstance(checked, dict) or checked.get('addressFamily') != family
                or checked.get('status') not in ('blocked', 'candidate', 'unverified')
                or any(not isinstance(checked.get(key), str) for key in ('code', 'message'))):
            return result
        # Deliberately whitelist fields: no router addresses, room codes or
        # native exception output enter routine controller status/logs.
        result.update({key: checked[key] for key in ('status', 'code', 'message')})
    except subprocess.TimeoutExpired:
        result.update(code='route-check-timeout', message='Public-route inspection timed out. Reachability remains unverified; no router or firewall settings were changed.')
    except (OSError, ValueError, subprocess.SubprocessError):
        pass
    return result
