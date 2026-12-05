"""The ``model_evaluation`` job with the tiny fake models on the CPU (retraining/evaluate.py)."""

from __future__ import annotations

import hashlib
import json
from collections.abc import Callable
from pathlib import Path
from typing import Any

import pytest

from licenta_ml import __version__
from licenta_ml.dataset_quality import imaging
from licenta_ml.retraining.evaluate import STAGE_NAMES, EvaluationInternalError, run_model_evaluation
from licenta_ml.retraining.params import ModelEvaluationParams
from licenta_ml.server.jobs import JobCancelledError, JobFailedError
from licenta_ml.training import artifacts
from licenta_ml.training.artifacts import FILE_NAMES
from licenta_ml.training.data import PURPOSE_TEST, TRAINING_PURPOSES
from test_model_evaluation_support import TrainedModel, trained  # noqa: F401 (fixture)
from training_synthetic import FakeLog, RecordingAudit, RecordingContext, fake_factories


def _run(
    trained: TrainedModel,
    params: dict[str, Any] | None = None,
    *,
    context: RecordingContext | None = None,
    audit: RecordingAudit | None = None,
    log: FakeLog | None = None,
    loaders: Any = None,
) -> dict[str, Any]:
    return run_model_evaluation(
        trained.dataset.root,
        ModelEvaluationParams.model_validate(params if params is not None else trained.params()),
        context if context is not None else RecordingContext(),
        loaders=loaders if loaders is not None else fake_factories(log=log).loaders,
        device="cpu",
        audit=audit,
    )


def _failure(trained: TrainedModel, params: dict[str, Any], **kwargs: Any) -> str:
    with pytest.raises(JobFailedError) as caught:
        _run(trained, params, **kwargs)
    return caught.value.code


def _snapshot(root: Path) -> dict[str, tuple[int, int]]:
    return {str(p): (p.stat().st_size, p.stat().st_mtime_ns) for p in sorted(root.rglob("*")) if p.is_file()}


def _rehash(trained: TrainedModel, model_dir: str) -> dict[str, str]:
    root = trained.dataset.root.joinpath(*model_dir.split("/"))
    return {key: hashlib.sha256((root / name).read_bytes()).hexdigest() for key, name in FILE_NAMES.items()}


# ---- the key property: the same numbers as the training report ---------------------------------


def test_the_test_object_equals_the_one_of_the_training_report(trained: TrainedModel) -> None:
    result = _run(trained)
    assert result["test"] == trained.result["test"]
    assert result["test"]["images"] == 8 and result["test"]["ok"] == 4 and result["test"]["defect"] == 4


def test_the_result_has_exactly_the_documented_shape(trained: TrainedModel) -> None:
    result = _run(trained)
    assert set(result) == {"engine_version", "duration_seconds", "device", "test"}
    assert result["engine_version"] == __version__
    assert isinstance(result["duration_seconds"], float) and result["duration_seconds"] >= 0
    assert result["device"] == "cpu"
    assert set(result["test"]) == set(trained.result["test"])


def test_the_order_of_the_images_does_not_matter(trained: TrainedModel) -> None:
    params = trained.params()
    params["images"].reverse()
    assert _run(trained, params)["test"] == trained.result["test"]


def test_a_subset_of_the_test_images_is_measured_on_that_subset(trained: TrainedModel) -> None:
    images = trained.test_images()
    ok = [i for i in images if i["label"] == "ok"][:2]
    defect = [i for i in images if i["label"] == "defect"][:2]
    test = _run(trained, trained.params(images=ok + defect))["test"]
    assert test["images"] == 4 and test["ok"] == 2 and test["defect"] == 2
    assert test["true_positives"] + test["false_negatives"] == 2
    assert test["false_positives"] + test["true_negatives"] == 2


# ---- what it reads, writes and reports ---------------------------------------------------------


def test_it_reads_only_the_given_images_for_the_purpose_test(trained: TrainedModel) -> None:
    audit = RecordingAudit()
    _run(trained, audit=audit)
    test_ids = set(trained.dataset.ids(split="test"))
    assert audit.records, "nothing was audited"
    assert {purpose for purpose, *_ in audit.records} == {PURPOSE_TEST}
    assert not {purpose for purpose, *_ in audit.records} & TRAINING_PURPOSES
    assert {i for _, _, _, ids in audit.records for i in ids} == test_ids
    assert {run for _, run, _, _ in audit.records} == {"bundle"}


def test_it_reads_no_file_besides_the_model_and_the_given_images(trained: TrainedModel, monkeypatch: pytest.MonkeyPatch) -> None:
    given = {image["path"] for image in trained.test_images()} | {
        image["mask_path"] for image in trained.test_images() if image["mask_path"] is not None
    }
    read: list[str] = []
    for name in ("load_work_image", "load_mask"):
        original = getattr(imaging, name)

        def watching(root: Path, relative: str, *, _original: Callable[..., Any] = original) -> Any:
            read.append(relative)
            return _original(root, relative)

        monkeypatch.setattr(imaging, name, watching)
    _run(trained)
    assert read and set(read) <= given


def test_nothing_is_written_to_disk(trained: TrainedModel) -> None:
    before = _snapshot(trained.dataset.root)
    _run(trained)
    assert _snapshot(trained.dataset.root) == before


def test_stages_and_progress(trained: TrainedModel) -> None:
    context = RecordingContext()
    _run(trained, context=context)
    assert context.stages == ["loading_models", "testing"] == list(STAGE_NAMES)
    values = [progress for progress, _ in context.reports]
    assert values == sorted(values) and 0.0 <= values[0] and values[-1] <= 1.0
    assert values[-1] == pytest.approx(1.0)


def test_the_model_leaves_the_device_on_success(trained: TrainedModel) -> None:
    log = FakeLog()
    _run(trained, log=log)
    assert log.backbones and all(b.closed for b in log.backbones)
    assert log.patchcores and all(p.closed for p in log.patchcores)


# ---- failures ----------------------------------------------------------------------------------


@pytest.mark.parametrize("key", sorted(FILE_NAMES))
def test_a_different_hash_is_model_unavailable(trained: TrainedModel, key: str) -> None:
    params = trained.params()
    digest = params["sha256"][key]
    params["sha256"][key] = ("0" if digest[0] != "0" else "1") + digest[1:]
    log = FakeLog()
    assert _failure(trained, params, log=log) == "model_unavailable"
    assert all(b.closed for b in log.backbones)


@pytest.mark.parametrize("key", sorted(FILE_NAMES))
def test_a_missing_file_is_model_unavailable(trained: TrainedModel, key: str) -> None:
    model_dir = trained.copy_model()
    trained.dataset.root.joinpath(*model_dir.split("/"), FILE_NAMES[key]).unlink()
    assert _failure(trained, trained.params(model_dir=model_dir)) == "model_unavailable"


def test_a_missing_folder_is_model_unavailable(trained: TrainedModel) -> None:
    other = f"projects/{trained.dataset.project}/models/{'c' * 32}"
    assert _failure(trained, trained.params(model_dir=other)) == "model_unavailable"


def test_invalid_content_with_the_right_hash_is_model_unavailable(trained: TrainedModel) -> None:
    for name, content in (("meta.json", b"{not json"), ("patchcore.safetensors", b"definitely not safetensors")):
        copy_dir = trained.copy_model()
        copy_root = trained.dataset.root.joinpath(*copy_dir.split("/"))
        (copy_root / name).write_bytes(content)
        params = trained.params(model_dir=copy_dir, sha256=_rehash(trained, copy_dir))
        assert _failure(trained, params) == "model_unavailable"


def test_valid_json_of_the_wrong_shape_is_model_unavailable(trained: TrainedModel) -> None:
    model_dir = trained.copy_model()
    root = trained.dataset.root.joinpath(*model_dir.split("/"))
    meta = json.loads((root / "meta.json").read_bytes())
    meta["threshold"] = 7.0
    (root / "meta.json").write_bytes(artifacts.meta_bytes(meta))
    assert _failure(trained, trained.params(model_dir=model_dir, sha256=_rehash(trained, model_dir))) == "model_unavailable"


def test_defect_types_that_do_not_describe_the_model_are_refused(trained: TrainedModel) -> None:
    params = trained.params(defect_types=[{"class_index": 1, "active": True}, {"class_index": 2, "active": False}])
    log = FakeLog()
    assert _failure(trained, params, log=log) == "model_unavailable"
    assert all(b.closed for b in log.backbones) and all(p.closed for p in log.patchcores)


def test_an_unreadable_image_is_dataset_unreadable(trained: TrainedModel) -> None:
    params = trained.params()
    victim = trained.dataset.root.joinpath(*params["images"][3]["path"].split("/"))
    saved = victim.read_bytes()
    victim.write_bytes(b"not a png")
    log = FakeLog()
    try:
        assert _failure(trained, params, log=log) == "dataset_unreadable"
    finally:
        victim.write_bytes(saved)
    assert all(b.closed for b in log.backbones) and all(p.closed for p in log.patchcores)


def test_a_missing_image_and_a_missing_mask_are_dataset_unreadable(trained: TrainedModel) -> None:
    params = trained.params()
    image = trained.dataset.root.joinpath(*params["images"][0]["path"].split("/"))
    saved = image.read_bytes()
    image.unlink()
    try:
        assert _failure(trained, params) == "dataset_unreadable"
    finally:
        image.write_bytes(saved)
    masked = next(i for i in params["images"] if i["mask_path"] is not None)
    mask = trained.dataset.root.joinpath(*masked["mask_path"].split("/"))
    saved = mask.read_bytes()
    mask.unlink()
    try:
        assert _failure(trained, params) == "dataset_unreadable"
    finally:
        mask.write_bytes(saved)


def test_torch_missing_is_torch_unavailable(trained: TrainedModel, monkeypatch: pytest.MonkeyPatch) -> None:
    from licenta_ml.models import backbone

    def missing() -> Any:
        raise ImportError("no torch")

    monkeypatch.setattr(backbone, "import_torch", missing)
    assert _failure(trained, trained.params()) == "torch_unavailable"


def test_memory_running_out_while_loading_is_out_of_memory(trained: TrainedModel) -> None:
    def fail_in(event: str) -> None:
        if event == "load_backbone":
            raise RuntimeError("CUDA out of memory. Tried to allocate 2.00 GiB")

    assert _failure(trained, trained.params(), loaders=fake_factories(fail_in=fail_in).loaders) == "out_of_memory"


def test_memory_running_out_while_testing_is_out_of_memory_and_releases_the_model(
    trained: TrainedModel, monkeypatch: pytest.MonkeyPatch
) -> None:
    def predict(self: Any, images: Any, check_cancelled: Any = None) -> Any:
        raise MemoryError()

    monkeypatch.setattr(artifacts.Bundle, "predict", predict)
    log = FakeLog()
    assert _failure(trained, trained.params(), log=log) == "out_of_memory"
    assert all(b.closed for b in log.backbones) and all(p.closed for p in log.patchcores)


def test_an_unexpected_error_is_internal_and_does_not_leak(trained: TrainedModel, monkeypatch: pytest.MonkeyPatch) -> None:
    def predict(self: Any, images: Any, check_cancelled: Any = None) -> Any:
        raise ValueError("secret detail C:/private/path")

    monkeypatch.setattr(artifacts.Bundle, "predict", predict)
    log = FakeLog()
    with pytest.raises(EvaluationInternalError) as caught:
        _run(trained, log=log)
    assert "secret" not in str(caught.value)
    assert all(b.closed for b in log.backbones) and all(p.closed for p in log.patchcores)


# ---- cancellation ------------------------------------------------------------------------------


def test_cancelling_before_the_start_does_nothing(trained: TrainedModel) -> None:
    context = RecordingContext()
    context.cancelled = True
    log = FakeLog()
    with pytest.raises(JobCancelledError):
        _run(trained, context=context, log=log)
    assert not log.backbones


def test_cancellation_is_checked_at_every_image(trained: TrainedModel, monkeypatch: pytest.MonkeyPatch) -> None:
    context = RecordingContext()
    reads: list[str] = []
    original = imaging.load_work_image

    def counting(root: Path, relative: str) -> Any:
        reads.append(relative)
        if len(reads) == 2:
            context.cancelled = True
        return original(root, relative)

    monkeypatch.setattr(imaging, "load_work_image", counting)
    log = FakeLog()
    with pytest.raises(JobCancelledError):
        _run(trained, context=context, log=log)
    assert len(reads) == 2  # the next image is not read
    assert all(b.closed for b in log.backbones) and all(p.closed for p in log.patchcores)


def test_cancellation_while_loading_the_model(trained: TrainedModel) -> None:
    context = RecordingContext(cancel_when=lambda _, stage: stage == "loading_models")
    with pytest.raises(JobCancelledError):
        _run(trained, context=context)
