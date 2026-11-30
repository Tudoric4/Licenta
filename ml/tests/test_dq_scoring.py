"""Score, verdict, caps, ordering and the report shape (dataset_quality/scoring.py)."""

from __future__ import annotations

from typing import Any

import pytest

from dq_synthetic import ACTIVE_1, stats
from licenta_ml import __version__
from licenta_ml.dataset_quality.scoring import (
    build_report,
    environment_findings,
    finding_to_dict,
    sort_findings,
    total_score,
    verdict_of,
)
from licenta_ml.dataset_quality.types import DefectTypeEntry, Finding, GroupResult


def done(name: str, score: int, *findings: Finding, estimate: dict[str, Any] | None = None) -> GroupResult:
    return GroupResult(name=name, status="done", score=score, findings=findings, estimate=estimate)  # type: ignore[arg-type]


def f(code: str, severity: str = "warning", group: str = "quality", **kwargs: Any) -> Finding:
    return Finding(code=code, group=group, severity=severity, **kwargs)  # type: ignore[arg-type]


# ---- verdict -------------------------------------------------------------------------------


def test_verdict_from_severities() -> None:
    assert verdict_of([]) == "green"
    assert verdict_of([f("a", "info")]) == "green"
    assert verdict_of([f("a", "info"), f("b", "warning")]) == "yellow"
    assert verdict_of([f("a", "warning"), f("b", "error"), f("c", "info")]) == "red"


# ---- total score ---------------------------------------------------------------------------


def test_weighted_mean_of_all_groups() -> None:
    groups = [done("quantity", 80), done("quality", 90), done("diversity", 70), done("estimate", 60)]
    # (40*80 + 25*90 + 15*70 + 20*60) / 100 = 77
    assert total_score(groups, "green") == 77


def test_weights_of_skipped_groups_are_redistributed() -> None:
    groups = [
        done("quantity", 80),
        done("quality", 90),
        GroupResult.skipped("diversity", "not_enough_data"),
        done("estimate", 61),
    ]
    # (40*80 + 25*90 + 20*61) / 85 = 6670 / 85 = 78.47 -> 78
    assert total_score(groups, "green") == 78
    only_two = [done("quantity", 50), done("quality", 100)]
    # (40*50 + 25*100) / 65 = 69.23 -> 69
    assert total_score(only_two, "green") == 69


def test_score_rounds_half_up() -> None:
    # (40*0 + 25*2 + 15*0 + 20*0) / 100 = 0.5 -> 1 (round-half-even would give 0).
    groups = [done("quantity", 0), done("quality", 2), done("diversity", 0), done("estimate", 0)]
    assert total_score(groups, "green") == 1
    # 2.5 -> 3: 25*10 / 100.
    groups = [done("quantity", 0), done("quality", 10), done("diversity", 0), done("estimate", 0)]
    assert total_score(groups, "green") == 3


def test_caps_by_verdict() -> None:
    groups = [done("quantity", 100), done("quality", 100)]
    assert total_score(groups, "green") == 100
    assert total_score(groups, "yellow") == 89
    assert total_score(groups, "red") == 49
    low = [done("quantity", 10), done("quality", 10)]
    assert total_score(low, "red") == 10


# ---- environment finding -------------------------------------------------------------------


@pytest.mark.parametrize("reason", ["torch_unavailable", "backbone_unavailable"])
def test_environment_skip_adds_one_warning(reason: str) -> None:
    groups = [
        done("quantity", 100),
        done("quality", 100),
        GroupResult.skipped("diversity", reason),  # type: ignore[arg-type]
        GroupResult.skipped("estimate", reason),  # type: ignore[arg-type]
    ]
    findings = environment_findings(groups)
    assert len(findings) == 1
    assert findings[0].code == "ml_environment_incomplete"
    assert findings[0].group == "environment" and findings[0].severity == "warning"


def test_not_enough_data_is_not_an_environment_problem() -> None:
    groups = [GroupResult.skipped("diversity", "not_enough_data"), done("estimate", 50)]
    assert environment_findings(groups) == []


def _clean_report(diversity: GroupResult, estimate: GroupResult) -> dict[str, Any]:
    data = [stats(1), stats(2, label="defect", split="test", mask={1: 100})]
    return build_report(
        stats=data,
        defect_types=ACTIVE_1,
        groups=(done("quantity", 100), done("quality", 100), diversity, estimate),
        device=None,
        duration_seconds=1.23456,
    )


def test_backbone_unavailable_makes_the_verdict_yellow() -> None:
    report = _clean_report(
        GroupResult.skipped("diversity", "backbone_unavailable"),
        done("estimate", 100, estimate={"metric": "auroc"}),
    )
    assert report["verdict"] == "yellow"
    assert report["score"] == 89
    assert [finding["code"] for finding in report["findings"]] == ["ml_environment_incomplete"]
    assert report["findings"][0] == {
        "code": "ml_environment_incomplete",
        "group": "environment",
        "severity": "warning",
        "class_index": None,
        "values": {},
        "image_ids": [],
        "image_count": 0,
    }


def test_everything_ran_and_clean_is_green() -> None:
    report = _clean_report(done("diversity", 100), done("estimate", 100, estimate={"metric": "auroc"}))
    assert report["verdict"] == "green" and report["score"] == 100 and report["findings"] == []


# ---- ordering ------------------------------------------------------------------------------


def test_findings_order() -> None:
    findings = [
        f("unusual_images", "info", "diversity"),
        f("ml_environment_incomplete", "warning", "environment"),
        f("near_duplicates", "warning", "quality"),
        f("blurry_images", "warning", "quality"),
        f("too_few_defect_images", "error", "quantity", class_index=3),
        f("too_few_defect_images", "error", "quantity", class_index=1),
        f("no_defect_types", "error", "quantity"),
        f("unreadable_image", "error", "quality"),
        f("defect_type_not_in_test", "warning", "quantity", class_index=2),
        f("estimate_below_target", "warning", "estimate"),
        f("inconsistent_resolution", "info", "quality"),
        f("low_diversity", "warning", "diversity"),
    ]
    ordered = [(x.code, x.class_index) for x in sort_findings(findings)]
    assert ordered == [
        ("no_defect_types", None),
        ("too_few_defect_images", 1),
        ("too_few_defect_images", 3),
        ("unreadable_image", None),
        ("defect_type_not_in_test", 2),
        ("blurry_images", None),
        ("near_duplicates", None),
        ("low_diversity", None),
        ("estimate_below_target", None),
        ("ml_environment_incomplete", None),
        ("inconsistent_resolution", None),
        ("unusual_images", None),
    ]


# ---- findings in the report ----------------------------------------------------------------


def test_image_ids_are_sorted_unique_and_capped() -> None:
    finding = f("blurry_images", values={"count": 450}, image_ids=tuple(range(450, 0, -1)) + (5,))
    as_dict = finding_to_dict(finding)
    assert as_dict["image_ids"] == list(range(1, 201))
    assert as_dict["image_count"] == 450


@pytest.mark.parametrize("value", [1.5, True, "3", None])
def test_values_must_be_integers(value: Any) -> None:
    with pytest.raises(TypeError):
        finding_to_dict(f("x", values={"count": value}))


# ---- the report ----------------------------------------------------------------------------


def test_report_shape() -> None:
    estimate = {
        "metric": "auroc",
        "target": 0.9,
        "points": [{"ok_train_images": 4, "value": 0.8, "spread": 0.01}],
        "trend": "improving",
        "ok_train_needed": 40,
    }
    data = [
        stats(1),
        stats(2, split="test"),
        stats(3, label="defect", mask={1: 100, 2: 3}),
        stats(4, label="defect", split="test", mask={2: 50}),
        stats(5, label="defect"),
    ]
    report = build_report(
        stats=data,
        defect_types=(DefectTypeEntry(2, False), DefectTypeEntry(1, True)),
        groups=(
            done("quality", 90, f("blurry_images", values={"count": 1}, image_ids=(3,))),
            done("quantity", 70, f("no_ok_in_test", "error", "quantity")),
            done("estimate", 60, estimate=estimate),
            GroupResult.skipped("diversity", "not_enough_data"),
        ),
        device="cuda",
        duration_seconds=12.34567,
    )
    assert set(report) == {
        "engine_version", "score", "verdict", "duration_seconds", "device",
        "summary", "groups", "findings", "estimate",
    }
    assert report["engine_version"] == __version__
    assert report["verdict"] == "red"
    # (40*70 + 25*90 + 20*60) / 85 = 6250 / 85 = 73.5 -> 74, capped at 49.
    assert report["score"] == 49
    assert report["duration_seconds"] == 12.346
    assert report["device"] == "cuda"
    assert report["summary"] == {
        "images": 5, "ok": 2, "defect": 3, "train": 3, "test": 2, "annotated": 2,
        "defect_types": [
            {"class_index": 1, "images": 1, "train": 1, "test": 0},
            {"class_index": 2, "images": 2, "train": 1, "test": 1},
        ],
    }
    assert report["groups"] == [
        {"name": "quantity", "status": "done", "reason": None, "score": 70},
        {"name": "quality", "status": "done", "reason": None, "score": 90},
        {"name": "diversity", "status": "skipped", "reason": "not_enough_data", "score": None},
        {"name": "estimate", "status": "done", "reason": None, "score": 60},
    ]
    assert [x["code"] for x in report["findings"]] == ["no_ok_in_test", "blurry_images"]
    assert report["estimate"] == estimate


def test_estimate_is_null_when_skipped() -> None:
    report = _clean_report(done("diversity", 100), GroupResult.skipped("estimate", "torch_unavailable"))
    assert report["estimate"] is None
    assert report["groups"][3] == {"name": "estimate", "status": "skipped", "reason": "torch_unavailable", "score": None}


def test_report_requires_each_group_once() -> None:
    with pytest.raises(ValueError):
        build_report(
            stats=[], defect_types=(), groups=(done("quantity", 1), done("quality", 1), done("quality", 1), done("estimate", 1)),
            device=None, duration_seconds=0.0,
        )
    with pytest.raises(ValueError):
        build_report(
            stats=[], defect_types=(),
            groups=(done("quantity", 101), done("quality", 1), done("diversity", 1), done("estimate", 1)),
            device=None, duration_seconds=0.0,
        )
