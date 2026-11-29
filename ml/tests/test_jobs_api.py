"""Job endpoints with injected fake job kinds."""

from __future__ import annotations

import re
from typing import Any

import pytest
from fastapi.testclient import TestClient

from conftest import ClientFactory, JobControls, assert_error, wait_for

JOB_FIELDS = {
    "id",
    "kind",
    "state",
    "progress",
    "stage",
    "created_at",
    "started_at",
    "finished_at",
    "result",
    "error",
}
TIMESTAMP = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z")


def _wait_final(client: TestClient, job_id: str) -> dict[str, Any]:
    wait_for(
        lambda: client.get(f"/jobs/{job_id}").json()["state"] in ("succeeded", "failed", "cancelled")
    )
    return client.get(f"/jobs/{job_id}").json()


def test_job_succeeds_with_result(client: TestClient) -> None:
    response = client.post("/jobs", json={"kind": "instant", "params": {"value": 7}})
    assert response.status_code == 202
    job = response.json()
    assert set(job) == JOB_FIELDS
    assert re.fullmatch(r"[0-9a-f]{32}", job["id"])
    assert job["kind"] == "instant"
    assert job["state"] in ("queued", "running", "succeeded")
    assert TIMESTAMP.fullmatch(job["created_at"])

    final = _wait_final(client, job["id"])
    assert final["state"] == "succeeded"
    assert final["progress"] == 1.0
    assert final["result"] == {"value": 7}
    assert final["error"] is None
    assert TIMESTAMP.fullmatch(final["started_at"])
    assert TIMESTAMP.fullmatch(final["finished_at"])


def test_params_may_be_missing_or_null(client: TestClient) -> None:
    for body in ({"kind": "instant"}, {"kind": "instant", "params": None}):
        job = client.post("/jobs", json=body).json()
        assert _wait_final(client, job["id"])["result"] == {"value": 1}


def test_progress_is_reported_while_running(client: TestClient, controls: JobControls) -> None:
    job = client.post("/jobs", json={"kind": "controlled"}).json()
    assert controls.started.wait(5)
    running = client.get(f"/jobs/{job['id']}").json()
    assert running["state"] == "running"
    assert running["progress"] == 0.25
    assert running["stage"] == "waiting"
    assert running["result"] is None
    controls.release.set()
    final = _wait_final(client, job["id"])
    assert final["state"] == "succeeded"
    assert final["stage"] == "finishing"
    assert final["result"] == {"done": True}


def test_failed_job_hides_exception_text(client: TestClient) -> None:
    job = client.post("/jobs", json={"kind": "boom"}).json()
    final = _wait_final(client, job["id"])
    assert final["state"] == "failed"
    assert final["result"] is None
    assert final["error"]["code"] == "internal_error"
    assert "secret" not in final["error"]["message"]
    assert "private" not in client.get(f"/jobs/{job['id']}").text


def test_cancel_running_job(client: TestClient, controls: JobControls) -> None:
    job = client.post("/jobs", json={"kind": "controlled"}).json()
    assert controls.started.wait(5)
    response = client.delete(f"/jobs/{job['id']}")
    assert response.status_code == 202
    assert set(response.json()) == JOB_FIELDS
    final = _wait_final(client, job["id"])
    assert final["state"] == "cancelled"
    assert final["result"] is None and final["error"] is None
    assert controls.saw_cancel.is_set()
    assert client.get("/health").json()["active_job_id"] is None


def test_second_job_while_active_gets_409(client: TestClient, controls: JobControls) -> None:
    job = client.post("/jobs", json={"kind": "controlled"}).json()
    assert_error(client.post("/jobs", json={"kind": "instant"}), 409, "gpu_busy")
    controls.release.set()
    _wait_final(client, job["id"])
    assert client.post("/jobs", json={"kind": "instant"}).status_code == 202


def test_unknown_kind_gets_422(client: TestClient) -> None:
    response = client.post("/jobs", json={"kind": "mine_bitcoin"})
    assert_error(response, 422, "unknown_job_kind")
    assert "mine_bitcoin" not in response.text


@pytest.mark.parametrize(
    "job_id",
    [
        "0123456789abcdef0123456789abcdef",
        "nope",
        "0123456789ABCDEF0123456789ABCDEF",
        "a" * 33,
        "not-hex-but-32-characters-long!!",
    ],
)
def test_unknown_or_malformed_id_gets_404(client: TestClient, job_id: str) -> None:
    assert_error(client.get(f"/jobs/{job_id}"), 404, "job_not_found")
    assert_error(client.delete(f"/jobs/{job_id}"), 404, "job_not_found")


def test_delete_finished_job_returns_200_unchanged(client: TestClient) -> None:
    job = client.post("/jobs", json={"kind": "instant"}).json()
    final = _wait_final(client, job["id"])
    response = client.delete(f"/jobs/{job['id']}")
    assert response.status_code == 200
    assert response.json() == final


def test_list_is_newest_first_and_keeps_last_20(client: TestClient) -> None:
    ids = []
    for value in range(23):
        job = client.post("/jobs", json={"kind": "instant", "params": {"value": value}}).json()
        _wait_final(client, job["id"])
        ids.append(job["id"])
    listed = client.get("/jobs").json()
    assert set(listed) == {"jobs"}
    assert [job["id"] for job in listed["jobs"]] == list(reversed(ids[-20:]))
    for forgotten in ids[:3]:
        assert_error(client.get(f"/jobs/{forgotten}"), 404, "job_not_found")


def test_empty_list(make_client: ClientFactory) -> None:
    assert make_client().get("/jobs").json() == {"jobs": []}
