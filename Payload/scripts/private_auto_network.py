"""Owned, expiring UPnP UDP mappings for a PC-hosted private race.

Importing this module performs no discovery and does not import miniupnpc.
The launcher owns the lifetime: renew every ``renewal_interval`` seconds and
close after its game children exit, including unsuccessful startup. A verified
router mapping is not proof that a remote Internet peer can connect.

miniupnpc's specific-entry query returns None on some errors as well as absence.
Creation therefore also requires a complete, bounded inventory with a stable
entry count. Routers without that read capability are refused. UPnP has no
compare-and-set operation; these checks cannot serialize another router client.
"""
from __future__ import annotations

import ipaddress
import json
import os
import re
import subprocess
import sys
import threading

import private_host_network

DISCOVERY_DELAY_MS = 2000
LEASE_SECONDS = 600
RENEWAL_INTERVAL = 60
IPV6_QUERY_TIMEOUT = 6
MAX_PORT_ATTEMPTS = 8
MAX_INVENTORY_ENTRIES = 256
_PROTOCOL = 'UDP'

# Constant read-only command: no address or caller-supplied string is interpolated.
_IPV6_QUERY = r"""
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$interfaces = @(Get-NetIPInterface -AddressFamily IPv6 -PolicyStore ActiveStore | ForEach-Object {
    @{index=[int]$_.InterfaceIndex; state=[string]$_.ConnectionState; metric=[int]$_.InterfaceMetric}
})
$routes = @(Get-NetRoute -AddressFamily IPv6 -PolicyStore ActiveStore |
    Where-Object DestinationPrefix -eq '::/0' | ForEach-Object {
    @{index=[int]$_.InterfaceIndex; prefix=[string]$_.DestinationPrefix;
      metric=[int]$_.RouteMetric; valid=[double]$_.ValidLifetime.TotalSeconds}
})
$addresses = @(Get-NetIPAddress -AddressFamily IPv6 -PolicyStore ActiveStore | ForEach-Object {
    @{index=[int]$_.InterfaceIndex; address=[string]$_.IPAddress; prefix=[int]$_.PrefixLength;
      state=[string]$_.AddressState; skip=[bool]$_.SkipAsSource;
      suffix=[string]$_.SuffixOrigin; valid=[double]$_.ValidLifetime.TotalSeconds;
      preferred=[double]$_.PreferredLifetime.TotalSeconds}
})
@{interfaces=$interfaces; routes=$routes; addresses=$addresses} | ConvertTo-Json -Depth 5 -Compress
"""


class AutoNetworkError(ValueError):
    """Safe launcher-facing failure; backend exceptions are never echoed."""

    def __init__(self, code, message):
        super().__init__(message)
        self.code = code


def _error(code, message):
    return AutoNetworkError(code, message)


def _default_factory():
    try:
        import miniupnpc
        return miniupnpc.UPnP()
    except Exception:
        raise _error('dependency-unavailable', 'Automatic router setup is unavailable: miniupnpc could not load.') from None


def _integer(value, minimum=0, maximum=65535):
    return type(value) is int and minimum <= value <= maximum


def _specific(client, port):
    try:
        entry = client.getspecificportmapping(port, _PROTOCOL, '')
    except Exception:
        raise _error('router-read-failed', 'The router mapping could not be read safely.') from None
    if entry is None:
        return None
    if (not isinstance(entry, tuple) or len(entry) != 5 or not isinstance(entry[0], str)
            or not _integer(entry[1], 1) or not isinstance(entry[2], str)
            or type(entry[3]) is not bool or not _integer(entry[4], 0, 4294967295)):
        raise _error('router-read-failed', 'The router returned an unsupported mapping description.')
    return entry


def _inventory(client):
    """Never infer end-of-table from a None returned by miniupnpc."""
    try:
        count = client.getportmappingnumberofentries()
        if not _integer(count, 0, MAX_INVENTORY_ENTRIES):
            raise ValueError()
        entries = []
        keys = set()
        for index in range(count):
            entry = client.getgenericportmapping(index)
            if (not isinstance(entry, tuple) or len(entry) != 7
                    or not _integer(entry[0], 1) or entry[1] not in ('UDP', 'TCP')
                    or not isinstance(entry[2], tuple) or len(entry[2]) != 2
                    or not isinstance(entry[2][0], str) or not _integer(entry[2][1], 1)
                    or not isinstance(entry[3], str) or entry[4] not in ('0', '1')
                    or not isinstance(entry[5], str) or not _integer(entry[6], 0, 4294967295)):
                raise ValueError()
            key = (entry[0], entry[1], entry[5])
            if key in keys:
                raise ValueError()
            keys.add(key)
            entries.append(entry)
        after_count = client.getportmappingnumberofentries()
        if type(after_count) is not int or after_count != count:
            raise ValueError()
        return entries
    except Exception:
        raise _error('router-inventory-unavailable', 'The router cannot provide a reliable mapping inventory; automatic setup stopped without overwriting existing mappings.') from None


def _confirmed_absent(client, port):
    # A remote-host-specific entry is also treated as occupied, conservatively.
    return not any(entry[0] == port and entry[1] == _PROTOCOL for entry in _inventory(client))


def _public_plan(local_address, local_port, public_address, external_port):
    try:
        local = ipaddress.ip_address(local_address)
        public = ipaddress.ip_address(public_address)
        if local.version != 4 or public.version != 4 or local.is_unspecified:
            raise ValueError()
        result = private_host_network.plan(str(local), local_port, str(public), external_port, mode='internet')
        return result['bind']['address'], result['advertised']['address']
    except (ValueError, TypeError):
        raise _error('no-public-endpoint', 'CGNAT blocks public IPv4. Use Steam for Internet play or Local LAN on the same network.') from None


def _permanent_only(exc):
    return '725' in str(exc) or 'onlypermanentleasessupported' in re.sub(r'[^a-z]', '', str(exc).lower())


def _conflict(exc):
    return '718' in str(exc) or 'conflictinmappingentry' in re.sub(r'[^a-z]', '', str(exc).lower())


class Mapping:
    """One session-owned mapping. All operations serialize within this object."""

    renewal_interval = RENEWAL_INTERVAL
    lease_seconds = LEASE_SECONDS

    def __init__(self, client, local_address, local_port, public_address, external_port, description):
        self.local_address = local_address
        self.local_port = local_port
        self.public_address = public_address
        self.external_port = external_port
        self._client = client
        self._description = description
        self._lock = threading.RLock()
        self._closed = False
        self._final_status = None

    def _owned(self, entry):
        return (entry is not None and entry[0] == self.local_address
                and entry[1] == self.local_port and entry[2] == self._description)

    def _result(self, state, *, verified=False, remaining=None, removed=False, error=None):
        result = {'state': state, 'protocol': 'udp', 'public_address': self.public_address,
                  'external_port': self.external_port, 'local_address': self.local_address,
                  'local_port': self.local_port, 'mapping_verified': verified,
                  'remote_reachability': 'not-tested', 'lease_seconds': self.lease_seconds,
                  'lease_remaining_seconds': remaining, 'renewal_interval': self.renewal_interval,
                  'closed': self._closed, 'mapping_removed': removed}
        result.update(address_family='ipv4', endpoint_verified=verified, mapping='upnp')
        if error is not None:
            result['error'] = error
        return result

    def _verify(self, *, newly_leased=False):
        entry = _specific(self._client, self.external_port)
        if entry is None:
            raise _error('mapping-missing', 'The private race router mapping is missing or could not be verified.')
        if not self._owned(entry):
            raise _error('mapping-ownership-lost', 'The router mapping now belongs to another configuration; it will not be changed.')
        if not entry[3]:
            raise _error('mapping-disabled', 'The router mapping is disabled.')
        if not 0 < entry[4] <= self.lease_seconds:
            raise _error('unsupported-lease', 'The router did not provide the requested bounded, expiring lease.')
        if newly_leased and entry[4] <= 2 * self.renewal_interval:
            raise _error('unsupported-lease', 'The router granted too short a lease for reliable automatic renewal.')
        try:
            _, address = _public_plan(self.local_address, self.local_port, self._client.externalipaddress(), self.external_port)
        except AutoNetworkError:
            raise
        except Exception:
            raise _error('router-read-failed', 'The router public address could not be verified.') from None
        if address != self.public_address:
            raise _error('public-address-changed', 'The router public address changed; close this room and create a new invitation.')
        return entry

    def status(self):
        """Read-only, fresh verification; never represents an Internet probe."""
        with self._lock:
            if self._closed:
                return dict(self._final_status)
            try:
                entry = self._verify()
                return self._result('mapped', verified=True, remaining=entry[4])
            except AutoNetworkError as exc:
                return self._result('unverified', error={'code': exc.code, 'message': str(exc)})

    def renew(self):
        """Refresh only our still-owned lease; never recreate a missing mapping."""
        with self._lock:
            if self._closed:
                raise _error('mapping-closed', 'The private race router mapping is already closed.')
            self._verify()
            try:
                result = self._client.addportmapping(self.external_port, _PROTOCOL, self.local_address,
                                                     self.local_port, self._description, '', self.lease_seconds)
                if result is not True:
                    raise ValueError()
            except Exception as exc:
                if _permanent_only(exc):
                    raise _error('unsupported-lease', 'This router supports only permanent mappings; automatic hosting requires an expiring lease.') from None
                raise _error('mapping-renewal-failed', 'The private race router lease could not be renewed; close the room.') from None
            entry = self._verify(newly_leased=True)
            return self._result('mapped', verified=True, remaining=entry[4])

    def close(self):
        """Remove only a matching owned UDP mapping, preserving replacements."""
        with self._lock:
            if self._closed:
                return dict(self._final_status)
            entry = _specific(self._client, self.external_port)
            if entry is None:
                if not _confirmed_absent(self._client, self.external_port):
                    raise _error('cleanup-unverified', 'Router cleanup could not be verified; the short lease has not been renewed.')
            elif not self._owned(entry):
                self._closed = True
                self._final_status = self._result('foreign-mapping-preserved')
                return dict(self._final_status)
            else:
                try:
                    result = self._client.deleteportmapping(self.external_port, _PROTOCOL, '')
                    if result is not True:
                        raise ValueError()
                except Exception:
                    raise _error('cleanup-failed', 'The owned router mapping could not be deleted; its short lease has not been renewed.') from None
                remaining = _specific(self._client, self.external_port)
                if remaining is not None:
                    if self._owned(remaining):
                        raise _error('cleanup-unverified', 'The router still reports the owned mapping after deletion.')
                    # Another owner created a mapping after our successful delete.
                    self._closed = True
                    self._final_status = self._result('foreign-mapping-preserved', removed=True)
                    return dict(self._final_status)
                if not _confirmed_absent(self._client, self.external_port):
                    raise _error('cleanup-unverified', 'The router did not confirm that the owned mapping was removed.')
            self._closed = True
            self._final_status = self._result('closed', removed=True)
            return dict(self._final_status)


def _cleanup_failed_open(mapping, failure):
    try:
        mapping.close()
    except AutoNetworkError:
        raise _error('startup-cleanup-unverified', 'Automatic router setup failed and cleanup could not be verified. No lease will be renewed; the requested lease was 600 seconds.') from None
    raise failure from None


def _read_ipv6_configuration():
    """Read Windows interface/address/default-route state; make no changes."""
    if sys.platform != 'win32':
        raise _error('ipv6-discovery-unavailable', 'Automatic IPv6 address discovery currently requires Windows.')
    executable = os.path.join(os.environ.get('SystemRoot', r'C:\Windows'), 'System32',
                              'WindowsPowerShell', 'v1.0', 'powershell.exe')
    try:
        result = subprocess.run([executable, '-NoProfile', '-NonInteractive', '-Command', _IPV6_QUERY],
                                capture_output=True, text=True, encoding='utf-8-sig', timeout=IPV6_QUERY_TIMEOUT,
                                creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0), check=True)
        if len(result.stdout) > 1024 * 1024:
            raise ValueError()
        return json.loads(result.stdout)
    except Exception:
        raise _error('ipv6-discovery-unavailable', 'Windows IPv6 interface and default-route information could not be read.') from None


def _ipv6_candidates():
    data = _read_ipv6_configuration()
    if (not isinstance(data, dict) or any(not isinstance(data.get(key), list) or len(data[key]) > 512
                                         for key in ('interfaces', 'routes', 'addresses'))):
        raise _error('ipv6-discovery-unavailable', 'Windows returned unsupported IPv6 interface information.')
    interfaces = {}
    for item in data['interfaces']:
        if (isinstance(item, dict) and _integer(item.get('index'), 1, 2147483647)
                and item.get('state') == 'Connected' and _integer(item.get('metric'), 0, 2147483647)):
            interfaces[item['index']] = item['metric']
    routes = []
    for item in data['routes']:
        if (isinstance(item, dict) and _integer(item.get('index'), 1, 2147483647)
                and item['index'] in interfaces and item.get('prefix') == '::/0'
                and _integer(item.get('metric'), 0, 2147483647) and _positive_lifetime(item.get('valid'))):
            routes.append((interfaces[item['index']] + item['metric'], item['index']))
    best_metric = min((metric for metric, _ in routes), default=None)
    default_interfaces = {index for metric, index in routes if metric == best_metric}
    candidates = []
    for item in data['addresses']:
        if (not isinstance(item, dict) or not _integer(item.get('index'), 1, 2147483647)
                or item['index'] not in default_interfaces or item.get('state') != 'Preferred'
                or item.get('skip') is not False or not _integer(item.get('prefix'), 0, 128)
                or not _positive_lifetime(item.get('valid')) or not _positive_lifetime(item.get('preferred'))):
            continue
        try:
            if not isinstance(item.get('address'), str) or '%' in item['address']:
                continue
            address = ipaddress.ip_address(item['address'])
            if address.version != 6 or address.ipv4_mapped is not None:
                continue
            private_host_network.plan(str(address), 1024, str(address), mode='internet')
        except ValueError:
            continue
        # Random suffixes are not proof of temporariness: Windows can use them
        # for stable addresses too. Prefer known stable origins, then non-/128
        # addresses, and report the selection basis rather than claim permanence.
        stable_origin = item.get('suffix') in ('Manual', 'Dhcp', 'Link')
        rank = 0 if stable_origin else (1 if item['prefix'] < 128 else 2)
        basis = ('stable-origin' if stable_origin else
                 'preferred-prefix-address' if rank == 1 else 'temporary-or-unknown')
        candidates.append({'address': str(address), 'interface_index': item['index'],
                           'selection_basis': basis, 'rank': rank})
    candidates.sort(key=lambda item: (item['rank'], item['interface_index'], int(ipaddress.ip_address(item['address']))))
    if not candidates:
        raise _error('no-public-ipv6', 'No usable public IPv6 route was found on this PC. Use Steam for Internet play or Local LAN on the same network.')
    return candidates


def _positive_lifetime(value):
    return type(value) in (int, float) and 0 < value < float('inf')


class DirectIPv6:
    """An assigned global IPv6 candidate; no NAT mapping or firewall change."""

    renewal_interval = RENEWAL_INTERVAL
    lease_seconds = None

    def __init__(self, candidate, local_port, ipv4_failure):
        self.public_address = candidate['address']
        self.local_address = candidate['address']
        self.local_port = local_port
        self.external_port = local_port
        self.interface_index = candidate['interface_index']
        self._selection_basis = candidate['selection_basis']
        self._ipv4_failure = ipv4_failure
        self._closed = False
        self._lock = threading.RLock()

    def _result(self, verified=False, error=None):
        result = {'state': 'closed' if self._closed else ('direct-ipv6' if verified else 'unverified'),
                  'protocol': 'udp', 'address_family': 'ipv6', 'public_address': self.public_address,
                  'external_port': self.external_port, 'local_address': self.local_address,
                  'local_port': self.local_port, 'interface_index': self.interface_index,
                  'mapping': 'not-required-ipv6', 'mapping_verified': False, 'endpoint_verified': verified,
                  'routerFirewall': 'unverified', 'remote_reachability': 'not-tested',
                  'lease_seconds': None, 'lease_remaining_seconds': None,
                  'renewal_interval': self.renewal_interval, 'closed': self._closed,
                  'mapping_removed': False, 'ipv4_failure': self._ipv4_failure,
                  'address_selection': self._selection_basis,
                  'guidance': 'IPv6-only invitation: friends need IPv6 connectivity. Router and Windows firewall access and connectivity from another network remain unverified. No router pinhole was opened.'}
        if error is not None:
            result['error'] = {'code': error.code, 'message': str(error)}
        return result

    def _verify(self):
        if not any(item['address'] == self.public_address and item['interface_index'] == self.interface_index
                   for item in _ipv6_candidates()):
            raise _error('ipv6-address-changed', 'The advertised IPv6 address is no longer preferred on the active default-route interface; close this room and create a new invitation.')

    def status(self):
        with self._lock:
            if self._closed:
                return self._result()
            try:
                self._verify()
                return self._result(verified=True)
            except AutoNetworkError as exc:
                return self._result(error=exc)

    def renew(self):
        """Recheck the original address; never silently replace an invitation."""
        with self._lock:
            if self._closed:
                raise _error('mapping-closed', 'The private race network session is already closed.')
            self._verify()
            return self._result(verified=True)

    def close(self):
        with self._lock:
            self._closed = True
            return self._result()


def open_mapping(local_port, owner_id, *, factory=None, allow_ipv6=False):
    """Prefer owned IPv4 mapping; optionally offer a read-verified IPv6 candidate.

    IPv6 fallback is allowed only when initial IPv4 discovery/public-address
    validation fails. Mapping conflicts, mutations and mid-session failures
    never switch transport or return an IPv6 endpoint. No IPv6 firewall opening
    or external reachability claim is made.
    """
    if type(allow_ipv6) is not bool:
        raise _error('invalid-ipv6-option', 'The IPv6 fallback option must be boolean.')
    try:
        return _open_ipv4_mapping(local_port, owner_id, factory=factory)
    except AutoNetworkError as exc:
        if (not allow_ipv6 or not getattr(exc, '_initial_discovery_failure', False)
                or exc.code not in ('dependency-unavailable', 'router-unavailable', 'no-public-endpoint')):
            raise
        try:
            candidate = _ipv6_candidates()[0]
        except AutoNetworkError as ipv6_error:
            if exc.code == 'no-public-endpoint':
                reason = 'CGNAT blocks IPv4 and no usable IPv6 was found. '
            else:
                reason = 'IPv4 setup failed and no usable IPv6 was found. '
            # The in-game error banner has two lines. Keep cause and the actual
            # available remedy visible instead of concatenating three reports.
            remedy = 'Use Steam for Internet play or Local LAN on the same network. No room was created.'
            raise _error(ipv6_error.code, reason + remedy) from None
        return DirectIPv6(candidate, local_port, exc.code)


def _open_ipv4_mapping(local_port, owner_id, *, factory=None):
    """Discover a router and create one owned expiring UDP mapping.

    ``factory`` is a zero-argument miniupnpc-compatible factory for tests. The
    caller must pass its fresh session UUID hex, never an invitation credential.
    There is no permanent lease fallback or automatic change to system firewall.
    """
    if not _integer(local_port, 1024):
        raise _error('invalid-port', 'The local UDP port must be an integer from 1024 through 65535.')
    if not isinstance(owner_id, str) or re.fullmatch(r'[0-9a-f]{32}', owner_id) is None:
        raise _error('invalid-owner', 'Router ownership requires a fresh 32-character lowercase hexadecimal session ID.')
    try:
        client = (factory or _default_factory)()
        client.discoverdelay = DISCOVERY_DELAY_MS
        count = client.discover()
        if not _integer(count, 1, 65535):
            raise ValueError()
        client.selectigd()
        local_address, public_address = _public_plan(client.lanaddr, local_port, client.externalipaddress(), local_port)
    except AutoNetworkError as exc:
        exc._initial_discovery_failure = True
        raise
    except Exception:
        failure = _error('router-unavailable', 'No usable UPnP router was discovered. Automatic Internet hosting requires UPnP on the connected router and a public IPv4 address.')
        failure._initial_discovery_failure = True
        raise failure from None
    description = 'CSE Private Race ' + owner_id
    for attempt in range(MAX_PORT_ATTEMPTS):
        external_port = 1024 + ((local_port - 1024 + attempt) % (65536 - 1024))
        if _specific(client, external_port) is not None or not _confirmed_absent(client, external_port):
            continue
        # Inventory can take time; check the precise entry again immediately
        # before the write. UPnP itself offers no atomic ownership transaction.
        if _specific(client, external_port) is not None:
            continue
        mapping = Mapping(client, local_address, local_port, public_address, external_port, description)
        try:
            result = client.addportmapping(external_port, _PROTOCOL, local_address, local_port,
                                           description, '', LEASE_SECONDS)
            if result is not True:
                raise ValueError()
        except Exception as exc:
            if _conflict(exc):
                # If the router timed out/conflicted after accepting our entry,
                # remove it rather than leak a lease while trying another port.
                try:
                    mapping.close()
                except AutoNetworkError:
                    raise _error('startup-cleanup-unverified', 'A router conflict occurred and cleanup could not be verified; setup stopped.') from None
                continue
            failure = (_error('unsupported-lease', 'This router supports only permanent mappings; automatic hosting requires an expiring lease.')
                       if _permanent_only(exc) else _error('mapping-create-failed', 'The router did not accept the private race UDP mapping.'))
            _cleanup_failed_open(mapping, failure)
        try:
            mapping._verify(newly_leased=True)
        except AutoNetworkError as exc:
            _cleanup_failed_open(mapping, exc)
        return mapping
    raise _error('ports-occupied', 'No free UDP mapping was available in the bounded automatic port range; existing mappings were preserved.')


def inspect_route(family, advertised_address):
    """Read-only route evidence for the bounded manual-host preflight helper."""
    if family not in ('ipv4', 'ipv6'):
        raise ValueError('Choose IPv4 or IPv6.')
    checked = private_host_network.plan('::' if family == 'ipv6' else '0.0.0.0', 39777,
                                        advertised_address, mode='internet')
    if checked['addressFamily'] != family:
        raise ValueError('Address family does not match the selected route.')
    result = {'addressFamily': family, 'status': 'unverified', 'code': 'route-check-unavailable',
              'message': 'Public-route inspection is unavailable. Manual router/firewall setup and an external join test are still required.'}
    if family == 'ipv6':
        try:
            candidates = _ipv6_candidates()
        except AutoNetworkError as exc:
            if exc.code == 'no-public-ipv6':
                result.update(status='blocked', code=exc.code,
                              message='Windows has no usable public IPv6 address on a default route. Restore IPv6 connectivity before sharing an IPv6 room.')
            return result
        if not any(item['address'] == checked['advertised']['address'] for item in candidates):
            result.update(status='blocked', code='ipv6-address-not-assigned',
                          message='The advertised IPv6 address is not a preferred address on this PC default route. Use its current global IPv6 address.')
        else:
            result.update(status='candidate', code='ipv6-route-candidate',
                          message='The IPv6 address is assigned on the active default route. Both peers need IPv6; router and Windows firewall access and an external join remain unverified.')
        return result
    try:
        client = _default_factory()
        client.discoverdelay = DISCOVERY_DELAY_MS
        if not _integer(client.discover(), 1, 65535):
            return result
        client.selectigd()
        address = ipaddress.ip_address(client.externalipaddress())
        if address.version != 4:
            return result
        scope = private_host_network._scope(address)
        if scope in ('private', 'shared-cgnat'):
            result.update(status='blocked', code='ipv4-upstream-nat',
                          message='CGNAT blocks public IPv4. Use Steam for Internet play or Local LAN on the same network.')
        elif scope == 'global-unicast':
            if str(address) != checked['advertised']['address']:
                result.update(status='blocked', code='ipv4-router-address-mismatch',
                              message='The entered public IPv4 does not match the current router WAN address. Update the address before sharing a new room code.')
            else:
                result.update(status='candidate', code='ipv4-route-candidate',
                              message='The advertised address matches the router public IPv4. UDP forwarding, Windows firewall access and an external join remain unverified.')
    except Exception:
        # Manual configurations may deliberately disable router discovery. A
        # missing reply is not evidence that manual forwarding is impossible.
        pass
    return result


if __name__ == '__main__':
    import argparse
    parser = argparse.ArgumentParser(description='Read-only private hosting route inspection.')
    parser.add_argument('--inspect-route', required=True, choices=('ipv4', 'ipv6'))
    parser.add_argument('address')
    arguments = parser.parse_args()
    print(json.dumps(inspect_route(arguments.inspect_route, arguments.address)))
