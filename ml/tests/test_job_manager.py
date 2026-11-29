"""JobManager and JobContext without HTTP."""

from __future__ import annotations

import threading
from collections.abc import Mapping
from typing import Any

import pytest
from pydantic import ValidationError

from conftest import JobControls, NoParams, fake_job_kinds, wait_for
from licenta_ml.server.jobs import (
    GpuBusyError,
    JobContext,
    JobKind,
    JobManager,
    JobNotFoundError,
    ShuttingDownError,
    UnknownJobKindError,
)


def _final(manager: JobManager, job_id: str) -> Any:
    wait_for(lambda: manager.get(job_id).state in ("succeeded", "failed", "cancelled"))
    return manager.get(job_id)


def test_progress_is_clamped_and_monotonic() -> None:
    seen: list[float] = []
    gate = threading.Event()
    submitted = threading.Event()

    def run(params: NoParams, context: JobContext) -> Mapping[str, Any]:
        submitted.wait(5)
        for value in (0.5, 0.2, 1.7, float("nan"), -3.0):
            context.report(value)
            seen.append(manager.get(job.id).progress)
        gate.wait(5)
        return {}

    manager = JobManager({"k": JobKind(NoParams, run)})
    job = manager.submit("k", None)
    submitted.set()
    wait_for(lambda: len(seen) == 5)
    assert seen == [0.5, 0.5, 1.0, 1.0, 1.0]
    gate.set()
    assert _final(manager, job.id).state == "succeeded"
    assert manager.shutdown(2)


def test_errors() -> None:
    controls = JobControls()
    manager = JobManager(fake_job_kinds(controls))
    with pytest.raises(UnknownJobKindError):
        manager.submit("nope", None)
    with pytest.raises(ValidationError):
        manager.submit("instant", {"value": "x"})
    with pytest.raises(JobNotFoundError):
        manager.get("0" * 32)
    job = manager.submit("controlled", {})
    with pytest.raises(GpuBusyError):
        manager.submit("instant", None)
    controls.release.set()
    _final(manager, job.id)
    assert manager.shutdown(2)
    with pytest.raises(ShuttingDownError):
        manager.submit("instant", None)


def test_shutdown_cancels_and_joins() -> None:
    controls = JobControls()
    manager = JobManager(fake_job_kinds(controls))
    job = manager.submit("controlled", None)
    assert controls.started.wait(5)
    assert manager.shutdown(5)
    assert manager.get(job.id).state == "cancelled"


def test_shutdown_reports_a_stuck_job() -> None:
    release = threading.Event()

    def stuck(params: NoParams, context: JobContext) -> Mapping[str, Any]:
        release.wait(10)  # ignores cancellation
        return {}

    manager = JobManager({"stuck": JobKind(NoParams, stuck)})
    manager.submit("stuck", None)
    wait_for(lambda: manager.list()[0].state == "running")
    assert manager.shutdown(0.2) is False
    release.set()


def test_cancel_reported_after_late_completion_is_cancelled() -> None:
    entered = threading.Event()
    proceed = threading.Event()

    def ignores_cancel(params: NoParams, context: JobContext) -> Mapping[str, Any]:
        entered.set()
        proceed.wait(5)
        return {"ignored": True}

    manager = JobManager({"k": JobKind(NoParams, ignores_cancel)})
    job = manager.submit("k", None)
    assert entered.wait(5)
    snapshot, was_active = manager.cancel(job.id)
    assert was_active and snapshot.state == "running"
    proceed.set()
    final = _final(manager, job.id)
    assert final.state == "cancelled" and final.result is None
    assert manager.shutdown(2)


def test_snapshots_are_copies() -> None:
    controls = JobControls()
    manager = JobManager(fake_job_kinds(controls))
    job = manager.submit("instant", {"value": 3})
    final = _final(manager, job.id)
    assert final.result is not None
    final.result["value"] = 99
    assert manager.get(job.id).result == {"value": 3}
    assert manager.shutdown(2)
