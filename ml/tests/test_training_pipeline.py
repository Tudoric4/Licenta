"""The ``training`` job end to end with tiny fake models on the CPU (training/pipeline.py).

The fakes have the interfaces of the real model modules; the real ones are exercised in
``test_training_models.py``.
"""

from __future__ import annotations

import copy
import hashlib
import json
import re
from collections.abc import Callable, Iterator
from dataclasses import dataclass
from pathlib import Path
from typing import Any

import numpy as np
import pytest

from licenta_ml import __version__
from licenta_ml.dataset_quality import imaging
from licenta_ml.server.jobs import JobCancelledError, JobFailedError
from licenta_ml.training import artifacts, pipeline
from licenta_ml.training.artifacts import FILE_NAMES, BundleError, load_bundle
from licenta_ml.training.data import (
    PURPOSE_PATCHCORE_FIT,
    PURPOSE_PREDICT,
    PURPOSE_SEGMENTATION_TRAIN,
    PURPOSE_SEGMENTATION_VALIDATION,
    PURPOSE_TEST,
    TRAINING_PURPOSES,
)
from licenta_ml.training.params import TrainingParams
from licenta_ml.training.pipeline import STAGE_NAMES, TrainingInternalError, run_training
from training_synthetic import (
    FakeLog,
    RecordingAudit,
    RecordingContext,
    TrainingDataset,
    fake_factories,
    fingerprint,
    small_dataset,
)

SHA256 = re.compile(r"[0-9a-f]{64}")


@dataclass
class Run:
    dataset: TrainingDataset
    params: dict[str, Any]
    result: dict[str, Any]
    context: RecordingContext
    audit: RecordingAudit
    log: FakeLog
    test_predictions: list[tuple[int, Any]]

    @property
    def output(self) -> Path:
        return self.dataset.root.joinpath(*self.params["output_dir"].split("/"))


def _run(
    dataset: TrainingDataset,
    *,
    context: RecordingContext | None = None,
    audit: RecordingAudit | None = None,
    log: FakeLog | None = None,
    factories: Any = None,
    **overrides: Any,
) -> tuple[dict[str, Any], dict[str, Any]]:
    params = dataset.params(**overrides)
    result = run_training(
        dataset.root,
        TrainingParams.model_validate(params),
        context if context is not None else RecordingContext(),
        factories=factories if factories is not None else fake_factories(log=log),
        device="cpu",
        audit=audit,
    )
    return params, result


@pytest.fixture(scope="module")
def shared_dataset(tmp_path_factory: pytest.TempPathFactory) -> TrainingDataset:
    return small_dataset(tmp_path_factory.mktemp("training"))


@pytest.fixture(scope="module")
def good_run(shared_dataset: TrainingDataset) -> Iterator[Run]:
    """One successful job, watched by the audit, the fakes' log and a recorder of the test
    predictions of the in-memory bundle."""
    recorded: list[tuple[int, Any]] = []
    original = artifacts.Bundle.predict

    def recording_predict(self: Any, images: Any, check_cancelled: Any = None) -> Any:
        predictions = original(self, images, check_cancelled)
        recorded.extend((len(recorded), p) for p in predictions)
        return predictions

    monkeypatch = pytest.MonkeyPatch()
    monkeypatch.setattr(artifacts.Bundle, "predict", recording_predict)
    context, audit, log = RecordingContext(), RecordingAudit(), FakeLog()
    try:
        params, result = _run(shared_dataset, context=context, audit=audit, log=log, max_epochs=2)
    finally:
        monkeypatch.undo()
    yield Run(shared_dataset, params, result, context, audit, log, recorded)


# ---- the result --------------------------------------------------------------------------------


def _assert_unit(value: Any) -> None:
    assert isinstance(value, float) and 0.0 <= value <= 1.0


def test_result_has_exactly_the_documented_shape(good_run: Run) -> None:
    result = good_run.result
    assert set(result) == {"engine_version", "duration_seconds", "device", "seed", "dataset", "models", "validation", "test"}
    assert result["engine_version"] == __version__ == "0.8.0"
    assert isinstance(result["duration_seconds"], float) and result["duration_seconds"] > 0
    assert result["device"] == "cpu" and result["seed"] == 1

    assert result["dataset"] == {
        "train_ok": 16, "train_defect": 8, "train_defect_annotated": 7, "test_ok": 4, "test_defect": 4,
        "defect_types": [{"class_index": 1, "train": 4, "test": 2}, {"class_index": 2, "train": 3, "test": 2}],
    }

    models = result["models"]
    assert set(models) == {"patchcore", "segformer", "unetpp", "meta"}
    assert set(models["patchcore"]) == {"file", "sha256", "size", "memory_patches"}
    assert set(models["segformer"]) == set(models["unetpp"]) == {"file", "sha256", "size", "epochs"}
    assert set(models["meta"]) == {"file", "sha256", "size"}
    for key, entry in models.items():
        assert entry["file"] == FILE_NAMES[key]
        assert SHA256.fullmatch(entry["sha256"])
        assert 1 <= entry["size"] <= 2**31
    assert models["patchcore"]["memory_patches"] >= 1
    assert 1 <= models["segformer"]["epochs"] <= 2 and 1 <= models["unetpp"]["epochs"] <= 2

    validation = result["validation"]
    assert set(validation) == {
        "folds", "images", "ok", "defect", "auroc", "model_auroc", "threshold",
        "max_miss_rate_permille", "missed", "false_rejects",
    }
    assert (validation["folds"], validation["images"], validation["ok"], validation["defect"]) == (2, 24, 16, 8)
    assert validation["max_miss_rate_permille"] == 0 and validation["missed"] == 0
    assert 0 <= validation["false_rejects"] <= 16
    _assert_unit(validation["auroc"])
    _assert_unit(validation["threshold"])
    assert set(validation["model_auroc"]) == {"patchcore", "segformer", "unetpp"}
    for value in validation["model_auroc"].values():
        _assert_unit(value)

    test = result["test"]
    assert set(test) == {
        "images", "ok", "defect", "true_positives", "false_negatives", "false_positives",
        "true_negatives", "confidence_level", "accuracy", "miss_rate", "false_reject_rate",
        "auroc", "model_auroc", "false_negative_ids", "false_positive_ids", "defect_types",
    }
    assert (test["images"], test["ok"], test["defect"]) == (8, 4, 4)
    assert test["true_positives"] + test["false_negatives"] == 4
    assert test["false_positives"] + test["true_negatives"] == 4
    assert test["confidence_level"] == 0.95
    for key in ("accuracy", "miss_rate", "false_reject_rate"):
        assert set(test[key]) == {"value", "low", "high"}
        assert 0.0 <= test[key]["low"] <= test[key]["value"] <= test[key]["high"] <= 1.0
    assert test["accuracy"]["value"] == round((test["true_positives"] + test["true_negatives"]) / 8, 4)
    assert test["miss_rate"]["value"] == round(test["false_negatives"] / 4, 4)
    _assert_unit(test["auroc"])
    assert set(test["model_auroc"]) == {"patchcore", "segformer", "unetpp"}
    test_ids = set(good_run.dataset.ids(split="test"))
    assert test["false_negative_ids"] == sorted(test["false_negative_ids"])
    assert set(test["false_negative_ids"] + test["false_positive_ids"]) <= test_ids
    assert len(test["false_negative_ids"]) == test["false_negatives"]
    assert len(test["false_positive_ids"]) == test["false_positives"]
    assert [t["class_index"] for t in test["defect_types"]] == [1, 2]
    for entry in test["defect_types"]:
        assert set(entry) == {"class_index", "images", "detected", "type_correct", "iou"}
        assert entry["images"] == 2
        assert 0 <= entry["type_correct"] <= entry["detected"] <= entry["images"]
        assert entry["iou"] is None or 0.0 <= entry["iou"] <= 1.0
    # Plain JSON: no NaN, no infinity, no NumPy types.
    json.dumps(result, allow_nan=False)


def test_files_exist_with_the_reported_hashes_and_sizes(good_run: Run) -> None:
    output = good_run.output
    assert sorted(p.name for p in output.iterdir()) == sorted(FILE_NAMES.values())
    for entry in good_run.result["models"].values():
        data = (output / entry["file"]).read_bytes()
        assert hashlib.sha256(data).hexdigest() == entry["sha256"]
        assert len(data) == entry["size"]
    meta = json.loads((output / "meta.json").read_text(encoding="utf-8"))
    assert meta["format_version"] == 1 and meta["engine_version"] == __version__
    assert meta["classes"] == [0, 1, 2]
    assert meta["threshold"] == good_run.result["validation"]["threshold"]
    assert meta["meta_model"]["features"][0] == "patchcore.score"
    assert len(meta["meta_model"]["features"]) == 1 + 2 * (2 + 2 * 2)


def test_stages_in_order_and_progress_monotonic(good_run: Run) -> None:
    assert good_run.context.stages == list(STAGE_NAMES)
    progress = [p for p, _ in good_run.context.reports]
    assert progress == sorted(progress)
    assert all(0.0 <= p <= 1.0 for p in progress)
    assert progress[-1] == pytest.approx(1.0)
    # Each stage starts at its documented share.
    starts = {}
    for value, stage in good_run.context.reports:
        if stage is not None and stage not in starts:
            starts[stage] = value
    assert starts["segformer_folds"] == pytest.approx(0.11)
    assert starts["saving"] == pytest.approx(0.98)


def test_models_are_released(good_run: Run) -> None:
    assert good_run.log.backbones and all(b.closed for b in good_run.log.backbones)
    assert good_run.log.patchcores and all(p.closed for p in good_run.log.patchcores)


# ---- the fixed test set never reaches training ---------------------------------------------


def test_no_test_image_reaches_anything_fitted(good_run: Run) -> None:
    dataset = good_run.dataset
    test_ids = set(dataset.ids(split="test"))
    group_of = {image["id"]: image["group"] for image in dataset.images}
    test_groups = {group_of[i] for i in test_ids}
    fitted = [r for r in good_run.audit.records if r[0] in TRAINING_PURPOSES]
    assert {r[0] for r in fitted} == TRAINING_PURPOSES  # every kind of fitting was watched
    for purpose, run, fold, ids in fitted:
        assert not set(ids) & test_ids, (purpose, run, fold)
        assert not {group_of[i] for i in ids} & test_groups, (purpose, run, fold)
    # Test images are read only for the final measurement, after every fit.
    test_reads = [index for index, r in enumerate(good_run.audit.records) if set(r[3]) & test_ids]
    assert test_reads and all(good_run.audit.records[i][0] == PURPOSE_TEST for i in test_reads)
    last_fit = max(index for index, r in enumerate(good_run.audit.records) if r[0] in TRAINING_PURPOSES)
    assert min(test_reads) > last_fit
    assert {i for i in test_reads for i in good_run.audit.records[i][3]} >= set()
    tested = {i for r in good_run.audit.records if r[0] == PURPOSE_TEST for i in r[3]}
    assert tested == test_ids


def test_patchcore_fits_saw_only_ok_train_pixels(good_run: Run) -> None:
    dataset = good_run.dataset
    by_print = {fingerprint(pixels): image_id for image_id, pixels in dataset.pixels.items()}
    ok_train = set(dataset.ids(split="train", label="ok"))
    assert len(good_run.log.patchcore_fits) == 3  # two folds + the final model
    for _, prints in good_run.log.patchcore_fits:
        seen = {by_print[p] for p in prints}
        assert seen <= ok_train
    assert {by_print[p] for p in good_run.log.patchcore_fits[-1][1]} == ok_train


def _folds(run: Run) -> dict[int, set[int]]:
    """Fold k = the images PatchCore's fold-k model predicted."""
    members: dict[int, set[int]] = {}
    for purpose, model, fold, ids in run.audit.records:
        if purpose == PURPOSE_PREDICT and model == "patchcore" and fold is not None:
            members.setdefault(fold, set()).update(ids)
    return members


def test_fold_models_never_see_their_fold(good_run: Run) -> None:
    folds = _folds(good_run)
    group_of = {image["id"]: image["group"] for image in good_run.dataset.images}
    train_ids = set(good_run.dataset.ids(split="train"))
    assert set(folds) == {0, 1}
    assert folds[0] | folds[1] == train_ids and not folds[0] & folds[1]
    fold_groups = {k: {group_of[i] for i in ids} for k, ids in folds.items()}
    assert not fold_groups[0] & fold_groups[1]  # the shared group stays in one fold
    for purpose, model, fold, ids in good_run.audit.records:
        if fold is None:
            continue
        if purpose in TRAINING_PURPOSES:
            assert not set(ids) & folds[fold], (purpose, model, fold)
            assert not {group_of[i] for i in ids} & fold_groups[fold]
        elif purpose == PURPOSE_PREDICT:
            assert set(ids) <= folds[fold]
    # Every train image got an out-of-fold prediction from every model.
    for model in ("patchcore", "segformer", "unetpp", "meta"):
        predicted = [i for p, m, _, ids in good_run.audit.records if p == PURPOSE_PREDICT and m == model for i in ids]
        assert sorted(predicted) == sorted(train_ids), model


def test_inner_validation_is_separate_from_its_run_and_fold(good_run: Run) -> None:
    folds = _folds(good_run)
    train: dict[tuple[str, int | None], set[int]] = {}
    validation: dict[tuple[str, int | None], set[int]] = {}
    for purpose, model, fold, ids in good_run.audit.records:
        if purpose == PURPOSE_SEGMENTATION_TRAIN:
            train.setdefault((model, fold), set()).update(ids)
        elif purpose == PURPOSE_SEGMENTATION_VALIDATION:
            validation.setdefault((model, fold), set()).update(ids)
    assert validation  # early stopping ran
    test_ids = set(good_run.dataset.ids(split="test"))
    for key, ids in validation.items():
        model, fold = key
        assert not ids & train[key]
        assert not ids & test_ids
        if fold is not None:
            assert not ids & folds[fold]
    # Segmentation never trains on a defect without a usable mask (ids 23: no mask, 24: type 3 only).
    for ids in train.values():
        assert not ids & {23, 24}
    assert {23, 24} <= folds[0] | folds[1]  # ...but they are predicted out of fold


def test_patchcore_fit_purposes_cover_ok_images_only(good_run: Run) -> None:
    ok_train = set(good_run.dataset.ids(split="train", label="ok"))
    fits = [r for r in good_run.audit.records if r[0] == PURPOSE_PATCHCORE_FIT]
    assert fits and all(set(r[3]) <= ok_train for r in fits)


# ---- determinism, reload, tampering --------------------------------------------------------


def test_same_seed_gives_the_same_result(good_run: Run) -> None:
    audit = RecordingAudit()
    _, again = _run(good_run.dataset, audit=audit, max_epochs=2)
    first = copy.deepcopy(good_run.result)
    del first["duration_seconds"], again["duration_seconds"]
    assert again == first
    assert audit.records == good_run.audit.records  # same folds, same order of the data


def test_another_seed_gives_other_folds(good_run: Run) -> None:
    audit = RecordingAudit()
    _run(good_run.dataset, audit=audit, seed=2, max_epochs=1)
    other = Run(good_run.dataset, {}, {}, RecordingContext(), audit, FakeLog(), [])
    assert _folds(other) != _folds(good_run)


def _expected_hashes(run: Run) -> dict[str, str]:
    return {key: entry["sha256"] for key, entry in run.result["models"].items()}


def test_saved_model_predicts_exactly_like_the_trained_one(good_run: Run) -> None:
    factories = fake_factories()
    bundle = load_bundle(good_run.dataset.root, good_run.params["output_dir"], _expected_hashes(good_run), "cpu", loaders=factories.loaders)
    try:
        test_ids = sorted(good_run.dataset.ids(split="test"))
        images = [imaging.load_work_image(good_run.dataset.root, good_run.dataset.path_of(i).relative_to(good_run.dataset.root).as_posix()) for i in test_ids]
        reloaded = bundle.predict(images)
    finally:
        bundle.close()
    trained = [p for _, p in good_run.test_predictions]
    assert len(trained) == len(reloaded) == 8
    for before, after in zip(trained, reloaded, strict=True):
        assert after.defect_probability == before.defect_probability
        assert after.is_defect == before.is_defect
        assert after.defect_type == before.defect_type
        assert np.array_equal(after.class_map, before.class_map)
        assert after.scores == before.scores
    verdicts = {i: p.is_defect for i, p in zip(test_ids, reloaded, strict=True)}
    labels = {image["id"]: image["label"] for image in good_run.dataset.images}
    assert sorted(i for i in test_ids if labels[i] == "ok" and verdicts[i]) == good_run.result["test"]["false_positive_ids"]
    assert sorted(i for i in test_ids if labels[i] == "defect" and not verdicts[i]) == good_run.result["test"]["false_negative_ids"]


@pytest.mark.parametrize("key", sorted(FILE_NAMES))
def test_a_tampered_file_is_refused_before_parsing(
    good_run: Run, key: str, tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    root = tmp_path / "root"
    target = root.joinpath(*good_run.params["output_dir"].split("/"))
    target.mkdir(parents=True)
    for name in FILE_NAMES.values():
        (target / name).write_bytes((good_run.output / name).read_bytes())
    path = target / FILE_NAMES[key]
    data = bytearray(path.read_bytes())
    data[len(data) // 2] ^= 0x01
    path.write_bytes(bytes(data))

    parsed: list[str] = []
    import safetensors.torch

    monkeypatch.setattr(artifacts, "parse_meta", lambda data: parsed.append("meta") or {})
    monkeypatch.setattr(safetensors.torch, "load", lambda data: parsed.append("tensors") or {})
    with pytest.raises(BundleError):
        load_bundle(root, good_run.params["output_dir"], _expected_hashes(good_run), "cpu", loaders=fake_factories().loaders)
    assert parsed == []


def test_load_bundle_refuses_bad_arguments(good_run: Run) -> None:
    loaders = fake_factories().loaders
    hashes = _expected_hashes(good_run)
    root = good_run.dataset.root
    with pytest.raises(BundleError):
        load_bundle(root, good_run.params["output_dir"] + "/..", hashes, "cpu", loaders=loaders)
    with pytest.raises(BundleError):
        load_bundle(root, good_run.params["output_dir"], {**hashes, "meta": hashes["meta"].upper()}, "cpu", loaders=loaders)
    with pytest.raises(BundleError):
        load_bundle(root, good_run.params["output_dir"], {k: v for k, v in hashes.items() if k != "meta"}, "cpu", loaders=loaders)
    missing = good_run.params["output_dir"][:-1] + ("0" if good_run.params["output_dir"][-1] != "0" else "1")
    with pytest.raises(BundleError):
        load_bundle(root, missing, hashes, "cpu", loaders=loaders)


def test_meta_with_valid_hash_but_invalid_content_is_refused(good_run: Run) -> None:
    meta = json.loads((good_run.output / "meta.json").read_bytes())
    for mutate in (
        lambda m: m.__setitem__("threshold", 1.5),
        lambda m: m.__setitem__("classes", [0, 2, 1]),
        lambda m: m.__setitem__("format_version", 2),
        lambda m: m["meta_model"]["features"].reverse(),
        lambda m: m["segformer"].__setitem__("channels", 4),
        lambda m: m.__setitem__("extra", 1),
    ):
        changed = copy.deepcopy(meta)
        mutate(changed)
        with pytest.raises(BundleError):
            artifacts.parse_meta(json.dumps(changed).encode())
    with pytest.raises(BundleError):
        artifacts.parse_meta(b'{"threshold": NaN}')
    with pytest.raises(BundleError):
        artifacts.parse_meta(b'{"a": 1, "a": 2}')
    assert artifacts.parse_meta((good_run.output / "meta.json").read_bytes())["classes"] == [0, 1, 2]


# ---- failures ------------------------------------------------------------------------------


def _expect_failure(dataset: TrainingDataset, code: str, **kwargs: Any) -> dict[str, Any]:
    params = dataset.params(**{k: v for k, v in kwargs.items() if k in ("max_epochs", "folds", "defect_types", "output_dir")})
    with pytest.raises(JobFailedError) as caught:
        run_training(
            dataset.root,
            TrainingParams.model_validate(params),
            kwargs.get("context", RecordingContext()),
            factories=kwargs.get("factories", fake_factories()),
            device="cpu",
        )
    assert caught.value.code == code
    assert not dataset.root.joinpath(*params["output_dir"].split("/")).exists()
    return params


@pytest.mark.parametrize(
    "case",
    ["no_active_type", "too_few_ok", "too_few_ok_groups", "no_test_defect", "masks_only_inactive", "too_many_folds"],
)
def test_not_enough_data(tmp_path: Path, case: str) -> None:
    dataset = TrainingDataset(tmp_path)
    ok_groups = 2 if case == "too_few_ok_groups" else None
    for index in range(3 if case == "too_few_ok" else 6):
        dataset.add(group=ok_groups)
    for classes in ((3,), (3,)) if case == "masks_only_inactive" else ((1,), (2,)):
        dataset.add(label="defect", classes=classes)
    dataset.add(split="test")
    if case != "no_test_defect":
        dataset.add(label="defect", split="test", classes=(1,))
    kwargs: dict[str, Any] = {"max_epochs": 1}
    if case == "no_active_type":
        kwargs["defect_types"] = [{"class_index": 1, "active": False}, {"class_index": 2, "active": False}]
    if case == "too_many_folds":
        kwargs["folds"] = 3
    _expect_failure(dataset, "not_enough_data", **kwargs)


@pytest.mark.parametrize("broken", ["train_image", "test_image", "train_mask", "test_mask_missing"])
def test_dataset_unreadable(tmp_path: Path, broken: str) -> None:
    dataset = small_dataset(tmp_path)
    if broken == "train_image":
        dataset.path_of(5).write_bytes(b"not a png")
    elif broken == "test_image":
        dataset.path_of(30).write_bytes(dataset.path_of(30).read_bytes()[:100])
    elif broken == "train_mask":
        dataset.path_of(17, "mask_path").write_bytes(dataset.path_of(1).read_bytes())  # RGB, not a mask
    else:
        dataset.path_of(29, "mask_path").unlink()
    _expect_failure(dataset, "dataset_unreadable", max_epochs=1)


def test_existing_output_folder_is_refused_and_kept(shared_dataset: TrainingDataset) -> None:
    output_dir = shared_dataset.output_dir()
    existing = shared_dataset.root.joinpath(*output_dir.split("/"))
    existing.mkdir(parents=True)
    (existing / "someone_elses.txt").write_text("keep me")
    with pytest.raises(JobFailedError) as caught:
        run_training(
            shared_dataset.root,
            TrainingParams.model_validate(shared_dataset.params(output_dir=output_dir)),
            RecordingContext(),
            factories=fake_factories(),
            device="cpu",
        )
    assert caught.value.code == "output_unavailable"
    assert (existing / "someone_elses.txt").read_text() == "keep me"


def test_unwritable_output_fails_at_saving_and_leaves_nothing(tmp_path: Path) -> None:
    dataset = small_dataset(tmp_path)
    models = tmp_path / "projects" / dataset.project / "models"
    models.parent.mkdir(parents=True, exist_ok=True)
    models.write_bytes(b"a file where the models folder should be")
    context = RecordingContext()
    _expect_failure(dataset, "output_unavailable", max_epochs=1, context=context)
    assert context.stage == "saving"
    assert models.read_bytes().startswith(b"a file")


@pytest.mark.parametrize("missing", ["backbone", "segformer", "unetpp"])
def test_weights_unavailable(shared_dataset: TrainingDataset, missing: str) -> None:
    context = RecordingContext()
    _expect_failure(shared_dataset, "weights_unavailable", max_epochs=1, context=context, factories=fake_factories(missing_weights=missing))
    assert context.stage == "loading_models"


def test_torch_unavailable(shared_dataset: TrainingDataset, monkeypatch: pytest.MonkeyPatch) -> None:
    from licenta_ml.models import backbone

    def no_torch() -> Any:
        raise ImportError("no torch")

    monkeypatch.setattr(backbone, "import_torch", no_torch)
    _expect_failure(shared_dataset, "torch_unavailable", max_epochs=1)


@pytest.mark.parametrize("event", ["fit_patchcore", "build_unetpp"])
def test_out_of_memory_releases_everything(shared_dataset: TrainingDataset, event: str) -> None:
    import torch

    calls = {"count": 0}

    def fail(name: str) -> None:
        if name == event:
            calls["count"] += 1
            if calls["count"] == 3:  # well into the job (the final model for PatchCore)
                raise torch.cuda.OutOfMemoryError("CUDA out of memory")

    log = FakeLog()
    _expect_failure(shared_dataset, "out_of_memory", max_epochs=1, factories=fake_factories(log=log, fail_in=fail))
    assert all(b.closed for b in log.backbones) and all(p.closed for p in log.patchcores)


@pytest.mark.parametrize(
    "message",
    [
        # PyTorch's CPU allocator on Windows, word for word.
        "[enforce fail at alloc_cpu.cpp:121] data. DefaultCPUAllocator: not enough memory: "
        "you tried to allocate 17592186044416 bytes.",
        "[enforce fail at alloc_cpu.cpp:118] err == 0. DefaultCPUAllocator: can't allocate memory: "
        "you tried to allocate 17592186044416 bytes. Error code 12 (Cannot allocate memory)",
        "CUDA error: out of memory",
        "cuDNN error: CUDNN_STATUS_ALLOC_FAILED",
    ],
)
def test_allocator_runtime_errors_are_out_of_memory(shared_dataset: TrainingDataset, message: str) -> None:
    def fail(name: str) -> None:
        if name == "build_segformer":
            raise RuntimeError(message)

    _expect_failure(shared_dataset, "out_of_memory", max_epochs=1, factories=fake_factories(fail_in=fail))


def test_another_runtime_error_is_not_called_out_of_memory(shared_dataset: TrainingDataset) -> None:
    def fail(name: str) -> None:
        if name == "build_segformer":
            raise RuntimeError("shape mismatch")

    params = shared_dataset.params(max_epochs=1)
    with pytest.raises(TrainingInternalError):
        run_training(
            shared_dataset.root,
            TrainingParams.model_validate(params),
            RecordingContext(),
            factories=fake_factories(fail_in=fail),
            device="cpu",
        )
    assert not shared_dataset.root.joinpath(*params["output_dir"].split("/")).exists()


def test_host_memory_error_is_out_of_memory(shared_dataset: TrainingDataset) -> None:
    def fail(name: str) -> None:
        if name == "build_segformer":
            raise MemoryError()

    _expect_failure(shared_dataset, "out_of_memory", max_epochs=1, factories=fake_factories(fail_in=fail))


def test_unexpected_error_is_internal_and_leaves_nothing(shared_dataset: TrainingDataset, monkeypatch: pytest.MonkeyPatch) -> None:
    def broken(*args: Any, **kwargs: Any) -> Any:
        raise RuntimeError("C:/secret/detail")

    monkeypatch.setattr(artifacts, "meta_bytes", broken)
    params = shared_dataset.params(max_epochs=1)
    with pytest.raises(TrainingInternalError) as caught:
        run_training(shared_dataset.root, TrainingParams.model_validate(params), RecordingContext(), factories=fake_factories(), device="cpu")
    assert "secret" not in str(caught.value)
    assert not shared_dataset.root.joinpath(*params["output_dir"].split("/")).exists()


def test_failure_while_writing_removes_the_files_already_written(
    shared_dataset: TrainingDataset, monkeypatch: pytest.MonkeyPatch
) -> None:
    written: list[str] = []
    original = artifacts.OutputWriter.write

    def write(self: Any, key: str, data: Any) -> Any:
        if key == "unetpp":
            assert self.directory is not None
            written.extend(p.name for p in self.directory.iterdir())
            raise OSError("disk full")
        return original(self, key, data)

    monkeypatch.setattr(artifacts.OutputWriter, "write", write)
    _expect_failure(shared_dataset, "output_unavailable", max_epochs=1)
    assert sorted(written) == ["patchcore.safetensors", "segformer.safetensors"]


# ---- cancellation --------------------------------------------------------------------------


@pytest.mark.parametrize(
    "stage", ["reading_images", "patchcore_folds", "segformer_folds", "unetpp_final", "testing", "saving"]
)
def test_cancellation_leaves_nothing_behind(shared_dataset: TrainingDataset, stage: str) -> None:
    context = RecordingContext(cancel_when=lambda progress, current: current == stage)
    log = FakeLog()
    params = shared_dataset.params(max_epochs=1)
    with pytest.raises(JobCancelledError):
        run_training(
            shared_dataset.root,
            TrainingParams.model_validate(params),
            context,
            factories=fake_factories(log=log),
            device="cpu",
        )
    assert context.stage == stage
    assert not shared_dataset.root.joinpath(*params["output_dir"].split("/")).exists()
    assert all(b.closed for b in log.backbones) and all(p.closed for p in log.patchcores)


def test_cancellation_between_saved_files(shared_dataset: TrainingDataset, monkeypatch: pytest.MonkeyPatch) -> None:
    context = RecordingContext()
    original = artifacts.OutputWriter.write

    def write(self: Any, key: str, data: Any) -> Any:
        info = original(self, key, data)
        if key == "segformer":
            context.cancelled = True
        return info

    monkeypatch.setattr(artifacts.OutputWriter, "write", write)
    params = shared_dataset.params(max_epochs=1)
    with pytest.raises(JobCancelledError):
        run_training(shared_dataset.root, TrainingParams.model_validate(params), context, factories=fake_factories(), device="cpu")
    assert not shared_dataset.root.joinpath(*params["output_dir"].split("/")).exists()


def test_cancellation_is_checked_at_every_image_read(shared_dataset: TrainingDataset, monkeypatch: pytest.MonkeyPatch) -> None:
    context = RecordingContext()
    reads: list[int] = []
    original = imaging.load_work_image

    def counting(root: Path, relative: str) -> Any:
        reads.append(1)
        if len(reads) == 3:
            context.cancelled = True
        return original(root, relative)

    monkeypatch.setattr(imaging, "load_work_image", counting)
    with pytest.raises(JobCancelledError):
        _run(shared_dataset, context=context, max_epochs=1)
    assert len(reads) == 3


def test_pipeline_module_exposes_the_documented_stages() -> None:
    assert STAGE_NAMES == (
        "reading_images", "loading_models", "patchcore_folds", "segformer_folds", "unetpp_folds",
        "meta_model", "patchcore_final", "segformer_final", "unetpp_final", "testing", "saving",
    )
    assert sum(weight for _, weight in pipeline.STAGES) == pytest.approx(1.0)


def test_the_final_networks_stop_on_a_part_of_their_own_training_images(good_run: Run) -> None:
    """A final network is chosen like a fold model (best epoch on images kept aside), never
    by a fixed number of epochs: the last epoch of such a run can be a network that finds
    nothing, and only the test set would tell."""
    dataset = good_run.dataset
    usable = set(dataset.ids(split="train")) - {23, 24}  # 23: no mask, 24: an inactive type only
    for model in ("segformer", "unetpp"):
        trained = {i for p, m, fold, ids in good_run.audit.records
                   if p == PURPOSE_SEGMENTATION_TRAIN and m == model and fold is None for i in ids}
        validated = {i for p, m, fold, ids in good_run.audit.records
                     if p == PURPOSE_SEGMENTATION_VALIDATION and m == model and fold is None for i in ids}
        assert validated, model
        assert not trained & validated
        assert trained | validated <= usable
        # Every annotated picture is used (an epoch draws only a part of the OK ones).
        assert usable - set(dataset.ids(split="train", label="ok")) <= trained | validated
        group_of = {image["id"]: image["group"] for image in dataset.images}
        assert not {group_of[i] for i in trained} & {group_of[i] for i in validated}
        assert 1 <= good_run.result["models"][model]["epochs"] <= good_run.params["max_epochs"]


def _scripted_training(
    dataset: TrainingDataset, monkeypatch: pytest.MonkeyPatch, script: list[tuple[float, float]]
) -> tuple[int, int]:
    """Trains a fake network while the validation answers ``script`` (Dice, loss), one entry
    per epoch. Returns (the epoch kept, the epochs trained)."""
    import torch

    from licenta_ml.training import segtrain
    from licenta_ml.training.data import DEFAULT_CACHE_BYTES, ImageStore
    from training_synthetic import fake_network

    request = TrainingParams.model_validate(dataset.params()).to_request()
    store = ImageStore(root=dataset.root, entries=request.images, active_classes=request.active_classes,
                       cache_bytes=DEFAULT_CACHE_BYTES, audit=None, check_cancelled=lambda: None)
    store.read_all(lambda fraction: None)
    ok = dataset.ids(split="train", label="ok")
    annotated = [i for i in dataset.ids(split="train", label="defect") if store.is_annotated(i)]
    calls: list[int] = []

    def scripted(*args: Any, **kwargs: Any) -> tuple[float, float]:
        calls.append(len(calls))
        return script[len(calls) - 1]

    monkeypatch.setattr(segtrain, "_validate", scripted)
    result = segtrain.train_network(
        torch,
        lambda: fake_network("unetpp", len(request.active_classes) + 1),
        name="unetpp",
        data=segtrain.RunData(tuple(ok[2:] + annotated[1:]), tuple(ok[:2] + annotated[:1]), frozenset(ok)),
        store=store,
        fold=None,
        device="cpu",
        max_epochs=len(script),
        seed=5,
        recipe=segtrain.SegmentationRecipe(batch_size=4, patience=2, min_epochs=1, ok_per_annotated=1, min_ok_per_epoch=4),
        progress=lambda fraction: None,
        check_cancelled=lambda: None,
    )
    return result.epochs, len(calls)


def test_a_network_still_learning_is_not_stopped_before_it_finds_the_defects(
    shared_dataset: TrainingDataset, monkeypatch: pytest.MonkeyPatch
) -> None:
    """Seen on the target laptop: U-Net++ spent 27 epochs with a Dice near zero while its
    validation loss kept falling, then reached 0.9. Patience counted on the Dice alone kept
    the network of epoch 12, which found nothing."""
    # A small Dice by chance in the first epoch, then none at all while the loss keeps falling.
    plateau = [(0.02, 2.0), *[(0.0, 2.0 - 0.1 * epoch) for epoch in range(1, 6)]]
    script = [*plateau, (0.8, 1.35), (0.8, 1.35), (0.8, 1.35), (0.8, 1.35), (0.8, 1.35)]
    kept, trained = _scripted_training(shared_dataset, monkeypatch, script)
    assert kept == 7
    assert trained == 9  # two epochs without any progress after the best one, then it stops


def test_training_stops_when_neither_the_dice_nor_the_loss_improves(
    shared_dataset: TrainingDataset, monkeypatch: pytest.MonkeyPatch
) -> None:
    script = [(0.5, 1.0)] * 8
    assert _scripted_training(shared_dataset, monkeypatch, script) == (1, 3)


def test_a_worse_dice_with_a_loss_lower_by_noise_runs_out_of_patience(
    shared_dataset: TrainingDataset, monkeypatch: pytest.MonkeyPatch
) -> None:
    """A loss lower only by noise is not learning."""
    script = [(0.5, 1.0), *[(0.4, 1.0 - 1e-4 * epoch) for epoch in range(1, 8)]]
    assert _scripted_training(shared_dataset, monkeypatch, script) == (1, 3)


Unused = Callable[..., None]
