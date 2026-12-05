"""Shared pieces of the ``model_evaluation`` tests: a model trained once with the fake models,
and the parameters of an evaluation of it on the test images of the same dataset."""

from __future__ import annotations

import copy
import shutil
from collections.abc import Iterator
from dataclasses import dataclass
from typing import Any

import pytest

from licenta_ml.training.params import TrainingParams
from licenta_ml.training.pipeline import run_training
from training_synthetic import RecordingContext, TrainingDataset, fake_factories, small_dataset

PROJECT_MODELS = "projects/{project}/models/{key}"


@dataclass
class TrainedModel:
    dataset: TrainingDataset
    train_params: dict[str, Any]
    result: dict[str, Any]
    _copies: int = 0

    @property
    def hashes(self) -> dict[str, str]:
        return {key: entry["sha256"] for key, entry in self.result["models"].items()}

    @property
    def model_dir(self) -> str:
        return str(self.train_params["output_dir"])

    def test_images(self) -> list[dict[str, Any]]:
        return [dict(image) for image in self.dataset.images if image["split"] == "test"]

    def params(self, **overrides: Any) -> dict[str, Any]:
        """The ``model_evaluation`` parameters for the trained model and its test images."""
        body: dict[str, Any] = {
            "model_dir": self.model_dir,
            "sha256": dict(self.hashes),
            "defect_types": copy.deepcopy(self.train_params["defect_types"]),
            "images": self.test_images(),
        }
        body.update(overrides)
        return body

    def copy_model(self) -> str:
        """A copy of the model folder under a new name (to damage it without harming the others)."""
        self._copies += 1
        target = PROJECT_MODELS.format(project=self.dataset.project, key=f"{0xE000 + self._copies:032x}")
        root = self.dataset.root
        shutil.copytree(root.joinpath(*self.model_dir.split("/")), root.joinpath(*target.split("/")))
        return target


@pytest.fixture(scope="module")
def trained(tmp_path_factory: pytest.TempPathFactory) -> Iterator[TrainedModel]:
    dataset = small_dataset(tmp_path_factory.mktemp("evaluation"))
    train_params = dataset.params(max_epochs=2)
    result = run_training(
        dataset.root,
        TrainingParams.model_validate(train_params),
        RecordingContext(),
        factories=fake_factories(),
        device="cpu",
    )
    yield TrainedModel(dataset, train_params, result)
