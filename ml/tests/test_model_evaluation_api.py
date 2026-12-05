"""The ``model_evaluation`` job through JobManager and the HTTP API, with the fake models."""

from __future__ import annotations

import threading
from collections.abc import Callable, Iterator, Mapping
from pathlib import Path
from typing import Any

import pytest
from fastapi.testclient import TestClient

from conftest import BASE_URL, TEST_PORT, JobControls, assert_error, wait_for
from licenta_ml.retraining.evaluate import STAGE_NAMES, run_model_evaluation
from licenta_ml.retraining.params import ModelEvaluationParams
from licenta_ml.server.app import create_app
from licenta_ml.server.config import Settings
from licenta_ml.server.errors import JOB_ERRORS
from licenta_ml.server.job_kinds import default_job_kinds
from licenta_ml.server.jobs import JobContext, JobKind
from test_model_evaluation_support import TrainedModel, trained  # noqa: F401 (fixture)
from training_synthetic import fake_factories

SECRET = "C:/Users/someone/secret-folder"


def _kind(root: Path, gate: threading.Event | None = None, started: threading.Event | None = None) -> JobKind:
    """The production parameter model with the fake models; ``gate`` holds the job while it
    loads the backbone until set."""

    def fail_in(event: str) -> None:
        if gate is not None and event == "load_backbone":
            if started is not None:
                started.set()
            gate.wait(10)

    def run(params: ModelEvaluationParams, context: JobContext) -> Mapping[str, Any]:
        return run_model_evaluation(root, params, context, loaders=fake_factories(fail_in=fail_in).loaders, device="cpu")

    return JobKind(ModelEvaluationParams, run)


class Server:
    def __init__(self, client: TestClient) -> None:
        self.client = client

    def final(self, job_id: str) -> dict[str, Any]:
        wait_for(
            lambda: self.client.get(f"/jobs/{job_id}").json()["state"] in ("succeeded", "failed", "cancelled"),
            timeout=60,
        )
        return dict(self.client.get(f"/jobs/{job_id}").json())


@pytest.fixture
def make_server(token: str, trained: TrainedModel) -> Iterator[Callable[..., Server]]:
    created: list[tuple[TestClient, Any]] = []

    def factory(kind: JobKind) -> Server:
        settings = Settings(token=token.encode("ascii"), data_root=trained.dataset.root, max_body_bytes=1024 * 1024)
        app = create_app(
            settings,
            port=TEST_PORT,
            job_kinds={"model_evaluation": kind, **{"instant": _instant()}},
            inference_loaders=fake_factories().loaders,
            inference_device="cpu",
        )
        client = TestClient(
            app, base_url=BASE_URL, headers={"Authorization": f"Bearer {token}"}, raise_server_exceptions=False
        )
        created.append((client, app))
        return Server(client)

    yield factory
    for client, app in created:
        app.state.inference.close_for_shutdown()
        app.state.jobs.shutdown(2.0)
        client.close()


def _instant() -> JobKind:
    from conftest import ValueParams

    return JobKind(ValueParams, lambda params, context: {"value": params.value})


def test_production_kinds_include_model_evaluation(tmp_path: Path, token: str) -> None:
    kinds = default_job_kinds(Settings(token=token.encode("ascii"), data_root=tmp_path))
    assert kinds["model_evaluation"].params_model is ModelEvaluationParams
    assert set(kinds) == {"environment_check", "dataset_evaluation", "training", "model_evaluation"}


def test_the_job_failure_codes_are_all_job_errors() -> None:
    for code in ("model_unavailable", "dataset_unreadable", "torch_unavailable", "out_of_memory"):
        assert code in JOB_ERRORS


def test_round_trip_gives_the_numbers_of_the_training_report(
    make_server: Callable[..., Server], trained: TrainedModel
) -> None:
    server = make_server(_kind(trained.dataset.root))
    response = server.client.post("/jobs", json={"kind": "model_evaluation", "params": trained.params()})
    assert response.status_code == 202, response.text
    job_id = response.json()["id"]
    progress: list[float] = []
    stages: list[str] = []

    def done() -> bool:
        job = server.client.get(f"/jobs/{job_id}").json()
        progress.append(job["progress"])
        if job["stage"] and (not stages or stages[-1] != job["stage"]):
            stages.append(job["stage"])
        return bool(job["state"] in ("succeeded", "failed", "cancelled"))

    wait_for(done, timeout=60)
    final = server.final(job_id)
    assert final["state"] == "succeeded", final
    assert final["progress"] == 1.0 and final["stage"] == "testing" and final["error"] is None
    assert progress == sorted(progress)
    assert set(stages) <= set(STAGE_NAMES)
    assert set(final["result"]) == {"engine_version", "duration_seconds", "device", "test"}
    assert final["result"]["test"] == trained.result["test"]


def test_a_hash_mismatch_reaches_the_job_object(make_server: Callable[..., Server], trained: TrainedModel) -> None:
    server = make_server(_kind(trained.dataset.root))
    params = trained.params()
    params["sha256"]["meta"] = "0" * 64
    job = server.client.post("/jobs", json={"kind": "model_evaluation", "params": params}).json()
    final = server.final(job["id"])
    assert final["state"] == "failed" and final["result"] is None
    assert final["error"] == {"code": "model_unavailable", "message": JOB_ERRORS["model_unavailable"]}


def test_an_unreadable_image_reaches_the_job_object(make_server: Callable[..., Server], trained: TrainedModel) -> None:
    server = make_server(_kind(trained.dataset.root))
    params = trained.params()
    params["images"][0]["path"] = f"projects/{trained.dataset.project}/work/{'f' * 32}.png"
    job = server.client.post("/jobs", json={"kind": "model_evaluation", "params": params}).json()
    final = server.final(job["id"])
    assert final["state"] == "failed"
    assert final["error"] == {"code": "dataset_unreadable", "message": JOB_ERRORS["dataset_unreadable"]}


def test_cancel_through_http(make_server: Callable[..., Server], trained: TrainedModel) -> None:
    gate, started = threading.Event(), threading.Event()
    server = make_server(_kind(trained.dataset.root, gate, started))
    job = server.client.post("/jobs", json={"kind": "model_evaluation", "params": trained.params()}).json()
    assert started.wait(30)
    assert server.client.get(f"/jobs/{job['id']}").json()["stage"] == "loading_models"
    assert server.client.delete(f"/jobs/{job['id']}").status_code == 202
    gate.set()
    final = server.final(job["id"])
    assert final["state"] == "cancelled" and final["result"] is None


def _bad_split(params: dict[str, Any]) -> None:
    params["images"][0]["split"] = "train"


def _bad_project(params: dict[str, Any]) -> None:
    params["model_dir"] = f"projects/{'1' * 32}/models/{'a' * 32}"


def _one_label(params: dict[str, Any]) -> None:
    params["images"] = [i for i in params["images"] if i["label"] == "ok"]


def _secret_path(params: dict[str, Any]) -> None:
    params["images"][0]["path"] = SECRET


@pytest.mark.parametrize("mutate", [_bad_split, _bad_project, _one_label, _secret_path])
def test_invalid_parameters_are_refused_before_the_job_exists(
    make_server: Callable[..., Server], trained: TrainedModel, mutate: Callable[[dict[str, Any]], None]
) -> None:
    server = make_server(_kind(trained.dataset.root))
    params = trained.params()
    mutate(params)
    response = server.client.post("/jobs", json={"kind": "model_evaluation", "params": params})
    assert_error(response, 422, "invalid_request")
    assert SECRET not in response.text
    assert server.client.get("/jobs").json() == {"jobs": []}


# ---- the job and an inspection session exclude each other --------------------------------------


def test_the_job_is_refused_while_a_session_exists_and_runs_after_close(
    make_server: Callable[..., Server], trained: TrainedModel
) -> None:
    server = make_server(_kind(trained.dataset.root))
    opened = server.client.post("/inference/sessions", json={"model_dir": trained.model_dir, "sha256": trained.hashes})
    assert opened.status_code == 201, opened.text
    body = {"kind": "model_evaluation", "params": trained.params()}
    assert_error(server.client.post("/jobs", json=body), 409, "gpu_busy")
    assert server.client.delete(f"/inference/sessions/{opened.json()['session_id']}").status_code == 200
    response = server.client.post("/jobs", json=body)
    assert response.status_code == 202, response.text
    assert server.final(response.json()["id"])["state"] == "succeeded"


def test_a_session_is_refused_while_the_job_runs_and_opens_after(
    make_server: Callable[..., Server], trained: TrainedModel
) -> None:
    gate, started = threading.Event(), threading.Event()
    server = make_server(_kind(trained.dataset.root, gate, started))
    job = server.client.post("/jobs", json={"kind": "model_evaluation", "params": trained.params()}).json()
    assert started.wait(30)
    open_body = {"model_dir": trained.model_dir, "sha256": trained.hashes}
    assert_error(server.client.post("/inference/sessions", json=open_body), 409, "gpu_busy")
    gate.set()
    assert server.final(job["id"])["state"] == "succeeded"
    assert server.client.post("/inference/sessions", json=open_body).status_code == 201


def test_two_evaluations_do_not_run_at_the_same_time(make_server: Callable[..., Server], trained: TrainedModel) -> None:
    gate, started = threading.Event(), threading.Event()
    server = make_server(_kind(trained.dataset.root, gate, started))
    body = {"kind": "model_evaluation", "params": trained.params()}
    first = server.client.post("/jobs", json=body).json()
    assert started.wait(30)
    assert_error(server.client.post("/jobs", json=body), 409, "gpu_busy")
    gate.set()
    assert server.final(first["id"])["state"] == "succeeded"
