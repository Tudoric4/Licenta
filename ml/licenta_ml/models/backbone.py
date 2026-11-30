"""The pretrained WideResNet50-2 used by the dataset evaluation (docs/api.md, "Ponderile backbone-ului").

The weights file is downloaded once by ``ml/setup.ps1`` (``licenta_ml.tools.fetch_weights``);
the server never touches the network. Every load checks the size and SHA-256 of the file
before anything parses it, and the file is read only through ``safetensors`` (never pickle).

Importing this module does not import PyTorch: the server process stays light until a job
needs the network.
"""

from __future__ import annotations

import hashlib
import importlib
import logging
import os
import stat
from pathlib import Path
from typing import TYPE_CHECKING, Any, Final

if TYPE_CHECKING:
    import torch

_LOG = logging.getLogger(__name__)

WEIGHTS_FILE_NAME: Final = "wide_resnet50_2.tv_in1k.safetensors"
WEIGHTS_URL: Final = (
    "https://huggingface.co/timm/wide_resnet50_2.tv_in1k/resolve/"
    "343c5fa59ca8a131e0cdf42144a641b36a0387c2/model.safetensors"
)
"""Pinned revision of the timm repository: the content behind it cannot change."""
WEIGHTS_SIZE: Final = 275_835_296
WEIGHTS_SHA256: Final = "df6fb6c4824769769de18e14088475fd6ee94236849aa4e5d8022ba9d9a9a16c"
WEIGHTS_LICENSE: Final = "BSD-3-Clause"

IMAGENET_MEAN: Final = (0.485, 0.456, 0.406)
IMAGENET_STD: Final = (0.229, 0.224, 0.225)

_HASH_CHUNK: Final = 1024 * 1024
_DROPPED_PREFIXES: Final = ("layer4.", "fc.")
"""Parts of the file the backbone does not use (never read into memory)."""


class BackboneUnavailableError(Exception):
    """The weights file is missing, unreadable or not the expected one. No path in the message."""

    def __init__(self) -> None:
        super().__init__("backbone weights unavailable")


def default_weights_dir() -> Path:
    """``ml/weights``: next to the ``licenta_ml`` package."""
    return Path(__file__).resolve().parent.parent.parent / "weights"


def default_weights_path() -> Path:
    return default_weights_dir() / WEIGHTS_FILE_NAME


def file_matches(path: Path, size: int = WEIGHTS_SIZE, sha256: str = WEIGHTS_SHA256) -> bool:
    """True when ``path`` is a regular file of exactly ``size`` bytes with that SHA-256.

    The size is checked first, so a wrong file is rejected without reading it; the hash is
    computed in chunks, never on the whole file in memory.
    """
    try:
        with open(path, "rb") as file:
            status = os.fstat(file.fileno())
            if not stat.S_ISREG(status.st_mode) or status.st_size != size:
                return False
            digest = hashlib.sha256()
            remaining = size
            while remaining > 0:
                chunk = file.read(min(_HASH_CHUNK, remaining))
                if not chunk:
                    return False
                digest.update(chunk)
                remaining -= len(chunk)
            if file.read(1):
                return False
    except OSError:
        return False
    return digest.hexdigest() == sha256


def import_torch() -> Any:
    """Imports PyTorch on first need. Raises ImportError when it is missing or broken."""
    try:
        return importlib.import_module("torch")
    except ImportError:
        raise
    except Exception as error:  # noqa: BLE001 (a broken install, e.g. a DLL that fails to load)
        raise ImportError("torch could not be imported") from error


class Backbone:
    """WideResNet50-2 up to ``layer3``, in eval mode, on one device.

    ``features`` takes a float batch in [0, 1] and returns the layer2 and layer3 maps. Call
    ``close`` when done: it drops the network and returns the GPU memory to the driver cache.
    """

    def __init__(self, network: Any, device: str, torch_module: Any) -> None:
        self._network: Any = network
        self._torch = torch_module
        self.device: str = device
        self._mean = torch_module.tensor(IMAGENET_MEAN, device=device).view(1, 3, 1, 1)
        self._std = torch_module.tensor(IMAGENET_STD, device=device).view(1, 3, 1, 1)

    @property
    def closed(self) -> bool:
        return self._network is None

    def features(self, batch: torch.Tensor) -> tuple[torch.Tensor, torch.Tensor]:
        """``batch``: float32 (N, 3, H, W) in [0, 1] on ``device``. Returns float32 maps."""
        if self._network is None:
            raise RuntimeError("backbone closed")
        torch = self._torch
        with torch.inference_mode():
            normalized = (batch - self._mean) / self._std
            if self.device == "cuda":
                normalized = normalized.contiguous(memory_format=torch.channels_last)
                with torch.autocast(device_type="cuda", dtype=torch.float16):
                    feature2, feature3 = self._network(normalized)
            else:
                feature2, feature3 = self._network(normalized)
            return feature2.float(), feature3.float()

    def close(self) -> None:
        if self._network is None:
            return
        self._network = None
        self._mean = None
        self._std = None
        release_cuda_cache(self._torch)


def release_cuda_cache(torch_module: Any) -> None:
    try:
        if torch_module.cuda.is_available():
            torch_module.cuda.empty_cache()
    except Exception:  # noqa: BLE001 (releasing memory must never hide the real outcome)
        _LOG.warning("Could not release the CUDA cache", exc_info=True)


def choose_device(torch_module: Any, requested: str | None = None) -> str:
    if requested is not None:
        if requested not in ("cuda", "cpu"):
            raise ValueError("unknown device")
        return requested
    return "cuda" if torch_module.cuda.is_available() else "cpu"


def load_backbone(
    weights_path: Path | None = None,
    device: str | None = None,
    *,
    expected_size: int = WEIGHTS_SIZE,
    expected_sha256: str = WEIGHTS_SHA256,
) -> Backbone:
    """Verifies the weights file, then builds the network from it on ``device``.

    Raises BackboneUnavailableError when the file is missing or not the expected one, and
    ImportError when PyTorch is not installed.
    """
    path = weights_path if weights_path is not None else default_weights_path()
    if not file_matches(path, expected_size, expected_sha256):
        _LOG.warning("Backbone weights missing or not matching the expected SHA-256")
        raise BackboneUnavailableError()

    torch = import_torch()
    from licenta_ml.models.wide_resnet import WideResNet50  # noqa: PLC0415 (imports torch)

    chosen = choose_device(torch, device)
    network = WideResNet50(layers=3)
    try:
        state = read_state_dict(path, keep=lambda name: not name.startswith(_DROPPED_PREFIXES))
        # strict=True: every parameter and buffer of the network must come from the file.
        network.load_state_dict(state, strict=True)
    except BackboneUnavailableError:
        raise
    except Exception as error:  # noqa: BLE001 (a file with the right hash cannot fail here)
        _LOG.warning("Backbone weights could not be loaded", exc_info=True)
        raise BackboneUnavailableError() from error
    finally:
        state = None
    network.eval()
    network.requires_grad_(False)
    if chosen == "cuda":
        network = network.to(device="cuda", memory_format=torch.channels_last)
    return Backbone(network, chosen, torch)


def read_state_dict(path: Path, keep: Any = None) -> dict[str, Any]:
    """The tensors of a safetensors file (only those ``keep(name)`` accepts), on the CPU."""
    from safetensors import safe_open  # noqa: PLC0415 (lazy: safe_open with "pt" needs torch)

    try:
        tensors: dict[str, Any] = {}
        with safe_open(str(path), framework="pt", device="cpu") as file:
            for name in file.keys():  # noqa: SIM118 (safe_open is not a mapping)
                if keep is None or keep(name):
                    tensors[name] = file.get_tensor(name)
        return tensors
    except Exception as error:  # noqa: BLE001 (any parse failure: the file is not usable)
        raise BackboneUnavailableError() from error
