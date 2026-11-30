"""Procedural pictures and datasets for the diversity / estimate tests (no real photos needed).

A "product" is a regular woven texture; its pictures differ by position, lighting and sensor
noise. A defect is a dark blob or a bright scratch painted on it.
"""

from __future__ import annotations

import io
import uuid
from collections.abc import Sequence
from pathlib import Path

import numpy as np
import numpy.typing as npt
from PIL import Image, ImageFilter

from licenta_ml.dataset_quality.types import ImageEntry, Label, Split

SIZE = 512
PROJECT_KEY = "0f8fad5bd9cb469fa16570867728950e"


def texture(
    seed: int,
    *,
    product: int = 0,
    shift: tuple[float, float] | None = None,
    variation: float = 1.0,
) -> npt.NDArray[np.uint8]:
    """One picture of product ``product``. ``seed`` drives position, light and noise.

    ``variation`` scales how much two pictures of the same product differ (0 = identical).
    """
    generator = np.random.default_rng((product, seed))
    params = np.random.default_rng((product, 999_999))
    period = params.uniform(14, 40, size=2)
    angle = params.uniform(0, np.pi)
    base_colour = params.uniform(60, 200, size=3)
    accent = params.uniform(-60, 60, size=3)
    dx, dy = shift if shift is not None else generator.uniform(-12, 12, size=2) * variation
    yy, xx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)
    u = (xx + dx) * np.cos(angle) + (yy + dy) * np.sin(angle)
    v = -(xx + dx) * np.sin(angle) + (yy + dy) * np.cos(angle)
    weave = np.sin(2 * np.pi * u / period[0]) * np.sin(2 * np.pi * v / period[1])
    light = 1.0 + variation * generator.uniform(-0.12, 0.12)
    gradient = 1.0 + variation * generator.uniform(-0.15, 0.15) * (xx / SIZE - 0.5)
    noise = generator.normal(0.0, 6.0 * max(variation, 0.05), size=(SIZE, SIZE, 1))
    picture = (base_colour + accent * weave[..., None]) * (light * gradient)[..., None] + noise
    return np.clip(picture, 0, 255).astype(np.uint8)


def scene(seed: int, *, product: int = 0, variation: float = 1.0) -> npt.NDArray[np.uint8]:
    """A part on a plain background: position, rotation and light change from shot to shot.

    Unlike ``texture`` (statistically the same everywhere), moving the part changes what the
    network sees, as with real photos of one product.
    """
    from PIL import ImageDraw  # noqa: PLC0415

    generator = np.random.default_rng((product, seed, 1))
    params = np.random.default_rng((product, 888_888))
    background = tuple(int(c) for c in params.integers(30, 90, size=3))
    body = tuple(int(c) for c in params.integers(120, 230, size=3))
    detail = tuple(int(c) for c in params.integers(0, 255, size=3))
    width, height = (int(v) for v in params.integers(180, 300, size=2))
    holes = params.integers(2, 6)
    canvas = Image.new("RGB", (SIZE, SIZE), background)
    part = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    draw = ImageDraw.Draw(part)
    draw.rounded_rectangle((0, 0, width - 1, height - 1), radius=24, fill=(*body, 255))
    for hole in range(int(holes)):
        hx = int(width * (hole + 1) / (holes + 1))
        draw.ellipse((hx - 12, height // 3 - 12, hx + 12, height // 3 + 12), fill=(*background, 255))
    for stripe in range(4):
        y = int(height * 0.6) + stripe * 10
        draw.rectangle((24, y, width - 24, y + 4), fill=(*detail, 255))
    rotated = part.rotate(float(generator.uniform(-20, 20) * variation), expand=True, resample=Image.BICUBIC)
    offset = generator.uniform(-60, 60, size=2) * variation
    x = int((SIZE - rotated.width) / 2 + offset[0])
    y = int((SIZE - rotated.height) / 2 + offset[1])
    canvas.paste(rotated, (x, y), rotated)
    light = 1.0 + variation * generator.uniform(-0.15, 0.15)
    noise = generator.normal(0.0, 4.0, size=(SIZE, SIZE, 1))
    picture = np.asarray(canvas, dtype=np.float32) * light + noise
    return np.clip(picture, 0, 255).astype(np.uint8)


def add_blob(
    picture: npt.NDArray[np.uint8], seed: int, radius: int = 28, strength: float = 0.75
) -> npt.NDArray[np.uint8]:
    generator = np.random.default_rng((7, seed))
    cx, cy = generator.integers(80, SIZE - 80, size=2)
    yy, xx = np.mgrid[0:SIZE, 0:SIZE]
    inside = (xx - cx) ** 2 + (yy - cy) ** 2 <= radius**2
    out = picture.copy()
    out[inside] = (out[inside] * (1.0 - strength)).astype(np.uint8)
    return out


def add_scratch(picture: npt.NDArray[np.uint8], seed: int, width: int = 5) -> npt.NDArray[np.uint8]:
    generator = np.random.default_rng((8, seed))
    x0, y0, x1, y1 = generator.integers(60, SIZE - 60, size=4)
    yy, xx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)
    length = max(1.0, float(np.hypot(x1 - x0, y1 - y0)))
    t = np.clip(((xx - x0) * (x1 - x0) + (yy - y0) * (y1 - y0)) / length**2, 0, 1)
    distance = np.hypot(xx - (x0 + t * (x1 - x0)), yy - (y0 + t * (y1 - y0)))
    out = picture.copy()
    out[distance <= width / 2] = 250
    return out


def blur(picture: npt.NDArray[np.uint8], radius: float = 0.8) -> npt.NDArray[np.uint8]:
    with Image.fromarray(picture) as image:
        return np.asarray(image.filter(ImageFilter.GaussianBlur(radius)))


def jpeg_roundtrip(picture: npt.NDArray[np.uint8], quality: int = 90) -> npt.NDArray[np.uint8]:
    buffer = io.BytesIO()
    with Image.fromarray(picture) as image:
        image.save(buffer, format="JPEG", quality=quality)
    buffer.seek(0)
    with Image.open(buffer) as decoded:
        return np.asarray(decoded.convert("RGB"))


def roll(picture: npt.NDArray[np.uint8], dx: int, dy: int) -> npt.NDArray[np.uint8]:
    return np.roll(picture, (dy, dx), axis=(0, 1))


class DatasetWriter:
    """Writes working copies under ``root`` and builds the matching ``ImageEntry`` list."""

    def __init__(self, root: Path) -> None:
        self.root = root
        self.entries: list[ImageEntry] = []
        self.pictures: dict[int, bytes] = {}
        """id -> raw RGB bytes of the picture (lets fakes map an array back to its id)."""
        (root / "projects" / PROJECT_KEY / "work").mkdir(parents=True, exist_ok=True)

    def add(
        self,
        picture: npt.NDArray[np.uint8],
        label: Label,
        split: Split,
        content: tuple[int, int, int, int] = (0, 0, SIZE, SIZE),
    ) -> ImageEntry:
        image_id = len(self.entries) + 1
        relative = f"projects/{PROJECT_KEY}/work/{uuid.UUID(int=image_id).hex}.png"
        with Image.fromarray(picture) as image:
            image.save(self.root / relative, format="PNG", compress_level=1)
        x, y, width, height = content
        self.pictures[image_id] = np.ascontiguousarray(picture[y : y + height, x : x + width]).tobytes()
        entry = ImageEntry(
            id=image_id,
            path=relative,
            label=label,
            split=split,
            mask_path=None,
            source_width=SIZE,
            source_height=SIZE,
            content=content,
        )
        self.entries.append(entry)
        return entry

    @property
    def ids(self) -> frozenset[int]:
        return frozenset(e.id for e in self.entries)


def build_dataset(
    root: Path,
    *,
    ok_train: int,
    ok_test: int = 0,
    defect_train: int = 0,
    defect_test: int = 0,
    variation: float = 1.0,
    defect: str = "blob",
    kind: str = "texture",
    blob_radius: int = 28,
    blob_strength: float = 0.75,
    seed_offset: int = 0,
) -> DatasetWriter:
    """A dataset of one product: OK pictures and pictures with a blob / scratch / nothing."""
    writer = DatasetWriter(root)
    seed = seed_offset * 100_000

    def picture_of(index: int) -> npt.NDArray[np.uint8]:
        if kind == "scene":
            return scene(index, variation=variation)
        return texture(index, variation=variation)

    def defect_picture(index: int) -> npt.NDArray[np.uint8]:
        picture = picture_of(seed + 50_000 + index)
        if defect == "blob":
            return add_blob(picture, index, blob_radius, blob_strength)
        if defect == "scratch":
            return add_scratch(picture, index)
        return picture  # "none": a defect label on a picture identical in kind to the OK ones

    for index in range(ok_train):
        writer.add(picture_of(seed + index), "ok", "train")
    for index in range(ok_test):
        writer.add(picture_of(seed + 20_000 + index), "ok", "test")
    for index in range(defect_train):
        writer.add(defect_picture(index), "defect", "train")
    for index in range(defect_test):
        writer.add(defect_picture(10_000 + index), "defect", "test")
    return writer


class RecordingProgress:
    """A ProgressSink that records stages and can cancel after a given number of checks."""

    def __init__(self, cancel_after: int | None = None) -> None:
        self.values: list[float] = []
        self.stages: list[str] = []
        self.checks = 0
        self.cancel_after = cancel_after

    def report(self, progress: float, stage: str | None = None) -> None:
        self.values.append(progress)
        if stage is not None:
            self.stages.append(stage)

    def raise_if_cancelled(self) -> None:
        self.checks += 1
        if self.cancel_after is not None and self.checks > self.cancel_after:
            from licenta_ml.server.jobs import JobCancelledError  # noqa: PLC0415

            raise JobCancelledError()


def entries_by_id(entries: Sequence[ImageEntry]) -> dict[int, ImageEntry]:
    return {e.id: e for e in entries}
