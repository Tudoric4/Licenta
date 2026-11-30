"""Quantity checks (docs/evaluare-dataset.md, "Cantitate"). Pure: no file access."""

from __future__ import annotations

import math
from collections.abc import Sequence
from dataclasses import dataclass
from typing import Final

from licenta_ml.dataset_quality.types import (
    DefectTypeEntry,
    Finding,
    GroupResult,
    ImageStats,
    Severity,
    Thresholds,
)

IMBALANCE_FACTOR: Final = 5
"""A defect type with more than this many times the pictures of another one is an imbalance."""

ACCURACY_SCALE: Final = 1000
RULE_OF_THREE: Final = 3


@dataclass(frozen=True, slots=True)
class DefectTypeCounts:
    """Pictures whose mask contains one defect type (inside the content rectangle)."""

    class_index: int
    images: int
    train: int
    test: int


def count_defect_types(
    stats: Sequence[ImageStats], defect_types: Sequence[DefectTypeEntry]
) -> list[DefectTypeCounts]:
    """One entry per received defect type, in class index order. Only readable masks count."""
    train: dict[int, int] = {}
    test: dict[int, int] = {}
    for item in stats:
        if item.mask_readable is not True:
            continue
        target = train if item.entry.split == "train" else test
        for class_index, pixels in item.mask_classes.items():
            if pixels > 0:
                target[class_index] = target.get(class_index, 0) + 1
    result = []
    for defect_type in sorted(defect_types, key=lambda entry: entry.class_index):
        in_train = train.get(defect_type.class_index, 0)
        in_test = test.get(defect_type.class_index, 0)
        result.append(
            DefectTypeCounts(defect_type.class_index, in_train + in_test, in_train, in_test)
        )
    return result


def supported_permille(test_images: int) -> int:
    """Accuracy (per mille) that ``test_images`` error-free pictures can support (rule of three)."""
    if test_images <= 0:
        return 0
    return max(0, ACCURACY_SCALE - math.ceil(RULE_OF_THREE * ACCURACY_SCALE / test_images))


def check_quantity(
    stats: Sequence[ImageStats],
    thresholds: Thresholds,
    defect_types: Sequence[DefectTypeEntry],
) -> GroupResult:
    findings: list[Finding] = []
    entries = [item.entry for item in stats]
    ok_count = sum(1 for entry in entries if entry.label == "ok")
    ok_test = sum(1 for entry in entries if entry.label == "ok" and entry.split == "test")
    defect_count = sum(1 for entry in entries if entry.label == "defect")
    defect_test = sum(
        1 for entry in entries if entry.label == "defect" and entry.split == "test"
    )
    test_count = sum(1 for entry in entries if entry.split == "test")

    if ok_count < thresholds.min_ok_images:
        findings.append(
            _shortfall("too_few_ok_images", "error", ok_count, thresholds.min_ok_images)
        )

    active = [entry for entry in defect_types if entry.active]
    if not active:
        findings.append(Finding(code="no_defect_types", group="quantity", severity="error"))
    counts = count_defect_types(stats, active)
    for item in counts:
        if item.images < thresholds.min_images_per_defect_type:
            findings.append(
                _shortfall(
                    "too_few_defect_images",
                    "error",
                    item.images,
                    thresholds.min_images_per_defect_type,
                    class_index=item.class_index,
                )
            )

    if ok_count > 0 and ok_test == 0:
        findings.append(Finding(code="no_ok_in_test", group="quantity", severity="error"))
    if defect_count > 0 and defect_test == 0:
        findings.append(Finding(code="no_defect_in_test", group="quantity", severity="error"))
    for item in counts:
        if item.images > 0 and item.test == 0:
            findings.append(
                Finding(
                    code="defect_type_not_in_test",
                    group="quantity",
                    severity="warning",
                    class_index=item.class_index,
                )
            )

    if test_count < thresholds.min_test_images:
        shortfall = _shortfall(
            "test_set_too_small", "warning", test_count, thresholds.min_test_images
        )
        findings.append(
            Finding(
                code=shortfall.code,
                group="quantity",
                severity="warning",
                values={**shortfall.values, "supported_permille": supported_permille(test_count)},
            )
        )

    unannotated = tuple(
        entry.id for entry in entries if entry.label == "defect" and entry.mask_path is None
    )
    if unannotated:
        findings.append(
            Finding(
                code="unannotated_defect_images",
                group="quantity",
                severity="warning",
                values={"count": len(unannotated)},
                image_ids=tuple(sorted(unannotated)),
            )
        )

    present = [item for item in counts if item.images > 0]
    if len(present) >= 2:
        # Ties go to the lowest class index, so the finding is the same on every run.
        largest = min(present, key=lambda item: (-item.images, item.class_index))
        smallest = min(present, key=lambda item: (item.images, item.class_index))
        if largest.images > IMBALANCE_FACTOR * smallest.images:
            findings.append(
                Finding(
                    code="defect_type_imbalance",
                    group="quantity",
                    severity="warning",
                    values={
                        "largest": largest.images,
                        "smallest": smallest.images,
                        "largest_class_index": largest.class_index,
                        "smallest_class_index": smallest.class_index,
                    },
                )
            )

    score = quantity_score(ok_count, [item.images for item in counts], test_count, thresholds)
    return GroupResult(
        name="quantity",
        status="done",
        score=score,
        findings=tuple(findings),
        problem_image_ids=frozenset(unannotated),
    )


def quantity_score(
    ok_count: int, defect_type_images: Sequence[int], test_count: int, thresholds: Thresholds
) -> int:
    """Mean of ``min(1, have / need)`` over: OK pictures, each active defect type (a single 0
    when there is none) and the test set; as 0-100."""
    ratios = [_ratio(ok_count, thresholds.min_ok_images)]
    if defect_type_images:
        ratios.extend(
            _ratio(have, thresholds.min_images_per_defect_type) for have in defect_type_images
        )
    else:
        ratios.append(0.0)
    ratios.append(_ratio(test_count, thresholds.min_test_images))
    return round_half_up(100.0 * sum(ratios) / len(ratios))


def round_half_up(value: float) -> int:
    """Rounding of a non-negative score; .5 goes up (as in the application), not to even."""
    return int(math.floor(value + 0.5))


def _ratio(have: int, need: int) -> float:
    return min(1.0, have / need)


def _shortfall(
    code: str, severity: Severity, have: int, need: int, *, class_index: int | None = None
) -> Finding:
    return Finding(
        code=code,
        group="quantity",
        severity=severity,
        values={"have": have, "need": need, "missing": need - have},
        class_index=class_index,
    )
