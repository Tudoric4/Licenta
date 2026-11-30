"""Quantity checks on hand-built statistics: each code triggered and not triggered."""

from __future__ import annotations

from collections.abc import Sequence

import pytest

from dq_synthetic import ACTIVE_1, THRESHOLDS, codes, finding_of, stats
from licenta_ml.dataset_quality.quantity import (
    check_quantity,
    count_defect_types,
    quantity_score,
    supported_permille,
)
from licenta_ml.dataset_quality.types import DefectTypeEntry, ImageStats, Thresholds


def healthy() -> list[ImageStats]:
    """Meets SMALL thresholds: 4 OK (2 test), 2 defects of type 1 (1 test), 5 test in total."""
    return [
        stats(1),
        stats(2),
        stats(3, split="test"),
        stats(4, split="test"),
        stats(5, label="defect", mask={1: 300}),
        stats(6, label="defect", split="test", mask={1: 200}),
        stats(7, split="test"),
        stats(8, split="test"),
    ]


def test_healthy_dataset_has_no_quantity_finding() -> None:
    result = check_quantity(healthy(), THRESHOLDS, ACTIVE_1)
    assert result.name == "quantity" and result.status == "done"
    assert result.findings == ()
    assert result.score == 100
    assert result.problem_image_ids == frozenset()


# ---- too_few_ok_images ---------------------------------------------------------------------


def test_too_few_ok_images() -> None:
    data = [item for item in healthy() if item.entry.id not in (1, 2, 7)]  # 3 OK left
    result = check_quantity(data, THRESHOLDS, ACTIVE_1)
    finding = finding_of(result, "too_few_ok_images")
    assert finding.severity == "error" and finding.group == "quantity"
    assert dict(finding.values) == {"have": 3, "need": 4, "missing": 1}
    assert finding.image_ids == () and finding.class_index is None


def test_exactly_enough_ok_images() -> None:
    data = [item for item in healthy() if item.entry.id not in (7, 8)]  # 4 OK exactly
    assert "too_few_ok_images" not in codes(check_quantity(data, THRESHOLDS, ACTIVE_1))


def test_unreadable_ok_images_still_count_as_ok() -> None:
    data = healthy()
    data[0] = stats(1, readable=False)
    assert "too_few_ok_images" not in codes(check_quantity(data, THRESHOLDS, ACTIVE_1))


# ---- no_defect_types -----------------------------------------------------------------------


@pytest.mark.parametrize("types", [(), (DefectTypeEntry(1, False),)], ids=["none", "inactive"])
def test_no_defect_types(types: Sequence[DefectTypeEntry]) -> None:
    result = check_quantity(healthy(), THRESHOLDS, types)
    finding = finding_of(result, "no_defect_types")
    assert finding.severity == "error" and dict(finding.values) == {}
    assert "too_few_defect_images" not in codes(result)


def test_one_active_type_is_enough() -> None:
    types = (DefectTypeEntry(1, True), DefectTypeEntry(2, False))
    assert "no_defect_types" not in codes(check_quantity(healthy(), THRESHOLDS, types))


# ---- too_few_defect_images -----------------------------------------------------------------


def test_too_few_defect_images_per_type() -> None:
    types = (DefectTypeEntry(1, True), DefectTypeEntry(2, True), DefectTypeEntry(3, False))
    data = healthy() + [stats(9, label="defect", split="test", mask={2: 50, 3: 5})]
    result = check_quantity(data, THRESHOLDS, types)
    finding = finding_of(result, "too_few_defect_images", class_index=2)
    assert finding.severity == "error"
    assert dict(finding.values) == {"have": 1, "need": 2, "missing": 1}
    # Type 1 has 2 images; inactive type 3 is never checked.
    assert [f.class_index for f in result.findings if f.code == "too_few_defect_images"] == [2]


def test_defect_images_are_counted_from_masks_not_labels() -> None:
    data = healthy()
    # An unreadable mask, an empty mask and a defect without mask do not count for type 1.
    data[4] = stats(5, label="defect", mask="unreadable")
    data.append(stats(9, label="defect", mask={}))
    data.append(stats(10, label="defect"))
    finding = finding_of(check_quantity(data, THRESHOLDS, ACTIVE_1), "too_few_defect_images", 1)
    assert dict(finding.values) == {"have": 1, "need": 2, "missing": 1}


def test_type_with_zero_images_is_reported() -> None:
    types = (DefectTypeEntry(1, True), DefectTypeEntry(4, True))
    finding = finding_of(check_quantity(healthy(), THRESHOLDS, types), "too_few_defect_images", 4)
    assert dict(finding.values) == {"have": 0, "need": 2, "missing": 2}


# ---- no_ok_in_test / no_defect_in_test -----------------------------------------------------


def _all_train(data: list[ImageStats], label: str) -> list[ImageStats]:
    result = []
    for item in data:
        if item.entry.label == label and item.entry.split == "test":
            mask = dict(item.mask_classes) if item.mask_readable else None
            item = stats(item.entry.id, label=item.entry.label, split="train", mask=mask)
        result.append(item)
    return result


def test_no_ok_in_test() -> None:
    result = check_quantity(_all_train(healthy(), "ok"), THRESHOLDS, ACTIVE_1)
    finding = finding_of(result, "no_ok_in_test")
    assert finding.severity == "error" and dict(finding.values) == {}
    assert "no_defect_in_test" not in codes(result)


def test_no_ok_in_test_needs_ok_images() -> None:
    data = [item for item in healthy() if item.entry.label == "defect"]
    assert "no_ok_in_test" not in codes(check_quantity(data, THRESHOLDS, ACTIVE_1))


def test_no_defect_in_test() -> None:
    result = check_quantity(_all_train(healthy(), "defect"), THRESHOLDS, ACTIVE_1)
    finding = finding_of(result, "no_defect_in_test")
    assert finding.severity == "error" and dict(finding.values) == {}
    assert "no_ok_in_test" not in codes(result)


def test_no_defect_in_test_needs_defect_images() -> None:
    data = [item for item in healthy() if item.entry.label == "ok"]
    assert "no_defect_in_test" not in codes(check_quantity(data, THRESHOLDS, ACTIVE_1))


# ---- defect_type_not_in_test ---------------------------------------------------------------


def test_defect_type_not_in_test() -> None:
    types = (DefectTypeEntry(1, True), DefectTypeEntry(2, True))
    data = healthy() + [stats(9, label="defect", mask={2: 40}), stats(10, label="defect", mask={2: 9})]
    result = check_quantity(data, THRESHOLDS, types)
    finding = finding_of(result, "defect_type_not_in_test", class_index=2)
    assert finding.severity == "warning" and dict(finding.values) == {}
    assert [f.class_index for f in result.findings if f.code == "defect_type_not_in_test"] == [2]


def test_defect_type_without_images_is_not_reported_as_missing_from_test() -> None:
    types = (DefectTypeEntry(1, True), DefectTypeEntry(2, True))
    assert "defect_type_not_in_test" not in codes(check_quantity(healthy(), THRESHOLDS, types))


# ---- test_set_too_small --------------------------------------------------------------------


def test_test_set_too_small() -> None:
    data = [item for item in healthy() if item.entry.id not in (4, 7, 8)]  # 2 test images (3, 6)
    finding = finding_of(check_quantity(data, THRESHOLDS, ACTIVE_1), "test_set_too_small")
    assert finding.severity == "warning"
    assert dict(finding.values) == {"have": 2, "need": 4, "missing": 2, "supported_permille": 0}


def test_test_set_too_small_supported_accuracy() -> None:
    thresholds = Thresholds(4, 2, 300, 990)
    data = healthy()  # 5 test images: 1000 - ceil(3000 / 5) = 400
    finding = finding_of(check_quantity(data, thresholds, ACTIVE_1), "test_set_too_small")
    assert dict(finding.values) == {"have": 5, "need": 300, "missing": 295, "supported_permille": 400}


def test_test_set_large_enough() -> None:
    thresholds = Thresholds(4, 2, 5, 990)
    assert "test_set_too_small" not in codes(check_quantity(healthy(), thresholds, ACTIVE_1))


@pytest.mark.parametrize(
    ("have", "expected"), [(0, 0), (1, 0), (3, 0), (4, 250), (30, 900), (300, 990), (3000, 999), (7, 571)]
)
def test_supported_permille(have: int, expected: int) -> None:
    assert supported_permille(have) == expected


# ---- unannotated_defect_images -------------------------------------------------------------


def test_unannotated_defect_images() -> None:
    data = healthy() + [stats(12, label="defect"), stats(10, label="defect", split="test")]
    result = check_quantity(data, THRESHOLDS, ACTIVE_1)
    finding = finding_of(result, "unannotated_defect_images")
    assert finding.severity == "warning"
    assert dict(finding.values) == {"count": 2}
    assert finding.image_ids == (10, 12)
    assert result.problem_image_ids == frozenset({10, 12})


def test_defect_with_unreadable_or_empty_mask_is_annotated() -> None:
    data = healthy() + [stats(9, label="defect", mask="unreadable"), stats(10, label="defect", mask={})]
    assert "unannotated_defect_images" not in codes(check_quantity(data, THRESHOLDS, ACTIVE_1))


# ---- defect_type_imbalance -----------------------------------------------------------------


def _typed(counts: dict[int, int]) -> list[ImageStats]:
    data = healthy()
    next_id = 100
    for class_index, images in counts.items():
        for index in range(images):
            split = "test" if index == 0 else "train"
            data.append(stats(next_id, label="defect", split=split, mask={class_index: 30}))
            next_id += 1
    return data


TYPES_123 = (DefectTypeEntry(1, True), DefectTypeEntry(2, True), DefectTypeEntry(3, True))


def test_defect_type_imbalance() -> None:
    # Type 1: 2 (healthy) + 9 = 11 images; type 2: 2; type 3: 11.
    data = _typed({1: 9, 2: 2, 3: 11})
    finding = finding_of(check_quantity(data, THRESHOLDS, TYPES_123), "defect_type_imbalance")
    assert finding.severity == "warning" and finding.class_index is None
    # Ties go to the lowest class index.
    assert dict(finding.values) == {
        "largest": 11,
        "smallest": 2,
        "largest_class_index": 1,
        "smallest_class_index": 2,
    }


def test_exactly_five_times_is_not_an_imbalance() -> None:
    data = _typed({1: 8, 2: 2, 3: 3})  # 10 vs 2
    assert "defect_type_imbalance" not in codes(check_quantity(data, THRESHOLDS, TYPES_123))


def test_type_without_images_does_not_make_an_imbalance() -> None:
    data = _typed({1: 20})  # type 1: 22, types 2 and 3: 0
    result = check_quantity(data, THRESHOLDS, TYPES_123)
    assert "defect_type_imbalance" not in codes(result)


def test_inactive_types_are_not_compared() -> None:
    types = (DefectTypeEntry(1, True), DefectTypeEntry(2, False))
    data = _typed({1: 20, 2: 1})
    assert "defect_type_imbalance" not in codes(check_quantity(data, THRESHOLDS, types))


# ---- counts and score ----------------------------------------------------------------------


def test_count_defect_types_includes_every_received_type() -> None:
    types = (DefectTypeEntry(3, False), DefectTypeEntry(1, True), DefectTypeEntry(9, True))
    data = healthy() + [stats(9, label="defect", split="test", mask={3: 10, 1: 4})]
    counts = count_defect_types(data, types)
    assert [(c.class_index, c.images, c.train, c.test) for c in counts] == [
        (1, 3, 1, 2),
        (3, 1, 0, 1),
        (9, 0, 0, 0),
    ]


def test_quantity_score_is_the_mean_of_capped_ratios() -> None:
    thresholds = Thresholds(min_ok_images=10, min_images_per_defect_type=4, min_test_images=8, target_permille=990)
    # OK 5/10 = 0.5; types 4/4 -> 1 and 1/4 = 0.25; test 16/8 -> 1. Mean 2.75 / 4 = 68.75 -> 69.
    assert quantity_score(5, [4, 1], 16, thresholds) == 69
    # Without active types the types part is a single 0: (0.5 + 0 + 1) / 3 = 50.
    assert quantity_score(5, [], 16, thresholds) == 50
    assert quantity_score(0, [0], 0, thresholds) == 0
    assert quantity_score(100, [100], 100, thresholds) == 100


def test_quantity_score_in_the_group() -> None:
    data = [item for item in healthy() if item.entry.id not in (1, 2, 7)]
    # OK 3/4, type 1: 2/2, test 4/4 -> (0.75 + 1 + 1) / 3 = 91.67 -> 92.
    assert check_quantity(data, THRESHOLDS, ACTIVE_1).score == 92
