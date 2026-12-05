"""The inspection session: at most one loaded model, shared by every request.

Locking (docs/api.md, "Inferența (Pasul 7)"):

* ``JobManager`` is the only place that knows whether a job is active. The session takes the
  device through ``reserve_exclusive`` (checked and taken under the job manager's own lock) and
  gives it back through ``release_exclusive``; ``submit`` refuses while it is taken. There is
  no window in which both exist.
* One session lock serializes ``open``, ``predict`` and ``close``: the loaded model is used by
  one request at a time, a close waits for the running prediction, and a new session replaces
  the old one only after the old one left the device.

PyTorch and the model modules are imported on the first ``open``, never at server start.
"""

from __future__ import annotations

import base64
import io
import logging
import math
import threading
import time
import uuid
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path
from typing import TYPE_CHECKING, Any, Final

from licenta_ml.server.jobs import GpuBusyError, JobManager, ShuttingDownError

if TYPE_CHECKING:
    import numpy as np
    import numpy.typing as npt

    from licenta_ml.training.artifacts import Bundle, ModelLoaders

_LOG = logging.getLogger(__name__)

__all__ = [
    "GpuBusyError",
    "InferenceEngine",
    "InferenceMemoryError",
    "InferenceResult",
    "LOAD_DEADLINE_SECONDS",
    "LoadTimeoutError",
    "ModelUnavailableError",
    "SessionInfo",
    "SessionNotFoundError",
    "ShuttingDownError",
    "TorchUnavailableError",
]

_WORK_SIZE: Final = 512
# The application waits at most 180 s for ``open``; past this deadline the answer would arrive
# when nobody is listening, so the session is closed instead of kept.
LOAD_DEADLINE_SECONDS: Final = 150.0


class SessionNotFoundError(Exception):
    """Unknown identifier: the session was closed, replaced, or the server restarted."""


class ModelUnavailableError(Exception):
    """The model folder cannot be used (missing file, wrong hash, invalid content)."""


class TorchUnavailableError(Exception):
    """PyTorch is not installed or cannot be loaded."""


class InferenceMemoryError(Exception):
    """The card or the computer ran out of memory."""


class LoadTimeoutError(Exception):
    """Loading and warming up ended after the deadline; the session was not kept."""


@dataclass(frozen=True, slots=True)
class SessionInfo:
    session_id: str
    device: str
    classes: tuple[int, ...]
    threshold: float
    load_ms: int
    warmup_ms: int


@dataclass(frozen=True, slots=True)
class InferenceResult:
    is_defect: bool
    defect_probability: float
    threshold: float
    defect_type: int | None
    scores: dict[str, float]
    defect_pixels: int
    mask_png: str | None
    inference_ms: int


@dataclass(slots=True)
class _Session:
    session_id: str
    bundle: Bundle


def _elapsed_ms(start: float) -> int:
    return max(0, round((time.perf_counter() - start) * 1000))


class InferenceEngine:
    def __init__(
        self,
        root: Path,
        jobs: JobManager,
        *,
        loaders: ModelLoaders | None = None,
        device: str | None = None,
        load_deadline: float | None = None,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        """``loaders``, ``device``, ``load_deadline`` and ``clock`` are replaced by tests (fake
        models on the CPU, a small deadline, a fake clock)."""
        self._root = root
        self._jobs = jobs
        self._loaders = loaders
        self._device = device
        self._load_deadline = LOAD_DEADLINE_SECONDS if load_deadline is None else load_deadline
        self._clock = clock
        self._ops = threading.Lock()  # the session lock
        self._session: _Session | None = None
        self._session_id: str | None = None  # readable without the lock (/health)
        self._reserved = False
        self._closed = False

    @property
    def session_id(self) -> str | None:
        return self._session_id

    # ---- open / close --------------------------------------------------------------------

    def open(self, model_dir: str, sha256: dict[str, str]) -> SessionInfo:
        """Loads the model and warms it up. Raises GpuBusyError, ShuttingDownError,
        ModelUnavailableError, TorchUnavailableError, InferenceMemoryError or LoadTimeoutError."""
        entered = self._clock()
        with self._ops:
            if self._closed or not self._jobs.accepting:
                raise ShuttingDownError()
            # The previous session leaves the device first, and stays closed if this fails.
            self._drop_session()
            if not self._reserved:
                self._jobs.reserve_exclusive()
                self._reserved = True
            try:
                session, info = self._load(model_dir, sha256)
                if self._clock() - entered > self._load_deadline:
                    # The client gave up waiting (it does at 180 s): nobody knows this session,
                    # so it must not keep the model or the device reservation.
                    self._close_bundle(session.bundle)
                    raise LoadTimeoutError()
            except BaseException:
                self._release()
                raise
            self._session = session
            self._session_id = session.session_id
            return info

    def close(self, session_id: str) -> None:
        with self._ops:
            if self._session is None or self._session.session_id != session_id:
                raise SessionNotFoundError()
            self._drop_session()
            self._release()

    def close_for_shutdown(self) -> None:
        """Closes the session (after the running prediction) and refuses new ones. Idempotent."""
        with self._ops:
            self._closed = True
            self._drop_session()
            self._release()

    def has_session(self, session_id: str) -> bool:
        return self._session_id == session_id

    # ---- predict -------------------------------------------------------------------------

    def predict(self, session_id: str, image: npt.NDArray[np.uint8]) -> InferenceResult:
        """One prediction for a decoded working copy (512, 512, 3). Raises
        SessionNotFoundError or InferenceMemoryError."""
        with self._ops:
            session = self._session
            if session is None or session.session_id != session_id:
                raise SessionNotFoundError()
            started = time.perf_counter()
            try:
                prediction = session.bundle.predict([image])[0]
            except Exception as error:
                if _is_memory_error(error):
                    _LOG.warning("Out of memory during an inspection prediction")
                    raise InferenceMemoryError() from None
                raise
            inference_ms = _elapsed_ms(started)
            bundle = session.bundle
        return _result(prediction, bundle.threshold, inference_ms)

    # ---- internals -----------------------------------------------------------------------

    def _load(self, model_dir: str, sha256: dict[str, str]) -> tuple[_Session, SessionInfo]:
        import numpy as np  # noqa: PLC0415

        from licenta_ml.models.backbone import choose_device, import_torch  # noqa: PLC0415
        from licenta_ml.training.artifacts import BundleError, default_loaders, load_bundle  # noqa: PLC0415

        started = time.perf_counter()
        try:
            torch = import_torch()
            loaders = self._loaders if self._loaders is not None else default_loaders()
        except ImportError:
            raise TorchUnavailableError() from None
        device = choose_device(torch, self._device)
        bundle: Bundle | None = None
        try:
            try:
                bundle = load_bundle(self._root, model_dir, sha256, device, loaders=loaders)
            except BundleError as error:
                # Bundle.build wraps a RuntimeError, and CUDA's out-of-memory is one.
                if error.__cause__ is not None and _is_memory_error(error.__cause__):
                    raise InferenceMemoryError() from None
                raise ModelUnavailableError() from None
            except Exception as error:
                if _is_memory_error(error):
                    raise InferenceMemoryError() from None
                raise
            load_ms = _elapsed_ms(started)
            warm_started = time.perf_counter()
            try:
                bundle.predict([np.zeros((_WORK_SIZE, _WORK_SIZE, 3), dtype=np.uint8)])
            except Exception as error:
                if _is_memory_error(error):
                    raise InferenceMemoryError() from None
                raise
            warmup_ms = _elapsed_ms(warm_started)
        except BaseException:
            if bundle is not None:
                self._close_bundle(bundle)
            raise
        session = _Session(uuid.uuid4().hex, bundle)
        info = SessionInfo(
            session_id=session.session_id,
            device=device,
            classes=tuple(int(c) for c in bundle.active_classes),
            threshold=float(bundle.threshold),
            load_ms=load_ms,
            warmup_ms=warmup_ms,
        )
        return session, info

    def _drop_session(self) -> None:
        session, self._session, self._session_id = self._session, None, None
        if session is not None:
            self._close_bundle(session.bundle)

    @staticmethod
    def _close_bundle(bundle: Bundle) -> None:
        try:
            bundle.close()
        except Exception:
            _LOG.warning("Could not close an inspection session cleanly", exc_info=True)

    def _release(self) -> None:
        if self._reserved:
            self._reserved = False
            self._jobs.release_exclusive()


def _is_memory_error(error: BaseException) -> bool:
    import sys  # noqa: PLC0415

    from licenta_ml.training.pipeline import is_out_of_memory  # noqa: PLC0415

    return is_out_of_memory(sys.modules.get("torch"), error)


def _result(prediction: Any, threshold: float, inference_ms: int) -> InferenceResult:
    import numpy as np  # noqa: PLC0415
    from PIL import Image  # noqa: PLC0415

    probability = float(prediction.defect_probability)
    scores = {str(name): float(value) for name, value in prediction.scores.items()}
    if not math.isfinite(probability) or not all(math.isfinite(v) for v in scores.values()):
        raise ValueError("non-finite prediction")
    class_map = np.ascontiguousarray(prediction.class_map, dtype=np.uint8)
    defect_pixels = int(np.count_nonzero(class_map))
    mask: str | None = None
    if defect_pixels:
        buffer = io.BytesIO()
        Image.fromarray(class_map, mode="L").save(buffer, format="PNG", compress_level=3)
        mask = base64.b64encode(buffer.getvalue()).decode("ascii")
    return InferenceResult(
        is_defect=bool(prediction.is_defect),
        defect_probability=probability,
        threshold=float(threshold),
        defect_type=None if prediction.defect_type is None else int(prediction.defect_type),
        scores=scores,
        defect_pixels=defect_pixels,
        mask_png=mask,
        inference_ms=inference_ms,
    )
