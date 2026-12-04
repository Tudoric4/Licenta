"""Group-aware stratified folds and the inner validation split (training/folds.py)."""

from __future__ import annotations

from collections import Counter

import numpy as np
import pytest

from licenta_ml.training.folds import FoldItem, assign_folds, fold_members, inner_split


def _items(seed: int = 0) -> list[FoldItem]:
    """60 OK, 20 annotated, 6 other defects; some groups of 2-4 near-duplicates."""
    rng = np.random.default_rng(seed)
    items: list[FoldItem] = []
    next_id = 1
    for stratum, count in (("ok", 60), ("annotated", 20), ("defect", 6)):
        remaining = count
        while remaining:
            size = min(remaining, int(rng.choice([1, 1, 1, 2, 3, 4])))
            group = 10_000 + next_id
            for _ in range(size):
                items.append(FoldItem(next_id, group, stratum))  # type: ignore[arg-type]
                next_id += 1
            remaining -= size
    return items


@pytest.mark.parametrize("folds", [2, 3, 5, 10])
def test_groups_stay_whole_and_strata_are_spread(folds: int) -> None:
    items = _items()
    fold_of = assign_folds(items, folds, np.random.default_rng(1))
    assert set(fold_of) == {item.id for item in items}
    folds_of_group: dict[int, set[int]] = {}
    for item in items:
        folds_of_group.setdefault(item.group, set()).add(fold_of[item.id])
    assert all(len(f) == 1 for f in folds_of_group.values())
    for stratum in ("ok", "annotated", "defect"):
        counts = Counter(fold_of[i.id] for i in items if i.stratum == stratum)
        total = sum(1 for i in items if i.stratum == stratum)
        # Within one largest group (4) of an even share.
        for fold in range(folds):
            assert abs(counts.get(fold, 0) - total / folds) <= 4 + 1e-9, (stratum, fold, counts)
    # Every fold has an annotated image when there are enough annotated groups.
    annotated_groups = {i.group for i in items if i.stratum == "annotated"}
    if len(annotated_groups) >= folds:
        assert {fold_of[i.id] for i in items if i.stratum == "annotated"} == set(range(folds))


def test_same_seed_same_folds_other_seed_other_folds() -> None:
    items = _items()
    first = assign_folds(items, 5, np.random.default_rng(7))
    again = assign_folds(list(reversed(items)), 5, np.random.default_rng(7))
    other = assign_folds(items, 5, np.random.default_rng(8))
    assert first == again  # the input order does not matter
    assert first != other


def test_fold_members_are_sorted() -> None:
    fold_of = {5: 0, 2: 1, 9: 0, 1: 0}
    assert fold_members(fold_of, 0) == (1, 5, 9)


def test_inner_split_keeps_groups_whole_and_both_sides_non_empty() -> None:
    items = [i for i in _items(2) if i.stratum != "defect"]
    split = inner_split(items, np.random.default_rng(4))
    assert set(split.train_ids) | set(split.validation_ids) == {i.id for i in items}
    assert not set(split.train_ids) & set(split.validation_ids)
    group_of = {i.id: i.group for i in items}
    assert not {group_of[i] for i in split.train_ids} & {group_of[i] for i in split.validation_ids}
    stratum = {i.id: i.stratum for i in items}
    assert any(stratum[i] == "annotated" for i in split.validation_ids)
    assert any(stratum[i] == "annotated" for i in split.train_ids)
    assert any(stratum[i] == "ok" for i in split.validation_ids)
    assert split == inner_split(items, np.random.default_rng(4))


def test_inner_split_without_enough_annotated_groups_keeps_nothing_aside() -> None:
    items = [FoldItem(1, 1, "annotated"), FoldItem(2, 1, "annotated"), FoldItem(3, 2, "ok"), FoldItem(4, 3, "ok")]
    split = inner_split(items, np.random.default_rng(0))
    assert split.validation_ids == () and split.train_ids == (1, 2, 3, 4)
