"""AUROC, Clopper-Pearson intervals, the threshold rule and the per-type numbers (training/metrics.py)."""

from __future__ import annotations

import itertools
import math

import numpy as np
import pytest

from licenta_ml.training import metrics


def _brute_force_auroc(labels: list[int], scores: list[float]) -> float:
    pairs = [(n, p) for n, p in itertools.product(
        [s for s, y in zip(scores, labels, strict=True) if y == 0],
        [s for s, y in zip(scores, labels, strict=True) if y == 1],
    )]
    return sum(1.0 if p > n else 0.5 if p == n else 0.0 for n, p in pairs) / len(pairs)


@pytest.mark.parametrize("seed", range(6))
def test_auroc_equals_all_pairs_with_ties(seed: int) -> None:
    rng = np.random.default_rng(seed)
    labels = [int(v) for v in rng.integers(0, 2, size=40)]
    labels[0], labels[1] = 0, 1
    scores = [float(v) for v in rng.integers(0, 6, size=40)]  # many ties
    assert metrics.auroc(labels, scores) == pytest.approx(_brute_force_auroc(labels, scores))


def test_auroc_extremes() -> None:
    assert metrics.auroc([0, 0, 1, 1], [0.1, 0.2, 0.3, 0.4]) == 1.0
    assert metrics.auroc([0, 0, 1, 1], [0.4, 0.3, 0.2, 0.1]) == 0.0
    assert metrics.auroc([0, 1], [0.5, 0.5]) == 0.5
    with pytest.raises(ValueError):
        metrics.auroc([1, 1], [0.1, 0.2])


@pytest.mark.parametrize(
    ("successes", "trials", "low", "high"),
    [
        (0, 16, 0.0, 0.2059),
        (75, 76, 0.9289, 0.9997),
        (16, 16, 0.7941, 1.0),
        (1, 60, 0.0004, 0.0894),
        (5, 10, 0.1871, 0.8129),
        (0, 1, 0.0, 0.975),
    ],
)
def test_clopper_pearson_known_values(successes: int, trials: int, low: float, high: float) -> None:
    interval = metrics.clopper_pearson(successes, trials)
    assert interval.value == successes / trials
    assert interval.low == pytest.approx(low, abs=5e-5)
    assert interval.high == pytest.approx(high, abs=5e-5)
    report = interval.as_report()
    assert report["low"] <= report["value"] <= report["high"]


def test_clopper_pearson_matches_the_closed_forms() -> None:
    # x = 0: upper = 1 - (alpha/2)^(1/n); x = n: lower = (alpha/2)^(1/n).
    for n in (1, 2, 7, 50, 300):
        assert metrics.clopper_pearson(0, n).high == pytest.approx(1 - 0.025 ** (1 / n), abs=1e-12)
        assert metrics.clopper_pearson(n, n).low == pytest.approx(0.025 ** (1 / n), abs=1e-12)


def test_regularized_beta_against_binomial_sums() -> None:
    # I_p(k, n - k + 1) = P(Binomial(n, p) >= k).
    for n, k, p in ((10, 3, 0.2), (30, 29, 0.9), (76, 1, 0.01)):
        tail = sum(math.comb(n, j) * p**j * (1 - p) ** (n - j) for j in range(k, n + 1))
        assert metrics.regularized_beta(p, k, n - k + 1) == pytest.approx(tail, rel=1e-10)


def test_clopper_pearson_rejects_bad_counts() -> None:
    for successes, trials in ((1, 0), (-1, 5), (6, 5)):
        with pytest.raises(ValueError):
            metrics.clopper_pearson(successes, trials)


# ---- threshold -------------------------------------------------------------------------------


def test_threshold_at_zero_permille_catches_every_defect() -> None:
    labels = [0, 0, 0, 1, 1, 1]
    probabilities = [0.1, 0.5, 0.7, 0.4, 0.8, 0.9]
    choice = metrics.choose_threshold(labels, probabilities, 0)
    assert choice.threshold == 0.4
    assert (choice.missed, choice.false_rejects, choice.allowed_misses) == (0, 2, 0)


def test_threshold_allows_the_permitted_misses() -> None:
    labels = [1] * 10 + [0] * 5
    probabilities = [0.05, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9] + [0.01, 0.02, 0.03, 0.15, 0.25]
    # 200 permille of 10 defects: 2 misses allowed -> the third lowest defect probability.
    choice = metrics.choose_threshold(labels, probabilities, 200)
    assert choice.threshold == 0.2 and choice.missed == 2 and choice.false_rejects == 1
    # 199 permille: floor(1.99) = 1 miss.
    assert metrics.choose_threshold(labels, probabilities, 199).threshold == 0.1


def test_threshold_with_ties_counts_tied_defects_as_caught() -> None:
    labels = [1, 1, 1, 1, 0, 0]
    probabilities = [0.3, 0.3, 0.3, 0.9, 0.3, 0.1]
    choice = metrics.choose_threshold(labels, probabilities, 200)  # 0 misses allowed (0.8)
    assert choice.threshold == 0.3
    assert choice.missed == 0
    assert choice.false_rejects == 1  # the OK image tied with the threshold is rejected (>=)
    # 250 permille of 4 = 1 miss allowed, but the three tied defects stand together.
    tied = metrics.choose_threshold(labels, probabilities, 250)
    assert tied.threshold == 0.3 and tied.missed == 0


def test_threshold_with_a_single_defect_and_small_n() -> None:
    choice = metrics.choose_threshold([0, 1, 0], [0.2, 0.6, 0.7], 200)
    assert choice.threshold == 0.6 and choice.missed == 0 and choice.false_rejects == 1
    with pytest.raises(ValueError):
        metrics.choose_threshold([0, 0], [0.1, 0.2], 10)


def test_threshold_is_the_highest_allowed() -> None:
    rng = np.random.default_rng(3)
    for _ in range(50):
        labels = rng.integers(0, 2, size=30)
        labels[0] = 1
        probabilities = np.round(rng.random(30), 2)
        permille = int(rng.integers(0, 201))
        choice = metrics.choose_threshold(labels, probabilities, permille)
        defects = probabilities[labels == 1]
        assert (defects < choice.threshold).sum() * 1000 <= permille * defects.size
        higher = np.nextafter(choice.threshold, 2.0)
        assert (defects < higher).sum() * 1000 > permille * defects.size


# ---- confusion and per-type numbers --------------------------------------------------------


def test_confusion_matrix() -> None:
    confusion = metrics.Confusion.of([1, 1, 0, 0, 0], [True, False, True, False, False])
    assert confusion == metrics.Confusion(1, 1, 1, 2)


def _map(cells: dict[tuple[slice, slice], int]) -> np.ndarray:
    array = np.zeros((8, 8), dtype=np.uint8)
    for (rows, cols), value in cells.items():
        array[rows, cols] = value
    return array


def test_per_type_numbers_on_hand_made_masks() -> None:
    tallies = {1: metrics.TypeTally(), 2: metrics.TypeTally()}
    # Image A: truth type 1 on 4 pixels, prediction type 1 on 2 of them and 2 more: detected,
    # predicted type 1 (correct). Intersection 2, union 6.
    metrics.tally_types(
        tallies,
        truth=_map({(slice(0, 2), slice(0, 2)): 1}),
        predicted_map=_map({(slice(0, 1), slice(0, 4)): 1}),
        is_defect=True,
        predicted_type=1,
    )
    # Image B: truth types 1 and 2 plus an inactive type 3; not detected. Type 3 pixels predicted
    # as 2 are ignored. Truth 1: 2 px (missed), truth 2: 2 px, predicted 2 on 1 of them.
    metrics.tally_types(
        tallies,
        truth=_map({(slice(4, 5), slice(0, 2)): 1, (slice(5, 6), slice(0, 2)): 2, (slice(6, 7), slice(0, 3)): 3}),
        predicted_map=_map({(slice(5, 6), slice(0, 1)): 2, (slice(6, 7), slice(0, 3)): 2}),
        is_defect=False,
        predicted_type=None,
    )
    # Image C: an OK picture (all background) with a false type-2 prediction of 3 px.
    metrics.tally_types(
        tallies,
        truth=np.zeros((8, 8), dtype=np.uint8),
        predicted_map=_map({(slice(7, 8), slice(0, 3)): 2}),
        is_defect=True,
        predicted_type=2,
    )
    # Image D: a defect without a mask: counts nowhere.
    metrics.tally_types(tallies, truth=None, predicted_map=_map({(slice(0, 8), slice(0, 8)): 1}), is_defect=True, predicted_type=1)
    # Image E: type 2 detected but predicted as type 1 (wrong type).
    metrics.tally_types(
        tallies,
        truth=_map({(slice(0, 1), slice(0, 1)): 2}),
        predicted_map=_map({(slice(1, 2), slice(1, 2)): 1}),
        is_defect=True,
        predicted_type=1,
    )
    assert tallies[1].as_report(1) == {
        "class_index": 1, "images": 2, "detected": 1, "type_correct": 1, "iou": round(2 / 9, 4),
    }
    # Type 1: intersection 2 (A); union A 6 + B 2 + E 1 = 9.
    # Type 2: intersection 1 (B); union B 2 + C 3 + E 1 = 6.
    assert tallies[2].as_report(2) == {
        "class_index": 2, "images": 2, "detected": 1, "type_correct": 0, "iou": round(1 / 6, 4),
    }


def test_iou_is_null_when_the_union_is_empty() -> None:
    tallies = {4: metrics.TypeTally()}
    metrics.tally_types(tallies, truth=np.zeros((4, 4), np.uint8), predicted_map=np.zeros((4, 4), np.uint8), is_defect=False, predicted_type=None)
    assert tallies[4].as_report(4)["iou"] is None


def test_first_ids_are_sorted_and_capped() -> None:
    assert metrics.first_ids([5, 3, 9]) == [3, 5, 9]
    assert metrics.first_ids(list(range(500, 0, -1))) == list(range(1, 201))


def test_report_number_rounds_and_refuses_non_finite() -> None:
    assert metrics.report_number(0.98684) == 0.9868
    assert metrics.report_number(-0.00001) == 0.0
    with pytest.raises(ValueError):
        metrics.report_number(float("nan"))
