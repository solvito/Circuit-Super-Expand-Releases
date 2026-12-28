"""Own only the removable Steam menu files. Never replace a game's shipped files."""
from contextlib import contextmanager
import json
import os
from pathlib import Path
import uuid

import standalone_game as game

PLUGIN = 'BepInEx/plugins/CseSwitch.dll'
LINK = 'BepInEx/plugins/CseSwitch.path'
PLUGIN_SOURCE = 'distribution/steam-menu/CircuitSuperExpand.SteamMenu.dll'
LOADER = ('.doorstop_version', 'doorstop_config.ini', *('BepInEx/core/' + f for f in game.CORE_FILES))
# Install the loader last and detach it first on removal.
FILES = (*LOADER, game.BOOTSTRAP_CONFIG, PLUGIN, LINK, 'winhttp.dll')
PILOT = '9a01f673ab5a19a0cce911bca292c4daa0b6b94aa02e8bdbe29620ab55d68f43'
PILOT_HELPER = '63d59d339325994640a5d27c7479a97aea25a8d6787a6edbb1b3272a5f75403b'


def check_game_closed(original):
    if os.name != 'nt':
        return
    import ctypes
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    kernel.CreateFileW.restype = ctypes.c_void_p
    # Request write access without modifying the executable. Windows refuses
    # this while the image is mapped. Do not take away Steam's read access.
    for name in [game.EXE, 'winhttp.dll']:
        path = game.owned(original, original / name)
        if not path.exists():
            continue
        handle = kernel.CreateFileW(str(path), 0x40000000, 1, None, 3, 0, None)
        if handle == ctypes.c_void_p(-1).value:
            raise ValueError('Close Circuit Superstars and check Steam folder permissions before setup.')
        kernel.CloseHandle(ctypes.c_void_p(handle))


def file_bytes(path):
    path = game.ordinary(path)
    if not path.exists():
        return None
    if not path.is_file() or path.stat().st_nlink != 1 or path.stat().st_size > 16 * 1024 * 1024:
        raise ValueError('Unexpected Steam menu file. Preserved ' + str(path))
    return path.read_bytes()


def put(path, data):
    path = game.ordinary(path)
    if data is None:
        path.unlink(missing_ok=True)
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = path.with_name('.cse-' + uuid.uuid4().hex)
    try:
        with temp.open('xb') as f:
            f.write(data)
        if path.exists():
            os.replace(temp, path)
        else:
            temp.rename(path)
    finally:
        temp.unlink(missing_ok=True)


def link_data(root):
    return (str(root) + '\n' + os.environ['LOCALAPPDATA'] + '\n').encode('utf-8')


def read_record(root):
    path = game.owned(root, root / 'SteamSwitch/installed.json')
    if not path.exists():
        return None
    record = game.read(path)
    if (record.get('schemaVersion') != 1 or record.get('root') != str(root)
            or set(record.get('files', {})) != set(FILES)):
        raise ValueError('Unrecognised Steam menu record. Check the existing installation.')
    return record


def inputs(root, inventory):
    payload = {}
    sources = game.runtime_sources(root)
    for name in (*LOADER, 'winhttp.dll', PLUGIN):
        path = game.owned(root, root / PLUGIN_SOURCE) if name == PLUGIN else sources[name]
        data = file_bytes(path)
        if not data or game.bytes_digest(data) != inventory[path.relative_to(root).as_posix().casefold()][1]:
            raise ValueError('Incorrect Steam menu payload: ' + name)
        payload[name] = data
    payload[LINK] = link_data(root)
    payload[game.BOOTSTRAP_CONFIG] = ('[Preloader.Entrypoint]\n\n' + ''.join(
        f'{k} = {v}\n' for k, v in game.BOOTSTRAP.items())).encode()
    return payload


def plan(root, original, payload):
    old = read_record(root)
    if old and old['original'] != str(original):
        raise ValueError('Uninstall the previous Steam menu before changing Steam libraries.')
    current = {k: file_bytes(game.owned(original, original / k)) for k in FILES}
    pilot = (not old and current[PLUGIN] and game.bytes_digest(current[PLUGIN]) == PILOT
             and game.bytes_digest(file_bytes(root / 'SteamSwitch/handoff.py') or b'') == PILOT_HELPER)
    for name, data in current.items():
        if data is None:
            continue
        # BepInEx expands its INI on first run. Accept only the same entry point.
        if name == game.BOOTSTRAP_CONFIG:
            if game.bootstrap_state(original / name)[0] != 'ready':
                raise ValueError('Existing BepInEx settings conflict with the Steam menu.')
            payload[name] = data
            continue
        if old and game.bytes_digest(data) == old['files'][name]:
            continue
        if pilot and (name == PLUGIN or data == payload[name]):
            continue
        raise ValueError('Another mod or a changed file was found. Preserved ' + str(original / name))
    if not old and not pilot:
        bepin = original / 'BepInEx'
        if bepin.is_dir() and any(p.is_file() and p.relative_to(original).as_posix() != game.BOOTSTRAP_CONFIG
                                  and not game.generated(p.relative_to(original).as_posix())
                                  for p in bepin.rglob('*')):
            raise ValueError('Another BepInEx installation was found. Existing mods were preserved.')
    # An existing user configuration may have the right entry point but
    # unrelated settings. Never acquire ownership of it during a repair.
    config = current[game.BOOTSTRAP_CONFIG]
    keep_config = config is not None and (
        not old or old.get('keepConfig') or game.bytes_digest(config) != old['files'][game.BOOTSTRAP_CONFIG])
    return current, bool(keep_config)


@contextmanager
def apply(changes):
    completed = []
    try:
        for path, before, after in changes:
            if before == after:
                continue
            if file_bytes(path) != before:
                raise ValueError('A menu file changed during setup. Preserved ' + str(path))
            put(path, after)
            completed.append((path, before, after))
        yield
    except BaseException:
        for path, before, after in reversed(completed):
            if file_bytes(path) == after:
                put(path, before)
        raise


@contextmanager
def install(root, original, inventory):
    check_game_closed(original)
    payload = inputs(root, inventory)
    current, keep_config = plan(root, original, payload)
    folder = game.owned(root, root / 'SteamSwitch')
    receipt = dict(schemaVersion=1, root=str(root), original=str(original), keepConfig=keep_config,
                   files={n: game.bytes_digest(payload[n]) for n in FILES})
    changes = []
    for name, data in [('original.txt', str(original).encode()), ('installed.json', json.dumps(receipt).encode())]:
        path = folder / name
        changes.append((path, file_bytes(path), data))
    changes.extend((original / k, current[k], payload[k]) for k in FILES)
    with apply(changes):
        yield


def remove(root):
    record = read_record(root)
    if not record:
        return
    original = game.ordinary(record['original'])
    if original.is_dir():
        if original.parent.name.casefold() != 'common' or original.parent.parent.name.casefold() != 'steamapps':
            raise ValueError('Unexpected Steam directory in menu record.')
        check_game_closed(original)
        # If another installation owns the link, never remove its loader.
        link = file_bytes(original / LINK)
        if link is not None and game.bytes_digest(link) != record['files'][LINK]:
            raise ValueError('The Steam menu belongs to a different installation.')
        changes = []
        for name in reversed(FILES):
            if name == game.BOOTSTRAP_CONFIG and record.get('keepConfig'):
                continue
            path = game.owned(original, original / name)
            data = file_bytes(path)
            if data is not None and game.bytes_digest(data) == record['files'][name]:
                changes.append((path, data, None))
        with apply(changes):
            pass
    for name in ('original.txt', 'installed.json'):
        game.owned(root, root / 'SteamSwitch' / name).unlink(missing_ok=True)
