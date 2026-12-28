"""Supervise one edition change inside Steam's existing process tree."""
import ctypes
import os
from pathlib import Path
import re
import subprocess
import sys

import expand_edition_launcher as launcher
import standalone_game as game


def clean_environment(environment):
    # Doorstop sets process-local flags which otherwise disable the next Unity loader.
    return {k: v for k, v in environment.items()
            if not k.casefold().startswith(('doorstop_', 'bepinex_', 'cse_'))
            and k.casefold() not in ('mono_path', 'mono_cfg_dir')}


def publish(path, value):
    temp = path.with_name(path.name + '.new')
    with game.ordinary(temp).open('x', encoding='ascii') as f:
        f.write(value)
    os.replace(temp, game.ordinary(path))


def wait_for_original(pid, executable, folder, ticket, lobby):
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    kernel.OpenProcess.restype = ctypes.c_void_p
    handle = ctypes.c_void_p(kernel.OpenProcess(0x00101000, False, pid))
    if not handle:
        raise OSError('Cannot observe the running game.')
    try:
        buf = ctypes.create_unicode_buffer(32768)
        count = ctypes.c_uint(len(buf))
        if (not kernel.QueryFullProcessImageNameW(handle, 0, buf, ctypes.byref(count))
                or Path(buf.value) != executable):
            raise ValueError('Unexpected Steam game.')
        if lobby:
            import steam_invites
            if not steam_invites.identify(game.ROOT, launcher.lobby_id(['+connect_lobby', lobby])):
                publish(folder / (ticket + '.reply'), 'native')
                return False
        else:
            game.verify_install(game.ROOT)
        publish(folder / (ticket + '.reply'), 'ready')
        # Require an explicit acceptance as well as exit. A timeout, crash or
        # ordinary Quit while the check is running must not launch a second game.
        accepted = game.owned(folder, folder / (ticket + '.accepted'))
        if kernel.WaitForSingleObject(handle, 60000) != 0 or not accepted.is_file():
            return False
        accepted.unlink()
        return True
    finally:
        kernel.CloseHandle(handle)


def run_session(root, folder, executable, ticket, lobby):
    args = [str(executable)]
    if lobby:
        args.extend(['+connect_lobby', lobby])
    command, cwd, env = launcher.launch_plan(root, 'expand', os.environ, command=args)
    env['CSE_SWITCH_SESSION'] = ticket
    try:
        with game.owned(root, folder / 'last-launch.log').open('wb') as output:
            code = subprocess.run([command[0], '-E', '-s', '-B', *command[1:]], cwd=cwd, env=env,
                                  stdin=subprocess.DEVNULL, stdout=output, stderr=subprocess.STDOUT,
                                  creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0)).returncode
    except OSError:
        code = 1
    request = game.owned(folder, folder / (ticket + '.return'))
    if not code and not request.is_file():
        return
    request.unlink(missing_ok=True)
    publish(folder / (ticket + '.next'), 'vanilla')
    os.replace(folder / (ticket + '.next'), game.owned(root, folder / 'edition.txt'))
    launcher.require_steam_context(os.environ)
    vanilla = clean_environment(os.environ)
    vanilla['CSE_SWITCH_RETURN'] = '1'
    subprocess.Popen([str(executable)], cwd=executable.parent, env=vanilla)


def main(pid, ticket):
    if not re.fullmatch('[0-9a-f]{32}', ticket) or not pid.isdecimal() or not 0 < int(pid) < 2**32:
        raise ValueError('Invalid edition switch request.')
    root = game.ROOT
    folder = game.owned(root, root / 'SteamSwitch')
    lobby = os.environ.get('CSE_SWITCH_INVITE')
    retained = clean_environment(os.environ)
    for key in list(os.environ):
        if key not in retained:
            del os.environ[key]
    try:
        launcher.require_steam_context(os.environ)
        executable = launcher.verify_original(root, launcher.configured_original(root))
        if not wait_for_original(int(pid), executable, folder, ticket, lobby):
            return
    except (OSError, ValueError, RuntimeError, KeyError, TypeError):
        if not (folder / (ticket + '.reply')).exists():
            publish(folder / (ticket + '.reply'), 'failed')
        return
    run_session(root, folder, executable, ticket, lobby)


if __name__ == '__main__':
    main(*sys.argv[1:])
