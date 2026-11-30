"""Parameters of the ``dataset_evaluation`` job (docs/api.md, "Tipul dataset_evaluation").

Every rule of the contract is checked here, before the job exists. Error messages are fixed
strings: they never contain a received value (the server answers a generic 422 anyway).

This module does not import NumPy: the parameter model is needed at server start-up, the
evaluation itself only when a job runs.
"""

from __future__ import annotations

import re
from dataclasses import dataclass
from typing import TYPE_CHECKING, Annotated, Final, Literal

from pydantic import Field, field_validator, model_validator

from licenta_ml.server.schemas import RequestModel

if TYPE_CHECKING:
    from licenta_ml.dataset_quality.types import DefectTypeEntry, ImageEntry, Thresholds

MAX_IMAGES: Final = 20000
MAX_DEFECT_TYPES: Final = 32
MAX_IMAGE_ID: Final = 2**63 - 1
MAX_SOURCE_SIDE: Final = 12000
_WORK_SIDE: Final = 512  # same as types.WORK_SIZE; repeated to keep NumPy out of start-up

_WORK_PATH: Final = re.compile(r"projects/([0-9a-f]{32})/work/[0-9a-f]{32}\.png", re.ASCII)
_MASK_PATH: Final = re.compile(r"projects/([0-9a-f]{32})/masks/[0-9a-f]{32}\.png", re.ASCII)

# JSON integers only: no booleans, no floats, no numeric strings.
_StrictInt = Annotated[int, Field(strict=True)]


class ThresholdsParams(RequestModel):
    min_ok_images: Annotated[int, Field(strict=True, ge=1, le=100000)]
    min_images_per_defect_type: Annotated[int, Field(strict=True, ge=1, le=100000)]
    min_test_images: Annotated[int, Field(strict=True, ge=1, le=100000)]
    target_permille: Annotated[int, Field(strict=True, ge=900, le=999)]


class DefectTypeParams(RequestModel):
    class_index: Annotated[int, Field(strict=True, ge=1, le=255)]
    active: Annotated[bool, Field(strict=True)]


class ImageParams(RequestModel):
    id: Annotated[int, Field(strict=True, ge=1, le=MAX_IMAGE_ID)]
    path: Annotated[str, Field(strict=True, max_length=128)]
    label: Literal["ok", "defect"]
    split: Literal["train", "test"]
    mask_path: Annotated[str | None, Field(strict=True, max_length=128)] = None
    source_width: Annotated[int, Field(strict=True, ge=1, le=MAX_SOURCE_SIDE)]
    source_height: Annotated[int, Field(strict=True, ge=1, le=MAX_SOURCE_SIDE)]
    content: tuple[_StrictInt, _StrictInt, _StrictInt, _StrictInt]
    group: Annotated[int, Field(strict=True, ge=1, le=MAX_IMAGE_ID)]

    @field_validator("path")
    @classmethod
    def _check_path(cls, value: str) -> str:
        if _WORK_PATH.fullmatch(value) is None:
            raise ValueError("invalid image path")
        return value

    @field_validator("mask_path")
    @classmethod
    def _check_mask_path(cls, value: str | None) -> str | None:
        if value is not None and _MASK_PATH.fullmatch(value) is None:
            raise ValueError("invalid mask path")
        return value

    @field_validator("content")
    @classmethod
    def _check_content(
        cls, value: tuple[int, int, int, int]
    ) -> tuple[int, int, int, int]:
        x, y, width, height = value
        if x < 0 or y < 0 or width < 1 or height < 1:
            raise ValueError("invalid content rectangle")
        if x + width > _WORK_SIDE or y + height > _WORK_SIDE:
            raise ValueError("invalid content rectangle")
        return value

    @model_validator(mode="after")
    def _mask_only_for_defects(self) -> ImageParams:
        if self.mask_path is not None and self.label != "defect":
            raise ValueError("mask only allowed for defect images")
        return self

    @property
    def project_keys(self) -> tuple[str, ...]:
        keys = [_project_key(_WORK_PATH, self.path)]
        if self.mask_path is not None:
            keys.append(_project_key(_MASK_PATH, self.mask_path))
        return tuple(keys)


class DatasetEvaluationParams(RequestModel):
    thresholds: ThresholdsParams
    defect_types: Annotated[list[DefectTypeParams], Field(max_length=MAX_DEFECT_TYPES)]
    images: Annotated[list[ImageParams], Field(max_length=MAX_IMAGES)]

    @model_validator(mode="after")
    def _check_consistency(self) -> DatasetEvaluationParams:
        class_indexes = [defect_type.class_index for defect_type in self.defect_types]
        if len(set(class_indexes)) != len(class_indexes):
            raise ValueError("repeated defect type")
        ids = [image.id for image in self.images]
        if len(set(ids)) != len(ids):
            raise ValueError("repeated image id")
        keys = {key for image in self.images for key in image.project_keys}
        if len(keys) > 1:
            raise ValueError("images of more than one project")
        return self

    def to_request(self) -> EvaluationRequest:
        """The validated parameters as the plain types used by the checks."""
        from licenta_ml.dataset_quality.types import DefectTypeEntry, ImageEntry, Thresholds

        thresholds = Thresholds(
            min_ok_images=self.thresholds.min_ok_images,
            min_images_per_defect_type=self.thresholds.min_images_per_defect_type,
            min_test_images=self.thresholds.min_test_images,
            target_permille=self.thresholds.target_permille,
        )
        defect_types = tuple(
            sorted(
                (DefectTypeEntry(class_index=d.class_index, active=d.active) for d in self.defect_types),
                key=lambda entry: entry.class_index,
            )
        )
        images = tuple(
            sorted(
                (
                    ImageEntry(
                        id=image.id,
                        path=image.path,
                        label=image.label,
                        split=image.split,
                        mask_path=image.mask_path,
                        source_width=image.source_width,
                        source_height=image.source_height,
                        content=(
                            image.content[0],
                            image.content[1],
                            image.content[2],
                            image.content[3],
                        ),
                        group=image.group,
                    )
                    for image in self.images
                ),
                key=lambda entry: entry.id,
            )
        )
        return EvaluationRequest(thresholds=thresholds, defect_types=defect_types, images=images)


@dataclass(frozen=True, slots=True)
class EvaluationRequest:
    """Validated parameters; defect types sorted by class index, images sorted by id."""

    thresholds: Thresholds
    defect_types: tuple[DefectTypeEntry, ...]
    images: tuple[ImageEntry, ...]


def _project_key(pattern: re.Pattern[str], path: str) -> str:
    match = pattern.fullmatch(path)
    if match is None:  # pragma: no cover (the field validators ran first)
        raise ValueError("invalid path")
    return match.group(1)
