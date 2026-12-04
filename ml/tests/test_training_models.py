"""The training pipeline with the real model modules (PatchCore, SegFormer, U-Net++).

Unit steps run on the CPU with small inputs; the end-to-end runs need CUDA (on the CPU the
real networks at 512x512 would take minutes) and are skipped without it. The run with every
pretrained weight is skipped while a weights file is missing.
"""

from __future__ import annotations

from pathlib import Path
from typing import Any

import numpy as np
import pytest

torch = pytest.importorskip("torch")

from licenta_ml.dataset_quality import imaging  # noqa: E402
from licenta_ml.models import backbone, segmentation  # noqa: E402
from licenta_ml.training import artifacts  # noqa: E402
from licenta_ml.training.artifacts import ModelLoaders, load_bundle  # noqa: E402
from licenta_ml.training.params import TrainingParams  # noqa: E402
from licenta_ml.training.pipeline import ModelFactories, default_factories, run_training  # noqa: E402
from licenta_ml.training.segtrain import probability_features, segmentation_loss  # noqa: E402
from training_synthetic import RecordingContext, picture, small_dataset  # noqa: E402

CUDA = torch.cuda.is_available()
BACKBONE_PRESENT = backbone.file_matches(backbone.default_weights_path())


def _pretrained_available() -> bool:
    for name in segmentation.SEGMENTATION_MODELS:
        try:
            segmentation.build_segmentation_model(name, 2, pretrained=True)
        except segmentation.PretrainedUnavailableError:
            return False
    return True


ALL_PRETRAINED = BACKBONE_PRESENT and _pretrained_available()
needs_cuda = pytest.mark.skipif(not CUDA or not BACKBONE_PRESENT, reason="needs CUDA and the backbone weights")


@pytest.mark.parametrize("name", segmentation.SEGMENTATION_MODELS)
def test_real_network_trains_one_step_and_predicts(name: str) -> None:
    torch.manual_seed(0)
    network = segmentation.build_segmentation_model(name, 3, pretrained=False)
    x = torch.randn(2, 3, 64, 64)
    y = torch.zeros(2, 64, 64, dtype=torch.long)
    y[:, 20:30, 20:30] = 1
    y[1, 0:4, 0:4] = 255  # ignored pixels
    optimizer = torch.optim.AdamW(network.parameters(), lr=1e-3)
    loss = segmentation_loss(torch, network(x).float(), y, 1.0)
    loss.backward()
    optimizer.step()
    assert torch.isfinite(loss)
    network.eval()
    with torch.inference_mode():
        probabilities = torch.softmax(network(x).float(), dim=1)
    assert probabilities.shape == (2, 3, 64, 64)
    features = probability_features(torch, probabilities)
    assert features.shape == (2, 2 + 2 * 2) and np.isfinite(features).all()


@pytest.mark.skipif(not BACKBONE_PRESENT, reason="backbone weights missing")
def test_real_patchcore_fits_and_scores() -> None:
    from licenta_ml.models.patchcore import PatchCore

    device = "cuda" if CUDA else "cpu"
    model_backbone = backbone.load_backbone(device=device)
    try:
        images = [picture(i) for i in range(3)]
        model = PatchCore.fit(iter(images), model_backbone, seed=1, count=3)
        try:
            odd = picture(9).copy()
            odd[200:260, 200:260] = 250
            scores, maps = model.score([images[0], odd], model_backbone)
            assert scores.shape == (2,) and maps.ndim == 3
            assert scores[1] > scores[0]
            tensors, description = model.to_tensors()
            again = PatchCore.from_tensors(tensors, description, device)
            again.close()
        finally:
            model.close()
    finally:
        model_backbone.close()


def _factories(*, use_pretrained: bool) -> ModelFactories:
    """The real modules; without pretrained weights for the networks when asked."""
    real = default_factories()
    if use_pretrained:
        return real
    return ModelFactories(
        load_backbone=real.load_backbone,
        fit_patchcore=real.fit_patchcore,
        build_pretrained=lambda name, channels: segmentation.build_segmentation_model(name, channels, pretrained=False),
        loaders=real.loaders,
        weights_errors=real.weights_errors,
    )


def _end_to_end(tmp_path: Path, factories: ModelFactories, monkeypatch: pytest.MonkeyPatch) -> None:
    dataset = small_dataset(tmp_path)
    params = dataset.params(max_epochs=1)
    recorded: list[Any] = []
    original = artifacts.Bundle.predict

    def recording(self: Any, images: Any, check_cancelled: Any = None) -> Any:
        result = original(self, images, check_cancelled)
        recorded.extend(result)
        return result

    monkeypatch.setattr(artifacts.Bundle, "predict", recording)
    allocated_before = torch.cuda.memory_allocated()
    result = run_training(tmp_path, TrainingParams.model_validate(params), RecordingContext(), factories=factories, device="cuda")
    monkeypatch.undo()
    assert torch.cuda.memory_allocated() == allocated_before
    assert result["device"] == "cuda"
    assert result["models"]["patchcore"]["memory_patches"] >= 1
    assert result["test"]["images"] == 8

    hashes = {key: entry["sha256"] for key, entry in result["models"].items()}
    loaders: ModelLoaders = factories.loaders
    bundle = load_bundle(tmp_path, params["output_dir"], hashes, "cuda", loaders=loaders)
    try:
        test_ids = sorted(dataset.ids(split="test"))
        images = [imaging.load_work_image(tmp_path, next(i["path"] for i in dataset.images if i["id"] == t)) for t in test_ids]
        reloaded = bundle.predict(images)
    finally:
        bundle.close()
    assert len(reloaded) == len(recorded) == 8
    for before, after in zip(recorded, reloaded, strict=True):
        assert after.defect_probability == pytest.approx(before.defect_probability, abs=1e-5)
        assert after.is_defect == before.is_defect or abs(before.defect_probability - bundle.threshold) < 1e-5
        assert (after.class_map != before.class_map).mean() < 1e-3
    assert torch.cuda.memory_allocated() == allocated_before


@needs_cuda
def test_real_end_to_end_without_pretrained_networks(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    _end_to_end(tmp_path, _factories(use_pretrained=False), monkeypatch)


@needs_cuda
@pytest.mark.skipif(not ALL_PRETRAINED, reason="a pretrained weights file is missing")
def test_real_end_to_end_with_every_pretrained_weight(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    _end_to_end(tmp_path, _factories(use_pretrained=True), monkeypatch)


@pytest.mark.skipif(ALL_PRETRAINED, reason="every pretrained file is present")
def test_missing_pretrained_file_is_weights_unavailable(tmp_path: Path) -> None:
    from licenta_ml.server.jobs import JobFailedError

    dataset = small_dataset(tmp_path)
    params = dataset.params(max_epochs=1)
    with pytest.raises(JobFailedError) as caught:
        run_training(tmp_path, TrainingParams.model_validate(params), RecordingContext(), device="cuda" if CUDA else "cpu")
    assert caught.value.code == "weights_unavailable"
    assert not tmp_path.joinpath(*params["output_dir"].split("/")).exists()
