"""Learning-curve estimate with a reduced PatchCore (docs/evaluare-dataset.md, "Estimare").

"Are there enough OK pictures?" answered with the cheapest model: for 4 cross-validation folds
over the OK train images and for 25/50/75/100% of the remaining OK images, a memory bank of
at most 20000 patches is built and the held-out OK images and all defect train images are
scored (largest distance of one of their patches to the bank). The AUROC per point, averaged
over the folds, is extrapolated with ``1 - AUROC = a * n^(-b)`` to the project's target.

Only the train part is used: the caller never passes a test image, and ``select_images``
refuses one. Folds are made of whole near-duplicate groups: a held-out picture whose copy sits
in the memory bank would score as perfectly normal and inflate the AUROC. Every random choice
has a fixed seed, so the same data gives the same result. PyTorch is imported inside the
functions that need it.
"""

from __future__ import annotations

import math
from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from typing import Any, Final

import numpy as np
import numpy.typing as npt

from licenta_ml.dataset_quality.quantity import round_half_up
from licenta_ml.dataset_quality.types import Finding, GroupResult, ImageEntry, ProgressSink

MIN_OK_TRAIN_IMAGES: Final = 16
MIN_DEFECT_TRAIN_IMAGES: Final = 4
MAX_OK_IMAGES: Final = 600
MAX_DEFECT_IMAGES: Final = 300
FOLDS: Final = 4
FRACTIONS: Final = (0.25, 0.50, 0.75, 1.00)
MAX_BANK_PATCHES: Final = 20_000
SEED: Final = 20260502

WEAK_SEPARATION: Final = 0.70
"""``weak_separation`` below this AUROC at 100%."""

MIN_IMPROVING_EXPONENT: Final = 0.05
"""A fitted exponent ``b`` below this means the curve is flat."""

MAX_NEEDED_FACTOR: Final = 20
"""``ok_train_needed`` is left out when it exceeds this many times the current OK images."""

MIN_ERROR: Final = 1e-4
"""``1 - AUROC`` is clamped to this before taking logarithms."""

_CHUNK_BYTES: Final = {"cuda": 256 * 1024 * 1024, "cpu": 64 * 1024 * 1024}
"""Largest distance matrix computed at once."""


@dataclass(frozen=True, slots=True)
class EstimateSelection:
    ok_ids: tuple[int, ...]
    defect_ids: tuple[int, ...]
    ok_groups: tuple[int, ...] = ()
    """Near-duplicate group of each OK image, parallel to ``ok_ids``; empty: every image alone."""

    def groups(self) -> tuple[int, ...]:
        """One key per OK image; images without a group get a key of their own."""
        if not self.ok_groups:
            return tuple(-image_id for image_id in self.ok_ids)
        return tuple(
            group if group > 0 else -image_id
            for image_id, group in zip(self.ok_ids, self.ok_groups, strict=True)
        )


def select_images(entries: Sequence[ImageEntry]) -> EstimateSelection:
    """The OK and defect train images the estimate uses, capped deterministically.

    ``entries`` must already be the readable images; test images are dropped here as a second
    line of defence (the fixed test set never enters the estimate).
    """
    group_of = {e.id: e.group for e in entries if e.split == "train" and e.label == "ok"}
    ok = sorted(group_of)
    defect = sorted(e.id for e in entries if e.split == "train" and e.label == "defect")
    ok_ids = _cap(ok, MAX_OK_IMAGES, 1)
    return EstimateSelection(
        ok_ids, _cap(defect, MAX_DEFECT_IMAGES, 2), tuple(group_of[i] for i in ok_ids)
    )


def has_enough_data(selection: EstimateSelection) -> bool:
    """Enough OK and defect images, and enough distinct groups to give every fold one."""
    return (
        len(selection.ok_ids) >= MIN_OK_TRAIN_IMAGES
        and len(selection.defect_ids) >= MIN_DEFECT_TRAIN_IMAGES
        and len(set(selection.groups())) >= FOLDS
    )


def assign_folds(groups: Sequence[int], generator: np.random.Generator) -> npt.NDArray[np.int64]:
    """The fold of every image. All images of a group share a fold; the folds are as equal in
    size as whole groups allow (largest groups first, each into the smallest fold so far)."""
    keys, inverse, counts = np.unique(np.asarray(groups, dtype=np.int64), return_inverse=True, return_counts=True)
    order = generator.permutation(keys.size)
    order = order[np.argsort(-counts[order], kind="stable")]
    sizes = np.zeros(FOLDS, dtype=np.int64)
    fold_of_group = np.empty(keys.size, dtype=np.int64)
    for group in order:
        fold = int(np.argmin(sizes))
        fold_of_group[group] = fold
        sizes[fold] += counts[group]
    return fold_of_group[inverse]


def _cap(ids: list[int], limit: int, stream: int) -> tuple[int, ...]:
    """At most ``limit`` ids, spread over the whole range (a seeded shuffle of the sorted ids)."""
    if len(ids) <= limit:
        return tuple(ids)
    generator = np.random.default_rng((SEED, stream))
    chosen = generator.permutation(len(ids))[:limit]
    return tuple(sorted(ids[i] for i in chosen))


def auroc(negatives: npt.ArrayLike, positives: npt.ArrayLike) -> float:
    """Area under the ROC curve for "positives score higher" (Mann-Whitney U, ties count half)."""
    negative = np.asarray(negatives, dtype=np.float64).ravel()
    positive = np.asarray(positives, dtype=np.float64).ravel()
    if negative.size == 0 or positive.size == 0:
        raise ValueError("both classes are needed")
    if not (np.isfinite(negative).all() and np.isfinite(positive).all()):
        raise ValueError("scores must be finite")
    scores = np.concatenate((negative, positive))
    order = np.argsort(scores, kind="mergesort")
    ordered = scores[order]
    ranks = np.empty(scores.size, dtype=np.float64)
    # Average rank (1-based) over every run of equal scores.
    boundaries = np.flatnonzero(np.diff(ordered)) + 1
    starts = np.concatenate(([0], boundaries))
    stops = np.concatenate((boundaries, [scores.size]))
    for start, stop in zip(starts, stops, strict=True):
        ranks[order[start:stop]] = (start + stop + 1) / 2.0
    positive_rank_sum = ranks[negative.size :].sum()
    u = positive_rank_sum - positive.size * (positive.size + 1) / 2.0
    return float(u / (negative.size * positive.size))


@dataclass(frozen=True, slots=True)
class PowerLawFit:
    a: float
    b: float

    def needed(self, target: float) -> float:
        """``n`` at which ``1 - AUROC`` reaches ``1 - target`` (inf when not improving)."""
        if self.b <= 0:
            return math.inf
        return float((self.a / max(1.0 - target, MIN_ERROR)) ** (1.0 / self.b))


def fit_power_law(counts: Sequence[float], values: Sequence[float]) -> PowerLawFit | None:
    """Least squares of ``log(1 - AUROC) = log a - b log n``; None with fewer than 2 counts."""
    n = np.asarray(counts, dtype=np.float64)
    if np.unique(n).size < 2 or (n <= 0).any():
        return None
    errors = np.maximum(1.0 - np.asarray(values, dtype=np.float64), MIN_ERROR)
    slope, intercept = np.polyfit(np.log(n), np.log(errors), 1)
    return PowerLawFit(a=float(math.exp(intercept)), b=float(-slope))


def summarize_curve(
    counts: Sequence[int],
    means: Sequence[float],
    target: float,
    current_ok_train: int,
    spreads: Sequence[float] | None = None,
) -> tuple[str, int | None]:
    """The ``trend`` and ``ok_train_needed`` of the report.

    The curve counts as improving only when its gain from the first to the last point is larger
    than the spread between the folds: a curve that is only noise (classes that do not separate
    at all) can have a positive slope by chance.
    """
    if means[-1] >= target:
        return "reached", None
    fit = fit_power_law(counts, means)
    if fit is None or fit.b < MIN_IMPROVING_EXPONENT:
        return "flat", None
    if spreads is not None and means[-1] - means[0] <= max(spreads):
        return "flat", None
    needed = fit.needed(target)
    if not math.isfinite(needed) or needed > MAX_NEEDED_FACTOR * max(1, current_ok_train):
        return "improving", None
    return "improving", int(math.ceil(needed))


def run_estimate(
    selection: EstimateSelection,
    patches: Mapping[int, npt.NDArray[np.float16]],
    device: str,
    target: float,
    current_ok_train: int,
    progress: ProgressSink,
) -> GroupResult:
    """``patches`` holds [1024, 128] features for (at least) the selected images.

    Images of the selection without patch features (unreadable at extraction time) are left
    out; if too few remain the group is skipped.
    """
    kept = [(i, group) for i, group in zip(selection.ok_ids, selection.groups(), strict=True) if i in patches]
    ok_ids = [i for i, _ in kept]
    ok_groups = [group for _, group in kept]
    defect_ids = [i for i in selection.defect_ids if i in patches]
    if not has_enough_data(EstimateSelection(tuple(ok_ids), tuple(defect_ids), tuple(ok_groups))):
        return GroupResult.skipped("estimate", "not_enough_data")

    from licenta_ml.models.backbone import import_torch, release_cuda_cache  # noqa: PLC0415

    torch = import_torch()
    try:
        counts, means, spreads = _learning_curve(
            torch, ok_ids, ok_groups, defect_ids, patches, device, progress
        )
    finally:
        release_cuda_cache(torch)

    trend, needed = summarize_curve(counts, means, target, current_ok_train, spreads)
    current = means[-1]
    findings: list[Finding] = []
    current_permille = int(math.floor(current * 1000))
    target_permille = round_half_up(target * 1000)
    if trend != "reached":
        values = {
            "current_permille": current_permille,
            "target_permille": target_permille,
            "trend": 1 if trend == "improving" else 0,
            "ok_train_have": current_ok_train,
        }
        if needed is not None:
            values["ok_train_needed"] = needed
        findings.append(
            Finding(code="estimate_below_target", group="estimate", severity="warning", values=values)
        )
    if current < WEAK_SEPARATION:
        findings.append(
            Finding(
                code="weak_separation",
                group="estimate",
                severity="warning",
                values={"current_permille": current_permille},
            )
        )

    span = target - 0.5
    score = 100.0 * min(1.0, max(0.0, (current - 0.5) / span)) if span > 0 else 0.0
    estimate: dict[str, object] = {
        "metric": "auroc",
        "target": target,
        "points": [
            {"ok_train_images": count, "value": mean, "spread": spread}
            for count, mean, spread in zip(counts, means, spreads, strict=True)
        ],
        "trend": trend,
        "ok_train_needed": needed,
    }
    return GroupResult(
        name="estimate",
        status="done",
        score=round_half_up(score),
        findings=tuple(findings),
        estimate=estimate,
    )


def _learning_curve(
    torch: Any,
    ok_ids: list[int],
    ok_groups: list[int],
    defect_ids: list[int],
    patches: Mapping[int, npt.NDArray[np.float16]],
    device: str,
    progress: ProgressSink,
) -> tuple[list[int], list[float], list[float]]:
    fold_of = assign_folds(ok_groups, np.random.default_rng((SEED, 3)))
    smallest_pool = min(int((fold_of != fold).sum()) for fold in range(FOLDS))
    counts = [max(1, int(math.floor(fraction * smallest_pool))) for fraction in FRACTIONS]

    ok_stack = _stack(torch, [patches[i] for i in ok_ids], device)
    defect_stack = _stack(torch, [patches[i] for i in defect_ids], device)
    values = np.zeros((FOLDS, len(FRACTIONS)), dtype=np.float64)
    steps = FOLDS * len(FRACTIONS)
    try:
        for fold in range(FOLDS):
            held_out = np.flatnonzero(fold_of == fold)
            pool = np.flatnonzero(fold_of != fold)
            # Nested subsets: 25% is part of 50%, and so on, so the curve measures more data.
            pool = pool[np.random.default_rng((SEED, 4, fold)).permutation(pool.size)]
            for column, count in enumerate(counts):
                progress.raise_if_cancelled()
                bank = _memory_bank(torch, ok_stack, pool[:count], (SEED, 5, fold, column))
                ok_scores = _image_scores(torch, ok_stack, held_out, bank, device)
                defect_scores = _image_scores(
                    torch, defect_stack, np.arange(len(defect_ids)), bank, device
                )
                del bank
                values[fold, column] = auroc(ok_scores, defect_scores)
                progress.report((fold * len(FRACTIONS) + column + 1) / steps)
    finally:
        del ok_stack, defect_stack
    means = [round(float(v), 4) for v in values.mean(axis=0)]
    spreads = [round(float(v), 4) for v in values.std(axis=0)]
    return counts, means, spreads


def _stack(torch: Any, arrays: list[npt.NDArray[np.float16]], device: str) -> Any:
    """[k, 1024, 128] float16 on ``device`` (≈ 256 KiB per image; at most 900 images)."""
    return torch.from_numpy(np.stack(arrays)).to(device)


def _memory_bank(torch: Any, stack: Any, members: npt.NDArray[np.int64], seed: tuple[int, ...]) -> Any:
    """All patches of ``members``, randomly subsampled to MAX_BANK_PATCHES, as float32."""
    patches = stack.index_select(0, torch.as_tensor(members, device=stack.device)).flatten(0, 1)
    if patches.shape[0] > MAX_BANK_PATCHES:
        chosen = np.random.default_rng(seed).choice(patches.shape[0], MAX_BANK_PATCHES, replace=False)
        chosen.sort()
        patches = patches.index_select(0, torch.as_tensor(chosen, device=stack.device))
    return patches.float()


def _image_scores(
    torch: Any, stack: Any, members: npt.NDArray[np.int64], bank: Any, device: str
) -> npt.NDArray[np.float64]:
    """Per image: the largest distance of one of its patches to its nearest bank patch."""
    patches_per_image = stack.shape[1]
    bank_norms = (bank * bank).sum(dim=1)
    row_bytes = bank.shape[0] * 4
    images_per_chunk = max(1, _CHUNK_BYTES.get(device, _CHUNK_BYTES["cpu"]) // (row_bytes * patches_per_image))
    scores = np.empty(members.size, dtype=np.float64)
    with torch.inference_mode():
        for start in range(0, members.size, images_per_chunk):
            chunk = members[start : start + images_per_chunk]
            index = torch.as_tensor(chunk, device=stack.device)
            queries = stack.index_select(0, index).flatten(0, 1).float()
            squared = (queries * queries).sum(dim=1, keepdim=True) + bank_norms.unsqueeze(0)
            squared = squared.addmm_(queries, bank.T, alpha=-2.0)
            nearest = squared.min(dim=1).values.clamp_(min=0.0).sqrt_()
            per_image = nearest.view(chunk.size, patches_per_image).max(dim=1).values
            scores[start : start + chunk.size] = per_image.double().cpu().numpy()
            del queries, squared, nearest, per_image
    return scores
