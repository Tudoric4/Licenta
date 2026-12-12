"""The images and masks of a training job (docs/antrenare.md, "Drumul unui job de antrenare" 1).

Every file is read through ``dataset_quality.imaging`` (the same rules as the evaluation: path
resolved again inside the data root, size limit, PNG only, exactly 512x512). A file that cannot
be read stops the job (``dataset_unreadable``).

Memory policy: 20000 decoded working copies would take 15 GiB, so a decoded copy is kept only
while the cache stays below ``DEFAULT_CACHE_BYTES`` (train images in ascending id order, then
the segmentation targets of the annotated ones); everything else is read again from disk each
time it is needed. Test images are never kept: they are read once at the start (to fail early
on a broken file) and once more by the frozen models at the end.

Every read that serves the models names its purpose and its fold, and an optional ``DataAudit``
sees it: this is how the tests prove that no test image and no image of the held-out fold ever
reaches a fitting function.
"""

from __future__ import annotations

from collections.abc import Callable, Iterator, Sequence
from dataclasses import dataclass, field
from pathlib import Path
from typing import TYPE_CHECKING, Any, Final, Protocol

import numpy as np
import numpy.typing as npt

from licenta_ml.dataset_quality import imaging
from licenta_ml.dataset_quality.types import WORK_SIZE

if TYPE_CHECKING:
    from licenta_ml.training.params import TrainingImage

DEFAULT_CACHE_BYTES: Final = 3 * 1024**3
"""About 3800 working copies. Beyond it the images are decoded again on every use: slower, but
the job fits on a laptop with 16 GB whatever the size of the dataset."""

IGNORE_INDEX: Final = 255
"""Target value of pixels the loss ignores (a type that is not active, or unknown)."""

IMAGE_BYTES: Final = WORK_SIZE * WORK_SIZE * 3
TARGET_BYTES: Final = WORK_SIZE * WORK_SIZE

# Purposes of a read. Those of TRAINING_PURPOSES feed something that is fitted.
PURPOSE_CHECK: Final = "check"
PURPOSE_PATCHCORE_FIT: Final = "patchcore_fit"
PURPOSE_SEGMENTATION_TRAIN: Final = "segmentation_train"
PURPOSE_SEGMENTATION_VALIDATION: Final = "segmentation_validation"
PURPOSE_META_FIT: Final = "meta_fit"
PURPOSE_STANDARDIZATION: Final = "standardization"
PURPOSE_THRESHOLD: Final = "threshold"
PURPOSE_PREDICT: Final = "predict"
PURPOSE_FUSION_CHOICE: Final = "fusion_choice"
"""A training mask compared with the out-of-fold maps to choose the fusion networks."""
PURPOSE_TEST: Final = "test"
TRAINING_PURPOSES: Final = frozenset(
    {
        PURPOSE_FUSION_CHOICE,
        PURPOSE_PATCHCORE_FIT,
        PURPOSE_SEGMENTATION_TRAIN,
        PURPOSE_SEGMENTATION_VALIDATION,
        PURPOSE_META_FIT,
        PURPOSE_STANDARDIZATION,
        PURPOSE_THRESHOLD,
    }
)


class DataAudit(Protocol):
    """Sees every hand-over of images (or of their predictions) to a model or a fitting step.

    ``fold`` is the held-out part of a cross-validation run, or None for the final models.
    ``run`` names what receives the data (``patchcore``, ``segformer``, ``unetpp``, ``meta``).
    """

    def record(self, purpose: str, run: str, fold: int | None, ids: Sequence[int]) -> None: ...


class DatasetUnreadableError(Exception):
    """An image or a mask is missing or not the expected file. No path in the message."""

    def __init__(self) -> None:
        super().__init__("dataset unreadable")


@dataclass(frozen=True, slots=True)
class ImageInfo:
    """What the first reading learnt about one image."""

    entry: TrainingImage
    mask_classes: frozenset[int] = frozenset()
    """Class indexes present in the mask (0 excluded); empty without a mask."""

    @property
    def label_value(self) -> int:
        return 1 if self.entry.label == "defect" else 0


@dataclass
class ImageStore:
    root: Path
    entries: Sequence[TrainingImage]
    active_classes: Sequence[int]
    cache_bytes: int = DEFAULT_CACHE_BYTES
    audit: DataAudit | None = None
    check_cancelled: Callable[[], None] = lambda: None
    info: dict[int, ImageInfo] = field(default_factory=dict)
    _by_id: dict[int, TrainingImage] = field(default_factory=dict)
    _images: dict[int, npt.NDArray[np.uint8]] = field(default_factory=dict)
    _targets: dict[int, npt.NDArray[np.uint8]] = field(default_factory=dict)
    _cached_bytes: int = 0
    _lut: npt.NDArray[np.uint8] = field(default_factory=lambda: np.zeros(0, dtype=np.uint8))

    def __post_init__(self) -> None:
        self._by_id = {entry.id: entry for entry in self.entries}
        lut = np.full(256, IGNORE_INDEX, dtype=np.uint8)
        lut[0] = 0
        for channel, class_index in enumerate(self.active_classes, start=1):
            lut[class_index] = channel
        self._lut = lut

    # ---- first reading ---------------------------------------------------------------------

    def read_all(self, progress: Callable[[float], None]) -> None:
        """Reads every image and mask once (train, then test, each by id); fills ``info`` and
        the cache. Raises DatasetUnreadableError on the first file that cannot be read."""
        ordered = sorted(self.entries, key=lambda e: (e.split != "train", e.id))
        total = max(1, len(ordered))
        for done, entry in enumerate(ordered):
            self.check_cancelled()
            image = self._load_image(entry)
            mask = self._load_mask(entry) if entry.mask_path is not None else None
            classes: frozenset[int] = frozenset()
            if mask is not None:
                present = np.flatnonzero(np.bincount(mask.ravel(), minlength=256))
                classes = frozenset(int(c) for c in present if c != 0)
            self.info[entry.id] = ImageInfo(entry, classes)
            if entry.split == "train":
                self._keep(self._images, entry.id, image)
            del image, mask
            progress((done + 1) / total)
        # Targets of the annotated train images, while room is left.
        for entry in sorted(self.entries, key=lambda e: e.id):
            if entry.split == "train" and self.is_annotated(entry.id) and self._has_room(TARGET_BYTES):
                self.check_cancelled()
                self._targets[entry.id] = self._target_from_disk(entry)
                self._cached_bytes += TARGET_BYTES

    def is_annotated(self, image_id: int) -> bool:
        """A defect image whose mask contains at least one active type (usable by the
        segmentation). A mask with only inactive types says nothing about where the active
        defects are, so such an image is treated like one without a mask."""
        info = self.info[image_id]
        return info.entry.label == "defect" and any(c in self.active_classes for c in info.mask_classes)

    # ---- reads for the models --------------------------------------------------------------

    def images(self, ids: Sequence[int], purpose: str, run: str, fold: int | None) -> npt.NDArray[np.uint8]:
        """(N, 512, 512, 3) RGB uint8, in the order of ``ids``."""
        self._record(purpose, run, fold, ids)
        out = np.empty((len(ids), WORK_SIZE, WORK_SIZE, 3), dtype=np.uint8)
        for row, image_id in enumerate(ids):
            self.check_cancelled()
            cached = self._images.get(image_id)
            out[row] = cached if cached is not None else self._load_image(self._by_id[image_id])
        return out

    def iter_images(
        self, ids: Sequence[int], purpose: str, run: str, fold: int | None
    ) -> Iterator[npt.NDArray[np.uint8]]:
        """One image at a time (for fitting a memory bank without holding every image)."""
        for image_id in ids:
            yield self.images([image_id], purpose, run, fold)[0]

    def targets(self, ids: Sequence[int], purpose: str, run: str, fold: int | None) -> npt.NDArray[np.uint8]:
        """(N, 512, 512) segmentation targets: channel numbers, IGNORE_INDEX for pixels of a type
        that is not active. An OK image is all background."""
        self._record(purpose, run, fold, ids)
        out = np.zeros((len(ids), WORK_SIZE, WORK_SIZE), dtype=np.uint8)
        for row, image_id in enumerate(ids):
            self.check_cancelled()
            entry = self._by_id[image_id]
            if entry.label == "ok":
                continue
            if not self.is_annotated(image_id):
                raise ValueError("no segmentation target for this image")
            cached = self._targets.get(image_id)
            out[row] = cached if cached is not None else self._target_from_disk(entry)
        return out

    def truth(self, image_id: int, run: str) -> npt.NDArray[np.uint8] | None:
        """The mask in class indexes for the test measurements: zeros for an OK image, None for
        a defect image without a mask."""
        self._record(PURPOSE_TEST, run, None, (image_id,))
        return self._class_truth(image_id)

    def fusion_truth(self, image_id: int) -> npt.NDArray[np.uint8] | None:
        """The same as ``truth``, for a training image whose out-of-fold maps choose the fusion
        networks (recorded without a fold, like the threshold: the choice uses every fold)."""
        self._record(PURPOSE_FUSION_CHOICE, "fusion", None, (image_id,))
        return self._class_truth(image_id)

    def _class_truth(self, image_id: int) -> npt.NDArray[np.uint8] | None:
        entry = self._by_id[image_id]
        if entry.label == "ok":
            return np.zeros((WORK_SIZE, WORK_SIZE), dtype=np.uint8)
        if entry.mask_path is None:
            return None
        self.check_cancelled()
        return self._load_mask(entry)

    def release(self) -> None:
        self._images.clear()
        self._targets.clear()
        self._cached_bytes = 0

    # ---- internals -------------------------------------------------------------------------

    def _record(self, purpose: str, run: str, fold: int | None, ids: Sequence[int]) -> None:
        if self.audit is not None:
            self.audit.record(purpose, run, fold, tuple(ids))

    def _has_room(self, size: int) -> bool:
        return self._cached_bytes + size <= self.cache_bytes

    def _keep(self, cache: dict[int, Any], image_id: int, array: npt.NDArray[np.uint8]) -> None:
        if self._has_room(array.nbytes):
            cache[image_id] = array
            self._cached_bytes += array.nbytes

    def _target_from_disk(self, entry: TrainingImage) -> npt.NDArray[np.uint8]:
        return self._lut[self._load_mask(entry)]

    def _load_image(self, entry: TrainingImage) -> npt.NDArray[np.uint8]:
        try:
            # Looked up on the module at each call, so tests can watch or slow the reads.
            return imaging.load_work_image(self.root, entry.path)
        except imaging.UnreadableFileError as error:
            raise DatasetUnreadableError() from error

    def _load_mask(self, entry: TrainingImage) -> npt.NDArray[np.uint8]:
        if entry.mask_path is None:  # pragma: no cover (callers check)
            raise ValueError("no mask")
        try:
            return imaging.load_mask(self.root, entry.mask_path)
        except imaging.UnreadableFileError as error:
            raise DatasetUnreadableError() from error


# ---- tensors and augmentation (PyTorch) ------------------------------------------------------


def to_input(torch: Any, images: npt.NDArray[np.uint8], device: str, mean: Sequence[float], std: Sequence[float]) -> Any:
    """uint8 (N, H, W, 3) -> float32 (N, 3, H, W) normalised, contiguous (default layout)."""
    batch = torch.from_numpy(np.ascontiguousarray(images)).to(device=device)
    batch = batch.permute(0, 3, 1, 2).float().div_(255.0)
    mean_t = torch.tensor(tuple(mean), device=device, dtype=torch.float32).view(1, 3, 1, 1)
    std_t = torch.tensor(tuple(std), device=device, dtype=torch.float32).view(1, 3, 1, 1)
    return ((batch - mean_t) / std_t).contiguous()


@dataclass(frozen=True, slots=True)
class Augmentation:
    """Light, label-preserving changes for industrial pictures (one draw per image)."""

    flip_probability: float = 0.5
    """Horizontal and vertical flips, each independently: products rarely have a fixed side."""
    max_rotation_degrees: float = 10.0
    max_shift: float = 0.04
    """Fraction of the side."""
    max_scale_change: float = 0.05
    max_brightness: float = 0.08
    """Added to [0, 1] pixels before normalisation."""
    max_contrast_change: float = 0.10


DEFAULT_AUGMENTATION: Final = Augmentation()


def augment(
    torch: Any,
    images: npt.NDArray[np.uint8],
    targets: npt.NDArray[np.uint8],
    generator: Any,
    device: str,
    augmentation: Augmentation = DEFAULT_AUGMENTATION,
) -> tuple[Any, Any]:
    """Returns (float images in [0, 1], (N, 3, H, W)), (long targets, (N, H, W)) on ``device``.

    Every random number comes from ``generator`` (a CPU ``torch.Generator``), so the same seed
    gives the same augmentation. Geometry: the image is resampled bilinearly, the target by
    nearest neighbour; what enters from outside the picture is black and background, like the
    padding of a working copy.
    """
    functional = torch.nn.functional
    n = images.shape[0]
    x = torch.from_numpy(np.ascontiguousarray(images)).to(device=device).permute(0, 3, 1, 2).float().div_(255.0)
    y = torch.from_numpy(np.ascontiguousarray(targets)).to(device=device).float().unsqueeze(1)

    def uniform(low: float, high: float) -> Any:
        return (torch.rand(n, generator=generator) * (high - low) + low).to(device)

    # Photometric first, so the black that enters with the geometry stays black.
    contrast = uniform(1 - augmentation.max_contrast_change, 1 + augmentation.max_contrast_change).view(n, 1, 1, 1)
    brightness = uniform(-augmentation.max_brightness, augmentation.max_brightness).view(n, 1, 1, 1)
    mean = x.mean(dim=(1, 2, 3), keepdim=True)
    x = ((x - mean) * contrast + mean + brightness).clamp_(0.0, 1.0)

    flip_h = (torch.rand(n, generator=generator) < augmentation.flip_probability).to(device)
    flip_v = (torch.rand(n, generator=generator) < augmentation.flip_probability).to(device)
    angle = uniform(-augmentation.max_rotation_degrees, augmentation.max_rotation_degrees) * (np.pi / 180.0)
    scale = uniform(1 - augmentation.max_scale_change, 1 + augmentation.max_scale_change)
    shift_x = uniform(-augmentation.max_shift, augmentation.max_shift) * 2.0
    shift_y = uniform(-augmentation.max_shift, augmentation.max_shift) * 2.0
    # Flips folded into the affine map: x -> -x mirrors horizontally in normalised coordinates.
    sign_x = torch.where(flip_h, -1.0, 1.0)
    sign_y = torch.where(flip_v, -1.0, 1.0)
    cos = torch.cos(angle) / scale
    sin = torch.sin(angle) / scale
    theta = torch.stack(
        (
            torch.stack((cos * sign_x, -sin * sign_y, shift_x), dim=1),
            torch.stack((sin * sign_x, cos * sign_y, shift_y), dim=1),
        ),
        dim=1,
    )
    grid = functional.affine_grid(theta, list(x.shape), align_corners=False)
    x = functional.grid_sample(x, grid, mode="bilinear", padding_mode="zeros", align_corners=False)
    y = functional.grid_sample(y, grid, mode="nearest", padding_mode="zeros", align_corners=False)
    return x, y.squeeze(1).round_().long()


def normalize(torch: Any, x: Any, mean: Sequence[float], std: Sequence[float], device: str) -> Any:
    """[0, 1] images -> normalised network input (default memory layout, see segtrain)."""
    mean_t = torch.tensor(tuple(mean), device=device, dtype=torch.float32).view(1, 3, 1, 1)
    std_t = torch.tensor(tuple(std), device=device, dtype=torch.float32).view(1, 3, 1, 1)
    return ((x - mean_t) / std_t).contiguous()
