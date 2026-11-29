"""Shared fixtures: settings, an in-process client, fake job kinds and a fake NVML module."""

from __future__ import annotations

import secrets
import threading
import time
from collections.abc import Callable, Iterator, Mapping
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

import pytest
from fastapi.testclient import TestClient

from licenta_ml.server.app import create_app
from licenta_ml.server.config import Settings
from licenta_ml.server.jobs import JobContext, JobKind
from licenta_ml.server.schemas import RequestModel

TEST_PORT = 47123
BASE_URL = f"http://127.0.0.1:{TEST_PORT}"


def wait_for(predicate: Callable[[], bool], timeout: float = 5.0) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(0.01)
    raise AssertionError("condition not reached in time")


def assert_error(response: Any, status: int, code: str) -> None:
    assert response.status_code == status, response.text
    body = response.json()
    assert set(body) == {"error"}
    assert set(body["error"]) == {"code", "message"}
    assert body["error"]["code"] == code
    assert isinstance(body["error"]["message"], str) and body["error"]["message"]


# ---- fake job kinds ------------------------------------------------------------------------


class ValueParams(RequestModel):
    value: int = 1


class NoParams(RequestModel):
    pass


@dataclass
class JobControls:
    started: threading.Event = field(default_factory=threading.Event)
    release: threading.Event = field(default_factory=threading.Event)
    saw_cancel: threading.Event = field(default_factory=threading.Event)


def fake_job_kinds(controls: JobControls) -> dict[str, JobKind]:
    def instant(params: ValueParams, context: JobContext) -> Mapping[str, Any]:
        context.report(0.5, "working")
        return {"value": params.value}

    def controlled(params: NoParams, context: JobContext) -> Mapping[str, Any]:
        context.report(0.25, "waiting")
        controls.started.set()
        while not controls.release.wait(0.01):
            if context.cancel_requested:
                controls.saw_cancel.set()
            context.raise_if_cancelled()
        context.report(0.75, "finishing")
        return {"done": True}

    def boom(params: NoParams, context: JobContext) -> Mapping[str, Any]:
        raise RuntimeError("secret detail C:/private/path")

    return {
        "instant": JobKind(ValueParams, instant),
        "controlled": JobKind(NoParams, controlled),
        "boom": JobKind(NoParams, boom),
    }


# ---- fake NVML -----------------------------------------------------------------------------


class FakeNvmlError(Exception):
    pass


@dataclass
class _Memory:
    total: int
    free: int
    used: int


@dataclass
class _Utilization:
    gpu: int
    memory: int = 0


class FakeNvml:
    NVML_TEMPERATURE_GPU = 0

    def __init__(
        self,
        *,
        count: int = 1,
        as_bytes: bool = False,
        init_error: bool = False,
        sensors: bool = True,
        query_error: bool = False,
    ) -> None:
        self.count = count
        self.as_bytes = as_bytes
        self.init_error = init_error
        self.sensors = sensors
        self.query_error = query_error
        self.init_calls = 0
        self.shutdown_calls = 0

    def _text(self, value: str) -> str | bytes:
        return value.encode() if self.as_bytes else value

    def nvmlInit(self) -> None:
        self.init_calls += 1
        if self.init_error:
            raise FakeNvmlError("driver not loaded")

    def nvmlShutdown(self) -> None:
        self.shutdown_calls += 1

    def nvmlDeviceGetCount(self) -> int:
        return self.count

    def nvmlDeviceGetHandleByIndex(self, index: int) -> object:
        assert index == 0
        return object()

    def nvmlDeviceGetName(self, handle: object) -> str | bytes:
        if self.query_error:
            raise FakeNvmlError("unknown")
        return self._text("NVIDIA GeForce RTX 4060 Laptop GPU")

    def nvmlDeviceGetMemoryInfo(self, handle: object) -> _Memory:
        mib = 1024 * 1024
        return _Memory(total=8188 * mib, free=7116 * mib + 123, used=841 * mib + 5)

    def nvmlSystemGetDriverVersion(self) -> str | bytes:
        return self._text("617.42")

    def nvmlSystemGetCudaDriverVersion(self) -> int:
        return 13040

    def nvmlDeviceGetTemperature(self, handle: object, sensor: int) -> int:
        if not self.sensors:
            raise FakeNvmlError("not supported")
        return 47

    def nvmlDeviceGetUtilizationRates(self, handle: object) -> _Utilization:
        if not self.sensors:
            raise FakeNvmlError("not supported")
        return _Utilization(gpu=3)


# ---- app fixtures --------------------------------------------------------------------------


@pytest.fixture
def token() -> str:
    return secrets.token_hex(32)


@pytest.fixture
def settings(token: str, tmp_path: Path) -> Settings:
    return Settings(token=token.encode("ascii"), data_root=tmp_path, max_body_bytes=4096)


@pytest.fixture
def controls() -> Iterator[JobControls]:
    controls = JobControls()
    yield controls
    controls.release.set()


ClientFactory = Callable[..., TestClient]


@pytest.fixture
def make_client(
    settings: Settings, token: str, controls: JobControls
) -> Iterator[ClientFactory]:
    created: list[TestClient] = []

    def factory(
        *,
        job_kinds: Mapping[str, JobKind] | None = None,
        nvml: Any = None,
        authorized: bool = True,
    ) -> TestClient:
        app = create_app(
            settings,
            port=TEST_PORT,
            job_kinds=fake_job_kinds(controls) if job_kinds is None else job_kinds,
            nvml=FakeNvml() if nvml is None else nvml,
        )
        headers = {"Authorization": f"Bearer {token}"} if authorized else {}
        client = TestClient(app, base_url=BASE_URL, headers=headers, raise_server_exceptions=False)
        created.append(client)
        return client

    yield factory
    for client in created:
        client.app.state.jobs.shutdown(2.0)  # type: ignore[attr-defined]
        client.close()


@pytest.fixture
def client(make_client: ClientFactory) -> TestClient:
    return make_client()
