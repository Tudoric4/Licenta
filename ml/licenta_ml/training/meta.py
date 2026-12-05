"""The meta-model: L2-regularised logistic regression over standardised features (docs/antrenare.md).

Written with NumPy in float64 and fitted by Newton's method (iteratively reweighted least
squares) with step halving: a convex problem with a unique solution, reached in a few
iterations, with no random start, so the same features give the same coefficients. The
intercept is not penalised. The fitted model is plain numbers: it is saved as JSON and read
back exactly (Python writes the shortest decimal that round-trips a float).

Features (the exact order is written in meta.json): the PatchCore score of the image; then,
for each segmentation network, the largest defect probability and the predicted area in total,
then the same two for each active type in ascending class index. "Defect probability" of a
pixel is ``1 - p(background)``; the area is the square root of the fraction of the image whose
most probable class is a defect (resp. that type): the square root turns an area into a length,
so a 40x40 defect and a 400x400 one are 10x apart, not 100x, which suits a linear model.
"""

from __future__ import annotations

import math
from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from typing import Any, Final

import numpy as np
import numpy.typing as npt

SEGMENTATION_NETWORKS: Final = ("segformer", "unetpp")

L2_PENALTY: Final = 1.0
"""Penalty ``(lambda / 2) * ||w||^2`` on the standardised coefficients, against a summed log
loss: the usual default (C = 1). It keeps the weights finite when the OOF scores separate the
classes perfectly, which is common on small, easy datasets."""

_MAX_ITERATIONS: Final = 100
_TOLERANCE: Final = 1e-10
_MIN_RELATIVE_STD: Final = 1e-6
"""A feature whose standard deviation is below this (times ``max(1, |mean|)``) is treated as
constant. The features are float32 values: a network that saturates gives 1.0 on almost every
row and a value one rounding step away (6e-8) on a few, and that spread is rounding, not
information. The floor sits just above float32 resolution and no higher: a rare, small defect
(an area of 0.01 on 2 rows of 300) has a spread of 1e-3 and is exactly what must keep its weight."""

MAX_ABS_Z: Final = 10.0
"""Standardised values are clipped to this many deviations, when fitting and when predicting.
A feature that barely varied in training would otherwise turn a modest change seen later into
hundreds of deviations and decide the verdict alone; beyond 10 deviations a value says "far
outside what was seen" and nothing more. Saved with the model, so a later change of this
constant does not change what an existing model computes."""

FloatMatrix = npt.NDArray[np.float64]
FloatVector = npt.NDArray[np.float64]


def feature_names(active_classes: Sequence[int]) -> tuple[str, ...]:
    names = ["patchcore.score"]
    for network in SEGMENTATION_NETWORKS:
        names += [f"{network}.max_probability", f"{network}.area"]
        for class_index in active_classes:
            names += [f"{network}.max_probability.class_{class_index}", f"{network}.area.class_{class_index}"]
    return tuple(names)


def segmentation_feature_count(active_count: int) -> int:
    """Columns one network contributes (see ``feature_names``)."""
    return 2 + 2 * active_count


def sigmoid(z: FloatVector) -> FloatVector:
    """Numerically stable logistic function."""
    out = np.empty_like(z, dtype=np.float64)
    positive = z >= 0
    out[positive] = 1.0 / (1.0 + np.exp(-z[positive]))
    exp_z = np.exp(z[~positive])
    out[~positive] = exp_z / (1.0 + exp_z)
    return out


@dataclass(frozen=True, slots=True)
class Standardizer:
    mean: tuple[float, ...]
    std: tuple[float, ...]
    """Population standard deviation; a constant feature (up to float32 rounding) gets 1: it is
    then only centred, and carries next to no weight."""
    clip: float = MAX_ABS_Z
    """Largest absolute standardised value (see ``MAX_ABS_Z``)."""

    @staticmethod
    def fit(features: FloatMatrix) -> Standardizer:
        matrix = _matrix(features)
        if matrix.shape[0] < 1:
            raise ValueError("no rows")
        mean = matrix.mean(axis=0)
        std = matrix.std(axis=0)
        floor = _MIN_RELATIVE_STD * np.maximum(1.0, np.abs(mean))
        std = np.where(std < floor, 1.0, std)
        return Standardizer(tuple(float(v) for v in mean), tuple(float(v) for v in std))

    def apply(self, features: FloatMatrix) -> FloatMatrix:
        matrix = _matrix(features)
        if matrix.shape[1] != len(self.mean):
            raise ValueError("wrong number of features")
        scaled = (matrix - np.asarray(self.mean)) / np.asarray(self.std)
        return np.clip(scaled, -self.clip, self.clip)


@dataclass(frozen=True, slots=True)
class LogisticModel:
    coefficients: tuple[float, ...]
    intercept: float
    l2: float = L2_PENALTY

    @staticmethod
    def fit(features: FloatMatrix, labels: Sequence[int] | npt.NDArray[np.int64], l2: float = L2_PENALTY) -> LogisticModel:
        """Minimises ``sum(log loss) + l2 / 2 * ||coefficients||^2`` (intercept free)."""
        x = _matrix(features)
        y = np.asarray(labels, dtype=np.float64)
        if y.shape != (x.shape[0],) or not np.isin(y, (0.0, 1.0)).all():
            raise ValueError("labels must be 0 or 1, one per row")
        if not l2 > 0:
            raise ValueError("the penalty must be positive")
        n, d = x.shape
        design = np.hstack((x, np.ones((n, 1))))
        penalty = np.full(d + 1, l2)
        penalty[d] = 0.0
        weights = np.zeros(d + 1)
        # Starting at the class balance makes the first Newton step small.
        rate = min(max(y.mean(), 1e-6), 1 - 1e-6)
        weights[d] = math.log(rate / (1 - rate))
        objective = _objective(design, y, weights, penalty)
        for _ in range(_MAX_ITERATIONS):
            z = design @ weights
            p = sigmoid(z)
            gradient = design.T @ (p - y) + penalty * weights
            curvature = p * (1.0 - p)
            hessian = (design * curvature[:, None]).T @ design + np.diag(penalty)
            hessian[d, d] += 1e-12  # keeps the intercept direction invertible in every case
            step = np.linalg.solve(hessian, gradient)
            scale = 1.0
            while True:
                candidate = weights - scale * step
                candidate_objective = _objective(design, y, candidate, penalty)
                if candidate_objective <= objective or scale < 1e-8:
                    break
                scale /= 2.0
            weights = candidate
            converged = float(np.max(np.abs(scale * step))) < _TOLERANCE
            objective = candidate_objective
            if converged:
                break
        if not np.isfinite(weights).all():
            raise ArithmeticError("logistic regression diverged")  # pragma: no cover
        return LogisticModel(tuple(float(v) for v in weights[:d]), float(weights[d]), float(l2))

    def probabilities(self, features: FloatMatrix) -> FloatVector:
        x = _matrix(features)
        if x.shape[1] != len(self.coefficients):
            raise ValueError("wrong number of features")
        return sigmoid(x @ np.asarray(self.coefficients) + self.intercept)


@dataclass(frozen=True, slots=True)
class MetaModel:
    """Standardisation, logistic regression and the names of the features they expect."""

    features: tuple[str, ...]
    standardizer: Standardizer
    logistic: LogisticModel

    @staticmethod
    def fit(features: FloatMatrix, labels: Sequence[int] | npt.NDArray[np.int64], names: Sequence[str]) -> MetaModel:
        matrix = _matrix(features)
        if matrix.shape[1] != len(names):
            raise ValueError("wrong number of features")
        standardizer = Standardizer.fit(matrix)
        logistic = LogisticModel.fit(standardizer.apply(matrix), labels)
        return MetaModel(tuple(names), standardizer, logistic)

    def probabilities(self, features: FloatMatrix) -> FloatVector:
        return self.logistic.probabilities(self.standardizer.apply(features))

    def to_json(self) -> dict[str, Any]:
        return {
            "features": list(self.features),
            "standardization": {
                "mean": list(self.standardizer.mean),
                "std": list(self.standardizer.std),
                "clip": self.standardizer.clip,
            },
            "logistic_regression": {
                "coefficients": list(self.logistic.coefficients),
                "intercept": self.logistic.intercept,
                "l2": self.logistic.l2,
            },
        }

    @staticmethod
    def from_json(data: Mapping[str, Any]) -> MetaModel:
        """Strict reading: exact keys, finite numbers, matching lengths. ValueError otherwise."""
        _keys(data, {"features", "standardization", "logistic_regression"})
        names = data["features"]
        if not isinstance(names, list) or not names or not all(isinstance(n, str) and n for n in names):
            raise ValueError("invalid features")
        if len(set(names)) != len(names):
            raise ValueError("repeated feature")
        count = len(names)
        standardization = data["standardization"]
        _keys(standardization, {"mean", "std", "clip"})
        mean = _numbers(standardization["mean"], count)
        std = _numbers(standardization["std"], count)
        if any(s <= 0 for s in std):
            raise ValueError("invalid standard deviation")
        clip = _number(standardization["clip"])
        if clip <= 0:
            raise ValueError("invalid clip")
        logistic = data["logistic_regression"]
        _keys(logistic, {"coefficients", "intercept", "l2"})
        coefficients = _numbers(logistic["coefficients"], count)
        intercept = _number(logistic["intercept"])
        l2 = _number(logistic["l2"])
        if l2 <= 0:
            raise ValueError("invalid penalty")
        return MetaModel(
            tuple(names), Standardizer(mean, std, clip), LogisticModel(coefficients, intercept, l2)
        )


def _objective(design: FloatMatrix, y: FloatVector, weights: FloatVector, penalty: FloatVector) -> float:
    z = design @ weights
    loss = np.logaddexp(0.0, z) - y * z
    return float(loss.sum() + 0.5 * float(penalty @ (weights * weights)))


def _matrix(features: FloatMatrix) -> FloatMatrix:
    matrix = np.asarray(features, dtype=np.float64)
    if matrix.ndim != 2:
        raise ValueError("features must be a matrix")
    if not np.isfinite(matrix).all():
        raise ValueError("features must be finite")
    return matrix


def _keys(data: Any, expected: set[str]) -> None:
    if not isinstance(data, dict) or set(data) != expected:
        raise ValueError("unexpected keys")


def _number(value: Any) -> float:
    # bool is an int in Python: refused explicitly.
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise ValueError("not a number")
    number = float(value)
    if not math.isfinite(number):
        raise ValueError("not a finite number")
    return number


def _numbers(values: Any, count: int) -> tuple[float, ...]:
    if not isinstance(values, list) or len(values) != count:
        raise ValueError("wrong length")
    return tuple(_number(v) for v in values)
