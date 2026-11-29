"""GPU information through NVML (docs/api.md, ``GET /gpu``).

NVML is a monitoring library: it creates no CUDA context. It is initialised and shut down on
every call so that the process never keeps the GPU awake. PyTorch is never imported here.
"""

from __future__ import annotations

import importlib
import logging
import threading
from collections.abc import Callable
from types import ModuleType
from typing import Any, TypeVar

from licenta_ml.server.schemas import GpuResponse

_LOG = logging.getLogger(__name__)
_MIB = 1024 * 1024
_T = TypeVar("_T")


class GpuReader:
    """Reads the first GPU. ``nvml`` replaces the ``pynvml`` module (tests); None = real one."""

    def __init__(self, nvml: ModuleType | Any | None = None) -> None:
        self._nvml = nvml
        # NVML's init/shutdown pair is reference counted; serialising keeps the calls simple.
        self._lock = threading.Lock()

    def read(self) -> GpuResponse:
        with self._lock:
            return self._read_locked()

    def _load(self) -> Any | None:
        if self._nvml is not None:
            return self._nvml
        try:
            return importlib.import_module("pynvml")
        except ImportError:
            _LOG.info("NVML bindings are not installed")
            return None

    def _read_locked(self) -> GpuResponse:
        nvml = self._load()
        if nvml is None:
            return GpuResponse(available=False, reason="nvml_unavailable")
        try:
            nvml.nvmlInit()
        except Exception:  # NVMLError, or OSError when the driver library is missing
            _LOG.info("NVML could not be initialised", exc_info=True)
            return GpuResponse(available=False, reason="nvml_unavailable")
        try:
            return _query(nvml)
        except Exception:
            _LOG.warning("NVML query failed", exc_info=True)
            return GpuResponse(available=False, reason="nvml_unavailable")
        finally:
            try:
                nvml.nvmlShutdown()
            except Exception:
                _LOG.warning("NVML shutdown failed", exc_info=True)


def _query(nvml: Any) -> GpuResponse:
    if int(nvml.nvmlDeviceGetCount()) < 1:
        return GpuResponse(available=False, reason="no_device")
    try:
        handle = nvml.nvmlDeviceGetHandleByIndex(0)
    except Exception:
        _LOG.info("GPU 0 is not accessible", exc_info=True)
        return GpuResponse(available=False, reason="no_device")

    memory = nvml.nvmlDeviceGetMemoryInfo(handle)
    return GpuResponse(
        available=True,
        reason=None,
        name=_text(nvml.nvmlDeviceGetName(handle)),
        vram_total_mb=int(memory.total) // _MIB,
        vram_free_mb=int(memory.free) // _MIB,
        vram_used_mb=int(memory.used) // _MIB,
        driver_version=_text(nvml.nvmlSystemGetDriverVersion()),
        cuda_driver_version=_cuda_version(int(nvml.nvmlSystemGetCudaDriverVersion())),
        temperature_c=_optional(
            lambda: int(nvml.nvmlDeviceGetTemperature(handle, nvml.NVML_TEMPERATURE_GPU))
        ),
        utilization_percent=_optional(
            lambda: int(nvml.nvmlDeviceGetUtilizationRates(handle).gpu)
        ),
    )


def _text(value: str | bytes) -> str:
    if isinstance(value, bytes):
        return value.decode("utf-8", errors="replace")
    return str(value)


def _cuda_version(encoded: int) -> str:
    # NVML encodes the version as 1000 * major + 10 * minor (13040 -> "13.4").
    return f"{encoded // 1000}.{(encoded % 1000) // 10}"


def _optional(read: Callable[[], _T]) -> _T | None:
    try:
        return read()
    except Exception:  # NVMLError_NotSupported on boards without the sensor
        return None
