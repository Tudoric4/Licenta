"""Quality checks (docs/evaluare-dataset.md, "Calitate"). Pure: works on ImageStats only.

Relative rules compare a picture with the rest of the project (median, MAD); they need at
least ``MIN_IMAGES_FOR_RELATIVE_RULES`` readable pictures, the absolute rules always apply.
"""

from __future__ import annotations

from collections import Counter
from collections.abc import Iterable, Sequence
from typing import Final

import numpy as np
import numpy.typing as npt

from licenta_ml.dataset_quality.quantity import round_half_up
from licenta_ml.dataset_quality.types import (
    DefectTypeEntry,
    Finding,
    GroupResult,
    ImageEntry,
    ImageStats,
    ProgressSink,
    Severity,
    Thresholds,
)

MIN_IMAGES_FOR_RELATIVE_RULES: Final = 8

BLUR_RELATIVE_FACTOR: Final = 0.3
"""Blurry: Laplacian variance below this fraction of the project median..."""
BLUR_ABSOLUTE_LIMIT: Final = 1.0
"""...or below this value whatever the project."""

EXPOSURE_MIN_MARGIN: Final = 40.0
EXPOSURE_MAD_FACTOR: Final = 3.5
MAD_TO_SIGMA: Final = 1.4826
UNDEREXPOSED_LIMIT: Final = 12.0
OVEREXPOSED_LIMIT: Final = 243.0

LOW_RESOLUTION_SIDE: Final = 256
"""Pictures whose source region has its longer side below this are low resolution."""

DUPLICATE_MAX_HAMMING: Final = 5
DUPLICATE_MAX_RMS_DIFFERENCE: Final = 2.5
"""Grey levels: root mean square difference between the 32x32 thumbnails. A squared measure,
so that all pairs of a block can be compared with one matrix product."""

TINY_MASK_PIXELS: Final = 16
LARGE_MASK_SHARE: Final = 0.6

_THUMBNAIL_PIXELS: Final = 32 * 32
# RMS difference <= 2.5 over 1024 pixels is exactly: sum of squared differences <= 6400.
_MAX_SQUARED_DIFFERENCE_SUM: Final = int(DUPLICATE_MAX_RMS_DIFFERENCE**2 * _THUMBNAIL_PIXELS)
_HASH_BLOCK_ROWS: Final = 128
_PAIR_CHUNK: Final = 8192
_DENSE_SHARE: Final = 0.01
"""A block where more than this share of all pairs are hash candidates is compared with one
matrix product instead of pair by pair (a fixed camera and identical parts give the same hash
to almost every picture)."""


def check_quality(
    stats: Sequence[ImageStats],
    thresholds: Thresholds,
    defect_types: Sequence[DefectTypeEntry],
    progress: ProgressSink | None = None,
) -> GroupResult:
    """``progress`` (optional) is only used for cancellation during the duplicate search."""
    del thresholds  # the quality rules do not depend on the project's thresholds
    findings: list[Finding] = []

    unreadable = [item.entry.id for item in stats if not item.readable]
    findings.extend(_listing("unreadable_image", "error", unreadable))
    unreadable_masks = [item.entry.id for item in stats if item.mask_readable is False]
    findings.extend(_listing("unreadable_mask", "error", unreadable_masks))

    readable = [item for item in stats if item.readable]
    findings.extend(_listing("blurry_images", "warning", blurry_ids(readable)))
    under, over = exposure_ids(readable)
    findings.extend(_listing("underexposed_images", "warning", under))
    findings.extend(_listing("overexposed_images", "warning", over))

    entries = [item.entry for item in stats]
    low = [e.id for e in entries if max(e.source_width, e.source_height) < LOW_RESOLUTION_SIDE]
    findings.extend(_listing("low_resolution", "warning", low))
    findings.extend(_inconsistent_resolution(entries))

    duplicates, leaks = near_duplicate_ids(readable, progress)
    findings.extend(_listing("near_duplicates", "warning", duplicates))
    findings.extend(_listing("train_test_leak", "warning", leaks))

    active = {entry.class_index for entry in defect_types if entry.active}
    empty: list[int] = []
    tiny: list[int] = []
    large: list[int] = []
    unknown: list[int] = []
    for item in stats:
        if item.mask_readable is not True:
            continue
        _, _, width, height = item.entry.content
        pixels = item.mask_pixels
        if pixels == 0:
            empty.append(item.entry.id)
        elif pixels < TINY_MASK_PIXELS:
            tiny.append(item.entry.id)
        if pixels > LARGE_MASK_SHARE * width * height:
            large.append(item.entry.id)
        if any(value not in active for value, count in item.mask_classes.items() if count > 0):
            unknown.append(item.entry.id)
    findings.extend(_listing("empty_mask", "warning", empty))
    findings.extend(_listing("tiny_mask", "warning", tiny))
    findings.extend(_listing("large_mask", "warning", large))
    findings.extend(_listing("unknown_mask_class", "warning", unknown))

    problems = frozenset(
        image_id
        for finding in findings
        if finding.severity in ("error", "warning")
        for image_id in finding.image_ids
    )
    total = len(stats)
    share = len(problems) / total if total else 0.0
    return GroupResult(
        name="quality",
        status="done",
        score=round_half_up(100.0 * (1.0 - share)),
        findings=tuple(findings),
        problem_image_ids=problems,
    )


def blurry_ids(readable: Sequence[ImageStats]) -> list[int]:
    values = np.array([_number(item.sharpness) for item in readable], dtype=np.float64)
    if values.size == 0:
        return []
    flagged = values < BLUR_ABSOLUTE_LIMIT
    if values.size >= MIN_IMAGES_FOR_RELATIVE_RULES:
        flagged |= values < BLUR_RELATIVE_FACTOR * float(np.median(values))
    return [readable[index].entry.id for index in np.flatnonzero(flagged)]


def exposure_ids(readable: Sequence[ImageStats]) -> tuple[list[int], list[int]]:
    values = np.array([_number(item.brightness) for item in readable], dtype=np.float64)
    if values.size == 0:
        return [], []
    under = values < UNDEREXPOSED_LIMIT
    over = values > OVEREXPOSED_LIMIT
    if values.size >= MIN_IMAGES_FOR_RELATIVE_RULES:
        median = float(np.median(values))
        mad = float(np.median(np.abs(values - median)))
        margin = max(EXPOSURE_MIN_MARGIN, EXPOSURE_MAD_FACTOR * MAD_TO_SIGMA * mad)
        under |= values < median - margin
        over |= values > median + margin
    ids = [item.entry.id for item in readable]
    return [ids[i] for i in np.flatnonzero(under)], [ids[i] for i in np.flatnonzero(over)]


def _inconsistent_resolution(entries: Sequence[ImageEntry]) -> list[Finding]:
    sizes = Counter((entry.source_width, entry.source_height) for entry in entries)
    if len(sizes) < 2:
        return []
    # The most frequent size; on a tie the smallest one, so the result never depends on order.
    usual = min(sizes, key=lambda size: (-sizes[size], size))
    others = [
        entry.id for entry in entries if (entry.source_width, entry.source_height) != usual
    ]
    return [
        Finding(
            code="inconsistent_resolution",
            group="quality",
            severity="info",
            values={"count": len(others), "distinct_sizes": len(sizes)},
            image_ids=tuple(sorted(others)),
        )
    ]


def near_duplicate_ids(
    readable: Sequence[ImageStats], progress: ProgressSink | None = None
) -> tuple[list[int], list[int]]:
    """(copies, leaks).

    Two pictures are near-duplicates when their dHashes differ in at most
    ``DUPLICATE_MAX_HAMMING`` bits and their thumbnails differ by at most
    ``DUPLICATE_MAX_RMS_DIFFERENCE`` grey levels (root mean square). Copies: pictures with a
    near-duplicate of a smaller id in the same split (the smallest id of a group is the
    original). Leaks: training pictures with a near-duplicate in the test set.

    The decision is exact (integer arithmetic) whichever path computes it, so the result does
    not depend on how many candidates a block has.
    """
    usable = sorted(
        (item for item in readable if item.dhash is not None and item.thumbnail is not None),
        key=lambda item: item.entry.id,
    )
    count = len(usable)
    if count < 2:
        return [], []
    ids = np.array([item.entry.id for item in usable], dtype=np.int64)
    hashes = np.array([item.dhash for item in usable], dtype=np.uint64)
    is_test = np.array([item.entry.split == "test" for item in usable], dtype=bool)
    thumbnails = np.stack([_thumbnail(item) for item in usable]).astype(np.int16)

    # For the matrix-product path: thumbnails minus the mean thumbnail of the project. Pictures
    # of the same part then have small norms, which keeps the float32 products precise.
    centred = thumbnails.astype(np.float32)
    centred -= centred.mean(axis=0, dtype=np.float64).astype(np.float32)
    norms = np.einsum("ij,ij->i", centred, centred, dtype=np.float64)
    column_index = np.arange(count)

    copies = np.zeros(count, dtype=bool)
    leaks = np.zeros(count, dtype=bool)
    for start in range(0, count, _HASH_BLOCK_ROWS):
        if progress is not None:
            progress.raise_if_cancelled()
        stop = min(count, start + _HASH_BLOCK_ROWS)
        row_index = np.arange(start, stop)
        candidate = np.bitwise_count(hashes[start:stop, None] ^ hashes[None, :]) <= DUPLICATE_MAX_HAMMING
        same_split = is_test[start:stop, None] == is_test[None, :]
        copy_pair = candidate & same_split & (column_index[None, :] < row_index[:, None])
        leak_pair = candidate & ~is_test[start:stop, None] & is_test[None, :]
        wanted = copy_pair | leak_pair
        pairs = int(np.count_nonzero(wanted))
        if pairs == 0:
            continue

        if pairs > _DENSE_SHARE * wanted.size:
            similar = _similar_block(start, stop, wanted, thumbnails, centred, norms)
        else:
            similar = np.zeros_like(wanted)
            rows, columns = np.nonzero(wanted)
            for chunk in range(0, rows.size, _PAIR_CHUNK):
                r = rows[chunk : chunk + _PAIR_CHUNK]
                c = columns[chunk : chunk + _PAIR_CHUNK]
                similar[r, c] = _similar_pairs(r + start, c, thumbnails)
        copies[start:stop] = (similar & copy_pair).any(axis=1)
        leaks[start:stop] = (similar & leak_pair).any(axis=1)
    return ids[copies].tolist(), ids[leaks].tolist()


def _similar_pairs(
    rows: npt.NDArray[np.intp], columns: npt.NDArray[np.intp], thumbnails: npt.NDArray[np.int16]
) -> npt.NDArray[np.bool_]:
    """Exact: whether each pair's thumbnails differ by at most the limit (sum of squares)."""
    difference = (thumbnails[rows] - thumbnails[columns]).astype(np.int32)
    return np.einsum("ij,ij->i", difference, difference) <= _MAX_SQUARED_DIFFERENCE_SUM


def _similar_block(
    start: int,
    stop: int,
    wanted: npt.NDArray[np.bool_],
    thumbnails: npt.NDArray[np.int16],
    centred: npt.NDArray[np.float32],
    norms: npt.NDArray[np.float64],
) -> npt.NDArray[np.bool_]:
    """The wanted pairs of rows ``start:stop`` that are similar, from one matrix product.

    ``|a - b|^2 = |a|^2 + |b|^2 - 2 a.b`` in floating point is only approximate, so pairs
    closer to the limit than the possible rounding error are decided again with integers.
    """
    limit = _MAX_SQUARED_DIFFERENCE_SUM
    squared = norms[start:stop, None] + norms[None, :]
    # Generous bound of the float32 rounding error of the product, relative to the norms.
    margin = squared * 1e-4 + 1.0
    squared -= 2.0 * (centred[start:stop] @ centred.T)
    similar = wanted & (squared <= limit - margin)
    rows, columns = np.nonzero(wanted & (np.abs(squared - limit) < margin))
    for chunk in range(0, rows.size, _PAIR_CHUNK):
        r = rows[chunk : chunk + _PAIR_CHUNK]
        c = columns[chunk : chunk + _PAIR_CHUNK]
        similar[r, c] = _similar_pairs(r + start, c, thumbnails)
    return similar


def _thumbnail(item: ImageStats) -> npt.NDArray[np.uint8]:
    if item.thumbnail is None:  # pragma: no cover (filtered by the caller)
        raise ValueError("missing thumbnail")
    return item.thumbnail.reshape(_THUMBNAIL_PIXELS)


def _number(value: float | None) -> float:
    return float("nan") if value is None else float(value)


def _listing(code: str, severity: Severity, image_ids: Iterable[int]) -> list[Finding]:
    """A finding about a list of pictures (``count`` + ids), or nothing when the list is empty."""
    unique = tuple(sorted(set(image_ids)))
    if not unique:
        return []
    return [
        Finding(
            code=code,
            group="quality",
            severity=severity,
            values={"count": len(unique)},
            image_ids=unique,
        )
    ]
