"""PatchCore: detection on easy synthetic data, determinism, caps, save/load, validation of
untrusted tensors, cancellation and memory release, lifetime, and the MVTec tool's reading."""

from __future__ import annotations

import dataclasses
import json
import math
import subprocess
import sys
from collections.abc import Callable
from pathlib import Path
from typing import Any

import numpy as np
import numpy.typing as npt
import pytest
from PIL import Image

from licenta_ml.dataset_quality.estimate import auroc
from licenta_ml.models import patchcore
from licenta_ml.models.backbone import default_weights_path
from licenta_ml.models.patchcore import (
    DEFAULT_CONFIG,
    HARD_MAX_MEMORY_PATCHES,
    PatchCore,
    PatchCoreConfig,
    _CandidatePool,
)
from patchcore_synthetic import TinyBackbone, anomalous_picture, normal_picture

torch = pytest.importorskip("torch")

CONFIG = PatchCoreConfig(
    input_size=64,
    coreset_ratio=0.25,
    max_memory_patches=400,
    max_candidate_patches=1_000,
    projection_dim=8,
    neighbours=3,
    batch_size=4,
)
"""64 px -> an 8x8 grid: 64 patches per picture."""
TRAIN = 12


class Cancelled(Exception):
    pass


def train_pictures(count: int = TRAIN, offset: int = 0) -> list[npt.NDArray[np.uint8]]:
    return [normal_picture(offset + i) for i in range(count)]


def fit(seed: int = 0, config: PatchCoreConfig = CONFIG, **kwargs: Any) -> PatchCore:
    return PatchCore.fit(iter(train_pictures()), TinyBackbone(), seed=seed, config=config, **kwargs)


@pytest.fixture(scope="module")
def model() -> Any:
    fitted = fit()
    yield fitted
    fitted.close()


# ---- detection -----------------------------------------------------------------------------


def test_anomalies_score_higher_and_maps_point_at_them(model: PatchCore) -> None:
    normals = [normal_picture(500 + i) for i in range(8)]
    anomalies = [anomalous_picture(i) for i in range(8)]
    scores, maps = model.score(normals + [a for a, _ in anomalies], TinyBackbone())
    assert scores.dtype == np.float32 and scores.shape == (16,)
    assert maps.dtype == np.float32 and maps.shape == (16, 8, 8)
    assert np.isfinite(scores).all() and (scores >= 0).all()
    assert auroc(scores[:8], scores[8:]) == 1.0
    cell = 128 / 8
    for index, (_, (cy, cx)) in enumerate(anomalies):
        y, x = np.unravel_index(int(np.argmax(maps[8 + index])), (8, 8))
        assert abs((y + 0.5) * cell - cy) <= 2 * cell and abs((x + 0.5) * cell - cx) <= 2 * cell


def test_score_matches_a_reference_implementation(model: PatchCore) -> None:
    """Nearest-neighbour distances and the paper's re-weighting, recomputed with NumPy."""
    pictures = [normal_picture(700), anomalous_picture(3)[0]]
    scores, maps = model.score(pictures, TinyBackbone())
    tensors, _ = model.to_tensors()
    bank = tensors["memory_bank"].float().numpy().astype(np.float64)
    features = patchcore.patch_features(pictures, TinyBackbone(), CONFIG.input_size).astype(np.float64)
    for index, patches in enumerate(features):
        distances = np.sqrt(((patches[:, None, :] - bank[None, :, :]) ** 2).sum(axis=2))
        nearest = distances.min(axis=1)
        np.testing.assert_allclose(maps[index].ravel(), nearest, rtol=1e-4, atol=1e-4)
        worst = int(np.argmax(nearest))
        star = int(np.argmin(distances[worst]))
        to_star = np.sqrt(((bank - bank[star]) ** 2).sum(axis=1))
        to_star[star] = -1.0
        support = np.argsort(to_star, kind="stable")[: CONFIG.neighbours]
        assert support[0] == star
        support_distances = distances[worst, support]
        softmax = np.exp(support_distances - support_distances.max())
        weight = 1.0 - softmax[0] / softmax.sum()
        assert scores[index] == pytest.approx(weight * nearest[worst], rel=1e-4, abs=1e-5)


def test_single_neighbour_means_no_reweighting() -> None:
    config = dataclasses.replace(CONFIG, neighbours=1)
    fitted = fit(config=config)
    try:
        scores, maps = fitted.score([anomalous_picture(1)[0]], TinyBackbone())
        assert scores[0] == pytest.approx(float(maps[0].max()))
    finally:
        fitted.close()


# ---- determinism ---------------------------------------------------------------------------


def test_same_seed_gives_the_same_bank_and_scores(model: PatchCore) -> None:
    again = fit(seed=0)
    try:
        first, _ = model.to_tensors()
        second, _ = again.to_tensors()
        assert torch.equal(first["memory_bank"], second["memory_bank"])
        pictures = [anomalous_picture(2)[0], normal_picture(900)]
        np.testing.assert_array_equal(model.score(pictures, TinyBackbone())[0], again.score(pictures, TinyBackbone())[0])
    finally:
        again.close()


def test_a_different_seed_changes_the_coreset(model: PatchCore) -> None:
    other = fit(seed=1)
    try:
        assert other.memory_patches == model.memory_patches
        assert not torch.equal(other.to_tensors()[0]["memory_bank"], model.to_tensors()[0]["memory_bank"])
    finally:
        other.close()


def test_coreset_is_greedy_k_center() -> None:
    """On points of a line (still a line after the linear projection): the second pick is an
    end, and the picks cover the line within twice the optimal radius (the k-center bound)."""
    candidates = np.zeros((101, 8), dtype=np.float16)
    candidates[:, 0] = np.arange(101) / 10
    points = np.arange(101)
    for seed in range(5):
        chosen = patchcore._greedy_coreset(torch, candidates, 3, 8, seed, "cpu", lambda: None, lambda f: None)
        assert len(chosen) == 3 and (np.diff(chosen) > 0).all()
        assert 0 in chosen or 100 in chosen
        radius = np.abs(points[:, None] - chosen[None, :]).min(axis=1).max()
        assert radius <= 2 * 100 / 6 + 1


# ---- caps ----------------------------------------------------------------------------------


def test_memory_bank_follows_the_ratio_and_the_cap() -> None:
    by_ratio = fit(config=dataclasses.replace(CONFIG, coreset_ratio=0.1))
    capped = fit(config=dataclasses.replace(CONFIG, coreset_ratio=1.0, max_memory_patches=50))
    try:
        assert by_ratio.memory_patches == math.ceil(0.1 * TRAIN * 64)
        assert capped.memory_patches == 50
    finally:
        by_ratio.close()
        capped.close()


@pytest.mark.parametrize("count", [None, 40])
def test_candidate_pool_stays_within_its_cap(count: int | None) -> None:
    pool = _CandidatePool(1_000, seed=0, count=count)
    generator = np.random.default_rng(0)
    peak = 0
    for _ in range(40):
        pool.add(generator.standard_normal((64, 4)).astype(np.float16))
        peak = max(peak, pool.total)
    assert peak <= 1_000 + 64
    assert pool.total <= 1_000
    sizes = {chunk.shape[0] for chunk in pool._chunks}
    assert len(sizes) == 1  # every picture keeps the same number of patches
    if count is not None:
        assert pool.total == 1_000  # known count: the whole budget from the first picture
    taken = pool.take()
    assert taken.shape == (sum(sizes) * 40 // len(sizes), 4) and pool.total == 0


def test_candidate_pool_keeps_a_random_subset_of_each_picture() -> None:
    pool = _CandidatePool(1_000, seed=3, count=100)
    rows = np.arange(64, dtype=np.float16)[:, None].repeat(2, axis=1)
    pool.add(rows)
    kept = pool.take()[:, 0]
    assert kept.shape == (10,) and len(set(kept.tolist())) == 10
    assert kept.tolist() != list(range(10))  # not simply the first patches of the picture


def test_fit_with_more_pictures_than_the_pool_holds() -> None:
    config = dataclasses.replace(CONFIG, coreset_ratio=1.0, max_memory_patches=HARD_MAX_MEMORY_PATCHES)
    fitted = PatchCore.fit((normal_picture(i) for i in range(40)), TinyBackbone(), seed=0, config=config)
    try:
        assert fitted.memory_patches <= 1_000
    finally:
        fitted.close()


@pytest.mark.parametrize(
    "change",
    [
        {"input_size": 72},
        {"input_size": 48},
        {"input_size": 528},
        {"input_size": 320.0},
        {"coreset_ratio": 0.0},
        {"coreset_ratio": 1},
        {"max_memory_patches": HARD_MAX_MEMORY_PATCHES + 1},
        {"max_memory_patches": 0},
        {"max_candidate_patches": 999},
        {"projection_dim": 4},
        {"neighbours": 0},
        {"batch_size": True},
    ],
)
def test_config_limits(change: dict[str, Any]) -> None:
    with pytest.raises(ValueError):
        dataclasses.replace(DEFAULT_CONFIG, **change)


def test_default_config_bounds_the_file() -> None:
    assert DEFAULT_CONFIG.max_memory_patches * 1536 * 2 < 150 * 1024 * 1024
    assert DEFAULT_CONFIG.max_candidate_patches * 1536 * 2 < 600 * 1024 * 1024


# ---- save / load ---------------------------------------------------------------------------


def test_save_and_load_give_identical_scores(model: PatchCore, tmp_path: Path) -> None:
    from safetensors.torch import load_file, save_file

    tensors, description = model.to_tensors()
    assert tensors["memory_bank"].dtype == torch.float16
    path = tmp_path / "patchcore.safetensors"
    save_file(tensors, str(path))
    text = json.dumps(description)
    loaded = PatchCore.from_tensors(load_file(str(path)), json.loads(text), "cpu")
    try:
        assert loaded.memory_patches == model.memory_patches
        assert loaded.config == model.config
        pictures = [normal_picture(800), anomalous_picture(5)[0], normal_picture(801)]
        first = model.score(pictures, TinyBackbone())
        second = loaded.score(pictures, TinyBackbone())
        np.testing.assert_array_equal(first[0], second[0])
        np.testing.assert_array_equal(first[1], second[1])
    finally:
        loaded.close()


def _mutations() -> list[tuple[str, Callable[[dict[str, Any], dict[str, Any]], None]]]:
    def setitem(target: str, key: str, value: Any) -> Callable[[dict[str, Any], dict[str, Any]], None]:
        def apply(tensors: dict[str, Any], description: dict[str, Any]) -> None:
            (tensors if target == "t" else description)[key] = value
        return apply

    def bank(change: Callable[[Any], Any]) -> Callable[[dict[str, Any], dict[str, Any]], None]:
        def apply(tensors: dict[str, Any], description: dict[str, Any]) -> None:
            tensors["memory_bank"] = change(tensors["memory_bank"])
        return apply

    def config(key: str, value: Any) -> Callable[[dict[str, Any], dict[str, Any]], None]:
        def apply(tensors: dict[str, Any], description: dict[str, Any]) -> None:
            description["config"] = {**description["config"], key: value}
        return apply

    def nan(b: Any) -> Any:
        b = b.clone()
        b[0, 0] = float("nan")
        return b

    def inf(b: Any) -> Any:
        b = b.clone()
        b[-1, -1] = float("inf")
        return b

    return [
        ("extra tensor", setitem("t", "projection", torch.zeros(2))),
        ("missing tensor", lambda t, d: t.pop("memory_bank")),
        ("float32 bank", bank(lambda b: b.float())),
        ("bfloat16 bank", bank(lambda b: b.to(torch.bfloat16))),
        ("1-d bank", bank(lambda b: b.flatten())),
        ("fewer rows", bank(lambda b: b[:-1].clone())),
        ("wider rows", bank(lambda b: torch.cat((b, b[:, :1]), dim=1))),
        ("nan", bank(nan)),
        ("inf", bank(inf)),
        ("numpy bank", bank(lambda b: b.numpy())),
        ("format", setitem("d", "format", "something.else")),
        ("version 2", setitem("d", "format_version", 2)),
        ("version bool", setitem("d", "format_version", True)),
        ("version text", setitem("d", "format_version", "1")),
        ("extra key", setitem("d", "extra", 1)),
        ("missing key", lambda t, d: d.pop("grid")),
        ("grid", setitem("d", "grid", 9)),
        ("feature dim 0", setitem("d", "feature_dim", 0)),
        ("feature dim float", setitem("d", "feature_dim", 22.0)),
        ("memory patches above the cap", setitem("d", "memory_patches", 10_000)),
        ("memory patches 0", setitem("d", "memory_patches", 0)),
        ("config not a mapping", setitem("d", "config", [1, 2])),
        ("config extra key", config("dropout", 0.1)),
        ("config input size", config("input_size", 65)),
        ("config ratio int", config("coreset_ratio", 1)),
        ("config cap too big", config("max_memory_patches", HARD_MAX_MEMORY_PATCHES + 1)),
        ("config neighbours text", config("neighbours", "9")),
    ]


@pytest.mark.parametrize(("name", "mutate"), _mutations(), ids=[name for name, _ in _mutations()])
def test_invalid_files_are_rejected(model: PatchCore, name: str, mutate: Callable[..., None]) -> None:
    tensors, description = model.to_tensors()
    tensors = dict(tensors)
    description = json.loads(json.dumps(description))
    mutate(tensors, description)
    with pytest.raises(ValueError):
        PatchCore.from_tensors(tensors, description, "cpu")


def test_unknown_device_and_non_mapping_rejected(model: PatchCore) -> None:
    tensors, description = model.to_tensors()
    with pytest.raises(ValueError):
        PatchCore.from_tensors(tensors, description, "mps")
    with pytest.raises(ValueError):
        PatchCore.from_tensors(tensors, [description], "cpu")  # type: ignore[arg-type]
    with pytest.raises(ValueError):
        PatchCore.from_tensors([tensors["memory_bank"]], description, "cpu")  # type: ignore[arg-type]


# ---- progress, cancellation, memory --------------------------------------------------------


@pytest.mark.parametrize("count", [TRAIN, None])
def test_progress_is_monotonic_from_0_to_1(count: int | None) -> None:
    values: list[float] = []
    fitted = fit(count=count, progress=values.append)
    fitted.close()
    assert values[0] == 0.0 and values[-1] == 1.0
    assert all(b > a for a, b in zip(values, values[1:]))
    if count is not None:
        assert len(values) > 3  # extraction progress, not only the end


def _cancel_after(calls: int) -> tuple[Callable[[], None], list[int]]:
    seen = [0]

    def check() -> None:
        seen[0] += 1
        if seen[0] > calls:
            raise Cancelled()

    return check, seen


@pytest.mark.parametrize("calls", [0, 1, 3])
def test_cancellation_during_extraction(calls: int) -> None:
    backbone = TinyBackbone()
    check, _ = _cancel_after(calls)
    consumed = []

    def pictures() -> Any:
        for index, picture in enumerate(train_pictures()):
            consumed.append(index)
            yield picture

    with pytest.raises(Cancelled):
        PatchCore.fit(pictures(), backbone, seed=0, config=CONFIG, check_cancelled=check)
    assert backbone.calls == calls  # checked before every batch
    assert len(consumed) <= (calls + 1) * CONFIG.batch_size


def test_cancellation_during_the_coreset(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(patchcore, "_CORESET_CHECK_EVERY", 8)
    batches = math.ceil(TRAIN / CONFIG.batch_size)
    check, seen = _cancel_after(batches + 2)
    values: list[float] = []
    with pytest.raises(Cancelled):
        fit(check_cancelled=check, progress=values.append, count=TRAIN)
    assert seen[0] == batches + 3
    assert values[-1] < 1.0


@pytest.mark.skipif(not torch.cuda.is_available(), reason="needs CUDA")
@pytest.mark.parametrize("where", ["extraction", "coreset"])
def test_cancellation_releases_gpu_memory(monkeypatch: pytest.MonkeyPatch, where: str) -> None:
    monkeypatch.setattr(patchcore, "_CORESET_CHECK_EVERY", 8)
    backbone = TinyBackbone("cuda")
    torch.cuda.synchronize()
    baseline = torch.cuda.memory_allocated()
    check, _ = _cancel_after(1 if where == "extraction" else math.ceil(TRAIN / CONFIG.batch_size) + 2)
    with pytest.raises(Cancelled) as raised:
        PatchCore.fit(iter(train_pictures()), backbone, seed=0, config=CONFIG, check_cancelled=check)
    # The exception (and its traceback) is still alive here: the memory must already be free.
    assert raised.value is not None
    assert torch.cuda.memory_allocated() == baseline


@pytest.mark.skipif(not torch.cuda.is_available(), reason="needs CUDA")
def test_close_releases_gpu_memory() -> None:
    backbone = TinyBackbone("cuda")
    torch.cuda.synchronize()
    baseline = torch.cuda.memory_allocated()
    fitted = PatchCore.fit(iter(train_pictures()), backbone, seed=0, config=CONFIG)
    scores, _ = fitted.score([anomalous_picture(0)[0]], backbone)
    assert np.isfinite(scores).all()
    assert torch.cuda.memory_allocated() > baseline
    fitted.close()
    assert torch.cuda.memory_allocated() == baseline


def test_an_error_in_the_backbone_propagates() -> None:
    class Broken(TinyBackbone):
        def features(self, batch: Any) -> tuple[Any, Any]:
            raise RuntimeError("out of memory")

    with pytest.raises(RuntimeError):
        PatchCore.fit(iter(train_pictures()), Broken(), seed=0, config=CONFIG)


# ---- lifetime and input checks -------------------------------------------------------------


def test_no_unfitted_model_and_no_empty_fit() -> None:
    with pytest.raises(TypeError):
        PatchCore()  # type: ignore[call-arg]
    with pytest.raises(ValueError):
        PatchCore.fit(iter([]), TinyBackbone(), seed=0, config=CONFIG)


def test_use_after_close_fails_cleanly() -> None:
    fitted = fit()
    fitted.close()
    fitted.close()  # idempotent
    assert fitted.closed
    with pytest.raises(RuntimeError):
        fitted.score([normal_picture(0)], TinyBackbone())
    with pytest.raises(RuntimeError):
        fitted.to_tensors()
    with pytest.raises(RuntimeError):
        _ = fitted.memory_patches


@pytest.mark.parametrize(
    "picture",
    [
        np.zeros((64, 64), dtype=np.uint8),
        np.zeros((64, 64, 4), dtype=np.uint8),
        np.zeros((64, 64, 3), dtype=np.float32),
        np.zeros((8, 64, 3), dtype=np.uint8),
        [[0, 0, 0]],
    ],
    ids=["gray", "rgba", "float", "tiny", "list"],
)
def test_invalid_pictures_are_rejected(model: PatchCore, picture: Any) -> None:
    with pytest.raises(ValueError):
        PatchCore.fit(iter([normal_picture(0), picture]), TinyBackbone(), seed=0, config=CONFIG)
    with pytest.raises(ValueError):
        model.score([picture], TinyBackbone())


def test_invalid_seed_or_count() -> None:
    for seed in (-1, 1.0, True):
        with pytest.raises(ValueError):
            PatchCore.fit(iter(train_pictures()), TinyBackbone(), seed=seed, config=CONFIG)  # type: ignore[arg-type]
    with pytest.raises(ValueError):
        PatchCore.fit(iter(train_pictures()), TinyBackbone(), seed=0, config=CONFIG, count=0)


def test_backbone_on_another_device_is_refused(model: PatchCore) -> None:
    other = TinyBackbone()
    other.device = "cuda"
    with pytest.raises(ValueError):
        model.score([normal_picture(0)], other)


def test_pictures_of_any_size_are_resized(model: PatchCore) -> None:
    scores, maps = model.score([normal_picture(0, size=64), normal_picture(0, size=200)], TinyBackbone())
    assert maps.shape == (2, 8, 8) and np.isfinite(scores).all()


def test_importing_does_not_import_torch() -> None:
    code = (
        "import sys, licenta_ml.models.patchcore, licenta_ml.tools.validate_patchcore; "
        "print('torch' in sys.modules)"
    )
    completed = subprocess.run(
        [sys.executable, "-I", "-c", code], capture_output=True, text=True, timeout=120, check=False
    )
    assert completed.returncode == 0, completed.stderr
    assert completed.stdout.strip() == "False"


# ---- real backbone -------------------------------------------------------------------------


@pytest.mark.skipif(not default_weights_path().is_file(), reason="backbone weights not downloaded")
def test_real_backbone_separates_blobs() -> None:
    from deep_synthetic import add_blob, texture
    from licenta_ml.models.backbone import load_backbone

    backbone = load_backbone(device="cpu")
    config = PatchCoreConfig(input_size=128, batch_size=4, max_memory_patches=2_000)
    try:
        fitted = PatchCore.fit(
            (texture(i, variation=0.3) for i in range(6)), backbone, seed=0, config=config, count=6
        )
        try:
            normals = [texture(100 + i, variation=0.3) for i in range(3)]
            blobs = [add_blob(texture(200 + i, variation=0.3), i, radius=40) for i in range(3)]
            scores, maps = fitted.score(normals + blobs, backbone)
            assert maps.shape == (6, 16, 16)
            assert fitted.feature_dim == 512 + 1024
            assert auroc(scores[:3], scores[3:]) == 1.0
            tensors, description = fitted.to_tensors()
            reloaded = PatchCore.from_tensors(tensors, description, "cpu")
            np.testing.assert_array_equal(reloaded.score(normals[:1], backbone)[0], scores[:1])
            reloaded.close()
        finally:
            fitted.close()
    finally:
        backbone.close()


# ---- the MVTec validation tool -------------------------------------------------------------


def test_tool_reads_pictures_in_both_geometries(tmp_path: Path) -> None:
    from licenta_ml.tools import validate_patchcore as tool

    path = tmp_path / "wide.png"
    Image.fromarray(np.full((100, 200), 200, dtype=np.uint8), mode="L").save(path)
    app = tool.read_picture(path, "app")
    assert app.shape == (512, 512, 3) and app.dtype == np.uint8
    assert app[0, 0].tolist() == [0, 0, 0] and app[256, 256].tolist() == [200, 200, 200]  # black bands
    paper = tool.read_picture(path, "paper")
    assert paper.shape == (224, 224, 3)
    (tmp_path / "fake.png").write_bytes(b"not a png")
    with pytest.raises(Exception):  # noqa: B017 (Pillow raises its own error types)
        tool.read_picture(tmp_path / "fake.png", "app")


def test_tool_stays_inside_the_root(tmp_path: Path) -> None:
    from licenta_ml.tools import validate_patchcore as tool

    (tmp_path / "root" / "bottle").mkdir(parents=True)
    (tmp_path / "outside").mkdir()
    root = (tmp_path / "root").resolve()
    assert tool._resolve_inside(root, "bottle") == root / "bottle"
    for name in ("..", "../outside", "Bottle", "a/b", ""):
        with pytest.raises((ValueError, OSError)):
            tool._resolve_inside(root, name)
