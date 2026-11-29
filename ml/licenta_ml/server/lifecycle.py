"""Graceful shutdown shared by ``POST /shutdown``, the parent watch and signals."""

from __future__ import annotations

import logging
import os
import sys
import threading
from collections.abc import Callable
from typing import BinaryIO

from licenta_ml.server.jobs import JobManager

_LOG = logging.getLogger(__name__)

# After the parent disappeared, the process is killed if it is still alive this long later.
PARENT_EXIT_GRACE_SECONDS = 5.0


class Lifecycle:
    def __init__(self, jobs: JobManager) -> None:
        self._jobs = jobs
        self._lock = threading.Lock()
        self._shutting_down = threading.Event()
        self._stop_server: Callable[[], None] | None = None
        self._stop_requested = False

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

    def stop_server(self) -> None:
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
            while stream is not None and stream.read(4096):
                pass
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


def _force_exit(hard_exit: Callable[[int], None]) -> None:
    _LOG.error("Graceful shutdown did not finish in time; exiting")
    try:
        sys.stderr.flush()
    finally:
        hard_exit(1)
