"""The backbone: lazy torch import, weights verification, the network definition."""

from __future__ import annotations

import hashlib
import subprocess
import sys
from pathlib import Path

import numpy as np
import pytest

from licenta_ml.models import backbone
from licenta_ml.models.backbone import (
    WEIGHTS_FILE_NAME,
    BackboneUnavailableError,
    default_weights_path,
    file_matches,
    load_backbone,
)

WEIGHTS = default_weights_path()
needs_weights = pytest.mark.skipif(not WEIGHTS.is_file(), reason="backbone weights not downloaded")


@pytest.mark.parametrize(
    "module",
    [
        "licenta_ml.models.backbone",
        "licenta_ml.dataset_quality.features",
        "licenta_ml.dataset_quality.diversity",
        "licenta_ml.dataset_quality.estimate",
        "licenta_ml.dataset_quality.deep",
        "licenta_ml.tools.fetch_weights",
    ],
)
def test_import_does_not_import_torch(module: str) -> None:
    code = f"import sys, {module}; print('torch' in sys.modules)"
    completed = subprocess.run(
        [sys.executable, "-I", "-c", code], capture_output=True, text=True, timeout=120, check=False
    )
    assert completed.returncode == 0, completed.stderr
    assert completed.stdout.strip() == "False"


def test_default_weights_dir_is_next_to_the_package() -> None:
    import licenta_ml

    package = Path(licenta_ml.__file__).resolve().parent
    assert default_weights_path() == package.parent / "weights" / WEIGHTS_FILE_NAME


def test_file_matches_checks_size_then_hash(tmp_path: Path) -> None:
    data = b"weights" * 1000
    path = tmp_path / "w.safetensors"
    path.write_bytes(data)
    digest = hashlib.sha256(data).hexdigest()
    assert file_matches(path, len(data), digest)
    assert not file_matches(path, len(data) + 1, digest)
    assert not file_matches(path, len(data), "0" * 64)
    assert not file_matches(tmp_path / "missing", len(data), digest)
    assert not file_matches(tmp_path, len(data), digest)  # a directory


def test_missing_file_is_backbone_unavailable(tmp_path: Path) -> None:
    with pytest.raises(BackboneUnavailableError) as raised:
        load_backbone(tmp_path / WEIGHTS_FILE_NAME)
    assert str(tmp_path) not in str(raised.value)
    assert WEIGHTS_FILE_NAME not in str(raised.value)


def test_wrong_hash_is_backbone_unavailable_before_parsing(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    path = tmp_path / WEIGHTS_FILE_NAME
    path.write_bytes(b"\0" * 4096)
    parsed: list[Path] = []
    monkeypatch.setattr(backbone, "read_state_dict", lambda p, keep=None: parsed.append(p))
    with pytest.raises(BackboneUnavailableError) as raised:
        load_backbone(path, expected_size=4096)
    assert parsed == []  # never handed to the parser
    assert str(tmp_path) not in str(raised.value)


def test_right_hash_but_not_safetensors_is_backbone_unavailable(tmp_path: Path) -> None:
    pytest.importorskip("torch")
    data = b"not a safetensors file, but the hash matches" * 10
    path = tmp_path / WEIGHTS_FILE_NAME
    path.write_bytes(data)
    with pytest.raises(BackboneUnavailableError):
        load_backbone(path, expected_size=len(data), expected_sha256=hashlib.sha256(data).hexdigest())


def test_no_pickle_loader_is_used() -> None:
    source = Path(backbone.__file__).read_text(encoding="utf-8")
    assert "torch.load" not in source
    assert "pickle" not in source.replace("never pickle", "")


@needs_weights
def test_definition_matches_every_tensor_of_the_file() -> None:
    torch = pytest.importorskip("torch")
    from safetensors import safe_open

    from licenta_ml.models.wide_resnet import WideResNet50

    full = WideResNet50(layers=4, classifier=True)
    with safe_open(str(WEIGHTS), framework="pt", device="cpu") as file:
        names = set(file.keys())
        shapes = {name: tuple(file.get_slice(name).get_shape()) for name in names}
    expected = {name: tuple(t.shape) for name, t in full.state_dict().items()}
    assert len(names) == 320
    assert expected == shapes
    trunk = WideResNet50(layers=3)
    kept = {n for n in names if not n.startswith(("layer4.", "fc."))}
    assert set(trunk.state_dict()) == kept
    del torch


@needs_weights
def test_loaded_backbone_is_in_eval_mode_and_gives_expected_shapes() -> None:
    torch = pytest.importorskip("torch")
    model = load_backbone(device="cpu")
    try:
        assert not model._network.training
        assert all(not p.requires_grad for p in model._network.parameters())
        batch = torch.rand(2, 3, 256, 256)
        feature2, feature3 = model.features(batch)
        assert tuple(feature2.shape) == (2, 512, 32, 32)
        assert tuple(feature3.shape) == (2, 1024, 16, 16)
        # Eval mode uses the stored statistics: one image alone gives the same result as in a batch.
        alone2, alone3 = model.features(batch[:1])
        torch.testing.assert_close(alone3, feature3[:1], atol=1e-4, rtol=1e-4)
    finally:
        model.close()
    assert model.closed
    with pytest.raises(RuntimeError):
        model.features(batch)


@needs_weights
def test_gpu_and_cpu_embeddings_agree() -> None:
    torch = pytest.importorskip("torch")
    if not torch.cuda.is_available():
        pytest.skip("CUDA not available")
    from deep_synthetic import scene
    from licenta_ml.dataset_quality.features import BackboneExtractor

    pictures = [scene(i) for i in range(4)]
    results = {}
    for device in ("cpu", "cuda"):
        extractor = BackboneExtractor.create(device=device)
        try:
            results[device] = extractor.extract(pictures, [True, False, True, False])
        finally:
            extractor.close()
    cpu_embeddings, cpu_patches = results["cpu"]
    gpu_embeddings, gpu_patches = results["cuda"]
    cosine = (cpu_embeddings * gpu_embeddings).sum(axis=1)
    assert (cosine > 0.999).all()
    for index in (0, 2):
        a = cpu_patches[index].astype(np.float32)
        b = gpu_patches[index].astype(np.float32)
        assert np.linalg.norm(a - b) / np.linalg.norm(a) < 0.02


@needs_weights
def test_close_returns_gpu_memory() -> None:
    torch = pytest.importorskip("torch")
    if not torch.cuda.is_available():
        pytest.skip("CUDA not available")
    torch.cuda.synchronize()
    before = torch.cuda.memory_allocated()
    model = load_backbone(device="cuda")
    assert model.device == "cuda"
    assert torch.cuda.memory_allocated() > before + 80 * 1024 * 1024  # layers 1-3: ~97 MiB
    model.features(torch.rand(2, 3, 256, 256, device="cuda"))
    model.close()
    torch.cuda.synchronize()
    assert torch.cuda.memory_allocated() == before
