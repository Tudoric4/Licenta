"""AUROC, Clopper-Pearson intervals, the threshold rule and the per-type numbers (training/metrics.py)."""

from __future__ import annotations

import itertools
import math
from fractions import Fraction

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


# ---- the balanced threshold ------------------------------------------------------------------


def _balanced(labels: list[int], probabilities: list[float]) -> tuple[float, int, int]:
    choice = metrics.choose_balanced_threshold(labels, probabilities)
    assert choice.allowed_misses is None  # the rule has no limit of misses
    return choice.threshold, choice.missed, choice.false_rejects


def test_balanced_threshold_on_separable_data_makes_no_error() -> None:
    assert _balanced([0, 0, 1, 1], [0.1, 0.2, 0.8, 0.9]) == (0.8, 0, 0)
    assert _balanced([1, 0, 1, 0], [0.9, 0.2, 0.8, 0.1]) == (0.8, 0, 0)  # any order of the images


def test_balanced_threshold_on_overlapping_data() -> None:
    labels = [1, 1, 1, 1, 0, 0, 0, 0, 0]
    probabilities = [0.2, 0.5, 0.7, 0.9, 0.05, 0.1, 0.3, 0.4, 0.6]
    # missed * 5 + false_rejects * 4 at each defect probability:
    #   0.2: 0 missed, 3 rejected -> 12      0.5: 1 missed, 1 rejected -> 9
    #   0.7: 2 missed, 0 rejected -> 10      0.9: 3 missed, 0 rejected -> 15
    assert _balanced(labels, probabilities) == (0.5, 1, 1)


def test_balanced_threshold_tie_goes_to_the_fewest_missed_defects() -> None:
    # 0.4: 0 missed, 1 of 2 OK rejected; 0.8: 1 of 2 missed, 0 rejected. Both sums are 1/2.
    assert _balanced([1, 1, 0, 0], [0.4, 0.8, 0.1, 0.6]) == (0.4, 0, 1)
    # Three candidates with the same sum (1/3 + 1/3 = 2/3 = 2/3): the lowest threshold again.
    labels = [1, 1, 1, 0, 0, 0]
    probabilities = [0.3, 0.5, 0.7, 0.1, 0.4, 0.6]
    # 0.3: (0, 2) -> 6; 0.5: (1, 1) -> 6; 0.7: (2, 0) -> 6.
    assert _balanced(labels, probabilities) == (0.3, 0, 2)


def test_balanced_threshold_with_equal_probabilities() -> None:
    # Defects tied with the threshold are caught, the OK image tied with it is rejected (>=);
    # the repeated defect probability is one candidate.
    labels = [1, 1, 1, 0, 0, 0]
    probabilities = [0.3, 0.3, 0.9, 0.3, 0.1, 0.2]
    # 0.3: 0 missed, 1 rejected -> 3; 0.9: 2 missed, 0 rejected -> 6.
    assert _balanced(labels, probabilities) == (0.3, 0, 1)


def test_balanced_threshold_with_a_single_defect() -> None:
    # One candidate only, whatever it costs.
    assert _balanced([0, 1, 0], [0.2, 0.6, 0.7]) == (0.6, 0, 1)
    assert _balanced([1, 0, 0], [0.1, 0.5, 0.6]) == (0.1, 0, 2)
    assert _balanced([0, 0, 1], [0.1, 0.2, 0.2]) == (0.2, 0, 1)


def test_balanced_threshold_weighs_rates_not_counts() -> None:
    # Few defects, many OK images: 2 defects at 0.3 and 0.9; 15 OK below 0.3, 5 between.
    #   0.3: 0 missed, 5 rejected -> rates 0 + 5/20; 5 wrong images
    #   0.9: 1 missed, 0 rejected -> rates 1/2 + 0;  1 wrong image
    # A rule counting wrong images would take 0.9 and miss half of the defects.
    labels = [1, 1] + [0] * 20
    probabilities = [0.3, 0.9] + [0.01 * k for k in range(1, 16)] + [0.4, 0.5, 0.6, 0.7, 0.8]
    assert _balanced(labels, probabilities) == (0.3, 0, 5)
    # Many defects, few OK images: 5 defects below the OK image at 0.5, 15 above it.
    #   0.2: 0 missed, 1 rejected -> rates 0 + 1/2;  1 wrong image
    #   0.6: 5 missed, 0 rejected -> rates 5/20 + 0; 5 wrong images
    # A rule counting wrong images would take 0.2 and reject half of the good parts.
    high = [0.6 + 0.025 * k for k in range(15)]
    labels = [1] * 20 + [0, 0]
    probabilities = [0.2, 0.25, 0.3, 0.35, 0.4, *high, 0.1, 0.5]
    assert _balanced(labels, probabilities) == (0.6, 5, 0)


def test_balanced_threshold_compares_exactly_not_in_floats() -> None:
    # 10 defects, 10 OK. 0.4: 1 missed, 2 rejected; 0.6: 3 missed, 0 rejected: both exactly
    # 3/10, so the fewest missed wins. In floats 0.1 + 0.2 = 0.30000000000000004 > 0.3 + 0.0 and
    # the comparison would take 0.6, with three defects missed instead of one.
    assert 1 / 10 + 2 / 10 > 3 / 10 + 0 / 10  # the trap is real on this machine
    defects = [0.30, 0.40, 0.50, 0.60, 0.70, 0.75, 0.80, 0.85, 0.90, 0.95]
    ok = [0.05, 0.06, 0.07, 0.08, 0.09, 0.10, 0.31, 0.32, 0.51, 0.52]
    # 0.30: (0, 4) -> 40; 0.40: (1, 2) -> 30; 0.50: (2, 2) -> 40; 0.60: (3, 0) -> 30; then more.
    assert _balanced([1] * 10 + [0] * 10, defects + ok) == (0.40, 1, 2)


def test_balanced_threshold_without_ok_images_misses_no_defect() -> None:
    # Not reachable from the job (it needs OK training images); defined, never a division.
    assert _balanced([1, 1, 1], [0.3, 0.2, 0.9]) == (0.2, 0, 0)


def test_balanced_threshold_refuses_bad_input() -> None:
    with pytest.raises(ValueError):
        metrics.choose_balanced_threshold([0, 0], [0.1, 0.2])  # no defect
    with pytest.raises(ValueError):
        metrics.choose_balanced_threshold([0, 1], [0.1, float("nan")])
    with pytest.raises(ValueError):
        metrics.choose_balanced_threshold([0, 1], [0.1, float("inf")])
    with pytest.raises(ValueError):
        metrics.choose_balanced_threshold([0, 1, 1], [0.1, 0.2])


def _errors(labels: list[int], probabilities: list[float], threshold: float) -> tuple[int, int]:
    missed = sum(1 for y, p in zip(labels, probabilities, strict=True) if y == 1 and p < threshold)
    rejected = sum(1 for y, p in zip(labels, probabilities, strict=True) if y == 0 and p >= threshold)
    return missed, rejected


@pytest.mark.parametrize("seed", range(8))
def test_balanced_threshold_is_the_exact_minimum_over_every_threshold(seed: int) -> None:
    rng = np.random.default_rng(seed)
    for _ in range(40):
        defect_count, ok_count = int(rng.integers(1, 30)), int(rng.integers(1, 30))
        labels = [1] * defect_count + [0] * ok_count
        probabilities = [float(v) for v in np.round(rng.random(defect_count + ok_count), 1)]  # many ties
        choice = metrics.choose_balanced_threshold(labels, probabilities)
        assert (choice.missed, choice.false_rejects) == _errors(labels, probabilities, choice.threshold)
        assert choice.threshold in probabilities[:defect_count]
        chosen = Fraction(choice.missed, defect_count) + Fraction(choice.false_rejects, ok_count)
        # Every threshold that changes a verdict: each probability, and one above them all.
        for threshold in {*probabilities, 2.0}:
            missed, rejected = _errors(labels, probabilities, threshold)
            other = Fraction(missed, defect_count) + Fraction(rejected, ok_count)
            assert other >= chosen
            if other == chosen:
                assert missed >= choice.missed  # among equals, the fewest missed


def test_tradeoff_without_an_own_rate_has_only_the_usual_rates() -> None:
    labels = [1] * 40 + [0] * 5
    probabilities = [(k + 1) / 40 for k in range(40)] + [0.01, 0.03, 0.06, 0.2, 0.9]
    rows = metrics.threshold_tradeoff(labels, probabilities, None)
    assert [row["max_miss_rate_permille"] for row in rows] == [0, 5, 10, 20, 30, 50, 100]
    assert rows == metrics.threshold_tradeoff(labels, probabilities, 10)  # a usual rate adds no row


NETWORKS = ("segformer", "unetpp")


def _choose(both: tuple[int, int], segformer: tuple[int, int], unetpp: tuple[int, int]) -> tuple[str, ...]:
    counts = {NETWORKS: {7: both}, ("segformer",): {7: segformer}, ("unetpp",): {7: unetpp}}
    return metrics.choose_fusion_networks(counts, NETWORKS)[7]


def test_fusion_keeps_both_networks_by_default() -> None:
    assert _choose((40, 100), (40, 100), (40, 100)) == NETWORKS
    assert _choose((40, 100), (44, 100), (30, 100)) == NETWORKS  # better, but within the margin


def test_fusion_chooses_a_single_network_only_above_the_margin() -> None:
    assert _choose((40, 100), (10, 100), (46, 100)) == ("unetpp",)
    assert _choose((0, 120), (0, 80), (40, 100)) == ("unetpp",)  # the real case: the mean sees nothing
    assert _choose((40, 100), (10, 100), (45, 100)) == NETWORKS  # exactly the margin keeps both
    assert _choose((8, 20), (9, 20), (1, 20)) == NETWORKS  # 0.45 - 0.40, exactly the margin again


def test_fusion_between_two_qualifying_networks() -> None:
    assert _choose((10, 100), (50, 100), (60, 100)) == ("unetpp",)
    assert _choose((10, 100), (50, 100), (50, 100)) == ("segformer",)  # tie: canonical order


def test_fusion_with_empty_unions() -> None:
    assert _choose((0, 0), (0, 0), (0, 0)) == NETWORKS
    assert _choose((0, 0), (0, 10), (0, 5)) == NETWORKS  # IoU 0 everywhere


def test_fusion_choice_per_class_and_bad_counts() -> None:
    counts = {
        NETWORKS: {1: (0, 100), 2: (80, 100)},
        ("segformer",): {1: (0, 90), 2: (82, 100)},
        ("unetpp",): {1: (40, 100), 2: (50, 100)},
    }
    assert metrics.choose_fusion_networks(counts, NETWORKS) == {1: ("unetpp",), 2: NETWORKS}
    with pytest.raises(ValueError):
        metrics.choose_fusion_networks({**counts, ("unetpp",): {1: (40, 100)}}, NETWORKS)
    with pytest.raises(ValueError):
        metrics.choose_fusion_networks({**counts, ("unetpp",): {1: (5, 4), 2: (0, 0)}}, NETWORKS)


def _row(rate: int, threshold: float, missed: int, false_rejects: int) -> dict[str, int | float]:
    return {"max_miss_rate_permille": rate, "threshold": threshold, "missed": missed, "false_rejects": false_rejects}


def test_tradeoff_on_hand_computed_rates() -> None:
    defects = [(k + 1) / 40 for k in range(40)]
    labels = [1] * 40 + [0] * 5
    probabilities = defects + [0.01, 0.03, 0.06, 0.2, 0.9]
    # Allowed misses floor(rate * 40 / 1000): 0, 0, 0, 0, 1 (own 25), 1, 2, 4.
    assert metrics.threshold_tradeoff(labels, probabilities, 25) == [
        _row(0, defects[0], 0, 4),
        _row(5, defects[0], 0, 4),
        _row(10, defects[0], 0, 4),
        _row(20, defects[0], 0, 4),
        _row(25, defects[1], 1, 3),
        _row(30, defects[1], 1, 3),
        _row(50, defects[2], 2, 2),
        _row(100, defects[4], 4, 2),
    ]


def test_tradeoff_on_separable_data_is_one_threshold() -> None:
    rows = metrics.threshold_tradeoff([0, 0, 1, 1], [0.1, 0.2, 0.8, 0.9], 10)
    assert rows == [_row(rate, 0.8, 0, 0) for rate in (0, 5, 10, 20, 30, 50, 100)]  # own rate once


def test_tradeoff_when_the_rate_allows_more_misses_than_there_are_defects() -> None:
    rows = metrics.threshold_tradeoff([1, 1, 0], [0.3, 0.7, 0.5], 1000)
    assert rows[0] == _row(0, 0.3, 0, 1)
    # 1000 permille of 2 defects: 2 misses allowed, the highest defect probability is the threshold.
    assert rows[-1] == _row(1000, 0.7, 1, 0)
    assert len(rows) == 8


def test_tradeoff_rows_match_choose_threshold_and_are_monotone() -> None:
    rng = np.random.default_rng(11)
    for _ in range(50):
        labels = rng.integers(0, 2, size=60)
        labels[0] = 1
        probabilities = np.round(rng.random(60), 2)
        own = int(rng.integers(0, 201))
        rows = metrics.threshold_tradeoff(labels, probabilities, own)
        rates = [row["max_miss_rate_permille"] for row in rows]
        assert rates == sorted({0, 5, 10, 20, 30, 50, 100, own})
        for row in rows:
            choice = metrics.choose_threshold(labels, probabilities, row["max_miss_rate_permille"])
            assert (row["threshold"], row["missed"], row["false_rejects"]) == (choice.threshold, choice.missed, choice.false_rejects)
        for before, after in itertools.pairwise(rows):
            assert before["threshold"] <= after["threshold"]
            assert before["missed"] <= after["missed"]
            assert before["false_rejects"] >= after["false_rejects"]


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
