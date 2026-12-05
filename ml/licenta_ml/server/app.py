"""FastAPI application (docs/api.md, endpoints of step 3)."""

from __future__ import annotations

import logging
import re
import sys
import time
from collections.abc import Mapping
from types import ModuleType
from dataclasses import asdict
from typing import TYPE_CHECKING, Any, Final

from fastapi import FastAPI, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from pydantic import ValidationError
from starlette.background import BackgroundTask
from starlette.concurrency import run_in_threadpool
from starlette.exceptions import HTTPException as StarletteHTTPException
from starlette.requests import ClientDisconnect

from licenta_ml import __version__
from licenta_ml.server import API_VERSION
from licenta_ml.server.config import Settings
from licenta_ml.server.errors import ApiError, error_payload, status_of
from licenta_ml.inference.engine import (
    InferenceEngine,
    InferenceMemoryError,
    InferenceResult,
    LoadTimeoutError,
    ModelUnavailableError,
    SessionInfo,
    SessionNotFoundError,
    TorchUnavailableError,
)
from licenta_ml.server.gpu import GpuReader
from licenta_ml.server.job_kinds import default_job_kinds
from licenta_ml.server.jobs import (
    GpuBusyError,
    JobKind,
    JobManager,
    JobNotFoundError,
    ShuttingDownError,
    UnknownJobKindError,
)
from licenta_ml.server.lifecycle import Lifecycle
from licenta_ml.server.paths import InvalidPathError
from licenta_ml.server.schemas import (
    CloseSessionResponse,
    CreateJobRequest,
    GpuResponse,
    HealthResponse,
    JobListResponse,
    JobResponse,
    OpenSessionRequest,
    PredictionResponse,
    PredictPathRequest,
    SessionResponse,
    ShutdownResponse,
)
from licenta_ml.server.security import SecurityMiddleware

if TYPE_CHECKING:
    from licenta_ml.training.artifacts import ModelLoaders

_LOG = logging.getLogger(__name__)
_JOB_ID = re.compile(r"[0-9a-f]{32}")
_SESSION_ID = re.compile(r"[0-9a-f]{32}")
_JSON_TYPE: Final = "application/json"
_PNG_TYPE: Final = "image/png"
_MAX_PATH_BODY_BYTES: Final = 4096
_MAX_IMAGE_BYTES: Final = 8 * 1024 * 1024
_HTTP_STATUS_CODES = {404: "not_found", 405: "method_not_allowed", 413: "payload_too_large"}


def _error(code: str, headers: Mapping[str, str] | None = None) -> JSONResponse:
    return JSONResponse(error_payload(code), status_code=status_of(code), headers=headers)


def _json(model: Any, status_code: int = 200) -> JSONResponse:
    return JSONResponse(model.model_dump(mode="json"), status_code=status_code)


def create_app(
    settings: Settings,
    *,
    port: int,
    job_kinds: Mapping[str, JobKind] | None = None,
    nvml: ModuleType | Any | None = None,
    inference_loaders: ModelLoaders | None = None,
    inference_device: str | None = None,
) -> FastAPI:
    """Builds the app. ``job_kinds``, ``nvml`` and the inference model loaders and device are
    replaced by tests."""
    started = time.monotonic()
    jobs = JobManager(default_job_kinds(settings) if job_kinds is None else job_kinds)
    lifecycle = Lifecycle(jobs)
    inference = InferenceEngine(
        settings.data_root, jobs, loaders=inference_loaders, device=inference_device
    )
    lifecycle.add_cleanup(inference.close_for_shutdown)
    gpu = GpuReader(nvml)

    app = FastAPI(
        docs_url=None,
        redoc_url=None,
        openapi_url=None,
        swagger_ui_oauth2_redirect_url=None,
        exception_handlers={Exception: _unexpected_error},
    )
    app.state.jobs = jobs
    app.state.lifecycle = lifecycle
    app.state.settings = settings
    app.state.inference = inference

    @app.exception_handler(StarletteHTTPException)
    async def http_error(_: Request, error: StarletteHTTPException) -> JSONResponse:
        code = _HTTP_STATUS_CODES.get(error.status_code)
        if code is None:
            code = "invalid_request" if 400 <= error.status_code < 500 else "internal_error"
        headers = {"Connection": "close"} if code == "payload_too_large" else None
        if code == "method_not_allowed" and error.headers and "Allow" in error.headers:
            headers = {"Allow": error.headers["Allow"]}
        return _error(code, headers)

    @app.exception_handler(RequestValidationError)
    async def validation_error(_: Request, __: RequestValidationError) -> JSONResponse:
        # The default handler echoes the received values; this one never does.
        return _error("invalid_request")

    @app.exception_handler(ApiError)
    async def api_error(_: Request, error: ApiError) -> JSONResponse:
        return _error(error.code)

    @app.exception_handler(InvalidPathError)
    async def invalid_path(_: Request, __: InvalidPathError) -> JSONResponse:
        return _error("invalid_path")

    @app.get("/health")
    async def health() -> JSONResponse:
        return _json(
            HealthResponse(
                api_version=API_VERSION,
                server_version=__version__,
                uptime_seconds=round(time.monotonic() - started, 3),
                torch_loaded="torch" in sys.modules,
                active_job_id=jobs.active_job_id(),
                inference_session_id=inference.session_id,
            )
        )

    @app.get("/gpu")
    def gpu_info() -> JSONResponse:
        # Sync endpoint: FastAPI runs it in the thread pool, off the event loop.
        result: GpuResponse = gpu.read()
        return _json(result)

    @app.post("/shutdown")
    async def shutdown() -> JSONResponse:
        lifecycle.begin_shutdown()
        response = _json(ShutdownResponse(), status_code=202)
        # uvicorn is asked to exit only after the response has been sent.
        response.background = BackgroundTask(lifecycle.stop_server)
        return response

    @app.post("/jobs")
    async def create_job(body: CreateJobRequest) -> JSONResponse:
        if lifecycle.shutting_down:
            raise ApiError("shutting_down")
        try:
            job = jobs.submit(body.kind, body.params)
        except ShuttingDownError:
            raise ApiError("shutting_down") from None
        except UnknownJobKindError:
            raise ApiError("unknown_job_kind") from None
        except ValidationError:
            raise ApiError("invalid_request") from None
        except GpuBusyError:
            raise ApiError("gpu_busy") from None
        return _json(job, status_code=202)

    @app.get("/jobs")
    async def list_jobs() -> JSONResponse:
        return _json(JobListResponse(jobs=jobs.list()))

    @app.get("/jobs/{job_id}")
    async def get_job(job_id: str) -> JSONResponse:
        _check_job_id(job_id)
        try:
            job: JobResponse = jobs.get(job_id)
        except JobNotFoundError:
            raise ApiError("job_not_found") from None
        return _json(job)

    @app.delete("/jobs/{job_id}")
    async def cancel_job(job_id: str) -> JSONResponse:
        _check_job_id(job_id)
        try:
            job, was_active = jobs.cancel(job_id)
        except JobNotFoundError:
            raise ApiError("job_not_found") from None
        return _json(job, status_code=202 if was_active else 200)

    @app.post("/inference/sessions")
    def open_inference_session(body: OpenSessionRequest) -> JSONResponse:
        # Sync endpoint: runs in the thread pool, so a long load never blocks the event loop.
        if lifecycle.shutting_down:
            raise ApiError("shutting_down")
        try:
            info: SessionInfo = inference.open(body.model_dir, body.sha256.model_dump())
        except ShuttingDownError:
            raise ApiError("shutting_down") from None
        except GpuBusyError:
            raise ApiError("gpu_busy") from None
        except ModelUnavailableError:
            raise ApiError("model_unavailable") from None
        except TorchUnavailableError:
            raise ApiError("pytorch_unavailable") from None
        except InferenceMemoryError:
            raise ApiError("out_of_memory") from None
        except LoadTimeoutError:
            raise ApiError("load_timeout") from None
        return _json(
            SessionResponse(
                session_id=info.session_id,
                device=info.device,
                classes=list(info.classes),
                threshold=info.threshold,
                load_ms=info.load_ms,
                warmup_ms=info.warmup_ms,
            ),
            status_code=201,
        )

    @app.post("/inference/sessions/{session_id}/predict")
    async def predict(session_id: str, request: Request) -> JSONResponse:
        _check_session_id(session_id)
        media_type = _media_type(request.headers.get("content-type"))
        if media_type not in (_JSON_TYPE, _PNG_TYPE):
            raise ApiError("unsupported_media_type")
        if not inference.has_session(session_id):
            raise ApiError("session_not_found")
        is_png = media_type == _PNG_TYPE
        body = await _read_body(request, _MAX_IMAGE_BYTES if is_png else _MAX_PATH_BODY_BYTES)
        if body is None:
            raise ApiError("invalid_image" if is_png else "invalid_request")
        try:
            # Reading and decoding the image, the model and the encoding of the mask all run
            # in the thread pool.
            result: InferenceResult = await run_in_threadpool(
                _predict, inference, settings, session_id, body, is_png
            )
        except SessionNotFoundError:
            raise ApiError("session_not_found") from None
        except InferenceMemoryError:
            raise ApiError("out_of_memory") from None
        return _json(PredictionResponse(**asdict(result)))

    @app.delete("/inference/sessions/{session_id}")
    def close_inference_session(session_id: str) -> JSONResponse:
        _check_session_id(session_id)
        try:
            inference.close(session_id)
        except SessionNotFoundError:
            raise ApiError("session_not_found") from None
        return _json(CloseSessionResponse())

    app.add_middleware(
        SecurityMiddleware,
        token=settings.token,
        port=port,
        max_body_bytes=settings.max_body_bytes,
    )
    return app


def _check_job_id(job_id: str) -> None:
    if _JOB_ID.fullmatch(job_id) is None:
        raise ApiError("job_not_found")


def _check_session_id(session_id: str) -> None:
    if _SESSION_ID.fullmatch(session_id) is None:
        raise ApiError("session_not_found")


def _media_type(header: str | None) -> str:
    return (header or "").split(";", 1)[0].strip().lower()


async def _read_body(request: Request, limit: int) -> bytes | None:
    """The request body, or None when it is longer than ``limit`` (the rest is not read)."""
    declared = request.headers.get("content-length")
    if declared is not None and declared.isdigit() and int(declared) > limit:
        return None
    chunks: list[bytes] = []
    total = 0
    try:
        async for chunk in request.stream():
            total += len(chunk)
            if total > limit:
                return None
            chunks.append(chunk)
    except ClientDisconnect:
        return None
    return b"".join(chunks)


def _predict(
    inference: InferenceEngine, settings: Settings, session_id: str, body: bytes, is_png: bool
) -> InferenceResult:
    """Decodes the working copy (from the body, or from the path in it) and predicts."""
    # NumPy and Pillow are not needed to start the server.
    from licenta_ml.inference.images import UnreadableFileError, decode_png, read_work_copy

    try:
        if is_png:
            image = decode_png(body)
        else:
            try:
                request = PredictPathRequest.model_validate_json(body)
            except ValidationError:
                raise ApiError("invalid_request") from None
            image = read_work_copy(settings.data_root, request.path)
    except UnreadableFileError:
        raise ApiError("invalid_image") from None
    return inference.predict(session_id, image)


async def _unexpected_error(request: Request, error: Exception) -> JSONResponse:
    # Details only in the log; never the request body or headers.
    _LOG.error(
        "Unhandled error on %s %s", request.method, request.url.path, exc_info=error
    )
    return _error("internal_error")
