"""Parameters of the ``training`` job (docs/api.md, "Tipul training").

Every rule of the contract is checked here, before the job exists. Error messages are fixed
strings: they never contain a received value (the server answers a generic 422 anyway). The
path forms and limits are those of the ``dataset_evaluation`` job, reused from its module.

This module imports neither NumPy nor PyTorch: the parameter model is needed at server
start-up, the training itself only when a job runs.
"""

from __future__ import annotations

import re
from dataclasses import dataclass
from typing import Annotated, Final, Literal

from pydantic import Field, model_validator

from licenta_ml.dataset_quality.params import (
    _MASK_PATH,  # noqa: PLC2701 (same path rules as the evaluation, by design)
    _WORK_PATH,  # noqa: PLC2701
    MAX_DEFECT_TYPES,
    MAX_IMAGE_ID,
    MAX_IMAGES,
)
from licenta_ml.server.schemas import RequestModel

MAX_SEED: Final = 2_147_483_647
MAX_MISS_RATE_PERMILLE: Final = 200
MIN_FOLDS: Final = 2
MAX_FOLDS: Final = 10
MAX_EPOCHS: Final = 500

THRESHOLD_RULE_BALANCED: Final = "balanced"
"""The automatic rule: ``max_miss_rate_permille`` is null."""
THRESHOLD_RULE_MAX_MISS_RATE: Final = "max_miss_rate"

_OUTPUT_DIR: Final = re.compile(r"projects/([0-9a-f]{32})/models/[0-9a-f]{32}", re.ASCII)

Label = Literal["ok", "defect"]
Split = Literal["train", "test"]


class TrainingDefectTypeParams(RequestModel):
    class_index: Annotated[int, Field(strict=True, ge=1, le=255)]
    active: Annotated[bool, Field(strict=True)]


class TrainingImageParams(RequestModel):
    id: Annotated[int, Field(strict=True, ge=1, le=MAX_IMAGE_ID)]
    path: Annotated[str, Field(strict=True, max_length=128)]
    label: Label
    split: Split
    mask_path: Annotated[str | None, Field(strict=True, max_length=128)] = None
    group: Annotated[int, Field(strict=True, ge=1, le=MAX_IMAGE_ID)]

    @model_validator(mode="after")
    def _check(self) -> TrainingImageParams:
        # fullmatch: no prefix, no suffix, no trailing newline.
        if _WORK_PATH.fullmatch(self.path) is None:
            raise ValueError("invalid image path")
        if self.mask_path is not None:
            if _MASK_PATH.fullmatch(self.mask_path) is None:
                raise ValueError("invalid mask path")
            if self.label != "defect":
                raise ValueError("mask only allowed for defect images")
        return self

    @property
    def project_keys(self) -> tuple[str, ...]:
        keys = [_key(_WORK_PATH, self.path)]
        if self.mask_path is not None:
            keys.append(_key(_MASK_PATH, self.mask_path))
        return tuple(keys)


class TrainingParams(RequestModel):
    seed: Annotated[int, Field(strict=True, ge=0, le=MAX_SEED)]
    # No default: the key is required, and null (the balanced rule) has to be said explicitly.
    max_miss_rate_permille: Annotated[int, Field(strict=True, ge=0, le=MAX_MISS_RATE_PERMILLE)] | None
    folds: Annotated[int, Field(strict=True, ge=MIN_FOLDS, le=MAX_FOLDS)]
    max_epochs: Annotated[int, Field(strict=True, ge=1, le=MAX_EPOCHS)]
    output_dir: Annotated[str, Field(strict=True, max_length=128)]
    defect_types: Annotated[
        list[TrainingDefectTypeParams], Field(min_length=1, max_length=MAX_DEFECT_TYPES)
    ]
    images: Annotated[list[TrainingImageParams], Field(min_length=1, max_length=MAX_IMAGES)]

    @model_validator(mode="after")
    def _check_consistency(self) -> TrainingParams:
        if _OUTPUT_DIR.fullmatch(self.output_dir) is None:
            raise ValueError("invalid output folder")
        class_indexes = [defect_type.class_index for defect_type in self.defect_types]
        if len(set(class_indexes)) != len(class_indexes):
            raise ValueError("repeated defect type")
        ids = [image.id for image in self.images]
        if len(set(ids)) != len(ids):
            raise ValueError("repeated image id")
        paths = [image.path for image in self.images]
        if len(set(paths)) != len(paths):
            raise ValueError("repeated image path")
        # A mask belongs to one image: a mask shared by a train and a test image would bring the
        # test image's ground truth into the segmentation training.
        masks = [image.mask_path for image in self.images if image.mask_path is not None]
        if len(set(masks)) != len(masks):
            raise ValueError("repeated mask path")
        keys = {key for image in self.images for key in image.project_keys}
        keys.add(_key(_OUTPUT_DIR, self.output_dir))
        if len(keys) > 1:
            raise ValueError("more than one project")
        split_of_group: dict[int, str] = {}
        for image in self.images:
            if split_of_group.setdefault(image.group, image.split) != image.split:
                # The fixed test set must not reach training through a near-identical copy.
                raise ValueError("group in both train and test")
        return self

    def to_request(self) -> TrainingRequest:
        """The validated parameters as plain values; types by class index, images by id."""
        defect_types = tuple(
            sorted(
                (TrainingDefectType(d.class_index, d.active) for d in self.defect_types),
                key=lambda entry: entry.class_index,
            )
        )
        images = tuple(
            sorted(
                (
                    TrainingImage(
                        id=image.id,
                        path=image.path,
                        label=image.label,
                        split=image.split,
                        mask_path=image.mask_path,
                        group=image.group,
                    )
                    for image in self.images
                ),
                key=lambda entry: entry.id,
            )
        )
        return TrainingRequest(
            seed=self.seed,
            max_miss_rate_permille=self.max_miss_rate_permille,
            folds=self.folds,
            max_epochs=self.max_epochs,
            output_dir=self.output_dir,
            defect_types=defect_types,
            images=images,
        )


@dataclass(frozen=True, slots=True)
class TrainingDefectType:
    class_index: int
    active: bool


@dataclass(frozen=True, slots=True)
class TrainingImage:
    id: int
    path: str
    label: Label
    split: Split
    mask_path: str | None
    group: int


@dataclass(frozen=True, slots=True)
class TrainingRequest:
    """Validated parameters; defect types sorted by class index, images sorted by id."""

    seed: int
    max_miss_rate_permille: int | None
    """None: the threshold is chosen by the balanced rule."""
    folds: int
    max_epochs: int
    output_dir: str
    defect_types: tuple[TrainingDefectType, ...]
    images: tuple[TrainingImage, ...]

    @property
    def threshold_rule(self) -> str:
        """The rule's name in the result (``validation.threshold_rule``)."""
        return THRESHOLD_RULE_BALANCED if self.max_miss_rate_permille is None else THRESHOLD_RULE_MAX_MISS_RATE

    @property
    def active_classes(self) -> tuple[int, ...]:
        """Class indexes of the active types, ascending: channel ``c`` is ``active_classes[c-1]``."""
        return tuple(d.class_index for d in self.defect_types if d.active)


def _key(pattern: re.Pattern[str], path: str) -> str:
    match = pattern.fullmatch(path)
    if match is None:  # pragma: no cover (the validators ran first)
        raise ValueError("invalid path")
    return match.group(1)
