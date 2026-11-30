"""Validation of the ``dataset_evaluation`` parameters (docs/api.md, the rules table)."""

from __future__ import annotations

import copy
from collections.abc import Callable
from typing import Any

import pytest
from pydantic import ValidationError

from dq_synthetic import OTHER_PROJECT, PROJECT
from licenta_ml.dataset_quality.params import MAX_IMAGE_ID, DatasetEvaluationParams

WORK = f"projects/{PROJECT}/work/7c9e6679742540de944be07fc1f90ae7.png"
MASK = f"projects/{PROJECT}/masks/3f2504e04f8911d39a0c0305e82c3301.png"


def valid() -> dict[str, Any]:
    return {
        "thresholds": {
            "min_ok_images": 100,
            "min_images_per_defect_type": 30,
            "min_test_images": 300,
            "target_permille": 990,
        },
        "defect_types": [{"class_index": 1, "active": True}, {"class_index": 2, "active": False}],
        "images": [
            {
                "id": 1024,
                "path": WORK,
                "label": "defect",
                "split": "train",
                "mask_path": MASK,
                "source_width": 1600,
                "source_height": 1200,
                "content": [0, 64, 512, 384],
                "group": 3,
            },
            {
                "id": 7,
                "path": f"projects/{PROJECT}/work/{'a' * 32}.png",
                "label": "ok",
                "split": "test",
                "mask_path": None,
                "source_width": 1,
                "source_height": 12000,
                "content": [511, 511, 1, 1],
                "group": 2**63 - 1,
            },
        ],
    }


def test_documented_example_is_valid_and_converts() -> None:
    request = DatasetEvaluationParams.model_validate(valid()).to_request()
    assert request.thresholds.min_ok_images == 100
    assert request.thresholds.target == pytest.approx(0.99)
    assert [d.class_index for d in request.defect_types] == [1, 2]
    assert [d.active for d in request.defect_types] == [True, False]
    # Images sorted by id.
    assert [image.id for image in request.images] == [7, 1024]
    first = request.images[1]
    assert first.path == WORK and first.mask_path == MASK
    assert first.content == (0, 64, 512, 384)
    assert isinstance(first.content, tuple)
    assert (first.source_width, first.source_height) == (1600, 1200)


def test_empty_lists_are_valid() -> None:
    params = valid()
    params["images"] = []
    params["defect_types"] = []
    request = DatasetEvaluationParams.model_validate(params).to_request()
    assert request.images == () and request.defect_types == ()


def test_mask_path_may_be_missing() -> None:
    params = valid()
    del params["images"][1]["mask_path"]
    assert DatasetEvaluationParams.model_validate(params).images[1].mask_path is None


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


SECRET = "C:/Users/secret/very-private-value"

INVALID: dict[str, Mutation] = {
    # thresholds
    "min_ok_zero": _set(("thresholds", "min_ok_images"), 0),
    "min_ok_too_big": _set(("thresholds", "min_ok_images"), 100001),
    "min_per_type_zero": _set(("thresholds", "min_images_per_defect_type"), 0),
    "min_per_type_too_big": _set(("thresholds", "min_images_per_defect_type"), 100001),
    "min_test_zero": _set(("thresholds", "min_test_images"), 0),
    "min_test_too_big": _set(("thresholds", "min_test_images"), 100001),
    "target_low": _set(("thresholds", "target_permille"), 899),
    "target_high": _set(("thresholds", "target_permille"), 1000),
    "threshold_float": _set(("thresholds", "min_ok_images"), 100.0),
    "threshold_string": _set(("thresholds", "min_ok_images"), "100"),
    "threshold_bool": _set(("thresholds", "min_ok_images"), True),
    "threshold_missing": _delete(("thresholds", "target_permille")),
    "threshold_extra": _set(("thresholds", "extra"), 1),
    "thresholds_missing": _delete(("thresholds",)),
    # defect types
    "class_zero": _set(("defect_types", 0, "class_index"), 0),
    "class_too_big": _set(("defect_types", 0, "class_index"), 256),
    "class_repeated": _set(("defect_types", 1, "class_index"), 1),
    "active_not_bool": _set(("defect_types", 0, "active"), 1),
    "active_string": _set(("defect_types", 0, "active"), "true"),
    "defect_type_extra": _set(("defect_types", 0, "name"), SECRET),
    "too_many_defect_types": _set(
        ("defect_types",), [{"class_index": i, "active": True} for i in range(1, 34)]
    ),
    "defect_types_missing": _delete(("defect_types",)),
    # images: ids
    "id_zero": _set(("images", 0, "id"), 0),
    "id_too_big": _set(("images", 0, "id"), MAX_IMAGE_ID + 1),
    "id_negative": _set(("images", 0, "id"), -5),
    "id_string": _set(("images", 0, "id"), "1024"),
    "id_repeated": _set(("images", 1, "id"), 1024),
    # images: paths
    "path_uppercase_hex": _set(("images", 0, "path"), WORK.replace("7c9e", "7C9E")),
    "path_uppercase_project": _set(
        ("images", 0, "path"), WORK.replace(PROJECT, PROJECT.upper())
    ),
    "path_short_key": _set(("images", 0, "path"), f"projects/{PROJECT}/work/abc.png"),
    "path_wrong_folder": _set(("images", 0, "path"), WORK.replace("/work/", "/masks/")),
    "path_dotdot": _set(("images", 0, "path"), f"projects/{PROJECT}/work/../../{'a' * 32}.png"),
    "path_absolute": _set(("images", 0, "path"), "/" + WORK),
    "path_backslash": _set(("images", 0, "path"), WORK.replace("/", "\\")),
    "path_trailing_newline": _set(("images", 0, "path"), WORK + "\n"),
    "path_jpg": _set(("images", 0, "path"), WORK.replace(".png", ".jpg")),
    "path_prefix": _set(("images", 0, "path"), "x/" + WORK),
    "path_secret": _set(("images", 0, "path"), SECRET),
    "path_not_string": _set(("images", 0, "path"), 5),
    "path_unicode_digit": _set(("images", 0, "path"), WORK.replace("7", "\u0667", 1)),
    "mask_wrong_folder": _set(("images", 0, "mask_path"), MASK.replace("/masks/", "/work/")),
    "mask_uppercase": _set(("images", 0, "mask_path"), MASK.upper()),
    "mask_dotdot": _set(("images", 0, "mask_path"), f"projects/{PROJECT}/masks/../{'b' * 32}.png"),
    "mask_on_ok": _set(("images", 1, "mask_path"), MASK.replace("3f25", "4f25")),
    "other_project_image": _set(("images", 1, "path"), WORK.replace(PROJECT, OTHER_PROJECT)),
    "other_project_mask": _set(("images", 0, "mask_path"), MASK.replace(PROJECT, OTHER_PROJECT)),
    # images: label, split
    "label_unknown": _set(("images", 0, "label"), "OK"),
    "split_unknown": _set(("images", 0, "split"), "validation"),
    # images: source size
    "source_width_zero": _set(("images", 0, "source_width"), 0),
    "source_height_too_big": _set(("images", 0, "source_height"), 12001),
    "source_float": _set(("images", 0, "source_width"), 1600.5),
    # images: content
    "content_negative_x": _set(("images", 0, "content"), [-1, 0, 10, 10]),
    "content_negative_y": _set(("images", 0, "content"), [0, -1, 10, 10]),
    "content_zero_width": _set(("images", 0, "content"), [0, 0, 0, 10]),
    "content_zero_height": _set(("images", 0, "content"), [0, 0, 10, 0]),
    "content_too_wide": _set(("images", 0, "content"), [1, 0, 512, 10]),
    "content_too_tall": _set(("images", 0, "content"), [0, 500, 10, 13]),
    "content_three_values": _set(("images", 0, "content"), [0, 0, 512]),
    "content_five_values": _set(("images", 0, "content"), [0, 0, 512, 512, 1]),
    "content_float": _set(("images", 0, "content"), [0, 0, 512.0, 512]),
    "content_bool": _set(("images", 0, "content"), [False, 0, 512, 512]),
    "content_missing": _delete(("images", 0, "content")),
    # images: near-duplicate group
    "group_zero": _set(("images", 0, "group"), 0),
    "group_too_big": _set(("images", 0, "group"), 2**63),
    "group_float": _set(("images", 0, "group"), 3.0),
    "group_bool": _set(("images", 0, "group"), True),
    "group_text": _set(("images", 0, "group"), "3"),
    "group_missing": _delete(("images", 0, "group")),
    "image_extra": _set(("images", 0, "name"), SECRET),
    "images_missing": _delete(("images",)),
    "root_extra": _set(("project_name",), SECRET),
}


@pytest.mark.parametrize("name", sorted(INVALID))
def test_invalid_params_are_rejected_without_echo(name: str) -> None:
    params = copy.deepcopy(valid())
    INVALID[name](params)
    with pytest.raises(ValidationError) as caught:
        DatasetEvaluationParams.model_validate(params)
    # Our own messages are fixed strings; the server never shows pydantic's text anyway.
    for error in caught.value.errors(include_input=False, include_url=False):
        assert SECRET not in str(error.get("msg", ""))


def test_too_many_images_are_rejected() -> None:
    params = valid()
    template = params["images"][1]
    params["images"] = [
        {**template, "id": index + 1, "path": f"projects/{PROJECT}/work/{index:032x}.png"}
        for index in range(20001)
    ]
    with pytest.raises(ValidationError):
        DatasetEvaluationParams.model_validate(params)
    params["images"] = params["images"][:20000]
    assert len(DatasetEvaluationParams.model_validate(params).images) == 20000


def test_boundaries_are_accepted() -> None:
    params = valid()
    params["thresholds"] = {
        "min_ok_images": 1,
        "min_images_per_defect_type": 100000,
        "min_test_images": 100000,
        "target_permille": 900,
    }
    params["defect_types"] = [{"class_index": 255, "active": True}]
    params["images"][0]["id"] = MAX_IMAGE_ID
    params["images"][0]["content"] = [0, 0, 512, 512]
    params["images"][0]["source_width"] = 12000
    assert DatasetEvaluationParams.model_validate(params).images[0].id == MAX_IMAGE_ID
