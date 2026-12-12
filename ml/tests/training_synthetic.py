"""Synthetic training datasets on disk and tiny fake models for the training tests.

A "product" is a fixed smooth texture; each picture adds its own light and noise. Defects are
learnable: type 1 is a bright disc, type 2 a dark line (type 3, when used, a grey square).
Files are real 512x512 PNG working copies and masks under a temporary data root, in the
application's layout (``projects/<key>/work``, ``projects/<key>/masks``).

The fakes have the interfaces of the real model modules (PatchCore, segmentation networks,
backbone) and run on the CPU in milliseconds.
"""

from __future__ import annotations

import hashlib
import io
from collections.abc import Callable, Iterable, Sequence
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Final, Literal

import numpy as np
import numpy.typing as npt
from PIL import Image

PROJECT: Final = "0f8fad5bd9cb469fa16570867728950e"
SIDE: Final = 512

Rgb = npt.NDArray[np.uint8]


# ---- pictures --------------------------------------------------------------------------------


def _product_base(product: int) -> npt.NDArray[np.float32]:
    rng = np.random.default_rng((product, 4242))
    grid = rng.uniform(-35, 35, size=(12, 12)).astype(np.float32)
    smooth = np.asarray(Image.fromarray(grid).resize((SIDE, SIDE), Image.Resampling.BICUBIC), dtype=np.float32)
    return 120.0 + smooth


_BASES: dict[int, npt.NDArray[np.float32]] = {}


def picture(seed: int, *, product: int = 0) -> Rgb:
    """One OK picture of the product: the base texture, a light change and sensor noise."""
    base = _BASES.get(product)
    if base is None:
        base = _BASES[product] = _product_base(product)
    rng = np.random.default_rng((product, seed, 7))
    grey = base * rng.uniform(0.95, 1.05) + rng.normal(0.0, 4.0, size=(SIDE, SIDE)).astype(np.float32)
    grey = np.clip(np.rint(grey), 0, 255).astype(np.uint8)
    return np.repeat(grey[:, :, None], 3, axis=2)


def paint_defect(image: Rgb, mask: npt.NDArray[np.uint8], class_index: int, rng: np.random.Generator) -> None:
    """Paints one defect of ``class_index`` on ``image`` and marks it in ``mask`` (in place)."""
    yy, xx = np.mgrid[0:SIDE, 0:SIDE]
    cx, cy = (int(v) for v in rng.integers(80, SIDE - 80, size=2))
    if class_index == 1:
        radius = int(rng.integers(22, 34))
        region = (xx - cx) ** 2 + (yy - cy) ** 2 <= radius**2
        image[region] = 245
    elif class_index == 2:
        angle = rng.uniform(0, np.pi)
        length = int(rng.integers(90, 140))
        distance = np.abs((xx - cx) * np.sin(angle) - (yy - cy) * np.cos(angle))
        along = np.abs((xx - cx) * np.cos(angle) + (yy - cy) * np.sin(angle))
        region = (distance <= 6) & (along <= length / 2)
        image[region] = 10
    else:
        side = int(rng.integers(30, 50))
        region = (np.abs(xx - cx) <= side // 2) & (np.abs(yy - cy) <= side // 2)
        image[region] = 60
    mask[region] = class_index


def png_bytes(array: npt.NDArray[Any]) -> bytes:
    buffer = io.BytesIO()
    Image.fromarray(array).save(buffer, format="PNG", compress_level=1)
    return buffer.getvalue()


# ---- datasets on disk ----------------------------------------------------------------------


@dataclass
class TrainingDataset:
    """Writes working copies and masks under ``root`` and builds the ``training`` parameters."""

    root: Path
    project: str = PROJECT
    images: list[dict[str, Any]] = field(default_factory=list)
    pixels: dict[int, Rgb] = field(default_factory=dict)
    _counter: int = 0
    _outputs: int = 0

    def _key(self) -> str:
        self._counter += 1
        return f"{self._counter:032x}"

    def _write(self, folder: str, data: bytes) -> str:
        relative = f"projects/{self.project}/{folder}/{self._key()}.png"
        path = self.root.joinpath(*relative.split("/"))
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        return relative

    def add(
        self,
        *,
        label: Literal["ok", "defect"] = "ok",
        split: Literal["train", "test"] = "train",
        classes: Sequence[int] = (),
        with_mask: bool = True,
        group: int | None = None,
        image_id: int | None = None,
    ) -> int:
        """Adds one picture; a defect gets one painted defect per entry of ``classes``."""
        image_id = image_id if image_id is not None else len(self.images) + 1
        rng = np.random.default_rng((image_id, 99))
        image = picture(image_id)
        mask = np.zeros((SIDE, SIDE), dtype=np.uint8)
        for class_index in classes:
            paint_defect(image, mask, class_index, rng)
        self.pixels[image_id] = image
        path = self._write("work", png_bytes(image))
        mask_path = self._write("masks", png_bytes(mask)) if label == "defect" and with_mask else None
        self.images.append(
            {
                "id": image_id,
                "path": path,
                "label": label,
                "split": split,
                "mask_path": mask_path,
                "group": group if group is not None else 1000 + image_id,
            }
        )
        return image_id

    def output_dir(self) -> str:
        self._outputs += 1
        return f"projects/{self.project}/models/{self._outputs:032x}"

    def params(
        self,
        *,
        seed: int = 1,
        folds: int = 2,
        max_epochs: int = 2,
        max_miss_rate_permille: int | None = 0,
        output_dir: str | None = None,
        defect_types: Sequence[dict[str, Any]] | None = None,
    ) -> dict[str, Any]:
        """``max_miss_rate_permille``: None asks for the balanced threshold rule (what the
        application sends by default); the tests' default stays the 0 permille limit, whose
        threshold is the lowest out-of-fold defect probability."""
        return {
            "seed": seed,
            "max_miss_rate_permille": max_miss_rate_permille,
            "folds": folds,
            "max_epochs": max_epochs,
            "output_dir": output_dir if output_dir is not None else self.output_dir(),
            "defect_types": [dict(d) for d in (defect_types if defect_types is not None else DEFAULT_TYPES)],
            "images": [dict(image) for image in self.images],
        }

    def path_of(self, image_id: int, key: str = "path") -> Path:
        image = next(image for image in self.images if image["id"] == image_id)
        return self.root.joinpath(*image[key].split("/"))

    def ids(self, *, split: str | None = None, label: str | None = None) -> list[int]:
        return [
            image["id"]
            for image in self.images
            if (split is None or image["split"] == split) and (label is None or image["label"] == label)
        ]


DEFAULT_TYPES: Final = (
    {"class_index": 1, "active": True},
    {"class_index": 2, "active": True},
    {"class_index": 3, "active": False},
)


def small_dataset(root: Path) -> TrainingDataset:
    """32 pictures: 16 OK + 8 defect in train, 4 OK + 4 defect in test. Two OK train pictures
    share a group; one train defect has no mask, one only an inactive type (3)."""
    dataset = TrainingDataset(root)
    for index in range(16):
        dataset.add(group=500 if index in (3, 4) else None)
    for classes in ((1,), (2,), (1,), (2,), (1, 2), (1,)):
        dataset.add(label="defect", classes=classes)
    dataset.add(label="defect", classes=(1,), with_mask=False)
    dataset.add(label="defect", classes=(3,))
    for _ in range(4):
        dataset.add(split="test")
    for classes in ((1,), (2,), (1, 2)):
        dataset.add(label="defect", split="test", classes=classes)
    dataset.add(label="defect", split="test", classes=(2,), with_mask=False)
    return dataset


def sized_dataset(root: Path, *, train_ok: int, train_defect: int, test_ok: int, test_defect: int) -> TrainingDataset:
    """Larger datasets (GPU run): defects alternate between types 1 and 2, every 7th has both."""
    dataset = TrainingDataset(root)
    for _ in range(train_ok):
        dataset.add()
    for index in range(train_defect):
        dataset.add(label="defect", classes=_classes(index))
    for _ in range(test_ok):
        dataset.add(split="test")
    for index in range(test_defect):
        dataset.add(label="defect", split="test", classes=_classes(index))
    return dataset


def _classes(index: int) -> tuple[int, ...]:
    if index % 7 == 6:
        return (1, 2)
    return (1,) if index % 2 == 0 else (2,)


def fingerprint(image: Rgb) -> str:
    return hashlib.sha256(np.ascontiguousarray(image).tobytes()).hexdigest()


# ---- the audit -----------------------------------------------------------------------------


@dataclass
class RecordingAudit:
    records: list[tuple[str, str, int | None, tuple[int, ...]]] = field(default_factory=list)

    def record(self, purpose: str, run: str, fold: int | None, ids: Sequence[int]) -> None:
        self.records.append((purpose, run, fold, tuple(ids)))


# ---- fake models ---------------------------------------------------------------------------


class WeightsMissingError(Exception):
    pass


@dataclass
class FakeLog:
    """What the fakes saw: fingerprints of the pictures each PatchCore fit received, and the
    backbones and networks created (to check they are all released)."""

    patchcore_fits: list[tuple[int, list[str]]] = field(default_factory=list)
    backbones: list[Any] = field(default_factory=list)
    patchcores: list[Any] = field(default_factory=list)


class FakeBackbone:
    def __init__(self, device: str) -> None:
        self.device = device
        self.closed = False

    def close(self) -> None:
        self.closed = True


_FAKE_SIDE: Final = 32


def _small_grey(images: Iterable[Rgb]) -> npt.NDArray[np.float32]:
    rows = []
    for image in images:
        grey = np.asarray(image, dtype=np.float32).mean(axis=2)
        rows.append(grey.reshape(_FAKE_SIDE, SIDE // _FAKE_SIDE, _FAKE_SIDE, SIDE // _FAKE_SIDE).mean(axis=(1, 3)))
    return np.stack(rows) if rows else np.zeros((0, _FAKE_SIDE, _FAKE_SIDE), dtype=np.float32)


class FakePatchCore:
    """Mean OK picture at 32x32; score = largest absolute difference from it."""

    def __init__(self, mean: npt.NDArray[np.float32], count: int, log: FakeLog | None) -> None:
        self.mean = mean
        self._count = count
        self.closed = False
        if log is not None:
            log.patchcores.append(self)

    @classmethod
    def fit(
        cls,
        images: Iterable[Rgb],
        backbone: Any,
        *,
        seed: int,
        count: int | None = None,
        progress: Callable[[float], None] | None = None,
        check_cancelled: Callable[[], None] | None = None,
        log: FakeLog | None = None,
    ) -> FakePatchCore:
        assert isinstance(seed, int) and not backbone.closed
        total = np.zeros((_FAKE_SIDE, _FAKE_SIDE), dtype=np.float64)
        seen = 0
        prints: list[str] = []
        for image in images:
            if check_cancelled is not None:
                check_cancelled()
            prints.append(fingerprint(image))
            total += _small_grey([image])[0]
            seen += 1
            if progress is not None and count:
                progress(seen / count)
        if log is not None:
            log.patchcore_fits.append((seed, prints))
        assert seen == count and seen > 0
        return cls((total / seen).astype(np.float32), seen, log)

    @property
    def memory_patches(self) -> int:
        return self._count * 4

    def score(
        self, images: Sequence[Rgb], backbone: Any, *, check_cancelled: Callable[[], None] | None = None
    ) -> tuple[npt.NDArray[np.float32], npt.NDArray[np.float32]]:
        assert not self.closed and not backbone.closed
        if check_cancelled is not None:
            check_cancelled()
        maps = np.abs(_small_grey(images) - self.mean[None])
        return maps.reshape(len(images), -1).max(axis=1).astype(np.float32), maps.astype(np.float32)

    def to_tensors(self) -> tuple[dict[str, Any], dict[str, Any]]:
        import torch

        return {"mean": torch.from_numpy(self.mean.copy())}, {"kind": "fake", "side": _FAKE_SIDE, "count": self._count}

    @classmethod
    def from_tensors(cls, tensors: dict[str, Any], description: dict[str, Any], device: str, log: FakeLog | None = None) -> FakePatchCore:
        if set(tensors) != {"mean"} or description.get("kind") != "fake":
            raise ValueError("not a fake PatchCore")
        mean = tensors["mean"].float().numpy()
        if mean.shape != (_FAKE_SIDE, _FAKE_SIDE):
            raise ValueError("wrong shape")
        return cls(mean, int(description["count"]), log)

    def close(self) -> None:
        self.closed = True


def fake_network(name: str, channels: int) -> Any:
    """A few convolutions at 1/8 resolution, upsampled back: learns bright/dark blobs."""
    import torch
    from torch import nn

    class FakeSegmentation(nn.Module):
        def __init__(self) -> None:
            super().__init__()
            self.pool = nn.AvgPool2d(8)
            self.body = nn.Sequential(
                nn.Conv2d(3, 8, 3, padding=1), nn.BatchNorm2d(8), nn.ReLU(), nn.Conv2d(8, channels, 1)
            )
            self.name = name

        def forward(self, x: torch.Tensor) -> torch.Tensor:
            logits = self.body(self.pool(x))
            return nn.functional.interpolate(logits, size=x.shape[-2:], mode="bilinear", align_corners=False)

    return FakeSegmentation()


def fake_factories(
    *,
    log: FakeLog | None = None,
    missing_weights: str | None = None,
    fail_in: Callable[[str], None] | None = None,
) -> Any:
    """ModelFactories with the fakes. ``missing_weights``: "backbone" or a network name whose
    weights are reported missing. ``fail_in(event)`` is called at each model event (to inject
    errors such as an out-of-memory)."""
    from licenta_ml.training.artifacts import ModelLoaders
    from licenta_ml.training.pipeline import ModelFactories
    from licenta_ml.training.segtrain import SegmentationRecipe

    def event(name: str) -> None:
        if fail_in is not None:
            fail_in(name)

    def load_backbone(device: str) -> FakeBackbone:
        event("load_backbone")
        if missing_weights == "backbone":
            raise WeightsMissingError()
        backbone = FakeBackbone(device)
        if log is not None:
            log.backbones.append(backbone)
        return backbone

    def fit_patchcore(images: Iterable[Rgb], backbone: Any, **kwargs: Any) -> FakePatchCore:
        event("fit_patchcore")
        return FakePatchCore.fit(images, backbone, log=log, **kwargs)

    def build_pretrained(name: str, channels: int) -> Any:
        event(f"build_{name}")
        if missing_weights == name:
            raise WeightsMissingError()
        return fake_network(name, channels)

    recipe = SegmentationRecipe(
        batch_size=4, learning_rate=1e-2, patience=1, min_epochs=1, ok_per_annotated=1, min_ok_per_epoch=4
    )
    return ModelFactories(
        load_backbone=load_backbone,
        fit_patchcore=fit_patchcore,
        build_pretrained=build_pretrained,
        loaders=ModelLoaders(
            load_backbone=load_backbone,
            patchcore_from_tensors=lambda t, d, device: FakePatchCore.from_tensors(t, d, device, log),
            build_segmentation=fake_network,
            describe_segmentation=lambda name: {"name": name, "kind": "fake", "layers": [3, 8]},
        ),
        weights_errors=(WeightsMissingError,),
        recipes={"segformer": recipe, "unetpp": recipe},
    )


class RecordingContext:
    """A ProgressSink that records every report and can cancel on a condition."""

    def __init__(self, cancel_when: Callable[[float, str | None], bool] | None = None) -> None:
        self.reports: list[tuple[float, str | None]] = []
        self.cancelled = False
        self._cancel_when = cancel_when
        self.stage: str | None = None

    def report(self, progress: float, stage: str | None = None) -> None:
        self.reports.append((progress, stage))
        if stage is not None:
            self.stage = stage
        if self._cancel_when is not None and self._cancel_when(progress, self.stage):
            self.cancelled = True

    def raise_if_cancelled(self) -> None:
        from licenta_ml.server.jobs import JobCancelledError

        if self.cancelled:
            raise JobCancelledError()

    @property
    def stages(self) -> list[str]:
        result: list[str] = []
        for _, stage in self.reports:
            if stage is not None and (not result or result[-1] != stage):
                result.append(stage)
        return result
