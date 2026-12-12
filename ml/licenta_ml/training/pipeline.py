"""The ``training`` job from parameters to result (docs/antrenare.md, docs/api.md "Tipul training").

Stages, in order, with their share of the job's progress (roughly the share of the time they
take on a laptop GPU):

    reading_images 4%, loading_models 1%, patchcore_folds 6%, segformer_folds 27%,
    unetpp_folds 30%, meta_model 1%, patchcore_final 2%, segformer_final 11%,
    unetpp_final 13%, testing 3%, saving 2%.

Rules kept here (docs/antrenare.md, "Reguli care nu se negociază"):

- The fixed test set is read at the start only to check that the files are readable, and at
  the end by the frozen models. No test image reaches a memory bank, a training or validation
  batch, the meta-model, its standardisation or the threshold.
- Each train image is predicted by models that saw neither it nor its group (out-of-fold).
  Segmentation early stopping uses an inner validation part of that model's own training parts.
- The meta-model is fitted on the out-of-fold features. Its own out-of-fold probabilities
  (the meta-model refitted without fold k predicts fold k, standardisation included) choose
  the threshold and give the validation AUROC; the final meta-model is fitted on all of them.
- The networks each defect class listens to in the fused map (``class_networks``) are chosen
  on the out-of-fold maps of the train images (both fold networks of part k predict part k).
- The final segmentation networks train on the whole train side for the median of the best
  epochs found by early stopping in the folds: no data is held back and no test data decides
  when to stop.
- Models train one at a time; each one leaves the GPU (and the CUDA cache is emptied) before
  the next, and on every exit path.

Determinism: the folds, inner splits, data order, augmentation, weight initialisation and
dropout come from generators seeded by the job seed (``_seed``). The only global state touched
is PyTorch's own generator, seeded and restored around each network's training
(``torch.random.fork_rng``). On the GPU some kernels are not bit-exact from run to run.
"""

from __future__ import annotations

import gc
import logging
import time
from collections.abc import Callable, Iterable, Mapping, Sequence
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Final

import numpy as np
import numpy.typing as npt

from licenta_ml import __version__
from licenta_ml.dataset_quality.types import ProgressSink
from licenta_ml.server.jobs import JobCancelledError, JobFailedError
from licenta_ml.server.paths import InvalidPathError
from licenta_ml.training import folds as folds_module
from licenta_ml.training import metrics
from licenta_ml.training.artifacts import (
    FUSION_CLASS_NETWORKS,
    Bundle,
    FileInfo,
    ModelLoaders,
    OutputWriter,
    SegmentationFusion,
    TrainedModel,
    default_loaders,
    save_model,
)
from licenta_ml.training.data import (
    DEFAULT_CACHE_BYTES,
    PURPOSE_META_FIT,
    PURPOSE_PATCHCORE_FIT,
    PURPOSE_PREDICT,
    PURPOSE_STANDARDIZATION,
    PURPOSE_TEST,
    PURPOSE_THRESHOLD,
    DataAudit,
    DatasetUnreadableError,
    ImageStore,
)
from licenta_ml.training.folds import FoldItem
from licenta_ml.training.meta import SEGMENTATION_NETWORKS, MetaModel, feature_names, segmentation_feature_count
from licenta_ml.training.params import TrainingParams, TrainingRequest
from licenta_ml.training.segtrain import (
    DEFAULT_RECIPE,
    PREDICT_BATCH,
    SEGMENTATION_RECIPES,
    RunData,
    SegmentationRecipe,
    predict_probabilities,
    probability_features,
    train_network,
)

_LOG = logging.getLogger(__name__)

_MEMORY_MARKERS: Final = (
    "not enough memory",  # PyTorch's CPU allocator on Windows (DefaultCPUAllocator)
    "can't allocate memory",  # the same allocator on Linux
    "CUDA out of memory",
    "CUDA error: out of memory",
    "CUDNN_STATUS_ALLOC_FAILED",
    "CUBLAS_STATUS_ALLOC_FAILED",
)
"""Texts of the plain RuntimeErrors PyTorch raises when memory runs out, on the host or on the
card, without using ``torch.cuda.OutOfMemoryError``."""

def is_out_of_memory(torch: Any, error: BaseException) -> bool:
    """Whether ``error`` is a lack of memory on the card or the host (also used by inference).

    ``torch`` may be None (not imported yet): then only the plain-text markers and MemoryError
    are recognised."""
    if isinstance(error, MemoryError):
        return True
    if torch is not None and isinstance(error, torch.cuda.OutOfMemoryError):
        return True
    return isinstance(error, RuntimeError) and any(marker in str(error) for marker in _MEMORY_MARKERS)


STAGES: Final[tuple[tuple[str, float], ...]] = (
    ("reading_images", 0.04),
    ("loading_models", 0.01),
    ("patchcore_folds", 0.06),
    ("segformer_folds", 0.27),
    ("unetpp_folds", 0.30),
    ("meta_model", 0.01),
    ("patchcore_final", 0.02),
    ("segformer_final", 0.11),
    ("unetpp_final", 0.13),
    ("testing", 0.03),
    ("saving", 0.02),
)
STAGE_NAMES: Final = tuple(name for name, _ in STAGES)
_STAGE_BOUNDS: Final = (*(round(sum(w for _, w in STAGES[:i]), 10) for i in range(len(STAGES))), 1.0)

# Streams of the job seed (each random decision has its own generator).
_STREAM_FOLDS: Final = 1
_STREAM_INNER: Final = 2
_STREAM_SEGMENTATION: Final = 3
_STREAM_PATCHCORE: Final = 4


class TrainingInternalError(Exception):
    """An unexpected failure, already logged with its details; the job reports internal_error."""

    def __init__(self) -> None:
        super().__init__("training failed")


@dataclass(frozen=True, slots=True)
class ModelFactories:
    """The three model families, injected so the pipeline can be tested with tiny fakes."""

    load_backbone: Callable[[str], Any]
    """device -> backbone (``close()``); raises a weights error when the file is missing."""
    fit_patchcore: Callable[..., Any]
    """(images, backbone, *, seed, count, progress, check_cancelled) -> PatchCore-like."""
    build_pretrained: Callable[[str, int], Any]
    """(name, channels) -> segmentation network starting from the pretrained weights."""
    loaders: ModelLoaders
    weights_errors: tuple[type[BaseException], ...]
    recipes: Mapping[str, SegmentationRecipe] = field(default_factory=lambda: dict(SEGMENTATION_RECIPES))


def default_factories() -> ModelFactories:
    from licenta_ml.models import backbone, patchcore, segmentation  # noqa: PLC0415 (torch)

    def fit(images: Iterable[Any], backbone_model: Any, **kwargs: Any) -> Any:
        return patchcore.PatchCore.fit(images, backbone_model, **kwargs)

    return ModelFactories(
        load_backbone=lambda device: backbone.load_backbone(device=device),
        fit_patchcore=fit,
        build_pretrained=lambda name, channels: segmentation.build_segmentation_model(name, channels, pretrained=True),
        loaders=default_loaders(),
        weights_errors=(backbone.BackboneUnavailableError, segmentation.PretrainedUnavailableError),
    )


def run_training(
    root: Path,
    params: TrainingParams,
    context: ProgressSink,
    *,
    factories: ModelFactories | Callable[[], ModelFactories] | None = None,
    device: str | None = None,
    audit: DataAudit | None = None,
    cache_bytes: int = DEFAULT_CACHE_BYTES,
) -> dict[str, Any]:
    """Runs the job and returns its result. Raises JobFailedError with a contract code,
    JobCancelledError, or TrainingInternalError. Whatever happens, the models leave the GPU
    and an unfinished output folder is removed before this returns or raises."""
    job = _TrainingJob(root, params.to_request(), context, factories, device, audit, cache_bytes)
    code: str | None = None
    cancelled = False
    result: dict[str, Any] | None = None
    try:
        result = job.run()
    except JobFailedError as failure:
        code = failure.code
    except JobCancelledError:
        cancelled = True
    except DatasetUnreadableError:
        code = "dataset_unreadable"
    except MemoryError:
        code = "out_of_memory"
    except Exception as error:  # noqa: BLE001 (classified, logged, then reported generically)
        code = job.classify(error)
        if code is None:
            _LOG.exception("Training failed")
    except BaseException:
        # KeyboardInterrupt, SystemExit: release what can be released, then let it through.
        job.cleanup(succeeded=False)
        raise
    # Outside the handlers: the exception and the frames holding tensors are gone now.
    job.cleanup(succeeded=result is not None)
    if cancelled:
        raise JobCancelledError()
    if code is not None:
        raise JobFailedError(code)
    if result is None:
        raise TrainingInternalError()
    return result


@dataclass
class _Oof:
    """Out-of-fold predictions of the train side (rows in ascending id order)."""

    ids: tuple[int, ...]
    labels: npt.NDArray[np.int64]
    features: npt.NDArray[np.float64]
    row: dict[int, int] = field(default_factory=dict)

    def __post_init__(self) -> None:
        self.row = {image_id: index for index, image_id in enumerate(self.ids)}

    def put(self, ids: Sequence[int], start: int, values: npt.NDArray[np.float64]) -> None:
        rows = [self.row[i] for i in ids]
        self.features[rows, start : start + values.shape[1]] = values


class _TrainingJob:
    def __init__(
        self,
        root: Path,
        request: TrainingRequest,
        context: ProgressSink,
        factories: ModelFactories | Callable[[], ModelFactories] | None,
        device: str | None,
        audit: DataAudit | None,
        cache_bytes: int,
    ) -> None:
        self.started = time.monotonic()
        self.root = root
        self.request = request
        self.context = context
        self._factories_source = factories
        self.factories: ModelFactories | None = None
        self.requested_device = device
        self.device = "cpu"
        self.audit = audit
        self.active = request.active_classes
        self.channels = len(self.active) + 1
        self.writer = OutputWriter(root, request.output_dir)
        self.store = ImageStore(
            root,
            request.images,
            self.active,
            cache_bytes=cache_bytes,
            audit=audit,
            check_cancelled=context.raise_if_cancelled,
        )
        self.torch: Any = None
        self.backbone: Any = None
        self.patchcore: Any = None
        self.network: Any = None
        self.bundle: Bundle | None = None
        self._stage_index = -1
        # Fold networks kept on the CPU until the last network's fold of the same part predicts
        # next to them (the out-of-fold maps that choose the fusion networks).
        self._fold_states: dict[tuple[str, int], dict[str, Any]] = {}
        both = tuple(SEGMENTATION_NETWORKS)
        self._fusion_candidates: tuple[tuple[str, ...], ...] = (both, *((n,) for n in SEGMENTATION_NETWORKS))
        self._fusion_tallies = {
            candidate: {c: metrics.TypeTally() for c in self.active} for candidate in self._fusion_candidates
        }

    # ---- progress ------------------------------------------------------------------------

    def _begin(self, stage: str) -> None:
        index = STAGE_NAMES.index(stage)
        if index <= self._stage_index:  # pragma: no cover (programming error)
            raise RuntimeError("stages out of order")
        self._stage_index = index
        self.context.raise_if_cancelled()
        self.context.report(self._stage_start(index), stage)

    def _stage_start(self, index: int) -> float:
        return _STAGE_BOUNDS[index]

    def _within(self, fraction: float) -> None:
        start = _STAGE_BOUNDS[self._stage_index]
        end = _STAGE_BOUNDS[self._stage_index + 1]
        fraction = min(1.0, max(0.0, fraction))
        # Exactly the next stage's start at 100%: no rounding step backwards between stages.
        self.context.report(end if fraction >= 1.0 else min(end, start + (end - start) * fraction))

    def _part(self, index: int, count: int) -> Callable[[float], None]:
        """Progress of part ``index`` of ``count`` equal parts of the current stage."""
        return lambda fraction: self._within((index + min(1.0, max(0.0, fraction))) / count)

    # ---- the job -------------------------------------------------------------------------

    def run(self) -> dict[str, Any]:
        request = self.request
        self._check_counts()
        try:
            if self.writer.exists():
                raise JobFailedError("output_unavailable")
        except InvalidPathError:
            raise JobFailedError("output_unavailable") from None

        self._begin("reading_images")
        self.store.read_all(self._within)
        train = [e for e in request.images if e.split == "train"]
        test = [e for e in request.images if e.split == "test"]
        self._check_annotations(train)

        self._begin("loading_models")
        self._load_models()

        items = [FoldItem(e.id, e.group, self._stratum(e.id)) for e in train]
        fold_of = folds_module.assign_folds(items, request.folds, self._generator(_STREAM_FOLDS))
        self._check_folds(train, fold_of)
        oof = _Oof(
            ids=tuple(e.id for e in train),
            labels=np.array([1 if e.label == "defect" else 0 for e in train], dtype=np.int64),
            features=np.full((len(train), len(feature_names(self.active))), np.nan),
        )

        self._begin("patchcore_folds")
        for fold in range(request.folds):
            self._patchcore_fold(fold, fold_of, oof)
        self._close_backbone()

        for net_index, name in enumerate(SEGMENTATION_NETWORKS):
            self._begin(f"{name}_folds")
            for fold in range(request.folds):
                self._segmentation_fold(net_index, name, fold, fold_of, items, oof)
        if not np.isfinite(oof.features).all():  # pragma: no cover (every row is in one fold)
            raise RuntimeError("missing out-of-fold predictions")

        self._begin("meta_model")
        names = feature_names(self.active)
        meta_oof = self._meta_out_of_fold(oof, fold_of, names)
        # One hand-over for everything about the threshold: the rule in use, the balanced rule
        # (always reported) and the trade-off rows all read these out-of-fold probabilities of
        # the training images and nothing else. Both classes are present: _check_counts asked
        # for 2 * folds OK training images and _check_annotations for annotated defect ones,
        # and every training image has an out-of-fold probability.
        self._record(PURPOSE_THRESHOLD, "meta", None, oof.ids)
        balanced = metrics.choose_balanced_threshold(oof.labels, meta_oof)
        rate = request.max_miss_rate_permille
        choice = balanced if rate is None else metrics.choose_threshold(oof.labels, meta_oof, rate)
        _LOG.info(
            "Threshold by the %s rule: %.6f (%d missed, %d false rejects out of fold)",
            request.threshold_rule,
            choice.threshold,
            choice.missed,
            choice.false_rejects,
        )
        self._record(PURPOSE_META_FIT, "meta", None, oof.ids)
        self._record(PURPOSE_STANDARDIZATION, "meta", None, oof.ids)
        meta_model = MetaModel.fit(oof.features, oof.labels, names)
        validation = self._validation_report(oof, meta_oof, choice, balanced)
        fusion_networks = self._choose_fusion_networks()

        self._begin("patchcore_final")
        patchcore_tensors, patchcore_description, memory_patches = self._patchcore_final(train)

        states: dict[str, dict[str, Any]] = {}
        final_epochs: dict[str, int] = {}
        for net_index, name in enumerate(SEGMENTATION_NETWORKS):
            self._begin(f"{name}_final")
            states[name], final_epochs[name] = self._segmentation_final(net_index, name, items)

        factories = self._factories()
        trained = TrainedModel(
            active_classes=self.active,
            patchcore_tensors=patchcore_tensors,
            patchcore_description=patchcore_description,
            segmentation_states=states,
            segmentation_descriptions={n: dict(factories.loaders.describe_segmentation(n)) for n in SEGMENTATION_NETWORKS},
            meta_model=meta_model,
            threshold=choice.threshold,
            fusion_networks=fusion_networks,
        )

        self._begin("testing")
        test_report = self._test(trained, test)

        self._begin("saving")
        try:
            files = save_model(self.writer, trained, self.context.raise_if_cancelled)
        except (OSError, InvalidPathError):
            _LOG.warning("The model files could not be written", exc_info=True)
            raise JobFailedError("output_unavailable") from None
        self._within(1.0)

        result = {
            "engine_version": __version__,
            "duration_seconds": round(time.monotonic() - self.started, 3),
            "device": self.device,
            "seed": request.seed,
            "dataset": self._dataset_report(train, test),
            "models": _models_report(files, memory_patches, final_epochs),
            "validation": validation,
            "test": test_report,
        }
        self.context.raise_if_cancelled()
        _LOG.info(
            "Training done: %d train, %d test images, test accuracy %.4f",
            len(train),
            len(test),
            test_report["accuracy"]["value"],
        )
        return result

    # ---- checks --------------------------------------------------------------------------

    def _check_counts(self) -> None:
        """The minimal conditions that need no file (docs/antrenare.md); the mask condition
        is checked again once the masks are read."""
        request = self.request
        folds = request.folds
        ok_train = [e for e in request.images if e.split == "train" and e.label == "ok"]
        masked_train = [e for e in request.images if e.split == "train" and e.mask_path is not None]
        test_labels = {e.label for e in request.images if e.split == "test"}
        if (
            not self.active
            or len(ok_train) < 2 * folds
            or len({e.group for e in ok_train}) < folds
            or len(masked_train) < folds
            or len({e.group for e in masked_train}) < folds
            or test_labels != {"ok", "defect"}
        ):
            raise JobFailedError("not_enough_data")

    def _check_annotations(self, train: Sequence[Any]) -> None:
        annotated = [e for e in train if self.store.is_annotated(e.id)]
        if len(annotated) < self.request.folds or len({e.group for e in annotated}) < self.request.folds:
            raise JobFailedError("not_enough_data")

    def _check_folds(self, train: Sequence[Any], fold_of: Mapping[int, int]) -> None:
        """Every fold's complement must hold OK and annotated images (rare with groups that
        mix labels; reported as not enough data rather than training on nothing)."""
        for fold in range(self.request.folds):
            rest = [e for e in train if fold_of[e.id] != fold]
            if not any(e.label == "ok" for e in rest) or not any(self.store.is_annotated(e.id) for e in rest):
                raise JobFailedError("not_enough_data")
            if not any(fold_of[e.id] == fold for e in train):  # pragma: no cover (groups >= folds)
                raise JobFailedError("not_enough_data")

    def _stratum(self, image_id: int) -> folds_module.Stratum:
        if self.store.info[image_id].entry.label == "ok":
            return "ok"
        return "annotated" if self.store.is_annotated(image_id) else "defect"

    # ---- models --------------------------------------------------------------------------

    def _factories(self) -> ModelFactories:
        if self.factories is None:
            source = self._factories_source
            if source is None:
                self.factories = default_factories()
            elif isinstance(source, ModelFactories):
                self.factories = source
            else:
                self.factories = source()
        return self.factories

    def _load_models(self) -> None:
        """Imports PyTorch and checks every weights file before hours of work depend on it."""
        from licenta_ml.models.backbone import choose_device, import_torch  # noqa: PLC0415

        try:
            self.torch = import_torch()
        except ImportError:
            raise JobFailedError("torch_unavailable") from None
        self.device = choose_device(self.torch, self.requested_device)
        factories = self._factories()
        self.backbone = factories.load_backbone(self.device)
        self._within(0.5)
        for name in SEGMENTATION_NETWORKS:
            self.context.raise_if_cancelled()
            network = factories.build_pretrained(name, self.channels)
            del network
        self._within(1.0)

    def _close_backbone(self) -> None:
        from licenta_ml.models.backbone import release_cuda_cache  # noqa: PLC0415

        if self.backbone is not None:
            self.backbone.close()
            self.backbone = None
        release_cuda_cache(self.torch)

    def _close_patchcore(self) -> None:
        if self.patchcore is not None:
            self.patchcore.close()
            self.patchcore = None

    def _drop_network(self) -> None:
        from licenta_ml.models.backbone import release_cuda_cache  # noqa: PLC0415

        self.network = None
        if self.device == "cuda":
            gc.collect()  # a reference cycle must not keep the weights on the GPU
        release_cuda_cache(self.torch)

    def _patchcore_fold(self, fold: int, fold_of: Mapping[int, int], oof: _Oof) -> None:
        factories = self._factories()
        fit_ids = [i for i in oof.ids if fold_of[i] != fold and self.store.info[i].entry.label == "ok"]
        held_out = [i for i in oof.ids if fold_of[i] == fold]
        progress = self._part(fold, self.request.folds)
        self.patchcore = factories.fit_patchcore(
            self.store.iter_images(fit_ids, PURPOSE_PATCHCORE_FIT, "patchcore", fold),
            self.backbone,
            seed=self._seed(_STREAM_PATCHCORE, fold),
            count=len(fit_ids),
            progress=lambda f: progress(0.8 * f),
            check_cancelled=self.context.raise_if_cancelled,
        )
        scores = self._patchcore_scores(held_out, PURPOSE_PREDICT, fold, lambda f: progress(0.8 + 0.2 * f))
        oof.put(held_out, 0, scores[:, None])
        self._close_patchcore()

    def _patchcore_scores(
        self, ids: Sequence[int], purpose: str, fold: int | None, progress: Callable[[float], None]
    ) -> npt.NDArray[np.float64]:
        out = np.empty(len(ids), dtype=np.float64)
        for start in range(0, len(ids), PREDICT_BATCH):
            batch_ids = list(ids[start : start + PREDICT_BATCH])
            images = self.store.images(batch_ids, purpose, "patchcore", fold)
            scores, _ = self.patchcore.score(list(images), self.backbone, check_cancelled=self.context.raise_if_cancelled)
            values = np.asarray(scores, dtype=np.float64).reshape(-1)
            if values.shape[0] != len(batch_ids) or not np.isfinite(values).all():
                raise ValueError("unexpected PatchCore scores")
            out[start : start + len(batch_ids)] = values
            progress((start + len(batch_ids)) / len(ids))
        return out

    def _segmentation_fold(
        self,
        net_index: int,
        name: str,
        fold: int,
        fold_of: Mapping[int, int],
        items: Sequence[FoldItem],
        oof: _Oof,
    ) -> None:
        usable = [item for item in items if fold_of[item.id] != fold and item.stratum != "defect"]
        split = folds_module.inner_split(usable, self._generator(_STREAM_INNER, net_index, fold))
        data = RunData(split.train_ids, split.validation_ids, self._ok_ids())
        progress = self._part(fold, self.request.folds)
        run = self._train(net_index, name, data, fold, lambda f: progress(0.9 * f))
        self.network = run.network
        held_out = [i for i in oof.ids if fold_of[i] == fold]
        start = 1 + net_index * segmentation_feature_count(len(self.active))
        last = net_index == len(SEGMENTATION_NETWORKS) - 1
        earlier = self._earlier_fold_networks(net_index, fold) if last else {}
        try:
            for offset in range(0, len(held_out), PREDICT_BATCH):
                batch_ids = held_out[offset : offset + PREDICT_BATCH]
                self.context.raise_if_cancelled()
                images = self.store.images(batch_ids, PURPOSE_PREDICT, name, fold)
                probabilities = predict_probabilities(self.torch, self.network, images, self.device)
                oof.put(batch_ids, start, probability_features(self.torch, probabilities))
                if last:
                    by_network = {n: predict_probabilities(self.torch, net, images, self.device) for n, net in earlier.items()}
                    by_network[name] = probabilities
                    self._tally_fusion(batch_ids, by_network)
                    del by_network
                del probabilities
                progress(0.9 + 0.1 * (offset + len(batch_ids)) / len(held_out))
        finally:
            earlier.clear()
        if not last:
            self._fold_states[(name, fold)] = {
                k: v.detach().to("cpu", copy=True) for k, v in self.network.state_dict().items()
            }
        del run
        self._drop_network()

    def _earlier_fold_networks(self, net_index: int, fold: int) -> dict[str, Any]:
        """The fold-``fold`` networks trained before network ``net_index``, rebuilt for
        prediction (their CPU copies are dropped)."""
        loaders = self._factories().loaders
        networks: dict[str, Any] = {}
        for name in SEGMENTATION_NETWORKS[:net_index]:
            network = loaders.build_segmentation(name, self.channels)
            network.load_state_dict(self._fold_states.pop((name, fold)), strict=True)
            network.eval()
            network.requires_grad_(False)
            networks[name] = network.to(device=self.device)
        return networks

    def _tally_fusion(self, ids: Sequence[int], by_network: Mapping[str, Any]) -> None:
        """Adds the held-out images' maps of every fusion candidate to the out-of-fold IoU
        counts (only counts are kept)."""
        lookup = np.zeros(self.channels, dtype=np.uint8)
        lookup[1:] = self.active
        maps: dict[tuple[str, ...], npt.NDArray[np.uint8]] = {}
        for candidate in self._fusion_candidates:
            fusion = SegmentationFusion(
                self.torch, FUSION_CLASS_NETWORKS, tuple(candidate for _ in self.active)
            )
            for network_name in candidate:
                fusion.add(network_name, by_network[network_name])  # class_networks: read only
            maps[candidate] = lookup[fusion.class_map()]
        for row, image_id in enumerate(ids):
            truth = self.store.fusion_truth(image_id)
            if truth is None:
                continue
            for candidate, class_maps in maps.items():
                metrics.tally_types(
                    self._fusion_tallies[candidate],
                    truth=truth,
                    predicted_map=class_maps[row],
                    is_defect=False,
                    predicted_type=None,
                )

    def _choose_fusion_networks(self) -> dict[int, tuple[str, ...]]:
        counts = {
            candidate: {c: (t.intersection, t.union) for c, t in tallies.items()}
            for candidate, tallies in self._fusion_tallies.items()
        }
        choice = metrics.choose_fusion_networks(counts, SEGMENTATION_NETWORKS)
        for class_index in self.active:
            ious = ", ".join(
                "{}={}".format(
                    "+".join(candidate),
                    "n/a" if counts[candidate][class_index][1] == 0
                    else f"{counts[candidate][class_index][0] / counts[candidate][class_index][1]:.4f}",
                )
                for candidate in self._fusion_candidates
            )
            _LOG.info(
                "Fusion of class %d: out-of-fold IoU %s; listens to %s", class_index, ious, "+".join(choice[class_index])
            )
        return choice

    def _train(
        self,
        net_index: int,
        name: str,
        data: RunData,
        fold: int | None,
        progress: Callable[[float], None],
    ) -> Any:
        factories = self._factories()
        run_index = self.request.folds if fold is None else fold
        return train_network(
            self.torch,
            lambda: factories.build_pretrained(name, self.channels),
            name=name,
            data=data,
            store=self.store,
            fold=fold,
            device=self.device,
            max_epochs=self.request.max_epochs,
            seed=self._seed(_STREAM_SEGMENTATION, net_index, run_index),
            recipe=factories.recipes.get(name, DEFAULT_RECIPE),
            progress=progress,
            check_cancelled=self.context.raise_if_cancelled,
        )

    def _meta_out_of_fold(
        self, oof: _Oof, fold_of: Mapping[int, int], names: Sequence[str]
    ) -> npt.NDArray[np.float64]:
        probabilities = np.full(len(oof.ids), np.nan)
        fold_array = np.array([fold_of[i] for i in oof.ids])
        for fold in range(self.request.folds):
            self.context.raise_if_cancelled()
            fit_rows = np.flatnonzero(fold_array != fold)
            held_rows = np.flatnonzero(fold_array == fold)
            fit_ids = [oof.ids[r] for r in fit_rows]
            self._record(PURPOSE_META_FIT, "meta", fold, fit_ids)
            self._record(PURPOSE_STANDARDIZATION, "meta", fold, fit_ids)
            model = MetaModel.fit(oof.features[fit_rows], oof.labels[fit_rows], names)
            self._record(PURPOSE_PREDICT, "meta", fold, [oof.ids[r] for r in held_rows])
            probabilities[held_rows] = model.probabilities(oof.features[held_rows])
            self._within((fold + 1) / (self.request.folds + 1))
        return probabilities

    def _patchcore_final(self, train: Sequence[Any]) -> tuple[dict[str, Any], dict[str, Any], int]:
        factories = self._factories()
        self.backbone = factories.load_backbone(self.device)
        fit_ids = [e.id for e in train if e.label == "ok"]
        self.patchcore = factories.fit_patchcore(
            self.store.iter_images(fit_ids, PURPOSE_PATCHCORE_FIT, "patchcore", None),
            self.backbone,
            seed=self._seed(_STREAM_PATCHCORE, self.request.folds),
            count=len(fit_ids),
            progress=self._within,
            check_cancelled=self.context.raise_if_cancelled,
        )
        memory_patches = int(self.patchcore.memory_patches)
        tensors, description = self.patchcore.to_tensors()
        tensors = {str(k): v.detach().to("cpu", copy=True).contiguous() for k, v in tensors.items()}
        self._close_patchcore()
        self._close_backbone()
        return tensors, dict(description), memory_patches

    def _segmentation_final(
        self, net_index: int, name: str, items: Sequence[FoldItem]
    ) -> tuple[dict[str, Any], int]:
        """The final network and its epoch: the recipe of a fold model, over all the training
        images. Like a fold model it keeps a part of its own images aside and stops on them: a
        network trained for a fixed number of epochs and kept as it was after the last one can
        end in a state that finds no defect at all (seen on the target laptop), and nothing
        before the test set would notice. It also makes the final networks the same kind of
        model as the ones whose out-of-fold features the meta-model was fitted on."""
        usable = [item for item in items if item.stratum != "defect"]
        split = folds_module.inner_split(usable, self._generator(_STREAM_INNER, net_index, self.request.folds))
        data = RunData(split.train_ids, split.validation_ids, self._ok_ids())
        run = self._train(net_index, name, data, None, self._within)
        self.network = run.network
        state = {k: v.detach().to("cpu", copy=True) for k, v in self.network.state_dict().items()}
        epochs = run.epochs
        del run
        self._drop_network()
        return state, epochs

    def _test(self, trained: TrainedModel, test: Sequence[Any]) -> dict[str, Any]:
        factories = self._factories()
        self.bundle = Bundle.build(
            factories.loaders,
            self.device,
            active_classes=self.active,
            patchcore_tensors=trained.patchcore_tensors,
            patchcore_description=trained.patchcore_description,
            segmentation_states=trained.segmentation_states,
            segmentation_descriptions=trained.segmentation_descriptions,
            meta_model=trained.meta_model,
            threshold=trained.threshold,
            fusion=trained.meta["segmentation_fusion"],
            fusion_networks=trained.fusion_networks,
        )
        report = measure_test(self.bundle, self.store, test, self.active, self.context.raise_if_cancelled, self._within)
        self.bundle.close()
        self.bundle = None
        return report

    # ---- reports -------------------------------------------------------------------------

    def _validation_report(
        self,
        oof: _Oof,
        meta_oof: npt.NDArray[np.float64],
        choice: metrics.ThresholdChoice,
        balanced: metrics.ThresholdChoice,
    ) -> dict[str, Any]:
        """``choice``: the threshold the model uses; ``balanced``: what the balanced rule gives
        on the same probabilities (the same object when that rule is the one in use)."""
        segmentation_width = segmentation_feature_count(len(self.active))
        model_columns = {"patchcore": 0}
        for net_index, name in enumerate(SEGMENTATION_NETWORKS):
            model_columns[name] = 1 + net_index * segmentation_width
        defect = int(oof.labels.sum())
        return {
            "folds": self.request.folds,
            "images": len(oof.ids),
            "ok": len(oof.ids) - defect,
            "defect": defect,
            "auroc": metrics.report_number(metrics.auroc(oof.labels, meta_oof)),
            "model_auroc": {
                name: metrics.report_number(metrics.auroc(oof.labels, oof.features[:, column]))
                for name, column in model_columns.items()
            },
            "threshold_rule": self.request.threshold_rule,
            "max_miss_rate_permille": self.request.max_miss_rate_permille,
            "threshold": choice.threshold,
            "missed": choice.missed,
            "false_rejects": choice.false_rejects,
            "balanced": {
                "threshold": balanced.threshold,
                "missed": balanced.missed,
                "false_rejects": balanced.false_rejects,
            },
            "tradeoff": metrics.threshold_tradeoff(oof.labels, meta_oof, self.request.max_miss_rate_permille),
        }

    def _dataset_report(self, train: Sequence[Any], test: Sequence[Any]) -> dict[str, Any]:
        def contains(entries: Sequence[Any], class_index: int) -> int:
            return sum(1 for e in entries if class_index in self.store.info[e.id].mask_classes)

        return {
            "train_ok": sum(1 for e in train if e.label == "ok"),
            "train_defect": sum(1 for e in train if e.label == "defect"),
            "train_defect_annotated": sum(1 for e in train if e.label == "defect" and e.mask_path is not None),
            "test_ok": sum(1 for e in test if e.label == "ok"),
            "test_defect": sum(1 for e in test if e.label == "defect"),
            "defect_types": [
                {"class_index": c, "train": contains(train, c), "test": contains(test, c)} for c in self.active
            ],
        }

    # ---- helpers -------------------------------------------------------------------------

    def _ok_ids(self) -> frozenset[int]:
        return frozenset(i for i, info in self.store.info.items() if info.entry.label == "ok")

    def _seed(self, *stream: int) -> int:
        state = np.random.SeedSequence((self.request.seed, *stream)).generate_state(1, dtype=np.uint64)
        return int(state[0] >> np.uint64(1))

    def _generator(self, *stream: int) -> np.random.Generator:
        return np.random.default_rng(np.random.SeedSequence((self.request.seed, *stream)))

    def _record(self, purpose: str, run: str, fold: int | None, ids: Sequence[int]) -> None:
        if self.audit is not None:
            self.audit.record(purpose, run, fold, tuple(ids))

    def classify(self, error: BaseException) -> str | None:
        """The contract code of an exception, or None for an unexpected one."""
        if self.factories is not None and isinstance(error, self.factories.weights_errors):
            return "weights_unavailable"
        if is_out_of_memory(self.torch, error):
            return "out_of_memory"
        return None

    def cleanup(self, *, succeeded: bool) -> None:
        """Every model leaves the device; an unfinished output folder is removed."""
        for action in (
            lambda: self.bundle.close() if self.bundle is not None else None,
            self._close_patchcore,
            lambda: self.backbone.close() if self.backbone is not None else None,
        ):
            try:
                action()
            except Exception:  # noqa: BLE001 (cleanup must go on)
                _LOG.warning("Could not release a model", exc_info=True)
        self.bundle = None
        self.backbone = None
        self.network = None
        self.store.release()
        gc.collect()
        if self.torch is not None:
            from licenta_ml.models.backbone import release_cuda_cache  # noqa: PLC0415

            release_cuda_cache(self.torch)
        if not succeeded:
            self.writer.discard()


def measure_test(
    bundle: Bundle,
    store: ImageStore,
    test: Sequence[Any],
    active: Sequence[int],
    check_cancelled: Callable[[], None],
    progress: Callable[[float], None],
) -> dict[str, Any]:
    """The ``test`` object of the training result: ``bundle`` predicts the ``test`` images read
    through ``store`` and the verdicts are measured against the labels and masks.

    Shared by the ``training`` job (its ``testing`` stage) and the ``model_evaluation`` job, so
    the same model on the same images gives the same numbers. ``active``: the class indexes of
    the model, ascending. The caller closes ``bundle``."""
    ids = [e.id for e in test]
    labels = [1 if e.label == "defect" else 0 for e in test]
    probabilities: list[float] = []
    verdicts: list[bool] = []
    model_scores: dict[str, list[float]] = {"patchcore": [], **{n: [] for n in SEGMENTATION_NETWORKS}}
    tallies = {class_index: metrics.TypeTally() for class_index in active}
    for start in range(0, len(ids), PREDICT_BATCH):
        batch_ids = ids[start : start + PREDICT_BATCH]
        images = store.images(batch_ids, PURPOSE_TEST, "bundle", None)
        predictions = bundle.predict(images, check_cancelled)
        del images
        for image_id, prediction in zip(batch_ids, predictions, strict=True):
            probabilities.append(prediction.defect_probability)
            verdicts.append(prediction.is_defect)
            for name in model_scores:
                model_scores[name].append(prediction.scores[name])
            metrics.tally_types(
                tallies,
                truth=store.truth(image_id, "bundle"),
                predicted_map=prediction.class_map,
                is_defect=prediction.is_defect,
                predicted_type=prediction.defect_type,
            )
        progress((start + len(batch_ids)) / len(ids))

    confusion = metrics.Confusion.of(labels, verdicts)
    ok = confusion.false_positives + confusion.true_negatives
    defect = confusion.true_positives + confusion.false_negatives
    correct = confusion.true_positives + confusion.true_negatives
    return {
        "images": len(ids),
        "ok": ok,
        "defect": defect,
        "true_positives": confusion.true_positives,
        "false_negatives": confusion.false_negatives,
        "false_positives": confusion.false_positives,
        "true_negatives": confusion.true_negatives,
        "confidence_level": metrics.CONFIDENCE_LEVEL,
        "accuracy": metrics.clopper_pearson(correct, len(ids)).as_report(),
        "miss_rate": metrics.clopper_pearson(confusion.false_negatives, defect).as_report(),
        "false_reject_rate": metrics.clopper_pearson(confusion.false_positives, ok).as_report(),
        "auroc": metrics.report_number(metrics.auroc(labels, probabilities)),
        "model_auroc": {
            name: metrics.report_number(metrics.auroc(labels, values)) for name, values in model_scores.items()
        },
        "false_negative_ids": metrics.first_ids(
            [i for i, label, defect_verdict in zip(ids, labels, verdicts, strict=True) if label == 1 and not defect_verdict]
        ),
        "false_positive_ids": metrics.first_ids(
            [i for i, label, defect_verdict in zip(ids, labels, verdicts, strict=True) if label == 0 and defect_verdict]
        ),
        "defect_types": [tallies[c].as_report(c) for c in active],
    }


def _models_report(files: Mapping[str, FileInfo], memory_patches: int, epochs: Mapping[str, int]) -> dict[str, Any]:
    def entry(key: str) -> dict[str, Any]:
        info = files[key]
        return {"file": info.file, "sha256": info.sha256, "size": info.size}

    return {
        "patchcore": {**entry("patchcore"), "memory_patches": memory_patches},
        "segformer": {**entry("segformer"), "epochs": epochs["segformer"]},
        "unetpp": {**entry("unetpp"), "epochs": epochs["unetpp"]},
        "meta": entry("meta"),
    }
