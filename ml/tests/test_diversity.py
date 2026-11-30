"""Diversity findings from embeddings (pure NumPy, no torch, no weights)."""

from __future__ import annotations

import numpy as np
import numpy.typing as npt
import pytest

from licenta_ml.dataset_quality import diversity
from licenta_ml.dataset_quality.diversity import check_diversity, nearest_distances

DIM = 64


def unit(rows: npt.NDArray[np.float64]) -> npt.NDArray[np.float32]:
    return (rows / np.linalg.norm(rows, axis=1, keepdims=True)).astype(np.float32)


def cluster(count: int, seed: int, spread: float = 0.08, centre: int = 0) -> npt.NDArray[np.float32]:
    """``count`` embeddings around one direction: nearest-neighbour distances ~0.005-0.02."""
    generator = np.random.default_rng(seed)
    base = np.zeros(DIM)
    base[centre] = 1.0
    return unit(base + generator.normal(0.0, spread / np.sqrt(DIM), size=(count, DIM)) * 1.0)


def codes(result: object) -> dict[str, object]:
    return {f.code: f for f in result.findings}  # type: ignore[attr-defined]


def test_nearest_distances_match_brute_force_across_chunks(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(diversity, "_CHUNK_ROWS", 7)
    queries = cluster(30, 1, spread=1.0)
    references = cluster(20, 2, spread=1.0)
    expected = 1.0 - (queries @ references.T).max(axis=1)
    np.testing.assert_allclose(nearest_distances(queries, references), expected, atol=1e-6)
    same = queries @ queries.T
    np.fill_diagonal(same, -np.inf)
    np.testing.assert_allclose(
        nearest_distances(queries, queries, same_set=True), 1.0 - same.max(axis=1), atol=1e-6
    )
    assert np.isinf(nearest_distances(queries[:1], queries[:1], same_set=True)).all()
    assert np.isinf(nearest_distances(queries, references[:0])).all()


def test_skipped_below_eight_ok_train_images() -> None:
    embeddings = cluster(7 + 5, 3)
    result = check_diversity(list(range(1, 13)), ["train"] * 7 + ["test"] * 5, embeddings)
    assert result.status == "skipped"
    assert result.reason == "not_enough_data"
    assert result.findings == ()


def test_varied_set_has_no_findings_and_full_score() -> None:
    embeddings = cluster(40, 4)
    result = check_diversity(list(range(1, 41)), ["train"] * 32 + ["test"] * 8, embeddings)
    assert result.status == "done"
    assert result.findings == ()
    assert result.score == 100
    assert result.problem_image_ids == frozenset()


def test_low_diversity_lists_every_redundant_image() -> None:
    varied = cluster(14, 5)
    # Six near-copies: three pairs of (almost) the same embedding.
    copies = np.concatenate([varied[:3], varied[:3] + 1e-5]).astype(np.float32)
    embeddings = unit(np.concatenate([varied[3:], copies]).astype(np.float64))
    ids = list(range(101, 101 + len(embeddings)))  # 11 varied + 6 copies = 17 train images
    result = check_diversity(ids, ["train"] * len(ids), embeddings)
    found = codes(result)
    assert set(found) == {"low_diversity"}
    finding = found["low_diversity"]
    assert finding.severity == "warning"
    assert finding.group == "diversity"
    assert finding.values == {"count": 6, "share_permille": round(6 / 17 * 1000)}
    assert finding.image_ids == tuple(ids[11:])
    assert result.problem_image_ids == frozenset(ids[11:])
    assert result.score == round(100 * (1 - 6 / 17))


def test_redundancy_below_the_share_is_not_reported() -> None:
    varied = cluster(18, 6)
    embeddings = unit(np.concatenate([varied, varied[:2] + 1e-5]).astype(np.float64))
    ids = list(range(1, 21))  # 4 of 20 redundant = 20% < 30%
    result = check_diversity(ids, ["train"] * 20, embeddings)
    assert "low_diversity" not in codes(result)
    assert result.problem_image_ids == frozenset()
    assert result.score == 80


def test_unusual_image_is_reported_as_info() -> None:
    normal = cluster(30, 7)
    stranger = cluster(1, 8, centre=5)  # another product: distance ~1 from the others
    embeddings = np.concatenate([normal[:25], stranger, normal[25:]])
    ids = list(range(1, 32))
    splits = ["train"] * 26 + ["test"] * 5
    result = check_diversity(ids, splits, embeddings)
    found = codes(result)
    assert set(found) == {"unusual_images"}
    finding = found["unusual_images"]
    assert finding.severity == "info"
    assert finding.values == {"count": 1}
    assert finding.image_ids == (26,)
    # info does not count as a problem and does not lower the score
    assert result.problem_image_ids == frozenset()
    assert result.score == 100


def test_unusual_test_image_is_found_too() -> None:
    normal = cluster(30, 9)
    embeddings = np.concatenate([normal, cluster(1, 10, centre=7)])
    result = check_diversity(list(range(1, 32)), ["train"] * 30 + ["test"], embeddings)
    assert codes(result)["unusual_images"].image_ids == (31,)


def test_test_differs_from_train_halves_the_score() -> None:
    train = cluster(30, 11, spread=0.05)
    test = cluster(10, 12, spread=0.05, centre=1)  # a different direction entirely
    test = unit(test.astype(np.float64) + 3.0 * train[:1])  # ... but still the same product
    embeddings = np.concatenate([train, test])
    ids = list(range(1, 41))
    result = check_diversity(ids, ["train"] * 30 + ["test"] * 10, embeddings)
    found = codes(result)
    assert "test_differs_from_train" in found
    finding = found["test_differs_from_train"]
    assert finding.severity == "warning"
    assert finding.image_ids == ()
    train_nearest = nearest_distances(train, train, same_set=True)
    test_nearest = nearest_distances(test, train)
    ratio = np.median(test_nearest) / max(np.median(train_nearest), diversity.REDUNDANT_DISTANCE)
    assert ratio > 2.0
    assert finding.values == {"ratio_permille": int(round(ratio * 1000))}
    assert result.score == 50


def test_test_from_the_same_distribution_is_not_reported() -> None:
    embeddings = cluster(50, 13)
    result = check_diversity(list(range(1, 51)), ["train"] * 40 + ["test"] * 10, embeddings)
    assert "test_differs_from_train" not in codes(result)


def test_without_ok_test_images_the_comparison_is_not_made() -> None:
    result = check_diversity(list(range(1, 11)), ["train"] * 10, cluster(10, 14))
    assert result.status == "done"
    assert "test_differs_from_train" not in codes(result)
