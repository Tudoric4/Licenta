"""The ``model_evaluation`` job: a kept model measured on the fixed test set again
(docs/feedback.md, "Serverul ML: jobul model_evaluation").

Stages: ``loading_models`` (5% of the progress), ``testing`` (95%). The model is loaded with
``load_bundle`` (SHA-256 of the four files compared before anything is parsed) and measured by
``training.pipeline.measure_test``: the very code of the ``testing`` stage of the training job,
so the same model on the same images gives the same numbers.

Nothing is written to disk. Cancellation is checked at every image read and every prediction
batch. The model leaves the device on every exit path, as in training.
"""

from __future__ import annotations

import gc
import logging
import sys
import time
from collections.abc import Callable
from pathlib import Path
from typing import Any, Final

from licenta_ml import __version__
from licenta_ml.dataset_quality.types import ProgressSink
from licenta_ml.retraining.params import EvaluationRequest, ModelEvaluationParams
from licenta_ml.server.jobs import JobCancelledError, JobFailedError
from licenta_ml.training.artifacts import Bundle, BundleError, ModelLoaders, default_loaders, load_bundle
from licenta_ml.training.data import DataAudit, DatasetUnreadableError, ImageStore
from licenta_ml.training.pipeline import is_out_of_memory, measure_test

_LOG = logging.getLogger(__name__)

STAGES: Final[tuple[tuple[str, float], ...]] = (("loading_models", 0.05), ("testing", 0.95))
STAGE_NAMES: Final = tuple(name for name, _ in STAGES)
_LOADING_END: Final = 0.05


class EvaluationInternalError(Exception):
    """An unexpected failure, already logged with its details; the job reports internal_error."""

    def __init__(self) -> None:
        super().__init__("model evaluation failed")


def run_model_evaluation(
    root: Path,
    params: ModelEvaluationParams,
    context: ProgressSink,
    *,
    loaders: ModelLoaders | Callable[[], ModelLoaders] | None = None,
    device: str | None = None,
    audit: DataAudit | None = None,
) -> dict[str, Any]:
    """Runs the job and returns its result. Raises JobFailedError with a contract code,
    JobCancelledError or EvaluationInternalError. Whatever happens, the model leaves the
    device before this returns or raises."""
    job = _EvaluationJob(root, params.to_request(), context, loaders, device, audit)
    code: str | None = None
    cancelled = False
    result: dict[str, Any] | None = None
    try:
        result = job.run()
    except JobFailedError as failure:
        code = failure.code
    except JobCancelledError:
        cancelled = True
    except DatasetUnreadableError:
        code = "dataset_unreadable"
    except Exception as error:  # noqa: BLE001 (classified, logged, then reported generically)
        code = "out_of_memory" if is_out_of_memory(job.torch, error) else None
        if code is None:
            _LOG.exception("Model evaluation failed")
    except BaseException:
        # KeyboardInterrupt, SystemExit: release what can be released, then let it through.
        job.cleanup()
        raise
    # Outside the handlers: the exception and the frames holding tensors are gone now.
    job.cleanup()
    if cancelled:
        raise JobCancelledError()
    if code is not None:
        raise JobFailedError(code)
    if result is None:
        raise EvaluationInternalError()
    return result


class _EvaluationJob:
    def __init__(
        self,
        root: Path,
        request: EvaluationRequest,
        context: ProgressSink,
        loaders: ModelLoaders | Callable[[], ModelLoaders] | None,
        device: str | None,
        audit: DataAudit | None,
    ) -> None:
        self.started = time.monotonic()
        self.root = root
        self.request = request
        self.context = context
        self._loaders_source = loaders
        self._requested_device = device
        self.device = "cpu"
        self.active = request.active_classes
        self.store = ImageStore(
            root,
            request.images,
            self.active,
            audit=audit,
            check_cancelled=context.raise_if_cancelled,
        )
        self.torch: Any = None
        self.bundle: Bundle | None = None

    def run(self) -> dict[str, Any]:
        self.context.raise_if_cancelled()
        self.context.report(0.0, "loading_models")
        self._load()
        self.context.report(_LOADING_END)

        self.context.raise_if_cancelled()
        self.context.report(_LOADING_END, "testing")
        assert self.bundle is not None  # noqa: S101 (set by _load)

        def progress(fraction: float) -> None:
            self.context.report(_LOADING_END + (1.0 - _LOADING_END) * min(1.0, max(0.0, fraction)))

        test = measure_test(
            self.bundle, self.store, self.request.images, self.active, self.context.raise_if_cancelled, progress
        )
        self.context.raise_if_cancelled()
        _LOG.info("Model evaluation done: %d test images, accuracy %.4f", test["images"], test["accuracy"]["value"])
        return {
            "engine_version": __version__,
            "duration_seconds": round(time.monotonic() - self.started, 3),
            "device": self.device,
            "test": test,
        }

    def _load(self) -> None:
        """Imports PyTorch and loads the verified model. A model that cannot be used is
        ``model_unavailable``; PyTorch missing is ``torch_unavailable``."""
        from licenta_ml.models.backbone import choose_device, import_torch  # noqa: PLC0415

        try:
            self.torch = import_torch()
            source = self._loaders_source
            loaders = default_loaders() if source is None else source if isinstance(source, ModelLoaders) else source()
        except ImportError:
            raise JobFailedError("torch_unavailable") from None
        self.device = choose_device(self.torch, self._requested_device)
        try:
            self.bundle = load_bundle(self.root, self.request.model_dir, self.request.sha256, self.device, loaders=loaders)
        except BundleError as error:
            # Bundle.build wraps a RuntimeError, and CUDA's out-of-memory is one.
            if error.__cause__ is not None and is_out_of_memory(self.torch, error.__cause__):
                raise JobFailedError("out_of_memory") from None
            raise JobFailedError("model_unavailable") from None
        if tuple(self.bundle.active_classes) != self.active:
            # The defect types sent do not describe this model: the numbers would be meaningless.
            _LOG.warning("The active defect types do not match the model")
            raise JobFailedError("model_unavailable")

    def cleanup(self) -> None:
        """The model leaves the device; the image cache is dropped."""
        try:
            if self.bundle is not None:
                self.bundle.close()
        except Exception:  # noqa: BLE001 (cleanup must go on)
            _LOG.warning("Could not release the model", exc_info=True)
        self.bundle = None
        self.store.release()
        gc.collect()
        torch = self.torch if self.torch is not None else sys.modules.get("torch")
        if torch is not None:
            from licenta_ml.models.backbone import release_cuda_cache  # noqa: PLC0415

            release_cuda_cache(torch)
