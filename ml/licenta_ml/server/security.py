"""Request gate applied before routing: token, Host header, body size (docs/api.md)."""

from __future__ import annotations

import hmac
from collections.abc import Awaitable, Callable, MutableMapping
from typing import Any

from starlette.exceptions import HTTPException

from licenta_ml.server.errors import error_body_bytes, status_of

Scope = MutableMapping[str, Any]
Message = MutableMapping[str, Any]
Receive = Callable[[], Awaitable[Message]]
Send = Callable[[Message], Awaitable[None]]
ASGIApp = Callable[[Scope, Receive, Send], Awaitable[None]]

_BEARER_PREFIX = b"bearer "
# Longer headers cannot hold a valid token; they are rejected before any comparison.
_MAX_AUTHORIZATION_LENGTH = 256


class BodyTooLarge(HTTPException):
    """Raised from ``receive`` once a streamed body exceeds the limit.

    It derives from HTTPException so that FastAPI's body parsing re-raises it unchanged and the
    app's handler answers 413.
    """

    def __init__(self) -> None:
        super().__init__(status_code=413)


async def send_error(send: Send, code: str, *, close: bool = False) -> None:
    body = error_body_bytes(code)
    headers = [
        (b"content-type", b"application/json"),
        (b"content-length", str(len(body)).encode("ascii")),
    ]
    if close:
        headers.append((b"connection", b"close"))
    await send({"type": "http.response.start", "status": status_of(code), "headers": headers})
    await send({"type": "http.response.body", "body": body})


class SecurityMiddleware:
    """Pure ASGI middleware, so it also covers unknown routes (404) and wrong methods (405).

    Order: token (constant-time comparison), then the Host header, then the body limit.
    """

    def __init__(self, app: ASGIApp, *, token: bytes, port: int, max_body_bytes: int) -> None:
        self._app = app
        self._token = token
        self._expected_host = f"127.0.0.1:{port}".encode("ascii")
        self._max_body = max_body_bytes

    async def __call__(self, scope: Scope, receive: Receive, send: Send) -> None:
        if scope["type"] == "lifespan":
            await self._app(scope, receive, send)
            return
        if scope["type"] != "http":
            # WebSockets are disabled in uvicorn; refuse anything else defensively.
            if scope["type"] == "websocket":
                await send({"type": "websocket.close", "code": 1008})
            return

        headers: list[tuple[bytes, bytes]] = scope.get("headers", [])
        # A refused request also ends its connection: whoever has no token cannot keep one of
        # the server's connection slots, not even by leaving a request body unfinished.
        if not self._authorized(headers):
            await send_error(send, "unauthorized", close=True)
            return
        if not self._host_ok(headers):
            await send_error(send, "bad_host", close=True)
            return

        content_length = _single_header(headers, b"content-length")
        if content_length is _MULTIPLE:
            await send_error(send, "invalid_request", close=True)
            return
        if content_length is not None:
            if not content_length.isdigit() or len(content_length) > 19:
                await send_error(send, "invalid_request", close=True)
                return
            if int(content_length) > self._max_body:
                await send_error(send, "payload_too_large", close=True)
                return

        await self._app(scope, self._limited_receive(receive), send)

    def _authorized(self, headers: list[tuple[bytes, bytes]]) -> bool:
        value = _single_header(headers, b"authorization")
        if value is None or value is _MULTIPLE or len(value) > _MAX_AUTHORIZATION_LENGTH:
            supplied = b""
        elif value[: len(_BEARER_PREFIX)].lower() == _BEARER_PREFIX:
            supplied = value[len(_BEARER_PREFIX) :]
        else:
            supplied = b""
        # Always compare, so that a missing header and a wrong token take the same path.
        return hmac.compare_digest(supplied, self._token) and len(supplied) > 0

    def _host_ok(self, headers: list[tuple[bytes, bytes]]) -> bool:
        value = _single_header(headers, b"host")
        return isinstance(value, bytes) and value == self._expected_host

    def _limited_receive(self, receive: Receive) -> Receive:
        limit = self._max_body
        received = 0

        async def wrapped() -> Message:
            nonlocal received
            message = await receive()
            if message["type"] == "http.request":
                received += len(message.get("body", b""))
                if received > limit:
                    raise BodyTooLarge()
            return message

        return wrapped


class _Multiple(bytes):
    pass


_MULTIPLE = _Multiple(b"")


def _single_header(headers: list[tuple[bytes, bytes]], name: bytes) -> bytes | None:
    """Returns the value of a header that must appear at most once, or ``_MULTIPLE``."""
    found: bytes | None = None
    for key, value in headers:
        if key == name:
            if found is not None:
                return _MULTIPLE
            found = value
    return found
