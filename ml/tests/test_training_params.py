"""Validation of the ``training`` parameters (docs/api.md, "Tipul training", the rules table)."""

from __future__ import annotations

import copy
import json
import subprocess
import sys
from collections.abc import Callable
from typing import Any

import pytest
from pydantic import ValidationError

from licenta_ml.training.params import TrainingParams

PROJECT = "0f8fad5bd9cb469fa16570867728950e"
OTHER = "1f8fad5bd9cb469fa16570867728950e"
WORK = f"projects/{PROJECT}/work/7c9e6679742540de944be07fc1f90ae7.png"
MASK = f"projects/{PROJECT}/masks/3f2504e04f8911d39a0c0305e82c3301.png"
OUTPUT = f"projects/{PROJECT}/models/9b2d5b4678f14f0f8d8c1f6f0e2a7c11"
SECRET = "C:/Users/secret/very-private-value"


def valid() -> dict[str, Any]:
    """The documented example plus a test image of another group."""
    return {
        "seed": 1,
        "max_miss_rate_permille": None,
        "folds": 5,
        "max_epochs": 60,
        "output_dir": OUTPUT,
        "defect_types": [{"class_index": 1, "active": True}, {"class_index": 2, "active": False}],
        "images": [
            {
                "id": 1024,
                "path": WORK,
                "label": "defect",
                "split": "train",
                "mask_path": MASK,
                "group": 17,
            },
            {
                "id": 7,
                "path": f"projects/{PROJECT}/work/{'a' * 32}.png",
                "label": "ok",
                "split": "test",
                "mask_path": None,
                "group": 2**63 - 1,
            },
        ],
    }


def test_documented_example_is_valid_and_converts() -> None:
    request = TrainingParams.model_validate(valid()).to_request()
    assert (request.seed, request.max_miss_rate_permille, request.folds, request.max_epochs) == (1, None, 5, 60)
    assert request.threshold_rule == "balanced"
    assert request.output_dir == OUTPUT
    assert [d.class_index for d in request.defect_types] == [1, 2]
    assert request.active_classes == (1,)
    assert [image.id for image in request.images] == [7, 1024]
    assert request.images[1].mask_path == MASK and request.images[1].group == 17


def test_mask_path_may_be_missing_and_boundaries_are_accepted() -> None:
    params = valid()
    del params["images"][1]["mask_path"]
    params.update(seed=2_147_483_647, max_miss_rate_permille=200, folds=10, max_epochs=500)
    params["defect_types"] = [{"class_index": 255, "active": True}]
    assert TrainingParams.model_validate(params).images[1].mask_path is None
    params.update(seed=0, max_miss_rate_permille=0, folds=2, max_epochs=1)
    assert TrainingParams.model_validate(params).seed == 0


@pytest.mark.parametrize("rate", [0, 1, 10, 199, 200])
def test_a_miss_rate_selects_the_miss_rate_rule(rate: int) -> None:
    params = valid()
    params["max_miss_rate_permille"] = rate
    request = TrainingParams.model_validate(params).to_request()
    assert request.max_miss_rate_permille == rate and type(request.max_miss_rate_permille) is int
    assert request.threshold_rule == "max_miss_rate"  # 0 is a rate, not "no rate"


def test_a_null_miss_rate_selects_the_balanced_rule_from_json_too() -> None:
    params = TrainingParams.model_validate_json(json.dumps(valid()))
    assert params.max_miss_rate_permille is None
    assert params.to_request().threshold_rule == "balanced"


Mutation = Callable[[dict[str, Any]], None]


def _set(path: tuple[Any, ...], value: Any) -> Mutation:
    def apply(params: dict[str, Any]) -> None:
        target: Any = params
        for key in path[:-1]:
            target = target[key]
        target[path[-1]] = value

    return apply


def _delete(path: tuple[Any, ...]) -> Mutation:
    def apply(params: dict[str, Any]) -> None:
        target: Any = params
        for key in path[:-1]:
            target = target[key]
        del target[path[-1]]

    return apply


def _same_group_both_splits(params: dict[str, Any]) -> None:
    params["images"][1]["group"] = params["images"][0]["group"]


def _repeat_path(params: dict[str, Any]) -> None:
    params["images"][1]["path"] = params["images"][0]["path"]


def _second_defect_with_mask(mask: str) -> Mutation:
    def mutate(params: dict[str, Any]) -> None:
        params["images"][1]["label"] = "defect"
        params["images"][1]["mask_path"] = mask

    return mutate


def test_two_images_with_their_own_masks_are_accepted() -> None:
    params = valid()
    _second_defect_with_mask(f"projects/{PROJECT}/masks/{'b' * 32}.png")(params)
    assert TrainingParams.model_validate(params).to_request().images[0].mask_path is not None


INVALID: dict[str, Mutation] = {
    # numbers
    "seed_negative": _set(("seed",), -1),
    "seed_too_big": _set(("seed",), 2_147_483_648),
    "seed_float": _set(("seed",), 1.0),
    "seed_string": _set(("seed",), "1"),
    "seed_bool": _set(("seed",), True),
    "seed_missing": _delete(("seed",)),
    "miss_rate_negative": _set(("max_miss_rate_permille",), -1),
    "miss_rate_too_big": _set(("max_miss_rate_permille",), 201),
    "miss_rate_way_too_big": _set(("max_miss_rate_permille",), 1000),
    # null selects the balanced rule, but the key itself is required and nothing else means null.
    "miss_rate_missing": _delete(("max_miss_rate_permille",)),
    "miss_rate_float": _set(("max_miss_rate_permille",), 10.0),
    "miss_rate_string": _set(("max_miss_rate_permille",), "10"),
    "miss_rate_empty_string": _set(("max_miss_rate_permille",), ""),
    "miss_rate_null_string": _set(("max_miss_rate_permille",), "null"),
    "miss_rate_rule_name": _set(("max_miss_rate_permille",), "balanced"),
    "miss_rate_false": _set(("max_miss_rate_permille",), False),
    "miss_rate_true": _set(("max_miss_rate_permille",), True),
    "miss_rate_list": _set(("max_miss_rate_permille",), [10]),
    "threshold_rule_extra": _set(("threshold_rule",), "balanced"),
    "folds_one": _set(("folds",), 1),
    "folds_eleven": _set(("folds",), 11),
    "folds_float": _set(("folds",), 5.0),
    "folds_missing": _delete(("folds",)),
    "epochs_zero": _set(("max_epochs",), 0),
    "epochs_too_big": _set(("max_epochs",), 501),
    "epochs_missing": _delete(("max_epochs",)),
    # output folder
    "output_missing": _delete(("output_dir",)),
    "output_uppercase": _set(("output_dir",), OUTPUT.upper()),
    "output_wrong_folder": _set(("output_dir",), OUTPUT.replace("/models/", "/work/")),
    "output_short_key": _set(("output_dir",), f"projects/{PROJECT}/models/abc"),
    "output_trailing_slash": _set(("output_dir",), OUTPUT + "/"),
    "output_dotdot": _set(("output_dir",), f"projects/{PROJECT}/models/../{'a' * 32}"),
    "output_absolute": _set(("output_dir",), "/" + OUTPUT),
    "output_newline": _set(("output_dir",), OUTPUT + "\n"),
    "output_other_project": _set(("output_dir",), OUTPUT.replace(PROJECT, OTHER)),
    "output_secret": _set(("output_dir",), SECRET),
    "output_not_string": _set(("output_dir",), 5),
    # defect types
    "no_defect_types": _set(("defect_types",), []),
    "too_many_defect_types": _set(("defect_types",), [{"class_index": i, "active": True} for i in range(1, 34)]),
    "class_zero": _set(("defect_types", 0, "class_index"), 0),
    "class_too_big": _set(("defect_types", 0, "class_index"), 256),
    "class_repeated": _set(("defect_types", 1, "class_index"), 1),
    "active_not_bool": _set(("defect_types", 0, "active"), 1),
    "defect_type_extra": _set(("defect_types", 0, "name"), SECRET),
    "defect_types_missing": _delete(("defect_types",)),
    # images
    "no_images": _set(("images",), []),
    "images_missing": _delete(("images",)),
    "id_zero": _set(("images", 0, "id"), 0),
    "id_too_big": _set(("images", 0, "id"), 2**63),
    "id_string": _set(("images", 0, "id"), "1024"),
    "id_repeated": _set(("images", 1, "id"), 1024),
    "path_repeated": _repeat_path,
    # A train image's mask given again to a test image: the test ground truth would be trained on.
    "mask_repeated": _second_defect_with_mask(MASK),
    "path_uppercase": _set(("images", 0, "path"), WORK.replace("7c9e", "7C9E")),
    "path_wrong_folder": _set(("images", 0, "path"), WORK.replace("/work/", "/masks/")),
    "path_dotdot": _set(("images", 0, "path"), f"projects/{PROJECT}/work/../../{'a' * 32}.png"),
    "path_backslash": _set(("images", 0, "path"), WORK.replace("/", "\\")),
    "path_newline": _set(("images", 0, "path"), WORK + "\n"),
    "path_prefix": _set(("images", 0, "path"), "x/" + WORK),
    "path_secret": _set(("images", 0, "path"), SECRET),
    "path_other_project": _set(("images", 1, "path"), f"projects/{OTHER}/work/{'a' * 32}.png"),
    "mask_wrong_folder": _set(("images", 0, "mask_path"), MASK.replace("/masks/", "/work/")),
    "mask_newline": _set(("images", 0, "mask_path"), MASK + "\n"),
    "mask_other_project": _set(("images", 0, "mask_path"), MASK.replace(PROJECT, OTHER)),
    "mask_on_ok": _set(("images", 1, "mask_path"), MASK.replace("3f25", "4f25")),
    "label_unknown": _set(("images", 0, "label"), "OK"),
    "split_unknown": _set(("images", 0, "split"), "validation"),
    "group_zero": _set(("images", 0, "group"), 0),
    "group_too_big": _set(("images", 0, "group"), 2**63),
    "group_float": _set(("images", 0, "group"), 17.0),
    "group_missing": _delete(("images", 0, "group")),
    "group_in_train_and_test": _same_group_both_splits,
    # fields of the evaluation job that the training job does not take
    "source_width_extra": _set(("images", 0, "source_width"), 1600),
    "content_extra": _set(("images", 0, "content"), [0, 0, 512, 512]),
    "image_extra": _set(("images", 0, "name"), SECRET),
    "root_extra": _set(("thresholds",), {"min_ok_images": 1}),
}


@pytest.mark.parametrize("name", sorted(INVALID))
def test_invalid_params_are_rejected_without_echo(name: str) -> None:
    params = copy.deepcopy(valid())
    INVALID[name](params)
    with pytest.raises(ValidationError) as caught:
        TrainingParams.model_validate(params)
    for error in caught.value.errors(include_input=False, include_url=False):
        assert SECRET not in str(error.get("msg", ""))


def test_too_many_images_are_rejected() -> None:
    params = valid()
    template = params["images"][0]
    params["images"] = [
        {
            **template,
            "id": index + 1,
            "path": f"projects/{PROJECT}/work/{index:032x}.png",
            "mask_path": f"projects/{PROJECT}/masks/{index:032x}.png",
        }
        for index in range(20001)
    ]
    with pytest.raises(ValidationError):
        TrainingParams.model_validate(params)
    params["images"] = params["images"][:20000]
    assert len(TrainingParams.model_validate(params).images) == 20000


@pytest.mark.parametrize("module", ["licenta_ml.training.params", "licenta_ml.server.job_kinds"])
def test_import_does_not_import_torch_or_numpy(module: str) -> None:
    code = (
        f"import sys, {module}; "
        "print(sorted(m for m in sys.modules if m.split('.')[0] in ('numpy', 'torch', 'PIL') "
        "or m.startswith('licenta_ml.training.') and not m.endswith('.params')))"
    )
    completed = subprocess.run(
        [sys.executable, "-I", "-c", code], capture_output=True, text=True, timeout=120, check=False
    )
    assert completed.returncode == 0, completed.stderr
    assert completed.stdout.strip() == "[]"
