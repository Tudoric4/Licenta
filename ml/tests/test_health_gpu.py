"""``GET /health``, ``GET /gpu`` and ``POST /shutdown``."""

from __future__ import annotations

from fastapi.testclient import TestClient

from conftest import ClientFactory, FakeNvml, JobControls, assert_error, wait_for
from licenta_ml import __version__

GPU_FIELDS = {
    "available",
    "reason",
    "name",
    "vram_total_mb",
    "vram_free_mb",
    "vram_used_mb",
    "driver_version",
    "cuda_driver_version",
    "temperature_c",
    "utilization_percent",
}


def test_health_content(client: TestClient) -> None:
    response = client.get("/health")
    assert response.status_code == 200
    body = response.json()
    assert set(body) == {
        "status",
        "api_version",
        "server_version",
        "uptime_seconds",
        "torch_loaded",
        "active_job_id",
        "inference_session_id",
    }
    assert body["status"] == "ok"
    assert body["api_version"] == 1
    assert body["server_version"] == __version__
    assert isinstance(body["uptime_seconds"], float) and body["uptime_seconds"] >= 0
    assert isinstance(body["torch_loaded"], bool)
    assert body["active_job_id"] is None


def test_health_reports_active_job(client: TestClient, controls: JobControls) -> None:
    job = client.post("/jobs", json={"kind": "controlled"}).json()
    controls.started.wait(5)
    assert client.get("/health").json()["active_job_id"] == job["id"]
    controls.release.set()
    wait_for(lambda: client.get("/health").json()["active_job_id"] is None)


def test_gpu_normal(make_client: ClientFactory) -> None:
    nvml = FakeNvml()
    body = make_client(nvml=nvml).get("/gpu").json()
    assert set(body) == GPU_FIELDS
    assert body == {
        "available": True,
        "reason": None,
        "name": "NVIDIA GeForce RTX 4060 Laptop GPU",
        "vram_total_mb": 8188,
        "vram_free_mb": 7116,
        "vram_used_mb": 841,
        "driver_version": "617.42",
        "cuda_driver_version": "13.4",
        "temperature_c": 47,
        "utilization_percent": 3,
    }
    assert nvml.init_calls == 1 and nvml.shutdown_calls == 1


def test_gpu_nvml_is_initialised_and_shut_down_on_every_call(make_client: ClientFactory) -> None:
    nvml = FakeNvml()
    client = make_client(nvml=nvml)
    for _ in range(3):
        client.get("/gpu")
    assert nvml.init_calls == 3 and nvml.shutdown_calls == 3


def test_gpu_bytes_strings(make_client: ClientFactory) -> None:
    body = make_client(nvml=FakeNvml(as_bytes=True)).get("/gpu").json()
    assert body["name"] == "NVIDIA GeForce RTX 4060 Laptop GPU"
    assert body["driver_version"] == "617.42"


def _assert_unavailable(body: dict[str, object], reason: str) -> None:
    assert set(body) == GPU_FIELDS
    assert body["available"] is False
    assert body["reason"] == reason
    assert all(body[name] is None for name in GPU_FIELDS - {"available", "reason"})


def test_gpu_no_device(make_client: ClientFactory) -> None:
    nvml = FakeNvml(count=0)
    response = make_client(nvml=nvml).get("/gpu")
    assert response.status_code == 200
    _assert_unavailable(response.json(), "no_device")
    assert nvml.shutdown_calls == 1


def test_gpu_init_failure(make_client: ClientFactory) -> None:
    nvml = FakeNvml(init_error=True)
    response = make_client(nvml=nvml).get("/gpu")
    assert response.status_code == 200
    _assert_unavailable(response.json(), "nvml_unavailable")
    assert nvml.shutdown_calls == 0


def test_gpu_query_failure_still_shuts_nvml_down(make_client: ClientFactory) -> None:
    nvml = FakeNvml(query_error=True)
    response = make_client(nvml=nvml).get("/gpu")
    _assert_unavailable(response.json(), "nvml_unavailable")
    assert nvml.shutdown_calls == 1


def test_gpu_optional_sensors_missing(make_client: ClientFactory) -> None:
    body = make_client(nvml=FakeNvml(sensors=False)).get("/gpu").json()
    assert body["available"] is True
    assert body["temperature_c"] is None
    assert body["utilization_percent"] is None
    assert body["vram_total_mb"] == 8188


def test_shutdown_returns_202_and_refuses_new_jobs(client: TestClient) -> None:
    response = client.post("/shutdown")
    assert response.status_code == 202
    assert response.json() == {"status": "shutting_down"}
    assert_error(client.post("/jobs", json={"kind": "instant"}), 503, "shutting_down")
    # Read-only endpoints keep answering until the process exits.
    assert client.get("/health").status_code == 200


def test_shutdown_cancels_the_active_job(client: TestClient, controls: JobControls) -> None:
    job = client.post("/jobs", json={"kind": "controlled"}).json()
    controls.started.wait(5)
    assert client.post("/shutdown").status_code == 202
    wait_for(lambda: client.get(f"/jobs/{job['id']}").json()["state"] == "cancelled")


def test_shutdown_calls_the_server_stopper(client: TestClient) -> None:
    stopped: list[bool] = []
    client.app.state.lifecycle.bind_server_stopper(lambda: stopped.append(True))  # type: ignore[attr-defined]
    client.post("/shutdown")
    assert stopped == [True]
