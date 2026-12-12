"""The ``training`` job through JobManager and the HTTP API, with the fake models."""

from __future__ import annotations

import threading
from collections.abc import Mapping
from pathlib import Path
from typing import Any

import pytest
from fastapi.testclient import TestClient

from conftest import ClientFactory, assert_error, wait_for
from licenta_ml.server.config import Settings
from licenta_ml.server.errors import ERRORS, JOB_ERRORS
from licenta_ml.server.job_kinds import default_job_kinds
from licenta_ml.server.jobs import JobContext, JobFailedError, JobKind, JobManager
from licenta_ml.training.params import TrainingParams
from licenta_ml.training.pipeline import STAGE_NAMES, run_training
from training_synthetic import TrainingDataset, fake_factories, small_dataset

SECRET = "C:/Users/someone/secret-folder"


@pytest.fixture
def settings(token: str, tmp_path: Path) -> Settings:
    root = tmp_path / "data"
    root.mkdir()
    return Settings(token=token.encode("ascii"), data_root=root, max_body_bytes=1024 * 1024)


@pytest.fixture
def dataset(settings: Settings) -> TrainingDataset:
    return small_dataset(settings.data_root)


def _kind(root: Path, gate: threading.Event | None = None, started: threading.Event | None = None) -> JobKind:
    """The production parameter model with the fake models; ``gate`` holds the job in
    segformer_folds until set."""

    def fail_in(event: str) -> None:
        if gate is not None and event == "build_segformer":
            if started is not None:
                started.set()
            gate.wait(10)

    def run(params: TrainingParams, context: JobContext) -> Mapping[str, Any]:
        return run_training(root, params, context, factories=fake_factories(fail_in=fail_in), device="cpu")

    return JobKind(TrainingParams, run)


def _final(client: TestClient, job_id: str) -> dict[str, Any]:
    wait_for(
        lambda: client.get(f"/jobs/{job_id}").json()["state"] in ("succeeded", "failed", "cancelled"),
        timeout=60,
    )
    return client.get(f"/jobs/{job_id}").json()


def test_production_kinds_include_training(settings: Settings) -> None:
    kinds = default_job_kinds(settings)
    assert kinds["training"].params_model is TrainingParams


def test_job_codes_are_not_http_errors() -> None:
    # Only the lack of memory and the unusable model are both: a job reports them in its error,
    # and an inspection request answers them with 507 and 422 (same meaning, same message).
    assert set(JOB_ERRORS) & set(ERRORS) == {"out_of_memory", "model_unavailable"}
    assert JOB_ERRORS["out_of_memory"] == ERRORS["out_of_memory"][1]
    assert JOB_ERRORS["model_unavailable"] == ERRORS["model_unavailable"][1]
    with pytest.raises(ValueError):
        JobFailedError("something_else")


def test_job_succeeds_through_the_http_api(make_client: ClientFactory, settings: Settings, dataset: TrainingDataset) -> None:
    client = make_client(job_kinds={"training": _kind(settings.data_root)})
    # What the application sends by default: a null rate, the automatic threshold rule.
    params = dataset.params(max_epochs=1, max_miss_rate_permille=None)
    response = client.post("/jobs", json={"kind": "training", "params": params})
    assert response.status_code == 202, response.text
    progress: list[float] = []
    stages: list[str] = []

    def done() -> bool:
        job = client.get(f"/jobs/{response.json()['id']}").json()
        progress.append(job["progress"])
        if job["stage"] and (not stages or stages[-1] != job["stage"]):
            stages.append(job["stage"])
        return job["state"] in ("succeeded", "failed", "cancelled")

    wait_for(done, timeout=60)
    final = client.get(f"/jobs/{response.json()['id']}").json()
    assert final["state"] == "succeeded", final
    assert final["progress"] == 1.0 and final["stage"] == "saving"
    assert progress == sorted(progress)
    assert all(stage in STAGE_NAMES for stage in stages)
    assert [STAGE_NAMES.index(s) for s in stages] == sorted(STAGE_NAMES.index(s) for s in stages)
    result = final["result"]
    assert set(result) == {"engine_version", "duration_seconds", "device", "seed", "dataset", "models", "validation", "test"}
    validation = result["validation"]
    assert validation["threshold_rule"] == "balanced" and validation["max_miss_rate_permille"] is None
    assert validation["balanced"] == {key: validation[key] for key in ("threshold", "missed", "false_rejects")}
    assert [row["max_miss_rate_permille"] for row in validation["tradeoff"]] == [0, 5, 10, 20, 30, 50, 100]
    output = settings.data_root.joinpath(*params["output_dir"].split("/"))
    assert sorted(p.name for p in output.iterdir()) == ["meta.json", "patchcore.safetensors", "segformer.safetensors", "unetpp.safetensors"]


def test_failure_code_reaches_the_job_object(make_client: ClientFactory, settings: Settings) -> None:
    dataset = TrainingDataset(settings.data_root)
    for _ in range(3):
        dataset.add()
    dataset.add(label="defect", classes=(1,))
    dataset.add(label="defect", classes=(2,))
    dataset.add(split="test")
    dataset.add(label="defect", split="test", classes=(1,))
    client = make_client(job_kinds={"training": _kind(settings.data_root)})
    job = client.post("/jobs", json={"kind": "training", "params": dataset.params()}).json()
    final = _final(client, job["id"])
    assert final["state"] == "failed"
    assert final["error"] == {"code": "not_enough_data", "message": JOB_ERRORS["not_enough_data"]}
    assert final["result"] is None


def test_cancel_through_http_removes_the_output(make_client: ClientFactory, settings: Settings, dataset: TrainingDataset) -> None:
    gate, started = threading.Event(), threading.Event()
    client = make_client(job_kinds={"training": _kind(settings.data_root, gate, started)})
    params = dataset.params(max_epochs=1)
    job = client.post("/jobs", json={"kind": "training", "params": params}).json()
    assert started.wait(30)
    running = client.get(f"/jobs/{job['id']}").json()
    assert running["state"] == "running" and running["stage"] == "loading_models"
    assert client.delete(f"/jobs/{job['id']}").status_code == 202
    gate.set()
    final = _final(client, job["id"])
    assert final["state"] == "cancelled" and final["result"] is None
    assert not settings.data_root.joinpath(*params["output_dir"].split("/")).exists()


@pytest.mark.parametrize(
    "mutate",
    [
        lambda p: p["images"][0].__setitem__("path", SECRET),
        lambda p: p.__setitem__("output_dir", SECRET),
        lambda p: p["images"][-1].__setitem__("group", p["images"][0]["group"]),
        lambda p: p.__setitem__("folds", 1),
        lambda p: p["images"][0].__setitem__(SECRET, 1),
        lambda p: p.__setitem__("max_miss_rate_permille", 201),
        lambda p: p.__delitem__("max_miss_rate_permille"),
    ],
    ids=["path", "output_dir", "group_in_both_splits", "folds", "extra_field", "miss_rate", "miss_rate_missing"],
)
def test_invalid_params_are_422_before_the_job_exists(
    make_client: ClientFactory, settings: Settings, dataset: TrainingDataset, mutate: Any
) -> None:
    client = make_client(job_kinds=default_job_kinds(settings))
    params = dataset.params()
    mutate(params)
    response = client.post("/jobs", json={"kind": "training", "params": params})
    assert_error(response, 422, "invalid_request")
    assert SECRET not in response.text and "projects/" not in response.text
    assert client.get("/jobs").json()["jobs"] == []


def test_job_manager_reports_failure_code(settings: Settings, dataset: TrainingDataset) -> None:
    output_dir = dataset.output_dir()
    settings.data_root.joinpath(*output_dir.split("/")).mkdir(parents=True)
    manager = JobManager({"training": _kind(settings.data_root)})
    job = manager.submit("training", dataset.params(output_dir=output_dir))
    wait_for(lambda: manager.get(job.id).state in ("succeeded", "failed", "cancelled"), timeout=30)
    final = manager.get(job.id)
    assert final.state == "failed"
    assert final.error is not None and final.error.code == "output_unavailable"
    assert manager.shutdown(5)
