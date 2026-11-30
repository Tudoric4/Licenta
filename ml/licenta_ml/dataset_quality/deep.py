"""The checks that need the backbone: diversity and the estimate (docs/evaluare-dataset.md).

Single entry point for the orchestrator: ``run_deep_checks``. Importing this module does not
import PyTorch; it is imported (and the 275 MB of weights read) only when a group has enough
data to run. The network and the GPU memory are released in every case, cancellation included.

Rule of the project: the fixed test set never enters training. The estimate is the only part
here that "trains" (it builds memory banks), so test images are never read for it, never get
patch features and are never scored by it. Test images are only embedded for the diversity
check ``test_differs_from_train``, which compares them with the train images.
"""

from __future__ import annotations

import logging
from collections.abc import Callable, Sequence
from collections.abc import Set as AbstractSet
from dataclasses import dataclass
from pathlib import Path
from typing import Final

import numpy as np

from licenta_ml.dataset_quality import diversity, estimate
from licenta_ml.dataset_quality.features import (
    BackboneExtractor,
    FeatureExtractor,
    FeatureRequest,
    extract_features,
)
from licenta_ml.dataset_quality.types import (
    GroupResult,
    ImageEntry,
    ProgressSink,
    ScaledProgress,
    SkipReason,
    Thresholds,
)

_LOG = logging.getLogger(__name__)

STAGE_LOADING_MODEL: Final = "loading_model"
STAGE_EXTRACTING: Final = "extracting_features"
STAGE_DIVERSITY: Final = "checking_diversity"
STAGE_ESTIMATING: Final = "estimating"

# Share of this phase's progress given to each stage.
_LOAD_END: Final = 0.05
_EXTRACT_END: Final = 0.75
_DIVERSITY_END: Final = 0.78


@dataclass(frozen=True, slots=True)
class DeepResult:
    diversity: GroupResult
    estimate: GroupResult
    device: str | None
    """"cuda", "cpu", or None when torch was never used."""


def run_deep_checks(
    root: Path,
    entries: Sequence[ImageEntry],
    readable_ids: AbstractSet[int],
    thresholds: Thresholds,
    progress: ProgressSink,
    *,
    extractor_factory: Callable[[], FeatureExtractor] | None = None,
) -> DeepResult:
    """Runs the diversity and estimate groups on the readable images.

    ``extractor_factory`` builds the network (default: the verified WideResNet50-2 on CUDA when
    available); it may raise BackboneUnavailableError or ImportError.
    """
    readable = [e for e in entries if e.id in readable_ids]
    ok_images = sorted((e for e in readable if e.label == "ok"), key=lambda e: e.id)
    ok_train_count = sum(1 for e in ok_images if e.split == "train")
    train_only = [e for e in readable if e.split == "train"]
    selection = estimate.select_images(train_only)

    run_diversity = ok_train_count >= diversity.MIN_OK_TRAIN_IMAGES
    run_estimate = estimate.has_enough_data(selection)
    # Decided before anything heavy: a small dataset never imports torch or reads the weights.
    if not run_diversity and not run_estimate:
        return DeepResult(
            GroupResult.skipped("diversity", "not_enough_data"),
            GroupResult.skipped("estimate", "not_enough_data"),
            None,
        )

    def both_skipped(reason: SkipReason, device: str | None) -> DeepResult:
        return DeepResult(
            GroupResult.skipped("diversity", reason if run_diversity else "not_enough_data"),
            GroupResult.skipped("estimate", reason if run_estimate else "not_enough_data"),
            device,
        )

    progress.report(0.0, STAGE_LOADING_MODEL)
    from licenta_ml.models.backbone import (  # noqa: PLC0415 (no torch import at module level)
        BackboneUnavailableError,
        import_torch,
        release_cuda_cache,
    )

    try:
        torch = import_torch()
    except ImportError:
        _LOG.info("PyTorch is not available; diversity and estimate skipped")
        return both_skipped("torch_unavailable", None)
    progress.raise_if_cancelled()

    factory = extractor_factory if extractor_factory is not None else BackboneExtractor.create
    extractor: FeatureExtractor | None = None
    try:
        try:
            extractor = factory()
        except BackboneUnavailableError:
            return both_skipped("backbone_unavailable", None)
        except ImportError:
            _LOG.info("PyTorch could not be loaded; diversity and estimate skipped")
            return both_skipped("torch_unavailable", None)
        device = extractor.device
        progress.report(_LOAD_END)
        progress.raise_if_cancelled()

        # What to extract: embeddings for every readable OK image (diversity), patch features
        # for the estimate's selection only. A test image never gets patches.
        estimate_ids = set(selection.ok_ids) | set(selection.defect_ids) if run_estimate else set()
        requests: list[FeatureRequest] = []
        for entry in sorted(readable, key=lambda e: e.id):
            wants_patches = entry.id in estimate_ids and entry.split == "train"
            wants_embedding = run_diversity and entry.label == "ok"
            if wants_patches or wants_embedding:
                requests.append(FeatureRequest(entry=entry, patches=wants_patches))

        progress.report(_LOAD_END, STAGE_EXTRACTING)
        features = extract_features(
            root, requests, extractor, ScaledProgress(progress, _LOAD_END, _EXTRACT_END)
        )
        # The network is no longer needed: free its memory before the estimate's banks.
        extractor.close()
        extractor = None

        progress.report(_EXTRACT_END, STAGE_DIVERSITY)
        if run_diversity:
            kept = [e for e in ok_images if e.id in features.embeddings]
            if kept:
                matrix = np.stack([features.embeddings[e.id] for e in kept]).astype(np.float32)
                diversity_result = diversity.check_diversity(
                    [e.id for e in kept], [e.split for e in kept], matrix
                )
                del matrix
            else:
                diversity_result = GroupResult.skipped("diversity", "not_enough_data")
        else:
            diversity_result = GroupResult.skipped("diversity", "not_enough_data")
        features.embeddings.clear()
        progress.raise_if_cancelled()

        progress.report(_DIVERSITY_END, STAGE_ESTIMATING)
        if run_estimate:
            estimate_result = estimate.run_estimate(
                selection,
                features.patches,
                device,
                thresholds.target,
                ok_train_count,
                ScaledProgress(progress, _DIVERSITY_END, 1.0),
            )
        else:
            estimate_result = GroupResult.skipped("estimate", "not_enough_data")
        features.patches.clear()
        progress.report(1.0)
        return DeepResult(diversity_result, estimate_result, device)
    finally:
        if extractor is not None:
            try:
                extractor.close()
            except Exception:  # noqa: BLE001 (never hide the real outcome)
                _LOG.warning("Could not close the feature extractor", exc_info=True)
        release_cuda_cache(torch)
