"""Measurements of the training job (docs/antrenare.md, "Drumul unui job de antrenare" 5 and 7).

Everything here is exact and deterministic: AUROC by ranks with ties counted half, Clopper-
Pearson intervals from the regularised incomplete beta function (``math.lgamma`` and a
continued fraction, inverted by bisection; no SciPy), and the two threshold rules: the balanced
one (the automatic rule, compared in exact integers) and the miss-rate limit, written so that
ties and the 0 permille case follow from one definition.
"""

from __future__ import annotations

import math
from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from fractions import Fraction
from typing import Final

import numpy as np
import numpy.typing as npt

from licenta_ml.dataset_quality.estimate import auroc as _auroc

CONFIDENCE_LEVEL: Final = 0.95
REPORT_DECIMALS: Final = 4
"""Proportions, intervals, AUROCs and IoUs are reported with 4 decimals (rounding is monotone,
so ``low <= value <= high`` still holds after it)."""

MAX_REPORTED_IDS: Final = 200

_BETA_EPS: Final = 1e-15
_BETA_TINY: Final = 1e-300
_BETA_MAX_TERMS: Final = 10_000
_BISECTION_STEPS: Final = 200


def auroc(labels: Sequence[int] | npt.NDArray[np.int8], scores: Sequence[float] | npt.NDArray[np.float64]) -> float:
    """AUROC for "defects (label 1) score higher"; ties between classes count half."""
    label_array = np.asarray(labels, dtype=np.int64)
    score_array = np.asarray(scores, dtype=np.float64)
    if label_array.shape != score_array.shape:
        raise ValueError("labels and scores differ in length")
    return _auroc(score_array[label_array == 0], score_array[label_array == 1])


def report_number(value: float) -> float:
    """A finite number rounded for the report."""
    if not math.isfinite(value):
        raise ValueError("not a finite number")
    rounded = round(float(value), REPORT_DECIMALS)
    return 0.0 if rounded == 0 else rounded  # never "-0.0"


# ---- threshold -----------------------------------------------------------------------------


@dataclass(frozen=True, slots=True)
class ThresholdChoice:
    threshold: float
    missed: int
    """Defect images with probability below the threshold."""
    false_rejects: int
    """OK images with probability at or above the threshold."""
    allowed_misses: int | None
    """Misses the rate allowed (``choose_threshold``); None for the balanced rule, which has
    no such limit."""


def _threshold_inputs(
    labels: Sequence[int] | npt.NDArray[np.int8],
    probabilities: Sequence[float] | npt.NDArray[np.float64],
) -> tuple[npt.NDArray[np.float64], npt.NDArray[np.float64]]:
    """The defect and the OK probabilities, each sorted ascending."""
    label_array = np.asarray(labels, dtype=np.int64)
    probability_array = np.asarray(probabilities, dtype=np.float64)
    if label_array.shape != probability_array.shape or label_array.ndim != 1:
        raise ValueError("labels and probabilities differ")
    if not np.isfinite(probability_array).all():
        raise ValueError("probabilities must be finite")
    defects = np.sort(probability_array[label_array == 1], kind="stable")
    if defects.size == 0:
        raise ValueError("no defect images")
    return defects, np.sort(probability_array[label_array == 0], kind="stable")


def choose_balanced_threshold(
    labels: Sequence[int] | npt.NDArray[np.int8],
    probabilities: Sequence[float] | npt.NDArray[np.float64],
) -> ThresholdChoice:
    """The threshold with the lowest ``missed / defects + false_rejects / ok`` on these images
    (the automatic rule: the miss rate and the false reject rate weigh the same, whatever the
    number of images of each kind).

    Same verdict as everywhere: an image is DEFECT when its probability is >= the threshold, a
    defect is missed when strictly below. The candidates are the distinct defect probabilities,
    and no other threshold can do better: between two neighbouring candidates the higher one
    misses the same defects and rejects no more OK images; below the lowest candidate nothing
    more is caught; above the highest every defect is missed, a sum of at least 1, which the
    lowest candidate (no miss, a false reject rate of at most 1) never exceeds.

    The sums are compared exactly, as the integers ``missed * ok + false_rejects * defects``
    (both sums multiplied by ``defects * ok``): two candidates with the same sum are never
    separated by a rounding of floats. Ties go to the fewest missed defects, the safe direction;
    as each candidate misses strictly more defects than the one below it, that is the lowest of
    the tied thresholds and the choice is unique.

    Without any OK image there is no false reject to weigh: every sum is 0 and the tie rule
    gives the lowest defect probability (no defect missed). The training job cannot get here
    (it refuses to start with fewer than ``2 * folds`` OK training images); the case is defined
    so that the function never divides by a count.
    """
    defects, ok = _threshold_inputs(labels, probabilities)
    candidates = np.unique(defects)  # ascending
    missed = np.searchsorted(defects, candidates, side="left")
    false_rejects = ok.size - np.searchsorted(ok, candidates, side="left")
    defect_count, ok_count = int(defects.size), int(ok.size)
    best = min(
        range(candidates.size),
        key=lambda index: (
            int(missed[index]) * ok_count + int(false_rejects[index]) * defect_count,  # exact
            int(missed[index]),
        ),
    )
    return ThresholdChoice(float(candidates[best]), int(missed[best]), int(false_rejects[best]), None)


def choose_threshold(
    labels: Sequence[int] | npt.NDArray[np.int8],
    probabilities: Sequence[float] | npt.NDArray[np.float64],
    max_miss_rate_permille: int,
) -> ThresholdChoice:
    """The highest threshold whose miss rate on these images is at most the permille.

    An image is DEFECT when its probability is >= the threshold, so a defect is missed when its
    probability is strictly below it. With ``n`` defects, the rate ``missed / n`` is at most
    ``p / 1000`` exactly when ``missed <= floor(p * n / 1000) = m`` (integer arithmetic). With
    the defect probabilities sorted ascending, ``d[m]`` (0-based) is that threshold: below it
    lie at most ``m`` defects (ties with ``d[m]`` are counted as caught), and any higher value
    would leave at least ``m + 1`` below. At 0 permille ``m = 0``: the threshold is the lowest
    defect probability and no defect is missed. ``n`` small: ``m`` is often 0 (one miss in 16
    is already 62.5 permille), which the report shows through the image counts.
    """
    if not 0 <= max_miss_rate_permille <= 1000:
        raise ValueError("permille out of range")
    defects, ok = _threshold_inputs(labels, probabilities)
    allowed = (max_miss_rate_permille * int(defects.size)) // 1000
    threshold = float(defects[allowed]) if allowed < defects.size else float(defects[-1])
    missed = int((defects < threshold).sum())
    false_rejects = int((ok >= threshold).sum())
    return ThresholdChoice(threshold, missed, false_rejects, allowed)


TRADEOFF_RATES_PERMILLE: Final = (0, 5, 10, 20, 30, 50, 100)


def threshold_tradeoff(
    labels: Sequence[int] | npt.NDArray[np.int8],
    probabilities: Sequence[float] | npt.NDArray[np.float64],
    own_rate_permille: int | None,
) -> list[dict[str, int | float]]:
    """``choose_threshold`` at the usual rates, ascending by rate (each rate once): what each
    allowed miss rate would cost in rejected OK images on the same out-of-fold probabilities
    the threshold was chosen from. ``own_rate_permille``: the rate of a run whose threshold
    came from ``choose_threshold``, added to the rows; None for a run that used the balanced
    rule, which has no rate of its own."""
    rates = set(TRADEOFF_RATES_PERMILLE)
    if own_rate_permille is not None:
        rates.add(own_rate_permille)
    rows: list[dict[str, int | float]] = []
    for rate in sorted(rates):
        choice = choose_threshold(labels, probabilities, rate)
        rows.append({
            "max_miss_rate_permille": rate,
            "threshold": choice.threshold,
            "missed": choice.missed,
            "false_rejects": choice.false_rejects,
        })
    return rows


# ---- Clopper-Pearson -----------------------------------------------------------------------


@dataclass(frozen=True, slots=True)
class Proportion:
    value: float
    low: float
    high: float

    def as_report(self) -> dict[str, float]:
        return {
            "value": report_number(self.value),
            "low": report_number(self.low),
            "high": report_number(self.high),
        }


def clopper_pearson(successes: int, trials: int, confidence: float = CONFIDENCE_LEVEL) -> Proportion:
    """The proportion and its exact two-sided interval (equal tails of (1 - confidence) / 2)."""
    if trials < 1 or not 0 <= successes <= trials:
        raise ValueError("invalid counts")
    if not 0 < confidence < 1:
        raise ValueError("invalid confidence")
    tail = (1.0 - confidence) / 2.0
    low = 0.0 if successes == 0 else beta_quantile(tail, successes, trials - successes + 1)
    high = 1.0 if successes == trials else beta_quantile(1.0 - tail, successes + 1, trials - successes)
    value = successes / trials
    return Proportion(value=value, low=min(low, value), high=max(high, value))


def regularized_beta(x: float, a: float, b: float) -> float:
    """I_x(a, b), the CDF of Beta(a, b) at x (Lentz's continued fraction, Numerical Recipes)."""
    if a <= 0 or b <= 0:
        raise ValueError("invalid shape")
    if x <= 0.0:
        return 0.0
    if x >= 1.0:
        return 1.0
    log_front = (
        math.lgamma(a + b) - math.lgamma(a) - math.lgamma(b) + a * math.log(x) + b * math.log1p(-x)
    )
    front = math.exp(log_front)
    # The fraction converges fast for x < (a + 1) / (a + b + 2); otherwise use the symmetry.
    if x < (a + 1.0) / (a + b + 2.0):
        return front * _beta_fraction(x, a, b) / a
    return 1.0 - front * _beta_fraction(1.0 - x, b, a) / b


def _beta_fraction(x: float, a: float, b: float) -> float:
    qab = a + b
    qap = a + 1.0
    qam = a - 1.0
    c = 1.0
    d = 1.0 - qab * x / qap
    if abs(d) < _BETA_TINY:
        d = _BETA_TINY
    d = 1.0 / d
    h = d
    for m in range(1, _BETA_MAX_TERMS + 1):
        m2 = 2 * m
        aa = m * (b - m) * x / ((qam + m2) * (a + m2))
        d = 1.0 + aa * d
        if abs(d) < _BETA_TINY:
            d = _BETA_TINY
        c = 1.0 + aa / c
        if abs(c) < _BETA_TINY:
            c = _BETA_TINY
        d = 1.0 / d
        h *= d * c
        aa = -(a + m) * (qab + m) * x / ((a + m2) * (qap + m2))
        d = 1.0 + aa * d
        if abs(d) < _BETA_TINY:
            d = _BETA_TINY
        c = 1.0 + aa / c
        if abs(c) < _BETA_TINY:
            c = _BETA_TINY
        d = 1.0 / d
        delta = d * c
        h *= delta
        if abs(delta - 1.0) < _BETA_EPS:
            return h
    raise ArithmeticError("incomplete beta did not converge")  # pragma: no cover


def beta_quantile(probability: float, a: float, b: float) -> float:
    """The x with I_x(a, b) = probability, by bisection (the CDF is increasing in x)."""
    if not 0.0 < probability < 1.0:
        raise ValueError("invalid probability")
    low, high = 0.0, 1.0
    for _ in range(_BISECTION_STEPS):
        middle = (low + high) / 2.0
        if middle in (low, high):
            break
        if regularized_beta(middle, a, b) < probability:
            low = middle
        else:
            high = middle
    return (low + high) / 2.0


# ---- confusion matrix and per-type numbers -------------------------------------------------


@dataclass(frozen=True, slots=True)
class Confusion:
    true_positives: int
    false_negatives: int
    false_positives: int
    true_negatives: int

    @staticmethod
    def of(labels: Sequence[int], verdicts: Sequence[bool]) -> Confusion:
        if len(labels) != len(verdicts):
            raise ValueError("labels and verdicts differ")
        tp = sum(1 for label, defect in zip(labels, verdicts, strict=True) if label == 1 and defect)
        fn = sum(1 for label, defect in zip(labels, verdicts, strict=True) if label == 1 and not defect)
        fp = sum(1 for label, defect in zip(labels, verdicts, strict=True) if label == 0 and defect)
        tn = sum(1 for label, defect in zip(labels, verdicts, strict=True) if label == 0 and not defect)
        return Confusion(tp, fn, fp, tn)


@dataclass(slots=True)
class TypeTally:
    """Running per-type numbers over the test images (docs/api.md, ``test.defect_types``)."""

    images: int = 0
    detected: int = 0
    type_correct: int = 0
    intersection: int = 0
    union: int = 0

    def as_report(self, class_index: int) -> dict[str, object]:
        return {
            "class_index": class_index,
            "images": self.images,
            "detected": self.detected,
            "type_correct": self.type_correct,
            "iou": report_number(self.intersection / self.union) if self.union > 0 else None,
        }


def tally_types(
    tallies: dict[int, TypeTally],
    *,
    truth: npt.NDArray[np.uint8] | None,
    predicted_map: npt.NDArray[np.uint8],
    is_defect: bool,
    predicted_type: int | None,
) -> None:
    """Adds one test image to ``tallies`` (keys: the active class indexes).

    ``truth``: the mask in class indexes, or None for an image without one. An OK image has an
    all-background truth (the caller passes zeros); a defect image without a mask has no known
    truth and is left out of every per-type number. Pixels of a class that is not active (an
    inactive or unknown type) are excluded from the IoU, as they are from the training loss.
    ``predicted_map`` is the fused segmentation (class indexes), whatever the verdict.
    """
    if truth is None:
        return
    active = np.zeros(256, dtype=bool)
    for class_index in tallies:
        active[class_index] = True
    present = np.flatnonzero(np.bincount(truth.ravel(), minlength=256))
    mask_types = {int(c) for c in present if c != 0}
    known = active[truth] | (truth == 0)
    for class_index, tally in tallies.items():
        if class_index in mask_types:
            tally.images += 1
            if is_defect:
                tally.detected += 1
                if predicted_type is not None and predicted_type in mask_types:
                    tally.type_correct += 1
        truth_c = (truth == class_index) & known
        predicted_c = (predicted_map == class_index) & known
        tally.intersection += int(np.count_nonzero(truth_c & predicted_c))
        tally.union += int(np.count_nonzero(truth_c | predicted_c))


# ---- choice of the fusion networks ---------------------------------------------------------

SINGLE_NETWORK_MARGIN: Final = Fraction(5, 100)
"""A class listens to a single network only when that network's out-of-fold IoU beats the IoU
of both networks together by more than this (compared exactly, without rounding)."""


def choose_fusion_networks(
    counts: Mapping[tuple[str, ...], Mapping[int, tuple[int, int]]],
    networks: Sequence[str],
) -> dict[int, tuple[str, ...]]:
    """Per class, the networks the ``class_networks`` fusion listens to.

    ``counts``: candidate (``tuple(networks)`` for both, ``(name,)`` for each network alone) ->
    class index -> (intersection, union) accumulated over the out-of-fold predictions. Both
    networks by default; a single network only when its IoU exceeds the both-IoU by more than
    ``SINGLE_NETWORK_MARGIN``; between two such singles the higher IoU, a tie to the first in
    ``networks``. A class whose union is 0 for every candidate keeps both (an IoU of an empty
    union counts as 0 otherwise)."""
    both = tuple(networks)
    singles = [(name,) for name in networks]
    classes = sorted(counts[both])
    if any(sorted(counts[c]) != classes for c in singles):
        raise ValueError("candidates differ in classes")
    choice: dict[int, tuple[str, ...]] = {}
    for class_index in classes:
        ious = {c: _exact_iou(*counts[c][class_index]) for c in (both, *singles)}
        if all(counts[c][class_index][1] == 0 for c in ious):
            choice[class_index] = both
            continue
        best = both
        for single in singles:
            if ious[single] - ious[both] > SINGLE_NETWORK_MARGIN and (best == both or ious[single] > ious[best]):
                best = single
        choice[class_index] = best
    return choice


def _exact_iou(intersection: int, union: int) -> Fraction:
    if not 0 <= intersection <= union:
        raise ValueError("invalid counts")
    return Fraction(intersection, union) if union > 0 else Fraction(0)


def first_ids(ids: Sequence[int]) -> list[int]:
    """At most MAX_REPORTED_IDS ids, ascending."""
    return sorted(ids)[:MAX_REPORTED_IDS]
