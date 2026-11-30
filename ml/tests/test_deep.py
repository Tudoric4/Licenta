"""``run_deep_checks``: skip reasons, the test-set rule, stages, cancellation, release."""

from __future__ import annotations

import hashlib
from collections.abc import Sequence
from pathlib import Path

import numpy as np
import numpy.typing as npt
import pytest

from deep_synthetic import DatasetWriter, RecordingProgress, build_dataset, scene
from licenta_ml.dataset_quality import deep
from licenta_ml.dataset_quality.deep import run_deep_checks
from licenta_ml.dataset_quality.types import Thresholds
from licenta_ml.models import backbone
from licenta_ml.models.backbone import BackboneUnavailableError, default_weights_path

THRESHOLDS = Thresholds(
    min_ok_images=100, min_images_per_defect_type=30, min_test_images=300, target_permille=990
)


class RecordingExtractor:
    """Recognises each picture by its bytes and records what was asked for which image id."""

    device = "cpu"

    def __init__(self, writer: DatasetWriter, fail_after: int | None = None) -> None:
        self._ids = {hashlib.sha256(raw).digest(): i for i, raw in writer.pictures.items()}
        self._labels = {e.id: e.label for e in writer.entries}
        self.embedded: list[int] = []
        self.patched: list[int] = []
        self.closed = 0
        self._fail_after = fail_after

    def extract(
        self, images: Sequence[npt.NDArray[np.uint8]], patches: Sequence[bool]
    ) -> tuple[npt.NDArray[np.float32], list[npt.NDArray[np.float16] | None]]:
        if self._fail_after is not None and len(self.embedded) >= self._fail_after:
            raise RuntimeError("simulated failure")
        ids = [self._ids[hashlib.sha256(np.ascontiguousarray(i).tobytes()).digest()] for i in images]
        self.embedded.extend(ids)
        embeddings = []
        patch_list: list[npt.NDArray[np.float16] | None] = []
        for image_id, flag in zip(ids, patches, strict=True):
            generator = np.random.default_rng(image_id)
            vector = np.zeros(1024)
            vector[0] = 1.0
            vector += generator.normal(0, 0.1 / 32, 1024)
            embeddings.append((vector / np.linalg.norm(vector)).astype(np.float32))
            if flag:
                self.patched.append(image_id)
                patch = generator.normal(0, 0.05, (1024, 128))
                if self._labels[image_id] == "defect":
                    patch[:3] += 2.0
                patch_list.append(patch.astype(np.float16))
            else:
                patch_list.append(None)
        return np.stack(embeddings), patch_list

    def close(self) -> None:
        self.closed += 1


def test_tiny_dataset_never_loads_anything(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    writer = build_dataset(tmp_path, ok_train=7, ok_test=3, defect_train=2)
    monkeypatch.setattr(backbone, "import_torch", lambda: pytest.fail("torch imported"))
    result = run_deep_checks(
        tmp_path, writer.entries, writer.ids, THRESHOLDS, RecordingProgress(),
        extractor_factory=lambda: pytest.fail("model loaded"),
    )
    assert result.device is None
    assert (result.diversity.status, result.diversity.reason) == ("skipped", "not_enough_data")
    assert (result.estimate.status, result.estimate.reason) == ("skipped", "not_enough_data")


def test_unreadable_images_do_not_count(tmp_path: Path) -> None:
    writer = build_dataset(tmp_path, ok_train=10)
    readable = frozenset(range(1, 8))  # only 7 OK train images readable
    result = run_deep_checks(
        tmp_path, writer.entries, readable, THRESHOLDS, RecordingProgress(),
        extractor_factory=lambda: pytest.fail("model loaded"),
    )
    assert result.diversity.reason == "not_enough_data"


def test_torch_unavailable_skips_both(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    writer = build_dataset(tmp_path, ok_train=20, defect_train=4)

    def no_torch() -> None:
        raise ImportError("no torch")

    monkeypatch.setattr(backbone, "import_torch", no_torch)
    result = run_deep_checks(
        tmp_path, writer.entries, writer.ids, THRESHOLDS, RecordingProgress(),
        extractor_factory=lambda: pytest.fail("model loaded"),
    )
    assert result.device is None
    assert result.diversity.reason == "torch_unavailable"
    assert result.estimate.reason == "torch_unavailable"


def test_backbone_unavailable_skips_groups_that_had_enough_data(tmp_path: Path) -> None:
    pytest.importorskip("torch")
    writer = build_dataset(tmp_path, ok_train=10, defect_train=4)  # enough for diversity only

    def missing() -> RecordingExtractor:
        raise BackboneUnavailableError()

    result = run_deep_checks(
        tmp_path, writer.entries, writer.ids, THRESHOLDS, RecordingProgress(),
        extractor_factory=missing,
    )
    assert result.device is None
    assert result.diversity.reason == "backbone_unavailable"
    assert result.estimate.reason == "not_enough_data"


def test_real_factory_with_missing_weights_file(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    pytest.importorskip("torch")
    writer = build_dataset(tmp_path, ok_train=16, defect_train=4)
    monkeypatch.setattr(backbone, "default_weights_path", lambda: tmp_path / "missing.safetensors")
    result = run_deep_checks(tmp_path, writer.entries, writer.ids, THRESHOLDS, RecordingProgress())
    assert result.diversity.reason == "backbone_unavailable"
    assert result.estimate.reason == "backbone_unavailable"


def test_test_images_never_enter_the_estimate(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    pytest.importorskip("torch")
    writer = build_dataset(tmp_path, ok_train=24, ok_test=10, defect_train=8, defect_test=6)
    test_ids = {e.id for e in writer.entries if e.split == "test"}
    train_ids = {e.id for e in writer.entries if e.split == "train"}
    extractor = RecordingExtractor(writer)
    scored: list[set[int]] = []
    original = deep.estimate.run_estimate

    def spy(selection, patches, *args, **kwargs):  # type: ignore[no-untyped-def]
        scored.append(set(selection.ok_ids) | set(selection.defect_ids) | set(patches))
        return original(selection, patches, *args, **kwargs)

    monkeypatch.setattr(deep.estimate, "run_estimate", spy)
    progress = RecordingProgress()
    result = run_deep_checks(
        tmp_path, writer.entries, writer.ids, THRESHOLDS, progress, extractor_factory=lambda: extractor
    )
    assert result.estimate.status == "done"
    assert result.diversity.status == "done"
    # Patch features (the estimate's only input) exist for train images only ...
    assert set(extractor.patched) == train_ids
    assert not set(extractor.patched) & test_ids
    # ... and nothing the estimate selected, received or scored is a test image.
    assert scored and not scored[0] & test_ids
    # Test images are read only for the diversity embeddings, and only the OK ones.
    ok_test = {e.id for e in writer.entries if e.split == "test" and e.label == "ok"}
    assert set(extractor.embedded) & test_ids == ok_test
    assert extractor.closed >= 1
    assert progress.stages == [
        "loading_model",
        "extracting_features",
        "checking_diversity",
        "estimating",
    ]
    assert progress.values[-1] == 1.0
    assert result.device == "cpu"


def test_estimate_only_dataset_extracts_no_embeddings_beyond_need(tmp_path: Path) -> None:
    pytest.importorskip("torch")
    writer = build_dataset(tmp_path, ok_train=16, ok_test=5, defect_train=4)
    extractor = RecordingExtractor(writer)
    run_deep_checks(
        tmp_path, writer.entries, writer.ids, THRESHOLDS, RecordingProgress(),
        extractor_factory=lambda: extractor,
    )
    assert sorted(extractor.patched) == sorted(e.id for e in writer.entries if e.split == "train")


def test_cancellation_propagates_and_releases(tmp_path: Path) -> None:
    pytest.importorskip("torch")
    from licenta_ml.server.jobs import JobCancelledError

    writer = build_dataset(tmp_path, ok_train=40, defect_train=8)
    extractor = RecordingExtractor(writer)
    with pytest.raises(JobCancelledError):
        run_deep_checks(
            tmp_path, writer.entries, writer.ids, THRESHOLDS, RecordingProgress(cancel_after=3),
            extractor_factory=lambda: extractor,
        )
    assert extractor.closed >= 1


def test_unexpected_error_propagates_and_releases(tmp_path: Path) -> None:
    pytest.importorskip("torch")
    writer = build_dataset(tmp_path, ok_train=40, defect_train=8)
    extractor = RecordingExtractor(writer, fail_after=16)
    with pytest.raises(RuntimeError):
        run_deep_checks(
            tmp_path, writer.entries, writer.ids, THRESHOLDS, RecordingProgress(),
            extractor_factory=lambda: extractor,
        )
    assert extractor.closed >= 1


def test_images_unreadable_at_extraction_are_left_out(tmp_path: Path) -> None:
    pytest.importorskip("torch")
    writer = build_dataset(tmp_path, ok_train=17, defect_train=4)
    (tmp_path / writer.entries[0].path).unlink()  # was readable during the scan
    (tmp_path / writer.entries[-1].path).unlink()  # a defect image: 3 left, below 4
    result = run_deep_checks(
        tmp_path, writer.entries, writer.ids, THRESHOLDS, RecordingProgress(),
        extractor_factory=lambda: RecordingExtractor(writer),
    )
    assert result.diversity.status == "done"
    assert (result.estimate.status, result.estimate.reason) == ("skipped", "not_enough_data")


# ---- with the real backbone ----------------------------------------------------------------

needs_weights = pytest.mark.skipif(
    not default_weights_path().is_file(), reason="backbone weights not downloaded"
)


@needs_weights
def test_real_run_is_deterministic_and_releases_gpu_memory(tmp_path: Path) -> None:
    torch = pytest.importorskip("torch")
    writer = build_dataset(
        tmp_path, kind="scene", ok_train=48, ok_test=8, defect_train=12, blob_radius=8, blob_strength=0.35
    )
    # Two exact copies and one picture of another product among the OK train images.
    writer.add(scene(0), "ok", "train")
    writer.add(scene(1), "ok", "train")
    writer.add(scene(3, product=4), "ok", "train")
    cuda = torch.cuda.is_available()
    if cuda:
        torch.cuda.synchronize()
        before = torch.cuda.memory_allocated()
    first = run_deep_checks(tmp_path, writer.entries, writer.ids, THRESHOLDS, RecordingProgress())
    if cuda:
        torch.cuda.synchronize()
        assert torch.cuda.memory_allocated() == before
        assert first.device == "cuda"
    second = run_deep_checks(tmp_path, writer.entries, writer.ids, THRESHOLDS, RecordingProgress())
    assert first == second

    assert first.diversity.status == "done"
    found = {f.code: f for f in first.diversity.findings}
    assert found["unusual_images"].image_ids == (writer.entries[-1].id,)
    assert "low_diversity" not in found  # 4 redundant of 51 is below 30%
    assert first.diversity.score == round(100 * (1 - 4 / 51))
    assert first.estimate.status == "done"
    points = first.estimate.estimate["points"]  # type: ignore[index]
    assert [p["ok_train_images"] for p in points] == [9, 19, 28, 38]  # 51 OK: smallest pool 38
    assert points[-1]["value"] > 0.8


@needs_weights
def test_real_run_on_cpu(tmp_path: Path) -> None:
    pytest.importorskip("torch")
    from licenta_ml.dataset_quality.features import BackboneExtractor

    writer = build_dataset(tmp_path, kind="scene", ok_train=16, defect_train=4)
    result = run_deep_checks(
        tmp_path, writer.entries, writer.ids, THRESHOLDS, RecordingProgress(),
        extractor_factory=lambda: BackboneExtractor.create(device="cpu"),
    )
    assert result.device == "cpu"
    assert result.diversity.status == "done"
    assert result.estimate.status == "done"
    assert result.estimate.estimate["points"][-1]["value"] == 1.0  # type: ignore[index]
