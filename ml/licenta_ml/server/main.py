"""Process entry point (docs/api.md, "Pornirea procesului", "Portul", "Oprirea")."""

from __future__ import annotations

import logging
import os
import signal
import socket
import sys
from typing import Final

from licenta_ml.server.config import Settings, SettingsError, load_settings

EXIT_OK: Final = 0
EXIT_FAILURE: Final = 1
EXIT_BAD_CONFIGURATION: Final = 2
READY_PREFIX: Final = "LICENTA_ML_READY port="
JOB_STOP_TIMEOUT_SECONDS: Final = 3.0

_LOG = logging.getLogger("licenta_ml.server")


def main() -> int:
    try:
        # Read first: the token is removed from the environment before anything else runs.
        settings = load_settings(os.environ)
    except SettingsError:
        sys.stderr.write("licenta-ml: invalid configuration; the server did not start.\n")
        sys.stderr.flush()
        return EXIT_BAD_CONFIGURATION

    ready_fd = _reserve_stdout()
    _configure_logging()
    try:
        sock = _listening_socket()
    except OSError:
        _LOG.exception("Could not open the listening socket")
        return EXIT_FAILURE
    try:
        code = _serve(settings, sock, ready_fd)
    finally:
        sock.close()
    if settings.parent_watch_stdin:
        # The parent-watch thread is still watching stdin (polling a Windows pipe, or blocked
        # in a read that cannot be interrupted elsewhere); interpreter finalisation with that
        # thread alive can crash on Windows (0xC0000005).
        # Everything is already cleaned up, so the process ends here.
        logging.shutdown()
        sys.stderr.flush()
        os._exit(code)
    return code


def _reserve_stdout() -> int:
    """Keeps the real stdout only for the READY line; everything else written to fd 1 or
    ``sys.stdout`` (by Python or native libraries) goes to stderr instead."""
    sys.stdout.flush()
    ready_fd = os.dup(1)
    os.dup2(2, 1)
    sys.stdout = sys.stderr
    return ready_fd


def _configure_logging() -> None:
    logging.basicConfig(
        level=logging.INFO,
        stream=sys.stderr,
        format="%(asctime)s %(levelname)s %(name)s: %(message)s",
    )


def _listening_socket() -> socket.socket:
    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        if sys.platform == "win32":
            # Exclusive use: no other process can bind the same port, even with SO_REUSEADDR.
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        sock.bind(("127.0.0.1", 0))
        sock.listen(64)
        sock.set_inheritable(False)
    except OSError:
        sock.close()
        raise
    return sock


def _serve(settings: Settings, sock: socket.socket, ready_fd: int) -> int:
    import uvicorn

    from licenta_ml.server.app import create_app
    from licenta_ml.server.lifecycle import Lifecycle, watch_parent_stdin
    from licenta_ml.server.protocol import HeadTimeoutH11Protocol

    port = int(sock.getsockname()[1])
    app = create_app(settings, port=port)
    lifecycle: Lifecycle = app.state.lifecycle

    config = uvicorn.Config(
        app,
        log_config=None,
        access_log=False,
        use_colors=False,
        server_header=False,
        proxy_headers=False,
        ws="none",
        lifespan="off",
        http=HeadTimeoutH11Protocol,
        loop="asyncio",
        timeout_graceful_shutdown=3,
        timeout_keep_alive=5,
        limit_concurrency=64,
    )

    class _Server(uvicorn.Server):
        async def startup(self, sockets: list[socket.socket] | None = None) -> None:
            await super().startup(sockets=sockets)
            if self.started and not self.should_exit:
                os.write(ready_fd, f"{READY_PREFIX}{port}\n".encode("ascii"))

    server = _Server(config)

    def stop() -> None:
        server.should_exit = True

    lifecycle.bind_server_stopper(stop)
    if settings.parent_watch_stdin:
        stdin = sys.stdin.buffer if sys.stdin is not None else None
        watch_parent_stdin(lifecycle, stdin)

    # uvicorn handles SIGINT / SIGTERM while serving and re-raises them afterwards; the
    # handler below turns a re-raised SIGTERM into a normal return so that cleanup runs.
    if hasattr(signal, "SIGTERM"):
        signal.signal(signal.SIGTERM, lambda *_: None)
    try:
        server.run(sockets=[sock])
    except KeyboardInterrupt:
        pass
    finally:
        lifecycle.begin_shutdown()
        jobs = app.state.jobs
        if not jobs.shutdown(JOB_STOP_TIMEOUT_SECONDS):
            _LOG.warning("The active job did not stop in time")
        lifecycle.run_cleanups()
        _LOG.info("Server stopped")
    return EXIT_OK if server.started else EXIT_FAILURE
