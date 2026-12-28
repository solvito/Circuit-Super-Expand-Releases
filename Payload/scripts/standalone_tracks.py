"""Deploy circuit exports and launch the private standalone game on Windows.

All installed revisions and profile snapshots remain in build/standalone.
This entry point never invokes Steam or reads its login/configuration state.
"""
import argparse
import copy
import configparser
import json
import os
from pathlib import Path
import subprocess
import sys
import uuid

import standalone_game as game

PACKAGE_FILES = ('manifest.json', 'track.json')
CATALOGUE = 'BepInEx/config/local.circuitsuperexpand.catalogueexperiment.cfg'
RETIRED_CIRCUITS = frozenset({'cse.starter-oval', 'cse.track.33e6f63aeff7'})


def replace_bytes(path, data):
    path = game.ordinary(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(path.name + '.' + uuid.uuid4().hex + '.tmp')
    with temporary.open('xb') as stream:
        stream.write(data)
        stream.flush()
        os.fsync(stream.fileno())
    os.replace(temporary, path)


def configure_catalogue(root, receipt, *, instance='main'):
    """Configure a verified copy while its caller holds that installation's lock."""
    root = game.ordinary(root)
    instance = game.instance_id(instance)
    directory = game.base(root, instance)
    target = game.owned(root, directory / 'game')
    if (not isinstance(receipt, dict) or receipt.get('instanceId', 'main') != instance
            or receipt.get('gameDirectory') != str(target)):
        raise ValueError('Circuit catalogue receipt does not match the selected standalone instance.')
    tracks = receipt.get('tracks', {})
    selected = receipt.get('selectedTrackId')
    if selected is not None and selected not in tracks:
        raise ValueError('Selected standalone circuit is missing from its inventory.')
    playable = tracks.keys() - RETIRED_CIRCUITS
    if selected not in playable:
        selected = min(playable, default='cse.proof-oval')
    path = game.owned(root, target / CATALOGUE)
    development=False
    if path.is_file():
        parser=configparser.ConfigParser(interpolation=None)
        try:
            parser.read_string(path.read_text(encoding='utf-8-sig'))
            development=parser.getboolean('Practice','ShowDevelopmentCircuits',fallback=False)
        except (configparser.Error,UnicodeError,ValueError):
            pass  # The existing revision mechanism preserves malformed config.
    contents = ('[Experiment]\nEnableCatalogueAlias = false\nEnablePackageTrack = '
                + ('true' if playable else 'false') + '\nShowAllInstalledPackages = true\nPackageTrackId = '
                + selected + '\nEnableOneLapProofRace = false\n\n[Practice]\nShowDevelopmentCircuits = '
                + ('true' if development else 'false')+'\n').encode()
    if path.exists() and path.read_bytes() == contents:
        return
    if path.exists():
        backup = game.owned(root, directory / 'revisions' / uuid.uuid4().hex / CATALOGUE)
        game.copy_verified(path, backup, game.digest(path), path.stat().st_size)
    replace_bytes(path, contents)


def capture_export(root, package):
    source = game.owned(root, Path(package).absolute())
    if not source.is_dir() or {p.name for p in source.iterdir()} != set(PACKAGE_FILES):
        raise ValueError('A circuit package must contain exactly manifest.json and track.json.')
    payloads = {}
    for name in PACKAGE_FILES:
        path = game.ordinary(source / name)
        before = path.stat()
        with path.open('rb') as stream:
            data = stream.read(2 * 1024 * 1024 + 1)
        after = path.stat()
        if not 0 < len(data) <= 2 * 1024 * 1024:
            raise ValueError('Circuit JSON must be at most 2 MiB.')
        if (before.st_ino, before.st_size, before.st_mtime_ns) != (after.st_ino, after.st_size, after.st_mtime_ns):
            raise ValueError('Circuit export changed while being captured; export again.')
        payloads[name] = data
    manifest = json.loads(payloads['manifest.json'])
    import re
    if not isinstance(manifest, dict) or not re.fullmatch(r'cse\.[a-z0-9][a-z0-9.-]{2,63}', str(manifest.get('trackId', ''))):
        raise ValueError('Invalid circuit identity.')
    if manifest.get('contentSha256') != game.bytes_digest(payloads['track.json']):
        raise ValueError('Circuit content differs from its export manifest.')
    return source, manifest, payloads


def validate_package(root, package, *, cars_on_grid=None):
    tool = game.owned(root, Path(root) / 'build/track-tool/CircuitSuperExpand.TrackFormat.Tool.dll')
    if not tool.is_file():
        raise ValueError('Build the circuit validator with scripts/windows/Build-Windows.cmd first.')
    env = dict(os.environ, DOTNET_ROOT=str(Path(root) / 'tools/dotnet'),
               DOTNET_CLI_HOME=str(Path(root) / 'tools/dotnet-home'))
    command = [str(Path(root) / 'tools/dotnet/dotnet.exe'), str(tool), 'validate', str(package)]
    if cars_on_grid is not None:
        command.append(str(cars_on_grid))
    result = subprocess.run(command, env=env, stderr=subprocess.PIPE, text=True, timeout=60)
    if result.returncode:
        raise ValueError(result.stderr.strip() or 'Circuit validation failed.')


def deploy(package, root=game.ROOT, *, instance='main', attached_client=None, select_track=True,
           expected_installed_sha256=None):
    root = game.ordinary(root)
    instance = game.instance_id(instance)
    source, manifest, payloads = capture_export(root, package)
    game.prepare(root, instance=instance, **({'attached_client': attached_client} if attached_client is not None else {}))
    return _install_captured(root, instance, source, manifest, payloads, select_track=select_track,
                             expected_installed_sha256=expected_installed_sha256)


def _install_captured(root, instance, source, manifest, payloads, *, select_track=True, expected_installed_sha256=None):
    directory = game.base(root, instance)
    with game.lock(root, directory / 'installation.lock'):
        receipt = game.verify_install(root, instance=instance)
        track_id = manifest['trackId']
        if expected_installed_sha256 is not None:
            current = receipt.get('tracks', {}).get(track_id, {}).get('contentSha256')
            if current != expected_installed_sha256:
                raise ValueError('Installed circuit changed since the package was prepared. Recheck the current revision.')
        retired = track_id in RETIRED_CIRCUITS
        if track_id not in receipt.get('tracks', {}) and len(receipt.get('tracks', {})) >= 64:
            raise ValueError('At most 64 standalone circuits can be installed.')
        revision = game.owned(root, directory / 'revisions' / uuid.uuid4().hex)
        staging = revision / 'incoming'
        staging.mkdir(parents=True)
        for name, data in payloads.items():
            (staging / name).write_bytes(data)
        validate_package(root, staging)
        target = game.owned(root, directory / 'game' / game.TRACKS / track_id)
        previous = game.owned(root, revision / 'previous')
        prior_receipt = copy.deepcopy(receipt)
        game.write(revision / 'installation.json', prior_receipt)
        had_previous = track_id in receipt.get('tracks', {})
        if target.exists() and not had_previous:
            raise ValueError('Unowned installed circuit preserved.')
        game.release_verification_files(target)
        target.parent.mkdir(parents=True, exist_ok=True)
        if had_previous:
            # Both resolved absolute paths are checked within this workspace.
            target.rename(previous)
        try:
            staging.rename(target)
            for name, data in payloads.items():
                relative = game.TRACKS + track_id + '/' + name
                receipt['files'][relative] = {'sha256': game.bytes_digest(data), 'size': len(data), 'role': 'track'}
            receipt.setdefault('tracks', {})[track_id] = {
                'displayName': manifest['displayName'], 'contentSha256': manifest['contentSha256'],
                'sourceDirectory': str(source), 'deployedUtc': game.utcnow()}
            if not retired and (select_track or not receipt.get('selectedTrackId')):
                receipt['selectedTrackId'] = track_id
            game.write(directory / 'installation.json', receipt)
            game.verify_install(root, instance=instance)
            configure_catalogue(root, receipt, instance=instance)
        except Exception:
            game.release_verification_files(target)
            if target.exists():
                target.rename(game.owned(root, revision / 'failed-install'))
            if had_previous:
                previous.rename(target)
            game.write(directory / 'installation.json', prior_receipt)
            configure_catalogue(root, prior_receipt, instance=instance)
            raise
        return {'status': 'ready', 'platform': 'standalone', 'instanceId': instance, 'trackId': track_id,
                'displayName': manifest['displayName'], 'contentSha256': manifest['contentSha256'],
                'gameDirectory': str(directory / 'game'), 'preservedRevision': str(revision),
                'availableModes': [] if retired else ['Free Practice', 'Free Race', 'Online'],
                'next': ('Retired test circuit retained for reference.' if retired else
                         'Start the standalone game and select your circuit in Practice, Free Race, or Online Race setup. Online guests need this same circuit revision.' if instance == 'main'
                         else 'Circuit staged for this instance. Launching requires its runtime capability checks to pass.')}


def reinstall_release(root, packages, *, instance='main'):
    """Replace each shipped package, including damaged or identical old copies."""
    _replace_packages(root, packages, instance=instance, repair=True)


def deploy_room_batch(root, captured, *, instance, attached_client=None):
    """Called after host preparation. Validate all staged changes before the first swap."""
    if not captured:
        return
    if attached_client is not None and instance != 'live-server':
        raise ValueError('Only the private server may be updated for an attached client.')
    return _replace_packages(root, captured, instance=instance, repair=False, attached_client=attached_client)


def _replace_packages(root, packages, *, instance, repair, attached_client=None):
    directory = game.base(root, instance)
    receipt_path = directory / 'installation.json'
    with game.lock(root, directory / 'installation.lock'):
        target = game.owned(root, directory / 'game')
        before = game.read(receipt_path) if repair else game.verify_install(root, instance=instance)
        if attached_client is not None:
            _, client = game.attached_installation(root, attached_client)
            if any(before['files'][key]['sha256'] != client['files'][key]['sha256']
                   for key in game.runtime_sources(root)):
                raise ValueError('The prepared server runtime differs from the running game.')
        if (before.get('gameDirectory') != str(target) or before.get('instanceId', 'main') != instance
                or before.get('state') != 'ready' or before.get('baselineSha256') != game.baseline(root)[2]):
            raise ValueError('Cannot refresh circuits in an unrelated game copy.')
        updated = copy.deepcopy(before)
        revision = game.owned(root, directory / 'revisions' / uuid.uuid4().hex)
        revision.mkdir(parents=True)
        game.write(revision / 'installation.json', before)
        staged = []
        for source, manifest, payloads in packages:
            if not repair:
                _, current, files = capture_export(root, source)
                if files != payloads or current != manifest:
                    raise ValueError('A tournament export changed during preparation.')
            track_id = manifest['trackId']
            if track_id in RETIRED_CIRCUITS:
                raise ValueError('Retired circuit in release.')
            dest = game.owned(root, target / game.TRACKS / track_id)
            if dest.exists():
                if (track_id not in before.get('tracks', {}) or not dest.is_dir()
                        or any(game.ordinary(p).name not in PACKAGE_FILES or not p.is_file()
                               or p.stat().st_nlink != 1 for p in dest.iterdir())):
                    raise ValueError('Unowned circuit files preserved: ' + track_id)
            incoming = game.owned(root, revision / 'incoming' / track_id)
            incoming.mkdir(parents=True)
            for name in PACKAGE_FILES:
                data = payloads[name]
                (incoming / name).write_bytes(data)
                updated['files'][game.TRACKS + track_id + '/' + name] = {
                    'sha256': game.bytes_digest(data), 'size': len(data), 'role': 'track'}
            if not repair:
                validate_package(root, incoming)
            updated.setdefault('tracks', {})[track_id] = {
                'displayName': manifest['displayName'], 'contentSha256': manifest['contentSha256'],
                'sourceDirectory': str(source), 'deployedUtc': game.utcnow()}
            if not updated.get('selectedTrackId'):
                updated['selectedTrackId'] = track_id
            staged.append((dest, incoming, game.owned(root, revision / 'previous' / track_id)))
        (revision / 'previous').mkdir()
        moved = []
        try:
            for dest, incoming, previous in staged:
                dest.parent.mkdir(parents=True, exist_ok=True)
                game.release_verification_files(dest)
                if dest.exists():
                    dest.rename(previous)
                moved.append((dest, incoming, previous))
                incoming.rename(dest)
            game.write(receipt_path, updated)
            result = game.verify_install(root, instance=instance, allow_bootstrap_migration=repair, allow_runtime_migration=repair)
            configure_catalogue(root, updated, instance=instance)
        except Exception:
            for dest, incoming, previous in reversed(moved):
                game.release_verification_files(dest)
                if dest.exists():
                    dest.rename(incoming)
                if previous.exists():
                    previous.rename(dest)
            game.write(receipt_path, before)
            raise
        if repair:
            print(f'Reinstalled {len(staged)} release circuits in {instance}.', flush=True)
        return result


def archive_retired_package(root, track_id, previous_files):
    """Retire only a verified, unmodified copy from the previous Steam payload."""
    if track_id not in RETIRED_CIRCUITS:
        raise ValueError('Cannot retire a playable circuit.')
    directory = game.base(root)
    with game.lock(root, directory / 'installation.lock'):
        receipt = game.verify_install(root)
        if track_id not in receipt.get('tracks', {}):
            return
        prefix = game.TRACKS + track_id + '/'
        for name in PACKAGE_FILES:
            key = 'distribution/circuits/' + track_id + '/' + name
            if key not in previous_files or previous_files[key][1] != receipt['files'][prefix + name]['sha256']:
                return
        target = game.owned(root, directory / 'game' / game.TRACKS / track_id)
        capture_export(root, target)
        revision = game.owned(root, directory / 'revisions' / uuid.uuid4().hex)
        revision.mkdir(parents=True)
        game.write(revision / 'installation.json', receipt)
        updated = copy.deepcopy(receipt)
        del updated['tracks'][track_id]
        for name in PACKAGE_FILES:
            del updated['files'][prefix + name]
        if updated.get('selectedTrackId') == track_id:
            updated['selectedTrackId'] = min(updated['tracks'].keys() - RETIRED_CIRCUITS, default=None)
        game.release_verification_files(target)
        previous = game.owned(root, revision / 'previous')
        target.rename(previous)
        try:
            game.write(directory / 'installation.json', updated)
            game.verify_install(root)
            configure_catalogue(root, updated)
        except Exception:
            previous.rename(target)
            game.write(directory / 'installation.json', receipt)
            raise
        print('Archived retired Expand circuit: ' + track_id, flush=True)


def prepare_hotlap(root):
    instance = game.HOTLAP_INSTANCE
    with game.verification_batch():
        main = game.verify_install(root)
        game.prepare(root, instance=instance)
        hotlap = game.verify_install(root, instance=instance)
        for track_id in main.get('tracks', {}):
            prefix = game.TRACKS + track_id + '/'
            expected = {name: main['files'][prefix + name]['sha256'] for name in PACKAGE_FILES}
            if all(hotlap['files'].get(prefix + name, {}).get('sha256') == digest for name, digest in expected.items()):
                continue
            package = Path(main['gameDirectory']) / game.TRACKS / track_id
            source, manifest, payloads = capture_export(root, package)
            if manifest['trackId'] != track_id or any(game.bytes_digest(data) != expected[name] for name, data in payloads.items()):
                raise ValueError('A circuit changed during hotlap preparation. Start the hotlap launcher again.')
            _install_captured(root, instance, source, manifest, payloads)


def finish(root=game.ROOT, *, instance='main'):
    root = game.ordinary(root)
    instance = game.instance_id(instance)
    directory = game.base(root, instance)
    with game.lock(root, directory / 'installation.lock'):
        receipt = game.verify_install(root, instance=instance)
        archive = game.owned(root, directory / 'profile-archives' / uuid.uuid4().hex)
        rows = []
        profiles = game.owned(root, directory / 'profiles')
        if profiles.exists():
            for path in sorted(profiles.rglob('*')):
                game.ordinary(path)
                if path.is_file() and path.name != 'profile.lock':
                    relative = path.relative_to(profiles)
                    digest = game.digest(path)
                    game.copy_verified(path, archive / 'profiles' / relative, digest, path.stat().st_size)
                    rows.append({'path': relative.as_posix(), 'sha256': digest})
        game.write(archive / 'archive.json', {'createdUtc': game.utcnow(), 'profileFiles': rows,
                                           'instanceId': instance, 'gameDirectory': receipt['gameDirectory'],
                                           'tracks': receipt.get('tracks', {}),
                                           'scope': 'Workspace profile snapshot; native PlayerPrefs are not included.'})
        return {'status': 'archived', 'instanceId': instance, 'archive': str(archive), 'profileFiles': len(rows),
                'message': 'Closed game saves preserved. Circuits and current progress remain available.'}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('package', nargs='?', type=Path)
    parser.add_argument('--instance', default='main', help='Standalone copy to use; defaults to the current main game.')
    parser.add_argument('--expect-installed-sha256', help='Install only if the current circuit still has this hash.')
    action = parser.add_mutually_exclusive_group()
    action.add_argument('--launch', action='store_true')
    action.add_argument('--finish', action='store_true')
    action.add_argument('--enable-telemetry', action='store_true', help='Enable driving telemetry for future project launches.')
    args = parser.parse_args(argv)
    if args.package and (args.launch or args.finish or args.enable_telemetry):
        parser.error('Supply one standalone operation at a time.')
    if args.expect_installed_sha256 and not args.package:
        parser.error('An installed hash applies only to a circuit deployment.')
    try:
        instance = game.instance_id(args.instance)
        if args.package:
            guard = {"expected_installed_sha256": args.expect_installed_sha256} if args.expect_installed_sha256 else {}
            result = deploy(args.package, instance=instance, **guard)
        elif args.launch and instance == game.HOTLAP_INSTANCE:
            root = game.ROOT
            with game.lock(root, game.base(root, instance) / 'hotlap-launch.lock'):
                print('Preparing the separate Circuit Super Expand hotlap copy.', flush=True)
                prepare_hotlap(root)
                print('Choose Free Practice to start hotlapping.', flush=True)
                result = game.launch(root, mode='local', execute=True, instance=instance)
        elif args.launch:
            print('Starting standalone Circuit Superstars. Choose Practice for your installed circuits.', flush=True)
            result = game.launch(mode='local', execute=True, instance=instance)
        elif args.finish:
            result = finish(instance=instance)
        elif args.enable_telemetry:
            if game.player_release(game.ROOT):
                raise ValueError('Driving telemetry is available only in the development project.')
            policy=game.owned(game.ROOT,game.base(game.ROOT)/'telemetry-policy.json')
            with game.lock(game.ROOT,game.base(game.ROOT)/'installation.lock'):
                if game.telemetry_disabled(game.ROOT):
                    game.write(policy,dict(schemaVersion=1,enabled=True))
            result=dict(status='ready',telemetryEnabled=True)
        else:
            parser.error('Supply an exported package, --launch, --finish or --enable-telemetry.')
        print(json.dumps(result, indent=2))
        return 0
    except (OSError, ValueError, KeyError, RuntimeError, subprocess.SubprocessError) as error:
        print('Standalone operation refused: ' + str(error), file=sys.stderr)
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
