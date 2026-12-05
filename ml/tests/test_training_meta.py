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


def test_a_nearly_constant_feature_cannot_decide_alone() -> None:
    # A saturated probability: float32 1.0 on every row but one, which is one rounding step
    # lower. Divided by that spread, a later value of 0.9 would be millions of deviations away.
    rng = np.random.default_rng(11)
    informative = np.concatenate([rng.normal(-2.0, 0.5, 150), rng.normal(2.0, 0.5, 150)])
    saturated = np.ones(300, dtype=np.float32)
    saturated[7] = np.nextafter(np.float32(1.0), np.float32(0.0))
    x = np.column_stack([informative, saturated.astype(np.float64)])
    y = np.concatenate([np.zeros(150, dtype=int), np.ones(150, dtype=int)])

    standardizer = Standardizer.fit(x)
    assert standardizer.std[1] == 1.0

    model = MetaModel.fit(x, y, ("a", "b"))
    clear_defect = model.probabilities(np.array([[4.0, 0.9], [4.0, 1.0]]))
    clear_ok = model.probabilities(np.array([[-4.0, 0.9], [-4.0, 1.0]]))
    assert (clear_defect > 0.99).all() and (clear_ok < 0.01).all()


def test_a_small_but_real_spread_is_still_standardised() -> None:
    x = np.column_stack([np.linspace(0.0, 0.02, 50), np.linspace(100.0, 101.0, 50), np.linspace(0.0, 1e-4, 50)])
    std = Standardizer.fit(x).std
    for column in range(3):
        assert std[column] == pytest.approx(float(x[:, column].std()))


@pytest.mark.parametrize(("rows", "defects", "area"), [(300, 2, 0.012), (600, 3, 0.010), (1000, 5, 0.008)])
def test_a_rare_small_defect_keeps_its_weight(rows: int, defects: int, area: float) -> None:
    # Area 0 on every OK row and a small one on a few defects: a spread under a thousandth, and
    # the only feature that tells these defects apart. Treating it as constant would lose them.
    rng = np.random.default_rng(13)
    weak = rng.normal(0.0, 1.0, rows)
    areas = np.zeros(rows)
    areas[:defects] = area
    y = np.zeros(rows, dtype=int)
    y[:defects] = 1
    x = np.column_stack([weak, areas])
    assert float(areas.std()) < 1e-3

    model = MetaModel.fit(x, y, ("weak", "area"))
    assert model.standardizer.std[1] == pytest.approx(float(areas.std()))
    with_area, without = model.probabilities(np.array([[0.0, area], [0.0, 0.0]]))
    assert with_area > 0.8 and without < 0.05


def test_standardised_values_are_clipped_when_fitting_and_when_predicting() -> None:
    rng = np.random.default_rng(17)
    x = np.column_stack([rng.normal(0.0, 1.0, 200), rng.normal(5.0, 0.01, 200)])
    y = (x[:, 0] > 0).astype(int)
    standardizer = Standardizer.fit(x)
    assert standardizer.clip == 10.0

    # 0.5 above the mean is 50 deviations of the second feature: it counts as 10.
    far = standardizer.apply(np.array([[0.0, 5.5], [0.0, 4.0], [0.0, 5.05]]))
    assert far[:, 1].tolist() == [10.0, -10.0, pytest.approx(5.0, abs=1.0)]

    model = MetaModel.fit(x, y, ("a", "b"))
    at_the_limit = 5.0 + 10.0 * model.standardizer.std[1]
    same = model.probabilities(np.array([[1.0, 5.5], [1.0, 50.0], [1.0, at_the_limit]]))
    assert same[0] == same[1] == pytest.approx(same[2], abs=1e-12)

    # A model saved with another limit keeps it.
    data = model.to_json()
    data["standardization"]["clip"] = 3.0
    assert MetaModel.from_json(json.loads(json.dumps(data))).standardizer.apply(np.array([[0.0, 5.5]]))[0, 1] == 3.0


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
        lambda d: d["standardization"].__setitem__("clip", 0.0),
        lambda d: d["standardization"].__setitem__("clip", True),
        lambda d: d["standardization"].pop("clip"),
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
