"""The registry of pretrained weight files used by the project (docs/api.md).

Every file lives in ``ml/weights/`` and is downloaded once by ``ml/setup.ps1``
(``licenta_ml.tools.fetch_weights``) from a pinned commit of a Hugging Face repository; the
server never touches the network. Each entry fixes the exact size and SHA-256, which are checked
again before every load, and the file is read only through ``safetensors`` (never pickle).

Importing this module does not import PyTorch.
"""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path
from typing import Final

from licenta_ml.models import backbone


@dataclass(frozen=True, slots=True)
class PretrainedFile:
    """One weights file: where it comes from, what it must be, under which licence."""

    key: str
    label: str
    """Human-readable name used in setup messages (no path, no address)."""
    file_name: str
    repository: str
    revision: str
    """A full commit id: the content behind it cannot change."""
    url: str
    size: int
    sha256: str
    license: str

    def path(self, weights_dir: Path | None = None) -> Path:
        directory = weights_dir if weights_dir is not None else backbone.default_weights_dir()
        return directory / self.file_name

    def is_present(self, weights_dir: Path | None = None) -> bool:
        """True when the file exists with exactly the pinned size and SHA-256."""
        return backbone.file_matches(self.path(weights_dir), self.size, self.sha256)


def _hf_url(repository: str, revision: str, file_name: str = "model.safetensors") -> str:
    return f"https://huggingface.co/{repository}/resolve/{revision}/{file_name}"


WIDE_RESNET50_2: Final = PretrainedFile(
    key="wide_resnet50_2",
    label="backbone weights",
    file_name=backbone.WEIGHTS_FILE_NAME,
    repository="timm/wide_resnet50_2.tv_in1k",
    revision="343c5fa59ca8a131e0cdf42144a641b36a0387c2",
    url=backbone.WEIGHTS_URL,
    size=backbone.WEIGHTS_SIZE,
    sha256=backbone.WEIGHTS_SHA256,
    license=backbone.WEIGHTS_LICENSE,
)
"""PatchCore and the dataset evaluation (the constants stay in ``backbone.py``)."""

_RESNET34_REPOSITORY: Final = "timm/resnet34.a1_in1k"
_RESNET34_REVISION: Final = "0e8757122c4c09b15fb9300c0fd09b3fe89e28bf"

RESNET34: Final = PretrainedFile(
    key="resnet34",
    label="U-Net++ encoder weights",
    file_name="resnet34.a1_in1k.safetensors",
    repository=_RESNET34_REPOSITORY,
    revision=_RESNET34_REVISION,
    url=_hf_url(_RESNET34_REPOSITORY, _RESNET34_REVISION),
    size=87_278_522,
    sha256="829a220f9529d2b1ffdc8719d3273463001e0daf411eaf1916865d9db62c0ed2",
    license="Apache-2.0",
)
"""ResNet-34, ImageNet-1k, timm "ResNet strikes back" A1 recipe: the U-Net++ encoder."""

_MIT_B0_REPOSITORY: Final = "nvidia/mit-b0"
_MIT_B0_REVISION: Final = "25ce79d97e6d9d509ed12e17cb2eb89b0a83a2dc"

MIT_B0: Final = PretrainedFile(
    key="mit_b0",
    label="SegFormer encoder weights",
    file_name="mit_b0.in1k.safetensors",
    repository=_MIT_B0_REPOSITORY,
    revision=_MIT_B0_REVISION,
    url=_hf_url(_MIT_B0_REPOSITORY, _MIT_B0_REVISION),
    size=14_328_288,
    sha256="3e5ad9cd1dd8ecf8305c23fcdf01ef241f08c7b2dddacb6ec7de5a887188798a",
    license="NVIDIA Source Code License for SegFormer (non-commercial use only)",
)
"""MiT-B0, ImageNet-1k: the SegFormer encoder.

Provenance: the official repository publishes these weights only as pickle
(``pytorch_model.bin``, main commit 80983a413c30d36a39c20203974ae7807835e2b4) and HDF5. This file
is the automatic ``safetensors`` conversion of that ``pytorch_model.bin`` made by Hugging Face's
conversion bot (SFconvertbot) in an unmerged pull request of ``nvidia/mit-b0`` (``refs/pr/5``),
pinned by its commit. Before it was pinned, it was checked once against the official file
(loaded with ``torch.load(..., weights_only=True)`` outside the project): the same 194 tensors,
names, shapes and float32 dtypes, and bit-identical values.
"""

PRETRAINED_FILES: Final[dict[str, PretrainedFile]] = {
    entry.key: entry for entry in (WIDE_RESNET50_2, RESNET34, MIT_B0)
}
"""Every file ``fetch_weights`` downloads, by key."""


def get(key: str) -> PretrainedFile | None:
    return PRETRAINED_FILES.get(key)
