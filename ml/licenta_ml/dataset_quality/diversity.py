"""Diversity checks from global embeddings (docs/evaluare-dataset.md, "Diversitate").

Distances are ``1 - cosine`` between L2-normalised embeddings (0 = same direction, 2 =
opposite). Only OK images take part. Pure NumPy over arrays; the nearest-neighbour search
works in row chunks, so memory stays bounded for 20000 images.

The thresholds were calibrated on synthetic images with the real backbone (see the step 5
report): they are a starting point, not values measured on real production pictures.
"""

from __future__ import annotations

from collections.abc import Sequence
from typing import Final

import numpy as np
import numpy.typing as npt

from licenta_ml.dataset_quality.quantity import round_half_up
from licenta_ml.dataset_quality.types import Finding, GroupResult, Split

MIN_OK_TRAIN_IMAGES: Final = 8
"""Below this the group is skipped (not_enough_data)."""

REDUNDANT_DISTANCE: Final = 0.0006
"""Two OK images closer than this are the same picture for the network.

Measured (synthetic scenes, 256x256 input, real backbone): the same picture shifted by 1-2 px
0.0001-0.0006, re-saved as JPEG q90 median 0.0002 (p90 0.0004); but JPEG q75 ~0.0012 and a
0.8 px blur ~0.003 already overlap the nearest-neighbour distances of a genuinely varied set
of 300 shots (min 0.0007, median 0.0012), because averaging layer3 over the whole picture
hardly changes when a part moves. The threshold therefore only catches (almost) exact copies;
re-encoded or blurred copies are left to the pixel check ``near_duplicates``."""

LOW_DIVERSITY_SHARE: Final = 0.30
"""``low_diversity`` when at least this share of the OK train images is redundant."""

UNUSUAL_MAD_FACTOR: Final = 6.0
"""An OK image is unusual when its nearest OK neighbour is farther than
``median + UNUSUAL_MAD_FACTOR * 1.4826 * MAD`` of those distances ..."""

UNUSUAL_MIN_RATIO: Final = 4.0
"""... and farther than this many times the median (robust against a very tight project)."""

UNUSUAL_MIN_DISTANCE: Final = 0.02
"""... and farther than this in absolute terms. Measured: nearest-neighbour distances inside
one synthetic product reach 0.006 (60 shots), another product sits at 0.034-0.071."""

TEST_TRAIN_RATIO: Final = 2.0
"""``test_differs_from_train`` above this ratio (fixed by the contract)."""

_CHUNK_ROWS: Final = 1024


def nearest_distances(
    queries: npt.NDArray[np.float32],
    references: npt.NDArray[np.float32],
    *,
    same_set: bool = False,
) -> npt.NDArray[np.float64]:
    """For every query, ``1 - cosine`` to its nearest reference (itself excluded if same_set).

    Returns +inf for every query when there is no candidate.
    """
    count = queries.shape[0]
    result = np.full(count, np.inf, dtype=np.float64)
    if count == 0 or references.shape[0] == 0 or (same_set and references.shape[0] < 2):
        return result
    for start in range(0, count, _CHUNK_ROWS):
        stop = min(count, start + _CHUNK_ROWS)
        similarity = queries[start:stop] @ references.T
        if same_set:
            rows = np.arange(stop - start)
            similarity[rows, rows + start] = -np.inf
        result[start:stop] = 1.0 - similarity.max(axis=1).astype(np.float64)
    return np.maximum(result, 0.0)


def check_diversity(
    ids: Sequence[int],
    splits: Sequence[Split],
    embeddings: npt.NDArray[np.float32],
) -> GroupResult:
    """``ids``, ``splits`` and the rows of ``embeddings`` describe the readable OK images."""
    id_array = np.asarray(ids, dtype=np.int64)
    is_train = np.asarray([split == "train" for split in splits], dtype=bool)
    train = embeddings[is_train]
    test = embeddings[~is_train]
    train_ids = id_array[is_train]
    test_ids = id_array[~is_train]
    if train.shape[0] < MIN_OK_TRAIN_IMAGES:
        return GroupResult.skipped("diversity", "not_enough_data")

    findings: list[Finding] = []
    train_train = nearest_distances(train, train, same_set=True)

    # low_diversity: OK train images with a near-identical OK train neighbour.
    redundant = train_train < REDUNDANT_DISTANCE
    redundant_count = int(redundant.sum())
    share = redundant_count / train.shape[0]
    redundant_ids = tuple(sorted(int(value) for value in train_ids[redundant]))
    if share >= LOW_DIVERSITY_SHARE:
        findings.append(
            Finding(
                code="low_diversity",
                group="diversity",
                severity="warning",
                values={
                    "count": redundant_count,
                    "share_permille": round_half_up(share * 1000),
                },
                image_ids=redundant_ids,
            )
        )

    # unusual_images: OK images (train and test) far from every other OK image.
    test_train = nearest_distances(test, train)
    train_test = nearest_distances(train, test)
    test_test = nearest_distances(test, test, same_set=True)
    all_nearest = np.concatenate(
        (np.minimum(train_train, train_test), np.minimum(test_train, test_test))
    )
    all_ids = np.concatenate((train_ids, test_ids))
    median = float(np.median(all_nearest))
    mad = float(np.median(np.abs(all_nearest - median)))
    limit = max(
        median + UNUSUAL_MAD_FACTOR * 1.4826 * mad,
        median * UNUSUAL_MIN_RATIO,
        UNUSUAL_MIN_DISTANCE,
    )
    unusual = tuple(sorted(int(value) for value in all_ids[all_nearest > limit]))
    if unusual:
        findings.append(
            Finding(
                code="unusual_images",
                group="diversity",
                severity="info",
                values={"count": len(unusual)},
                image_ids=unusual,
            )
        )

    # test_differs_from_train: median test->train distance vs median train->train distance.
    differs = False
    if test.shape[0] > 0:
        train_median = max(float(np.median(train_train)), REDUNDANT_DISTANCE)
        ratio = float(np.median(test_train)) / train_median
        if ratio > TEST_TRAIN_RATIO:
            differs = True
            findings.append(
                Finding(
                    code="test_differs_from_train",
                    group="diversity",
                    severity="warning",
                    values={"ratio_permille": round_half_up(ratio * 1000)},
                )
            )

    score = 100.0 * (1.0 - share)
    if differs:
        score /= 2.0
    problems = frozenset(redundant_ids) if share >= LOW_DIVERSITY_SHARE else frozenset()
    return GroupResult(
        name="diversity",
        status="done",
        score=round_half_up(score),
        findings=tuple(findings),
        problem_image_ids=problems,
    )
