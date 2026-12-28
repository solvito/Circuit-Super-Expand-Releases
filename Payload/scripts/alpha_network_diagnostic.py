"""Read-only router/IPv6 check for an installed Alpha; creates no port mappings."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import sys

import private_auto_network as network
import private_host_network as plans


def connection_history(root):
    def read(path):
        try:
            if not path.is_file() or path.stat().st_size > 512 * 1024:
                return {}
            value = json.loads(path.read_text(encoding='utf-8-sig'))
            return value if isinstance(value, dict) else {}
        except (OSError, ValueError):
            return {}

    base = root / 'build/standalone'
    history = {}
    runs = list((base / 'runs').glob('*/context.json'))
    if runs:
        run = max(runs, key=lambda path: path.stat().st_mtime).parent
        boot = read(run / 'boot-result.json')
        history['lastBoot'] = {key: boot.get(key) for key in
            ('status', 'profileId', 'instanceId', 'localCachePlayerId', 'platformUserId', 'nativeGameExceptions')}
    sessions = [path for path in (base / 'labs').glob('*') if (path / 'session.json').is_file()]
    if sessions:
        session = max(sessions, key=lambda path: (path / 'session.json').stat().st_mtime)
        result = read(session / 'controller-result.json')
        history['lastSession'] = {key: result.get(key) for key in ('state', 'role', 'error')}
        fields = ('status', 'phase', 'role', 'playerCount', 'acceptedCount', 'serverActive', 'clientActive',
                  'stateValid', 'transitioning', 'stage', 'reason')
        history['lastSession']['nativeStatuses'] = {
            path.name: {key: value.get(key) for key in fields}
            for path in session.glob('*-status.json') if (value := read(path))}
        history['lastSession']['nativeReadyReceipts'] = sorted(path.name for path in session.glob('*-ready.json'))
        history['lastSession']['nativeIdentities'] = {
            path.name: {key: value.get(key) for key in ('playerId', 'platformUserId')}
            for path in session.glob('*-identity.json') if (value := read(path))}
        record = read(session / 'session.json')
        history['lastSession']['contentFingerprint'] = record.get('contentFingerprint')
        config = read(session / 'main.json')
        try:
            import ipaddress
            history['lastSession']['destinationAddressFamily'] = ipaddress.ip_address(config['address']).version
        except (KeyError, ValueError):
            pass
        room = config.get('roomId')
        if isinstance(room, str):
            history['lastSession']['roomIdSha256'] = hashlib.sha256(room.encode('utf-8')).hexdigest()
    return history


def scope(value):
    import ipaddress
    try:
        return plans._scope(ipaddress.ip_address(value))
    except (TypeError, ValueError):
        return 'unavailable'


def diagnose(root):
    report = {'schemaVersion': 1, 'createdUtc': datetime.now(timezone.utc).isoformat(),
              'scope': 'Read-only LAN router discovery and local IPv6 route/address inspection. No mappings or firewall changes; no remote reachability proof.',
              'addressesRedacted': True, 'steamUsed': False}
    report['connectionHistory'] = connection_history(root)
    ipv4 = report['ipv4'] = {'upnpLoaded': False, 'discoveredDevices': 0, 'gatewaySelected': False}
    try:
        client = network._default_factory()
        ipv4['upnpLoaded'] = True
        client.discoverdelay = network.DISCOVERY_DELAY_MS
        devices = client.discover()
        ipv4['discoveredDevices'] = devices if type(devices) is int else None
        if type(devices) is not int or devices < 1:
            ipv4['result'] = 'no-upnp-device-discovered'
        else:
            try:
                client.selectigd()
                ipv4['gatewaySelected'] = True
                ipv4['routerWanScope'] = scope(client.externalipaddress())
                ipv4['publicIpv4Available'] = ipv4['routerWanScope'] == 'global-unicast'
                try:
                    count = client.getportmappingnumberofentries()
                    ipv4['mappingInventorySupported'] = type(count) is int
                    ipv4['mappingEntryCount'] = count if type(count) is int else None
                    ipv4['inventoryWithinSupportedLimit'] = type(count) is int and 0 <= count <= network.MAX_INVENTORY_ENTRIES
                except Exception:
                    ipv4['mappingInventorySupported'] = False
                ipv4['result'] = 'public-ipv4-candidate' if ipv4['publicIpv4Available'] else 'router-has-no-public-ipv4'
            except Exception:
                ipv4['result'] = 'no-usable-upnp-gateway'
    except network.AutoNetworkError as error:
        ipv4.update(result=error.code, message=str(error))
    except Exception as error:
        ipv4.update(result='router-query-failed', exceptionType=type(error).__name__)

    try:
        candidates = network._ipv6_candidates()
        report['ipv6'] = {'globalAddressOnDefaultRoute': True, 'candidateCount': len(candidates),
                          'result': 'ipv6-candidate', 'routerFirewall': 'unverified',
                          'remoteReachability': 'not-tested'}
    except network.AutoNetworkError as error:
        report['ipv6'] = {'globalAddressOnDefaultRoute': False, 'result': error.code, 'message': str(error)}

    labs = root / 'build/standalone/labs'
    outcomes = sorted(labs.glob('*/controller-result.json'), key=lambda path: path.stat().st_mtime, reverse=True) if labs.exists() else []
    if outcomes:
        try:
            outcome = json.loads(outcomes[0].read_text(encoding='utf-8-sig'))
            report['latestRoomOutcome'] = {key: outcome.get(key) for key in ('state', 'role', 'error')}
        except (OSError, ValueError):
            report['latestRoomOutcome'] = {'state': 'unreadable'}

    guidance = report['guidance'] = []
    if report['ipv6']['globalAddressOnDefaultRoute']:
        guidance.append('An IPv6 candidate exists; the other player also needs IPv6. Router firewall and external reachability remain unverified.')
    if ipv4.get('result') in ('no-upnp-device-discovered', 'no-usable-upnp-gateway'):
        guidance.append('Check UPnP availability on the connected router and whether guest Wi-Fi or network isolation blocks router discovery.')
    if ipv4.get('routerWanScope') in ('shared-cgnat', 'private'):
        guidance.append('The router reports an upstream private/shared IPv4 address. A local port forward alone cannot cross that upstream NAT.')
    if ipv4.get('mappingInventorySupported') is False:
        guidance.append('The router cannot provide the mapping inventory required by this Alpha; do not remove other applications mappings.')
    if not report['ipv6']['globalAddressOnDefaultRoute'] and not ipv4.get('publicIpv4Available'):
        guidance.append('No automatic hosting route was found. Joining another host requires a compatible address family; contact the ISP/router administrator about public IPv4 or IPv6 access.')
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, default=Path(__file__).resolve().parents[1])
    parser.add_argument('--output', type=Path)
    args = parser.parse_args()
    root = args.root.absolute()
    result = diagnose(root)
    output = args.output or root / 'alpha-network-report.json'
    output.write_text(json.dumps(result, indent=2) + '\n', encoding='utf-8')
    print('Network report saved to: ' + str(output))
    print('No router mapping, firewall or game settings were changed. Public addresses are omitted.')
    for line in result['guidance']:
        print('- ' + line)
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
