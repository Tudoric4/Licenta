"""Long-running jobs on a single worker thread (docs/api.md, "Joburi")."""

from __future__ import annotations

import logging
import math
import threading
import uuid
from collections import OrderedDict
from collections.abc import Callable, Mapping
from dataclasses import dataclass, field
from datetime import UTC, datetime
from typing import Any, Final

from pydantic import BaseModel

from licenta_ml.server.errors import ERRORS, JOB_ERRORS
from licenta_ml.server.schemas import ErrorInfo, JobResponse, JobStateName

_LOG = logging.getLogger(__name__)

DEFAULT_RETENTION: Final = 20
_ACTIVE_STATES: Final = frozenset({"queued", "running"})


class GpuBusyError(Exception):
    """Another job is queued or running, or an inspection session holds the device."""


class ShuttingDownError(Exception):
    """The manager no longer accepts jobs."""


class UnknownJobKindError(Exception):
    pass


class JobNotFoundError(Exception):
    pass


class JobCancelledError(Exception):
    """Raised inside a job by ``JobContext.raise_if_cancelled``."""


class JobFailedError(Exception):
    """Raised inside a job to end it as ``failed`` with a stable code of ``JOB_ERRORS``.

    The code is the only thing the client sees; the message is the generic one of the code.
    """

    def __init__(self, code: str) -> None:
        if code not in JOB_ERRORS:
            raise ValueError("unknown job error code")
        super().__init__(code)
        self.code = code


RunFunction = Callable[[Any, "JobContext"], Mapping[str, Any]]


@dataclass(frozen=True, slots=True)
class JobKind:
    """A job type: its parameter model (``extra="forbid"``) and the function that runs it."""

    params_model: type[BaseModel]
    run: RunFunction


def utc_timestamp(moment: datetime) -> str:
    moment = moment.astimezone(UTC)
    return moment.strftime("%Y-%m-%dT%H:%M:%S.") + f"{moment.microsecond // 1000:03d}Z"


def _now() -> str:
    return utc_timestamp(datetime.now(UTC))


@dataclass(slots=True)
class _Job:
    id: str
    kind: str
    params: BaseModel
    created_at: str
    state: JobStateName = "queued"
    progress: float = 0.0
    stage: str | None = None
    started_at: str | None = None
    finished_at: str | None = None
    result: dict[str, Any] | None = None
    error: ErrorInfo | None = None
    cancel_event: threading.Event = field(default_factory=threading.Event)

    def snapshot(self) -> JobResponse:
        return JobResponse(
            id=self.id,
            kind=self.kind,
            state=self.state,
            progress=self.progress,
            stage=self.stage,
            created_at=self.created_at,
            started_at=self.started_at,
            finished_at=self.finished_at,
            result=dict(self.result) if self.result is not None else None,
            error=self.error,
        )


class JobContext:
    """What a running job sees: progress reporting and cooperative cancellation."""

    def __init__(self, job: _Job, lock: threading.Lock) -> None:
        self._job = job
        self._lock = lock

    @property
    def cancel_requested(self) -> bool:
        return self._job.cancel_event.is_set()

    def raise_if_cancelled(self) -> None:
        if self._job.cancel_event.is_set():
            raise JobCancelledError()

    def report(self, progress: float, stage: str | None = None) -> None:
        """Progress is clamped to [0, 1] and never decreases; NaN is ignored."""
        with self._lock:
            if self._job.state != "running":
                return
            if not math.isnan(progress):
                clamped = min(1.0, max(0.0, float(progress)))
                self._job.progress = max(self._job.progress, clamped)
            if stage is not None:
                self._job.stage = stage


class JobManager:
    """At most one active (queued or running) job; the last ``retention`` finished jobs kept."""

    def __init__(self, kinds: Mapping[str, JobKind], *, retention: int = DEFAULT_RETENTION) -> None:
        self._kinds = dict(kinds)
        self._retention = retention
        self._lock = threading.Lock()
        self._wakeup = threading.Condition(self._lock)
        self._jobs: OrderedDict[str, _Job] = OrderedDict()
        self._active: _Job | None = None
        self._pending: _Job | None = None
        self._exclusive = False
        self._accepting = True
        self._stopping = False
        self._worker: threading.Thread | None = None

    # ---- API used by the endpoints -------------------------------------------------------

    def submit(self, kind: str, raw_params: Mapping[str, Any] | None) -> JobResponse:
        """Validates and queues a job. Raises pydantic.ValidationError for invalid params."""
        if not self._accepting:
            raise ShuttingDownError()
        job_kind = self._kinds.get(kind)
        if job_kind is None:
            raise UnknownJobKindError()
        params = job_kind.params_model.model_validate(dict(raw_params or {}))

        with self._lock:
            if not self._accepting:
                raise ShuttingDownError()
            if self._active is not None or self._exclusive:
                raise GpuBusyError()
            job = _Job(id=uuid.uuid4().hex, kind=kind, params=params, created_at=_now())
            self._jobs[job.id] = job
            self._active = job
            self._pending = job
            self._ensure_worker()
            self._wakeup.notify_all()
            return job.snapshot()

    def reserve_exclusive(self) -> None:
        """Takes the device for an inspection session. Raises GpuBusyError while a job is queued
        or running (or the device is already reserved), ShuttingDownError once shutdown began.

        Checked and taken under the same lock as ``submit``, so no job can start in between."""
        with self._lock:
            if not self._accepting:
                raise ShuttingDownError()
            if self._active is not None or self._exclusive:
                raise GpuBusyError()
            self._exclusive = True

    def release_exclusive(self) -> None:
        with self._lock:
            self._exclusive = False

    def get(self, job_id: str) -> JobResponse:
        with self._lock:
            job = self._jobs.get(job_id)
            if job is None:
                raise JobNotFoundError()
            return job.snapshot()

    def list(self) -> list[JobResponse]:
        with self._lock:
            return [job.snapshot() for job in reversed(self._jobs.values())]

    def cancel(self, job_id: str) -> tuple[JobResponse, bool]:
        """Requests cancellation. Returns the job and whether it was still active."""
        with self._lock:
            job = self._jobs.get(job_id)
            if job is None:
                raise JobNotFoundError()
            if job.state not in _ACTIVE_STATES:
                return job.snapshot(), False
            job.cancel_event.set()
            if job.state == "queued":
                # The worker has not picked it up yet: it never starts.
                self._finish_locked(job, "cancelled")
            return job.snapshot(), True

    def active_job_id(self) -> str | None:
        with self._lock:
            return self._active.id if self._active is not None else None

    @property
    def accepting(self) -> bool:
        return self._accepting

    # ---- shutdown ------------------------------------------------------------------------

    def begin_shutdown(self) -> None:
        """Stops accepting jobs and asks the active one to cancel. Safe from any thread."""
        with self._lock:
            self._accepting = False
            active = self._active
            if active is not None:
                active.cancel_event.set()
                if active.state == "queued":
                    self._finish_locked(active, "cancelled")

    def shutdown(self, timeout: float) -> bool:
        """Cancels the active job and joins the worker. Returns False if it did not stop."""
        self.begin_shutdown()
        with self._lock:
            self._stopping = True
            self._wakeup.notify_all()
            worker = self._worker
        if worker is None:
            return True
        worker.join(timeout)
        return not worker.is_alive()

    # ---- worker --------------------------------------------------------------------------

    def _ensure_worker(self) -> None:
        if self._worker is None:
            # Daemon: a job stuck in native code must not keep the process alive after shutdown.
            self._worker = threading.Thread(target=self._work, name="job-worker", daemon=True)
            self._worker.start()

    def _work(self) -> None:
        while True:
            with self._lock:
                while self._pending is None and not self._stopping:
                    self._wakeup.wait()
                if self._pending is None:
                    return
                job = self._pending
                self._pending = None
                if job.state != "queued":
                    continue
                job.state = "running"
                job.started_at = _now()
            self._run(job)

    def _run(self, job: _Job) -> None:
        kind = self._kinds[job.kind]
        context = JobContext(job, self._lock)
        try:
            context.raise_if_cancelled()
            result = dict(kind.run(job.params, context))
        except JobCancelledError:
            with self._lock:
                self._finish_locked(job, "cancelled")
            return
        except JobFailedError as failure:
            _LOG.warning("Job %s (%s) failed: %s", job.id, job.kind, failure.code)
            with self._lock:
                self._finish_locked(
                    job,
                    "failed",
                    error=ErrorInfo(code=failure.code, message=JOB_ERRORS[failure.code]),
                )
            return
        except Exception:
            _LOG.exception("Job %s (%s) failed", job.id, job.kind)
            with self._lock:
                self._finish_locked(
                    job,
                    "failed",
                    error=ErrorInfo(code="internal_error", message=ERRORS["internal_error"][1]),
                )
            return
        with self._lock:
            if job.cancel_event.is_set():
                # A DELETE arrived while the job was finishing: the contract promises "cancelled".
                self._finish_locked(job, "cancelled")
            else:
                job.progress = 1.0
                self._finish_locked(job, "succeeded", result=result)

    def _finish_locked(
        self,
        job: _Job,
        state: JobStateName,
        *,
        result: dict[str, Any] | None = None,
        error: ErrorInfo | None = None,
    ) -> None:
        job.state = state
        job.finished_at = _now()
        job.result = result
        job.error = error
        if self._active is job:
            self._active = None
        if self._pending is job:
            self._pending = None
        self._prune_locked()

    def _prune_locked(self) -> None:
        finished = [job_id for job_id, job in self._jobs.items() if job.state not in _ACTIVE_STATES]
        for job_id in finished[: max(0, len(finished) - self._retention)]:
            del self._jobs[job_id]
