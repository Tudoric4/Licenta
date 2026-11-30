"""The ``dataset_evaluation`` job from start to report (docs/evaluare-dataset.md).

Phases and their share of the job's progress: reading the files (0-30%), the quantity and
quality checks (30-35%), the checks that need PyTorch (35-100%). The PyTorch part lives in
``deep.py`` and is imported only when a job runs, so the server starts without it.
"""

from __future__ import annotations

import logging
import time
from collections.abc import Callable, Sequence
from pathlib import Path
from typing import TYPE_CHECKING, Any, Final, Protocol

from licenta_ml.dataset_quality.quality import check_quality
from licenta_ml.dataset_quality.quantity import check_quantity
from licenta_ml.dataset_quality.scan import scan_images
from licenta_ml.dataset_quality.scoring import build_report
from licenta_ml.dataset_quality.types import (
    GroupResult,
    ImageEntry,
    ProgressSink,
    ScaledProgress,
    Thresholds,
)

if TYPE_CHECKING:
    from collections.abc import Set as AbstractSet

    from licenta_ml.dataset_quality.params import DatasetEvaluationParams

_LOG = logging.getLogger(__name__)

STAGE_CHECKING: Final = "checking"

SCAN_END: Final = 0.30
CHECKS_END: Final = 0.35


class DeepOutcome(Protocol):
    """What ``deep.run_deep_checks`` returns (``deep.DeepResult``)."""

    @property
    def diversity(self) -> GroupResult: ...

    @property
    def estimate(self) -> GroupResult: ...

    @property
    def device(self) -> str | None: ...


DeepChecks = Callable[
    [Path, Sequence[ImageEntry], "AbstractSet[int]", Thresholds, ProgressSink], DeepOutcome
]


def evaluate_dataset(
    root: Path,
    params: DatasetEvaluationParams,
    context: ProgressSink,
    *,
    deep: DeepChecks | None = None,
) -> dict[str, Any]:
    """Runs every check and returns the job result (docs/api.md). ``deep`` is replaced by tests."""
    started = time.monotonic()
    request = params.to_request()

    stats = scan_images(root, request.images, ScaledProgress(context, 0.0, SCAN_END))

    context.raise_if_cancelled()
    context.report(SCAN_END, STAGE_CHECKING)
    quantity = check_quantity(stats, request.thresholds, request.defect_types)
    quality = check_quality(stats, request.thresholds, request.defect_types, context)
    context.report(CHECKS_END, STAGE_CHECKING)

    if deep is None:
        # Imported here: deep.py may import PyTorch, which must never load at server start-up.
        from licenta_ml.dataset_quality.deep import run_deep_checks

        deep = run_deep_checks
    readable_ids = frozenset(item.entry.id for item in stats if item.readable)
    outcome = deep(
        root,
        request.images,
        readable_ids,
        request.thresholds,
        ScaledProgress(context, CHECKS_END, 1.0),
    )
    context.raise_if_cancelled()

    report = build_report(
        stats=stats,
        defect_types=request.defect_types,
        groups=(quantity, quality, outcome.diversity, outcome.estimate),
        device=outcome.device,
        duration_seconds=time.monotonic() - started,
    )
    _LOG.info(
        "Dataset evaluation: %d images, verdict %s, %d findings",
        len(stats),
        report["verdict"],
        len(report["findings"]),
    )
    return report
