"""Request and response models (docs/api.md)."""

from __future__ import annotations

from typing import Any, Literal

from pydantic import BaseModel, ConfigDict, Field

JobStateName = Literal["queued", "running", "succeeded", "failed", "cancelled"]
GpuUnavailableReason = Literal["nvml_unavailable", "no_device"]


class RequestModel(BaseModel):
    """Base of every request body: unknown fields are rejected."""

    model_config = ConfigDict(extra="forbid", strict=False)


class ResponseModel(BaseModel):
    model_config = ConfigDict(extra="forbid")


class ErrorInfo(ResponseModel):
    code: str
    message: str


class HealthResponse(ResponseModel):
    status: Literal["ok"] = "ok"
    api_version: int
    server_version: str
    uptime_seconds: float
    torch_loaded: bool
    active_job_id: str | None
    inference_session_id: str | None


class GpuResponse(ResponseModel):
    available: bool
    reason: GpuUnavailableReason | None = None
    name: str | None = None
    vram_total_mb: int | None = None
    vram_free_mb: int | None = None
    vram_used_mb: int | None = None
    driver_version: str | None = None
    cuda_driver_version: str | None = None
    temperature_c: int | None = None
    utilization_percent: int | None = None


class ShutdownResponse(ResponseModel):
    status: Literal["shutting_down"] = "shutting_down"


class CreateJobRequest(RequestModel):
    kind: str = Field(min_length=1, max_length=64)
    params: dict[str, Any] | None = None


class JobResponse(ResponseModel):
    id: str
    kind: str
    state: JobStateName
    progress: float
    stage: str | None
    created_at: str
    started_at: str | None
    finished_at: str | None
    result: dict[str, Any] | None
    error: ErrorInfo | None


class JobListResponse(ResponseModel):
    jobs: list[JobResponse]


class Sha256Files(RequestModel):
    """The SHA-256 of the four files of a model, as kept by the application."""

    patchcore: str = Field(pattern=r"^[0-9a-f]{64}$")
    segformer: str = Field(pattern=r"^[0-9a-f]{64}$")
    unetpp: str = Field(pattern=r"^[0-9a-f]{64}$")
    meta: str = Field(pattern=r"^[0-9a-f]{64}$")


class OpenSessionRequest(RequestModel):
    model_dir: str = Field(pattern=r"^projects/[0-9a-f]{32}/models/[0-9a-f]{32}$")
    sha256: Sha256Files


class PredictPathRequest(RequestModel):
    path: str = Field(min_length=1, max_length=1024)


class SessionResponse(ResponseModel):
    session_id: str
    device: str
    classes: list[int]
    threshold: float
    load_ms: int
    warmup_ms: int


class PredictionResponse(ResponseModel):
    is_defect: bool
    defect_probability: float
    threshold: float
    defect_type: int | None
    scores: dict[str, float]
    defect_pixels: int
    mask_png: str | None
    inference_ms: int


class CloseSessionResponse(ResponseModel):
    closed: bool = True
