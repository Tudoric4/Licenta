"""Reading images and masks into ``ImageStats`` (dataset_quality/scan.py)."""

from __future__ import annotations

import os
import subprocess
import sys
import time
from pathlib import Path

import numpy as np
import pytest

from dq_synthetic import (
    PROJECT,
    SIDE,
    SyntheticDataset,
    constant,
    jpeg_bytes,
    png_bytes,
    square_mask,
    textured,
)
from licenta_ml.dataset_quality import scan
from licenta_ml.dataset_quality.imaging import MAX_FILE_BYTES
from licenta_ml.server.jobs import JobCancelledError


class RecordingSink:
    def __init__(self, cancel_after: int | None = None) -> None:
        self.reports: list[tuple[float, str | None]] = []
        self.checks = 0
        self.cancel_after = cancel_after

    def report(self, progress: float, stage: str | None = None) -> None:
        self.reports.append((progress, stage))

    def raise_if_cancelled(self) -> None:
        self.checks += 1
        if self.cancel_after is not None and self.checks > self.cancel_after:
            raise JobCancelledError()


def _scan_one(dataset: SyntheticDataset, image_id: int) -> scan.ImageStats:
    request = dataset.model().to_request()
    entry = next(e for e in request.images if e.id == image_id)
    return scan.scan_image(dataset.root, entry)


@pytest.fixture
def dataset(tmp_path: Path) -> SyntheticDataset:
    return SyntheticDataset(tmp_path / "data")


# ---- pixel statistics ----------------------------------------------------------------------


def test_brightness_uses_bt601_weights(dataset: SyntheticDataset) -> None:
    picture = np.zeros((SIDE, SIDE, 3), dtype=np.uint8)
    picture[..., 0] = 200
    picture[..., 1] = 100
    picture[..., 2] = 50
    image_id = dataset.add(picture)
    stats = _scan_one(dataset, image_id)
    assert stats.readable
    assert stats.brightness == pytest.approx(0.299 * 200 + 0.587 * 100 + 0.114 * 50, abs=1e-3)
    assert stats.sharpness == pytest.approx(0.0)
    assert stats.mask_readable is None and stats.mask_classes == {}


def test_statistics_cover_only_the_content_rectangle(dataset: SyntheticDataset) -> None:
    picture = np.zeros((SIDE, SIDE, 3), dtype=np.uint8)
    picture[64:448, :] = 180  # the black bands above and below are padding
    image_id = dataset.add(picture, content=(0, 64, 512, 384))
    stats = _scan_one(dataset, image_id)
    assert stats.brightness == pytest.approx(180.0, abs=1e-3)
    # The edge between picture and padding is outside the measured interior.
    assert stats.sharpness == pytest.approx(0.0)


def _naive_laplacian_variance(grey: np.ndarray) -> float:
    height, width = grey.shape
    values = []
    for y in range(1, height - 1):
        for x in range(1, width - 1):
            values.append(
                4 * grey[y, x] - grey[y - 1, x] - grey[y + 1, x] - grey[y, x - 1] - grey[y, x + 1]
            )
    return float(np.var(np.array(values, dtype=np.float64)))


def test_laplacian_variance_matches_the_definition() -> None:
    rng = np.random.default_rng(5)
    grey = rng.integers(0, 256, size=(20, 17)).astype(np.float32)
    assert scan.laplacian_variance(grey) == pytest.approx(_naive_laplacian_variance(grey), rel=1e-6)


def test_laplacian_of_tiny_content_is_zero() -> None:
    assert scan.laplacian_variance(np.ones((2, 50), dtype=np.float32)) == 0.0
    assert scan.laplacian_variance(np.ones((50, 1), dtype=np.float32)) == 0.0


def test_laplacian_of_a_single_dot() -> None:
    grey = np.zeros((5, 5), dtype=np.float32)
    grey[2, 2] = 10
    # Interior 3x3: centre 40, four neighbours -10, four corners 0.
    expected = float(np.var([40, -10, -10, -10, -10, 0, 0, 0, 0]))
    assert scan.laplacian_variance(grey) == pytest.approx(expected)


def _cells_picture(values: np.ndarray, columns: int, rows: int) -> np.ndarray:
    """A grey picture made of a rows x columns grid of constant cells (same edges as scan)."""
    grey = np.zeros((SIDE, SIDE), dtype=np.float32)
    xs = (np.arange(columns + 1) * SIDE) // columns
    ys = (np.arange(rows + 1) * SIDE) // rows
    for r in range(rows):
        for c in range(columns):
            grey[ys[r] : ys[r + 1], xs[c] : xs[c + 1]] = values[r, c]
    return grey


def test_dhash_bit_order() -> None:
    values = np.full((8, 9), 100.0)
    values[0, 0] = 101.0  # only the first cell is brighter than its right neighbour
    grey = _cells_picture(values, 9, 8)
    assert scan.grid_features(grey)[0] == 1 << 63
    values = np.full((8, 9), 100.0)
    values[7, 7] = 101.0  # last bit: cell (7, 7) against (7, 8)
    assert scan.grid_features(_cells_picture(values, 9, 8))[0] == 1


def test_dhash_extremes() -> None:
    increasing = np.tile(np.arange(9, dtype=np.float64) * 10, (8, 1))
    assert scan.grid_features(_cells_picture(increasing, 9, 8))[0] == 0
    decreasing = increasing[:, ::-1]
    assert scan.grid_features(_cells_picture(decreasing, 9, 8))[0] == 2**64 - 1


def test_thumbnail_is_the_cell_means() -> None:
    rng = np.random.default_rng(3)
    values = rng.integers(0, 256, size=(32, 32)).astype(np.float64)
    thumbnail = scan.grid_features(_cells_picture(values, 32, 32))[1]
    assert thumbnail.dtype == np.uint8 and thumbnail.shape == (32, 32)
    assert np.array_equal(thumbnail, values.astype(np.uint8))


def _reference_cell_means(grey: np.ndarray, columns: int, rows: int) -> np.ndarray:
    """Cell means by the definition: cell k covers [k * n // cells, (k + 1) * n // cells),
    at least one pixel."""
    height, width = grey.shape
    means = np.zeros((rows, columns))
    for r in range(rows):
        y0 = min(r * height // rows, height - 1)
        y1 = max((r + 1) * height // rows, y0 + 1)
        for c in range(columns):
            x0 = min(c * width // columns, width - 1)
            x1 = max((c + 1) * width // columns, x0 + 1)
            means[r, c] = grey[y0:y1, x0:x1].astype(np.float64).mean()
    return means


@pytest.mark.parametrize("shape", [(512, 512), (384, 512), (100, 37), (32, 40), (31, 9), (5, 3), (1, 1)])
def test_grid_features_match_the_definition(shape: tuple[int, int]) -> None:
    rng = np.random.default_rng(shape[0] * 1000 + shape[1])
    grey = (rng.random(shape) * 255).astype(np.float32)
    dhash, thumbnail = scan.grid_features(grey)
    expected_thumbnail = np.clip(np.rint(_reference_cell_means(grey, 32, 32)), 0, 255)
    assert np.array_equal(thumbnail, expected_thumbnail.astype(np.uint8))
    # Random cell means are never close enough for a different summation order to flip a bit.
    assert dhash == scan.dhash_of_means(_reference_cell_means(grey, 9, 8))


def test_hash_and_thumbnail_of_small_content_do_not_fail(dataset: SyntheticDataset) -> None:
    image_id = dataset.add(textured(1), content=(10, 20, 3, 2))
    stats = _scan_one(dataset, image_id)
    assert stats.readable
    assert stats.thumbnail is not None and stats.thumbnail.shape == (32, 32)
    assert stats.dhash is not None and 0 <= stats.dhash < 2**64
    assert stats.sharpness == 0.0


def test_same_pixels_give_same_statistics_whatever_the_encoding(dataset: SyntheticDataset) -> None:
    picture = textured(9)
    first = dataset.add(png_bytes(picture, level=1))
    second = dataset.add(png_bytes(picture, level=9))
    a, b = _scan_one(dataset, first), _scan_one(dataset, second)
    assert a.dhash == b.dhash
    assert a.sharpness == b.sharpness and a.brightness == b.brightness
    assert a.thumbnail is not None and b.thumbnail is not None
    assert np.array_equal(a.thumbnail, b.thumbnail)


def test_rgba_and_grey_working_copies_are_read(dataset: SyntheticDataset) -> None:
    grey = np.full((SIDE, SIDE), 77, dtype=np.uint8)
    rgba = np.full((SIDE, SIDE, 4), 77, dtype=np.uint8)
    for picture in (grey, rgba):
        stats = _scan_one(dataset, dataset.add(png_bytes(picture)))
        assert stats.readable
        assert stats.brightness == pytest.approx(77.0, abs=1e-3)


# ---- masks ---------------------------------------------------------------------------------


def test_mask_histogram_counts_only_inside_content(dataset: SyntheticDataset) -> None:
    mask = np.zeros((SIDE, SIDE), dtype=np.uint8)
    mask[100:110, 100:120] = 1  # 200 pixels inside
    mask[200:205, 0:4] = 3  # 20 pixels inside
    mask[0:10, 0:10] = 2  # outside the content (y < 64)
    image_id = dataset.add(label="defect", mask=mask, content=(0, 64, 512, 384))
    stats = _scan_one(dataset, image_id)
    assert stats.mask_readable is True
    assert stats.mask_classes == {1: 200, 3: 20}
    assert stats.mask_pixels == 220


def test_empty_mask_is_readable_with_no_classes(dataset: SyntheticDataset) -> None:
    stats = _scan_one(dataset, dataset.add(label="defect", mask=np.zeros((SIDE, SIDE), np.uint8)))
    assert stats.mask_readable is True and stats.mask_classes == {}


@pytest.mark.parametrize(
    "mask",
    [
        "missing",
        np.zeros((256, 256), dtype=np.uint8),  # wrong size
        np.zeros((SIDE, SIDE, 3), dtype=np.uint8),  # three channels
        np.zeros((SIDE, SIDE), dtype=np.uint16),  # 16 bits
        b"not a png at all",
    ],
    ids=["missing", "wrong_size", "rgb", "16_bit", "garbage"],
)
def test_unreadable_masks(dataset: SyntheticDataset, mask: object) -> None:
    image_id = dataset.add(label="defect", mask=mask)  # type: ignore[arg-type]
    stats = _scan_one(dataset, image_id)
    assert stats.readable is True
    assert stats.mask_readable is False
    assert stats.mask_classes == {}


def test_jpeg_mask_is_unreadable(dataset: SyntheticDataset) -> None:
    image_id = dataset.add(label="defect", mask=jpeg_bytes(constant(0)))
    assert _scan_one(dataset, image_id).mask_readable is False


# ---- unreadable working copies -------------------------------------------------------------


@pytest.mark.parametrize(
    "picture",
    [
        "missing",
        b"\x89PNG\r\n\x1a\n truncated",
        np.zeros((SIDE, 256, 3), dtype=np.uint8),
        np.zeros((SIDE, SIDE), dtype=np.uint16),
    ],
    ids=["missing", "garbage", "wrong_size", "16_bit"],
)
def test_unreadable_working_copies(dataset: SyntheticDataset, picture: object) -> None:
    image_id = dataset.add(picture, label="defect", mask=square_mask())  # type: ignore[arg-type]
    stats = _scan_one(dataset, image_id)
    assert stats.readable is False
    assert stats.sharpness is None and stats.brightness is None
    assert stats.dhash is None and stats.thumbnail is None
    # The mask is read independently of the picture.
    assert stats.mask_readable is True and stats.mask_classes == {1: 1600}


def test_jpeg_working_copy_is_unreadable(dataset: SyntheticDataset) -> None:
    assert _scan_one(dataset, dataset.add(jpeg_bytes(textured(1)))).readable is False


def test_oversized_file_is_unreadable(dataset: SyntheticDataset) -> None:
    data = png_bytes(textured(1)) + b"\0" * (MAX_FILE_BYTES + 1)
    assert _scan_one(dataset, dataset.add(data)).readable is False


def test_directory_instead_of_file_is_unreadable(dataset: SyntheticDataset) -> None:
    image_id = dataset.add("missing")
    dataset.path_of(image_id).mkdir(parents=True)
    assert _scan_one(dataset, image_id).readable is False


# ---- hostile files -------------------------------------------------------------------------


def _outside_png(tmp_path: Path) -> Path:
    outside = tmp_path / "outside"
    outside.mkdir()
    target = outside / f"{'e' * 32}.png"
    target.write_bytes(png_bytes(textured(1)))
    return target


def test_symlink_out_of_the_root_is_unreadable(dataset: SyntheticDataset, tmp_path: Path) -> None:
    target = _outside_png(tmp_path)
    image_id = dataset.add("missing")
    link = dataset.path_of(image_id)
    link.parent.mkdir(parents=True, exist_ok=True)
    try:
        os.symlink(target, link)
    except (OSError, NotImplementedError) as error:
        pytest.skip(f"the OS refused to create a symbolic link: {error}")
    stats = _scan_one(dataset, image_id)
    assert stats.readable is False


@pytest.mark.skipif(sys.platform != "win32", reason="junctions exist only on Windows")
def test_junction_out_of_the_root_is_unreadable(dataset: SyntheticDataset, tmp_path: Path) -> None:
    target = _outside_png(tmp_path)
    work = dataset.root / "projects" / PROJECT / "work"
    work.parent.mkdir(parents=True)
    completed = subprocess.run(
        ["cmd", "/c", "mklink", "/J", str(work), str(target.parent)],
        capture_output=True,
        check=False,
    )
    if completed.returncode != 0:
        pytest.skip("could not create a junction")
    image_id = dataset.add("missing")
    # Point the entry at the file that exists through the junction.
    dataset.images[-1]["path"] = f"projects/{PROJECT}/work/{target.name}"
    assert (work / target.name).exists()
    stats = _scan_one(dataset, image_id)
    assert stats.readable is False


# ---- the scan loop -------------------------------------------------------------------------


def test_scan_reports_progress_and_checks_cancellation(dataset: SyntheticDataset) -> None:
    for _ in range(4):
        dataset.add()
    request = dataset.model().to_request()
    sink = RecordingSink()
    results = scan.scan_images(dataset.root, request.images, sink)
    assert [item.entry.id for item in results] == [1, 2, 3, 4]
    assert sink.checks == 4
    assert sink.reports[0] == (0.0, "reading_images")
    assert [p for p, _ in sink.reports[1:]] == [0.25, 0.5, 0.75, 1.0]
    assert {stage for _, stage in sink.reports} == {"reading_images"}


def test_scan_stops_when_cancelled(dataset: SyntheticDataset) -> None:
    for _ in range(4):
        dataset.add()
    request = dataset.model().to_request()
    sink = RecordingSink(cancel_after=2)
    with pytest.raises(JobCancelledError):
        scan.scan_images(dataset.root, request.images, sink)
    assert len(sink.reports) == 3  # start + two images


def test_scan_of_nothing(dataset: SyntheticDataset) -> None:
    assert scan.scan_images(dataset.root, (), RecordingSink()) == []


def test_scan_time_per_image(dataset: SyntheticDataset) -> None:
    for _ in range(20):
        dataset.add(label="defect", mask=square_mask())
    request = dataset.model().to_request()
    started = time.perf_counter()
    scan.scan_images(dataset.root, request.images, RecordingSink())
    per_image = (time.perf_counter() - started) / 20
    # Generous bound for slow CI machines; the measured time is far lower (see the report).
    assert per_image < 0.1
