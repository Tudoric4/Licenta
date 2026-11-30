"""The whole evaluation on synthetic files, with a fake deep phase (dataset_quality/evaluate.py)."""

from __future__ import annotations

import sys
import types
from pathlib import Path
from typing import Any

import numpy as np
import pytest

from dq_synthetic import (
    SIDE,
    FakeDeep,
    SyntheticDataset,
    blurred,
    jpeg_bytes,
    mask_with,
    png_bytes,
    square_mask,
    textured,
)
from licenta_ml.dataset_quality.evaluate import evaluate_dataset
from licenta_ml.dataset_quality.types import GroupResult, Thresholds
from licenta_ml.server.jobs import JobCancelledError


class RecordingContext:
    def __init__(self) -> None:
        self.reports: list[tuple[float, str | None]] = []
        self.cancelled = False

    def report(self, progress: float, stage: str | None = None) -> None:
        self.reports.append((progress, stage))

    def raise_if_cancelled(self) -> None:
        if self.cancelled:
            raise JobCancelledError()

    @property
    def stages(self) -> list[str]:
        result: list[str] = []
        for _, stage in self.reports:
            if stage is not None and (not result or result[-1] != stage):
                result.append(stage)
        return result


def clean_dataset(root: Path) -> SyntheticDataset:
    dataset = SyntheticDataset(root)
    for _ in range(10):
        dataset.add()
    for _ in range(3):
        dataset.add(split="test")
    for split in ("train", "train", "test", "test"):
        dataset.add(label="defect", split=split, mask=square_mask())  # type: ignore[arg-type]
    return dataset


def problem_dataset(root: Path) -> SyntheticDataset:
    """The clean dataset (ids 1-17) plus one picture per quality problem (ids 20-37)."""
    dataset = clean_dataset(root)
    first = textured(1)
    test_ok = textured(11)
    add = dataset.add
    add(blurred(20), image_id=20)
    add(textured(21, brightness=60.0, structure=10.0), image_id=21)
    add(textured(22, brightness=195.0, structure=10.0), image_id=22)
    add(png_bytes(first, level=9), image_id=23)  # same pixels, other encoding
    add(np.clip(test_ok.astype(int) + 1, 0, 255).astype(np.uint8), image_id=24)  # leak
    add(textured(2, brightness=133.0), image_id=25)  # looks like 2, but 6 levels brighter
    add("missing", image_id=26)
    add(jpeg_bytes(textured(27)), image_id=27)
    add(np.zeros((SIDE, SIDE), dtype=np.uint16), image_id=28)
    add(image_id=29, source=(200, 150))
    add(label="defect", mask=np.zeros((SIDE, SIDE), dtype=np.uint8), image_id=30)
    add(label="defect", mask=mask_with(10), image_id=31)
    add(label="defect", mask=mask_with(int(0.7 * SIDE * SIDE)), image_id=32)
    add(label="defect", mask=square_mask(class_index=7), image_id=33)
    add(label="defect", mask=np.zeros((256, 256), dtype=np.uint8), image_id=34)
    add(label="defect", mask="missing", image_id=35)
    add(label="defect", mask=jpeg_bytes(textured(36)), image_id=36)
    add(label="defect", image_id=37)
    return dataset


def _findings(report: dict[str, Any]) -> dict[str, dict[str, Any]]:
    by_code: dict[str, dict[str, Any]] = {}
    for finding in report["findings"]:
        assert finding["code"] not in by_code
        by_code[finding["code"]] = finding
    return by_code


def test_clean_dataset_is_green(tmp_path: Path) -> None:
    dataset = clean_dataset(tmp_path)
    deep = FakeDeep()
    context = RecordingContext()
    report = evaluate_dataset(tmp_path, dataset.model(), context, deep=deep)
    assert report["findings"] == []
    assert report["verdict"] == "green"
    assert report["score"] == 100
    assert report["device"] == "cpu"
    assert report["estimate"] == {"metric": "auroc", "trend": "reached"}
    assert report["summary"]["images"] == 17
    assert report["summary"]["defect_types"] == [{"class_index": 1, "images": 4, "train": 2, "test": 2}]


def test_every_quality_problem_from_real_files(tmp_path: Path) -> None:
    dataset = problem_dataset(tmp_path)
    report = evaluate_dataset(tmp_path, dataset.model(), RecordingContext(), deep=FakeDeep())
    findings = _findings(report)
    expected_ids = {
        "unreadable_image": [26, 27, 28],
        "unreadable_mask": [34, 35, 36],
        "blurry_images": [20],
        "underexposed_images": [21],
        "overexposed_images": [22],
        "low_resolution": [29],
        "inconsistent_resolution": [29],
        "near_duplicates": [23],
        "train_test_leak": [24],
        "empty_mask": [30],
        "tiny_mask": [31],
        "large_mask": [32],
        "unknown_mask_class": [33],
        "unannotated_defect_images": [37],
    }
    assert {code: f["image_ids"] for code, f in findings.items()} == expected_ids
    for code, ids in expected_ids.items():
        assert findings[code]["image_count"] == len(ids)
        assert findings[code]["class_index"] is None
        values = {"count": len(ids)}
        if code == "inconsistent_resolution":
            values["distinct_sizes"] = 2
        assert findings[code]["values"] == values
    assert findings["inconsistent_resolution"]["severity"] == "info"
    assert {findings[c]["severity"] for c in ("unreadable_image", "unreadable_mask")} == {"error"}
    assert report["verdict"] == "red"
    # Quality: 16 of 35 pictures with a problem -> 54.3 -> 54; quantity 100; others 100:
    # (4000 + 25*54 + 1500 + 2000) / 100 = 88.5 -> 89, capped at 49 by the red verdict.
    assert report["summary"]["images"] == 35
    assert report["groups"][0]["score"] == 100
    assert report["groups"][1]["score"] == 54
    assert report["score"] == 49
    severities = [f["severity"] for f in report["findings"]]
    assert severities == sorted(severities, key=["error", "warning", "info"].index)


def test_deep_phase_gets_readable_ids_and_a_progress_slice(tmp_path: Path) -> None:
    dataset = problem_dataset(tmp_path)
    deep = FakeDeep()
    context = RecordingContext()
    evaluate_dataset(tmp_path, dataset.model(thresholds={
        "min_ok_images": 5, "min_images_per_defect_type": 3, "min_test_images": 7, "target_permille": 950,
    }), context, deep=deep)
    call = deep.calls[0]
    assert call["root"] == tmp_path
    assert [entry.id for entry in call["entries"]] == sorted(image["id"] for image in dataset.images)
    assert call["readable"] == {image["id"] for image in dataset.images} - {26, 27, 28}
    assert call["thresholds"] == Thresholds(5, 3, 7, 950)
    assert context.stages == ["reading_images", "checking", "loading_model", "extracting_features", "estimating"]
    progress = [p for p, _ in context.reports]
    assert progress == sorted(progress)
    assert (pytest.approx(0.35 + 0.65 * 0.5), "extracting_features") in context.reports
    assert context.reports[-1][0] == pytest.approx(1.0)


def test_same_dataset_gives_the_same_report(tmp_path: Path) -> None:
    dataset = problem_dataset(tmp_path)
    first = evaluate_dataset(tmp_path, dataset.model(), RecordingContext(), deep=FakeDeep())
    second = evaluate_dataset(tmp_path, dataset.model(), RecordingContext(), deep=FakeDeep())
    del first["duration_seconds"], second["duration_seconds"]
    assert first == second


def test_backbone_unavailable_gives_environment_warning(tmp_path: Path) -> None:
    dataset = clean_dataset(tmp_path)
    deep = FakeDeep(
        diversity=GroupResult.skipped("diversity", "backbone_unavailable"),
        estimate=GroupResult.skipped("estimate", "backbone_unavailable"),
        device=None,
    )
    report = evaluate_dataset(tmp_path, dataset.model(), RecordingContext(), deep=deep)
    assert [f["code"] for f in report["findings"]] == ["ml_environment_incomplete"]
    assert report["verdict"] == "yellow"
    assert report["score"] == 89
    assert report["device"] is None and report["estimate"] is None
    assert [g["reason"] for g in report["groups"]] == [None, None, "backbone_unavailable", "backbone_unavailable"]


def test_cancellation_in_the_deep_phase_propagates(tmp_path: Path) -> None:
    dataset = clean_dataset(tmp_path)
    with pytest.raises(JobCancelledError):
        evaluate_dataset(
            tmp_path, dataset.model(), RecordingContext(), deep=FakeDeep(raise_error=JobCancelledError())
        )


def test_cancellation_before_the_checks(tmp_path: Path) -> None:
    dataset = clean_dataset(tmp_path)
    context = RecordingContext()
    context.cancelled = True
    deep = FakeDeep()
    with pytest.raises(JobCancelledError):
        evaluate_dataset(tmp_path, dataset.model(), context, deep=deep)
    assert deep.calls == []


def test_default_deep_phase_is_imported_lazily(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    deep = FakeDeep(device="cuda")
    module = types.ModuleType("licenta_ml.dataset_quality.deep")
    module.run_deep_checks = deep  # type: ignore[attr-defined]
    monkeypatch.setitem(sys.modules, "licenta_ml.dataset_quality.deep", module)
    import licenta_ml.dataset_quality as package

    monkeypatch.setattr(package, "deep", module, raising=False)
    dataset = clean_dataset(tmp_path)
    report = evaluate_dataset(tmp_path, dataset.model(), RecordingContext())
    assert len(deep.calls) == 1
    assert report["device"] == "cuda"


def test_empty_dataset(tmp_path: Path) -> None:
    dataset = SyntheticDataset(tmp_path)
    report = evaluate_dataset(tmp_path, dataset.model(defect_types=[]), RecordingContext(), deep=FakeDeep())
    codes = [f["code"] for f in report["findings"]]
    assert codes == ["no_defect_types", "too_few_ok_images", "test_set_too_small"]
    assert report["verdict"] == "red"
    assert report["summary"] == {
        "images": 0, "ok": 0, "defect": 0, "train": 0, "test": 0, "annotated": 0, "defect_types": [],
    }
    # Quantity 0 (all ratios 0), quality 100: (0 + 2500 + 1500 + 2000) / 100 = 60 -> capped 49.
    assert report["groups"][0]["score"] == 0
    assert report["score"] == 49
