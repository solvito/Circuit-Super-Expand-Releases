"""Program/UDP-port-specific Windows firewall setup for explicit hosting."""
import json
import os
import subprocess
from pathlib import Path

import standalone_game as game


def ensure(root, instance, port, *, discovery=False):
    if instance not in ('live-server', 'live-test-server') or type(port) is not int or not 1024 <= port <= 65535:
        raise ValueError('Invalid private server firewall request.')
    if type(discovery) is not bool or (discovery and instance != 'live-server'):
        raise ValueError('Invalid LAN discovery firewall request.')
    if discovery:
        from lan_lobby_discovery import PORT
        if port == PORT:
            raise ValueError(f'Public LAN discovery uses UDP {PORT}. Choose a different race port.')
    game.verify_install(root, instance=instance)
    script = game.owned(root, Path(root) / 'scripts/private_host_firewall.ps1')
    powershell = str(Path('C:/Windows/System32/WindowsPowerShell/v1.0/powershell.exe'))
    command = [powershell, '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', str(script), '-Instance', instance, '-Port', str(port)]
    if discovery:
        # The development venv redirects python.exe to our pinned interpreter.
        # Pass only an enum to the elevated script, never a caller-supplied path.
        image = game.process_image(os.getpid())
        if image == game.owned(root, Path(root) / '.venv/Scripts/python.exe'):
            helper = 'Bundled'
        elif image == game.owned(root, Path(root) / 'tools/python312-nuget/tools/python.exe'):
            helper = 'Development'
        else:
            raise ValueError('Start Expand with its own launcher to host a public LAN room.')
        command.extend(['-DiscoveryHelper', helper])

    def inspect():
        try:
            result = subprocess.run(command, capture_output=True, text=True, timeout=30, check=True,
                                    creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
            status = json.loads(result.stdout)
        except subprocess.TimeoutExpired:
            raise ValueError('Windows firewall inspection timed out. No game server was started; retry Host after Windows responds.') from None
        except (subprocess.CalledProcessError, ValueError):
            raise ValueError('Windows could not inspect the private server firewall rule. Check Windows Firewall access and retry Host.') from None
        if not isinstance(status, dict):
            raise ValueError('Windows returned an invalid private server firewall status.')
        if status.get('status') == 'policy-blocked':
            raise ValueError('Windows firewall policy blocks incoming games on this network. Allow local inbound app rules in Windows Security, or ask the PC administrator.')
        if discovery and status.get('port') == PORT and status.get('status') in ('rule-conflict', 'explicit-block'):
            raise ValueError(f'Windows Firewall is blocking LAN discovery on UDP {PORT}. Check the Expand discovery rule or host privately with a code.')
        if status.get('status') == 'rule-conflict':
            raise ValueError('The effective game firewall rule has different program, port, address or network settings. Repair the Circuit Super Expand rule in Windows Firewall.')
        if status.get('status') == 'explicit-block':
            raise ValueError('A Windows Block rule overrides the game Allow rule for this server/UDP port. Disable the conflicting game rule in Windows Firewall, then retry Host.')
        if discovery and status.get('discoveryPort') != PORT:
            raise ValueError('Windows could not confirm the LAN discovery port. Repair the Expand installation.')
        return status

    status = inspect()
    if status.get('status') == 'ready':
        return status
    if status.get('status') != 'administrator-required':
        raise ValueError('Unexpected Windows firewall status.')
    # UAC consent belongs to the human. Elevation can be canceled; it is never
    # clicked or bypassed by the launcher. No user text is evaluated as code.
    def psquote(value):
        return "'" + value.replace("'", "''") + "'"
    arguments = subprocess.list2cmdline(command[1:] + ['-Apply'])
    elevation = "$p = Start-Process -FilePath " + psquote(powershell) + " -ArgumentList " + psquote(arguments) + " -Verb RunAs -WindowStyle Hidden -PassThru; $p.WaitForExit(); exit $p.ExitCode"
    try:
        subprocess.run([powershell, '-NoProfile', '-NonInteractive', '-Command', elevation], check=True, timeout=150,
                       creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    except (subprocess.CalledProcessError, subprocess.TimeoutExpired):
        if discovery:
            raise ValueError('Windows firewall permission was not completed for the race server and LAN discovery. Retry Host to request access.') from None
        raise ValueError('Windows firewall permission was not completed. Retry Host and approve this game server and UDP port in the Windows prompt.') from None
    status = inspect()
    if status.get('status') != 'ready':
        raise ValueError('Windows did not confirm the private server firewall rule.')
    return status
