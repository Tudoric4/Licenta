"""Synthetic datasets for the dataset evaluation tests: files on disk under a data root, and
hand-built ``ImageStats`` for the pure checks."""

from __future__ import annotations

import io
from collections.abc import Mapping, Sequence, Set
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Final, Literal

import numpy as np
import numpy.typing as npt
from PIL import Image

from licenta_ml.dataset_quality.params import DatasetEvaluationParams
from licenta_ml.dataset_quality.types import (
    DefectTypeEntry,
    GroupResult,
    ImageEntry,
    ImageStats,
    ProgressSink,
    Thresholds,
)

PROJECT: Final = "0f8fad5bd9cb469fa16570867728950e"
OTHER_PROJECT: Final = "1f8fad5bd9cb469fa16570867728950e"
SIDE: Final = 512
FULL: Final = (0, 0, SIDE, SIDE)

Rgb = npt.NDArray[np.uint8]

# ---- pictures ------------------------------------------------------------------------------


def textured(
    seed: int, *, brightness: float = 127.0, noise: float = 40.0, structure: float = 60.0
) -> Rgb:
    """A sharp picture: a smooth random pattern (unique per seed) plus pixel noise."""
    rng = np.random.default_rng(seed)
    grid = rng.uniform(-structure, structure, size=(16, 16)).astype(np.float32)
    smooth = np.asarray(
        Image.fromarray(grid).resize((SIDE, SIDE), Image.Resampling.BICUBIC),
        dtype=np.float32,
    )
    grey = brightness + smooth
    if noise > 0:
        grey = grey + rng.uniform(-noise, noise, size=(SIDE, SIDE)).astype(np.float32)
    grey = np.clip(np.rint(grey), 0, 255).astype(np.uint8)
    return np.repeat(grey[:, :, None], 3, axis=2)


def blurred(seed: int, brightness: float = 127.0) -> Rgb:
    """No pixel noise and a very smooth pattern: Laplacian variance well below 1."""
    return textured(seed, brightness=brightness, noise=0.0, structure=4.0)


def constant(value: int) -> Rgb:
    return np.full((SIDE, SIDE, 3), value, dtype=np.uint8)


def png_bytes(array: npt.NDArray[Any], *, level: int = 1) -> bytes:
    """PNG of an array: uint8 (H, W) is "L", (H, W, 3) "RGB", uint16 (H, W) 16-bit grey."""
    buffer = io.BytesIO()
    image = Image.fromarray(array)
    image.save(buffer, format="PNG", compress_level=level)
    return buffer.getvalue()


def jpeg_bytes(array: Rgb) -> bytes:
    buffer = io.BytesIO()
    Image.fromarray(array).save(buffer, format="JPEG")
    return buffer.getvalue()


def mask_with(pixels: int, class_index: int = 1, *, width: int = SIDE) -> npt.NDArray[np.uint8]:
    """A mask with ``pixels`` pixels of ``class_index`` filled row by row from the top left."""
    mask = np.zeros(SIDE * SIDE, dtype=np.uint8)
    rows, rest = divmod(pixels, width)
    flat = mask.reshape(SIDE, SIDE)
    flat[:rows, :width] = class_index
    flat[rows, :rest] = class_index
    return flat


def square_mask(class_index: int = 1, side: int = 40, x: int = 100, y: int = 100) -> npt.NDArray[np.uint8]:
    mask = np.zeros((SIDE, SIDE), dtype=np.uint8)
    mask[y : y + side, x : x + side] = class_index
    return mask


# ---- datasets on disk ----------------------------------------------------------------------

Missing = Literal["missing"]


@dataclass
class SyntheticDataset:
    """Writes working copies and masks under ``root`` and builds the job parameters."""

    root: Path
    project: str = PROJECT
    images: list[dict[str, Any]] = field(default_factory=list)
    _counter: int = 0
    _next_id: int = 1

    def _key(self) -> str:
        self._counter += 1
        return f"{self._counter:032x}"

    def _write(self, folder: str, data: bytes | None) -> str:
        relative = f"projects/{self.project}/{folder}/{self._key()}.png"
        if data is not None:
            path = self.root.joinpath(*relative.split("/"))
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
        return relative

    def add(
        self,
        picture: Rgb | bytes | Missing | None = None,
        *,
        label: Literal["ok", "defect"] = "ok",
        split: Literal["train", "test"] = "train",
        mask: npt.NDArray[np.uint8] | bytes | Missing | None = None,
        source: tuple[int, int] = (1600, 1200),
        content: tuple[int, int, int, int] = FULL,
        image_id: int | None = None,
        seed: int | None = None,
    ) -> int:
        """Adds one image and returns its id. ``picture`` None: a new textured picture."""
        if image_id is None:
            image_id = self._next_id
        self._next_id = max(self._next_id, image_id) + 1
        if picture is None:
            picture = textured(image_id if seed is None else seed)
        if isinstance(picture, np.ndarray):
            picture = png_bytes(picture)
        path = self._write("work", None if picture == "missing" else picture)
        mask_path = None
        if mask is not None:
            if isinstance(mask, np.ndarray):
                mask = png_bytes(mask)
            mask_path = self._write("masks", None if mask == "missing" else mask)
        self.images.append(
            {
                "id": image_id,
                "path": path,
                "label": label,
                "split": split,
                "mask_path": mask_path,
                "source_width": source[0],
                "source_height": source[1],
                "content": list(content),
                "group": image_id,
            }
        )
        return image_id

    def path_of(self, image_id: int, key: str = "path") -> Path:
        image = next(image for image in self.images if image["id"] == image_id)
        return self.root.joinpath(*image[key].split("/"))

    def params(
        self,
        *,
        thresholds: Mapping[str, int] | None = None,
        defect_types: Sequence[Mapping[str, Any]] | None = None,
    ) -> dict[str, Any]:
        return {
            "thresholds": dict(thresholds or SMALL_THRESHOLDS),
            "defect_types": [
                dict(d)
                for d in (
                    [{"class_index": 1, "active": True}] if defect_types is None else defect_types
                )
            ],
            "images": [dict(image) for image in self.images],
        }

    def model(self, **kwargs: Any) -> DatasetEvaluationParams:
        return DatasetEvaluationParams.model_validate(self.params(**kwargs))


SMALL_THRESHOLDS: Final = {
    "min_ok_images": 4,
    "min_images_per_defect_type": 2,
    "min_test_images": 4,
    "target_permille": 900,
}


# ---- hand-built statistics -----------------------------------------------------------------

THRESHOLDS: Final = Thresholds(
    min_ok_images=4, min_images_per_defect_type=2, min_test_images=4, target_permille=900
)
ACTIVE_1: Final = (DefectTypeEntry(1, True),)


def entry(
    image_id: int,
    *,
    label: Literal["ok", "defect"] = "ok",
    split: Literal["train", "test"] = "train",
    mask: bool = False,
    source: tuple[int, int] = (1600, 1200),
    content: tuple[int, int, int, int] = FULL,
) -> ImageEntry:
    return ImageEntry(
        id=image_id,
        path=f"projects/{PROJECT}/work/{image_id:032x}.png",
        label=label,
        split=split,
        mask_path=f"projects/{PROJECT}/masks/{image_id:032x}.png" if mask else None,
        source_width=source[0],
        source_height=source[1],
        content=content,
    )


def stats(
    image_id: int,
    *,
    label: Literal["ok", "defect"] = "ok",
    split: Literal["train", "test"] = "train",
    readable: bool = True,
    sharpness: float = 1000.0,
    brightness: float = 127.0,
    dhash: int | None = None,
    thumbnail: npt.NDArray[np.uint8] | None = None,
    mask: Mapping[int, int] | None | Literal["unreadable"] = None,
    source: tuple[int, int] = (1600, 1200),
    content: tuple[int, int, int, int] = FULL,
) -> ImageStats:
    """Statistics of one image. Every image gets a distinct hash and thumbnail by default, so
    nothing is a near-duplicate unless asked. ``mask``: class -> pixels, or "unreadable"."""
    has_mask = mask is not None
    result = ImageStats(
        entry=entry(image_id, label=label, split=split, mask=has_mask, source=source, content=content)
    )
    if readable:
        rng = np.random.default_rng(image_id)
        result.readable = True
        result.sharpness = sharpness
        result.brightness = brightness
        result.dhash = int(rng.integers(0, 2**63)) * 2 + 1 if dhash is None else dhash
        result.thumbnail = (
            rng.integers(0, 256, size=(32, 32), dtype=np.uint8) if thumbnail is None else thumbnail
        )
    if mask == "unreadable":
        result.mask_readable = False
    elif mask is not None:
        result.mask_readable = True
        result.mask_classes = dict(mask)
    return result


def finding_of(group: Any, code: str, class_index: int | None = None) -> Any:
    matches = [
        finding
        for finding in group.findings
        if finding.code == code and (class_index is None or finding.class_index == class_index)
    ]
    assert len(matches) == 1, [finding.code for finding in group.findings]
    return matches[0]


def codes(group: Any) -> set[str]:
    return {finding.code for finding in group.findings}


# ---- a fake deep phase (deep.py needs PyTorch) --------------------------------------------


@dataclass(frozen=True)
class FakeDeepResult:
    diversity: GroupResult
    estimate: GroupResult
    device: str | None


@dataclass
class FakeDeep:
    diversity: GroupResult = field(
        default_factory=lambda: GroupResult(name="diversity", status="done", score=100)
    )
    estimate: GroupResult = field(
        default_factory=lambda: GroupResult(
            name="estimate", status="done", score=100, estimate={"metric": "auroc", "trend": "reached"}
        )
    )
    device: str | None = "cpu"
    raise_error: BaseException | None = None
    calls: list[dict[str, Any]] = field(default_factory=list)

    def __call__(
        self,
        root: Path,
        entries: Sequence[ImageEntry],
        readable_ids: Set[int],
        thresholds: Thresholds,
        progress: ProgressSink,
    ) -> FakeDeepResult:
        self.calls.append(
            {"root": root, "entries": list(entries), "readable": set(readable_ids), "thresholds": thresholds}
        )
        progress.report(0.0, "loading_model")
        progress.report(0.5, "extracting_features")
        progress.raise_if_cancelled()
        if self.raise_error is not None:
            raise self.raise_error
        progress.report(1.0, "estimating")
        return FakeDeepResult(self.diversity, self.estimate, self.device)
