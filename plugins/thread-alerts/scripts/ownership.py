"""One listener per Codex home and Windows session, with cooperative upgrade."""

from contextlib import ExitStack
import ctypes as ct
from ctypes import wintypes as win
import hashlib
import mmap
from pathlib import Path
import struct
import sys
import threading

from daemon import Daemon
from watcher import Watcher

_kernel = ct.WinDLL("kernel32", use_last_error=True)


def _bind(name, result, *args):
    fn = getattr(_kernel, name)
    fn.restype, fn.argtypes = result, args
    return fn


_create_mutex = _bind("CreateMutexW", win.HANDLE, win.LPVOID, win.BOOL, win.LPCWSTR)
_create_event = _bind("CreateEventW", win.HANDLE, win.LPVOID, win.BOOL, win.BOOL, win.LPCWSTR)
_close = _bind("CloseHandle", win.BOOL, win.HANDLE)
_wait = _bind("WaitForSingleObject", win.DWORD, win.HANDLE, win.DWORD)
_release = _bind("ReleaseMutex", win.BOOL, win.HANDLE)
_signal = _bind("SetEvent", win.BOOL, win.HANDLE)
_reset = _bind("ResetEvent", win.BOOL, win.HANDLE)
_session = _bind("ProcessIdToSessionId", win.BOOL, win.DWORD, ct.POINTER(win.DWORD))
_pid = _bind("GetCurrentProcessId", win.DWORD)


def _checked(value):
    if not value:
        raise ct.WinError(ct.get_last_error())
    return value


def _acquire(handle, milliseconds):
    result = _wait(handle, milliseconds)
    if result in (0, 0x80):  # signalled or abandoned mutex
        return True
    if result == 0x102:
        return False
    raise ct.WinError(ct.get_last_error())


# Only the election mutex holder accesses the mapping. Publish a complete
# version by switching slots last, even if a candidate crashes mid-write.
_version = struct.Struct("<III")


def _publish(page, version):
    slot = 1 if page[0] == 0 else 0
    _version.pack_into(page, 1 + slot * _version.size, *version)
    page[0] = slot


def _listen(home, session, ready, handoff, closed):
    stop = threading.Event()

    def cancel_on_handoff():
        while not stop.is_set():
            if closed.is_set() or _acquire(handoff, 200):
                stop.set()
                return

    monitor = threading.Thread(target=cancel_on_handoff, daemon=True)
    monitor.start()
    try:
        Watcher(home, session).run(stop, ready)
    finally:
        stop.set()
        monitor.join()


def coordinate(home: Path, version: str, closed: threading.Event):
    release = tuple(map(int, version.split(".")))
    if len(release) != 3 or any(not 0 <= n <= 0xFFFFFFFF for n in release):
        raise ValueError("Expected numeric major.minor.patch")
    session = win.DWORD()
    _checked(_session(_pid(), ct.byref(session)))
    # Keep the original mutex name so earlier, non-cooperative releases
    # cannot run a second listener while this process owns the daemon.
    name = "Local\\CodexThreadAlerts-" + hashlib.sha256(str(home).upper().encode()).hexdigest().upper()
    with ExitStack() as stack:
        def hold(handle):
            stack.callback(_close, _checked(handle))
            return handle

        owner = hold(_create_mutex(None, False, name))
        election = hold(_create_mutex(None, False, name + "-election"))
        handoff = hold(_create_event(None, False, False, name + "-handoff"))
        page = stack.enter_context(mmap.mmap(-1, 1 + 2 * _version.size, tagname=name + "-version"))
        while not closed.is_set():
            if not _acquire(election, 500):
                continue
            ready = None
            acquired = False
            delay = 0.75
            try:
                current = _version.unpack_from(page, 1 + page[0] * _version.size)
                if current > release:
                    return
                acquired = _acquire(owner, 0)
                if not acquired and (0, 0, 0) < current < release:
                    # Prepare the new socket before asking the old owner to
                    # yield. Only the owner can act on buffered notifications.
                    ready = Daemon(home)
                    try:
                        ready.connect(closed)
                        if closed.is_set():
                            return
                        _checked(_signal(handoff))
                        for _ in range(40):
                            if closed.is_set():
                                return
                            if _acquire(owner, 500):
                                acquired = True
                                break
                    except Exception as error:
                        if not closed.is_set():
                            print(f"thread-alerts: upgrade deferred ({type(error).__name__})", file=sys.stderr)
                        delay = 3
                    finally:
                        if not acquired:
                            ready.close()
                if acquired:
                    # The candidate's host can close stdin while the old
                    # listener finishes a write. Do not retire the old version
                    # on behalf of a process that has already been dismissed.
                    if closed.is_set():
                        _checked(_release(owner))
                        if ready is not None:
                            ready.close()
                        return
                    _checked(_reset(handoff))
                    _publish(page, release)
            finally:
                _checked(_release(election))

            if not acquired:
                closed.wait(delay)
                continue
            try:
                _listen(home, session.value, ready, handoff, closed)
            finally:
                _checked(_release(owner))
            # Rejoin the election only after releasing ownership. A successful
            # upgrade retires us; if the candidate died we can resume.
