"""Prepare and supervise the separate private standalone experiment.

This never invokes Steam, edits the editor's test copy, or installs firewall rules.
Launch is a dry run unless --execute is supplied. Local Practice and bounded
private multiplayer development modes use separate verified installations.
"""
from __future__ import annotations

import argparse
import configparser
from contextlib import contextmanager, nullcontext
from datetime import datetime, timezone
import hashlib
import ipaddress
import json
import math
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import subprocess
import sys
import threading
import time
import uuid

ROOT = Path(__file__).resolve().parents[1]
COMPANY = 'CircuitSuperExpand.Standalone'
PRODUCT = 'CircuitSuperstars-standalone-dev'
HOTLAP_INSTANCE = 'hotlap'
MAIN = 'circuit-superstars_Data/Managed/Assembly-CSharp.dll'
SETTINGS = 'circuit-superstars_Data/globalgamemanagers'
EXE = 'circuit-superstars.exe'
PLUGIN = 'BepInEx/plugins/Standalone/CircuitSuperExpand.StandaloneRuntime.dll'
JSON_DLL = 'BepInEx/plugins/Standalone/Newtonsoft.Json.dll'
CIRCUIT_DLL = 'BepInEx/plugins/CircuitSuperExpand/CircuitSuperExpand.RuntimeIntegration.dll'
FORMAT_DLL = 'BepInEx/plugins/CircuitSuperExpand/CircuitSuperExpand.TrackFormat.dll'
TRACKS = 'BepInEx/plugins/CircuitSuperExpand/tracks/'
BOOTSTRAP_CONFIG = 'BepInEx/config/BepInEx.cfg'
BOOTSTRAP_SECTION = 'Preloader.Entrypoint'
BOOTSTRAP = {'Assembly': 'Assembly-CSharp.dll', 'Type': 'AppBoot', 'Method': 'OnLoad'}
BOOTSTRAP_DEFAULT = {'Assembly': 'UnityEngine.CoreModule.dll', 'Type': 'Application', 'Method': '.cctor'}
EXPECTED_MAIN_SHA256 = 'f171fdbdf51ae449bb366e6e32a590ce6c1e7f0bce4a802a7b511fabf45e4dcd'
PROFILE = re.compile(r'[a-z0-9][a-z0-9_-]{0,39}\Z', re.ASCII)
RESERVED = {'CON', 'PRN', 'AUX', 'NUL', *(f'COM{i}' for i in range(10)),
            *(f'LPT{i}' for i in range(10))}
CORE_FILES = ('0Harmony.dll', '0Harmony20.dll', 'BepInEx.dll',
              'BepInEx.Harmony.dll', 'BepInEx.Preloader.dll', 'HarmonyXInterop.dll',
              'Mono.Cecil.dll', 'Mono.Cecil.Mdb.dll', 'Mono.Cecil.Pdb.dll',
              'Mono.Cecil.Rocks.dll', 'MonoMod.RuntimeDetour.dll', 'MonoMod.Utils.dll')

_verification_local = threading.local()


class _VerificationBatch:
    """Reuse hashes only while Windows prevents writes to those exact files.

    This is an in-memory, operation-scoped optimization, never a receipt or
    timestamp trust cache. Every lookup reopens the current path. Held files
    cannot be overwritten; replacements have a different identity and are
    hashed. Guarded updates release these handles before changing any files.
    Unsupported platforms/filesystems use ordinary full hashing.
    """
    def __init__(self):
        self.files = {}

    def close(self, directory=None):
        for path in list(self.files):
            if directory is None or path.is_relative_to(directory):
                _, stream, _ = self.files.pop(path)
                stream.close()

    def digest(self, path):
        if os.name != 'nt':
            return digest(path)
        import ctypes
        import msvcrt
        kernel = ctypes.WinDLL('kernel32', use_last_error=True)
        kernel.CreateFileW.argtypes = [ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32,
                                      ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_void_p]
        kernel.CreateFileW.restype = ctypes.c_void_p
        kernel.CloseHandle.argtypes = [ctypes.c_void_p]
        # FILE_SHARE_READ | FILE_SHARE_DELETE permits rename/delete where the
        # filesystem supports it, but always denies overwriting cached bytes.
        handle = kernel.CreateFileW(str(path), 0x80000000, 0x1 | 0x4, None, 3, 0x80, None)
        if handle == ctypes.c_void_p(-1).value:
            return digest(path)  # An existing writer must never become a cache hit.
        try:
            descriptor = msvcrt.open_osfhandle(handle, os.O_RDONLY | os.O_BINARY)
        except BaseException:
            kernel.CloseHandle(handle)
            raise
        stream = os.fdopen(descriptor, 'rb')
        keep = False
        try:
            stat = os.fstat(stream.fileno())
            identity = (stat.st_dev, stat.st_ino, stat.st_size, stat.st_mtime_ns)
            cached = self.files.get(path)
            if stat.st_ino and cached is not None and cached[0] == identity:
                return cached[2]
            value = hashlib.file_digest(stream, 'sha256').hexdigest()
            if stat.st_ino and len(self.files) < 2048:
                if cached is not None:
                    cached[1].close()
                self.files[path] = (identity, stream, value)
                keep = True
            return value
        finally:
            if not keep:
                stream.close()


@contextmanager
def verification_batch():
    """Share protected installed-file hashes through nested preparation calls."""
    existing = getattr(_verification_local, 'batch', None)
    if existing is not None:
        yield existing
        return
    batch = _VerificationBatch()
    _verification_local.batch = batch
    try:
        yield batch
    finally:
        batch.close()
        del _verification_local.batch


def _installation_digest(path):
    return _checked_file_digest(ordinary(path))


def _checked_file_digest(path):
    """Hash an ordinary path checked immediately by the caller."""
    batch = getattr(_verification_local, 'batch', None)
    if batch is not None:
        return batch.digest(path)
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def release_verification_files(directory=None):
    batch = getattr(_verification_local, 'batch', None)
    if batch is not None:
        batch.close(directory)


def utcnow():
    return datetime.now(timezone.utc).isoformat()


def digest(path):
    with ordinary(path).open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def bytes_digest(data):
    return hashlib.sha256(data).hexdigest()


def ordinary(path):
    path = Path(os.path.abspath(path))
    for item in (path, *path.parents):
        if item.is_symlink() or getattr(item, 'is_junction', lambda: False)():
            raise ValueError('Linked paths are not permitted: ' + str(item))
    if path.resolve() != path:
        raise ValueError('Noncanonical path: ' + str(path))
    return path


def native_profile_path(path, product):
    return ordinary(path)


def owned(root, path):
    root, path = ordinary(root), ordinary(path)
    if not path.is_relative_to(root):
        raise ValueError('Standalone path escaped the workspace.')
    return path


def relative(value):
    if not isinstance(value, str) or not value or '\\' in value or ':' in value:
        raise ValueError('Unsafe relative path.')
    path = PurePosixPath(value)
    if path.is_absolute() or str(path) != value:
        raise ValueError('Noncanonical relative path.')
    for part in path.parts:
        if (part in ('.', '..') or part.endswith((' ', '.'))
                or any(ord(c) < 32 or c in '<>"|?*' for c in part)):
            raise ValueError('Unsafe path component.')
        if part.split('.')[0].upper() in RESERVED:
            raise ValueError('Reserved Windows path component.')
    return value


def profile_id(value):
    if not isinstance(value, str) or not PROFILE.fullmatch(value) or value.upper() in RESERVED:
        raise ValueError('Profile must be 1-40 lowercase ASCII letters, digits, hyphens or underscores.')
    return value


def instance_id(value):
    try:
        value = profile_id(value)
    except ValueError as error:
        raise ValueError('Instance must be a safe lowercase ASCII ID of at most 40 characters.') from error
    if value == 'dev':
        raise ValueError('Instance dev is reserved because its native product would collide with main.')
    return value


def instance_product(instance='main'):
    instance = instance_id(instance)
    return PRODUCT if instance == 'main' else 'CircuitSuperstars-standalone-' + instance


def platform_user_id(instance, profile):
    instance, profile = instance_id(instance), profile_id(profile)
    # A dot cannot occur inside either validated ID, so different instance/profile
    # tuples cannot collapse to the same private user string.
    return 'cse-' + ('' if instance == 'main' else instance + '.') + profile


def display_name(value):
    if not isinstance(value, str) or not 1 <= len(value.strip()) <= 25 or any(ord(c) < 32 for c in value):
        raise ValueError('Display name must contain 1-25 printable characters.')
    return value.strip()


def read(path):
    # Windows may briefly deny a reader while another owned process atomically
    # replaces a live receipt. Retry only these transient filesystem failures;
    # malformed JSON, linked paths and identity mismatches remain errors.
    for attempt in range(5):
        try:
            return json.loads(ordinary(path).read_text(encoding='utf-8-sig'))
        except (PermissionError, FileNotFoundError):
            if attempt == 4:
                raise
            time.sleep(.025)


def write(path, value):
    path = ordinary(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(path.name + '.' + uuid.uuid4().hex + '.tmp')
    with temporary.open('x', encoding='utf-8', newline='\n') as stream:
        json.dump(value, stream, indent=2)
        stream.write('\n')
        stream.flush()
        os.fsync(stream.fileno())
    for attempt in range(5):
        try:
            os.replace(temporary, path)
            break
        except PermissionError:
            if attempt == 4:
                raise
            time.sleep(.025)


def player_release(root):
    # Steam Setup and the patch ZIP both ship the owned-game manifest.
    return owned(root, Path(root) / 'distribution/owned-game-build.json').is_file() or packaged_release(root)


def telemetry_disabled(root=ROOT):
    if player_release(root):
        return True
    path = owned(root, Path(root) / 'build/standalone/telemetry-policy.json')
    if not path.exists():
        return False
    policy = json.loads(path.read_text(encoding='utf-8'))
    if policy.get('schemaVersion') != 1 or type(policy.get('enabled')) is not bool:
        raise ValueError('Invalid standalone telemetry policy.')
    return not policy['enabled']


def position_pylon_updates_disabled(root=ROOT):
    path = owned(root, Path(root) / 'build/standalone/runtime-features.json')
    if not path.exists():
        return False
    policy = json.loads(path.read_text(encoding='utf-8'))
    value = policy.get('positionPylonLiveUpdates', True)
    if policy.get('schemaVersion') != 1 or type(value) is not bool:
        raise ValueError('Invalid standalone position-pylon policy.')
    return not value


def base(root, instance='main'):
    instance = instance_id(instance)
    directory = owned(root, Path(root) / 'build/standalone')
    return directory if instance == 'main' else owned(root, directory / 'instances' / instance)


@contextmanager
def lock(root, path, *, shared=False):
    if type(shared) is not bool:
        raise ValueError('Lock mode must be explicit shared or exclusive.')
    path = owned(root, path)
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.exists() and path.stat().st_nlink != 1:
        raise ValueError('Standalone lock must be an independent file.')
    stream = path.open('a+b')
    try:
        stream.seek(0, 2)
        if stream.tell() == 0:
            stream.write(b'\0')
            stream.flush()
        stream.seek(0)
        try:
            if os.name == 'nt':
                import msvcrt
                if shared:
                    # Lock the same byte used by existing exclusive preparation
                    # locks. Readers coexist, but every ordinary launch/deploy is
                    # excluded until the last worker closes its own handle.
                    import ctypes
                    from ctypes import wintypes
                    class Overlapped(ctypes.Structure):
                        _fields_ = [('Internal', ctypes.c_size_t), ('InternalHigh', ctypes.c_size_t),
                                    ('Offset', wintypes.DWORD), ('OffsetHigh', wintypes.DWORD),
                                    ('hEvent', wintypes.HANDLE)]
                    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
                    kernel.LockFileEx.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.DWORD,
                                                 wintypes.DWORD, wintypes.DWORD, ctypes.POINTER(Overlapped)]
                    kernel.LockFileEx.restype = wintypes.BOOL
                    overlapped = Overlapped()
                    if not kernel.LockFileEx(msvcrt.get_osfhandle(stream.fileno()), 1, 0, 1, 0, ctypes.byref(overlapped)):
                        raise ctypes.WinError(ctypes.get_last_error())
                else:
                    msvcrt.locking(stream.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(stream, (fcntl.LOCK_SH if shared else fcntl.LOCK_EX) | fcntl.LOCK_NB)
        except OSError as error:
            raise ValueError('Standalone preparation or this profile is already in use.') from error
        yield
    finally:
        stream.close()  # OS-held lock is released, including after an abnormal process exit.


def packaged_release(root):
    path = owned(root, Path(root) / 'distribution/release.json')
    if not path.exists():
        return False
    value = read(path)
    if (value.get('schemaVersion') != 1 or value.get('platform') != 'standalone'
            or value.get('steamRequired') is not False):
        raise ValueError('Invalid standalone release manifest.')
    return True


def baseline(root):
    name = 'distribution/baseline.json' if packaged_release(root) else 'reference/baseline/game-files.json'
    path = owned(root, Path(root) / name)
    value = read(path)
    if value.get('steamAppId') != '1097130' or value.get('steamBuildId') != '14824651':
        raise ValueError('Unsupported game baseline; this prototype is pinned to build 14824651.')
    rows = {}
    folded = set()
    for row in value['files']:
        name = relative(row['path'])
        if name.casefold() in folded or not re.fullmatch(r'[0-9a-f]{64}', str(row.get('sha256', ''))):
            raise ValueError('Duplicate baseline path or malformed file hash.')
        if type(row.get('size')) is not int or row['size'] < 0:
            raise ValueError('Malformed baseline size.')
        folded.add(name.casefold())
        rows[name] = row
    if not {EXE, MAIN, SETTINGS}.issubset(rows) or rows[MAIN]['sha256'] != EXPECTED_MAIN_SHA256:
        raise ValueError('The supported game assembly/identity is missing from the baseline.')
    return value, rows, digest(path)


def runtime_sources(root):
    root = ordinary(root)
    if packaged_release(root):
        names = ('winhttp.dll', 'doorstop_config.ini', '.doorstop_version', PLUGIN, JSON_DLL,
                 CIRCUIT_DLL, FORMAT_DLL, *('BepInEx/core/' + name for name in CORE_FILES))
        result = {name: owned(root, root / 'distribution/runtime' / name) for name in names}
        if any(not path.is_file() for path in result.values()):
            raise ValueError('Bundled standalone runtime is incomplete. Reinstall the Alpha.')
        return result
    result = {name: owned(root, root / 'tools/bepinex' / name)
              for name in ('winhttp.dll', 'doorstop_config.ini', '.doorstop_version')}
    result.update({'BepInEx/core/' + name: owned(root, root / 'tools/bepinex/BepInEx/core' / name)
                   for name in CORE_FILES})
    result[PLUGIN] = owned(root, root / 'src/StandaloneRuntime/bin/Release/netstandard2.0/CircuitSuperExpand.StandaloneRuntime.dll')
    result[JSON_DLL] = owned(root, root / 'tools/nuget/newtonsoft.json/13.0.3/lib/netstandard2.0/Newtonsoft.Json.dll')
    for name in (CIRCUIT_DLL, FORMAT_DLL):
        result[name] = owned(root, root / 'build/runtime' / Path(name).name)
    for name, source in result.items():
        if not source.is_file():
            raise ValueError('Required standalone build/dependency is missing: ' + str(source))
    return result


def patch_settings(data, *, product=PRODUCT):
    from windows_game_identity import _objects, _validate_patch
    file, _, settings = _objects(data)
    tree = settings.read_typetree()
    tree['companyName'], tree['productName'] = COMPANY, product
    settings.save_typetree(tree)
    result = file.save()
    _validate_patch(data, result, COMPANY, product)
    return result


def copy_verified(source, destination, expected_hash, expected_size):
    source, destination = ordinary(source), ordinary(destination)
    destination.parent.mkdir(parents=True, exist_ok=True)
    with source.open('rb') as src, destination.open('xb') as dst:
        shutil.copyfileobj(src, dst, 1024 * 1024)
    if destination.stat().st_size != expected_size or digest(destination) != expected_hash:
        raise ValueError('Copied bytes differ from verified input: ' + str(destination))
    if destination.stat().st_nlink != 1:
        raise ValueError('The standalone copy is not an independent file.')


def generated(name):
    return name == 'BepInEx/LogOutput.log' or name.startswith(('BepInEx/config/', 'BepInEx/cache/'))


def bootstrap_state(path):
    """Validate semantics because BepInEx itself reformats its generated config."""
    path = ordinary(path)
    if not path.exists():
        return 'missing', None
    if not path.is_file() or path.stat().st_nlink != 1:
        raise ValueError('Bootstrap configuration must be an independent file.')
    data = path.read_bytes()
    parser = configparser.ConfigParser(interpolation=None, strict=True, empty_lines_in_values=False)
    parser.optionxform = str
    try:
        parser.read_string(data.decode('utf-8-sig'))
        if parser.defaults() or not parser.has_section(BOOTSTRAP_SECTION):
            raise ValueError('Missing or ambiguous preloader entrypoint section.')
        values = dict(parser.items(BOOTSTRAP_SECTION))
    except (configparser.Error, UnicodeError) as error:
        raise ValueError('Malformed bootstrap configuration; preserved.') from error
    if values == BOOTSTRAP:
        return 'ready', data
    if values == BOOTSTRAP_DEFAULT:
        return 'default', data
    raise ValueError('Unknown preloader entrypoint configuration; preserved.')


def bootstrap_update(path):
    state, data = bootstrap_state(path)
    if state == 'ready':
        return None
    if state == 'missing':
        return ('[Preloader.Entrypoint]\n\n' + '\n'.join(key + ' = ' + value for key, value in BOOTSTRAP.items()) + '\n').encode()
    # Preserve every unrelated line, comment, spacing and newline of the known
    # default generated file. Only the three exact entrypoint values are changed.
    lines = data.decode('utf-8-sig').splitlines(keepends=True)
    in_section = False
    changed = set()
    for index, line in enumerate(lines):
        section = re.match(r'^\s*\[([^\]]+)\]\s*$', line)
        if section:
            in_section = section.group(1) == BOOTSTRAP_SECTION
            continue
        if in_section:
            entry = re.match(r'^(\s*(Assembly|Type|Method)\s*=\s*)([^\r\n]*)(\r?\n)?$', line)
            if entry:
                lines[index] = entry.group(1) + BOOTSTRAP[entry.group(2)] + (entry.group(4) or '')
                changed.add(entry.group(2))
    if changed != set(BOOTSTRAP):
        raise ValueError('Could not safely update exact default entrypoint lines.')
    return (b'\xef\xbb\xbf' if data.startswith(b'\xef\xbb\xbf') else b'') + ''.join(lines).encode('utf-8')


def apply_bootstrap(root, path, data, revision=None):
    path = owned(root, path)
    if data is None:
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.exists():
        if revision is None:
            raise ValueError('An existing bootstrap config needs a preservation revision.')
        copy_verified(path, owned(root, revision / BOOTSTRAP_CONFIG), digest(path), path.stat().st_size)
    temporary = path.with_name(path.name + '.' + uuid.uuid4().hex + '.tmp')
    with temporary.open('xb') as stream:
        stream.write(data)
        stream.flush()
        os.fsync(stream.fileno())
    os.replace(temporary, path)
    if bootstrap_state(path)[0] != 'ready':
        raise ValueError('The early standalone bootstrap configuration was not established.')


def verify_install(root, *, allow_bootstrap_migration=False, allow_runtime_migration=False, instance='main'):
    root = ordinary(root)
    instance = instance_id(instance)
    product = instance_product(instance)
    directory = base(root, instance)
    target = owned(root, directory / 'game')
    receipt = read(directory / 'installation.json')
    _, original_rows, baseline_hash = baseline(root)
    if (receipt.get('schemaVersion') != 1 or receipt.get('state') != 'ready'
            or receipt.get('instanceId', 'main') != instance
            or receipt.get('gameDirectory') != str(target)
            or receipt.get('baselineSha256') != baseline_hash
            or receipt.get('companyName') != COMPANY or receipt.get('productName') != product):
        raise ValueError('Standalone installation receipt does not match this workspace/build.')
    rows = receipt.get('files', {})
    required = set(original_rows) | {PLUGIN, JSON_DLL, 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version'} | {
        'BepInEx/core/' + filename for filename in CORE_FILES}
    if not allow_runtime_migration or {CIRCUIT_DLL, FORMAT_DLL} & set(rows):
        required |= {CIRCUIT_DLL, FORMAT_DLL}
    tracks = receipt.get('tracks', {})
    if not isinstance(tracks, dict) or len(tracks) > 64:
        raise ValueError('Invalid standalone track inventory.')
    for track_id in tracks:
        if not re.fullmatch(r'cse\.[a-z0-9][a-z0-9.-]{2,63}', track_id):
            raise ValueError('Invalid installed track identity.')
        required.update(TRACKS + track_id + '/' + name for name in ('manifest.json', 'track.json'))
    if set(rows) != required:
        raise ValueError('Standalone receipt file inventory differs from the allowed installation.')
    # Walk the real tree once. Never use receipt paths to open files. Check every
    # ancestor for links before hashing, including generated files and directories.
    # A suppressed enumeration error could conceal an unowned plugin.
    def walk_failed(error):
        raise error

    missing = set(rows)
    for parent, directories, files in os.walk(target, followlinks=False, onerror=walk_failed):
        for name in directories:
            ordinary(Path(parent) / name)
        for name in files:
            candidate = ordinary(Path(parent) / name)
            rel = candidate.relative_to(target).as_posix()
            info = candidate.stat()
            if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
                raise ValueError('Linked runtime data in standalone installation: ' + rel)
            if rel not in rows:
                if generated(rel):
                    continue
                raise ValueError('Unowned file in standalone installation: ' + rel)
            row = rows[rel]
            if info.st_size != row.get('size') or _checked_file_digest(candidate) != row.get('sha256'):
                raise ValueError('Standalone file was changed outside preparation: ' + rel)
            if rel in original_rows and rel != SETTINGS and row['sha256'] != original_rows[rel]['sha256']:
                raise ValueError('Original game file differs from the baseline: ' + rel)
            missing.remove(rel)
    if missing:
        raise ValueError('Missing or non-independent standalone file: ' + min(missing))
    seed = owned(root, directory / 'original-globalgamemanagers')
    if _installation_digest(seed) != original_rows[SETTINGS]['sha256']:
        raise ValueError('Standalone original identity seed differs from the baseline.')
    from windows_game_identity import _validate_patch
    _validate_patch(seed.read_bytes(), (target / SETTINGS).read_bytes(), COMPANY, product)
    bootstrap, _ = bootstrap_state(target / BOOTSTRAP_CONFIG)
    if bootstrap != 'ready' and not allow_bootstrap_migration:
        raise ValueError('Early standalone bootstrap is missing or still uses the original default; run prepare before launch.')
    return receipt


@verification_batch()
def prepare(root=ROOT, *, instance='main', attached_client=None):
    root = ordinary(root)
    instance = instance_id(instance)
    product = instance_product(instance)
    directory = base(root, instance)
    target = owned(root, directory / 'game')
    with lock(root, directory / 'installation.lock'):
        baseline_value, original_rows, baseline_hash = baseline(root)
        sources = runtime_sources(root)
        if attached_client is not None:
            # A build may finish while the host is playing. Its dedicated
            # server must use the host's loaded build, not newer build outputs.
            if instance != 'live-server':
                raise ValueError('An attached runtime may prepare only its private server.')
            binding, source_receipt = attached_installation(root, attached_client)
            source_game = owned(root, base(root, binding['instanceId']) / 'game')
            for name in sources:
                if source_receipt['files'].get(name, {}).get('role') != 'runtime':
                    raise ValueError('The running host lacks a required verified runtime file: ' + name)
            sources = {name: owned(root, source_game / name) for name in sources}
        if target.exists():
            receipt = verify_install(root, allow_bootstrap_migration=True, allow_runtime_migration=True, instance=instance)
            # A packaged baseline can contain app-local runtime dependencies.
            # Preserve their main-copy classification: content fingerprints bind
            # both bytes and role, even though the native identity is per copy.
            role_changes = {}
            if packaged_release(root) and instance != 'main':
                main_receipt = verify_install(root)
                role_changes = {name: main_receipt['files'][name]['role'] for name in original_rows
                                if name != SETTINGS and receipt['files'][name]['role'] != main_receipt['files'][name]['role']}
            configuration = bootstrap_update(target / BOOTSTRAP_CONFIG)
            changes = {name: source for name, source in sources.items()
                       if name not in receipt['files'] or digest(source) != receipt['files'][name]['sha256']}
            if not changes and configuration is None and not role_changes:
                return {'status': 'ready', 'changed': False, 'instanceId': instance, 'gameDirectory': str(target)}
            release_verification_files()
            revision = owned(root, directory / 'revisions' / uuid.uuid4().hex)
            revision.mkdir(parents=True)
            write(revision / 'installation.json', receipt)
            apply_bootstrap(root, target / BOOTSTRAP_CONFIG, configuration, revision)
            for name, role in role_changes.items():
                receipt['files'][name]['role'] = role
            for name, source in changes.items():
                old = target / name
                if name in receipt['files']:
                    copy_verified(old, revision / name, receipt['files'][name]['sha256'], receipt['files'][name]['size'])
                old.parent.mkdir(parents=True, exist_ok=True)
                candidate = old.with_name(old.name + '.' + uuid.uuid4().hex + '.tmp')
                new_hash, new_size = digest(source), source.stat().st_size
                copy_verified(source, candidate, new_hash, new_size)
                os.replace(candidate, old)
                receipt['files'][name] = {'sha256': new_hash, 'size': new_size, 'role': 'runtime'}
            receipt['updatedUtc'] = utcnow()
            receipt['instanceId'] = instance
            write(directory / 'installation.json', receipt)
            verify_install(root, instance=instance)
            return {'status': 'ready', 'changed': True, 'updatedRuntimeFiles': list(changes),
                    'normalizedFileRoles': sorted(role_changes),
                    'bootstrapConfigured': configuration is not None, 'instanceId': instance, 'gameDirectory': str(target)}
        if (directory / 'installation.json').exists():
            raise ValueError('Existing standalone receipt has no game directory; preserved for review.')
        bundled = packaged_release(root)
        if bundled:
            if instance == 'main':
                raise ValueError('Bundled main game is missing. Reinstall the Alpha.')
            source_root = owned(root, base(root) / 'game')
            main_receipt = verify_install(root)
        else:
            source_root = ordinary(baseline_value['gameDirectory'])
        if (not bundled and source_root.is_relative_to(base(root))) or target.is_relative_to(source_root):
            raise ValueError('Original game and experimental destination overlap.')
        def original_source(name):
            return base(root) / 'original-globalgamemanagers' if bundled and name == SETTINGS else source_root / name
        for name, row in original_rows.items():
            path = ordinary(original_source(name))
            if not path.is_file() or path.stat().st_size != row['size'] or digest(path) != row['sha256']:
                raise ValueError('Original game differs from baseline: ' + name)
        # All source bytes and required dependencies are checked before creating the copy.
        original_settings = original_source(SETTINGS).read_bytes()
        patched_settings = (patch_settings(original_settings) if instance == 'main'
                            else patch_settings(original_settings, product=product))
        # The longest shipped shader bundle has a 122-character relative path.
        # At a 50-character install root and 40-character instance ID, a full
        # UUID here exceeded Windows MAX_PATH before the final rename to game.
        # This directory is exclusively locked and mkdir rejects any collision.
        pending = owned(root, directory / ('preparing-' + uuid.uuid4().hex if instance == 'main'
                                          else 'p-' + uuid.uuid4().hex[:12]))
        pending.mkdir(parents=True)
        rows = {}
        for name, row in original_rows.items():
            copy_verified(original_source(name), pending / name, row['sha256'], row['size'])
            rows[name] = {'size': row['size'], 'sha256': row['sha256'],
                          'role': main_receipt['files'][name]['role'] if bundled else 'game'}
        (pending / SETTINGS).write_bytes(patched_settings)
        rows[SETTINGS] = {'size': len(patched_settings), 'sha256': bytes_digest(patched_settings), 'role': 'identity'}
        for name, source in sources.items():
            if name.casefold() in {entry.casefold() for entry in original_rows}:
                raise ValueError('Loader path overlaps an original game file: ' + name)
            source_hash, source_size = digest(source), source.stat().st_size
            copy_verified(source, pending / name, source_hash, source_size)
            rows[name] = {'size': source_size, 'sha256': source_hash, 'role': 'runtime'}
        apply_bootstrap(root, pending / BOOTSTRAP_CONFIG, bootstrap_update(pending / BOOTSTRAP_CONFIG))
        seed = owned(root, directory / 'original-globalgamemanagers')
        if seed.exists() and seed.read_bytes() != original_settings:
            raise ValueError('Unknown original identity seed preserved.')
        if not seed.exists():
            seed.write_bytes(original_settings)
        # Both resolved paths are within this experiment; rename only a newly created directory.
        owned(root, pending)
        owned(root, target)
        pending.rename(target)
        receipt = {'schemaVersion': 1, 'state': 'ready', 'createdUtc': utcnow(), 'instanceId': instance,
                   'gameDirectory': str(target), 'sourceDirectory': str(source_root),
                   'baselineSha256': baseline_hash, 'companyName': COMPANY,
                   'productName': product, 'expectedMainAssemblySha256': EXPECTED_MAIN_SHA256,
                   'files': rows}
        write(directory / 'installation.json', receipt)
        verify_install(root, instance=instance)
        return {'status': 'ready', 'changed': True, 'instanceId': instance, 'gameDirectory': str(target), 'files': len(rows)}


def process_image(pid):
    """Return the running process image without injecting into the process."""
    if type(pid) is not int or pid<=0 or os.name!='nt':
        return None
    import ctypes
    kernel=ctypes.WinDLL('kernel32',use_last_error=True)
    kernel.OpenProcess.argtypes=[ctypes.c_uint32,ctypes.c_int,ctypes.c_uint32]
    kernel.OpenProcess.restype=ctypes.c_void_p
    kernel.QueryFullProcessImageNameW.argtypes=[ctypes.c_void_p,ctypes.c_uint32,ctypes.c_wchar_p,ctypes.POINTER(ctypes.c_uint32)]
    kernel.CloseHandle.argtypes=[ctypes.c_void_p]
    handle=kernel.OpenProcess(0x1000,False,pid)
    if not handle:return None
    try:
        size=ctypes.c_uint32(32768);buffer=ctypes.create_unicode_buffer(size.value)
        return Path(buffer.value) if kernel.QueryFullProcessImageNameW(handle,0,buffer,ctypes.byref(size)) else None
    finally:kernel.CloseHandle(handle)


def validate_attached_client(root, value, *, require_running=True, verify_bytes=True):
    """Bind a room to a verified, already-running local game launch.

    The menu may use a lightweight identity check when queueing a command; its
    worker must use the default full verification before preparing/attaching.
    """
    binding, _ = _verify_binding(root, value, require_running=require_running, verify_bytes=verify_bytes)
    return binding


def attached_installation(root, value):
    """Return the binding and the exact inventory used to verify its loaded runtime."""
    return _verify_binding(root, value, require_running=True, verify_bytes=True)


@verification_batch()
def _verify_binding(root, value, *, require_running, verify_bytes):
    if type(verify_bytes) is not bool:
        raise ValueError('Attached installation verification must be boolean.')
    if not isinstance(value,dict) or set(value)!={'instanceId','pid','runId'}:
        raise ValueError('Invalid attached private client binding.')
    instance=instance_id(value.get('instanceId'));pid=value.get('pid');run_id=value.get('runId')
    if (instance!='main' and not re.fullmatch(r'live-player-[0-9a-f]{16}',instance)
            or type(pid) is not int or pid<=0 or not isinstance(run_id,str) or not re.fullmatch(r'[0-9a-f]{32}',run_id)):
        raise ValueError('Invalid attached private client identity.')
    run=owned(root,base(root,instance)/'runs'/run_id)
    context=read(run/'context.json');launched=read(run/'launch.json')
    expected_game=owned(root,base(root,instance)/'game')
    if (context.get('runId')!=run_id or context.get('instanceId')!=instance or context.get('mode')!='local'
            or context.get('privateOnlineMenu') is not True or context.get('privateMenuControlFile')!=str(run/'online-controller.json')
            or context.get('gameDirectory')!=str(expected_game) or context.get('evidenceDirectory')!=str(run)
            or launched.get('status') not in (('running',) if require_running else ('running','exited')) or launched.get('pid')!=pid
            or launched.get('contextSha256')!=digest(run/'context.json')
            or not isinstance(launched.get('command'),list) or not launched['command']
            or Path(launched['command'][0])!=expected_game/EXE
            or (require_running and process_image(pid)!=expected_game/EXE)):
        raise ValueError('The attached client is not the verified active local game.')
    receipt = None
    if verify_bytes:
        receipt=verify_install(root,instance=instance)
        if (context.get('expectedRuntimeSha256')!=receipt['files'][PLUGIN]['sha256']
                or context.get('expectedCircuitRuntimeSha256')!=receipt['files'][CIRCUIT_DLL]['sha256']):
            raise ValueError('The running game build differs from its installed runtime.')
    return dict(value), receipt


def admission_session(root, instance, session, *, live=False, completed=False):
    if instance == 'main' or session is None:
        raise ValueError('Admission probes need a named instance and a private lab session.')
    session = owned(base(root) / 'labs', session)
    if session.parent != base(root) / 'labs' or not re.fullmatch(r'[0-9a-f]{32}', session.name):
        raise ValueError('Admission session must be an immediate private lab directory.')
    record = read(session / 'session.json')
    instances = record.get('instances')
    embedded=record.get('embeddedClient')
    if embedded is not None:
        if not live or instance!='live-server' or record.get('liveTest',False) or record.get('headlessClients',False):
            raise ValueError('Embedded sessions may launch only their dedicated server.')
        embedded=validate_attached_client(root,embedded,require_running=not completed)
        if instances!=['live-server',embedded['instanceId']]:
            raise ValueError('Embedded session instances differ from the active client.')
    if (record.get('schemaVersion') != 1 or type(record.get('invitation', False)) is not bool
            or type(record.get('raceProbe', False)) is not bool or not isinstance(instances, list)
            or type(record.get('live', False)) is not bool or record.get('live', False) is not live
            or not instances or any(not isinstance(item, str) for item in instances)
            or len(set(instances)) != len(instances) or instance not in instances
            or any(instance_id(item) == 'main' for item in instances if embedded is None)
            or not re.fullmatch(r'[0-9a-f]{64}', str(record.get('contentFingerprint', '')))):
        raise ValueError('Admission session content or instance does not match.')
    if live:
        if (record.get('invitation') is not True or record.get('raceProbe', False) is not False
                or type(record.get('headlessClients', False)) is not bool or type(record.get('liveTest', False)) is not bool
                or (record.get('headlessClients', False) and not record.get('liveTest', False))):
            raise ValueError('Live sessions require invitation mode and explicit bounded headless tests.')
        test_instances = {'live-test-server', 'live-test-client-1', 'live-test-client-2'}
        if record.get('liveTest', False):
            if record.get('headlessClients') is not True or any(item not in test_instances for item in instances):
                raise ValueError('Live tests require isolated test instances and headless clients.')
        elif any(item != 'live-server' and not re.fullmatch(r'live-player-[0-9a-f]{16}', item)
                 and not (embedded and item==embedded['instanceId']) for item in instances):
            raise ValueError('Live sessions require a private server and unique workspace player identity.')
        if type(record.get('nativeSetup',False)) is not bool:
            raise ValueError('Native tournament mode must be explicit boolean data.')
        if record.get('nativeSetup'):
            from private_room_codes import canonical_catalogue
            catalogue=canonical_catalogue(record.get('trackCatalogue'))
            if catalogue!=record.get('trackCatalogue') or (record.get('liveTest') and
                    (record.get('handoffProbe') is not True or len(catalogue)!=1)):
                raise ValueError('Native tournament catalogue must be canonical and interactive.')
            if {'trackId':record.get('trackId'),'contentSha256':record.get('trackContentSha256')} not in catalogue:
                raise ValueError('Native tournament anchor must be in its authorized catalogue.')
    track_id, track_hash = record.get('trackId'), record.get('trackContentSha256')
    if live or track_id is not None or track_hash is not None:
        if ((record.get('raceProbe') is not True and not live) or not isinstance(track_id, str)
                or not re.fullmatch(r'cse\.[a-z0-9][a-z0-9.-]{2,63}', track_id)
                or not isinstance(track_hash, str) or not re.fullmatch(r'[0-9a-f]{64}', track_hash)):
            raise ValueError('Private circuit requires an explicit race session and content hash.')
    return session, record


def _wait_live(process, timeout, cancel_event):
    """Wait indefinitely for human sessions, with bounded owned-child cancellation."""
    deadline = None if timeout is None else time.monotonic() + timeout
    cancellation = None
    while True:
        now = time.monotonic()
        if cancel_event is not None and cancel_event.is_set() and cancellation is None:
            cancellation = now + 15
        limits = [value for value in (deadline, cancellation) if value is not None]
        remaining = min(limits) - now if limits else 1
        if remaining <= 0:
            raise subprocess.TimeoutExpired(process.args, timeout or 15)
        try:
            return process.wait(timeout=min(1, remaining))
        except subprocess.TimeoutExpired:
            pass


def live_address(value, *, server=False, test=False):
    if not isinstance(value, str) or '%' in value:
        raise ValueError('Live rooms require a canonical numeric IP endpoint without a scope.')
    try:
        address = ipaddress.ip_address(value)
    except (ValueError, TypeError):
        raise ValueError('Live rooms require a canonical numeric IP endpoint.') from None
    allowed = address.is_unspecified and server
    if address.version == 4 and not address.is_unspecified:
        allowed = 0 < address.packed[0] < 224
    elif address.version == 6 and not address.is_unspecified:
        allowed = (address.is_loopback or address in ipaddress.IPv6Network('2000::/3')
                   or address in ipaddress.IPv6Network('fc00::/7'))
    if str(address) != value or not allowed or (test and not address.is_loopback):
        raise ValueError('Live room address is outside its supported unicast or loopback-test scope.')
    return address


def live_configuration(instance, session, record, mode):
    if (mode == 'private-server') != instance.endswith('server'):
        raise ValueError('Live role does not match the selected instance.')
    config = read(session / (instance + '.json'))
    if not isinstance(config, dict):
        raise ValueError('Live configuration must be an object.')
    address = live_address(config.get('address'), server=mode == 'private-server', test=record.get('liveTest', False))
    key = 'signingKey' if mode == 'private-server' else 'invitationKey'
    if (config.get('invitation') is not True or config.get('contentFingerprint') != record['contentFingerprint']
            or config.get('ticket') is not None or config.get('proofKey') is not None
            or not re.fullmatch(r'[0-9a-f]{32}', str(config.get('roomId', '')))
            or not re.fullmatch(r'[0-9a-f]{64}', str(config.get(key, '')))
            or type(config.get('port')) is not int or not 1024 <= config['port'] <= 65535
            or address.is_multicast or address == ipaddress.IPv4Address('255.255.255.255')
            or (address.version == 6 and (address.is_link_local or address.is_site_local or address.ipv4_mapped is not None))
            or (mode == 'private-client' and (address.is_unspecified or config.get('signingKey') is not None
                                            or not re.fullmatch(r'[0-9a-f]{32}', str(config.get('clientNonce', '')))))
            or (record.get('liveTest') and not address.is_loopback)
            or (mode == 'private-server' and (config.get('invitationKey') is not None
                                            or type(config.get('expiresAt')) is not int or config['expiresAt'] <= 0))):
        raise ValueError('Live room configuration does not match its private session.')
    owner=config.get('ownerProofKey')
    if record.get('nativeSetup'):
        if (mode=='private-server' and not re.fullmatch(r'[0-9a-f]{64}',str(owner))) or (owner is not None and not re.fullmatch(r'[0-9a-f]{64}',str(owner))):
            raise ValueError('Native tournament owner proof does not match its private role.')
    elif owner is not None:raise ValueError('Legacy private rooms cannot declare native setup ownership.')
    return config


def selection_preview_capture(instance, profile, mode):
    return (instance == 'preview-capture' and profile == 'circuit-preview' and mode == 'boot-probe'
            and os.environ.get('CSE_SELECTION_PREVIEW_CAPTURE') == '1')


@verification_batch()
def launch_plan(root=ROOT, profile='developer', name='Private Driver', mode='boot-probe', *, instance='main', session=None, mute_benchmark=False, shared_ai=None):
    root = ordinary(root)
    instance = instance_id(instance)
    installation = verify_install(root, instance=instance)
    return _verified_launch_plan(root, profile, name, mode, installation, instance=instance,
                                 session=session, mute_benchmark=mute_benchmark, shared_ai=shared_ai)


def _verified_launch_plan(root, profile, name, mode, installation, *, instance, session, mute_benchmark, shared_ai=None):
    profile, name = profile_id(profile), display_name(name)
    if shared_ai is not None:
        from shared_ai_batch import validate_worker, worker_profile
        shared_ai = validate_worker(root, shared_ai, installation)
        if (instance != 'main' or mode != 'local' or session is not None
                or profile != worker_profile(shared_ai['aiBatchId'], shared_ai['aiBatchJobId'])):
            raise ValueError('Shared AI workers require their unique local benchmark profile on main.')
    if mode not in ('boot-probe', 'local', 'server-probe', 'admission-server', 'admission-client', 'private-server', 'private-client'):
        raise ValueError('Unknown standalone launch mode.')
    capture = selection_preview_capture(instance, profile, mode)
    local_circuits = mode == 'local' and (instance == HOTLAP_INSTANCE or re.fullmatch(r'live-player-[0-9a-f]{16}', instance))
    if instance != 'main' and installation.get('tracks') and not capture and not mode.startswith(('admission-', 'private-')) and not local_circuits:
        raise ValueError('Named instances currently support built-in tracks only; private circuit deployment is not adapted yet.')
    directory = base(root, instance)
    run_id = uuid.uuid4().hex
    run = owned(root, directory / 'runs' / run_id)
    game = owned(root, directory / 'game')
    context = {'schemaVersion': 1, 'runId': run_id, 'gameDirectory': str(game), 'instanceId': instance,
               'profileId': profile, 'displayName': name,
               'profileDirectory': str(owned(root, directory / 'profiles' / profile)),
               'evidenceDirectory': str(run), 'companyName': COMPANY, 'productName': instance_product(instance),
               'mode': mode, 'telemetryDisabled': telemetry_disabled(root),
               'expectedMainAssemblySha256': EXPECTED_MAIN_SHA256,
               'expectedRuntimeSha256': installation['files'][PLUGIN]['sha256'],
               'expectedCircuitRuntimeSha256': installation['files'][CIRCUIT_DLL]['sha256']}
    if shared_ai is not None:
        context.update(shared_ai)
        from shared_ai_batch import bootstrap_path
        context['expectedAiBootstrapSha256'] = digest(bootstrap_path(root))
    # Freeze the handling settings into this launch. Original bundles remain intact.
    from handling_profiles import load_active, canonical_bytes, profile_hash
    handling = load_active(root)
    if handling['global'] or handling['cars']:
        context.update(handlingProfile=canonical_bytes(handling).decode('utf-8'),
                       handlingSha256=profile_hash(handling))
    if mode == 'local' and instance != HOTLAP_INSTANCE and shared_ai is None:
        context.update(privateOnlineMenu=True,privateMenuControlFile=str(run/'online-controller.json'))
        from steam_room_transport import enabled as steam_room_enabled
        if steam_room_enabled():
            context['steamExpand'] = True
    if mute_benchmark:
        if mode != 'local' or (profile != 'ai-benchmark' and shared_ai is None) or not os.environ.get('CSE_AI_BENCHMARK_REQUEST'):
            raise ValueError('Benchmark mute requires an explicit local AI benchmark request.')
        context['aiBenchmarkMuted'] = True
        context['aiBenchmarkDesktop'] = 'CSEBenchmark-' + run_id
    if mode.startswith(('admission-', 'private-')):
        live = mode.startswith('private-')
        session, record = admission_session(root, instance, session, live=live)
        if live:
            live_configuration(instance, session, record, mode)
        fingerprint = content_fingerprint(installation,track_ids=[i['trackId'] for i in record['trackCatalogue']],root=root) if record.get('nativeSetup') else content_fingerprint(installation, track_id=record['trackId'] if live else None,root=root)
        if record.get('contentFingerprint') != fingerprint or instance not in record.get('instances', []):
            raise ValueError('Admission session content or instance does not match.')
        track_id = record.get('trackId')
        if track_id is not None:
            installed = installation.get('tracks', {}).get(track_id, {})
            if (installed.get('contentSha256') != record['trackContentSha256']
                    or installation['files'].get(TRACKS + track_id + '/track.json', {}).get('sha256') != record['trackContentSha256']):
                raise ValueError('Selected private circuit differs from the verified installation.')
            context.update(privateTrackId=track_id, privateTrackContentSha256=record['trackContentSha256'])
        elif installation.get('tracks'):
            raise ValueError('Named instances with circuits require an explicit private circuit race capability.')
        if record.get('nativeSetup'):
            for item in record['trackCatalogue']:
                if installation.get('tracks',{}).get(item['trackId'],{}).get('contentSha256')!=item['contentSha256']:
                    raise ValueError('A tournament circuit differs from the verified installation.')
            context.update(privateNativeSetup=True,privateTrackCatalogue=record['trackCatalogue'])
        context.update(privateSessionDirectory=str(session), privateContentFingerprint=fingerprint,
                       privateInvitation=record.get('invitation', False), privateRaceProbe=record.get('raceProbe', False))
        if record.get('originalGridProbe'):
            if live or not context.get('privateRaceProbe') or track_id is not None:
                raise ValueError('The original grid probe requires isolated stock race instances.')
            context['privateOriginalGridProbe'] = True
        if live:
            # Diagnostic role only. The detached host and server share a session.
            context.update(privateLive=True, privateHeadlessClient=mode == 'private-client' and record.get('headlessClients', False),
                           privateReceiptHost=mode == 'private-client' and any(name in record['instances']
                                                                            for name in ('live-server', 'live-test-server')),
                           privateLiveTest=record.get('liveTest', False))
    elif session is not None:
        raise ValueError('Session configuration is only valid for admission probes.')
    args = [str(game / EXE)]
    if shared_ai is not None:
        args.extend(['--doorstop-target-assembly', str(bootstrap_path(root)), '-job-worker-count', '2'])
    if mode != 'local' and (mode != 'private-client' or context['privateHeadlessClient']):
        args.append('-batchmode')
        camera_render_check = (instance == 'camera-check' and profile == 'camera-regression' and mode == 'boot-probe'
                               and os.environ.get('CSE_DRIVING_CAMERA_CHECKS') == '1'
                               and os.environ.get('CSE_DRIVING_CAMERA_RENDER_CHECK') == '1')
        team_render_check = (instance == 'camera-check' and profile == 'team-regression' and mode == 'server-probe'
                             and os.environ.get('CSE_TEAM_UI_RENDER_CHECK') == '1')
        if camera_render_check or team_render_check or capture or (context.get('privateOriginalGridProbe') and mode == 'admission-client'):
            args.extend(['-screen-fullscreen', '0', '-screen-width', '1280', '-screen-height', '720',
                         '-MusicVolumeIndex', '0', '-RefreshRate', '165'])
        else:
            args.append('-nographics')
    else:
        background = (mode == 'local' and (profile == 'ai-benchmark' or shared_ai is not None)
                      and os.environ.get('CSE_AI_BENCHMARK_BACKGROUND') == '1'
                      and bool(os.environ.get('CSE_AI_BENCHMARK_REQUEST')))
        windowed = (mode == 'local' and (profile == 'ai-benchmark' or shared_ai is not None)
                    and os.environ.get('CSE_AI_BENCHMARK_WINDOWED') == '1'
                    and bool(os.environ.get('CSE_AI_BENCHMARK_REQUEST')))
        if background:
            context['aiBenchmarkBackground'] = True
            args.extend(['-screen-fullscreen', '0', '-screen-width', '640', '-screen-height', '360'])
        elif windowed or mute_benchmark:
            context['aiBenchmarkWindowed'] = True
            args.extend(['-screen-fullscreen', '0', '-screen-width', '1280', '-screen-height', '720'])
        else:
            args.extend(['-screen-fullscreen', '1', '-window-mode', 'borderless'])
        args.extend(['-MusicVolumeIndex', '0', '-RefreshRate', '165'])
    args.extend(['-logFile', str(run / 'Player.log')])
    return {'status': 'dry-run', 'execute': False, 'context': context,
            'contextPath': str(run / 'context.json'), 'command': args, 'cwd': str(game)}


def _runtime_hashes(installation):
    return {name: row['sha256'] for name, row in installation['files'].items() if row['role'] == 'runtime'}


def online_version(root, installation):
    """Use the installed Expand release, or identify the verified development runtime."""
    if root is not None:
        distribution = Path(root) / 'distribution'
        inventory = owned(root, distribution / 'inventory.json')
        # Steam Setup and the player ZIP use this inventory, including updates.
        if inventory.is_file():
            manifest_path = inventory
        elif owned(root, distribution / 'owned-game-build.json').is_file():
            raise ValueError('Expand version inventory is missing. Repair the installation before playing Online.')
        elif packaged_release(root):
            manifest_path = distribution / 'release.json'
        else:
            manifest_path = None
        if manifest_path is not None:
            manifest = read(manifest_path)
            version = manifest.get('version') if isinstance(manifest, dict) and manifest.get('schemaVersion') == 1 else None
            if not isinstance(version, str) or not re.fullmatch(r'[0-9][0-9A-Za-z.-]{2,48}', version):
                raise ValueError('Invalid Expand version. Repair the installation before playing Online.')
            return version
    # Use the loaded files, independent of newer build output or per-player paths.
    runtime = json.dumps(_runtime_hashes(installation), sort_keys=True, separators=(',', ':'))
    return 'dev-' + bytes_digest(runtime.encode('ascii'))[:12]


def content_fingerprint(installation, *, track_id=None,track_ids=None,root=None):
    # Includes every original baseline byte and every loaded runtime build. The
    # per-copy native Unity identity differs intentionally and is not content.
    value = {'protocol': 'cse-room-v1', 'catalogueContract': 'normalized-all-installed-v1',
             'expandVersion': online_version(root, installation),
             'game': {name: row['sha256'] for name, row in installation['files'].items() if row['role'] == 'game'},
             'runtime': _runtime_hashes(installation),
             'tracks': {name: row['sha256'] for name, row in installation['files'].items() if name.startswith(TRACKS)}}
    if root is not None:
        from handling_profiles import load_active, profile_hash
        handling = load_active(root)
        if handling['global'] or handling['cars']:
            value['handlingProfileSha256'] = profile_hash(handling)
    if track_id is not None and track_ids is not None:raise ValueError('Choose a single circuit or explicit room catalogue, not both.')
    if track_ids is not None:
        from private_room_codes import MAX_CATALOGUE_TRACKS
        if (not isinstance(track_ids,list) or not 1<=len(track_ids)<=MAX_CATALOGUE_TRACKS
                or any(not isinstance(identifier,str) for identifier in track_ids) or len(set(track_ids))!=len(track_ids)):
            raise ValueError(f'Room catalogue must contain 1–{MAX_CATALOGUE_TRACKS} distinct circuit IDs.')
        selected={}
        for identifier in sorted(track_ids):
            if not isinstance(identifier,str) or not re.fullmatch(r'cse\.[a-z0-9][a-z0-9.-]{2,63}',identifier):
                raise ValueError('Invalid circuit ID in room catalogue.')
            prefix=TRACKS+identifier+'/'
            rows={name:digest for name,digest in value['tracks'].items() if name.startswith(prefix)}
            if set(rows)!={prefix+'manifest.json',prefix+'track.json'}:
                raise ValueError('Room catalogue circuit is missing from the verified inventory.')
            selected.update(rows)
        value.update(catalogueContract='room-catalogue-v1',roomTrackIds=sorted(track_ids),tracks=selected)
    elif track_id is not None:
        if not isinstance(track_id, str) or not re.fullmatch(r'cse\.[a-z0-9][a-z0-9.-]{2,63}', track_id):
            raise ValueError('Invalid selected circuit identity for the live content fingerprint.')
        prefix = TRACKS + track_id + '/'
        selected = {name: digest for name, digest in value['tracks'].items() if name.startswith(prefix)}
        if set(selected) != {prefix + 'manifest.json', prefix + 'track.json'}:
            raise ValueError('Selected circuit is missing from the verified content inventory.')
        value.update(catalogueContract='selected-package-v1', selectedTrackId=track_id, tracks=selected)
    return bytes_digest(json.dumps(value, sort_keys=True, separators=(',', ':')).encode('ascii'))


def start_online_helper(root, context, pid):
    """Start the owned menu backend; the existing game remains its only client."""
    script=owned(root,Path(root)/'scripts/private_online_server.py')
    if not script.is_file():raise ValueError('Private Online menu backend is missing.')
    run=owned(root,context['evidenceDirectory'])
    env = dict(os.environ)
    if not context.get('steamExpand'):
        env = {key: value for key, value in env.items() if key.casefold() not in {
            'steamappid', 'steamgameid', 'steamoverlaygameid', 'cse_steam_expand', 'cse_steam_expand_lobby'}}
    with (run/'online-controller.log').open('xb') as output:
        return subprocess.Popen([sys.executable,str(script),'--owner-pid',str(pid),'--instance',context['instanceId'],
                                 '--run-id',context['runId']],cwd=root,env=env,stdin=subprocess.DEVNULL,stdout=output,
                                stderr=subprocess.STDOUT,shell=False,creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))


def stop_online_helper(helper):
    if helper is None:return
    try:helper.wait(timeout=35)
    except subprocess.TimeoutExpired:
        helper.terminate()
        try:helper.wait(timeout=5)
        except subprocess.TimeoutExpired:helper.kill();helper.wait()


def wait_for_editor_grid(process, run, minimized, timeout):
    """Keep this Unity player off screen until its race cameras have rendered the grid."""
    import ctypes
    from ctypes import wintypes
    user = ctypes.WinDLL('user32', use_last_error=True)
    callback = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    user.EnumWindows.argtypes = [callback, wintypes.LPARAM]
    user.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]
    user.GetClassNameW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
    user.IsWindowVisible.argtypes = [wintypes.HWND]
    user.ShowWindowAsync.argtypes = [wintypes.HWND, ctypes.c_int]
    user.IsIconic.argtypes = [wintypes.HWND]
    user.MonitorFromWindow.argtypes = [wintypes.HWND, wintypes.DWORD]
    user.MonitorFromWindow.restype = wintypes.HANDLE
    user.SetForegroundWindow.argtypes = [wintypes.HWND]
    windows = []

    @callback
    def collect(hwnd, unused):
        pid = wintypes.DWORD()
        user.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value == process.pid:
            name = ctypes.create_unicode_buffer(128)
            user.GetClassNameW(hwnd, name, len(name))
            if name.value == 'UnityWndClass':
                windows.append(hwnd)
        return True

    deadline = time.monotonic() + timeout if timeout is not None else None
    ready = run / 'editor-grid-ready.json'
    while process.poll() is None:
        if deadline is not None and time.monotonic() >= deadline:
            raise subprocess.TimeoutExpired(process.args, timeout)
        windows.clear()
        user.EnumWindows(collect, 0)
        if windows and ready.is_file():
            hwnd = windows[0]
            visible = bool(user.IsWindowVisible(hwnd))
            iconic = bool(user.IsIconic(hwnd))
            if os.environ.get('CSE_EDITOR_GRID_NO_ACTIVATE') == '1':
                if not visible or (minimized and not iconic):
                    user.ShowWindowAsync(hwnd, 7 if minimized else 4)
                    time.sleep(.05)
                    continue
                write(run / 'editor-grid-shown.json', dict(pid=process.pid, visible=True, minimized=iconic,
                      activatedByLauncher=False, utc=utcnow()))
                break
            if visible and iconic == bool(minimized) and (minimized or user.MonitorFromWindow(hwnd, 0)):
                if not minimized:
                    user.SetForegroundWindow(hwnd)
                write(run / 'editor-grid-shown.json', dict(pid=process.pid, visible=visible, minimized=iconic, utc=utcnow()))
                break
            # SW_RESTORE exits the minimized state; SW_SHOWNOACTIVATE can retain it.
            user.ShowWindowAsync(hwnd, 7 if minimized else 9)
            time.sleep(.05)
            continue
        for hwnd in windows:
            if user.IsWindowVisible(hwnd):
                user.ShowWindowAsync(hwnd, 0)
        time.sleep(.016)
    return None if deadline is None else max(0, deadline-time.monotonic())


def launch_environment(plan, inherited=None):
    """Construct the child environment without starting a game or an Online helper."""
    context = plan['context']
    inherited = os.environ if inherited is None else inherited
    env = {key: value for key, value in inherited.items() if key.casefold() not in {
        'steamappid', 'steamgameid', 'steamoverlaygameid', 'cse_windows_test_receipt', 'cse_standalone_context',
        'cse_steam_expand', 'cse_steam_expand_lobby', 'cse_telemetry_disabled'}}
    env['CSE_STANDALONE_CONTEXT'] = plan['contextPath']
    env['CSE_TELEMETRY_DISABLED'] = '1' if context['telemetryDisabled'] else '0'
    env['CSE_DISABLE_POSITION_PYLON_UPDATES'] = '1' if context['positionPylonLiveUpdatesDisabled'] else '0'
    return env


@verification_batch()
def launch(root=ROOT, profile='developer', name='Private Driver', mode='boot-probe', execute=False, timeout=90, *, instance='main', session=None, cancel_event=None, local_timeout=None, protected_benchmark_request=None, mute_benchmark=False, shared_ai=None, on_private_started=None):
    preparation_started = time.monotonic()
    root = ordinary(root)
    instance, profile, name = instance_id(instance), profile_id(profile), display_name(name)
    if shared_ai is not None:
        from shared_ai_batch import worker_profile
        if (not isinstance(shared_ai, dict) or shared_ai.get('sharedAiBenchmark') is not True
                or instance != 'main' or mode != 'local' or session is not None
                or local_timeout is None
                or profile != worker_profile(shared_ai.get('aiBatchId'), shared_ai.get('aiBatchJobId'))):
            raise ValueError('Shared AI launches require an explicit bounded local worker capability.')
    shared_options = {'shared_ai': shared_ai} if shared_ai is not None else {}
    if mode not in ('boot-probe', 'server-probe', 'local', 'admission-server', 'admission-client', 'private-server', 'private-client'):
        raise ValueError('Unknown standalone launch mode.')
    if mute_benchmark and (mode != 'local' or (profile != 'ai-benchmark' and shared_ai is None) or local_timeout is None
                           or not os.environ.get('CSE_AI_BENCHMARK_REQUEST')):
        raise ValueError('Benchmark mute requires an explicit bounded local AI benchmark.')
    if local_timeout is not None and (mode!='local' or not profile.startswith('ai-benchmark')
            or type(local_timeout) not in (int,float) or not math.isfinite(local_timeout) or not 30<=local_timeout<=3660):
        raise ValueError('A bounded local timeout is only available to the separate AI benchmark profile.')
    if protected_benchmark_request is not None and (local_timeout is None
            or not isinstance(protected_benchmark_request, str)
            or len(protected_benchmark_request)!=32 or any(c not in '0123456789abcdef' for c in protected_benchmark_request)):
        raise ValueError('Active driver protection requires the current bounded AI benchmark request ID.')
    capture = selection_preview_capture(instance, profile, mode)
    max_timeout = 240 if capture else 90
    if mode.startswith(('admission-', 'private-')):
        session, record = admission_session(root, instance, session, live=mode.startswith('private-'))
        if mode.startswith('private-'):
            live_configuration(instance, session, record, mode)
        max_timeout = 330 if record.get('raceProbe', False) or mode.startswith('private-') else 180
    elif session is not None:
        raise ValueError('Session configuration is only valid for admission probes.')
    if type(timeout) not in (int, float) or not math.isfinite(timeout) or not 1 <= timeout <= max_timeout:
        raise ValueError('Probe timeout is outside its bounded limit.')
    if not execute:
        if shared_ai is not None:
            with lock(root, base(root) / 'installation.lock', shared=True):
                return launch_plan(root, profile, name, mode, instance=instance, session=session,
                                   mute_benchmark=mute_benchmark, **shared_options)
        return launch_plan(root, profile, name, mode, instance=instance, session=session, mute_benchmark=mute_benchmark)
    pinned_client = record.get('embeddedClient') if mode == 'private-server' else None
    if shared_ai is None:
        prepare(root, instance=instance, **({'attached_client': pinned_client} if pinned_client is not None else {}))
    directory = base(root, instance)
    # Ordinary launches remain exclusive. Shared workers use scoped runtime
    # isolation and retain their own read lease even if their supervisor exits.
    with lock(root, directory / 'installation.lock', shared=shared_ai is not None), lock(root, directory / 'profiles' / profile / 'profile.lock'):
        # Recheck current paths after acquiring the launch lock. Both planning
        # and catalogue configuration consume this exact verified inventory.
        installation = verify_install(root, instance=instance)
        plan = _verified_launch_plan(root, profile, name, mode, installation, instance=instance,
                                     session=session, mute_benchmark=mute_benchmark, **shared_options)
        from standalone_tracks import configure_catalogue
        if shared_ai is None:
            configure_catalogue(root, installation, instance=instance)
        context = plan['context']
        context['positionPylonLiveUpdatesDisabled'] = position_pylon_updates_disabled(root)
        run = owned(root, context['evidenceDirectory'])
        run.mkdir(parents=True, exist_ok=False)
        write(plan['contextPath'], context)
        env = launch_environment(plan)
        launch_receipt = {'schemaVersion': 1, 'status': 'starting', 'startedUtc': utcnow(),
                          'preparationMillis': round((time.monotonic()-preparation_started)*1000, 1),
                          'contextSha256': digest(plan['contextPath']), 'command': plan['command']}
        write(run / 'launch.json', launch_receipt)
        desktop_scope = nullcontext()
        if context.get('aiBenchmarkMuted') or capture:
            from benchmark_desktop import BenchmarkProcess, inactive_desktop
            desktop_scope = inactive_desktop(context.get('aiBenchmarkDesktop', 'CSEPreview-' + context['runId']))
        with (run / 'launcher-output.log').open('xb') as output, desktop_scope as desktop:
            editor_grid = (os.name == 'nt' and mode == 'local' and (profile == 'ai-benchmark' or shared_ai is not None)
                           and not desktop and env.get('CSE_EDITOR_GRID_LAUNCH') == '1')
            startup = None
            if os.name == 'nt' and (context.get('aiBenchmarkBackground') or context.get('aiBenchmarkWindowed')):
                startup = subprocess.STARTUPINFO()
                startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
                minimized = context.get('aiBenchmarkBackground') or context.get('aiBenchmarkMuted')
                startup.wShowWindow = 0 if editor_grid else 7 if minimized else 4  # Minimized or visible, without activation.
            # Preparation is complete. Never retain verification handles while
            # waiting on a game process or across a later interactive session.
            release_verification_files()
            if desktop:
                process = BenchmarkProcess(plan['command'], plan['cwd'], env, desktop)
            else:
                process = subprocess.Popen(plan['command'], cwd=plan['cwd'], env=env, stdin=subprocess.DEVNULL,
                                           stdout=output, stderr=subprocess.STDOUT, shell=False, startupinfo=startup)
            online_helper=None
            session_mute = None
            try:
                launch_receipt.update(status='running', pid=process.pid)
                if on_private_started is not None and mode in ('private-server', 'private-client'):
                    launch_receipt['cpuPlacement'] = on_private_started(mode, process.pid, Path(plan['command'][0]))
                write(run / 'launch.json', launch_receipt)
                if context.get('privateOnlineMenu'):
                    online_helper=start_online_helper(root,context,process.pid)
                if mode.startswith('private-'):
                    return_code = _wait_live(process, timeout if context['privateLiveTest'] else None, cancel_event)
                else:
                    remaining = timeout if mode != 'local' else local_timeout
                    if editor_grid and shared_ai is not None and env.get('CSE_VISIBLE_BATCH_MUTE') == '1':
                        from benchmark_audio import mute_worker
                        before = time.monotonic()
                        session_mute = mute_worker(process, run, write)
                        remaining -= time.monotonic() - before
                    if editor_grid:
                        remaining = wait_for_editor_grid(process, run, minimized, remaining)
                    return_code = process.wait(timeout=remaining)
            except subprocess.TimeoutExpired:
                driver_marker = run / 'benchmark-human-driving.json'
                protected = False
                if protected_benchmark_request is not None and driver_marker.is_file():
                    try:
                        marker = read(driver_marker)
                        protected = marker.get('requestId') == protected_benchmark_request
                    except (OSError, ValueError):
                        protected = True  # A partial update cannot establish that the driver stopped.
                if protected:
                    # Native timeout resumes when the observed driver stops.
                    return_code = process.wait()
                    launch_receipt['status'] = 'exited'
                else:
                    try:
                        process.kill()  # Only the Popen child owned by this invocation.
                    except ProcessLookupError:
                        pass  # The owned child can exit between the deadline and kill.
                    return_code = process.wait()
                    launch_receipt['status'] = 'timed-out'
            except BaseException:
                if process.poll() is None:
                    process.kill()
                launch_receipt.update(status='interrupted', exitCode=process.wait(), finishedUtc=utcnow())
                write(run / 'launch.json', launch_receipt)
                raise
            else:
                launch_receipt['status'] = 'exited'
            finally:
                if session_mute is not None:
                    session_mute.close()
                stop_online_helper(online_helper)
        launch_receipt.update(exitCode=return_code, finishedUtc=utcnow())
        write(run / 'launch.json', launch_receipt)
        if launch_receipt['status'] != 'exited' or return_code != 0:
            raise ValueError('Standalone process failed or timed out; inspect ' + str(run))
        return verify_run(root, context['runId'], instance=instance)


def verify_run(root, run_id, *, instance='main'):
    instance = instance_id(instance)
    product = instance_product(instance)
    if not re.fullmatch(r'[0-9a-f]{32}', str(run_id)):
        raise ValueError('Invalid standalone run ID.')
    run = owned(root, base(root, instance) / 'runs' / run_id)
    context, launched, result = read(run / 'context.json'), read(run / 'launch.json'), read(run / 'boot-result.json')
    profile = profile_id(context.get('profileId'))
    profile_directory = owned(root, base(root, instance) / 'profiles' / profile)
    if (context.get('runId') != run_id or context.get('evidenceDirectory') != str(run)
            or context.get('instanceId', 'main') != instance
            or context.get('gameDirectory') != str(base(root, instance) / 'game')
            or context.get('profileDirectory') != str(profile_directory)
            or context.get('companyName') != COMPANY or context.get('productName') != product
            or context.get('expectedMainAssemblySha256') != EXPECTED_MAIN_SHA256
            or not re.fullmatch(r'[0-9a-f]{64}', str(context.get('expectedRuntimeSha256', '')))
            or context.get('mode') not in ('boot-probe', 'server-probe', 'local', 'admission-server', 'admission-client', 'private-server', 'private-client')
            or launched.get('contextSha256') != digest(run / 'context.json')
            or launched.get('status') != 'exited' or launched.get('exitCode') != 0):
        raise ValueError('Run context or successful process-exit evidence is missing.')
    native_profile = native_profile_path(result.get('nativePersistentDataPath', ''), product)
    if (result.get('status') != 'passed' or result.get('mode') != context['mode']
            or result.get('instanceId', 'main') != instance
            or result.get('profileId') != context['profileId']
            or type(launched.get('pid')) is not int or launched['pid'] <= 0 or result.get('pid') != launched['pid']
            or result.get('platformUserId') != platform_user_id(instance, profile)
            or result.get('gameDirectory') != context['gameDirectory']
            or result.get('profileDirectory') != str(profile_directory)
            or result.get('companyName') != COMPANY or result.get('productName') != product
            or native_profile.name != product or native_profile.parent.name != 'CircuitSuperExpand_Standalone'
            or result.get('mainAssemblySha256') != EXPECTED_MAIN_SHA256
            or result.get('runtimeAssemblySha256') != context['expectedRuntimeSha256']
            or type(result.get('steamInitializationCalls')) is not int or result['steamInitializationCalls'] != 0
            or type(result.get('unexpectedSteamCalls')) is not int or result['unexpectedSteamCalls'] != 0
            or result.get('playFabTransport') != 'rejecting-no-network'
            or result.get('appBootComplete') is not True or result.get('privatePlayerJoined') is not True):
        raise ValueError('The runtime has not proved independent boot; inspect ' + str(run))
    if context.get('expectedCircuitRuntimeSha256') is not None:
        circuit = read(run / 'circuit-runtime.json')
        if (not re.fullmatch(r'[0-9a-f]{64}', str(context['expectedCircuitRuntimeSha256']))
                or circuit.get('pid') != launched['pid'] or circuit.get('platform') != 'standalone'
                or circuit.get('gameRoot') != context['gameDirectory']
                or circuit.get('steamInitialized') is not False or circuit.get('gameFilesystemContained') is not True):
            raise ValueError('Circuit runtime did not verify the standalone platform.')
    if context['mode'] == 'server-probe':
        probe = read(run / 'server-probe.json')
        if (probe.get('status') != 'passed' or probe.get('pid') != launched['pid']
                or probe.get('serverActiveDuringProbe') is not True
                or probe.get('networkClientActiveDuringProbe') is not False
                or probe.get('listeningDisabledDuringProbe') is not True
                or probe.get('serverActiveAfterStop') is not False
                or probe.get('networkClientActiveAfterStop') is not False
                or type(probe.get('spawnedNetworkObjects')) is not int or probe['spawnedNetworkObjects'] < 3
                or probe.get('raceScenarioStatePresent') is not True
                or type(probe.get('connectionCount')) is not int or probe['connectionCount'] != 0):
            raise ValueError('Dedicated server startup/teardown evidence is incomplete.')
    if context['mode'].startswith('admission-'):
        joined, stopped = read(run / 'admission-joined.json'), read(run / 'admission-stopped.json')
        role = context['mode'].removeprefix('admission-')
        players = joined.get('players', [])
        if (instance == 'main' or joined.get('status') != 'joined' or joined.get('pid') != launched['pid']
                or joined.get('instanceId') != instance or joined.get('role') != role
                or len(players) != 2 or len(set(players)) != 2
                or any(not re.fullmatch(r'[0-9a-f]{32}', str(player)) or int(player, 16) == 0 for player in players)
                or joined.get('nativePlayerCount') != 2
                or joined.get('stateValid') is not True or joined.get('transitioning') is not False
                or joined.get('gameState') != 'FrontEndDesignRaceScenario'
                or type(joined.get('flowChecksum')) is not int or joined.get('flowIndex') != 0
                or type(joined.get('nativeGameExceptions')) is not int or joined['nativeGameExceptions'] != 0
                or type(joined.get('steamInitializationCalls')) is not int or joined['steamInitializationCalls'] != 0
                or type(joined.get('unexpectedSteamCalls')) is not int or joined['unexpectedSteamCalls'] != 0
                or not re.fullmatch(r'[0-9a-f]{32}', str(joined.get('roomId', '')))
                or joined.get('contentFingerprint') != context.get('privateContentFingerprint')
                or ('privateInvitation' in context and joined.get('invitation') is not context['privateInvitation'])
                or (role == 'client' and joined.get('connectionState') != 'RemoteGame')
                or stopped.get('status') != 'passed' or stopped.get('pid') != launched['pid']
                or stopped.get('serverActive') is not False or stopped.get('clientActive') is not False):
            raise ValueError('Private admission/teardown evidence is incomplete.')
        if context.get('privateRaceProbe'):
            race = read(run / 'race-result.json')
            grid_probe = context.get('privateOriginalGridProbe') is True
            expected_track = 'thunder-valley-track' if grid_probe else context.get('privateTrackId', 'dirt-oval-track')
            if (race.get('status') != 'passed' or race.get('pid') != launched['pid'] or race.get('instanceId') != instance
                    or race.get('role') != role or race.get('trackId') != expected_track or race.get('trackPath') != ('Path-B-Reverse' if grid_probe else 'Path-A')
                    or race.get('trackContentSha256') != context.get('privateTrackContentSha256')
                    or race.get('players') != sorted(players) or race.get('returnedToRoom') is not True
                    or type(race.get('physicsTicks')) is not int or race['physicsTicks'] <= 0
                    or type(race.get('cars')) is not int or race['cars'] != (24 if grid_probe else 2)
                    or not isinstance(race.get('stages'), list) or not {'Racing','RaceScoring','PostRace'}.issubset(race['stages'])
                    or any(not re.fullmatch(r'[0-9a-f]{32}', str(race.get(field,''))) or int(race[field],16) == 0 for field in ('scenarioId','resultId'))
                    or type(race.get('durationSeconds')) not in (int,float) or not math.isfinite(race['durationSeconds']) or race['durationSeconds'] <= 0
                    or any(type(race.get(field)) is not int or race[field] != 0 for field in ('steamInitializationCalls','unexpectedSteamCalls','nativeGameExceptions'))):
                raise ValueError('Private race lifecycle evidence is incomplete.')
            if context.get('privateTrackId'):
                built = read(run / 'private-track-constructed.json')
                if (built.get('pid') != launched['pid'] or built.get('trackId') != context['privateTrackId']
                        or built.get('contentSha256') != context['privateTrackContentSha256']
                        or built.get('pathId') != 'Path-A' or built.get('scene') != 'Dirt Oval' or built.get('physicsOnly') is not True
                        or not isinstance(built.get('loadedSceneName'), str) or not built['loadedSceneName']
                        or type(built.get('spawns')) is not int or built['spawns'] < 2
                        or type(built.get('checkpoints')) is not int or built['checkpoints'] < 2
                        or type(built.get('pathLength')) not in (int,float) or not math.isfinite(built['pathLength']) or built['pathLength'] <= 0):
                    raise ValueError('Private circuit construction evidence is incomplete.')
    if context['mode'].startswith('private-'):
        session, record = admission_session(root, instance, context.get('privateSessionDirectory'), live=True, completed=True)
        stopped = read(run / 'live-stopped.json')
        config = read(session / (instance + '.json'))
        role = context['mode'].removeprefix('private-')
        if (context.get('privateLive') is not True or context.get('privateRaceProbe') is not False
                or context.get('privateTrackId') != record['trackId']
                or context.get('privateTrackContentSha256') != record['trackContentSha256']
                or context.get('privateContentFingerprint') != record['contentFingerprint']
                or context.get('privateHeadlessClient') is not (role == 'client' and record.get('headlessClients', False))
                or context.get('privateLiveTest') is not record.get('liveTest', False)
                or stopped.get('status') != 'passed' or stopped.get('pid') != launched['pid']
                or stopped.get('instanceId') != instance or stopped.get('role') != role
                or stopped.get('roomId') != config.get('roomId') or not re.fullmatch(r'[0-9a-f]{32}', str(stopped.get('roomId', '')))
                or stopped.get('trackId') != context['privateTrackId']
                or stopped.get('trackContentSha256') != context['privateTrackContentSha256']
                or stopped.get('serverActive') is not False or stopped.get('clientActive') is not False
                or any(type(stopped.get(field)) is not int or stopped[field] != 0
                       for field in ('steamInitializationCalls', 'unexpectedSteamCalls', 'nativeGameExceptions'))):
            raise ValueError('Live private-session shutdown evidence is incomplete.')
    scope = 'Private boot with Steam SDK calls avoided. Driving and multiplayer require separate evidence.'
    if context['mode'].startswith('admission-'):
        scope = ('Two-player admission and clean teardown verified. No race or Internet reachability proven.' if not context.get('privateRaceProbe')
                 else 'Native two-player race lifecycle and results verified with neutral inputs. No driven laps, visual presentation or Internet reachability proven.')
    elif context['mode'].startswith('private-'):
        scope = 'Live private-session shutdown verified. Race results and Internet reachability require separate evidence.'
    verified = {'status': 'passed', 'runId': run_id, 'instanceId': instance, 'evidenceDirectory': str(run), 'mode': context['mode'],
                'scope': scope + ' PlayFab transport replacement is an SDK boundary, not a process firewall.'}
    if context.get('sharedAiBenchmark') is True:
        from shared_ai_batch import verify_native_receipts
        verified.update(verify_native_receipts(root, context, launched, result))
    return verified


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest='action', required=True)
    sub.add_parser('prepare', help='Import verified owned game bytes and stage the standalone build.')
    sub.add_parser('status', help='Verify prepared immutable game and loader files.')
    launch_parser = sub.add_parser('launch', help='Print a launch plan, or launch with --execute.')
    launch_parser.add_argument('--execute', action='store_true')
    launch_parser.add_argument('--mode', choices=('boot-probe', 'server-probe', 'local', 'admission-server', 'admission-client', 'private-server', 'private-client'), default='boot-probe')
    launch_parser.add_argument('--session', help='Existing verified private lab session directory for admission probes.')
    launch_parser.add_argument('--profile', default='developer')
    launch_parser.add_argument('--display-name', default='Private Driver')
    launch_parser.add_argument('--timeout', type=int, default=90)
    verify_parser = sub.add_parser('verify', help='Verify actual completed runtime boot evidence.')
    verify_parser.add_argument('run_id')
    for command_parser in sub.choices.values():
        command_parser.add_argument('--instance', type=instance_id, default='main',
                                    help='Independent copy/native profile ID (default: main; dev is reserved).')
    args = parser.parse_args(argv)
    try:
        if args.action == 'prepare':
            result = prepare(instance=args.instance)
        elif args.action == 'status':
            receipt = verify_install(ROOT, instance=args.instance)
            result = {'status': 'ready', 'instanceId': args.instance, 'gameDirectory': receipt['gameDirectory'], 'files': len(receipt['files']),
                      'scope': 'Prepared files verified; runtime boot and multiplayer are separate checks.'}
        elif args.action == 'launch':
            result = launch(profile=args.profile, name=args.display_name, mode=args.mode,
                            execute=args.execute, timeout=args.timeout, instance=args.instance, session=args.session)
        else:
            result = verify_run(ROOT, args.run_id, instance=args.instance)
        print(json.dumps(result, indent=2))
        return 0
    except (OSError, ValueError, KeyError, TypeError) as error:
        print(json.dumps({'status': 'refused', 'error': str(error)}, indent=2))
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
