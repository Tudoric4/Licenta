"""The four files of a trained model and the predictor built from them (docs/antrenare.md,
"Fișierele unui model").

Writing: each file goes to a temporary name in the (new) output folder, is flushed to disk,
hashed from what is on disk and only then renamed to its final name. ``meta.json`` is written
last, deterministically (sorted keys, UTF-8, no NaN).

Reading (``load_bundle``, used by step 7): each file is read whole into memory, its SHA-256 is
compared with the expected one **before anything parses it**, and only the verified bytes are
parsed: weights only as safetensors, the meta-model only as JSON. Everything read from
meta.json is validated (exact keys, types, lengths, finite numbers) before use.

The same ``Bundle`` predicts the fixed test set at the end of training and every inspection
later, so a reloaded model gives exactly the predictions the training measured.
"""

from __future__ import annotations

import hashlib
import hmac
import json
import logging
import math
import os
import re
import secrets
import stat
from collections.abc import Callable, Mapping, Sequence
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Final

import numpy as np
import numpy.typing as npt

from licenta_ml import __version__
from licenta_ml.dataset_quality.types import WORK_SIZE
from licenta_ml.server.paths import InvalidPathError, resolve_in_root
from licenta_ml.training.meta import SEGMENTATION_NETWORKS, MetaModel, feature_names
from licenta_ml.training.segtrain import (
    IMAGENET_MEAN,
    IMAGENET_STD,
    PREDICT_BATCH,
    predict_probabilities,
    probability_features,
)

_LOG = logging.getLogger(__name__)

FORMAT: Final = "licenta-model"
FORMAT_VERSION: Final = 1
FILE_NAMES: Final[Mapping[str, str]] = {
    "patchcore": "patchcore.safetensors",
    "segformer": "segformer.safetensors",
    "unetpp": "unetpp.safetensors",
    "meta": "meta.json",
}
MAX_FILE_BYTES: Final = 2 * 1024**3
_MODEL_DIR: Final = re.compile(r"projects/[0-9a-f]{32}/models/[0-9a-f]{32}", re.ASCII)
_SHA256: Final = re.compile(r"[0-9a-f]{64}", re.ASCII)
_HASH_CHUNK: Final = 1024 * 1024


class BundleError(Exception):
    """A model folder that cannot be used (missing file, wrong hash, invalid content)."""

    def __init__(self) -> None:
        super().__init__("model unavailable")


@dataclass(frozen=True, slots=True)
class FileInfo:
    file: str
    sha256: str
    size: int


@dataclass(frozen=True, slots=True)
class Prediction:
    defect_probability: float
    is_defect: bool
    """``defect_probability >= threshold``."""
    defect_type: int | None
    """Class index of the type with the largest predicted area in the fused map, only for a
    DEFECT verdict; None for OK, or when no pixel is predicted as a defect."""
    class_map: npt.NDArray[np.uint8]
    """(512, 512) fused segmentation in class indexes (0 background), whatever the verdict."""
    scores: Mapping[str, float]
    """Each model's own image score: PatchCore anomaly score, largest defect probability of
    each segmentation network."""


@dataclass(frozen=True, slots=True)
class ModelLoaders:
    """How a bundle rebuilds its models (the real modules by default; fakes in tests)."""

    load_backbone: Callable[[str], Any]
    patchcore_from_tensors: Callable[[dict[str, Any], dict[str, Any], str], Any]
    build_segmentation: Callable[[str, int], Any]
    """(name, channels) -> untrained network (no pretrained weights needed)."""
    describe_segmentation: Callable[[str], dict[str, Any]]


def default_loaders() -> ModelLoaders:
    from licenta_ml.models import backbone, patchcore, segmentation  # noqa: PLC0415 (torch)

    return ModelLoaders(
        load_backbone=lambda device: backbone.load_backbone(device=device),
        patchcore_from_tensors=lambda tensors, description, device: patchcore.PatchCore.from_tensors(
            tensors, description, device
        ),
        build_segmentation=lambda name, channels: segmentation.build_segmentation_model(
            name, channels, pretrained=False
        ),
        describe_segmentation=segmentation.describe,
    )


# ---- meta.json -------------------------------------------------------------------------------


def build_meta(
    *,
    active_classes: Sequence[int],
    patchcore_description: Mapping[str, Any],
    segmentation_descriptions: Mapping[str, Mapping[str, Any]],
    meta_model: MetaModel,
    threshold: float,
) -> dict[str, Any]:
    channels = len(active_classes) + 1
    meta = {
        "format": FORMAT,
        "format_version": FORMAT_VERSION,
        "engine_version": __version__,
        "image_size": WORK_SIZE,
        "classes": [0, *active_classes],
        "input_normalization": {"mean": list(IMAGENET_MEAN), "std": list(IMAGENET_STD)},
        "patchcore": {"file": FILE_NAMES["patchcore"], "description": dict(patchcore_description)},
        "segmentation_fusion": "mean_probability",
        "meta_model": meta_model.to_json(),
        "threshold": float(threshold),
    }
    for name in SEGMENTATION_NETWORKS:
        meta[name] = {
            "file": FILE_NAMES[name],
            "architecture": dict(segmentation_descriptions[name]),
            "channels": channels,
        }
    return meta


def meta_bytes(meta: Mapping[str, Any]) -> bytes:
    """Deterministic JSON: sorted keys, no spaces, UTF-8, NaN and infinities refused."""
    return json.dumps(meta, sort_keys=True, separators=(",", ":"), ensure_ascii=False, allow_nan=False).encode("utf-8")


def parse_meta(data: bytes) -> dict[str, Any]:
    """Strict reading of meta.json; raises BundleError on anything unexpected."""
    try:
        text = data.decode("utf-8")
        meta = json.loads(text, parse_constant=_refuse_constant, object_pairs_hook=_unique_keys)
        return _validate_meta(meta)
    except BundleError:
        raise
    except (ValueError, TypeError, KeyError, UnicodeDecodeError, RecursionError) as error:
        raise BundleError() from error


def _refuse_constant(_: str) -> Any:
    raise ValueError("non-finite number")


def _unique_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("repeated key")
        result[key] = value
    return result


def _validate_meta(meta: Any) -> dict[str, Any]:
    expected = {
        "format", "format_version", "engine_version", "image_size", "classes",
        "input_normalization", "patchcore", "segmentation_fusion", "meta_model", "threshold",
        *SEGMENTATION_NETWORKS,
    }
    if not isinstance(meta, dict) or set(meta) != expected:
        raise ValueError("unexpected keys")
    if meta["format"] != FORMAT or not _is_int(meta["format_version"]) or meta["format_version"] != FORMAT_VERSION:
        raise ValueError("unknown format")
    if not isinstance(meta["engine_version"], str) or not re.fullmatch(r"\d{1,4}\.\d{1,4}\.\d{1,4}", meta["engine_version"]):
        raise ValueError("invalid engine version")
    if not _is_int(meta["image_size"]) or meta["image_size"] != WORK_SIZE:
        raise ValueError("invalid image size")
    classes = meta["classes"]
    if (
        not isinstance(classes, list)
        or len(classes) < 2
        or not all(_is_int(c) for c in classes)
        or classes[0] != 0
        or any(not 1 <= c <= 255 for c in classes[1:])
        or any(b <= a for a, b in zip(classes[1:], classes[2:], strict=False))
    ):
        raise ValueError("invalid classes")
    normalization = meta["input_normalization"]
    if not isinstance(normalization, dict) or set(normalization) != {"mean", "std"}:
        raise ValueError("invalid normalization")
    for key in ("mean", "std"):
        values = normalization[key]
        if not isinstance(values, list) or len(values) != 3 or not all(_is_finite(v) for v in values):
            raise ValueError("invalid normalization")
    if any(v <= 0 for v in normalization["std"]):
        raise ValueError("invalid normalization")
    patchcore = meta["patchcore"]
    if (
        not isinstance(patchcore, dict)
        or set(patchcore) != {"file", "description"}
        or patchcore["file"] != FILE_NAMES["patchcore"]
        or not isinstance(patchcore["description"], dict)
    ):
        raise ValueError("invalid patchcore section")
    for name in SEGMENTATION_NETWORKS:
        section = meta[name]
        if (
            not isinstance(section, dict)
            or set(section) != {"file", "architecture", "channels"}
            or section["file"] != FILE_NAMES[name]
            or not isinstance(section["architecture"], dict)
            or not _is_int(section["channels"])
            or section["channels"] != len(classes)
        ):
            raise ValueError("invalid segmentation section")
    if meta["segmentation_fusion"] != "mean_probability":
        raise ValueError("unknown fusion")
    model = MetaModel.from_json(meta["meta_model"])
    if model.features != feature_names(classes[1:]):
        raise ValueError("features do not match the classes")
    if not _is_finite(meta["threshold"]) or not 0.0 <= meta["threshold"] <= 1.0:
        raise ValueError("invalid threshold")
    return meta


def _is_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _is_finite(value: Any) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


# ---- writing ---------------------------------------------------------------------------------


@dataclass
class TrainedModel:
    """Everything that goes to disk, on the CPU (also what ``Bundle`` is built from in memory)."""

    active_classes: tuple[int, ...]
    patchcore_tensors: dict[str, Any]
    patchcore_description: dict[str, Any]
    segmentation_states: dict[str, dict[str, Any]]
    segmentation_descriptions: dict[str, dict[str, Any]]
    meta_model: MetaModel
    threshold: float
    meta: dict[str, Any] = field(init=False)

    def __post_init__(self) -> None:
        self.meta = build_meta(
            active_classes=self.active_classes,
            patchcore_description=self.patchcore_description,
            segmentation_descriptions=self.segmentation_descriptions,
            meta_model=self.meta_model,
            threshold=self.threshold,
        )
        # Fails now (not at saving) if a description is not plain JSON.
        meta_bytes(self.meta)


class OutputWriter:
    """Creates the output folder and the four files; ``discard`` removes what it wrote."""

    def __init__(self, root: Path, relative: str) -> None:
        if _MODEL_DIR.fullmatch(relative) is None:
            raise InvalidPathError()
        self._root = root
        self._relative = relative
        self.directory: Path | None = None
        self._written: list[Path] = []
        self._created = False

    def target(self) -> Path:
        return resolve_in_root(self._root, self._relative)

    def exists(self) -> bool:
        return os.path.lexists(self.target())

    def create(self) -> None:
        """Creates the folder; FileExistsError if it exists, OSError if it cannot be made."""
        path = self.target()
        path.parent.mkdir(parents=True, exist_ok=True)
        path.mkdir(exist_ok=False)
        self._created = True
        # Checked again once it exists: a link planted meanwhile must not lead outside the root.
        if resolve_in_root(self._root, self._relative) != path:
            raise InvalidPathError()
        self.directory = path

    def write(self, key: str, data: bytes | Callable[[Path], None]) -> FileInfo:
        """Writes one file under a temporary name, flushes it, hashes it from disk, renames it."""
        if self.directory is None:
            raise RuntimeError("folder not created")
        name = FILE_NAMES[key]
        temporary = self.directory / f".{name}.{secrets.token_hex(8)}.partial"
        final = self.directory / name
        self._written.append(temporary)
        if isinstance(data, bytes):
            with open(temporary, "xb") as file:
                file.write(data)
                file.flush()
                os.fsync(file.fileno())
        else:
            data(temporary)
            with open(temporary, "rb+") as file:
                os.fsync(file.fileno())
        sha256, size = hash_file(temporary)
        if not 1 <= size <= MAX_FILE_BYTES:
            raise OSError("file size out of range")
        self._written.append(final)
        os.rename(temporary, final)  # the folder is new, so the final name cannot exist
        return FileInfo(name, sha256, size)

    def discard(self) -> None:
        """Removes every file written and the folder if this writer created it."""
        for path in reversed(self._written):
            try:
                path.unlink(missing_ok=True)
            except OSError:
                _LOG.warning("Could not remove a file of an unfinished model", exc_info=True)
        self._written.clear()
        if self._created and self.directory is not None:
            try:
                self.directory.rmdir()
            except OSError:
                _LOG.warning("Could not remove the folder of an unfinished model", exc_info=True)
        self._created = False


def hash_file(path: Path) -> tuple[str, int]:
    digest = hashlib.sha256()
    size = 0
    with open(path, "rb") as file:
        while chunk := file.read(_HASH_CHUNK):
            digest.update(chunk)
            size += len(chunk)
    return digest.hexdigest(), size


def save_model(writer: OutputWriter, model: TrainedModel, check_cancelled: Callable[[], None]) -> dict[str, FileInfo]:
    from safetensors.torch import save_file  # noqa: PLC0415 (torch)

    writer.create()
    infos: dict[str, FileInfo] = {}

    def tensors_writer(tensors: Mapping[str, Any]) -> Callable[[Path], None]:
        def write(path: Path) -> None:
            if path.exists():  # pragma: no cover (random name)
                raise FileExistsError()
            save_file({k: v.detach().cpu().contiguous() for k, v in tensors.items()}, str(path))

        return write

    check_cancelled()
    infos["patchcore"] = writer.write("patchcore", tensors_writer(model.patchcore_tensors))
    for name in SEGMENTATION_NETWORKS:
        check_cancelled()
        infos[name] = writer.write(name, tensors_writer(model.segmentation_states[name]))
    check_cancelled()
    infos["meta"] = writer.write("meta", meta_bytes(model.meta))
    return infos


# ---- reading ---------------------------------------------------------------------------------


def load_bundle(
    root: Path,
    model_dir: str,
    expected_sha256s: Mapping[str, str],
    device: str,
    *,
    loaders: ModelLoaders | None = None,
) -> Bundle:
    """Verifies and loads a saved model. ``expected_sha256s``: key (``patchcore``,
    ``segformer``, ``unetpp``, ``meta``) -> lowercase hex SHA-256 kept by the application.
    Raises BundleError for anything wrong with the files."""
    if _MODEL_DIR.fullmatch(model_dir) is None or set(expected_sha256s) != set(FILE_NAMES):
        raise BundleError()
    if not all(isinstance(v, str) and _SHA256.fullmatch(v) for v in expected_sha256s.values()):
        raise BundleError()
    try:
        directory = resolve_in_root(root, model_dir)
    except InvalidPathError as error:
        raise BundleError() from error

    contents = {key: _read_verified(directory, key, expected_sha256s[key]) for key in FILE_NAMES}
    meta = parse_meta(contents.pop("meta"))
    from safetensors.torch import load as load_safetensors  # noqa: PLC0415 (torch)

    tensors: dict[str, dict[str, Any]] = {}
    try:
        for key, data in contents.items():
            tensors[key] = load_safetensors(data)
    except Exception as error:  # noqa: BLE001 (a file with the right hash cannot fail here)
        raise BundleError() from error
    finally:
        contents.clear()
    active = tuple(meta["classes"][1:])
    model_meta = MetaModel.from_json(meta["meta_model"])
    try:
        return Bundle.build(
            loaders if loaders is not None else default_loaders(),
            device,
            active_classes=active,
            patchcore_tensors=tensors["patchcore"],
            patchcore_description=meta["patchcore"]["description"],
            segmentation_states={name: tensors[name] for name in SEGMENTATION_NETWORKS},
            segmentation_descriptions={name: meta[name]["architecture"] for name in SEGMENTATION_NETWORKS},
            meta_model=model_meta,
            threshold=float(meta["threshold"]),
            mean=tuple(float(v) for v in meta["input_normalization"]["mean"]),
            std=tuple(float(v) for v in meta["input_normalization"]["std"]),
        )
    except (ValueError, KeyError, RuntimeError) as error:
        # RuntimeError: load_state_dict with missing, unexpected or mis-shaped tensors.
        raise BundleError() from error


def _read_verified(directory: Path, key: str, expected: str) -> bytes:
    path = directory / FILE_NAMES[key]
    try:
        with open(path, "rb") as file:
            status = os.fstat(file.fileno())
            if not stat.S_ISREG(status.st_mode) or not 1 <= status.st_size <= MAX_FILE_BYTES:
                raise BundleError()
            data = file.read(MAX_FILE_BYTES + 1)
    except OSError as error:
        raise BundleError() from error
    if not 1 <= len(data) <= MAX_FILE_BYTES:
        raise BundleError()
    if not hmac.compare_digest(hashlib.sha256(data).hexdigest(), expected):
        raise BundleError()
    return data


# ---- the predictor -------------------------------------------------------------------------


class Bundle:
    """The three models, the meta-model and the threshold, on one device."""

    def __init__(
        self,
        *,
        torch: Any,
        device: str,
        active_classes: tuple[int, ...],
        backbone: Any,
        patchcore: Any,
        networks: dict[str, Any],
        meta_model: MetaModel,
        threshold: float,
        mean: tuple[float, ...],
        std: tuple[float, ...],
    ) -> None:
        self._torch = torch
        self.device = device
        self.active_classes = active_classes
        self._backbone = backbone
        self._patchcore = patchcore
        self._networks = networks
        self.meta_model = meta_model
        self.threshold = threshold
        self._mean = mean
        self._std = std
        lookup = np.zeros(len(active_classes) + 1, dtype=np.uint8)
        lookup[1:] = active_classes
        self._channel_to_class = lookup

    @staticmethod
    def build(
        loaders: ModelLoaders,
        device: str,
        *,
        active_classes: tuple[int, ...],
        patchcore_tensors: dict[str, Any],
        patchcore_description: dict[str, Any],
        segmentation_states: Mapping[str, Mapping[str, Any]],
        segmentation_descriptions: Mapping[str, Mapping[str, Any]],
        meta_model: MetaModel,
        threshold: float,
        mean: tuple[float, ...] = IMAGENET_MEAN,
        std: tuple[float, ...] = IMAGENET_STD,
    ) -> Bundle:
        from licenta_ml.models.backbone import import_torch, release_cuda_cache  # noqa: PLC0415

        torch = import_torch()
        if meta_model.features != feature_names(active_classes):
            raise ValueError("features do not match the classes")
        channels = len(active_classes) + 1
        backbone = None
        patchcore = None
        networks: dict[str, Any] = {}
        try:
            for name in SEGMENTATION_NETWORKS:
                if _as_json(loaders.describe_segmentation(name)) != _as_json(segmentation_descriptions[name]):
                    # Another architecture than the one the weights were trained for.
                    raise ValueError("architecture differs")
                network = loaders.build_segmentation(name, channels)
                network.load_state_dict(dict(segmentation_states[name]), strict=True)
                network.eval()
                network.requires_grad_(False)
                # Default memory layout: channels_last makes the fp16 batch-norm kernels of this
                # PyTorch/cuDNN build several times slower (measured on the target laptop).
                network = network.to(device=device)
                networks[name] = network
            patchcore = loaders.patchcore_from_tensors(dict(patchcore_tensors), dict(patchcore_description), device)
            backbone = loaders.load_backbone(device)
        except BaseException:
            if patchcore is not None:
                patchcore.close()
            if backbone is not None:
                backbone.close()
            networks.clear()
            release_cuda_cache(torch)
            raise
        return Bundle(
            torch=torch,
            device=device,
            active_classes=active_classes,
            backbone=backbone,
            patchcore=patchcore,
            networks=networks,
            meta_model=meta_model,
            threshold=threshold,
            mean=mean,
            std=std,
        )

    def predict(
        self,
        images: Sequence[npt.NDArray[np.uint8]] | npt.NDArray[np.uint8],
        check_cancelled: Callable[[], None] | None = None,
    ) -> list[Prediction]:
        """One prediction per 512x512 RGB uint8 image, in order."""
        results: list[Prediction] = []
        for start in range(0, len(images), PREDICT_BATCH):
            if check_cancelled is not None:
                check_cancelled()
            batch = np.stack([_checked_image(image) for image in images[start : start + PREDICT_BATCH]])
            results.extend(self._predict_batch(batch, check_cancelled))
        return results

    def _predict_batch(
        self, batch: npt.NDArray[np.uint8], check_cancelled: Callable[[], None] | None
    ) -> list[Prediction]:
        torch = self._torch
        scores, _ = self._patchcore.score(list(batch), self._backbone, check_cancelled=check_cancelled)
        patchcore_scores = np.asarray(scores, dtype=np.float64).reshape(-1)
        if patchcore_scores.shape[0] != batch.shape[0] or not np.isfinite(patchcore_scores).all():
            raise ValueError("unexpected PatchCore scores")
        columns = [patchcore_scores[:, None]]
        fused = None
        model_scores: dict[str, npt.NDArray[np.float64]] = {"patchcore": patchcore_scores}
        with torch.inference_mode():
            for name in SEGMENTATION_NETWORKS:
                probabilities = predict_probabilities(
                    torch, self._networks[name], batch, self.device, self._mean, self._std
                )
                features = probability_features(torch, probabilities)
                columns.append(features)
                model_scores[name] = features[:, 0]
                # The sum has the same most probable class as the mean of the two networks.
                fused = probabilities if fused is None else fused.add_(probabilities)
                del probabilities
            channel_map = fused.max(dim=1).indices.to(torch.uint8).cpu().numpy()
            del fused
        matrix = np.hstack(columns)
        probabilities_meta = self.meta_model.probabilities(matrix)
        predictions: list[Prediction] = []
        channels = len(self.active_classes) + 1
        for row in range(batch.shape[0]):
            probability = float(probabilities_meta[row])
            is_defect = probability >= self.threshold
            class_map = self._channel_to_class[channel_map[row]]
            defect_type = None
            if is_defect:
                counts = np.bincount(channel_map[row].ravel(), minlength=channels)[1:]
                if counts.max() > 0:
                    # Largest predicted area; ties go to the lower class index.
                    defect_type = int(self.active_classes[int(np.argmax(counts))])
            predictions.append(
                Prediction(
                    defect_probability=probability,
                    is_defect=is_defect,
                    defect_type=defect_type,
                    class_map=class_map,
                    scores={name: float(values[row]) for name, values in model_scores.items()},
                )
            )
        return predictions

    def close(self) -> None:
        from licenta_ml.models.backbone import release_cuda_cache  # noqa: PLC0415

        if self._patchcore is not None:
            self._patchcore.close()
            self._patchcore = None
        if self._backbone is not None:
            self._backbone.close()
            self._backbone = None
        self._networks.clear()
        release_cuda_cache(self._torch)


def _as_json(value: Mapping[str, Any]) -> bytes:
    """Canonical JSON (tuples and lists compare equal, as after a save and a load)."""
    return meta_bytes(dict(value))


def _checked_image(image: npt.NDArray[np.uint8]) -> npt.NDArray[np.uint8]:
    array = np.asarray(image)
    if array.dtype != np.uint8 or array.shape != (WORK_SIZE, WORK_SIZE, 3):
        raise ValueError("expected a 512x512 RGB uint8 image")
    return array
