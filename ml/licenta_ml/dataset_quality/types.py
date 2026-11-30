"""Types shared by every part of the dataset evaluation (docs/evaluare-dataset.md).

Nothing here imports PyTorch: the quantity and quality checks must work without it.
"""

from __future__ import annotations

from collections.abc import Mapping
from dataclasses import dataclass, field
from typing import Final, Literal, Protocol

import numpy as np
import numpy.typing as npt

WORK_SIZE: Final = 512
"""Side of the square working copy and of every mask."""

MAX_REPORTED_IMAGES: Final = 200
"""Most image ids one finding carries in the report; ``image_count`` has the real number."""

Label = Literal["ok", "defect"]
Split = Literal["train", "test"]
Severity = Literal["error", "warning", "info"]
GroupName = Literal["quantity", "quality", "diversity", "estimate"]
FindingGroup = Literal["quantity", "quality", "diversity", "estimate", "environment"]
SkipReason = Literal["torch_unavailable", "backbone_unavailable", "not_enough_data"]
Verdict = Literal["red", "yellow", "green"]

GROUP_ORDER: Final[tuple[GroupName, ...]] = ("quantity", "quality", "diversity", "estimate")
FINDING_GROUP_ORDER: Final[tuple[FindingGroup, ...]] = (*GROUP_ORDER, "environment")
SEVERITY_ORDER: Final[tuple[Severity, ...]] = ("error", "warning", "info")


@dataclass(frozen=True, slots=True)
class Thresholds:
    min_ok_images: int
    min_images_per_defect_type: int
    min_test_images: int
    target_permille: int

    @property
    def target(self) -> float:
        """The project's target as a fraction (0.99 for 990)."""
        return self.target_permille / 1000.0


@dataclass(frozen=True, slots=True)
class DefectTypeEntry:
    class_index: int
    active: bool


@dataclass(frozen=True, slots=True)
class ImageEntry:
    """One image of the job parameters, already validated."""

    id: int
    path: str
    label: Label
    split: Split
    mask_path: str | None
    source_width: int
    source_height: int
    content: tuple[int, int, int, int]
    """(x, y, width, height) of the picture inside the 512x512 working copy."""
    group: int = 0
    """Near-duplicate group given by the application (images of one group are the same picture
    saved again, and always share the train or the test part). 0: a group of its own."""


@dataclass(slots=True)
class ImageStats:
    """What reading one image (and its mask) produced. Pixel statistics cover ``content`` only."""

    entry: ImageEntry
    readable: bool = False
    sharpness: float | None = None
    """Variance of the 4-neighbour Laplacian of the grey picture."""
    brightness: float | None = None
    """Mean grey level, 0-255."""
    dhash: int | None = None
    """64-bit difference hash of the content."""
    thumbnail: npt.NDArray[np.uint8] | None = None
    """32x32 grey thumbnail of the content, for confirming near-duplicates."""
    mask_readable: bool | None = None
    """None when the image has no mask path."""
    mask_classes: Mapping[int, int] = field(default_factory=dict)
    """Class index -> marked pixels inside the content (zero excluded)."""

    @property
    def mask_pixels(self) -> int:
        return sum(self.mask_classes.values())


@dataclass(frozen=True, slots=True)
class Finding:
    code: str
    group: FindingGroup
    severity: Severity
    values: Mapping[str, int] = field(default_factory=dict)
    class_index: int | None = None
    image_ids: tuple[int, ...] = ()
    """Every image the finding is about; the report keeps the first MAX_REPORTED_IMAGES."""


@dataclass(frozen=True, slots=True)
class GroupResult:
    name: GroupName
    status: Literal["done", "skipped"]
    score: int | None = None
    reason: SkipReason | None = None
    findings: tuple[Finding, ...] = ()
    problem_image_ids: frozenset[int] = frozenset()
    """Images with at least one error or warning of this group (used by the quality score)."""
    estimate: Mapping[str, object] | None = None
    """Only for the estimate group: the ``estimate`` object of the report."""

    @staticmethod
    def skipped(name: GroupName, reason: SkipReason) -> GroupResult:
        return GroupResult(name=name, status="skipped", reason=reason)


class ProgressSink(Protocol):
    """What a check needs from the running job (``JobContext`` satisfies it)."""

    def report(self, progress: float, stage: str | None = None) -> None: ...

    def raise_if_cancelled(self) -> None: ...


class ScaledProgress:
    """Maps the 0-1 progress of one phase onto a slice of the job's progress."""

    def __init__(self, sink: ProgressSink, start: float, end: float) -> None:
        self._sink = sink
        self._start = start
        self._span = end - start

    def report(self, progress: float, stage: str | None = None) -> None:
        clamped = min(1.0, max(0.0, progress))
        self._sink.report(self._start + self._span * clamped, stage)

    def raise_if_cancelled(self) -> None:
        self._sink.raise_if_cancelled()
