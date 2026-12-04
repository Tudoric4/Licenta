"""PatchCore anomaly detector (Roth et al., "Towards Total Recall in Industrial Anomaly Detection").

Trained on OK pictures only (docs/antrenare.md, "Modelele"):

1. **Locally-aware patch features.** The picture (the 512x512 working copy, black padding
   included) is resized to ``input_size`` and passed through the WideResNet50-2 backbone.
   ``layer2`` (stride 8) and ``layer3`` (stride 16) are each smoothed by a 3x3 average (the
   paper's neighbourhood aggregation, zero padded), ``layer3`` is bilinearly upsampled to the
   ``layer2`` grid and both are concatenated: one 1536-d feature per cell of an
   ``input_size/8`` square grid.
2. **Memory bank.** Every OK picture contributes its patch features to a candidate pool. The pool
   is capped (``max_candidate_patches``): once the cap would be exceeded, every picture keeps the
   same number of patches, chosen by a seeded random permutation of its own patches, so the
   pool is a uniform per-picture subsample whatever the dataset size (``_CandidatePool``).
3. **Coreset.** Greedy k-center selection on a seeded Gaussian random projection of the
   candidates (``projection_dim``) picks ``coreset_ratio`` of them, at most
   ``max_memory_patches``. The kept features are the full ones, stored as float16.
4. **Scoring.** For every patch of a picture: the Euclidean distance to its nearest memory
   patch (the anomaly map, at grid resolution). The image score is the largest one, re-weighted
   as in the paper: with ``m_test`` the most anomalous patch, ``m*`` its nearest memory patch and
   ``N_b(m*)`` the ``neighbours`` memory patches nearest to ``m*`` (``m*`` first),
   ``s = (1 - softmax(||m_test - n||, n in N_b(m*))[m*]) * ||m_test - m*||``.

Hard bounds, for any dataset size up to the 20000 images of the training contract: candidate
pool at most ``max_candidate_patches`` (+ one picture) float16 vectors on the CPU (default
200000 x 1536 x 2 B = 586 MiB), projected pool float32 on the device (default 98 MiB), memory
bank at most ``max_memory_patches`` (default 40000: 117 MiB on disk, 234 MiB as float32 on the
device while scoring); distance matrices are computed in slices of at most 256 MiB (CUDA) /
64 MiB (CPU).

Precision: the backbone runs in float16 autocast on CUDA (``Backbone.features``); the patch
features are kept in float16; distances are computed in float32 (the expansion
``|a|^2 + |b|^2 - 2ab`` loses too much in half precision). Same seed, same pictures in the same
order and the same device give the same memory bank; on CUDA the numbers can differ slightly
between runs (docs/antrenare.md, rule 7).

GPU memory is returned to the driver cache on every exit path of ``fit`` (also on cancellation
and errors) and by ``close``. Importing this module does not import PyTorch.
"""

from __future__ import annotations

import logging
import math
import traceback
from collections.abc import Callable, Iterable, Iterator, Mapping, Sequence
from dataclasses import asdict, dataclass, fields
from typing import TYPE_CHECKING, Any, Final

import numpy as np
import numpy.typing as npt

from licenta_ml.models.backbone import import_torch, release_cuda_cache

if TYPE_CHECKING:
    import torch

    from licenta_ml.models.backbone import Backbone

_LOG = logging.getLogger(__name__)

FORMAT: Final = "licenta.patchcore"
FORMAT_VERSION: Final = 1
BANK_KEY: Final = "memory_bank"

HARD_MAX_MEMORY_PATCHES: Final = 80_000
"""No configuration and no file may hold more (80000 x 1536 x 2 B = 234 MiB on disk)."""
HARD_MAX_CANDIDATE_PATCHES: Final = 1_000_000
MAX_FEATURE_DIM: Final = 4096
GRID_STRIDE: Final = 8
"""Stride of ``layer2``: the anomaly map is ``input_size / 8`` on a side."""
MIN_IMAGE_SIDE: Final = 16
MAX_IMAGE_SIDE: Final = 4096

_EXTRACTION_SHARE: Final = 0.7
"""Share of the fit progress given to the feature extraction (the rest is the coreset)."""
_SHRINK_HEADROOM: Final = 1.25
"""When the pool overflows without a known image count, room is left for 25% more pictures."""
_COPY_ROWS: Final = 16_384
_CORESET_CHECK_EVERY: Final = 512
_CHUNK_BYTES: Final = {"cuda": 256 * 1024 * 1024, "cpu": 64 * 1024 * 1024}


def _require_int(value: object, low: int, high: int, name: str) -> None:
    if type(value) is not int or not (low <= value <= high):
        raise ValueError(f"{name} must be an integer in [{low}, {high}]")


@dataclass(frozen=True, slots=True)
class PatchCoreConfig:
    input_size: int = 384
    """Side the working copy is resized to before the backbone (multiple of 16, 64..512)."""
    coreset_ratio: float = 0.1
    """Share of the candidate patches the greedy coreset keeps (paper: 0.01-0.25)."""
    max_memory_patches: int = 40_000
    """Upper bound of the memory bank (file size and scoring time)."""
    max_candidate_patches: int = 200_000
    """Upper bound of the pool the coreset is chosen from (CPU memory during ``fit``)."""
    projection_dim: int = 128
    """Dimension of the random projection the coreset distances are computed in."""
    neighbours: int = 9
    """``b`` of the paper's image-score re-weighting (``m*`` included)."""
    batch_size: int = 8
    """Pictures per backbone forward pass."""

    def __post_init__(self) -> None:
        _require_int(self.input_size, 64, 512, "input_size")
        if self.input_size % 16 != 0:
            raise ValueError("input_size must be a multiple of 16")
        if type(self.coreset_ratio) is not float or not (0.0 < self.coreset_ratio <= 1.0):
            raise ValueError("coreset_ratio must be a float in (0, 1]")
        _require_int(self.max_memory_patches, 1, HARD_MAX_MEMORY_PATCHES, "max_memory_patches")
        _require_int(self.max_candidate_patches, 1_000, HARD_MAX_CANDIDATE_PATCHES, "max_candidate_patches")
        _require_int(self.projection_dim, 8, 1024, "projection_dim")
        _require_int(self.neighbours, 1, 64, "neighbours")
        _require_int(self.batch_size, 1, 64, "batch_size")

    @property
    def grid(self) -> int:
        """Side of the patch grid (and of the anomaly map)."""
        return self.input_size // GRID_STRIDE


DEFAULT_CONFIG: Final = PatchCoreConfig()
"""384 px (a 48x48 grid of 10.7 px cells on the 512x512 working copy). Measured on MVTec AD at
the application's geometry (ml/licenta_ml/tools/validate_patchcore.py, RTX 4060 laptop, seed 0),
image AUROC for 256 / 320 / 384: bottle 1.000 / 1.000 / 1.000, metal_nut 0.998 / 1.000 / 1.000,
zipper 0.984 / 0.990 / 0.999. The fine-texture category gains most, as small defects do; fit
time and peak VRAM barely change (about 20 s and 340 MiB for 220 pictures) and scoring costs
about 1.5x the 256 px time, still well under 0.1 s a picture."""


def _no_check() -> None:
    return None


def _drop_frames(error: BaseException) -> None:
    """Clears the locals of the finished frames an exception carries, so the tensors they hold
    (and their GPU memory) are freed now, not when the caller drops the exception."""
    traceback.clear_frames(error.__traceback__)


class PatchCore:
    """A fitted PatchCore model on one device. Create it with ``fit`` or ``from_tensors``."""

    __slots__ = ("_bank", "_bank_norms", "_config", "_device", "_feature_dim", "_torch")

    def __init__(self, bank: torch.Tensor, config: PatchCoreConfig, device: str, torch_module: Any) -> None:
        """``bank``: float32 [M, D] on ``device``, holding values exactly representable in float16."""
        if bank.ndim != 2 or bank.shape[0] < 1:
            raise ValueError("empty memory bank")
        self._torch = torch_module
        self._config = config
        self._device = device
        self._feature_dim = int(bank.shape[1])
        self._bank: Any = bank
        self._bank_norms: Any = (bank * bank).sum(dim=1)

    # ---- training ------------------------------------------------------------------------

    @classmethod
    def fit(
        cls,
        images: Iterable[npt.NDArray[np.uint8]],
        backbone: Backbone,
        *,
        seed: int,
        config: PatchCoreConfig = DEFAULT_CONFIG,
        count: int | None = None,
        progress: Callable[[float], None] | None = None,
        check_cancelled: Callable[[], None] | None = None,
    ) -> PatchCore:
        """Builds the memory bank from OK pictures (RGB uint8 [H, W, 3], normally 512x512).

        ``images`` is consumed once, a batch at a time. ``count`` (how many will come) drives
        the progress and lets the candidate pool use its whole budget from the first picture;
        the result depends only on ``seed``, ``config``, ``count`` and the pictures in order.
        ``check_cancelled`` is called before every batch and during the coreset; whatever it
        raises propagates after the GPU memory has been released.
        """
        if type(seed) is not int or not (0 <= seed <= 2**63 - 1):
            raise ValueError("seed must be a non-negative integer")
        if count is not None and (type(count) is not int or count < 1):
            raise ValueError("count must be a positive integer")
        check = check_cancelled or _no_check
        reporter = _Progress(progress)
        torch = import_torch()
        device = str(backbone.device)
        pool = _CandidatePool(config.max_candidate_patches, seed, count)
        model: PatchCore | None = None
        try:
            reporter.report(0.0)
            seen = 0
            for batch in _batches(images, config.batch_size):
                check()
                embedded = _embed(torch, backbone, batch, config.input_size)
                host = embedded.half().cpu().numpy()
                del embedded
                for features in host:
                    pool.add(features)
                del host
                seen += len(batch)
                if count is not None:
                    reporter.report(_EXTRACTION_SHARE * min(1.0, seen / count))
            check()
            if seen == 0:
                raise ValueError("no images")
            reporter.report(_EXTRACTION_SHARE)
            candidates = pool.take()
            target = min(config.max_memory_patches, max(1, math.ceil(config.coreset_ratio * candidates.shape[0])))
            chosen = _greedy_coreset(
                torch,
                candidates,
                target,
                config.projection_dim,
                seed,
                device,
                check,
                lambda fraction: reporter.report(_EXTRACTION_SHARE + (1 - _EXTRACTION_SHARE) * fraction),
            )
            bank_host = np.ascontiguousarray(candidates[chosen])
            del candidates
            bank = torch.from_numpy(bank_host).to(device).float()
            del bank_host
            model = cls(bank, config, device, torch)
            del bank
            reporter.report(1.0)
            return model
        except BaseException as error:
            if model is not None:
                model.close()
            _drop_frames(error)
            raise
        finally:
            pool.clear()
            release_cuda_cache(torch)

    # ---- inference -----------------------------------------------------------------------

    @property
    def config(self) -> PatchCoreConfig:
        return self._config

    @property
    def device(self) -> str:
        return self._device

    @property
    def closed(self) -> bool:
        return self._bank is None

    @property
    def memory_patches(self) -> int:
        self._require_open()
        return int(self._bank.shape[0])

    @property
    def feature_dim(self) -> int:
        return self._feature_dim

    def score(
        self,
        images: Sequence[npt.NDArray[np.uint8]],
        backbone: Backbone,
        *,
        check_cancelled: Callable[[], None] | None = None,
    ) -> tuple[npt.NDArray[np.float32], npt.NDArray[np.float32]]:
        """Image scores [n] and anomaly maps [n, grid, grid] (patch distances); higher = more
        anomalous. ``check_cancelled`` is called before every batch."""
        self._require_open()
        if str(backbone.device) != self._device:
            raise ValueError("backbone and model are on different devices")
        check = check_cancelled or _no_check
        torch = self._torch
        grid = self._config.grid
        count = len(images)
        scores = np.empty(count, dtype=np.float32)
        maps = np.empty((count, grid, grid), dtype=np.float32)
        done = 0
        try:
            for batch in _batches(images, self._config.batch_size):
                check()
                embedded = _embed(torch, backbone, batch, self._config.input_size)
                if embedded.shape[1] != grid * grid or embedded.shape[2] != self._feature_dim:
                    raise ValueError("backbone does not match the model")
                batch_scores, batch_maps = self._score_embedded(embedded)
                del embedded
                scores[done : done + len(batch)] = batch_scores
                maps[done : done + len(batch)] = batch_maps.reshape(len(batch), grid, grid)
                done += len(batch)
            check()
        except BaseException as error:
            _drop_frames(error)
            raise
        finally:
            if self._device == "cuda":
                release_cuda_cache(torch)
        return scores, maps

    def _score_embedded(self, embedded: torch.Tensor) -> tuple[npt.NDArray[np.float32], npt.NDArray[np.float32]]:
        """``embedded``: float32 [b, P, D] -> (scores [b], patch distances [b, P])."""
        torch = self._torch
        bank = self._bank
        with torch.inference_mode():
            count, patches, dim = embedded.shape
            queries = embedded.reshape(count * patches, dim)
            distances, nearest = _nearest(torch, queries, bank, self._bank_norms, self._device)
            distances = distances.view(count, patches)
            nearest = nearest.view(count, patches)
            rows = torch.arange(count, device=bank.device)
            worst, worst_index = distances.max(dim=1)
            m_test = embedded[rows, worst_index]  # [b, D]
            star_index = nearest[rows, worst_index]  # [b]
            support_size = min(self._config.neighbours, bank.shape[0])
            if support_size > 1:
                m_star = bank.index_select(0, star_index)
                to_star = _squared_distances(torch, m_star, bank, self._bank_norms)  # [b, M]
                to_star[rows, star_index] = -math.inf  # m* is always the first support patch
                support = to_star.topk(support_size, dim=1, largest=False).indices  # [b, k]
                del to_star, m_star
                support_features = bank.index_select(0, support.flatten()).view(count, support_size, dim)
                support_distances = (support_features - m_test.unsqueeze(1)).square().sum(dim=2).sqrt()
                weight = 1.0 - torch.softmax(support_distances, dim=1)[:, 0]
                image_scores = weight * worst
            else:
                image_scores = worst
            return (
                image_scores.float().cpu().numpy().astype(np.float32, copy=False),
                distances.float().cpu().numpy().astype(np.float32, copy=False),
            )

    # ---- persistence ---------------------------------------------------------------------

    def to_tensors(self) -> tuple[dict[str, torch.Tensor], dict[str, Any]]:
        """The memory bank (float16, CPU, contiguous) and a JSON-serialisable description."""
        self._require_open()
        bank = self._bank.half().cpu().contiguous()
        description: dict[str, Any] = {
            "format": FORMAT,
            "format_version": FORMAT_VERSION,
            "config": asdict(self._config),
            "feature_dim": self._feature_dim,
            "grid": self._config.grid,
            "memory_patches": int(bank.shape[0]),
        }
        return {BANK_KEY: bank}, description

    @classmethod
    def from_tensors(
        cls, tensors: Mapping[str, torch.Tensor], description: Mapping[str, Any], device: str
    ) -> PatchCore:
        """Rebuilds a model from ``to_tensors`` output read back from disk (untrusted).

        Raises ValueError on anything that is not exactly what ``to_tensors`` writes.
        """
        torch = import_torch()
        config, feature_dim, memory_patches = _check_description(description)
        if device not in ("cpu", "cuda"):
            raise ValueError("unknown device")
        if device == "cuda" and not torch.cuda.is_available():
            raise ValueError("device not available")
        if not isinstance(tensors, Mapping) or set(tensors) != {BANK_KEY}:
            raise ValueError("unexpected tensors")
        bank = tensors[BANK_KEY]
        if not isinstance(bank, torch.Tensor) or bank.dtype != torch.float16 or bank.layout != torch.strided:
            raise ValueError("memory bank must be a float16 tensor")
        if bank.is_sparse or bank.requires_grad or tuple(bank.shape) != (memory_patches, feature_dim):
            raise ValueError("memory bank has the wrong shape")
        bank = bank.detach().to(device="cpu").contiguous()
        if not bool(torch.isfinite(bank).all()):
            raise ValueError("memory bank holds non-finite values")
        moved = bank.to(device).float()
        try:
            return cls(moved, config, device, torch)
        except BaseException:
            del moved
            release_cuda_cache(torch)
            raise

    # ---- lifetime ------------------------------------------------------------------------

    def close(self) -> None:
        """Drops the memory bank and returns its GPU memory to the driver cache."""
        if self._bank is None:
            return
        self._bank = None
        self._bank_norms = None
        release_cuda_cache(self._torch)

    def _require_open(self) -> None:
        if self._bank is None:
            raise RuntimeError("model closed")


# ---- description ---------------------------------------------------------------------------


_DESCRIPTION_KEYS: Final = frozenset({"format", "format_version", "config", "feature_dim", "grid", "memory_patches"})
_CONFIG_KEYS: Final = frozenset(f.name for f in fields(PatchCoreConfig))


def _check_description(description: Mapping[str, Any]) -> tuple[PatchCoreConfig, int, int]:
    if not isinstance(description, Mapping) or set(description) != _DESCRIPTION_KEYS:
        raise ValueError("unexpected description")
    if description["format"] != FORMAT:
        raise ValueError("not a PatchCore description")
    version = description["format_version"]
    if type(version) is not int or version != FORMAT_VERSION:
        raise ValueError("unsupported format version")
    raw_config = description["config"]
    if not isinstance(raw_config, Mapping) or set(raw_config) != _CONFIG_KEYS:
        raise ValueError("unexpected configuration")
    try:
        config = PatchCoreConfig(**dict(raw_config))
    except TypeError as error:
        raise ValueError("invalid configuration") from error
    feature_dim = description["feature_dim"]
    _require_int(feature_dim, 1, MAX_FEATURE_DIM, "feature_dim")
    grid = description["grid"]
    if type(grid) is not int or grid != config.grid:
        raise ValueError("grid does not match the configuration")
    memory_patches = description["memory_patches"]
    _require_int(memory_patches, 1, config.max_memory_patches, "memory_patches")
    return config, feature_dim, memory_patches


# ---- feature extraction --------------------------------------------------------------------


def check_image(image: object) -> npt.NDArray[np.uint8]:
    """An RGB uint8 picture [H, W, 3] of a sensible size, or ValueError."""
    if not isinstance(image, np.ndarray) or image.dtype != np.uint8 or image.ndim != 3 or image.shape[2] != 3:
        raise ValueError("images must be RGB uint8 arrays [H, W, 3]")
    height, width = image.shape[:2]
    if not (MIN_IMAGE_SIDE <= height <= MAX_IMAGE_SIDE and MIN_IMAGE_SIDE <= width <= MAX_IMAGE_SIDE):
        raise ValueError("image size out of range")
    return image


def _batches(
    images: Iterable[npt.NDArray[np.uint8]], size: int
) -> Iterator[list[npt.NDArray[np.uint8]]]:
    batch: list[npt.NDArray[np.uint8]] = []
    for image in images:
        batch.append(check_image(image))
        if len(batch) == size:
            yield batch
            batch = []
    if batch:
        yield batch


def _embed(torch: Any, backbone: Backbone, images: Sequence[npt.NDArray[np.uint8]], input_size: int) -> Any:
    """Locally-aware patch features: float32 [n, grid*grid, D] on the backbone's device."""
    functional = torch.nn.functional
    device = str(backbone.device)
    with torch.inference_mode():
        resized = []
        for image in images:
            # np.require copies read-only arrays (PIL's), which torch cannot wrap safely.
            tensor = torch.from_numpy(np.require(image, np.uint8, ("C", "W"))).to(device)
            tensor = tensor.permute(2, 0, 1).unsqueeze(0).float().div_(255.0)
            if tensor.shape[-2:] != (input_size, input_size):
                tensor = functional.interpolate(
                    tensor, size=(input_size, input_size), mode="bilinear", align_corners=False, antialias=True
                ).clamp_(0.0, 1.0)
            resized.append(tensor)
        batch = torch.cat(resized, dim=0)
        del resized
        feature2, feature3 = backbone.features(batch)
        del batch
        local2 = functional.avg_pool2d(feature2, 3, 1, 1)
        local3 = functional.avg_pool2d(feature3, 3, 1, 1)
        del feature2, feature3
        local3 = functional.interpolate(local3, size=local2.shape[-2:], mode="bilinear", align_corners=False)
        stacked = torch.cat((local2, local3), dim=1)  # [n, D, h, w]
        del local2, local3
        return stacked.flatten(2).transpose(1, 2).contiguous().float()


def patch_features(
    images: Sequence[npt.NDArray[np.uint8]], backbone: Backbone, input_size: int
) -> npt.NDArray[np.float32]:
    """The patch features ``fit`` and ``score`` use, on the CPU: float32 [n, grid*grid, D]."""
    torch = import_torch()
    return _embed(torch, backbone, [check_image(i) for i in images], input_size).cpu().numpy()


class _CandidatePool:
    """Patch features of the OK pictures, at most ``cap`` (+ one picture's worth), float16 on the CPU.

    Each picture's patches are put in a seeded random order (stream: picture index) and the pool
    keeps the first ``quota`` of every picture, the same ``quota`` for all. With a known
    ``count`` the quota is ``cap // count`` from the start; otherwise all patches are kept until
    the cap is passed, then the quota drops to what fits ``cap`` with room for 25% more pictures
    and the pictures already kept are cut down to it.
    """

    def __init__(self, cap: int, seed: int, count: int | None) -> None:
        self._cap = cap
        self._seed = seed
        self._quota: int | None = max(1, cap // count) if count is not None else None
        self._chunks: list[npt.NDArray[np.float16]] = []
        self.total = 0

    @property
    def pictures(self) -> int:
        return len(self._chunks)

    def add(self, features: npt.NDArray[np.float16]) -> None:
        patches = features.shape[0]
        keep = patches if self._quota is None else min(patches, self._quota)
        order = np.random.default_rng((self._seed, 2, len(self._chunks))).permutation(patches)[:keep]
        self._chunks.append(np.ascontiguousarray(features[order]))
        self.total += keep
        if self.total > self._cap:
            self._shrink()

    def _shrink(self) -> None:
        quota = max(1, int(self._cap / (len(self._chunks) * _SHRINK_HEADROOM)))
        if self._quota is not None:
            quota = min(quota, self._quota)
        self._quota = quota
        for index, chunk in enumerate(self._chunks):
            if chunk.shape[0] > quota:
                self._chunks[index] = chunk[:quota].copy()
        self.total = sum(chunk.shape[0] for chunk in self._chunks)

    def take(self) -> npt.NDArray[np.float16]:
        """All kept patches as one [N, D] array; the pool is emptied as it is copied."""
        dim = self._chunks[0].shape[1]
        result = np.empty((self.total, dim), dtype=np.float16)
        empty = np.empty((0, dim), dtype=np.float16)
        position = 0
        for index, chunk in enumerate(self._chunks):
            result[position : position + chunk.shape[0]] = chunk
            position += chunk.shape[0]
            self._chunks[index] = empty  # not a view: the chunk's memory is freed now
        self.clear()
        return result

    def clear(self) -> None:
        self._chunks = []
        self.total = 0


# ---- coreset -------------------------------------------------------------------------------


def projection_matrix(dim: int, projection_dim: int, seed: int) -> npt.NDArray[np.float32]:
    """Seeded Gaussian random projection D -> ``projection_dim`` (NumPy's PCG64, any machine)."""
    generator = np.random.default_rng((seed, 1))
    matrix = generator.standard_normal((dim, projection_dim), dtype=np.float32)
    return matrix / np.float32(math.sqrt(projection_dim))


def _greedy_coreset(
    torch: Any,
    candidates: npt.NDArray[np.float16],
    target: int,
    projection_dim: int,
    seed: int,
    device: str,
    check: Callable[[], None],
    report: Callable[[float], None],
) -> npt.NDArray[np.int64]:
    """Indices (sorted) of ``target`` candidates chosen by greedy k-center selection."""
    total, dim = candidates.shape
    if target >= total:
        report(1.0)
        return np.arange(total, dtype=np.int64)
    with torch.inference_mode():
        projection = torch.from_numpy(projection_matrix(dim, projection_dim, seed)).to(device)
        projected = torch.empty((total, projection_dim), dtype=torch.float32, device=device)
        for start in range(0, total, _COPY_ROWS):
            rows = torch.from_numpy(candidates[start : start + _COPY_ROWS]).to(device).float()
            projected[start : start + rows.shape[0]] = rows @ projection
            del rows
        del projection
        norms = (projected * projected).sum(dim=1)
        start_index = int(np.random.default_rng((seed, 3)).integers(total))
        selected = torch.empty(target, dtype=torch.int64, device=device)
        selected[0] = start_index
        current = torch.tensor([start_index], dtype=torch.int64, device=device)
        nearest = torch.full((total,), math.inf, dtype=torch.float32, device=device)
        for step in range(1, target):
            if step % _CORESET_CHECK_EVERY == 0:
                check()
                report(step / target)
            point = projected.index_select(0, current)  # [1, p]
            distance = (projected @ point.T).squeeze(1).mul_(-2.0).add_(norms).add_(norms.index_select(0, current))
            torch.minimum(nearest, distance, out=nearest)
            # Rounding in the expansion can leave a chosen point slightly above 0: never pick it again.
            nearest.index_fill_(0, current, 0.0)
            current = nearest.argmax().view(1)
            selected[step : step + 1] = current
        check()
        chosen = selected.cpu().numpy()
        del projected, norms, selected, current, nearest
    report(1.0)
    return np.unique(chosen)  # sorted; a repeat (all remaining at distance 0) counts once


# ---- distances -----------------------------------------------------------------------------


def _squared_distances(torch: Any, queries: Any, bank: Any, bank_norms: Any) -> Any:
    """[q, M] squared Euclidean distances (float32, clamped at 0)."""
    squared = (queries * queries).sum(dim=1, keepdim=True) + bank_norms.unsqueeze(0)
    return squared.addmm_(queries, bank.T, alpha=-2.0).clamp_(min=0.0)


def _nearest(torch: Any, queries: Any, bank: Any, bank_norms: Any, device: str) -> tuple[Any, Any]:
    """Distance to and index of the nearest memory patch for every query, in bounded slices.

    The nearest patch is found with the fast expansion; its distance is then recomputed
    directly, so small distances (normal patches) are not lost to cancellation.
    """
    budget = _CHUNK_BYTES.get(device, _CHUNK_BYTES["cpu"])
    rows_per_chunk = max(1, budget // (max(bank.shape[0], bank.shape[1]) * 4))
    distances = torch.empty(queries.shape[0], dtype=torch.float32, device=queries.device)
    indices = torch.empty(queries.shape[0], dtype=torch.int64, device=queries.device)
    for start in range(0, queries.shape[0], rows_per_chunk):
        chunk = queries[start : start + rows_per_chunk]
        squared = _squared_distances(torch, chunk, bank, bank_norms)
        positions = squared.argmin(dim=1)
        del squared
        exact = (chunk - bank.index_select(0, positions)).square_().sum(dim=1).sqrt_()
        distances[start : start + exact.shape[0]] = exact
        indices[start : start + exact.shape[0]] = positions
        del exact, positions
    return distances, indices


class _Progress:
    """Forwards monotonically non-decreasing values in [0, 1]."""

    def __init__(self, sink: Callable[[float], None] | None) -> None:
        self._sink = sink
        self._last = -1.0

    def report(self, value: float) -> None:
        if self._sink is None:
            return
        value = min(1.0, max(0.0, value))
        if value > self._last:
            self._last = value
            self._sink(value)
