"""Reads every image and mask once and keeps only small statistics (docs/evaluare-dataset.md).

One image is in memory at a time. A file that cannot be read is recorded as unreadable, never
raised: it becomes a finding of the quality group.
"""

from __future__ import annotations

import logging
from collections.abc import Sequence
from pathlib import Path
from typing import Final

import numpy as np
import numpy.typing as npt

from licenta_ml.dataset_quality import imaging
from licenta_ml.dataset_quality.types import ImageEntry, ImageStats, ProgressSink

_LOG = logging.getLogger(__name__)

STAGE_READING_IMAGES: Final = "reading_images"

GREY_WEIGHTS: Final = (0.299, 0.587, 0.114)
"""ITU-R BT.601 luma weights."""

DHASH_COLUMNS: Final = 9
DHASH_ROWS: Final = 8
THUMBNAIL_SIDE: Final = 32


def scan_images(
    root: Path, entries: Sequence[ImageEntry], progress: ProgressSink
) -> list[ImageStats]:
    """Statistics of every entry, in the order received. Progress goes from 0 to 1."""
    total = len(entries)
    progress.report(0.0, STAGE_READING_IMAGES)
    results: list[ImageStats] = []
    for index, entry in enumerate(entries):
        progress.raise_if_cancelled()
        results.append(scan_image(root, entry))
        progress.report((index + 1) / total, STAGE_READING_IMAGES)
    unreadable = sum(1 for stats in results if not stats.readable)
    if unreadable:
        _LOG.info("Dataset scan: %d of %d working copies unreadable", unreadable, total)
    return results


def scan_image(root: Path, entry: ImageEntry) -> ImageStats:
    stats = ImageStats(entry=entry)
    try:
        rgb = imaging.load_work_image(root, entry.path)
    except imaging.UnreadableFileError:
        pass
    else:
        grey = grey_content(rgb, entry.content)
        del rgb
        stats.readable = True
        stats.sharpness = laplacian_variance(grey)
        stats.brightness = float(grey.mean(dtype=np.float64))
        stats.dhash, stats.thumbnail = grid_features(grey)
        del grey

    if entry.mask_path is not None:
        try:
            mask = imaging.load_mask(root, entry.mask_path)
        except imaging.UnreadableFileError:
            stats.mask_readable = False
        else:
            stats.mask_readable = True
            stats.mask_classes = mask_histogram(mask, entry.content)
            del mask
    return stats


def grey_content(
    rgb: npt.NDArray[np.uint8], content: tuple[int, int, int, int]
) -> npt.NDArray[np.float32]:
    """The grey (0-255, float32) picture inside the content rectangle."""
    x, y, width, height = content
    crop = rgb[y : y + height, x : x + width]
    red, green, blue = GREY_WEIGHTS
    grey = crop[..., 0].astype(np.float32)
    grey *= np.float32(red)
    grey += crop[..., 1].astype(np.float32) * np.float32(green)
    grey += crop[..., 2].astype(np.float32) * np.float32(blue)
    return grey


def laplacian_variance(grey: npt.NDArray[np.float32]) -> float:
    """Variance of the 4-neighbour Laplacian over the interior of the picture.

    A picture narrower or shorter than 3 pixels has no interior and no detail: 0.
    """
    if grey.shape[0] < 3 or grey.shape[1] < 3:
        return 0.0
    laplacian = grey[1:-1, 1:-1] * np.float32(4.0)
    laplacian -= grey[:-2, 1:-1]
    laplacian -= grey[2:, 1:-1]
    laplacian -= grey[1:-1, :-2]
    laplacian -= grey[1:-1, 2:]
    # float32 is exact enough here (|values| <= 1020, pairwise summation) and twice as fast.
    return float(laplacian.var())


def _cell_starts(length: int, cells: int) -> npt.NDArray[np.intp]:
    """First index of each of ``cells`` nearly equal cells over ``length`` (``k * length //
    cells``). When ``length < cells`` some starts repeat; ``np.add.reduceat`` then takes the
    single element at that start, so no cell is ever empty."""
    starts = (np.arange(cells, dtype=np.intp) * length) // cells
    return np.minimum(starts, length - 1)


def _cell_sums(rows: npt.NDArray[np.float64], starts: npt.NDArray[np.intp]) -> npt.NDArray[np.float64]:
    return np.add.reduceat(rows, starts, axis=1)


def _cell_counts(length: int, starts: npt.NDArray[np.intp]) -> npt.NDArray[np.float64]:
    return np.add.reduceat(np.ones(length, dtype=np.float64), starts)


def grid_features(grey: npt.NDArray[np.float32]) -> tuple[int, npt.NDArray[np.uint8]]:
    """(dHash, thumbnail) of the picture, from one pass over its rows.

    With at least 32 rows, the 32 row bands of the thumbnail are grouped four by four into the
    8 row bands of the dHash: ``4k * h // 32 == k * h // 8``, so the bands coincide exactly.
    """
    height, width = grey.shape
    row_starts = _cell_starts(height, THUMBNAIL_SIDE)
    band_sums = np.add.reduceat(grey, row_starts, axis=0, dtype=np.float64)
    band_counts = _cell_counts(height, row_starts)

    columns = _cell_starts(width, THUMBNAIL_SIDE)
    thumbnail_means = _cell_sums(band_sums, columns) / np.outer(
        band_counts, _cell_counts(width, columns)
    )
    thumbnail = np.clip(np.rint(thumbnail_means), 0, 255).astype(np.uint8)

    if height >= THUMBNAIL_SIDE:
        hash_rows = band_sums.reshape(DHASH_ROWS, -1, width).sum(axis=1)
        hash_row_counts = band_counts.reshape(DHASH_ROWS, -1).sum(axis=1)
    else:
        # Fewer rows than bands: some bands are a single repeated row and cannot be grouped.
        hash_starts = _cell_starts(height, DHASH_ROWS)
        hash_rows = np.add.reduceat(grey, hash_starts, axis=0, dtype=np.float64)
        hash_row_counts = _cell_counts(height, hash_starts)
    columns = _cell_starts(width, DHASH_COLUMNS)
    hash_means = _cell_sums(hash_rows, columns) / np.outer(
        hash_row_counts, _cell_counts(width, columns)
    )
    return dhash_of_means(hash_means), thumbnail


def dhash_of_means(means: npt.NDArray[np.float64]) -> int:
    """64-bit difference hash of 8x9 cell means: bit set when a cell is brighter than its right
    neighbour; row-major, first cell in the most significant bit."""
    bits = (means[:, :-1] > means[:, 1:]).ravel()
    value = 0
    for bit in bits.tolist():
        value = (value << 1) | int(bit)
    return value


def mask_histogram(
    mask: npt.NDArray[np.uint8], content: tuple[int, int, int, int]
) -> dict[int, int]:
    """Class index -> pixels inside the content rectangle, for every non-zero value present."""
    x, y, width, height = content
    crop = mask[y : y + height, x : x + width]
    marked = crop[crop != 0]  # usually a small part of the mask: much cheaper to count
    if marked.size == 0:
        return {}
    counts = np.bincount(marked, minlength=256)
    present = np.flatnonzero(counts)
    return {int(value): int(counts[value]) for value in present}
