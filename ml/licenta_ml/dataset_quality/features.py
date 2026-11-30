"""Batched feature extraction for the diversity checks and the estimate (docs/evaluare-dataset.md).

Per image, from one forward pass of the backbone on the picture's ``content`` rectangle
resized to 256x256:

- a **global embedding**: ``layer3`` averaged over space, L2-normalised, float32 [1024];
- **patch features** for the reduced PatchCore: ``layer2`` (32x32) and ``layer3`` (16x16,
  bilinearly upsampled to 32x32), each smoothed by a 3x3 average, concatenated (1536-d) and
  projected to 128-d by a fixed seeded Gaussian matrix; float16 on the CPU, [1024, 128].

Patch features are 256 KiB per image, so they are produced only for the images the estimate
uses. At most one batch of decoded pictures is held in memory at a time. PyTorch is imported
only when a real extractor is created.
"""

from __future__ import annotations

import logging
from collections.abc import Callable, Sequence
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Final, Protocol

import numpy as np
import numpy.typing as npt

from licenta_ml.dataset_quality.imaging import UnreadableFileError, load_work_image
from licenta_ml.dataset_quality.types import ImageEntry, ProgressSink

_LOG = logging.getLogger(__name__)

INPUT_SIZE: Final = 256
EMBEDDING_DIM: Final = 1024
PATCH_GRID: Final = 32
PATCHES_PER_IMAGE: Final = PATCH_GRID * PATCH_GRID
PATCH_SOURCE_DIM: Final = 512 + 1024
PATCH_DIM: Final = 128
PROJECTION_SEED: Final = 20260501
BATCH_SIZE: Final = 16


def projection_matrix() -> npt.NDArray[np.float32]:
    """The fixed random projection 1536 -> 128 (same on every machine: NumPy's PCG64)."""
    generator = np.random.default_rng(PROJECTION_SEED)
    matrix = generator.standard_normal((PATCH_SOURCE_DIM, PATCH_DIM), dtype=np.float32)
    return matrix / np.float32(np.sqrt(PATCH_DIM))


class FeatureExtractor(Protocol):
    """What the checks need from a network. Tests inject fakes that need no weights."""

    @property
    def device(self) -> str: ...

    def extract(
        self, images: Sequence[npt.NDArray[np.uint8]], patches: Sequence[bool]
    ) -> tuple[npt.NDArray[np.float32], list[npt.NDArray[np.float16] | None]]:
        """``images``: RGB uint8 content crops (any size). Returns the [n, 1024] embeddings
        and, per image, the [1024, 128] patch features (None where ``patches`` is False)."""
        ...

    def close(self) -> None: ...


@dataclass(frozen=True, slots=True)
class FeatureRequest:
    entry: ImageEntry
    patches: bool
    """True only for the images the estimate uses (never a test image)."""


@dataclass(slots=True)
class FeatureSet:
    embeddings: dict[int, npt.NDArray[np.float32]] = field(default_factory=dict)
    patches: dict[int, npt.NDArray[np.float16]] = field(default_factory=dict)
    unreadable: set[int] = field(default_factory=set)
    """Images that could not be read any more (skipped, not fatal)."""


def extract_features(
    root: Path,
    requests: Sequence[FeatureRequest],
    extractor: FeatureExtractor,
    progress: ProgressSink,
    *,
    batch_size: int = BATCH_SIZE,
    loader: Callable[[Path, str], npt.NDArray[np.uint8]] = load_work_image,
) -> FeatureSet:
    """Runs ``extractor`` over ``requests`` in batches, with progress and cancellation."""
    result = FeatureSet()
    total = len(requests)
    for start in range(0, total, batch_size):
        progress.raise_if_cancelled()
        batch = requests[start : start + batch_size]
        crops: list[npt.NDArray[np.uint8]] = []
        kept: list[FeatureRequest] = []
        for request in batch:
            try:
                picture = loader(root, request.entry.path)
            except UnreadableFileError:
                # Readable during the scan, not any more: the image is left out of these checks.
                result.unreadable.add(request.entry.id)
                continue
            x, y, width, height = request.entry.content
            crops.append(np.ascontiguousarray(picture[y : y + height, x : x + width]))
            kept.append(request)
            del picture
        if kept:
            embeddings, patch_list = extractor.extract(crops, [r.patches for r in kept])
            for index, request in enumerate(kept):
                result.embeddings[request.entry.id] = embeddings[index]
                patch = patch_list[index]
                if request.patches and patch is not None:
                    result.patches[request.entry.id] = patch
        crops.clear()
        progress.report(min(total, start + batch_size) / total)
    progress.raise_if_cancelled()
    return result


class BackboneExtractor:
    """The real extractor: WideResNet50-2 (``licenta_ml.models.backbone``)."""

    def __init__(self, backbone: Any, torch_module: Any) -> None:
        self._backbone = backbone
        self._torch = torch_module
        self._projection = torch_module.from_numpy(projection_matrix()).to(backbone.device)

    @staticmethod
    def create(device: str | None = None) -> BackboneExtractor:
        """Loads the verified weights. Raises BackboneUnavailableError or ImportError."""
        from licenta_ml.models.backbone import import_torch, load_backbone  # noqa: PLC0415

        torch = import_torch()
        backbone = load_backbone(device=device)
        try:
            return BackboneExtractor(backbone, torch)
        except BaseException:
            backbone.close()
            raise

    @property
    def device(self) -> str:
        return str(self._backbone.device)

    def extract(
        self, images: Sequence[npt.NDArray[np.uint8]], patches: Sequence[bool]
    ) -> tuple[npt.NDArray[np.float32], list[npt.NDArray[np.float16] | None]]:
        torch = self._torch
        functional = torch.nn.functional
        device = self.device
        with torch.inference_mode():
            resized = []
            for image in images:
                # np.require copies read-only arrays (PIL's), which torch cannot wrap safely.
                tensor = torch.from_numpy(np.require(image, np.uint8, ("C", "W"))).to(device)
                tensor = tensor.permute(2, 0, 1).unsqueeze(0).float().div_(255.0)
                resized.append(
                    functional.interpolate(
                        tensor,
                        size=(INPUT_SIZE, INPUT_SIZE),
                        mode="bilinear",
                        align_corners=False,
                        antialias=True,
                    ).clamp_(0.0, 1.0)
                )
            batch = torch.cat(resized, dim=0)
            del resized
            feature2, feature3 = self._backbone.features(batch)
            del batch

            embeddings = functional.normalize(feature3.mean(dim=(2, 3)), dim=1)
            embeddings_cpu = embeddings.cpu().numpy().astype(np.float32, copy=False)

            wanted = [index for index, flag in enumerate(patches) if flag]
            patch_list: list[npt.NDArray[np.float16] | None] = [None] * len(images)
            if wanted:
                selector = torch.tensor(wanted, device=device)
                local2 = functional.avg_pool2d(
                    feature2.index_select(0, selector), 3, 1, 1, count_include_pad=False
                )
                local3 = functional.avg_pool2d(
                    feature3.index_select(0, selector), 3, 1, 1, count_include_pad=False
                )
                local3 = functional.interpolate(
                    local3, size=(PATCH_GRID, PATCH_GRID), mode="bilinear", align_corners=False
                )
                stacked = torch.cat((local2, local3), dim=1)  # [k, 1536, 32, 32]
                del local2, local3
                flat = stacked.flatten(2).transpose(1, 2)  # [k, 1024, 1536]
                projected = (flat @ self._projection).half().cpu().numpy()
                del stacked, flat
                for position, index in enumerate(wanted):
                    patch_list[index] = np.ascontiguousarray(projected[position])
            del feature2, feature3, embeddings
        return embeddings_cpu, patch_list

    def close(self) -> None:
        self._projection = None
        self._backbone.close()
