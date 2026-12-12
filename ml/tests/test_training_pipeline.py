"""The ``training`` job end to end with tiny fake models on the CPU (training/pipeline.py).

The fakes have the interfaces of the real model modules; the real ones are exercised in
``test_training_models.py``.
"""

from __future__ import annotations

import copy
import dataclasses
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
from licenta_ml.training import artifacts, metrics, pipeline
from licenta_ml.training.artifacts import FILE_NAMES, BundleError, load_bundle
from licenta_ml.training.data import (
    PURPOSE_PATCHCORE_FIT,
    PURPOSE_FUSION_CHOICE,
    PURPOSE_PREDICT,
    PURPOSE_SEGMENTATION_TRAIN,
    PURPOSE_SEGMENTATION_VALIDATION,
    PURPOSE_TEST,
    PURPOSE_THRESHOLD,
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
    fake_network,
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


VALIDATION_KEYS = {
    "folds", "images", "ok", "defect", "auroc", "model_auroc", "threshold_rule",
    "max_miss_rate_permille", "threshold", "missed", "false_rejects", "balanced", "tradeoff",
}
USUAL_RATES = [0, 5, 10, 20, 30, 50, 100]


def test_result_has_exactly_the_documented_shape(good_run: Run) -> None:
    result = good_run.result
    assert set(result) == {"engine_version", "duration_seconds", "device", "seed", "dataset", "models", "validation", "test"}
    assert result["engine_version"] == __version__ == "0.10.0"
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
    assert set(validation) == VALIDATION_KEYS
    assert (validation["folds"], validation["images"], validation["ok"], validation["defect"]) == (2, 24, 16, 8)
    assert validation["threshold_rule"] == "max_miss_rate"  # the tests' default: the 0 permille limit
    balanced = validation["balanced"]
    assert set(balanced) == {"threshold", "missed", "false_rejects"}
    _assert_unit(balanced["threshold"])
    assert type(balanced["missed"]) is int and 0 <= balanced["missed"] <= 8
    assert type(balanced["false_rejects"]) is int and 0 <= balanced["false_rejects"] <= 16
    tradeoff = validation["tradeoff"]
    assert [row["max_miss_rate_permille"] for row in tradeoff] == USUAL_RATES
    for row in tradeoff:
        assert set(row) == {"max_miss_rate_permille", "threshold", "missed", "false_rejects"}
        assert isinstance(row["threshold"], float) and isinstance(row["missed"], int)
    own = next(row for row in tradeoff if row["max_miss_rate_permille"] == validation["max_miss_rate_permille"])
    assert (own["threshold"], own["missed"], own["false_rejects"]) == (
        validation["threshold"], validation["missed"], validation["false_rejects"],
    )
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


def _assert_no_test_image_reaches_anything_fitted(dataset: TrainingDataset, audit: RecordingAudit) -> None:
    test_ids = set(dataset.ids(split="test"))
    group_of = {image["id"]: image["group"] for image in dataset.images}
    test_groups = {group_of[i] for i in test_ids}
    fitted = [r for r in audit.records if r[0] in TRAINING_PURPOSES]
    assert {r[0] for r in fitted} == TRAINING_PURPOSES  # every kind of fitting was watched
    for purpose, run, fold, ids in fitted:
        assert not set(ids) & test_ids, (purpose, run, fold)
        assert not {group_of[i] for i in ids} & test_groups, (purpose, run, fold)
    # Test images are read only for the final measurement, after every fit.
    test_reads = [index for index, r in enumerate(audit.records) if set(r[3]) & test_ids]
    assert test_reads and all(audit.records[i][0] == PURPOSE_TEST for i in test_reads)
    last_fit = max(index for index, r in enumerate(audit.records) if r[0] in TRAINING_PURPOSES)
    assert min(test_reads) > last_fit
    tested = {i for r in audit.records if r[0] == PURPOSE_TEST for i in r[3]}
    assert tested == test_ids


def test_no_test_image_reaches_anything_fitted(good_run: Run) -> None:
    _assert_no_test_image_reaches_anything_fitted(good_run.dataset, good_run.audit)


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


# ---- the threshold rules -------------------------------------------------------------------


@dataclass
class RuleCall:
    rule: str
    labels: list[int]
    probabilities: list[float]
    rate: int | None


def _watch_rules(monkeypatch: pytest.MonkeyPatch) -> list[RuleCall]:
    """Records what each threshold rule is given (the trade-off rows go through
    ``choose_threshold`` too)."""
    calls: list[RuleCall] = []
    balanced, limit = metrics.choose_balanced_threshold, metrics.choose_threshold

    def watched_balanced(labels: Any, probabilities: Any) -> Any:
        calls.append(RuleCall("balanced", [int(v) for v in labels], [float(v) for v in probabilities], None))
        return balanced(labels, probabilities)

    def watched_limit(labels: Any, probabilities: Any, rate: int) -> Any:
        calls.append(RuleCall("max_miss_rate", [int(v) for v in labels], [float(v) for v in probabilities], rate))
        return limit(labels, probabilities, rate)

    monkeypatch.setattr(metrics, "choose_balanced_threshold", watched_balanced)
    monkeypatch.setattr(metrics, "choose_threshold", watched_limit)
    return calls


@pytest.fixture(scope="module")
def balanced_run(shared_dataset: TrainingDataset) -> Iterator[tuple[Run, list[RuleCall]]]:
    """The job of ``good_run`` (same data, seed and epochs) with the automatic threshold rule,
    and what the rules were given."""
    monkeypatch = pytest.MonkeyPatch()
    calls = _watch_rules(monkeypatch)
    context, audit, log = RecordingContext(), RecordingAudit(), FakeLog()
    try:
        params, result = _run(
            shared_dataset, context=context, audit=audit, log=log, max_epochs=2, max_miss_rate_permille=None
        )
    finally:
        monkeypatch.undo()
    yield Run(shared_dataset, params, result, context, audit, log, []), calls


def _used(validation: dict[str, Any]) -> dict[str, Any]:
    return {key: validation[key] for key in ("threshold", "missed", "false_rejects")}


def _as_report(choice: metrics.ThresholdChoice) -> dict[str, Any]:
    return {"threshold": choice.threshold, "missed": choice.missed, "false_rejects": choice.false_rejects}


def test_the_balanced_rule_result_has_the_documented_shape(balanced_run: tuple[Run, list[RuleCall]]) -> None:
    run, calls = balanced_run
    assert run.params["max_miss_rate_permille"] is None
    validation = run.result["validation"]
    assert set(validation) == VALIDATION_KEYS
    assert validation["threshold_rule"] == "balanced"
    assert validation["max_miss_rate_permille"] is None
    # ``balanced`` is exactly the threshold in use, and the one the model was saved with.
    assert validation["balanced"] == _used(validation)
    _assert_unit(validation["threshold"])
    assert type(validation["missed"]) is int and type(validation["false_rejects"]) is int
    meta = json.loads((run.output / "meta.json").read_text(encoding="utf-8"))
    assert meta["threshold"] == validation["threshold"]
    # The rule recomputed from what it was given.
    first = calls[0]
    assert validation["balanced"] == _as_report(metrics.choose_balanced_threshold(first.labels, first.probabilities))
    # Only the usual rates: the run has no rate of its own.
    assert [row["max_miss_rate_permille"] for row in validation["tradeoff"]] == USUAL_RATES
    for row in validation["tradeoff"]:
        assert set(row) == {"max_miss_rate_permille", "threshold", "missed", "false_rejects"}
        choice = metrics.choose_threshold(first.labels, first.probabilities, row["max_miss_rate_permille"])
        assert {k: v for k, v in row.items() if k != "max_miss_rate_permille"} == _as_report(choice)
    assert '"max_miss_rate_permille": null' in json.dumps(run.result, allow_nan=False)


def test_the_threshold_rule_changes_nothing_but_the_threshold(
    good_run: Run, balanced_run: tuple[Run, list[RuleCall]]
) -> None:
    run, _ = balanced_run
    rule_keys = {"threshold_rule", "max_miss_rate_permille", "threshold", "missed", "false_rejects"}
    limited, automatic = good_run.result["validation"], run.result["validation"]
    # Same out-of-fold probabilities: the same balanced choice and the same trade-off rows
    # whichever rule the run used (0 permille is one of the usual rates).
    assert {k: v for k, v in automatic.items() if k not in rule_keys} == {
        k: v for k, v in limited.items() if k not in rule_keys
    }
    assert _used(automatic) == limited["balanced"]
    assert run.result["dataset"] == good_run.result["dataset"]
    for key in ("patchcore", "segformer", "unetpp"):
        assert run.result["models"][key] == good_run.result["models"][key]
    # meta.json differs by the threshold alone.
    automatic_meta = json.loads((run.output / "meta.json").read_bytes())
    limited_meta = json.loads((good_run.output / "meta.json").read_bytes())
    assert {**automatic_meta, "threshold": None} == {**limited_meta, "threshold": None}


def test_the_rules_see_only_out_of_fold_probabilities_of_training_images(
    balanced_run: tuple[Run, list[RuleCall]]
) -> None:
    run, calls = balanced_run
    dataset = run.dataset
    _assert_no_test_image_reaches_anything_fitted(dataset, run.audit)
    train_ids = sorted(dataset.ids(split="train"))
    label_of = {image["id"]: 1 if image["label"] == "defect" else 0 for image in dataset.images}
    # One hand-over of the training images for the threshold, after the meta-model predicted
    # each of them out of fold.
    records = [(index, r) for index, r in enumerate(run.audit.records) if r[0] == PURPOSE_THRESHOLD]
    assert [r for _, r in records] == [(PURPOSE_THRESHOLD, "meta", None, tuple(train_ids))]
    meta_predictions = [
        index for index, r in enumerate(run.audit.records) if r[0] == PURPOSE_PREDICT and r[1] == "meta"
    ]
    assert max(meta_predictions) < records[0][0]
    # The balanced rule once, then the seven trade-off rows: all on the same 24 probabilities,
    # one per training image.
    assert [(call.rule, call.rate) for call in calls] == [("balanced", None)] + [
        ("max_miss_rate", rate) for rate in USUAL_RATES
    ]
    for call in calls:
        assert call.labels == [label_of[i] for i in train_ids]
        assert call.probabilities == calls[0].probabilities
    assert len(calls[0].probabilities) == 24 and all(0.0 <= p <= 1.0 for p in calls[0].probabilities)


_BLIND_SPOT_OK = [0.02 + 0.01 * index for index in range(16)]
_BLIND_SPOT_DEFECT = [0.01, 0.6, 0.65, 0.7, 0.75, 0.8, 0.85, 0.9]
"""Out-of-fold probabilities like the real project's: the models do not see one defect at all,
and the miss-rate limit puts the threshold under every OK image to catch it."""


def _blind_spot(self: Any, oof: Any, fold_of: Any, names: Any) -> Any:
    ok, defect = iter(_BLIND_SPOT_OK), iter(_BLIND_SPOT_DEFECT)
    return np.array([next(defect) if label == 1 else next(ok) for label in oof.labels], dtype=np.float64)


@pytest.mark.parametrize(
    ("rate", "rule", "used", "rates"),
    [
        (None, "balanced", (0.6, 1, 0), USUAL_RATES),
        (0, "max_miss_rate", (0.01, 0, 16), USUAL_RATES),
        (10, "max_miss_rate", (0.01, 0, 16), USUAL_RATES),
        # floor(125 * 8 / 1000) = 1 miss allowed: the run's own rate is a row of its own.
        (125, "max_miss_rate", (0.6, 1, 0), [*USUAL_RATES, 125]),
        (124, "max_miss_rate", (0.01, 0, 16), [*USUAL_RATES, 124]),
    ],
)
def test_each_rule_on_a_defect_the_models_do_not_see(
    shared_dataset: TrainingDataset,
    monkeypatch: pytest.MonkeyPatch,
    rate: int | None,
    rule: str,
    used: tuple[float, int, int],
    rates: list[int],
) -> None:
    monkeypatch.setattr(pipeline._TrainingJob, "_meta_out_of_fold", _blind_spot)
    params, result = _run(shared_dataset, max_epochs=1, max_miss_rate_permille=rate)
    validation = result["validation"]
    assert set(validation) == VALIDATION_KEYS
    assert (validation["threshold_rule"], validation["max_miss_rate_permille"]) == (rule, rate)
    assert (validation["threshold"], validation["missed"], validation["false_rejects"]) == used
    # 0.01: 0 * 16 + 16 * 8 = 128; 0.6: 1 * 16 + 0 * 8 = 16; each higher candidate 16 more.
    assert validation["balanced"] == {"threshold": 0.6, "missed": 1, "false_rejects": 0}
    tradeoff = validation["tradeoff"]
    assert [row["max_miss_rate_permille"] for row in tradeoff] == rates
    for row in tradeoff:
        expected = (0.6, 1, 0) if row["max_miss_rate_permille"] >= 125 else (0.01, 0, 16)
        assert (row["threshold"], row["missed"], row["false_rejects"]) == expected
    # The threshold in use is the one written with the model.
    meta = json.loads(shared_dataset.root.joinpath(*params["output_dir"].split("/"), "meta.json").read_bytes())
    assert meta["threshold"] == used[0]
    assert "max_miss_rate_permille" not in meta and "threshold_rule" not in meta
    json.dumps(result, allow_nan=False)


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


# ---- segmentation fusion -------------------------------------------------------------------


SEGFORMER, UNETPP = "segformer", "unetpp"
BOTH = (SEGFORMER, UNETPP)


def _pixels(*rows: list[float], dtype: Any = None) -> Any:
    """(1, C, 1, len(rows)) probabilities: one pixel per row, channel 0 the background."""
    import torch

    return torch.tensor(rows, dtype=dtype or torch.float32).T.reshape(1, len(rows[0]), 1, len(rows))


def _fuse(fusion: str, per_channel: Any, by_network: dict[str, Any]) -> list[int]:
    import torch

    fused = artifacts.SegmentationFusion(torch, fusion, per_channel)
    for name in BOTH:
        if name in by_network:
            fused.add(name, by_network[name].clone())
    return fused.class_map().ravel().tolist()


def test_a_blind_network_left_out_of_a_class_no_longer_cancels_the_other() -> None:
    blind = _pixels([1.0, 0.0, 0.0], [1.0, 0.0, 0.0])
    sees = _pixels([0.0, 1.0, 0.0], [0.0, 0.0, 1.0])
    networks = {SEGFORMER: blind, UNETPP: sees}
    assert _fuse("class_networks", ((UNETPP,), BOTH), networks) == [1, 0]  # class 2 still listens to both
    assert _fuse("class_networks", ((UNETPP,), (UNETPP,)), networks) == [1, 2]
    assert _fuse("class_networks", (BOTH, BOTH), networks) == [0, 0]
    assert _fuse("mean_probability", None, networks) == [0, 0]


def test_with_both_networks_everywhere_the_map_is_the_mean_rule() -> None:
    import torch

    generator = torch.Generator().manual_seed(5)
    for channels in (2, 3, 5):
        first = torch.softmax(torch.randn(2, channels, 16, 16, generator=generator, dtype=torch.float64) * 3, dim=1)
        second = torch.softmax(torch.randn(2, channels, 16, 16, generator=generator, dtype=torch.float64) * 3, dim=1)
        networks = {SEGFORMER: first, UNETPP: second}
        assert _fuse("class_networks", (BOTH,) * (channels - 1), networks) == _fuse("mean_probability", None, networks)


def test_ties_go_to_the_background_then_to_the_lowest_class() -> None:
    only = {UNETPP: _pixels([0.5, 0.5, 0.0], [0.2, 0.4, 0.4], [0.3, 0.3, 0.4])}
    # s = (0, -0.5), (0.2, 0.2), (0, 0.1)
    assert _fuse("class_networks", ((UNETPP,), (UNETPP,)), only) == [0, 1, 2]


def test_classes_with_different_networks_in_one_picture() -> None:
    segformer = _pixels([0.1, 0.0, 0.9], [0.9, 0.05, 0.05], [0.1, 0.9, 0.0])
    unetpp = _pixels([0.9, 0.1, 0.0], [0.2, 0.8, 0.0], [0.9, 0.1, 0.0])
    # Class 1 listens to U-Net++ only, class 2 to SegFormer only.
    per_channel = ((UNETPP,), (SEGFORMER,))
    assert _fuse("class_networks", per_channel, {SEGFORMER: segformer, UNETPP: unetpp}) == [2, 1, 0]


def test_a_fusion_with_the_wrong_networks_is_refused() -> None:
    for fusion, per_channel in (("max", None), ("mean_probability", (BOTH,)), ("class_networks", None)):
        with pytest.raises(ValueError):
            artifacts.SegmentationFusion(None, fusion, per_channel)


def test_a_new_model_records_class_networks_for_every_active_class(good_run: Run) -> None:
    meta = json.loads((good_run.output / "meta.json").read_bytes())
    assert meta["segmentation_fusion"] == "class_networks"
    assert set(meta["fusion_networks"]) == {"1", "2"}
    assert all(value in (["segformer", "unetpp"], ["segformer"], ["unetpp"]) for value in meta["fusion_networks"].values())


def test_the_fusion_choice_reads_only_training_images(good_run: Run) -> None:
    train_ids = set(good_run.dataset.ids(split="train"))
    records = [r for r in good_run.audit.records if r[0] == PURPOSE_FUSION_CHOICE]
    read = [i for r in records for i in r[3]]
    assert sorted(read) == sorted(train_ids)  # every train image once, through its own fold
    assert all(run == "fusion" and fold is None for _, run, fold, _ in records)
    # Read after both networks of each fold predicted it, before any final model.
    records_in_order = list(enumerate(good_run.audit.records))
    first_final = min(i for i, r in records_in_order if r[2] is None and r[0] == PURPOSE_SEGMENTATION_TRAIN)
    assert max(i for i, r in records_in_order if r[0] == PURPOSE_FUSION_CHOICE) < first_final


def _with_fusion(meta: dict[str, Any], fusion: Any, networks: Any = ...) -> bytes:
    changed = copy.deepcopy(meta)
    changed["segmentation_fusion"] = fusion
    changed.pop("fusion_networks", None)
    if networks is not ...:
        changed["fusion_networks"] = networks
    return json.dumps(changed).encode()


def test_meta_fusion_networks_are_validated(good_run: Run) -> None:
    meta = json.loads((good_run.output / "meta.json").read_bytes())
    for networks in ({"1": ["unetpp"], "2": ["segformer", "unetpp"]}, {"1": ["segformer"], "2": ["unetpp"]}):
        parsed = artifacts.parse_meta(_with_fusion(meta, "class_networks", networks))
        assert parsed["fusion_networks"] == networks
    assert "fusion_networks" not in artifacts.parse_meta(_with_fusion(meta, "mean_probability"))
    for fusion, networks in (
        ("class_networks", {"1": ["unetpp"]}),  # a class missing
        ("class_networks", {"1": ["unetpp"], "2": ["unetpp"], "3": ["unetpp"]}),  # an extra class
        ("class_networks", {"1": ["unetpp"], "02": ["unetpp"]}),  # not the canonical key
        ("class_networks", {"1": ["deeplab"], "2": ["unetpp"]}),  # unknown network
        ("class_networks", {"1": [], "2": ["unetpp"]}),  # empty
        ("class_networks", {"1": ["unetpp", "segformer"], "2": ["unetpp"]}),  # wrong order
        ("class_networks", {"1": ["unetpp", "unetpp"], "2": ["unetpp"]}),  # repeated
        ("class_networks", {"1": "unetpp", "2": ["unetpp"]}),  # not a list
        ("class_networks", ["unetpp", "unetpp"]),  # not an object
        ("class_networks", ...),  # absent
        ("mean_probability", {"1": ["unetpp"], "2": ["unetpp"]}),  # present on an old model
        ("max_probability", ...),
        ("", ...),
        (None, ...),
        (["class_networks"], ...),
        (1, ...),
    ):
        with pytest.raises(BundleError):
            artifacts.parse_meta(_with_fusion(meta, fusion, networks))


def _tagged_network(name: str, channels: int) -> Any:
    """A fake network carrying the fold it was trained for (-1: final or not trained yet) in
    its state, so a rebuilt fold network says which fold's weights it holds."""
    import torch

    network = fake_network(name, channels)
    network.register_buffer("fold_tag", torch.tensor(-1, dtype=torch.int64))
    return network


def test_the_fusion_counts_of_a_fold_come_from_both_networks_of_that_fold(
    shared_dataset: TrainingDataset, monkeypatch: pytest.MonkeyPatch
) -> None:
    import torch

    base = fake_factories()
    factories = dataclasses.replace(
        base,
        build_pretrained=_tagged_network,
        loaders=dataclasses.replace(base.loaders, build_segmentation=_tagged_network),
    )
    original_train = pipeline._TrainingJob._train
    original_earlier = pipeline._TrainingJob._earlier_fold_networks
    original_tally = pipeline._TrainingJob._tally_fusion
    earlier_tags: dict[int, dict[str, int]] = {}
    tallied: list[tuple[int, dict[str, int], tuple[int, ...]]] = []

    def train(self: Any, net_index: int, name: str, data: Any, fold: int | None, progress: Any) -> Any:
        run = original_train(self, net_index, name, data, fold, progress)
        with torch.no_grad():
            run.network.fold_tag.fill_(-1 if fold is None else fold)
        return run

    def earlier(self: Any, net_index: int, fold: int) -> dict[str, Any]:
        networks = original_earlier(self, net_index, fold)
        earlier_tags[fold] = {name: int(network.fold_tag) for name, network in networks.items()}
        return networks

    def tally(self: Any, ids: Any, by_network: Any) -> None:
        tags = {"unetpp": int(self.network.fold_tag), **earlier_tags[int(self.network.fold_tag)]}
        tallied.append((int(self.network.fold_tag), tags, tuple(ids)))
        original_tally(self, ids, by_network)

    monkeypatch.setattr(pipeline._TrainingJob, "_train", train)
    monkeypatch.setattr(pipeline._TrainingJob, "_earlier_fold_networks", earlier)
    monkeypatch.setattr(pipeline._TrainingJob, "_tally_fusion", tally)
    audit = RecordingAudit()
    _run(shared_dataset, audit=audit, factories=factories, max_epochs=1)

    run = Run(shared_dataset, {}, {}, RecordingContext(), audit, FakeLog(), [])
    folds = _folds(run)
    group_of = {image["id"]: image["group"] for image in shared_dataset.images}
    assert {fold for fold, _, _ in tallied} == set(folds)
    for fold, tags, ids in tallied:
        assert tags == {"segformer": fold, "unetpp": fold}, (fold, tags)
        assert set(ids) <= folds[fold]
        held_groups = {group_of[i] for i in folds[fold]}
        for purpose, model, trained_fold, trained_ids in audit.records:
            if purpose in (PURPOSE_SEGMENTATION_TRAIN, PURPOSE_SEGMENTATION_VALIDATION) and trained_fold == fold:
                assert not set(trained_ids) & folds[fold], (model, fold)
                assert not {group_of[i] for i in trained_ids} & held_groups, (model, fold)


_DARK_LINE, _GREY_SQUARE = 2, 5  # paint_defect: class 2 a dark line (10), others a grey square (60)


def _oracle_network(name: str, channels: int) -> Any:
    """Finds the painted defects by their grey level; SegFormer is blind to the square type
    (channel 2 = class 5). The trained layers are multiplied by 0, so training cannot change
    what it sees."""
    import torch
    from torch import nn

    class Oracle(nn.Module):
        def __init__(self) -> None:
            super().__init__()
            self.body = nn.Conv2d(3, channels, 1)

        def forward(self, x: torch.Tensor) -> torch.Tensor:
            grey = (x[:, 0] * 0.229 + 0.485) * 255.0
            logits = torch.full((x.shape[0], channels, *x.shape[-2:]), -20.0, dtype=x.dtype, device=x.device)
            logits[:, 0] = 20.0
            line = grey <= 30
            square = (grey >= 45) & (grey <= 75)
            logits[:, 0][line] = -20.0
            logits[:, 1][line] = 20.0
            if name != "segformer":
                logits[:, 0][square] = -20.0
                logits[:, 2][square] = 20.0
            return logits + 0.0 * self.body(x)

    return Oracle()


def test_a_class_one_network_never_sees_listens_only_to_the_other(tmp_path: Path) -> None:
    dataset = TrainingDataset(tmp_path)
    for _ in range(12):
        dataset.add()
    for index in range(8):
        dataset.add(label="defect", classes=(_DARK_LINE,) if index % 2 else (_GREY_SQUARE,))
    dataset.add(split="test")
    dataset.add(split="test")
    dataset.add(label="defect", split="test", classes=(_DARK_LINE,))
    dataset.add(label="defect", split="test", classes=(_GREY_SQUARE,))
    base = fake_factories()
    factories = dataclasses.replace(
        base,
        build_pretrained=_oracle_network,
        loaders=dataclasses.replace(base.loaders, build_segmentation=_oracle_network),
    )
    types = [{"class_index": _DARK_LINE, "active": True}, {"class_index": _GREY_SQUARE, "active": True}]
    params, result = _run(dataset, factories=factories, max_epochs=1, defect_types=types)
    meta = json.loads(dataset.root.joinpath(*params["output_dir"].split("/"), "meta.json").read_bytes())
    assert meta["classes"] == [0, 2, 5]
    assert meta["segmentation_fusion"] == "class_networks"
    assert meta["fusion_networks"] == {"2": ["segformer", "unetpp"], "5": ["unetpp"]}
    # The fused map of the test stage follows the choice: the square type is found.
    iou = {t["class_index"]: t["iou"] for t in result["test"]["defect_types"]}
    assert iou[_GREY_SQUARE] is not None and iou[_GREY_SQUARE] > 0.5  # 0 under the mean rule
    assert iou[_DARK_LINE] is not None and iou[_DARK_LINE] > 0.5


def test_an_old_model_is_predicted_with_the_mean_of_the_two_networks(good_run: Run, tmp_path: Path) -> None:
    import torch

    from licenta_ml.training.segtrain import predict_probabilities

    root = tmp_path / "root"
    target = root.joinpath(*good_run.params["output_dir"].split("/"))
    target.mkdir(parents=True)
    for name in FILE_NAMES.values():
        (target / name).write_bytes((good_run.output / name).read_bytes())
    meta = json.loads((target / "meta.json").read_bytes())
    meta["segmentation_fusion"] = "mean_probability"
    del meta["fusion_networks"]
    data = artifacts.meta_bytes(meta)
    (target / "meta.json").write_bytes(data)
    hashes = {**_expected_hashes(good_run), "meta": hashlib.sha256(data).hexdigest()}

    test_ids = sorted(good_run.dataset.ids(split="test"))
    images = np.stack([
        imaging.load_work_image(good_run.dataset.root, good_run.dataset.path_of(i).relative_to(good_run.dataset.root).as_posix())
        for i in test_ids
    ])
    old = load_bundle(root, good_run.params["output_dir"], hashes, "cpu", loaders=fake_factories().loaders)
    try:
        assert old.fusion == "mean_probability"
        predictions = old.predict(images)
        # The map of engine 0.8, computed here without the fusion code.
        total = sum(predict_probabilities(torch, old._networks[n], images, "cpu") for n in ("segformer", "unetpp"))
        expected = total.argmax(dim=1).numpy()
    finally:
        old.close()
    lookup = np.array([0, 1, 2], dtype=np.uint8)
    trained = [p for _, p in good_run.test_predictions]
    for row, (before, after) in enumerate(zip(trained, predictions, strict=True)):
        assert np.array_equal(after.class_map, lookup[expected[row]])
        # The verdict never depends on the fusion.
        assert (after.defect_probability, after.is_defect, after.scores) == (
            before.defect_probability, before.is_defect, before.scores,
        )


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
