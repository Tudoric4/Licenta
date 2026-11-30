"""The learning-curve estimate: AUROC, power law, image selection and the findings."""

from __future__ import annotations

import math

import numpy as np
import numpy.typing as npt
import pytest

from deep_synthetic import RecordingProgress
from licenta_ml.dataset_quality import estimate
from licenta_ml.dataset_quality.estimate import (
    EstimateSelection,
    auroc,
    fit_power_law,
    run_estimate,
    select_images,
    summarize_curve,
)
from licenta_ml.dataset_quality.types import ImageEntry

PATCHES = 1024
DIM = 128


# ---- AUROC ---------------------------------------------------------------------------------


def test_auroc_perfect_and_inverted() -> None:
    assert auroc([0.1, 0.2, 0.3], [0.4, 0.5]) == 1.0
    assert auroc([0.4, 0.5], [0.1, 0.2, 0.3]) == 0.0


def test_auroc_hand_computed_case() -> None:
    # Pairs (neg, pos): 0.1<0.2 ok, 0.1<0.4 ok, 0.3>0.2 bad, 0.3<0.4 ok, 0.5>0.2, 0.5>0.4 -> 3/6.
    assert auroc([0.1, 0.3, 0.5], [0.2, 0.4]) == pytest.approx(0.5)
    # 0.1<0.35, 0.1<0.9, 0.3<0.35, 0.3<0.9, 0.5>0.35, 0.5<0.9 -> 5/6.
    assert auroc([0.1, 0.3, 0.5], [0.35, 0.9]) == pytest.approx(5 / 6)


def test_auroc_ties_count_half() -> None:
    assert auroc([1.0, 1.0], [1.0, 1.0]) == pytest.approx(0.5)
    # neg [0, 1], pos [1, 2]: (0<1) 1, (0<2) 1, (1=1) 0.5, (1<2) 1 -> 3.5/4.
    assert auroc([0.0, 1.0], [1.0, 2.0]) == pytest.approx(3.5 / 4)


def test_auroc_matches_pairwise_definition_on_random_data() -> None:
    generator = np.random.default_rng(0)
    negative = np.round(generator.normal(0, 1, 57), 1)  # rounding creates many ties
    positive = np.round(generator.normal(0.7, 1, 31), 1)
    pairs = (positive[None, :] > negative[:, None]).sum() + 0.5 * (
        positive[None, :] == negative[:, None]
    ).sum()
    assert auroc(negative, positive) == pytest.approx(pairs / (57 * 31))


def test_auroc_rejects_empty_or_nan() -> None:
    with pytest.raises(ValueError):
        auroc([], [1.0])
    with pytest.raises(ValueError):
        auroc([float("nan")], [1.0])


# ---- power law -----------------------------------------------------------------------------


def curve(a: float, b: float, counts: list[int]) -> list[float]:
    return [1.0 - a * n ** (-b) for n in counts]


def test_power_law_recovers_parameters_and_extrapolates() -> None:
    counts = [25, 50, 75, 100]
    fit = fit_power_law(counts, curve(0.5, 0.6, counts))
    assert fit is not None
    assert fit.a == pytest.approx(0.5, rel=1e-6)
    assert fit.b == pytest.approx(0.6, rel=1e-6)
    expected = (0.5 / 0.01) ** (1 / 0.6)
    assert fit.needed(0.99) == pytest.approx(expected, rel=1e-6)


def test_summary_improving_gives_the_needed_number() -> None:
    counts = [25, 50, 75, 100]
    trend, needed = summarize_curve(counts, curve(0.5, 0.6, counts), 0.99, current_ok_train=134)
    assert trend == "improving"
    assert needed == math.ceil((0.5 / 0.01) ** (1 / 0.6))  # 679, below 20 x 134


def test_summary_improving_but_too_far_leaves_the_number_out() -> None:
    counts = [25, 50, 75, 100]
    trend, needed = summarize_curve(counts, curve(0.5, 0.2, counts), 0.99, current_ok_train=134)
    assert trend == "improving"
    assert needed is None  # (50)^(5) is far above 20 x 134


def test_summary_flat_curve() -> None:
    counts = [25, 50, 75, 100]
    trend, needed = summarize_curve(counts, [0.80, 0.81, 0.80, 0.80], 0.99, 134)
    assert (trend, needed) == ("flat", None)
    trend, needed = summarize_curve(counts, [0.9, 0.85, 0.8, 0.75], 0.99, 134)
    assert (trend, needed) == ("flat", None)


def test_summary_reached() -> None:
    assert summarize_curve([25, 50, 75, 100], [0.95, 0.98, 0.99, 0.995], 0.99, 134) == (
        "reached",
        None,
    )


def test_a_gain_within_the_spread_between_folds_is_not_an_improvement() -> None:
    counts = [25, 50, 75, 100]
    means = [0.50, 0.52, 0.53, 0.55]
    assert summarize_curve(counts, means, 0.99, 134)[0] == "improving"
    assert summarize_curve(counts, means, 0.99, 134, [0.01, 0.02, 0.02, 0.01])[0] == "improving"
    assert summarize_curve(counts, means, 0.99, 134, [0.01, 0.08, 0.02, 0.01]) == ("flat", None)
    assert summarize_curve(counts, means, 0.99, 134, [0.06, 0.01, 0.01, 0.01]) == ("flat", None)


def test_fit_needs_two_distinct_counts() -> None:
    assert fit_power_law([5, 5, 5, 5], [0.5, 0.6, 0.7, 0.8]) is None


# ---- selection -----------------------------------------------------------------------------


def entry(image_id: int, label: str, split: str) -> ImageEntry:
    return ImageEntry(
        id=image_id,
        path=f"projects/{'0' * 32}/work/{image_id:032x}.png",
        label=label,  # type: ignore[arg-type]
        split=split,  # type: ignore[arg-type]
        mask_path=None,
        source_width=512,
        source_height=512,
        content=(0, 0, 512, 512),
    )


def test_selection_drops_test_images_and_caps_deterministically() -> None:
    entries = [entry(i, "ok", "train") for i in range(1, 801)]
    entries += [entry(i, "ok", "test") for i in range(801, 901)]
    entries += [entry(i, "defect", "train") for i in range(901, 1301)]
    entries += [entry(i, "defect", "test") for i in range(1301, 1351)]
    first = select_images(entries)
    second = select_images(list(reversed(entries)))
    assert first == second
    assert len(first.ok_ids) == estimate.MAX_OK_IMAGES
    assert len(first.defect_ids) == estimate.MAX_DEFECT_IMAGES
    assert set(first.ok_ids) <= set(range(1, 801))
    assert set(first.defect_ids) <= set(range(901, 1301))
    assert list(first.ok_ids) == sorted(first.ok_ids)
    # Spread over the whole range, not just the oldest ids.
    assert max(first.ok_ids) > 700 and min(first.ok_ids) < 100


def test_selection_below_the_cap_keeps_everything() -> None:
    entries = [entry(i, "ok", "train") for i in range(1, 17)]
    entries += [entry(i, "defect", "train") for i in range(17, 21)]
    selection = select_images(entries)
    assert selection.ok_ids == tuple(range(1, 17))
    assert selection.defect_ids == tuple(range(17, 21))
    assert estimate.has_enough_data(selection)
    assert not estimate.has_enough_data(EstimateSelection(selection.ok_ids[:15], selection.defect_ids))
    assert not estimate.has_enough_data(EstimateSelection(selection.ok_ids, selection.defect_ids[:3]))


# ---- run_estimate on synthetic patch features ----------------------------------------------

@pytest.fixture(autouse=False)
def torch_module() -> object:
    return pytest.importorskip("torch")


def needs_torch(test):  # type: ignore[no-untyped-def]
    return pytest.mark.usefixtures("torch_module")(test)


def normal_patches(generator: np.random.Generator, modes: npt.NDArray[np.float32], mode: int) -> npt.NDArray[np.float16]:
    """An OK image: every patch near one of the "poses" of the product (``mode``)."""
    noise = generator.normal(0.0, 0.05, size=(PATCHES, DIM))
    return (modes[mode] + noise).astype(np.float16)


def make_patches(
    ok: int,
    defect: int,
    *,
    defect_offset: float,
    modes: int = 1,
    seed: int = 0,
) -> tuple[EstimateSelection, dict[int, npt.NDArray[np.float16]]]:
    generator = np.random.default_rng(seed)
    centres = generator.normal(0.0, 1.0, size=(modes, DIM)).astype(np.float32)
    patches: dict[int, npt.NDArray[np.float16]] = {}
    for image_id in range(1, ok + 1):
        patches[image_id] = normal_patches(generator, centres, image_id % modes)
    for index in range(defect):
        image_id = ok + 1 + index
        picture = normal_patches(generator, centres, index % modes)
        if defect_offset:
            direction = generator.normal(0.0, 1.0, DIM)
            direction /= np.linalg.norm(direction)
            picture[:4] = (picture[:4].astype(np.float32) + defect_offset * direction).astype(np.float16)
        patches[image_id] = picture
    return EstimateSelection(tuple(range(1, ok + 1)), tuple(range(ok + 1, ok + 1 + defect))), patches


def findings(result: object) -> dict[str, object]:
    return {f.code: f for f in result.findings}  # type: ignore[attr-defined]


@needs_torch
def test_clear_defects_reach_the_target_without_findings() -> None:
    selection, patches = make_patches(40, 12, defect_offset=3.0)
    result = run_estimate(selection, patches, "cpu", 0.99, 40, RecordingProgress())
    assert result.status == "done"
    assert findings(result) == {}
    assert result.score == 100
    report = result.estimate
    assert report is not None
    assert report["metric"] == "auroc"
    assert report["target"] == 0.99
    assert report["trend"] == "reached"
    assert report["ok_train_needed"] is None
    points = report["points"]
    assert [p["ok_train_images"] for p in points] == [7, 15, 22, 30]  # 40 -> folds of 10, pool 30
    assert all(p["value"] == 1.0 and p["spread"] == 0.0 for p in points)


@needs_torch
def test_defects_identical_to_ok_give_weak_separation_and_flat_trend() -> None:
    selection, patches = make_patches(40, 20, defect_offset=0.0)
    result = run_estimate(selection, patches, "cpu", 0.99, 40, RecordingProgress())
    found = findings(result)
    assert set(found) == {"estimate_below_target", "weak_separation"}
    current = result.estimate["points"][-1]["value"]  # type: ignore[index]
    assert 0.3 < current < 0.7
    permille = int(math.floor(current * 1000))
    assert found["weak_separation"].values == {"current_permille": permille}
    below = found["estimate_below_target"]
    assert below.severity == "warning"
    assert below.group == "estimate"
    assert below.values["current_permille"] == permille
    assert below.values["target_permille"] == 990
    assert below.values["ok_train_have"] == 40
    assert below.values["trend"] == 0
    assert "ok_train_needed" not in below.values
    # Noise around 0.5: the score is what little lies above one half, on the way to the target.
    assert result.score == int(math.floor(100.0 * max(0.0, current - 0.5) / 0.49 + 0.5))
    assert result.score < 20


@needs_torch
def test_more_poses_than_images_gives_a_rising_curve() -> None:
    # Every OK image shows one of 24 poses; a small bank misses poses, so held-out OK images
    # look anomalous until the bank covers them all: the AUROC rises with more images.
    selection, patches = make_patches(48, 24, defect_offset=1.2, modes=24, seed=3)
    result = run_estimate(selection, patches, "cpu", 0.999, 48, RecordingProgress())
    points = result.estimate["points"]  # type: ignore[index]
    values = [p["value"] for p in points]
    assert values[-1] > values[0]
    assert result.estimate["trend"] in ("improving", "reached")  # type: ignore[index]


@needs_torch
def test_below_target_but_improving_reports_the_needed_images(monkeypatch: pytest.MonkeyPatch) -> None:
    selection, patches = make_patches(40, 12, defect_offset=0.0)

    def fake_curve(*args: object) -> tuple[list[int], list[float], list[float]]:
        counts = [7, 15, 22, 30]
        return counts, curve(0.3, 0.5, counts), [0.01] * 4

    monkeypatch.setattr(estimate, "_learning_curve", fake_curve)
    result = run_estimate(selection, patches, "cpu", 0.99, 50, RecordingProgress())
    found = findings(result)
    assert set(found) == {"estimate_below_target"}  # 1 - 0.3/sqrt(30) = 0.945 >= 0.70
    values = found["estimate_below_target"].values
    counts = [7, 15, 22, 30]
    fit = fit_power_law(counts, curve(0.3, 0.5, counts))
    assert fit is not None
    needed = math.ceil(fit.needed(0.99))
    assert needed == pytest.approx((0.3 / 0.01) ** 2, abs=1)  # ~900 <= 20 x 50
    assert values == {
        "current_permille": int(math.floor(curve(0.3, 0.5, [30])[0] * 1000)),
        "target_permille": 990,
        "trend": 1,
        "ok_train_have": 50,
        "ok_train_needed": needed,
    }
    assert result.estimate["ok_train_needed"] == needed  # type: ignore[index]
    assert result.estimate["trend"] == "improving"  # type: ignore[index]
    # (0.945 - 0.5) / (0.99 - 0.5) of 100
    assert result.score == round(100 * (curve(0.3, 0.5, [30])[0] - 0.5) / 0.49)


@needs_torch
def test_not_enough_usable_images_skips() -> None:
    selection, patches = make_patches(16, 4, defect_offset=3.0)
    del patches[1]  # became unreadable during extraction
    result = run_estimate(selection, patches, "cpu", 0.99, 16, RecordingProgress())
    assert result.status == "skipped"
    assert result.reason == "not_enough_data"


@needs_torch
def test_estimate_is_deterministic_and_bank_is_capped(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(estimate, "MAX_BANK_PATCHES", 3000)
    selection, patches = make_patches(24, 8, defect_offset=0.6, modes=6, seed=5)
    first = run_estimate(selection, patches, "cpu", 0.99, 24, RecordingProgress())
    second = run_estimate(selection, patches, "cpu", 0.99, 24, RecordingProgress())
    assert first == second


@needs_torch
def test_cancellation_between_points() -> None:
    from licenta_ml.server.jobs import JobCancelledError

    selection, patches = make_patches(16, 4, defect_offset=3.0)
    with pytest.raises(JobCancelledError):
        run_estimate(selection, patches, "cpu", 0.99, 16, RecordingProgress(cancel_after=2))


def test_cuda_and_cpu_give_the_same_curve(torch_module: object) -> None:
    if not torch_module.cuda.is_available():  # type: ignore[attr-defined]
        pytest.skip("CUDA not available")
    selection, patches = make_patches(32, 8, defect_offset=0.8, modes=8, seed=6)
    on_cpu = run_estimate(selection, patches, "cpu", 0.99, 32, RecordingProgress())
    on_gpu = run_estimate(selection, patches, "cuda", 0.99, 32, RecordingProgress())
    cpu_values = [p["value"] for p in on_cpu.estimate["points"]]  # type: ignore[index]
    gpu_values = [p["value"] for p in on_gpu.estimate["points"]]  # type: ignore[index]
    np.testing.assert_allclose(cpu_values, gpu_values, atol=0.01)


# ---- near-duplicate groups ------------------------------------------------------------------


def test_folds_keep_every_group_together_and_stay_balanced() -> None:
    groups = [1, 1, 1, 2, 2, 3, 4, 5, 6, 7, 8, 9]
    folds = estimate.assign_folds(groups, np.random.default_rng(0))
    for group in set(groups):
        assert len({int(f) for f, g in zip(folds, groups, strict=True) if g == group}) == 1
    assert np.bincount(folds, minlength=estimate.FOLDS).tolist() == [3, 3, 3, 3]
    assert folds.tolist() == estimate.assign_folds(groups, np.random.default_rng(0)).tolist()


def test_images_without_a_group_are_groups_of_their_own() -> None:
    selection = EstimateSelection((1, 2, 3, 4), (9,), (5, 0, 5, 0))
    assert selection.groups() == (5, -2, 5, -4)
    assert EstimateSelection((1, 2), (9,)).groups() == (-1, -2)


def test_selection_keeps_the_group_of_every_ok_image() -> None:
    entries = [
        ImageEntry(id=i, path="p", label="ok", split="train", mask_path=None, source_width=512,
                   source_height=512, content=(0, 0, 512, 512), group=100 + i // 2)
        for i in range(1, 21)
    ]
    selection = select_images(entries)
    assert selection.ok_ids == tuple(range(1, 21))
    assert selection.ok_groups == tuple(100 + i // 2 for i in range(1, 21))


def test_fewer_groups_than_folds_is_not_enough_data() -> None:
    ok = tuple(range(1, 17))
    defects = tuple(range(100, 104))
    assert estimate.has_enough_data(EstimateSelection(ok, defects))
    assert estimate.has_enough_data(EstimateSelection(ok, defects, tuple([1] * 4 + [2] * 4 + [3] * 4 + [4] * 4)))
    assert not estimate.has_enough_data(EstimateSelection(ok, defects, tuple([1] * 6 + [2] * 5 + [3] * 5)))


def _paired_patches() -> dict[int, np.ndarray]:
    """40 OK pictures that are 20 pictures saved twice, and 20 "defects" drawn exactly like OK
    pictures: nothing separates the two classes, so an honest AUROC is about 0.5."""
    generator = np.random.default_rng(0)

    def picture(centre: np.ndarray) -> np.ndarray:
        return (centre + 0.05 * generator.standard_normal((1024, 128))).astype(np.float16)

    centres = [generator.standard_normal(128) for _ in range(20)]
    patches = {i + 1: picture(centres[i // 2]) for i in range(40)}
    patches.update({1000 + j: picture(generator.standard_normal(128)) for j in range(20)})
    return patches


@needs_torch
def test_copies_of_a_picture_in_other_folds_do_not_inflate_the_estimate() -> None:
    patches = _paired_patches()
    ok = tuple(range(1, 41))
    defects = tuple(range(1000, 1020))
    groups = tuple(1 + i // 2 for i in range(40))

    grouped = run_estimate(EstimateSelection(ok, defects, groups), patches, "cpu", 0.99, 40, RecordingProgress())
    value = grouped.estimate["points"][-1]["value"]  # type: ignore[index]
    assert value < 0.7
    assert "weak_separation" in findings(grouped)

    # The leak the groups remove: with each copy treated as a picture of its own, a held-out
    # picture finds its copy in the memory bank and the same data looks separable.
    ungrouped = run_estimate(EstimateSelection(ok, defects), patches, "cpu", 0.99, 40, RecordingProgress())
    assert ungrouped.estimate["points"][-1]["value"] > value + 0.15  # type: ignore[index]
