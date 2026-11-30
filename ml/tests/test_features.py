"""Feature extraction: batching, unreadable files, patches only where asked, cancellation."""

from __future__ import annotations

from collections.abc import Sequence
from pathlib import Path

import numpy as np
import numpy.typing as npt
import pytest

from deep_synthetic import DatasetWriter, RecordingProgress, scene
from licenta_ml.dataset_quality import features
from licenta_ml.dataset_quality.features import FeatureRequest, extract_features, projection_matrix
from licenta_ml.models.backbone import default_weights_path


class CountingExtractor:
    """Embedding = mean colour, repeated; patches = a constant per image. No torch."""

    device = "cpu"

    def __init__(self) -> None:
        self.batches: list[tuple[int, list[bool], list[tuple[int, ...]]]] = []
        self.closed = False

    def extract(
        self, images: Sequence[npt.NDArray[np.uint8]], patches: Sequence[bool]
    ) -> tuple[npt.NDArray[np.float32], list[npt.NDArray[np.float16] | None]]:
        self.batches.append((len(images), list(patches), [i.shape for i in images]))
        embeddings = np.stack(
            [np.full(features.EMBEDDING_DIM, i.mean(), dtype=np.float32) for i in images]
        )
        patch_list: list[npt.NDArray[np.float16] | None] = [
            np.full((1024, 128), i.mean(), dtype=np.float16) if flag else None
            for i, flag in zip(images, patches, strict=True)
        ]
        return embeddings, patch_list

    def close(self) -> None:
        self.closed = True


def make_dataset(root: Path, count: int) -> DatasetWriter:
    writer = DatasetWriter(root)
    for index in range(count):
        writer.add(np.full((512, 512, 3), index * 5, dtype=np.uint8), "ok", "train")
    return writer


def test_batches_patches_and_progress(tmp_path: Path) -> None:
    writer = make_dataset(tmp_path, 7)
    requests = [FeatureRequest(e, patches=e.id % 2 == 0) for e in writer.entries]
    extractor = CountingExtractor()
    progress = RecordingProgress()
    result = extract_features(tmp_path, requests, extractor, progress, batch_size=3)
    assert [b[0] for b in extractor.batches] == [3, 3, 1]
    assert set(result.embeddings) == set(range(1, 8))
    assert set(result.patches) == {2, 4, 6}
    assert result.unreadable == set()
    assert result.embeddings[3][0] == pytest.approx(10.0)
    assert progress.values == pytest.approx([3 / 7, 6 / 7, 1.0])
    assert progress.checks >= 3


def test_content_rectangle_is_cropped(tmp_path: Path) -> None:
    writer = DatasetWriter(tmp_path)
    picture = np.zeros((512, 512, 3), dtype=np.uint8)
    picture[64:448, :, :] = 200
    writer.add(picture, "ok", "train", content=(0, 64, 512, 384))
    extractor = CountingExtractor()
    result = extract_features(
        tmp_path, [FeatureRequest(writer.entries[0], False)], extractor, RecordingProgress()
    )
    assert extractor.batches[0][2] == [(384, 512, 3)]
    assert result.embeddings[1][0] == pytest.approx(200.0)  # black padding left out


def test_unreadable_image_is_skipped(tmp_path: Path) -> None:
    writer = make_dataset(tmp_path, 4)
    (tmp_path / writer.entries[1].path).write_bytes(b"not a png")
    (tmp_path / writer.entries[2].path).unlink()
    requests = [FeatureRequest(e, True) for e in writer.entries]
    result = extract_features(tmp_path, requests, CountingExtractor(), RecordingProgress())
    assert result.unreadable == {2, 3}
    assert set(result.embeddings) == {1, 4}
    assert set(result.patches) == {1, 4}


def test_all_unreadable_batch_does_not_call_the_extractor(tmp_path: Path) -> None:
    writer = make_dataset(tmp_path, 2)
    for entry in writer.entries:
        (tmp_path / entry.path).unlink()
    extractor = CountingExtractor()
    result = extract_features(
        tmp_path, [FeatureRequest(e, True) for e in writer.entries], extractor, RecordingProgress()
    )
    assert extractor.batches == []
    assert result.unreadable == {1, 2}


def test_cancellation_between_batches(tmp_path: Path) -> None:
    from licenta_ml.server.jobs import JobCancelledError

    writer = make_dataset(tmp_path, 6)
    extractor = CountingExtractor()
    with pytest.raises(JobCancelledError):
        extract_features(
            tmp_path,
            [FeatureRequest(e, False) for e in writer.entries],
            extractor,
            RecordingProgress(cancel_after=1),
            batch_size=2,
        )
    assert len(extractor.batches) == 1


def test_projection_is_fixed() -> None:
    first = projection_matrix()
    assert first.shape == (features.PATCH_SOURCE_DIM, features.PATCH_DIM)
    assert first.dtype == np.float32
    np.testing.assert_array_equal(first, projection_matrix())
    # A fixed known value guards against an accidental change of seed or generator.
    assert float(first[0, 0]) == pytest.approx(0.05157776549458504, abs=1e-9)
    assert float(first[-1, -1]) == pytest.approx(-0.020925769582390785, abs=1e-9)
    assert abs(float(first.std()) * np.sqrt(features.PATCH_DIM) - 1.0) < 0.02


@pytest.mark.skipif(not default_weights_path().is_file(), reason="backbone weights not downloaded")
def test_real_extractor_shapes_and_normalisation(tmp_path: Path) -> None:
    pytest.importorskip("torch")
    from licenta_ml.dataset_quality.features import BackboneExtractor

    writer = DatasetWriter(tmp_path)
    for index in range(5):
        writer.add(scene(index), "ok", "train", content=(0, 32, 512, 448))
    extractor = BackboneExtractor.create()
    try:
        requests = [FeatureRequest(e, e.id <= 2) for e in writer.entries]
        result = extract_features(tmp_path, requests, extractor, RecordingProgress(), batch_size=2)
    finally:
        extractor.close()
    assert set(result.patches) == {1, 2}
    for embedding in result.embeddings.values():
        assert embedding.shape == (1024,)
        assert embedding.dtype == np.float32
        assert float(np.linalg.norm(embedding)) == pytest.approx(1.0, abs=1e-4)
    for patch in result.patches.values():
        assert patch.shape == (1024, 128)
        assert patch.dtype == np.float16
        assert np.isfinite(patch.astype(np.float32)).all()
