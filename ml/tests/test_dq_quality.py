"""Quality checks on hand-built statistics: each code triggered and not triggered."""

from __future__ import annotations

import numpy as np
import pytest

from dq_synthetic import ACTIVE_1, THRESHOLDS, codes, finding_of, stats
from licenta_ml.dataset_quality import quality
from licenta_ml.dataset_quality.quality import check_quality, near_duplicate_ids
from licenta_ml.dataset_quality.types import DefectTypeEntry, ImageStats
from licenta_ml.server.jobs import JobCancelledError


def run(data: list[ImageStats], types: tuple[DefectTypeEntry, ...] = ACTIVE_1):  # type: ignore[no-untyped-def]
    return check_quality(data, THRESHOLDS, types)


def plain(count: int, start: int = 1, **kwargs: object) -> list[ImageStats]:
    return [stats(start + index, **kwargs) for index in range(count)]  # type: ignore[arg-type]


def test_clean_dataset_has_no_quality_finding() -> None:
    result = run(plain(10) + [stats(11, label="defect", mask={1: 500})])
    assert result.name == "quality" and result.status == "done"
    assert result.findings == ()
    assert result.score == 100
    assert result.problem_image_ids == frozenset()


def _assert_listing(result, code: str, severity: str, ids: list[int]) -> None:  # type: ignore[no-untyped-def]
    finding = finding_of(result, code)
    assert finding.group == "quality"
    assert finding.severity == severity
    assert finding.class_index is None
    assert dict(finding.values) == {"count": len(ids)}
    assert finding.image_ids == tuple(ids)


# ---- unreadable_image / unreadable_mask ----------------------------------------------------


def test_unreadable_image() -> None:
    result = run(plain(3) + [stats(9, readable=False), stats(4, readable=False)])
    _assert_listing(result, "unreadable_image", "error", [4, 9])
    assert result.problem_image_ids == frozenset({4, 9})


def test_unreadable_image_is_left_out_of_the_relative_rules() -> None:
    # 8 images, but one unreadable: only 7 readable, so the relative rules do not apply.
    data = plain(6) + [stats(7, sharpness=10.0), stats(8, readable=False)]
    assert codes(run(data)) == {"unreadable_image"}


def test_unreadable_mask() -> None:
    data = plain(2) + [
        stats(3, label="defect", mask="unreadable"),
        stats(4, label="defect", mask={1: 100}),
        stats(5, label="defect"),
    ]
    result = run(data)
    _assert_listing(result, "unreadable_mask", "error", [3])
    assert "unreadable_image" not in codes(result)


def test_readable_masks_and_images_without_masks_are_fine() -> None:
    data = plain(2) + [stats(4, label="defect", mask={1: 100}), stats(5, label="defect")]
    assert "unreadable_mask" not in codes(run(data))


# ---- blurry_images -------------------------------------------------------------------------


def test_blurry_absolute_rule_without_enough_images() -> None:
    data = plain(3) + [stats(4, sharpness=0.99), stats(5, sharpness=1.0)]
    _assert_listing(run(data), "blurry_images", "warning", [4])


def test_blurry_relative_rule() -> None:
    # Median of 8 values: 1000. Below 0.3 x 1000 = 300 is blurry.
    data = plain(6) + [stats(7, sharpness=299.0), stats(8, sharpness=300.0)]
    _assert_listing(run(data), "blurry_images", "warning", [7])


def test_blurry_relative_rule_needs_eight_readable_images() -> None:
    data = plain(6) + [stats(7, sharpness=50.0)]
    assert "blurry_images" not in codes(run(data))


# ---- underexposed_images / overexposed_images ----------------------------------------------


def test_underexposed_absolute_rule() -> None:
    data = plain(3) + [stats(4, brightness=11.9), stats(5, brightness=12.0)]
    result = run(data)
    _assert_listing(result, "underexposed_images", "warning", [4])
    assert "overexposed_images" not in codes(result)


def test_overexposed_absolute_rule() -> None:
    data = plain(3) + [stats(4, brightness=243.1), stats(5, brightness=243.0)]
    result = run(data)
    _assert_listing(result, "overexposed_images", "warning", [4])
    assert "underexposed_images" not in codes(result)


def test_exposure_relative_rule_with_minimum_margin() -> None:
    # Median 127, MAD 0 -> margin 40: below 87 or above 167.
    data = plain(6) + [
        stats(7, brightness=86.9),
        stats(8, brightness=87.0),
        stats(9, brightness=167.0),
        stats(10, brightness=167.1),
    ]
    result = run(data)
    _assert_listing(result, "underexposed_images", "warning", [7])
    _assert_listing(result, "overexposed_images", "warning", [10])


def test_exposure_relative_rule_with_mad_margin() -> None:
    # Brightness spread: median 100, MAD 10 -> margin 3.5 x 1.4826 x 10 = 51.891.
    values = [80, 90, 90, 100, 100, 100, 110, 110, 120]
    data = [stats(i + 1, brightness=float(v)) for i, v in enumerate(values)]
    data += [stats(20, brightness=48.0), stats(21, brightness=48.2), stats(22, brightness=151.8)]
    # Recomputed with the 12 values: still median 100, MAD 10.
    result = run(data)
    _assert_listing(result, "underexposed_images", "warning", [20])
    assert "overexposed_images" not in codes(result)


def test_exposure_relative_rule_needs_eight_images() -> None:
    data = plain(6) + [stats(7, brightness=60.0)]
    assert "underexposed_images" not in codes(run(data))


# ---- low_resolution / inconsistent_resolution ----------------------------------------------


def test_low_resolution() -> None:
    data = [stats(1, source=(255, 200)), stats(2, source=(256, 100)), stats(3, source=(100, 255))]
    result = run(data)
    _assert_listing(result, "low_resolution", "warning", [1, 3])


def test_low_resolution_includes_unreadable_images() -> None:
    result = run([stats(1, readable=False, source=(64, 64))])
    _assert_listing(result, "low_resolution", "warning", [1])


def test_no_low_resolution() -> None:
    assert "low_resolution" not in codes(run([stats(1, source=(256, 256))]))


def test_inconsistent_resolution_is_info() -> None:
    data = plain(3) + [stats(4, source=(800, 600)), stats(5, source=(800, 600)), stats(6, source=(640, 480))]
    result = run(data)
    finding = finding_of(result, "inconsistent_resolution")
    assert finding.severity == "info"
    assert dict(finding.values) == {"count": 3, "distinct_sizes": 3}
    assert finding.image_ids == (4, 5, 6)
    # Info is not a problem: the score stays 100.
    assert result.score == 100 and result.problem_image_ids == frozenset()


def test_inconsistent_resolution_tie_keeps_the_smallest_size_as_usual() -> None:
    data = [stats(1, source=(900, 900)), stats(2, source=(800, 900))]
    assert finding_of(run(data), "inconsistent_resolution").image_ids == (1,)


def test_single_resolution_is_consistent() -> None:
    assert "inconsistent_resolution" not in codes(run(plain(4)))


# ---- near_duplicates / train_test_leak -----------------------------------------------------


BASE_HASH = 0x0123456789ABCDEF


def _thumb(value: int = 100) -> np.ndarray:
    rng = np.random.default_rng(7)
    return np.clip(rng.integers(60, 200, size=(32, 32)) + (value - 100), 0, 255).astype(np.uint8)


def _shifted(thumbnail: np.ndarray, squared_total: int) -> np.ndarray:
    """The thumbnail changed so that the sum of squared differences is exactly ``squared_total``
    (6400, the limit, or 6401): 556 pixels by 2, 464 by 3, and one more by 1 for 6401."""
    assert squared_total in (6400, 6401)
    original = thumbnail.astype(np.int16).ravel()
    flat = original.copy()
    flat[:556] += 2
    flat[556 : 556 + 464] += 3
    if squared_total == 6401:
        flat[1020] += 1
    assert int(((flat - original) ** 2).sum()) == squared_total
    return flat.reshape(32, 32).astype(np.uint8)


def _flip(hash_value: int, bits: int) -> int:
    for bit in range(bits):
        hash_value ^= 1 << (bit * 7)
    return hash_value


def test_near_duplicates_lists_the_copies_not_the_original() -> None:
    thumb = _thumb()
    data = plain(3, start=20) + [
        stats(5, dhash=BASE_HASH, thumbnail=thumb),
        stats(9, dhash=_flip(BASE_HASH, 5), thumbnail=_shifted(thumb, 6400)),
        stats(7, dhash=BASE_HASH, thumbnail=thumb),
    ]
    result = run(data)
    _assert_listing(result, "near_duplicates", "warning", [7, 9])
    assert "train_test_leak" not in codes(result)
    assert result.problem_image_ids == frozenset({7, 9})


def test_six_bits_apart_is_not_a_duplicate() -> None:
    thumb = _thumb()
    data = [stats(1, dhash=BASE_HASH, thumbnail=thumb), stats(2, dhash=_flip(BASE_HASH, 6), thumbnail=thumb)]
    assert codes(run(data)) == set()


def test_same_hash_but_different_thumbnails_is_not_a_duplicate() -> None:
    """Two pieces that look alike: same structure, slightly different picture."""
    thumb = _thumb()
    data = [
        stats(1, dhash=BASE_HASH, thumbnail=thumb),
        stats(2, dhash=BASE_HASH, thumbnail=_shifted(thumb, 6401)),
    ]
    assert codes(run(data)) == set()


def test_duplicates_in_different_splits_are_a_leak_not_a_duplicate() -> None:
    thumb = _thumb()
    data = [
        stats(1, split="test", dhash=BASE_HASH, thumbnail=thumb),
        stats(2, split="train", dhash=BASE_HASH, thumbnail=thumb),
        stats(3, split="train", dhash=_flip(BASE_HASH, 2), thumbnail=thumb),
        stats(4, split="test", dhash=_flip(BASE_HASH, 3), thumbnail=thumb),
    ]
    result = run(data)
    # Train side: 3 copies 2. Test side: 4 copies 1. Leak: both training pictures.
    _assert_listing(result, "near_duplicates", "warning", [3, 4])
    _assert_listing(result, "train_test_leak", "warning", [2, 3])


def test_leak_lists_the_train_side_even_when_it_has_the_smaller_id() -> None:
    thumb = _thumb()
    data = [
        stats(1, split="train", dhash=BASE_HASH, thumbnail=thumb),
        stats(2, split="test", dhash=BASE_HASH, thumbnail=thumb),
    ]
    result = run(data)
    _assert_listing(result, "train_test_leak", "warning", [1])
    assert "near_duplicates" not in codes(result)


def test_no_leak_between_different_pictures() -> None:
    data = [stats(1, split="train"), stats(2, split="test")]
    assert codes(run(data)) == set()


def test_unreadable_images_are_not_compared() -> None:
    thumb = _thumb()
    data = [stats(1, dhash=BASE_HASH, thumbnail=thumb), stats(2, readable=False)]
    assert codes(run(data)) == {"unreadable_image"}


def _brute_force(data: list[ImageStats]) -> tuple[list[int], list[int]]:
    copies: set[int] = set()
    leaks: set[int] = set()
    for a in data:
        for b in data:
            if a is b:
                continue
            assert a.dhash is not None and b.dhash is not None
            assert a.thumbnail is not None and b.thumbnail is not None
            close = bin(a.dhash ^ b.dhash).count("1") <= 5
            diff = ((a.thumbnail.astype(int) - b.thumbnail.astype(int)) ** 2).mean() <= 2.5**2
            if not (close and diff):
                continue
            if a.entry.split == b.entry.split and b.entry.id < a.entry.id:
                copies.add(a.entry.id)
            if a.entry.split == "train" and b.entry.split == "test":
                leaks.add(a.entry.id)
    return sorted(copies), sorted(leaks)


def test_vectorised_search_matches_brute_force_across_blocks() -> None:
    """Many candidates (few distinct hashes), thumbnails near the limit, ids not in order."""
    rng = np.random.default_rng(11)
    base_thumbs = [rng.integers(50, 200, size=(32, 32)).astype(np.uint8) for _ in range(6)]
    data = []
    ids = rng.permutation(np.arange(1, 400))[:300]
    for image_id in ids.tolist():
        family = image_id % 6
        hash_value = _flip(BASE_HASH * (family + 1) & (2**64 - 1), int(rng.integers(0, 4)))
        noise = rng.integers(-2, 4, size=(32, 32))
        thumbnail = np.clip(base_thumbs[family].astype(int) + noise, 0, 255).astype(np.uint8)
        split = "test" if rng.random() < 0.3 else "train"
        data.append(stats(image_id, split=split, dhash=hash_value, thumbnail=thumbnail))
    copies, leaks = near_duplicate_ids(data)
    expected_copies, expected_leaks = _brute_force(data)
    assert copies == expected_copies and leaks == expected_leaks
    assert copies and leaks  # the data really exercises both
    assert len(copies) < len(data) - 6  # and the thumbnail criterion really rejects pairs


def test_dense_and_sparse_paths_agree(monkeypatch: pytest.MonkeyPatch) -> None:
    """A fixed camera and identical parts: every picture has the same hash, so the block is
    compared with one matrix product. It must decide exactly like the pair-by-pair path."""
    rng = np.random.default_rng(13)
    base = rng.integers(60, 200, size=(32, 32))
    data = []
    for image_id in range(1, 301):
        if image_id % 7 == 0:
            # A re-saved copy of the previous picture.
            previous = data[-1].thumbnail
            assert previous is not None
            thumbnail = np.clip(previous.astype(int) + rng.integers(-2, 3, size=(32, 32)), 0, 255)
        else:
            # Another part of the same kind: small real differences, around the limit.
            thumbnail = np.clip(base + rng.integers(-3, 4, size=(32, 32)), 0, 255)
        split = "test" if image_id % 4 == 0 else "train"
        data.append(stats(image_id, split=split, dhash=BASE_HASH, thumbnail=thumbnail.astype(np.uint8)))

    dense = near_duplicate_ids(data)
    assert dense == _brute_force(data)
    assert dense[0] and dense[1]
    assert len(dense[0]) < 200  # most pictures are different parts, not copies

    monkeypatch.setattr(quality, "_DENSE_SHARE", 2.0)  # never dense: pair by pair
    assert near_duplicate_ids(data) == dense


def test_pairs_at_the_limit_are_decided_exactly_on_the_dense_path() -> None:
    thumb = _thumb()
    assert quality._DENSE_SHARE < 1 / 4  # two pictures with one candidate pair: the dense path
    at_limit = [stats(1, dhash=BASE_HASH, thumbnail=thumb), stats(2, dhash=BASE_HASH, thumbnail=_shifted(thumb, 6400))]
    assert near_duplicate_ids(at_limit) == ([2], [])
    beyond = [stats(1, dhash=BASE_HASH, thumbnail=thumb), stats(2, dhash=BASE_HASH, thumbnail=_shifted(thumb, 6401))]
    assert near_duplicate_ids(beyond) == ([], [])


def test_duplicate_search_is_cancellable() -> None:
    class Cancelled:
        def report(self, progress: float, stage: str | None = None) -> None:
            pass

        def raise_if_cancelled(self) -> None:
            raise JobCancelledError()

    with pytest.raises(JobCancelledError):
        near_duplicate_ids(plain(3), Cancelled())


# ---- masks ---------------------------------------------------------------------------------


def test_empty_mask() -> None:
    data = [stats(1, label="defect", mask={}), stats(2, label="defect", mask={1: 16})]
    result = run(data)
    _assert_listing(result, "empty_mask", "warning", [1])
    assert "tiny_mask" not in codes(result)


def test_tiny_mask() -> None:
    data = [
        stats(1, label="defect", mask={1: 15}),
        stats(2, label="defect", mask={1: 16}),
        stats(3, label="defect", mask={1: 10, 2: 5}),
    ]
    result = run(data, (DefectTypeEntry(1, True), DefectTypeEntry(2, True)))
    _assert_listing(result, "tiny_mask", "warning", [1, 3])
    assert "empty_mask" not in codes(result)


def test_large_mask_is_relative_to_the_content() -> None:
    content = (0, 0, 100, 100)  # 10000 pixels: more than 6000 is large
    data = [
        stats(1, label="defect", mask={1: 6001}, content=content),
        stats(2, label="defect", mask={1: 6000}, content=content),
        stats(3, label="defect", mask={1: 6001}),
    ]
    _assert_listing(run(data), "large_mask", "warning", [1])


def test_unknown_mask_class() -> None:
    types = (DefectTypeEntry(1, True), DefectTypeEntry(2, False))
    data = [
        stats(1, label="defect", mask={1: 100}),
        stats(2, label="defect", mask={1: 100, 2: 20}),  # inactive type
        stats(3, label="defect", mask={7: 50}),  # not a type of the project
    ]
    result = run(data, types)
    _assert_listing(result, "unknown_mask_class", "warning", [2, 3])


def test_mask_checks_skip_unreadable_masks() -> None:
    result = run([stats(1, label="defect", mask="unreadable")])
    assert codes(result) == {"unreadable_mask"}


# ---- score ---------------------------------------------------------------------------------


def test_quality_score_counts_images_with_any_problem_once() -> None:
    data = plain(6) + [
        stats(7, readable=False, source=(100, 100)),  # unreadable + low resolution
        stats(8, label="defect", mask={}),  # empty mask
    ]
    result = run(data)
    assert result.problem_image_ids == frozenset({7, 8})
    # 2 of 8 pictures with a problem: 100 x 0.75 = 75.
    assert result.score == 75


def test_quality_score_of_no_images() -> None:
    assert run([]).score == 100


def test_thresholds_constants_match_the_contract() -> None:
    assert quality.BLUR_RELATIVE_FACTOR == 0.3 and quality.BLUR_ABSOLUTE_LIMIT == 1.0
    assert quality.EXPOSURE_MIN_MARGIN == 40 and quality.EXPOSURE_MAD_FACTOR == 3.5
    assert quality.MAD_TO_SIGMA == 1.4826
    assert quality.UNDEREXPOSED_LIMIT == 12 and quality.OVEREXPOSED_LIMIT == 243
    assert quality.MIN_IMAGES_FOR_RELATIVE_RULES == 8
    assert quality.DUPLICATE_MAX_HAMMING == 5 and quality.DUPLICATE_MAX_RMS_DIFFERENCE == 2.5
    assert quality.TINY_MASK_PIXELS == 16 and quality.LARGE_MASK_SHARE == 0.6
    assert quality.LOW_RESOLUTION_SIDE == 256
