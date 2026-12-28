"""Prepare an isolated Expand installation from a supported, owned copy of Circuit Superstars."""
from __future__ import annotations

import argparse
from contextlib import ExitStack, contextmanager
from pathlib import Path
import re
import subprocess
import sys
from tempfile import TemporaryDirectory
import uuid

import expand_edition_launcher as edition
import standalone_game as game
import standalone_tracks as tracks


@contextmanager
def locked_installations(root, *, include_server=False):
    directory = game.base(root)
    instances = game.owned(root, directory / 'instances')
    with ExitStack() as stack:
        stack.enter_context(game.lock(root, directory / 'installation.lock'))
        targets = {game.base(root, 'live-server')} if include_server else set()
        if instances.is_dir():
            targets.update(game.owned(root, path) for path in instances.iterdir() if path.is_dir())
        for instance in sorted(targets):
            stack.enter_context(game.lock(root, instance / 'installation.lock'))
        yield


def check_closed(root):
    with locked_installations(root):
        if game.owned(root, root / 'SteamSwitch/installed.json').exists():
            import steam_menu_install
            record = steam_menu_install.read_record(root)
            original = game.ordinary(record['original'])
            if original.is_dir():
                steam_menu_install.check_game_closed(original)


def payload_files(inventory):
    receipt = game.read(inventory)
    if receipt['schemaVersion'] != 1:
        raise ValueError('Unsupported Expand file inventory.')
    files = {}
    for row in receipt['files']:
        path = game.relative(row['path'])
        key = path.casefold()
        if key in files or not re.fullmatch(r'[a-f0-9]{64}', row['sha256']):
            raise ValueError('Invalid Expand file inventory entry: ' + key)
        files[key] = (path, row['sha256'])
    return files


def remove_retired_payload(root, distribution):
    previous = game.owned(root, distribution / 'previous-inventory.json')
    if not previous.is_file():
        return
    old_files = payload_files(previous)
    current_files = payload_files(distribution / 'inventory.json')
    for key in sorted(old_files.keys() - current_files.keys()):
        relative, expected = old_files[key]
        parts = key.split('/')
        if (parts[0] not in {'scripts', 'tools', 'src', '.venv', 'handling', 'licenses'}
                and parts[:2] not in (['build', 'handling-editor'], ['build', 'runtime'], ['build', 'track-tool'],
                                      ['distribution', 'circuits'])
                and key not in {'install-circuitsuperexpand.cmd', 'play-circuitsuperstars.cmd',
                                'handling-editor.cmd', 'start-here.txt',
                                'distribution/circuits.json', 'distribution/owned-game-build.json'}):
            continue
        path = game.owned(root, root / relative)
        if path.is_file() and game.digest(path) == expected:
            path.unlink()
            print('Removed retired Expand file: ' + key, flush=True)
    for track_id in tracks.RETIRED_CIRCUITS:
        folder = game.owned(root, distribution / 'circuits' / track_id)
        if folder.is_dir() and not any(folder.iterdir()):
            folder.rmdir()
    previous.unlink()


PLAY_COPIES = ('main', 'live-server')
BASELINE = 'reference/baseline/game-files.json'


def stage_circuits(root, stage, inventory):
    """Validate the exact two files we will deploy, even on a repair of the same release."""
    index = game.owned(root, root / 'distribution/circuits.json')
    if game.digest(index) != inventory['distribution/circuits.json'][1]:
        raise ValueError('Release circuit list differs from the compiled inventory.')
    packages = game.read(index)
    if not packages or len({row['trackId'] for row in packages}) != len(packages):
        raise ValueError('Expected distinct release circuits.')
    expected = set()
    captured = []
    for row in packages:
        track_id = row['trackId']
        if not re.fullmatch(r'cse\.[a-z0-9][a-z0-9.-]{2,63}', track_id) or track_id in tracks.RETIRED_CIRCUITS:
            raise ValueError('Invalid release circuit ID.')
        folder = 'distribution/circuits/' + track_id
        for name in tracks.PACKAGE_FILES:
            relative = folder + '/' + name
            expected.add(relative)
            source = game.owned(root, root / relative)
            game.copy_verified(source, stage / relative, inventory[relative][1], source.stat().st_size)
        staged, manifest, payloads = tracks.capture_export(stage, stage / folder)
        if manifest['trackId'] != track_id or manifest['contentSha256'] != row['contentSha256']:
            raise ValueError('Download differs from the release circuit inventory: ' + track_id)
        tracks.validate_package(root, staged)
        captured.append((root / folder, manifest, payloads))
    if expected != {key for key in inventory if key.startswith('distribution/circuits/')}:
        raise ValueError('Release inventory and circuit list disagree.')
    return captured


def check_copy(root, instance, captured):
    installed = game.verify_install(root, instance=instance)
    folder = game.owned(root, game.base(root, instance) / 'game' / game.TRACKS)
    expected = {manifest['trackId'] for _, manifest, _ in captured}
    if set(installed.get('tracks', {})) != expected or {p.name for p in folder.iterdir()} != expected:
        raise ValueError('Installed circuit set differs from setup in ' + instance)
    for _, manifest, payloads in captured:
        key = manifest['trackId']
        prefix = game.TRACKS + key + '/'
        if (installed['tracks'][key]['contentSha256'] != manifest['contentSha256']
                or {p.name for p in (folder / key).iterdir()} != set(tracks.PACKAGE_FILES)
                or any(installed['files'][prefix + name]['sha256'] != game.bytes_digest(data)
                       for name, data in payloads.items())):
            raise ValueError('Installed circuit files differ from setup in ' + instance + ': ' + key)
    return installed


def stage_copy(root, stage, instance, captured):
    """Import from the original into an empty tree. Never repair game files in place."""
    directory = game.base(root, instance)
    previous = game.owned(root, directory / 'installation.json')
    active = game.owned(root, directory / 'game')
    if previous.exists():
        old = game.read(previous)
        if (old.get('schemaVersion') != 1 or old.get('state') != 'ready'
                or old.get('instanceId', 'main') != instance or old.get('gameDirectory') != str(active)
                or old.get('companyName') != game.COMPANY or old.get('productName') != game.instance_product(instance)):
            raise ValueError('Cannot replace an unrelated game copy: ' + instance)
    elif active.exists() or (directory / 'original-globalgamemanagers').exists():
        raise ValueError('Unrecognised game files preserved in ' + instance)
    print('Preparing clean Expand game files for ' + instance + '...', flush=True)
    game.prepare(stage, instance=instance)
    staged = game.base(stage, instance)
    # Player profiles (including paint), handling, native saves and settings live
    # outside "game". Only bring back user configs, never stale loader caches.
    config = game.owned(root, active / 'BepInEx/config')
    if config.is_dir():
        for path in config.glob('*.cfg'):
            relative = path.relative_to(active).as_posix()
            if relative.casefold() in {tracks.CATALOGUE.casefold(), game.BOOTSTRAP_CONFIG.casefold()}:
                continue  # Generated by the new installation.
            source = game.owned(root, path)
            game.copy_verified(source, staged / 'game' / relative, game.digest(source), source.stat().st_size)
    tracks.reinstall_release(stage, captured, instance=instance)
    verified = check_copy(stage, instance, captured)
    verified['gameDirectory'] = str(active)
    game.write(staged / 'installation.json', verified)


def activate(root, stage, captured):
    """Commit both installations together under their locks, keeping rollback outside staging."""
    revision = 'setup-' + uuid.uuid4().hex[:12]
    archive = game.owned(root, game.base(root) / 'revisions' / revision)
    moves = []

    def replace(path, backup):
        target = game.owned(root, path)
        replacement = game.owned(stage, stage / target.relative_to(root))
        backup = game.owned(root, backup)
        if target.exists():
            backup.parent.mkdir(parents=True, exist_ok=True)
            target.rename(backup)
            moves.append((backup, target))
        target.parent.mkdir(parents=True, exist_ok=True)
        replacement.rename(target)
        moves.append((target, replacement))

    game.release_verification_files()
    try:
        replace(root / BASELINE, archive / 'game-files.json')
        # Quarantine stray package files left by older installers or ZIP overlays.
        distribution = root / 'distribution/circuits'
        expected = {manifest['trackId'] for _, manifest, _ in captured}
        if ({path.name for path in distribution.iterdir()} != expected
                or any({p.name for p in (distribution / key).iterdir()} != set(tracks.PACKAGE_FILES)
                       for key in expected)):
            replace(distribution, archive / 'distribution-circuits')
        fingerprints = set()
        for instance in PLAY_COPIES:
            directory = game.base(root, instance)
            for item in ('game', 'original-globalgamemanagers', 'installation.json'):
                replace(directory / item, directory / 'revisions' / revision / item)
            receipt = check_copy(root, instance, captured)
            fingerprints.add(game.content_fingerprint(receipt))
        if len(fingerprints) != 1:
            raise ValueError('The Expand client and private server differ after setup.')
    except BaseException:
        game.release_verification_files()
        for source, target in reversed(moves):
            source.rename(target)
        raise

    # Keep earlier circuit revisions, configs and any unknown/modified files
    # outside the active tree. Reclaim the duplicate, byte-identical base game.
    for instance in PLAY_COPIES:
        previous = game.base(root, instance) / 'revisions' / revision / 'game'
        if previous.is_dir():
            for name, row in game.baseline(root)[1].items():
                try:
                    path = game.owned(previous, previous / name)
                    if path.is_file() and path.stat().st_nlink == 1 and game.digest(path) == row['sha256']:
                        path.unlink()
                except (ValueError, OSError):
                    print('Preserved an older Expand file for review: ' + name, flush=True)


@game.verification_batch()
def install(original, root=game.ROOT, *, steam_setup=False):
    root = game.ordinary(Path(root).absolute())
    original = game.ordinary(Path(original).expanduser().absolute())
    if original.is_relative_to(root) or root.is_relative_to(original):
        raise ValueError('Extract Expand outside the original Circuit Superstars directory.')
    if not (original / game.EXE).is_file():
        raise ValueError('Choose the Circuit Superstars folder containing ' + game.EXE + '.')
    if game.packaged_release(root):
        raise ValueError('Extract this patch into its own folder before running setup.')

    distribution = game.owned(root, root / 'distribution')
    inventory = payload_files(distribution / 'inventory.json')
    owned_build = distribution / 'owned-game-build.json'
    if game.digest(owned_build) != inventory['distribution/owned-game-build.json'][1]:
        raise ValueError('Owned game contract differs from the release inventory.')
    supported = game.read(owned_build)
    if 'distribution/steam-menu/circuitsuperexpand.steammenu.dll' in inventory:
        steam_setup = True  # Manual repair from the installed entry point.
    if steam_setup:
        import steam_menu_install
        edition.verify_original(root, original)
        manifest = game.ordinary(original.parent.parent / f'appmanifest_{edition.APP_ID}.acf')
        builds = re.findall(r'^\s*"buildid"\s+"([0-9]+)"\s*$', manifest.read_text(encoding='utf-8-sig'),
                            re.MULTILINE | re.IGNORECASE)
        if builds != [supported['steamBuildId']]:
            raise ValueError('Setup supports Steam build ' + supported['steamBuildId'] + ' of Circuit Superstars.')
    with locked_installations(root, include_server=True):
        with TemporaryDirectory(prefix='i', dir=root) as scratch:
            stage = game.owned(root, Path(scratch))
            game.write(stage / BASELINE, {**supported, 'gameDirectory': str(original)})
            for source in game.runtime_sources(root).values():
                relative = source.relative_to(root)
                digest = inventory[relative.as_posix().casefold()][1]
                game.copy_verified(source, stage / relative, digest, source.stat().st_size)
            try:
                captured = stage_circuits(root, stage, inventory)
                for instance in PLAY_COPIES:
                    stage_copy(root, stage, instance, captured)
                with ExitStack() as activation:
                    if steam_setup:
                        activation.enter_context(steam_menu_install.install(root, original, inventory))
                    activate(root, stage, captured)
            finally:
                game.release_verification_files()
        if steam_setup:
            legacy = game.owned(root, root / 'Enable-Steam-Play.txt')
            if legacy.is_file() and legacy.stat().st_size < 65536 and edition.steam_launch_options(root) in legacy.read_text(encoding='utf-8-sig', errors='replace').splitlines():
                legacy.unlink()
            remove_retired_payload(root, distribution)
    return len(captured)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('original', nargs='?', type=Path, help='Original Steam game installation directory')
    action = parser.add_mutually_exclusive_group()
    action.add_argument('--steam-setup', action='store_true', help='Verify Steam and install the main-menu edition switch.')
    action.add_argument('--remove-menu', action='store_true', help='Remove the owned Steam menu files.')
    action.add_argument('--check-closed', action='store_true', help='Check the installed game and server locks without launching.')
    args = parser.parse_args(argv)
    try:
        if args.remove_menu:
            import steam_menu_install
            with locked_installations(game.ROOT, include_server=True):
                steam_menu_install.remove(game.ROOT)
            return 0
        if args.check_closed:
            check_closed(game.ROOT)
            return 0
        original = args.original
        if original is None:
            if args.steam_setup:
                raise ValueError('Select a Steam game folder in Setup.')
            baseline = game.ROOT / 'reference/baseline/game-files.json'
            configured = game.read(baseline).get('gameDirectory') if baseline.is_file() else None
            if configured:
                original = Path(configured)
            else:
                print('In Steam, choose Circuit Superstars > Manage > Browse local files.')
                location = input('Paste the game folder path and press Enter: ').strip().strip('"')
                if not location:
                    raise ValueError('A game folder is required.')
                original = Path(location)
        count = install(original, steam_setup=args.steam_setup)
        print(f'Expand is ready with {count} release circuits.')
        return 0
    except (EOFError, KeyError, OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        print('Expand setup stopped. ' + str(error), file=sys.stderr)
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
