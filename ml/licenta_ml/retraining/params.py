"""Parameters of the ``model_evaluation`` job (docs/api.md, "Tipul model_evaluation").

The item rules are those of the ``training`` job (``training/params.py``) and the model
folder and hashes are those of ``POST /inference/sessions``; on top of them every image is a
test image and both labels are present. Every rule is checked here, before the job exists, with
fixed messages that never contain a received value.

This module imports neither NumPy nor PyTorch: it is needed at server start-up.
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import Annotated

from pydantic import Field, model_validator

from licenta_ml.dataset_quality.params import MAX_DEFECT_TYPES, MAX_IMAGES
from licenta_ml.server.schemas import RequestModel, Sha256Files
from licenta_ml.training.params import (
    _OUTPUT_DIR,  # noqa: PLC2701 (a model folder has the form of a training output folder)
    TrainingDefectType,
    TrainingDefectTypeParams,
    TrainingImage,
    TrainingImageParams,
    _key,  # noqa: PLC2701
)


class ModelEvaluationParams(RequestModel):
    model_dir: Annotated[str, Field(strict=True, max_length=128)]
    sha256: Sha256Files
    defect_types: Annotated[
        list[TrainingDefectTypeParams], Field(min_length=1, max_length=MAX_DEFECT_TYPES)
    ]
    images: Annotated[list[TrainingImageParams], Field(min_length=1, max_length=MAX_IMAGES)]

    @model_validator(mode="after")
    def _check_consistency(self) -> ModelEvaluationParams:
        if _OUTPUT_DIR.fullmatch(self.model_dir) is None:
            raise ValueError("invalid model folder")
        class_indexes = [defect_type.class_index for defect_type in self.defect_types]
        if len(set(class_indexes)) != len(class_indexes):
            raise ValueError("repeated defect type")
        ids = [image.id for image in self.images]
        if len(set(ids)) != len(ids):
            raise ValueError("repeated image id")
        paths = [image.path for image in self.images]
        if len(set(paths)) != len(paths):
            raise ValueError("repeated image path")
        masks = [image.mask_path for image in self.images if image.mask_path is not None]
        if len(set(masks)) != len(masks):
            raise ValueError("repeated mask path")
        if any(image.split != "test" for image in self.images):
            raise ValueError("only test images are measured")
        if {image.label for image in self.images} != {"ok", "defect"}:
            raise ValueError("both labels are needed")
        keys = {key for image in self.images for key in image.project_keys}
        keys.add(_key(_OUTPUT_DIR, self.model_dir))
        if len(keys) > 1:
            raise ValueError("more than one project")
        return self

    def to_request(self) -> EvaluationRequest:
        """The validated parameters as plain values; types by class index, images by id."""
        return EvaluationRequest(
            model_dir=self.model_dir,
            sha256={
                "patchcore": self.sha256.patchcore,
                "segformer": self.sha256.segformer,
                "unetpp": self.sha256.unetpp,
                "meta": self.sha256.meta,
            },
            defect_types=tuple(
                sorted(
                    (TrainingDefectType(d.class_index, d.active) for d in self.defect_types),
                    key=lambda entry: entry.class_index,
                )
            ),
            images=tuple(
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
            ),
        )


@dataclass(frozen=True, slots=True)
class EvaluationRequest:
    """Validated parameters; defect types sorted by class index, images sorted by id."""

    model_dir: str
    sha256: dict[str, str]
    defect_types: tuple[TrainingDefectType, ...]
    images: tuple[TrainingImage, ...]

    @property
    def active_classes(self) -> tuple[int, ...]:
        return tuple(d.class_index for d in self.defect_types if d.active)
