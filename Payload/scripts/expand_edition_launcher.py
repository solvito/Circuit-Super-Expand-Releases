"""Choose the original Steam game or the independent Expand installation."""

import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys

import standalone_game as game


APP_ID = '1097130'
STEAM_FLAGS = {'cse_steam_expand', 'cse_steam_expand_lobby'}
CHOOSER = r'''
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()
$dialog = New-Object System.Windows.Forms.Form
$dialog.Text = 'Circuit Superstars'
$dialog.ClientSize = [System.Drawing.Size]::new(396, 179)
$dialog.AutoScaleMode = 'Dpi'
$dialog.StartPosition = 'CenterScreen'
$dialog.FormBorderStyle = 'FixedDialog'
$dialog.MaximizeBox = $false
$dialog.MinimizeBox = $false
$question = New-Object System.Windows.Forms.Label
$question.Location = [System.Drawing.Point]::new(20, 25)
$question.AutoSize = $true
$question.Text = 'Choose which edition to play.'
$dialog.Controls.Add($question)
$original = New-Object System.Windows.Forms.Button
$original.Text = 'Circuit Superstars (Vanilla)'
$original.DialogResult = 'Yes'
$original.Location = [System.Drawing.Point]::new(20, 66)
$original.Size = [System.Drawing.Size]::new(167, 40)
$dialog.Controls.Add($original)
$expand = New-Object System.Windows.Forms.Button
$expand.Text = 'Circuit Super Expand'
$expand.DialogResult = 'No'
$expand.Location = [System.Drawing.Point]::new(209, 66)
$expand.Size = [System.Drawing.Size]::new(167, 40)
$dialog.Controls.Add($expand)
$notice = New-Object System.Windows.Forms.Label
$notice.Location = [System.Drawing.Point]::new(20, 118)
$notice.Size = [System.Drawing.Size]::new(356, 55)
$notice.Text = 'Expand verifies the installed files at startup. Allow the game to finish loading after the Unity logo.'
$dialog.Controls.Add($notice)
$result = $dialog.ShowDialog()
$dialog.Dispose()
if ($result -eq 'Yes') { exit 21 }
if ($result -eq 'No') { exit 22 }
exit 23
'''


def configured_original(root):
    receipt = game.owned(root, game.base(root) / 'installation.json')
    if receipt.is_file():
        source = Path(game.read(receipt).get('sourceDirectory', ''))
        if source.is_absolute() and source.is_dir():
            return source
    settings = game.owned(root, root / 'local.settings.json')
    if settings.is_file():
        source = Path(game.read(settings).get('gameDirectory', ''))
        if source.is_absolute() and source.is_dir():
            return source
    raise ValueError('Locate the original Steam installation and pass its folder with --original-directory.')


def verify_original(root, directory):
    if not Path(directory).is_absolute():
        raise ValueError('The original game directory must be an absolute path.')
    original = game.ordinary(directory)
    if original.is_relative_to(root) or root.is_relative_to(original):
        raise ValueError('The original Steam game and Expand must use separate directories.')
    if tuple(part.casefold() for part in original.parts[-3:-1]) != ('steamapps', 'common'):
        raise ValueError('Choose the original game directory in a Steam library.')
    manifest = game.ordinary(original.parent.parent / f'appmanifest_{APP_ID}.acf')
    if not manifest.is_file():
        raise ValueError('Steam has no Circuit Superstars installation receipt in that library.')
    content = manifest.read_text(encoding='utf-8-sig')
    app_ids = re.findall(r'^\s*"appid"\s+"([0-9]+)"\s*$', content, re.MULTILINE | re.IGNORECASE)
    install_dirs = re.findall(r'^\s*"installdir"\s+"([^"\r\n]+)"\s*$', content, re.MULTILINE | re.IGNORECASE)
    if app_ids != [APP_ID] or [name.casefold() for name in install_dirs] != [original.name.casefold()]:
        raise ValueError('The selected directory differs from Steam’s registered Circuit Superstars installation.')
    executable = game.ordinary(original / game.EXE)
    if not executable.is_file() or not game.ordinary(original / game.MAIN).is_file():
        raise ValueError('Steam’s original game files are missing. Verify Circuit Superstars in Steam first.')
    return executable


def require_steam_context(environment):
    steam_ids = [environment[key] for key in ('SteamAppId', 'SteamGameId') if environment.get(key)]
    if not steam_ids or any(steam_id != APP_ID for steam_id in steam_ids):
        raise ValueError('Steam must launch this wrapper from the licensed Circuit Superstars library entry.')


def steam_command(root, arguments, environment, original_directory=None):
    require_steam_context(environment)
    if arguments and arguments[0] == '--':
        arguments = arguments[1:]
    if not arguments or not Path(arguments[0]).is_absolute():
        raise ValueError('Steam did not supply the original game command.')
    selected = Path(arguments[0])
    original = verify_original(root, original_directory or selected.parent)
    if game.ordinary(selected) != original:
        raise ValueError('Steam’s command points to a different executable.')
    return [str(original), *arguments[1:]]


def lobby_id(arguments):
    positions = [index for index, value in enumerate(arguments) if value.casefold() == '+connect_lobby']
    if not positions:
        return None
    index = positions[0] + 1
    if len(positions) == 1 and index < len(arguments):
        candidate = arguments[index]
        if re.fullmatch(r'[1-9][0-9]{0,19}', candidate) and int(candidate) < 1 << 64:
            return candidate
    raise ValueError('Steam supplied an invalid lobby invitation.')


def steam_launch_options(root):
    python = root / '.venv/Scripts/python.exe'
    launcher = root / 'scripts/expand_edition_launcher.py'
    return subprocess.list2cmdline([str(python), '-E', '-s', str(launcher), '--steam-command']) + ' %command%'


def choose_edition():
    powershell = Path(os.environ['SystemRoot']) / 'System32/WindowsPowerShell/v1.0/powershell.exe'
    outcome = subprocess.run([str(powershell), '-NoLogo', '-NoProfile', '-NonInteractive', '-STA', '-Command', CHOOSER],
                             creationflags=subprocess.CREATE_NO_WINDOW).returncode
    if outcome not in (21, 22, 23):
        raise RuntimeError('Windows could not display the game chooser.')
    return {21: 'original', 22: 'expand', 23: None}[outcome]


def launch_plan(root, edition, environment, *, command=None, original_directory=None):
    if edition == 'original':
        if command is None:
            command = [str(verify_original(root, original_directory or configured_original(root)))]
        return command, Path(command[0]).parent, {k: v for k, v in environment.items() if not k.casefold().startswith('cse_')}
    env = {k: v for k, v in environment.items() if k.casefold() not in STEAM_FLAGS}
    if command is not None:
        env['CSE_STEAM_EXPAND'] = '1'
        lobby = lobby_id(command[1:])
        if lobby is not None:
            env['CSE_STEAM_EXPAND_LOBBY'] = lobby
    return [sys.executable, str(game.owned(root, root / 'scripts/standalone_tracks.py')), '--launch'], root, env


def main(argv=None, *, root=game.ROOT):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--edition', choices=('original', 'expand'), help='Select the edition without opening the chooser.')
    parser.add_argument('--original-directory', type=Path, help='Original game folder, as shown by Steam Browse local files.')
    parser.add_argument('--dry-run', action='store_true', help='Validate paths and show the intended launch without playing.')
    parser.add_argument('--print-steam-launch-options', action='store_true', help='Print the optional local Steam wrapper command.')
    steam = parser.add_mutually_exclusive_group()
    steam.add_argument('--steam-command', nargs=argparse.REMAINDER, help='Original command supplied after Steam expands %%command%%.')
    steam.add_argument('--steam-expand', action='store_true', help='Launch Expand from a publisher-configured Steam Play option.')
    parser.add_argument('steam_launch_data', nargs='*', help=argparse.SUPPRESS)
    args = parser.parse_args(argv)
    try:
        root = game.ordinary(root)
        if args.print_steam_launch_options:
            print(steam_launch_options(root))
            return 0
        command = None
        if args.steam_command is not None:
            command = steam_command(root, args.steam_command, os.environ, args.original_directory)
        if args.steam_expand:
            if args.edition == 'original':
                parser.error('--steam-expand selects Expand.')
            require_steam_context(os.environ)
            if args.steam_launch_data and (len(args.steam_launch_data) != 2 or lobby_id(args.steam_launch_data) is None):
                parser.error('Steam launch data must be a single lobby invitation.')
            executable = verify_original(root, args.original_directory or configured_original(root))
            command = [str(executable), *args.steam_launch_data]
        elif args.steam_launch_data:
            parser.error('Unexpected game arguments. Steam wrapper arguments must follow --steam-command.')
        if args.dry_run and args.edition is None and not args.steam_expand:
            parser.error('--dry-run requires --edition.')
        edition = 'expand' if args.steam_expand else args.edition
        # Old Steam wrappers may still point here after an in-place upgrade.
        # Pass Steam's arguments through. The in-game switch owns routing now.
        if edition is None and (root / 'SteamSwitch/installed.json').is_file():
            if command is None:
                os.startfile('steam://rungameid/' + APP_ID)
                return 0
            edition = 'original'
        if edition is None and command is not None:
            invitation = lobby_id(command[1:])
            if invitation:
                import steam_invites
                if steam_invites.identify(root, invitation):
                    edition = 'expand'
        if edition is None:
            edition = choose_edition()
        if edition is None:
            return 0
        executable, directory, environment = launch_plan(root, edition, os.environ, command=command,
                                                         original_directory=args.original_directory)
        if args.dry_run:
            print(json.dumps({'edition': edition, 'executable': executable[0], 'workingDirectory': str(directory),
                              'steamContextForExpand': environment.get('CSE_STEAM_EXPAND') == '1', 'launched': False}))
            return 0
        return subprocess.run(executable, cwd=directory, env=environment).returncode
    except (OSError, ValueError, KeyError, TypeError, RuntimeError, subprocess.SubprocessError) as error:
        print(f'Could not open Circuit Superstars. {error}', file=sys.stderr)
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
