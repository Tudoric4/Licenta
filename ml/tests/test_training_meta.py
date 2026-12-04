"""The meta-model: logistic regression, standardisation, JSON (training/meta.py)."""

from __future__ import annotations

import json

import numpy as np
import pytest

from licenta_ml.training.meta import LogisticModel, MetaModel, Standardizer, feature_names, sigmoid


def test_feature_names_order() -> None:
    assert feature_names([1, 4]) == (
        "patchcore.score",
        "segformer.max_probability", "segformer.area",
        "segformer.max_probability.class_1", "segformer.area.class_1",
        "segformer.max_probability.class_4", "segformer.area.class_4",
        "unetpp.max_probability", "unetpp.area",
        "unetpp.max_probability.class_1", "unetpp.area.class_1",
        "unetpp.max_probability.class_4", "unetpp.area.class_4",
    )


def test_recovers_a_separable_problem_with_finite_weights() -> None:
    rng = np.random.default_rng(0)
    x = rng.normal(size=(200, 3))
    y = (x[:, 0] - 0.5 * x[:, 2] > 0).astype(int)
    model = LogisticModel.fit(x, y)
    assert all(np.isfinite(model.coefficients)) and np.isfinite(model.intercept)
    probabilities = model.probabilities(x)
    assert ((probabilities >= 0.5) == (y == 1)).mean() >= 0.97
    assert model.coefficients[0] > 0 > model.coefficients[2]
    assert abs(model.coefficients[1]) < abs(model.coefficients[0]) / 3


def test_recovers_known_coefficients_and_is_calibrated() -> None:
    rng = np.random.default_rng(1)
    x = rng.normal(size=(20000, 2))
    true = np.array([1.5, -0.7])
    y = (rng.random(20000) < sigmoid(x @ true - 0.4)).astype(int)
    model = LogisticModel.fit(x, y)
    assert model.coefficients == pytest.approx(tuple(true), abs=0.08)
    assert model.intercept == pytest.approx(-0.4, abs=0.08)
    probabilities = model.probabilities(x)
    # Calibration: in each probability decile the observed rate matches the mean prediction.
    order = np.argsort(probabilities)
    for chunk in np.array_split(order, 10):
        assert y[chunk].mean() == pytest.approx(probabilities[chunk].mean(), abs=0.03)


def test_fit_is_deterministic() -> None:
    rng = np.random.default_rng(2)
    x = rng.normal(size=(80, 5))
    y = (rng.random(80) < 0.3).astype(int)
    assert LogisticModel.fit(x, y) == LogisticModel.fit(x.copy(), y.copy())


def test_standardizer_uses_population_std_and_handles_constants() -> None:
    x = np.array([[1.0, 5.0], [3.0, 5.0]])
    standardizer = Standardizer.fit(x)
    assert standardizer.mean == (2.0, 5.0)
    assert standardizer.std == (1.0, 1.0)
    assert standardizer.apply(x).tolist() == [[-1.0, 0.0], [1.0, 0.0]]


def test_json_round_trip_is_exact() -> None:
    rng = np.random.default_rng(3)
    names = feature_names([1, 2])
    x = rng.normal(size=(60, len(names))) * rng.uniform(0.1, 30, size=len(names))
    y = (x[:, 0] + rng.normal(size=60) > 0).astype(int)
    model = MetaModel.fit(x, y, names)
    text = json.dumps(model.to_json(), allow_nan=False)
    again = MetaModel.from_json(json.loads(text))
    assert again == model
    assert np.array_equal(again.probabilities(x), model.probabilities(x))


@pytest.mark.parametrize(
    "mutate",
    [
        lambda d: d.update(extra=1),
        lambda d: d["standardization"]["std"].__setitem__(0, 0.0),
        lambda d: d["standardization"]["mean"].pop(),
        lambda d: d["logistic_regression"]["coefficients"].__setitem__(0, True),
        lambda d: d["logistic_regression"]["coefficients"].__setitem__(0, "1"),
        lambda d: d["logistic_regression"].__setitem__("intercept", float("nan")),
        lambda d: d["logistic_regression"].__setitem__("l2", -1.0),
        lambda d: d["features"].__setitem__(1, d["features"][0]),
        lambda d: d.__setitem__("features", []),
    ],
)
def test_from_json_refuses_invalid_content(mutate: object) -> None:
    names = ("a", "b")
    model = MetaModel.fit(np.array([[0.0, 1.0], [1.0, 0.0], [2.0, 2.0], [3.0, 1.0]]), [0, 0, 1, 1], names)
    data = json.loads(json.dumps(model.to_json()))
    mutate(data)  # type: ignore[operator]
    with pytest.raises(ValueError):
        MetaModel.from_json(data)


def test_rejects_non_finite_features_and_bad_labels() -> None:
    with pytest.raises(ValueError):
        LogisticModel.fit(np.array([[np.nan]]), [1])
    with pytest.raises(ValueError):
        LogisticModel.fit(np.array([[1.0], [2.0]]), [0, 2])
