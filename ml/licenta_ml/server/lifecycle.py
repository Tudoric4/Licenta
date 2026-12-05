"""Graceful shutdown shared by ``POST /shutdown``, the parent watch and signals."""

from __future__ import annotations

import logging
import os
import sys
import threading
import time
from collections.abc import Callable
from typing import BinaryIO

from licenta_ml.server.jobs import JobManager

_LOG = logging.getLogger(__name__)

# After the parent disappeared, the process is killed if it is still alive this long later.
PARENT_EXIT_GRACE_SECONDS = 5.0

# How often standard input is asked whether the parent still holds its end (Windows pipes).
PARENT_POLL_SECONDS = 0.25

_FILE_TYPE_PIPE = 3


class Lifecycle:
    def __init__(self, jobs: JobManager) -> None:
        self._jobs = jobs
        self._lock = threading.Lock()
        self._shutting_down = threading.Event()
        self._stop_server: Callable[[], None] | None = None
        self._stop_requested = False
        self._cleanups: list[Callable[[], None]] = []

    @property
    def shutting_down(self) -> bool:
        return self._shutting_down.is_set()

    def bind_server_stopper(self, stop: Callable[[], None]) -> None:
        """Called by the entry point with a function that makes uvicorn exit."""
        with self._lock:
            self._stop_server = stop
            pending = self._stop_requested
        if pending:
            stop()

    def begin_shutdown(self) -> None:
        """Refuses new jobs and cancels the active one. Idempotent, any thread."""
        if not self._shutting_down.is_set():
            _LOG.info("Shutdown requested")
        self._shutting_down.set()
        self._jobs.begin_shutdown()

    def add_cleanup(self, cleanup: Callable[[], None]) -> None:
        """Registers something to release at shutdown (the inspection session). It must be
        idempotent: it runs when the server is asked to stop and again when it has stopped."""
        self._cleanups.append(cleanup)

    def run_cleanups(self) -> None:
        for cleanup in list(self._cleanups):
            try:
                cleanup()
            except Exception:
                _LOG.exception("A shutdown cleanup failed")

    def stop_server(self) -> None:
        self.run_cleanups()
        with self._lock:
            self._stop_requested = True
            stop = self._stop_server
        if stop is not None:
            stop()

    def shutdown(self) -> None:
        self.begin_shutdown()
        self.stop_server()


def watch_parent_stdin(
    lifecycle: Lifecycle,
    stream: BinaryIO | None,
    *,
    grace_seconds: float = PARENT_EXIT_GRACE_SECONDS,
    hard_exit: Callable[[int], None] = os._exit,
) -> threading.Thread:
    """Shuts the server down when standard input reaches end of file (the parent is gone)."""

    def watch() -> None:
        try:
            if stream is not None:
                wait_for_end_of_input(stream)
        except (OSError, ValueError):
            pass
        if lifecycle.shutting_down:
            # The application closes the pipe right after POST /shutdown: a normal stop,
            # already in progress.
            return
        _LOG.warning("Standard input closed; the parent process is gone")
        lifecycle.shutdown()
        killer = threading.Timer(grace_seconds, _force_exit, args=(hard_exit,))
        killer.daemon = True
        killer.start()

    thread = threading.Thread(target=watch, name="parent-watch", daemon=True)
    thread.start()
    return thread


def wait_for_end_of_input(stream: BinaryIO, poll_seconds: float = PARENT_POLL_SECONDS) -> None:
    """Returns when the other end of ``stream`` has been closed. What arrives is discarded.

    On Windows a pipe is polled instead of read. A thread blocked in a synchronous read holds
    the pipe, and every other operation on the same handle then waits for that read: a native
    library that looks at the standard handles while it loads (NumPy's OpenBLAS does) would
    hang for as long as the parent lives, and the job that imported it with it.
    """
    if sys.platform == "win32":
        handle = _windows_pipe_handle(stream)
        if handle is not None:
            _poll_windows_pipe(handle, poll_seconds)
            return
    while stream.read(4096):
        pass


def _windows_pipe_handle(stream: BinaryIO) -> int | None:
    """The operating-system handle of ``stream`` when it is a pipe, otherwise None."""
    import ctypes
    import msvcrt
    from ctypes import wintypes

    try:
        handle = msvcrt.get_osfhandle(stream.fileno())
    except (OSError, ValueError):
        return None
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.GetFileType.argtypes = [wintypes.HANDLE]
    kernel32.GetFileType.restype = wintypes.DWORD
    return handle if kernel32.GetFileType(handle) == _FILE_TYPE_PIPE else None


def _poll_windows_pipe(handle: int, poll_seconds: float) -> None:
    """Returns when the pipe is broken (the writer closed it) or can no longer be asked."""
    import ctypes
    from ctypes import wintypes

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.PeekNamedPipe.argtypes = [
        wintypes.HANDLE, wintypes.LPVOID, wintypes.DWORD,
        wintypes.LPDWORD, wintypes.LPDWORD, wintypes.LPDWORD,
    ]
    kernel32.PeekNamedPipe.restype = wintypes.BOOL
    kernel32.ReadFile.argtypes = [
        wintypes.HANDLE, wintypes.LPVOID, wintypes.DWORD, wintypes.LPDWORD, wintypes.LPVOID,
    ]
    kernel32.ReadFile.restype = wintypes.BOOL

    available = wintypes.DWORD(0)
    read = wintypes.DWORD(0)
    buffer = ctypes.create_string_buffer(4096)
    while True:
        # Never blocks and leaves no read pending on the handle.
        if not kernel32.PeekNamedPipe(handle, None, 0, None, ctypes.byref(available), None):
            return
        if available.value:
            # The bytes are already there, so this returns at once.
            size = min(available.value, len(buffer))
            if not kernel32.ReadFile(handle, buffer, size, ctypes.byref(read), None):
                return
            continue
        time.sleep(poll_seconds)


def _force_exit(hard_exit: Callable[[int], None]) -> None:
    _LOG.error("Graceful shutdown did not finish in time; exiting")
    try:
        sys.stderr.flush()
    finally:
        hard_exit(1)
