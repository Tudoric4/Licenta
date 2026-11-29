"""HTTP protocol with a time limit for the request head.

uvicorn counts every open connection against ``limit_concurrency`` and has no time limit for a
connection that never sends a complete request head: a local process without the token could
hold all the slots just by opening sockets. This protocol closes such a connection after
``HEAD_TIMEOUT_SECONDS``. Together with ``Connection: close`` on every refused request (see
``security.py``) a connection without the token lives a few seconds at most.

It does not make the server immune to a local process that keeps opening new connections; that
is a documented limit (docs/api.md, "Limite cunoscute").
"""

from __future__ import annotations

import asyncio
from typing import Final

from uvicorn.protocols.http.h11_impl import H11Protocol

HEAD_TIMEOUT_SECONDS: Final = 5.0


class HeadTimeoutH11Protocol(H11Protocol):
    _head_timer: asyncio.TimerHandle | None = None

    def connection_made(self, transport: asyncio.Transport) -> None:  # type: ignore[override]
        super().connection_made(transport)
        self._head_timer = self.loop.call_later(HEAD_TIMEOUT_SECONDS, self._on_head_timeout)

    def data_received(self, data: bytes) -> None:
        super().data_received(data)
        if self.cycle is not None:
            # A complete request head arrived. From here on uvicorn's keep-alive timer and the
            # body limit apply, and only a request with the token is kept open by the gate.
            self._cancel_head_timer()

    def connection_lost(self, exc: Exception | None) -> None:
        self._cancel_head_timer()
        super().connection_lost(exc)

    def _cancel_head_timer(self) -> None:
        if self._head_timer is not None:
            self._head_timer.cancel()
            self._head_timer = None

    def _on_head_timeout(self) -> None:
        self._head_timer = None
        if self.cycle is None and self.transport is not None and not self.transport.is_closing():
            self.transport.close()
