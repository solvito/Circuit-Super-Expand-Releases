"""Temporary whole-core separation for a locally hosted private race."""
from __future__ import annotations

import ctypes
from contextlib import ExitStack
import os
from pathlib import Path
import struct


class _Unavailable(ValueError):
    """A placement that cannot safely be made on this machine."""


def _parse_cores(data):
    # x64 SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX / PROCESSOR_RELATIONSHIP.
    # One GROUP_AFFINITY mask includes every hardware thread of the core.
    cores = []
    offset = seen = 0
    while offset < len(data):
        if len(data) - offset < 48:
            raise _Unavailable('invalid-topology')
        relation, size, performance, groups, mask, group = struct.unpack_from('<IIxB20xHQH', data, offset)
        if (relation != 0 or size < 48 or offset + size > len(data) or groups != 1
                or group != 0 or not mask or mask & seen):
            raise _Unavailable('invalid-topology')
        cores.append((mask, performance))
        seen |= mask
        offset += size
    return cores


def split_cores(cores, player, server):
    """Return subsets of the existing masks. Never split one physical core between roles."""
    if not player or not server:
        raise _Unavailable('process-unavailable')
    available = [(mask, speed) for mask, speed in cores if mask & (player | server)]
    known = 0
    for mask, _ in available:
        known |= mask
    if (player | server) & ~known:
        raise _Unavailable('unknown-affinity')
    if not any(mask & player and mask & server for mask, _ in available):
        return player, server

    # Leave the first fast core for the interactive game where possible.
    # Prefer cores the player already avoids, then higher-performance cores.
    primary = max((c for c in available if c[0] & player), key=lambda c: (c[1], -c[0]))
    candidates = sorted((c for c in available if c[0] & server),
                        key=lambda c: (not (c[0] & player), c != primary, c[1], c[0]), reverse=True)
    target = 2 if len(available) >= 6 else 1
    reserved = count = 0
    for core in candidates:
        if count == target or (count and core == primary):
            break
        if player & ~(reserved | core[0]):
            reserved |= core[0]
            count += 1
    if not reserved:
        raise _Unavailable('insufficient-cores')
    return player & ~reserved, server & reserved


class _Windows:
    def __init__(self):
        if os.name != 'nt' or ctypes.sizeof(ctypes.c_void_p) != 8:
            raise _Unavailable('unsupported-platform')
        kernel = ctypes.WinDLL('kernel32', use_last_error=True)
        handle, dword, mask = ctypes.c_void_p, ctypes.c_uint32, ctypes.c_size_t
        pointer = ctypes.POINTER

        def api(name, result, *args):
            fn = getattr(kernel, name)
            fn.argtypes = args
            fn.restype = result
            return fn

        self._open = api('OpenProcess', handle, dword, ctypes.c_int, dword)
        self._close = api('CloseHandle', ctypes.c_int, handle)
        self._image = api('QueryFullProcessImageNameW', ctypes.c_int, handle, dword, ctypes.c_wchar_p, pointer(dword))
        self._wait = api('WaitForSingleObject', dword, handle, dword)
        self._get = api('GetProcessAffinityMask', ctypes.c_int, handle, pointer(mask), pointer(mask))
        self._set = api('SetProcessAffinityMask', ctypes.c_int, handle, mask)
        self._sets = (api('GetProcessDefaultCpuSets', ctypes.c_int, handle, pointer(dword), dword, pointer(dword))
                      if hasattr(kernel, 'GetProcessDefaultCpuSets') else None)
        if api('GetActiveProcessorGroupCount', ctypes.c_uint16)() != 1:
            raise _Unavailable('multiple-processor-groups')
        topology = api('GetLogicalProcessorInformationEx', ctypes.c_int, dword, handle, pointer(dword))
        size = dword()
        if topology(0, None, ctypes.byref(size)) or ctypes.get_last_error() != 122 or not size.value:
            raise _Unavailable('topology-unavailable')
        buffer = ctypes.create_string_buffer(size.value)
        if not topology(0, buffer, ctypes.byref(size)):
            raise ctypes.WinError(ctypes.get_last_error())
        self.cores = _parse_cores(buffer.raw[:size.value])

    def open(self, resources, pid, expected):
        # PROCESS_QUERY_INFORMATION | PROCESS_SET_INFORMATION | SYNCHRONIZE.
        # Check the image and restore using this same handle, even if a PID is reused.
        handle = self._open(0x0400 | 0x0200 | 0x100000, False, pid)
        if not handle:
            raise ctypes.WinError(ctypes.get_last_error())
        resources.callback(self._close, handle)
        length = ctypes.c_uint32(32768)
        image = ctypes.create_unicode_buffer(length.value)
        if not self._image(handle, 0, image, ctypes.byref(length)) or Path(image.value) != expected:
            raise _Unavailable('unexpected-process')
        count = ctypes.c_uint32()
        if self._sets and (not self._sets(handle, None, 0, ctypes.byref(count)) or count.value):
            raise _Unavailable('existing-cpu-set-policy')
        return handle

    def current(self, handle):
        if self._wait(handle, 0) == 0:
            return None  # Already exited. Never reopen by PID.
        process, system = ctypes.c_size_t(), ctypes.c_size_t()
        if not self._get(handle, ctypes.byref(process), ctypes.byref(system)):
            raise ctypes.WinError(ctypes.get_last_error())
        return process.value & system.value

    def assign(self, handle, mask):
        if not self._set(handle, mask):
            raise ctypes.WinError(ctypes.get_last_error())


class HostCpuPlacement:
    """Owned by one room controller, including the attached in-game host."""
    def __init__(self, attached):
        self._player = attached
        self._server = None
        self._handles = ExitStack()
        self._changes = []
        self._report = {'status': 'waiting'}

    def started(self, mode, pid, image):
        # The controller starts the server first. A standalone player (if
        # needed) only starts once that server has signalled readiness.
        if mode == 'private-server':
            self._server = pid, image
        else:
            self._player = pid, image
        if not self._player or not self._server or self._report['status'] != 'waiting':
            return self._report
        try:
            if self._player[0] == self._server[0]:
                raise _Unavailable('same-process')
            api = self._api = _Windows()
            player = api.open(self._handles, *self._player)
            server = api.open(self._handles, *self._server)
            old_player, old_server = api.current(player), api.current(server)
            game_mask, server_mask = split_cores(api.cores, old_player, old_server)
            for handle, old, new in ((server, old_server, server_mask), (player, old_player, game_mask)):
                if api.current(handle) != old:
                    raise _Unavailable('affinity-changed')
                if new != old:
                    api.assign(handle, new)
                    self._changes.append((handle, old, new))
            if api.current(player) != game_mask or api.current(server) != server_mask:
                raise _Unavailable('verification-failed')
            self._report = dict(status='separated', gameMask=hex(game_mask), serverMask=hex(server_mask),
                                gameCores=sum(bool(m & game_mask) for m, _ in api.cores),
                                serverCores=sum(bool(m & server_mask) for m, _ in api.cores))
        except (OSError, _Unavailable, AttributeError) as error:
            reason = str(error) if isinstance(error, _Unavailable) else 'windows-api-unavailable'
            self._report = dict(status='default', reason=reason)
            self.close()
        return self._report

    def close(self):
        # Fail open for hosting. Undo partial placement, but respect any mask
        # the user has since chosen in Task Manager.
        try:
            while self._changes:
                handle, old, assigned = self._changes.pop()
                try:
                    if self._api.current(handle) == assigned:
                        self._api.assign(handle, old)
                        if self._api.current(handle) not in (None, old):
                            self._report['restoreFailed'] = True
                except OSError:
                    self._report['restoreFailed'] = True
        finally:
            self._handles.close()
        return self._report
