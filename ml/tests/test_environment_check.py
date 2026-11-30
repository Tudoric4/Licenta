"""The ``environment_check`` job with a fake ``torch`` module and without torch."""

from __future__ import annotations

import importlib.util
import sys
import threading
import types
from typing import Any

import pytest
from fastapi.testclient import TestClient

from conftest import ClientFactory, assert_error, wait_for
from licenta_ml.server.config import Settings
from licenta_ml.server.job_kinds import default_job_kinds


class FakeTensor:
    def __init__(self, rows: list[list[float]], device: str = "cpu", broken: bool = False) -> None:
        self.rows = rows
        self.device = device
        self.broken = broken

    def to(self, device: str) -> FakeTensor:
        return FakeTensor(self.rows, device, self.broken)

    def cpu(self) -> FakeTensor:
        rows = self.rows
        if self.broken and self.device != "cpu":
            rows = [[value + 1 for value in row] for row in rows]
        return FakeTensor(rows, "cpu")

    def __matmul__(self, other: FakeTensor) -> FakeTensor:
        assert self.device == other.device
        size = len(self.rows)
        product = [
            [sum(self.rows[i][k] * other.rows[k][j] for k in range(size)) for j in range(size)]
            for i in range(size)
        ]
        return FakeTensor(product, self.device, self.broken)


def make_fake_torch(
    *, cuda: bool = True, broken: bool = False, gate: threading.Event | None = None
) -> types.ModuleType:
    torch = types.ModuleType("torch")
    torch.__version__ = "2.15.0+cu132"  # type: ignore[attr-defined]
    torch.version = types.SimpleNamespace(cuda="13.2" if cuda else None)  # type: ignore[attr-defined]
    torch.float32 = "float32"  # type: ignore[attr-defined]
    torch.tensor = lambda data, dtype=None: FakeTensor(data, broken=broken)  # type: ignore[attr-defined]
    torch.equal = lambda a, b: a.rows == b.rows  # type: ignore[attr-defined]
    calls: dict[str, int] = {"empty_cache": 0}

    def is_available() -> bool:
        if gate is not None:
            gate.wait(5)
        return cuda

    def empty_cache() -> None:
        calls["empty_cache"] += 1

    torch.cuda = types.SimpleNamespace(  # type: ignore[attr-defined]
        is_available=is_available,
        get_device_name=lambda index: "NVIDIA GeForce RTX 4060 Laptop GPU",
        synchronize=lambda: None,
        empty_cache=empty_cache,
        calls=calls,
    )
    return torch


@pytest.fixture
def env_client(make_client: ClientFactory, settings: Settings) -> TestClient:
    return make_client(job_kinds=default_job_kinds(settings))


def _run(client: TestClient) -> dict[str, Any]:
    job = client.post("/jobs", json={"kind": "environment_check"}).json()
    wait_for(lambda: client.get(f"/jobs/{job['id']}").json()["state"] != "running"
             and client.get(f"/jobs/{job['id']}").json()["state"] != "queued")
    return client.get(f"/jobs/{job['id']}").json()


def test_with_cuda(env_client: TestClient, monkeypatch: pytest.MonkeyPatch) -> None:
    torch = make_fake_torch()
    monkeypatch.setitem(sys.modules, "torch", torch)
    final = _run(env_client)
    assert final["state"] == "succeeded"
    assert final["stage"] == "testing_gpu"
    assert final["result"] == {
        "torch_installed": True,
        "torch_version": "2.15.0+cu132",
        "cuda_available": True,
        "cuda_version": "13.2",
        "device_name": "NVIDIA GeForce RTX 4060 Laptop GPU",
        "gpu_test_passed": True,
    }
    assert torch.cuda.calls["empty_cache"] == 1


def test_wrong_gpu_result(env_client: TestClient, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setitem(sys.modules, "torch", make_fake_torch(broken=True))
    final = _run(env_client)
    assert final["state"] == "succeeded"
    assert final["result"]["gpu_test_passed"] is False


def test_without_cuda(env_client: TestClient, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setitem(sys.modules, "torch", make_fake_torch(cuda=False))
    final = _run(env_client)
    assert final["state"] == "succeeded"
    assert final["stage"] == "checking_cuda"
    assert final["result"] == {
        "torch_installed": True,
        "torch_version": "2.15.0+cu132",
        "cuda_available": False,
        "cuda_version": None,
        "device_name": None,
        "gpu_test_passed": False,
    }


NOT_INSTALLED = {
    "torch_installed": False,
    "torch_version": None,
    "cuda_available": None,
    "cuda_version": None,
    "device_name": None,
    "gpu_test_passed": False,
}


@pytest.mark.skipif(importlib.util.find_spec("torch") is not None, reason="torch is installed")
def test_torch_really_not_installed(env_client: TestClient) -> None:
    final = _run(env_client)
    assert final["state"] == "succeeded"
    assert final["stage"] == "loading_torch"
    assert final["result"] == NOT_INSTALLED
    assert "torch" not in sys.modules


def test_torch_import_blocked(env_client: TestClient, monkeypatch: pytest.MonkeyPatch) -> None:
    # sys.modules[name] = None makes "import torch" raise ImportError, installed or not.
    monkeypatch.setitem(sys.modules, "torch", None)
    final = _run(env_client)
    assert final["state"] == "succeeded"
    assert final["result"] == NOT_INSTALLED


def test_cancel_between_stages(env_client: TestClient, monkeypatch: pytest.MonkeyPatch) -> None:
    gate = threading.Event()
    monkeypatch.setitem(sys.modules, "torch", make_fake_torch(gate=gate))
    job = env_client.post("/jobs", json={"kind": "environment_check"}).json()
    wait_for(lambda: env_client.get(f"/jobs/{job['id']}").json()["stage"] == "checking_cuda")
    assert env_client.delete(f"/jobs/{job['id']}").status_code == 202
    gate.set()
    wait_for(lambda: env_client.get(f"/jobs/{job['id']}").json()["state"] == "cancelled")


def test_rejects_params(env_client: TestClient) -> None:
    response = env_client.post("/jobs", json={"kind": "environment_check", "params": {"x": 1}})
    assert_error(response, 422, "invalid_request")
