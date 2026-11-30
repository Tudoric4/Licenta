"""Total score, verdict and the final report (docs/evaluare-dataset.md, "Scorul";
docs/api.md, "Tipul dataset_evaluation", "Rezultat")."""

from __future__ import annotations

from collections.abc import Mapping, Sequence
from typing import Any, Final

from licenta_ml import __version__
from licenta_ml.dataset_quality.quantity import count_defect_types, round_half_up
from licenta_ml.dataset_quality.types import (
    FINDING_GROUP_ORDER,
    GROUP_ORDER,
    MAX_REPORTED_IMAGES,
    SEVERITY_ORDER,
    DefectTypeEntry,
    Finding,
    GroupName,
    GroupResult,
    ImageStats,
    SkipReason,
    Verdict,
)

GROUP_WEIGHTS: Final[Mapping[GroupName, int]] = {
    "quantity": 40,
    "quality": 25,
    "diversity": 15,
    "estimate": 20,
}
RED_SCORE_CAP: Final = 49
YELLOW_SCORE_CAP: Final = 89

ENVIRONMENT_SKIP_REASONS: Final[frozenset[SkipReason]] = frozenset(
    {"torch_unavailable", "backbone_unavailable"}
)
"""A group skipped for one of these did not run because of the installation, not the data."""

ML_ENVIRONMENT_INCOMPLETE: Final = Finding(
    code="ml_environment_incomplete", group="environment", severity="warning"
)


def environment_findings(groups: Sequence[GroupResult]) -> list[Finding]:
    """``ml_environment_incomplete`` once, when any group could not run for lack of PyTorch or
    weights: the verdict must not be green without every check."""
    if any(group.status == "skipped" and group.reason in ENVIRONMENT_SKIP_REASONS for group in groups):
        return [ML_ENVIRONMENT_INCOMPLETE]
    return []


def verdict_of(findings: Sequence[Finding]) -> Verdict:
    severities = {finding.severity for finding in findings}
    if "error" in severities:
        return "red"
    if "warning" in severities:
        return "yellow"
    return "green"


def total_score(groups: Sequence[GroupResult], verdict: Verdict) -> int:
    """Weighted mean of the groups that ran (weights of skipped groups redistributed),
    rounded, then capped by the verdict."""
    weighted = 0.0
    weights = 0
    for group in groups:
        if group.status != "done" or group.score is None:
            continue
        weight = GROUP_WEIGHTS[group.name]
        weighted += weight * group.score
        weights += weight
    score = round_half_up(weighted / weights) if weights else 0
    score = min(100, max(0, score))
    if verdict == "red":
        return min(score, RED_SCORE_CAP)
    if verdict == "yellow":
        return min(score, YELLOW_SCORE_CAP)
    return score


def sort_findings(findings: Sequence[Finding]) -> list[Finding]:
    """Error, warning, info; then group order; then code; then class index (none first)."""
    return sorted(
        findings,
        key=lambda finding: (
            SEVERITY_ORDER.index(finding.severity),
            FINDING_GROUP_ORDER.index(finding.group),
            finding.code,
            -1 if finding.class_index is None else finding.class_index,
        ),
    )


def finding_to_dict(finding: Finding) -> dict[str, Any]:
    values: dict[str, int] = {}
    for name, value in finding.values.items():
        if not isinstance(name, str) or type(value) is not int:
            # The contract allows integers only; anything else is a programming error.
            raise TypeError("finding values must be integers")
        values[name] = value
    image_ids = sorted(set(finding.image_ids))
    return {
        "code": finding.code,
        "group": finding.group,
        "severity": finding.severity,
        "class_index": finding.class_index,
        "values": values,
        "image_ids": image_ids[:MAX_REPORTED_IMAGES],
        "image_count": len(image_ids),
    }


def build_summary(
    stats: Sequence[ImageStats], defect_types: Sequence[DefectTypeEntry]
) -> dict[str, Any]:
    entries = [item.entry for item in stats]
    return {
        "images": len(entries),
        "ok": sum(1 for entry in entries if entry.label == "ok"),
        "defect": sum(1 for entry in entries if entry.label == "defect"),
        "train": sum(1 for entry in entries if entry.split == "train"),
        "test": sum(1 for entry in entries if entry.split == "test"),
        "annotated": sum(
            1 for entry in entries if entry.label == "defect" and entry.mask_path is not None
        ),
        "defect_types": [
            {
                "class_index": counts.class_index,
                "images": counts.images,
                "train": counts.train,
                "test": counts.test,
            }
            for counts in count_defect_types(stats, defect_types)
        ],
    }


def build_report(
    *,
    stats: Sequence[ImageStats],
    defect_types: Sequence[DefectTypeEntry],
    groups: Sequence[GroupResult],
    device: str | None,
    duration_seconds: float,
) -> dict[str, Any]:
    """The job result. ``groups`` holds exactly one result per group name."""
    by_name = {group.name: group for group in groups}
    if set(by_name) != set(GROUP_ORDER) or len(groups) != len(GROUP_ORDER):
        raise ValueError("one result per group is required")
    ordered = [by_name[name] for name in GROUP_ORDER]
    for group in ordered:
        if group.status == "done" and (group.score is None or not 0 <= group.score <= 100):
            raise ValueError("a group that ran needs a score between 0 and 100")
        if group.status == "skipped" and group.reason is None:
            raise ValueError("a skipped group needs a reason")

    findings = [finding for group in ordered for finding in group.findings]
    findings.extend(environment_findings(ordered))
    findings = sort_findings(findings)
    verdict = verdict_of(findings)
    estimate = by_name["estimate"]
    return {
        "engine_version": __version__,
        "score": total_score(ordered, verdict),
        "verdict": verdict,
        "duration_seconds": round(max(0.0, duration_seconds), 3),
        "device": device,
        "summary": build_summary(stats, defect_types),
        "groups": [
            {
                "name": group.name,
                "status": group.status,
                "reason": None if group.status == "done" else group.reason,
                "score": group.score if group.status == "done" else None,
            }
            for group in ordered
        ],
        "findings": [finding_to_dict(finding) for finding in findings],
        "estimate": (
            dict(estimate.estimate)
            if estimate.status == "done" and estimate.estimate is not None
            else None
        ),
    }
