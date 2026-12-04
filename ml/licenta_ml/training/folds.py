"""Cross-validation parts of the train side and the inner validation split (docs/antrenare.md 2-3).

Rules:

- a near-duplicate group lies whole in one part (a held-out picture whose copy was seen in
  training would look perfectly known);
- the parts are stratified: each image belongs to one stratum (``annotated`` defect: a defect
  with a mask containing an active type, usable by the segmentation; other ``defect``; ``ok``)
  and every stratum is spread over the parts as evenly as whole groups allow;
- everything is decided by the job seed: the same seed and the same data give the same parts.

Assignment: groups in a seeded random order, then (stable) by size, largest first; each group
goes to the part where the strata it contains are least filled so far, relative to their
totals (ties: the smaller part, then the lower index). So the first groups of every stratum go
to distinct parts, which is what guarantees each part's complement has training data.
"""

from __future__ import annotations

from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from typing import Final, Literal

import numpy as np

Stratum = Literal["annotated", "defect", "ok"]
STRATA: Final[tuple[Stratum, ...]] = ("annotated", "defect", "ok")

INNER_VALIDATION_FRACTION: Final = 0.2
"""Share of the groups of a training run kept aside for its early stopping."""


@dataclass(frozen=True, slots=True)
class FoldItem:
    id: int
    group: int
    stratum: Stratum


def assign_folds(items: Sequence[FoldItem], folds: int, generator: np.random.Generator) -> dict[int, int]:
    """Image id -> part (0 .. folds-1)."""
    if folds < 2:
        raise ValueError("at least two parts")
    groups: dict[int, list[FoldItem]] = {}
    for item in sorted(items, key=lambda i: i.id):
        groups.setdefault(item.group, []).append(item)
    keys = sorted(groups)
    totals = {s: max(1, sum(1 for i in items if i.stratum == s)) for s in STRATA}

    order = [keys[i] for i in generator.permutation(len(keys))]
    order.sort(key=lambda key: -len(groups[key]))  # stable: the seeded order breaks ties

    filled = np.zeros((folds, len(STRATA)), dtype=np.float64)
    sizes = np.zeros(folds, dtype=np.int64)
    fold_of: dict[int, int] = {}
    for key in order:
        members = groups[key]
        counts = np.array([sum(1 for m in members if m.stratum == s) for s in STRATA], dtype=np.float64)
        weights = counts / np.array([totals[s] for s in STRATA], dtype=np.float64)
        best = min(
            range(folds),
            key=lambda fold: (float(filled[fold] @ weights), int(sizes[fold]), fold),
        )
        filled[best] += weights
        sizes[best] += len(members)
        for member in members:
            fold_of[member.id] = best
    return fold_of


@dataclass(frozen=True, slots=True)
class InnerSplit:
    train_ids: tuple[int, ...]
    validation_ids: tuple[int, ...]
    """Empty when the run has too few groups to keep some aside (it then trains max_epochs)."""


def inner_split(
    items: Sequence[FoldItem], generator: np.random.Generator
) -> InnerSplit:
    """Splits the segmentation images of one training run into training and early-stopping
    validation, by whole groups.

    ``items`` are only the run's own images that the segmentation may use (OK and annotated
    defects of its training parts). About ``INNER_VALIDATION_FRACTION`` of the groups with an
    annotated defect (at least 1, and at least 1 left for training) and of the OK-only groups
    go to validation. With fewer than two annotated groups nothing is kept aside.
    """
    groups: dict[int, list[FoldItem]] = {}
    for item in sorted(items, key=lambda i: i.id):
        groups.setdefault(item.group, []).append(item)
    annotated = sorted(k for k, members in groups.items() if any(m.stratum == "annotated" for m in members))
    ok_only = sorted(k for k, members in groups.items() if all(m.stratum == "ok" for m in members))
    if len(annotated) < 2:
        return InnerSplit(tuple(sorted(i.id for i in items)), ())

    chosen: set[int] = set()
    chosen.update(_pick(annotated, generator))
    if len(ok_only) >= 2:
        chosen.update(_pick(ok_only, generator))
    validation = sorted(m.id for k in chosen for m in groups[k])
    train = sorted(i.id for i in items if i.group not in chosen)
    return InnerSplit(tuple(train), tuple(validation))


def _pick(keys: list[int], generator: np.random.Generator) -> list[int]:
    count = min(len(keys) - 1, max(1, int(round(INNER_VALIDATION_FRACTION * len(keys)))))
    order = generator.permutation(len(keys))
    return [keys[i] for i in order[:count]]


def fold_members(fold_of: Mapping[int, int], fold: int) -> tuple[int, ...]:
    return tuple(sorted(i for i, f in fold_of.items() if f == fold))
