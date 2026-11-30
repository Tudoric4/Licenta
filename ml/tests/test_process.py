"""The real entry point started as a child process, the way the application starts it."""

from __future__ import annotations

import http.client
import json
import os
import queue
import re
import secrets
import socket
import subprocess
import sys
import threading
import time
from collections.abc import Iterator
from dataclasses import dataclass, field
from pathlib import Path

import pytest

READY = re.compile(r"LICENTA_ML_READY port=(\d+)")
START_TIMEOUT = 60.0
EXIT_TIMEOUT = 15.0


@dataclass
class ServerProcess:
    process: subprocess.Popen[bytes]
    token: str
    stdout_lines: queue.Queue[str] = field(default_factory=queue.Queue)
    stderr_chunks: list[bytes] = field(default_factory=list)
    pumps: list[threading.Thread] = field(default_factory=list)
    port: int = 0

    def stdout_text(self) -> str:
        lines = []
        while not self.stdout_lines.empty():
            lines.append(self.stdout_lines.get_nowait())
        return "".join(lines)

    def stderr_text(self) -> str:
        return b"".join(self.stderr_chunks).decode("utf-8", errors="replace")

    def request(
        self,
        method: str,
        path: str,
        *,
        body: bytes | None = None,
        headers: dict[str, str] | None = None,
        authorized: bool = True,
    ) -> tuple[int, dict[str, object]]:
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=30)
        try:
            all_headers = {"Authorization": f"Bearer {self.token}"} if authorized else {}
            all_headers.update(headers or {})
            connection.request(method, path, body=body, headers=all_headers)
            response = connection.getresponse()
            return response.status, json.loads(response.read() or b"null")
        finally:
            connection.close()


def _pump_lines(stream: object, sink: queue.Queue[str]) -> None:
    for raw in iter(stream.readline, b""):  # type: ignore[attr-defined]
        sink.put(raw.decode("utf-8", errors="replace"))


def _pump_bytes(stream: object, sink: list[bytes]) -> None:
    for chunk in iter(lambda: stream.read(4096), b""):  # type: ignore[attr-defined]
        sink.append(chunk)


def _environment(tmp_path: Path, token: str | None, **extra: str) -> dict[str, str]:
    env = {key: value for key, value in os.environ.items() if not key.startswith("LICENTA_ML_")}
    if token is not None:
        env["LICENTA_ML_TOKEN"] = token
    env["LICENTA_ML_DATA_ROOT"] = str(tmp_path)
    env.update(extra)
    return env


def _spawn(env: dict[str, str], token: str) -> ServerProcess:
    process = subprocess.Popen(
        [sys.executable, "-I", "-X", "utf8", "-m", "licenta_ml.server"],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        env=env,
    )
    server = ServerProcess(process=process, token=token)
    server.pumps = [
        threading.Thread(target=_pump_lines, args=(process.stdout, server.stdout_lines), daemon=True),
        threading.Thread(target=_pump_bytes, args=(process.stderr, server.stderr_chunks), daemon=True),
    ]
    for pump in server.pumps:
        pump.start()
    return server


def _drain(server: ServerProcess) -> None:
    """Waits until the pumps reached end of file (the process has exited)."""
    for pump in server.pumps:
        pump.join(timeout=EXIT_TIMEOUT)


def _wait_ready(server: ServerProcess) -> None:
    line = server.stdout_lines.get(timeout=START_TIMEOUT)
    match = READY.fullmatch(line.rstrip("\r\n"))
    assert match is not None, "unexpected first stdout line"
    server.port = int(match.group(1))


def _stop(server: ServerProcess) -> None:
    process = server.process
    if process.poll() is None:
        process.kill()
    process.wait(timeout=EXIT_TIMEOUT)
    _drain(server)
    for stream in (process.stdin, process.stdout, process.stderr):
        if stream is not None:
            try:
                stream.close()
            except OSError:
                pass


@pytest.fixture
def server(tmp_path: Path) -> Iterator[ServerProcess]:
    token = secrets.token_hex(32)
    started = _spawn(_environment(tmp_path, token, LICENTA_ML_MAX_BODY_BYTES="4096"), token)
    try:
        _wait_ready(started)
        yield started
    finally:
        _stop(started)


def test_ready_line_health_and_no_token_in_output(server: ServerProcess) -> None:
    status, body = server.request("GET", "/health")
    assert status == 200
    assert isinstance(body, dict) and body["status"] == "ok"
    assert body["torch_loaded"] is False

    status, body = server.request("GET", "/health", authorized=False)
    assert status == 401

    status, body = server.request("GET", "/gpu")
    assert status == 200
    assert isinstance(body, dict) and isinstance(body["available"], bool)

    status, _ = server.request("POST", "/shutdown")
    assert status == 202
    assert server.process.wait(timeout=EXIT_TIMEOUT) == 0
    _drain(server)
    assert server.stdout_text() == ""  # nothing after the READY line
    assert server.token not in server.stderr_text()
    assert "Authorization" not in server.stderr_text()


def test_shutdown_exits_with_code_0(server: ServerProcess) -> None:
    status, body = server.request("POST", "/shutdown")
    assert (status, body) == (202, {"status": "shutting_down"})
    assert server.process.wait(timeout=EXIT_TIMEOUT) == 0


def test_bad_host_on_real_server(server: ServerProcess) -> None:
    status, body = server.request("GET", "/health", headers={"Host": f"localhost:{server.port}"})
    assert status == 400
    assert isinstance(body, dict) and body["error"]["code"] == "bad_host"


def test_streamed_oversize_body_on_real_server(server: ServerProcess) -> None:
    def chunks() -> Iterator[bytes]:
        yield b'{"kind": "environment_check", "x": "'
        for _ in range(64):
            yield b"a" * 1024
        yield b'"}'

    connection = http.client.HTTPConnection("127.0.0.1", server.port, timeout=30)
    try:
        connection.putrequest("POST", "/jobs")
        connection.putheader("Authorization", f"Bearer {server.token}")
        connection.putheader("Content-Type", "application/json")
        connection.putheader("Transfer-Encoding", "chunked")
        connection.endheaders()
        try:
            for chunk in chunks():
                connection.send(f"{len(chunk):x}\r\n".encode() + chunk + b"\r\n")
            connection.send(b"0\r\n\r\n")
        except OSError:
            pass  # the server may close the connection as soon as it answered
        try:
            response = connection.getresponse()
        except ConnectionError:
            # The server answered 413 and closed while this side was still sending; the
            # operating system may then reset the connection and drop the unread answer.
            # The 413 body itself is asserted by the in-process tests; what matters here is
            # that the real server refused the body and keeps serving.
            response = None
        if response is not None:
            assert response.status == 413
            try:
                payload = response.read()
            except ConnectionError:
                payload = None  # the reset arrived between the response head and its body
            if payload is not None:
                assert json.loads(payload)["error"]["code"] == "payload_too_large"
    finally:
        connection.close()
    status, _ = server.request("GET", "/health")
    assert status == 200
    status, body = server.request("GET", "/jobs")
    assert status == 200
    assert isinstance(body, dict) and body["jobs"] == [], "the oversize request must not have created a job"


def test_bound_to_loopback_only(server: ServerProcess) -> None:
    for address in _other_addresses():
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
            probe.settimeout(5)
            with pytest.raises(OSError):
                probe.connect((address, server.port))


def _other_addresses() -> list[str]:
    addresses = {"127.0.0.2"} if sys.platform != "darwin" else set()
    try:
        addresses.update(
            info[4][0]
            for info in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET)
            if not str(info[4][0]).startswith("127.")
        )
    except OSError:
        pass
    return sorted(addresses)


@pytest.mark.skipif(sys.platform != "win32", reason="SO_EXCLUSIVEADDRUSE exists only on Windows")
def test_port_is_exclusive(server: ServerProcess) -> None:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as thief:
        thief.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        with pytest.raises(OSError):
            thief.bind(("127.0.0.1", server.port))


def test_closing_stdin_stops_the_server(tmp_path: Path) -> None:
    token = secrets.token_hex(32)
    started = _spawn(_environment(tmp_path, token, LICENTA_ML_PARENT_WATCH="stdin"), token)
    try:
        _wait_ready(started)
        assert started.request("GET", "/health")[0] == 200
        assert started.process.stdin is not None
        started.process.stdin.close()
        assert started.process.wait(timeout=EXIT_TIMEOUT) == 0
    finally:
        _stop(started)


def test_a_job_can_load_native_libraries_while_stdin_is_watched(tmp_path: Path) -> None:
    # Regression: with the watcher blocked in a read on the stdin pipe, loading NumPy in the
    # job thread hung for ever on Windows (its OpenBLAS looks at the standard handles while it
    # loads, and every operation on a pipe waits for a pending synchronous read).
    token = secrets.token_hex(32)
    started = _spawn(_environment(tmp_path, token, LICENTA_ML_PARENT_WATCH="stdin"), token)
    try:
        _wait_ready(started)
        params = {
            "thresholds": {
                "min_ok_images": 100,
                "min_images_per_defect_type": 30,
                "min_test_images": 300,
                "target_permille": 990,
            },
            "defect_types": [],
            "images": [],
        }
        status, job = started.request(
            "POST",
            "/jobs",
            body=json.dumps({"kind": "dataset_evaluation", "params": params}).encode(),
            headers={"Content-Type": "application/json"},
        )
        assert status == 202
        deadline = time.monotonic() + 30
        while job["state"] in ("queued", "running") and time.monotonic() < deadline:
            time.sleep(0.1)
            _, job = started.request("GET", f"/jobs/{job['id']}")
        assert job["state"] == "succeeded"
        assert job["result"]["verdict"] == "red"

        # The watcher still does its job afterwards: bytes on stdin are ignored, closing it stops the server.
        assert started.process.stdin is not None
        started.process.stdin.write(b"ignored")
        started.process.stdin.flush()
        time.sleep(0.6)
        assert started.process.poll() is None
        started.process.stdin.close()
        assert started.process.wait(timeout=EXIT_TIMEOUT) == 0
    finally:
        _stop(started)


def test_shutdown_with_parent_watch_exits_with_code_0(tmp_path: Path) -> None:
    # Regression: finalising with the stdin reader thread alive crashed on Windows (0xC0000005).
    token = secrets.token_hex(32)
    started = _spawn(_environment(tmp_path, token, LICENTA_ML_PARENT_WATCH="stdin"), token)
    try:
        _wait_ready(started)
        assert started.request("GET", "/gpu")[0] == 200
        assert started.request("POST", "/shutdown")[0] == 202
        assert started.process.wait(timeout=EXIT_TIMEOUT) == 0
    finally:
        _stop(started)


def test_stdin_is_ignored_without_parent_watch(server: ServerProcess) -> None:
    assert server.process.stdin is not None
    server.process.stdin.close()
    time.sleep(1.0)
    assert server.process.poll() is None
    assert server.request("GET", "/health")[0] == 200


@pytest.mark.parametrize("token", [None, "", "abc", "z" * 64, "ab" * 33])
def test_invalid_token_exits_with_code_2(tmp_path: Path, token: str | None) -> None:
    started = _spawn(_environment(tmp_path, token), token or "")
    try:
        assert started.process.wait(timeout=START_TIMEOUT) == 2
        _drain(started)
        assert started.stdout_text() == ""
        if token:
            assert token not in started.stderr_text()
        assert len(started.stderr_text().strip().splitlines()) == 1
    finally:
        _stop(started)


def test_relative_data_root_exits_with_code_2(tmp_path: Path) -> None:
    token = secrets.token_hex(32)
    env = _environment(tmp_path, token)
    env["LICENTA_ML_DATA_ROOT"] = "relative/dir"
    started = _spawn(env, token)
    try:
        assert started.process.wait(timeout=START_TIMEOUT) == 2
        _drain(started)
        assert started.stdout_text() == ""
        assert token not in started.stderr_text()
    finally:
        _stop(started)


def _read_until_closed(connection: socket.socket, seconds: float) -> tuple[bytes, bool]:
    """Reads until the peer closes or the time is up. Returns the bytes and whether it closed."""
    connection.settimeout(seconds)
    received = b""
    try:
        while True:
            chunk = connection.recv(4096)
            if not chunk:
                return received, True
            received += chunk
    except TimeoutError:
        return received, False
    except ConnectionError:
        return received, True


def test_refused_request_also_loses_its_connection(server: ServerProcess) -> None:
    # No token, and a body that never arrives: the 401 must not leave the connection open.
    with socket.create_connection(("127.0.0.1", server.port), timeout=5) as connection:
        connection.sendall(
            f"POST /jobs HTTP/1.1\r\nHost: 127.0.0.1:{server.port}\r\n"
            "Content-Type: application/json\r\nContent-Length: 1000\r\n\r\n{".encode("ascii")
        )
        received, closed = _read_until_closed(connection, 5)
    assert received.startswith(b"HTTP/1.1 401 ")
    assert b"connection: close" in received.lower()
    assert closed, "the server kept a refused connection open"


def test_connections_without_a_request_are_dropped_and_the_owner_is_served(
    server: ServerProcess,
) -> None:
    from licenta_ml.server.protocol import HEAD_TIMEOUT_SECONDS

    # More silent connections than the server has slots, half of them with an unfinished head.
    connections = [socket.create_connection(("127.0.0.1", server.port), timeout=5) for _ in range(80)]
    try:
        for connection in connections[::2]:
            connection.sendall(b"GET /health HTTP/1.1\r\nHost: 127.0.")
        time.sleep(HEAD_TIMEOUT_SECONDS + 1.5)
        closed = [_read_until_closed(connection, 0.2)[1] for connection in connections]
        assert all(closed), f"{closed.count(False)} idle connections were still open"
        status, _ = server.request("GET", "/health")
        assert status == 200
    finally:
        for connection in connections:
            connection.close()
