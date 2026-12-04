"""The single entry point to the two segmentation networks (docs/antrenare.md, "Modelele").

``build_segmentation_model`` returns SegFormer-B0 or U-Net++ (ResNet-34 encoder) with the
encoder taken from its pretrained ImageNet file and a freshly initialised decoder. The file is
checked for size and SHA-256 before anything parses it, read only through ``safetensors``, and
loaded strictly: every encoder parameter and buffer must come from the file, and the only file
entries left out are the ImageNet classifier, dropped by name. There is no silent fallback to
random weights: when the file is not usable, ``PretrainedUnavailableError`` is raised.

Importing this module does not import PyTorch.
"""

from __future__ import annotations

import logging
from dataclasses import dataclass
from pathlib import Path
from typing import TYPE_CHECKING, Any, Final

from licenta_ml.models import backbone
from licenta_ml.models import pretrained as registry
from licenta_ml.models.backbone import IMAGENET_MEAN, IMAGENET_STD

if TYPE_CHECKING:
    import torch

_LOG = logging.getLogger(__name__)

SEGMENTATION_MODELS: Final = ("segformer", "unetpp")
INPUT_SIZE_MULTIPLE: Final = 32


class PretrainedUnavailableError(Exception):
    """The pretrained file is missing, not the expected one or unreadable. No path in the message."""

    def __init__(self) -> None:
        super().__init__("pretrained weights unavailable")


@dataclass(frozen=True, slots=True)
class _Spec:
    architecture: str
    encoder: str
    weights_key: str
    head_keys: tuple[str, ...]
    """Entries of the file that belong to the ImageNet classifier."""
    file_prefix: str
    """Prefix of the encoder entries in the file (removed before loading)."""


_SPECS: Final = {
    "segformer": _Spec(
        architecture="segformer-b0",
        encoder="mit-b0",
        weights_key="mit_b0",
        head_keys=("classifier.weight", "classifier.bias"),
        file_prefix="segformer.encoder.",
    ),
    "unetpp": _Spec(
        architecture="unetplusplus",
        encoder="resnet34",
        weights_key="resnet34",
        head_keys=("fc.weight", "fc.bias"),
        file_prefix="",
    ),
}


def _spec(name: str) -> _Spec:
    spec = _SPECS.get(name) if isinstance(name, str) else None
    if spec is None:
        raise ValueError("unknown segmentation model")
    return spec


def describe(name: str) -> dict[str, Any]:
    """JSON-serialisable description for the model's ``meta.json``."""
    spec = _spec(name)
    weights = registry.get(spec.weights_key)
    return {
        "architecture": spec.architecture,
        "encoder": spec.encoder,
        "pretrained": None
        if weights is None
        else {
            "file": weights.file_name,
            "sha256": weights.sha256,
            "repository": weights.repository,
            "revision": weights.revision,
            "license": weights.license,
        },
        "input": {
            "channels": "RGB",
            "mean": list(IMAGENET_MEAN),
            "std": list(IMAGENET_STD),
            "size_multiple": INPUT_SIZE_MULTIPLE,
        },
        "output": "logits at input resolution; channel 0 is background",
    }


def build_segmentation_model(
    name: str,
    num_classes: int,
    *,
    pretrained: bool = True,  # noqa: FBT001, FBT002 (the interface fixed in docs/antrenare.md)
    weights_dir: Path | None = None,
) -> torch.nn.Module:
    """A new network in training mode on the CPU.

    ``forward(x)``: x float32 (N, 3, H, W), ImageNet-normalised, H and W multiples of 32 ->
    float32 logits (N, num_classes, H, W). Raises ValueError for an unknown name or fewer than
    two classes, PretrainedUnavailableError when ``pretrained`` and the file is not usable, and
    ImportError when PyTorch is missing.
    """
    spec = _spec(name)
    if isinstance(num_classes, bool) or not isinstance(num_classes, int) or num_classes < 2:
        raise ValueError("num_classes must be an integer >= 2")

    path: Path | None = None
    if pretrained:
        weights = _pretrained_file(spec)
        path = weights.path(weights_dir)
        if not weights.is_present(weights_dir):
            _LOG.warning("Pretrained %s weights missing or not matching the SHA-256", spec.encoder)
            raise PretrainedUnavailableError()

    backbone.import_torch()
    model = _construct(name, num_classes)
    if path is not None:
        _load_encoder(model.encoder, path, name)
    model.train()
    return model


def _pretrained_file(spec: _Spec) -> registry.PretrainedFile:
    weights = registry.get(spec.weights_key)
    if weights is None:
        _LOG.warning("No pretrained file is registered for %s", spec.encoder)
        raise PretrainedUnavailableError()
    return weights


def _construct(name: str, num_classes: int) -> Any:
    if name == "segformer":
        from licenta_ml.models.segformer import SegFormerB0  # noqa: PLC0415 (imports torch)

        return SegFormerB0(num_classes)
    from licenta_ml.models.unetpp import UNetPlusPlus  # noqa: PLC0415 (imports torch)

    return UNetPlusPlus(num_classes)


def encoder_state_from_file(path: Path, spec_name: str) -> dict[str, Any]:
    """The encoder tensors of a verified file, renamed to the encoder's own parameter names.

    The classifier entries are dropped by name; any other entry outside the encoder prefix makes
    the file unusable. Raises PretrainedUnavailableError.
    """
    spec = _spec(spec_name)
    try:
        state = backbone.read_state_dict(path, keep=lambda key: key not in spec.head_keys)
    except backbone.BackboneUnavailableError as error:
        raise PretrainedUnavailableError() from error
    renamed: dict[str, Any] = {}
    for key, tensor in state.items():
        if not key.startswith(spec.file_prefix):
            raise PretrainedUnavailableError()
        renamed[key.removeprefix(spec.file_prefix)] = tensor
    return renamed


def _load_encoder(encoder: Any, path: Path, name: str) -> None:
    spec = _spec(name)
    state: dict[str, Any] | None = None
    try:
        state = encoder_state_from_file(path, name)
        # strict=True: every parameter and buffer of the encoder must come from the file, and
        # the file may hold nothing else besides the classifier dropped above.
        encoder.load_state_dict(state, strict=True)
    except PretrainedUnavailableError:
        _LOG.warning("Pretrained %s weights could not be read", spec.encoder)
        raise
    except Exception as error:  # noqa: BLE001 (a file with the right hash cannot fail here)
        _LOG.warning("Pretrained %s weights do not fit the encoder", spec.encoder, exc_info=True)
        raise PretrainedUnavailableError() from error
    finally:
        state = None
