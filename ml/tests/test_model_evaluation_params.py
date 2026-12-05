"""Every rule of the ``model_evaluation`` parameters (licenta_ml/retraining/params.py)."""

from __future__ import annotations

import copy
from collections.abc import Callable
from typing import Any

import pytest
from pydantic import ValidationError

from licenta_ml.retraining.params import ModelEvaluationParams
from test_model_evaluation_support import TrainedModel, trained  # noqa: F401 (fixture)

OTHER_PROJECT = "1" * 32


def _valid(trained: TrainedModel) -> dict[str, Any]:
    return trained.params()


def test_valid_parameters_become_a_sorted_request(trained: TrainedModel) -> None:
    params = _valid(trained)
    params["images"].reverse()
    request = ModelEvaluationParams.model_validate(params).to_request()
    assert [image.id for image in request.images] == sorted(image["id"] for image in params["images"])
    assert request.active_classes == (1, 2)
    assert request.model_dir == params["model_dir"] and request.sha256 == params["sha256"]
    assert all(image.split == "test" for image in request.images)


def _set(path: tuple[Any, ...], value: Any) -> Callable[[dict[str, Any]], None]:
    def apply(params: dict[str, Any]) -> None:
        target: Any = params
        for key in path[:-1]:
            target = target[key]
        target[path[-1]] = value

    return apply


def _only_labels(label: str) -> Callable[[dict[str, Any]], None]:
    def apply(params: dict[str, Any]) -> None:
        params["images"] = [dict(i, label=label, mask_path=None) for i in params["images"]]

    return apply


def _other_project_image(params: dict[str, Any]) -> None:
    image = params["images"][0]
    image["path"] = image["path"].replace(params["model_dir"].split("/")[1], OTHER_PROJECT)
    image["mask_path"] = None if image["label"] == "ok" else image["mask_path"].replace(
        params["model_dir"].split("/")[1], OTHER_PROJECT
    )


def _other_project_model(params: dict[str, Any]) -> None:
    params["model_dir"] = f"projects/{OTHER_PROJECT}/models/{'a' * 32}"


def _unknown_field(params: dict[str, Any]) -> None:
    params["extra"] = 1


def _unknown_image_field(params: dict[str, Any]) -> None:
    params["images"][0]["extra"] = 1


def _missing(key: str) -> Callable[[dict[str, Any]], None]:
    return lambda params: params.pop(key)


def _duplicate_mask(params: dict[str, Any]) -> None:
    masked = [i for i in params["images"] if i["mask_path"] is not None]
    masked[1]["mask_path"] = masked[0]["mask_path"]


def _mask_on_ok(params: dict[str, Any]) -> None:
    ok = next(i for i in params["images"] if i["label"] == "ok")
    ok["mask_path"] = next(i["mask_path"] for i in params["images"] if i["mask_path"] is not None)


CASES: list[tuple[str, Callable[[dict[str, Any]], None]]] = [
    ("train image", _set(("images", 0, "split"), "train")),
    ("unknown split", _set(("images", 0, "split"), "validation")),
    ("only ok", _only_labels("ok")),
    ("only defect", _only_labels("defect")),
    ("empty images", _set(("images",), [])),
    ("no images", _missing("images")),
    ("no defect types", _set(("defect_types",), [])),
    ("no model dir", _missing("model_dir")),
    ("no hashes", _missing("sha256")),
    ("other project in an image", _other_project_image),
    ("other project in the model", _other_project_model),
    ("model dir of a training output with upper case", _set(("model_dir",), f"projects/{'A' * 32}/models/{'a' * 32}")),
    ("model dir traversal", _set(("model_dir",), "projects/../models/x")),
    ("model dir with a suffix", lambda p: p.__setitem__("model_dir", p["model_dir"] + "\n")),
    ("short hash", _set(("sha256", "meta"), "ab" * 31)),
    ("upper case hash", _set(("sha256", "meta"), "AB" * 32)),
    ("missing hash key", lambda p: p["sha256"].pop("unetpp")),
    ("extra hash key", lambda p: p["sha256"].__setitem__("other", "a" * 64)),
    ("unknown field", _unknown_field),
    ("unknown image field", _unknown_image_field),
    ("repeated id", lambda p: p["images"][1].__setitem__("id", p["images"][0]["id"])),
    ("repeated path", lambda p: p["images"][1].__setitem__("path", p["images"][0]["path"])),
    ("repeated mask", _duplicate_mask),
    ("mask on an ok image", _mask_on_ok),
    ("repeated defect type", lambda p: p["defect_types"].append(dict(p["defect_types"][0]))),
    ("class index zero", _set(("defect_types", 0, "class_index"), 0)),
    ("class index 256", _set(("defect_types", 0, "class_index"), 256)),
    ("active not a bool", _set(("defect_types", 0, "active"), 1)),
    ("image id zero", _set(("images", 0, "id"), 0)),
    ("path outside the forms", _set(("images", 0, "path"), "C:/secret/x.png")),
    ("path traversal", _set(("images", 0, "path"), "projects/../work/x.png")),
    ("group zero", _set(("images", 0, "group"), 0)),
    ("too many defect types", _set(("defect_types",), [{"class_index": i, "active": True} for i in range(1, 34)])),
]


@pytest.mark.parametrize(("name", "mutate"), CASES, ids=[name for name, _ in CASES])
def test_every_rule_is_refused(trained: TrainedModel, name: str, mutate: Callable[[dict[str, Any]], None]) -> None:
    params = copy.deepcopy(_valid(trained))
    mutate(params)
    with pytest.raises(ValidationError):
        ModelEvaluationParams.model_validate(params)


def test_the_error_does_not_echo_a_received_value(trained: TrainedModel) -> None:
    params = _valid(trained)
    params["images"][0]["path"] = "C:/Users/someone/secret-folder"
    with pytest.raises(ValidationError) as caught:
        ModelEvaluationParams.model_validate(params)
    assert "secret-folder" not in str(caught.value.errors(include_input=False))


def test_a_single_test_image_per_label_is_enough(trained: TrainedModel) -> None:
    params = _valid(trained)
    ok = next(i for i in params["images"] if i["label"] == "ok")
    defect = next(i for i in params["images"] if i["label"] == "defect")
    params["images"] = [ok, defect]
    ModelEvaluationParams.model_validate(params)
