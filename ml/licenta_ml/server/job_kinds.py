"""Job kinds available in production (docs/api.md, "Tipul environment_check",
"Tipul dataset_evaluation", "Tipul training", "Tipul model_evaluation")."""

from __future__ import annotations

import importlib
import logging
import warnings
from collections.abc import Mapping
from pathlib import Path
from typing import Any

from licenta_ml.dataset_quality.params import DatasetEvaluationParams
from licenta_ml.retraining.params import ModelEvaluationParams
from licenta_ml.server.config import Settings
from licenta_ml.server.jobs import JobContext, JobKind, RunFunction
from licenta_ml.server.schemas import RequestModel
from licenta_ml.training.params import TrainingParams

_LOG = logging.getLogger(__name__)

STAGE_LOADING_TORCH = "loading_torch"
STAGE_CHECKING_CUDA = "checking_cuda"
STAGE_TESTING_GPU = "testing_gpu"


class EnvironmentCheckParams(RequestModel):
    """No parameters; unknown fields are rejected."""


def run_environment_check(params: EnvironmentCheckParams, context: JobContext) -> Mapping[str, Any]:
    result: dict[str, Any] = {
        "torch_installed": False,
        "torch_version": None,
        "cuda_available": None,
        "cuda_version": None,
        "device_name": None,
        "gpu_test_passed": False,
    }

    context.report(0.0, STAGE_LOADING_TORCH)
    try:
        # First moment the process loads PyTorch; never at start-up, /health or /gpu.
        with warnings.catch_warnings():
            # NumPy is optional for PyTorch and not needed by this check.
            warnings.filterwarnings("ignore", message="Failed to initialize NumPy")
            torch = importlib.import_module("torch")
    except ImportError:
        _LOG.info("PyTorch is not installed")
        return result
    result["torch_installed"] = True
    result["torch_version"] = str(torch.__version__)
    context.raise_if_cancelled()

    context.report(1 / 3, STAGE_CHECKING_CUDA)
    cuda_available = bool(torch.cuda.is_available())
    result["cuda_available"] = cuda_available
    cuda_build = getattr(torch.version, "cuda", None)
    result["cuda_version"] = str(cuda_build) if cuda_build is not None else None
    if not cuda_available:
        return result
    result["device_name"] = str(torch.cuda.get_device_name(0))
    context.raise_if_cancelled()

    context.report(2 / 3, STAGE_TESTING_GPU)
    result["gpu_test_passed"] = _gpu_test(torch)
    context.raise_if_cancelled()
    return result


def _gpu_test(torch: Any) -> bool:
    """A tiny matrix product on cuda:0 compared with the CPU result (exact for small integers)."""
    cpu = torch.tensor([[1.0, 2.0, 3.0], [4.0, 5.0, 6.0], [7.0, 8.0, 9.0]], dtype=torch.float32)
    expected = cpu @ cpu
    device_tensor = None
    device_product = None
    try:
        device_tensor = cpu.to("cuda:0")
        device_product = device_tensor @ device_tensor
        torch.cuda.synchronize()
        return bool(torch.equal(device_product.cpu(), expected))
    except Exception:
        # A broken CUDA installation is a result of the check, not an unexpected job failure.
        _LOG.warning("GPU test failed", exc_info=True)
        return False
    finally:
        del device_tensor, device_product
        try:
            torch.cuda.empty_cache()
        except Exception:
            _LOG.warning("Could not release the CUDA cache", exc_info=True)


def dataset_evaluation_runner(data_root: Path) -> RunFunction:
    """The ``dataset_evaluation`` job, reading below ``data_root``."""

    def run(params: DatasetEvaluationParams, context: JobContext) -> Mapping[str, Any]:
        # Imported on the first job: NumPy and Pillow are not needed to start the server.
        from licenta_ml.dataset_quality.evaluate import evaluate_dataset

        return evaluate_dataset(data_root, params, context)

    return run


def training_runner(data_root: Path) -> RunFunction:
    """The ``training`` job, reading the dataset and writing the model below ``data_root``."""

    def run(params: TrainingParams, context: JobContext) -> Mapping[str, Any]:
        # Imported on the first job: NumPy and PyTorch are not needed to start the server.
        from licenta_ml.training.pipeline import run_training

        return run_training(data_root, params, context)

    return run


def model_evaluation_runner(data_root: Path) -> RunFunction:
    """The ``model_evaluation`` job, reading the model and the images below ``data_root``."""

    def run(params: ModelEvaluationParams, context: JobContext) -> Mapping[str, Any]:
        # Imported on the first job: NumPy and PyTorch are not needed to start the server.
        from licenta_ml.retraining.evaluate import run_model_evaluation

        return run_model_evaluation(data_root, params, context)

    return run


def default_job_kinds(settings: Settings) -> dict[str, JobKind]:
    return {
        "environment_check": JobKind(EnvironmentCheckParams, run_environment_check),
        "dataset_evaluation": JobKind(
            DatasetEvaluationParams, dataset_evaluation_runner(settings.data_root)
        ),
        "training": JobKind(TrainingParams, training_runner(settings.data_root)),
        "model_evaluation": JobKind(
            ModelEvaluationParams, model_evaluation_runner(settings.data_root)
        ),
    }
