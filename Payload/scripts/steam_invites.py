"""Route accepted Steam lobby invitations without initializing Steam in Unity."""
from __future__ import annotations

from contextlib import contextmanager
import subprocess
import threading
import time

import standalone_game as game
import steam_room_transport as steam


def command(root, mode):
    return [str(game.owned(root, root / 'tools/dotnet/dotnet.exe')),
            str(game.owned(root, root / 'build/steam-invites/SteamInviteListener.dll')), mode]


def identify(root, lobby):
    """The original edition shares our app id. A numeric lobby id alone is ambiguous."""
    try:
        lobby = steam.lobby_id(lobby)
        directory = game.verify_install(root)['gameDirectory']
        check = subprocess.run(command(root, 'identify'), cwd=directory,
                               input=(lobby + '\n').encode('ascii'), stdout=subprocess.PIPE,
                               stderr=subprocess.DEVNULL, timeout=6, check=False,
                               creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        return check.returncode == 0 and check.stdout.strip() == lobby.encode('ascii')
    except (OSError, ValueError, KeyError, subprocess.TimeoutExpired):
        # Unavailable or inconclusive metadata always preserves the normal edition picker.
        return False


class InviteInbox:
    """One pending, short-lived destination. No invitation in logs, status or on disk."""
    def __init__(self):
        self._lock = threading.Lock()
        self._pending = None
        self._expires = 0
        self._listener = None
        self._reader = None
        self._lifecycle = threading.Lock()
        self._location = None

    def offer(self, lobby):
        code = steam.PREFIX + steam.lobby_id(lobby)
        with self._lock:
            self._pending = code
            self._expires = time.monotonic() + 300

    def take(self):
        with self._lock:
            pending, self._pending = self._pending, None
            return pending if time.monotonic() < self._expires else None

    def start(self, root, directory):
        if not steam.enabled():
            return
        initial = steam.launch_invitation()
        if initial:
            self.offer(initial[len(steam.PREFIX):])
        with self._lifecycle:
            self._location = (root, directory)
            self._listen(root, directory)

    def _listen(self, root, directory):
        if self._listener is not None:
            return
        try:
            self._listener = subprocess.Popen(command(root, 'listen'), cwd=directory, stdin=subprocess.PIPE,
                                              stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                              creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        except (OSError, ValueError):
            return  # The room code and launch invitation still work without callbacks.
        self._reader = threading.Thread(target=self._receive, daemon=True, name='Steam invitations')
        self._reader.start()

    def _receive(self):
        try:
            for line in self._listener.stdout:
                try:
                    self.offer(line.strip().decode('ascii'))
                except ValueError:
                    continue
        except OSError:
            pass

    @contextmanager
    def paused_for_join(self):
        # Give the joining broker an exclusive Steam context during admission.
        # Resuming callbacks must never replay the original launch invitation.
        with self._lifecycle:
            self._stop_listener()
        try:
            yield
        finally:
            with self._lifecycle:
                if self._location is not None:
                    self._listen(*self._location)

    def close(self):
        with self._lifecycle:
            self._location = None
            self._stop_listener()

    def _stop_listener(self):
        process = self._listener
        if process is None:
            return
        try:
            process.stdin.close()
            process.wait(timeout=4)
        except (OSError, subprocess.TimeoutExpired):
            if process.poll() is None:
                process.terminate()
                process.wait(timeout=4)
        self._reader.join(timeout=2)
        process.stdout.close()
        self._listener = None

