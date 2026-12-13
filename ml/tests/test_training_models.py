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
from licenta_ml.training.segtrain import SEGMENTATION_RECIPES, probability_features, segmentation_loss  # noqa: E402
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


def _loss_case() -> tuple[Any, Any]:
    """Two 8x8 pictures, three channels; class 1 on a patch of the first picture, class 2 on a
    patch of the second, a few ignored pixels."""
    torch.manual_seed(3)
    logits = torch.randn(2, 3, 8, 8)
    targets = torch.zeros(2, 8, 8, dtype=torch.long)
    targets[0, 1:4, 1:4] = 1
    targets[1, 4:7, 2:6] = 2
    targets[1, 0, 0:3] = 255
    return logits, targets


def _dice_by_hand(logits: Any, targets: Any, channel: int) -> float:
    valid = targets != 255
    probability = torch.softmax(logits, dim=1)[:, channel][valid]
    truth = (targets == channel)[valid].float()
    return float((2.0 * (probability * truth).sum() + 1.0) / ((probability + truth).sum() + 1.0))


def test_the_loss_is_cross_entropy_plus_the_mean_dice_of_the_defect_channels() -> None:
    logits, targets = _loss_case()
    cross_entropy = float(torch.nn.functional.cross_entropy(logits, targets, ignore_index=255))
    mean_dice = (_dice_by_hand(logits, targets, 1) + _dice_by_hand(logits, targets, 2)) / 2
    assert float(segmentation_loss(torch, logits, targets, 1.0)) == pytest.approx(cross_entropy + 1 - mean_dice, abs=1e-6)
    # Every defect class is in the batch: leaving absent classes out changes nothing.
    assert float(segmentation_loss(torch, logits, targets, 1.0, True)) == pytest.approx(
        cross_entropy + 1 - mean_dice, abs=1e-6
    )


def test_a_class_absent_from_the_batch_is_left_out_of_the_dice_only_when_asked() -> None:
    logits, targets = _loss_case()
    targets[targets == 2] = 0  # no picture of the batch has class 2
    cross_entropy = float(torch.nn.functional.cross_entropy(logits, targets, ignore_index=255))
    dice_1 = _dice_by_hand(logits, targets, 1)
    dice_2 = _dice_by_hand(logits, targets, 2)
    assert dice_2 < 0.5  # the plain term pays for every bit of class-2 probability
    plain = float(segmentation_loss(torch, logits, targets, 1.0))
    present = float(segmentation_loss(torch, logits, targets, 1.0, True))
    assert plain == pytest.approx(cross_entropy + 1 - (dice_1 + dice_2) / 2, abs=1e-6)
    assert present == pytest.approx(cross_entropy + 1 - dice_1, abs=1e-6)

    # The Dice part no longer pulls the absent class toward zero: its gradient on the class-2
    # logits is exactly that of the cross-entropy.
    def channel_2_gradient(present_only: bool, dice_weight: float) -> Any:
        leaf = logits.clone().requires_grad_(True)
        segmentation_loss(torch, leaf, targets, dice_weight, present_only).backward()
        return leaf.grad[:, 2] - _class_1_dice_gradient(leaf.detach(), targets, dice_weight)

    assert torch.allclose(channel_2_gradient(True, 1.0), channel_2_gradient(True, 0.0), atol=1e-7)
    assert not torch.allclose(channel_2_gradient(False, 1.0), channel_2_gradient(False, 0.0), atol=1e-7)


def _class_1_dice_gradient(logits: Any, targets: Any, dice_weight: float) -> Any:
    """Gradient, on the class-2 logits, of ``dice_weight * (1 - Dice of class 1)`` alone."""
    if dice_weight <= 0:
        return torch.zeros_like(logits[:, 2])
    leaf = logits.clone().requires_grad_(True)
    valid = (targets != 255).float()
    probability = torch.softmax(leaf, dim=1)[:, 1]
    truth = (targets == 1).float()
    dice = (2.0 * (probability * truth * valid).sum() + 1.0) / (((probability + truth) * valid).sum() + 1.0)
    (dice_weight * (1.0 - dice)).backward()
    return leaf.grad[:, 2]


def test_a_batch_of_ok_pictures_has_only_cross_entropy_when_absent_classes_are_left_out() -> None:
    logits, _ = _loss_case()
    targets = torch.zeros(2, 8, 8, dtype=torch.long)
    cross_entropy = float(torch.nn.functional.cross_entropy(logits, targets))
    assert float(segmentation_loss(torch, logits, targets, 1.0, True)) == pytest.approx(cross_entropy, abs=1e-6)
    assert float(segmentation_loss(torch, logits, targets, 1.0)) > cross_entropy + 0.5


def test_only_segformer_leaves_absent_classes_out_of_the_dice() -> None:
    assert SEGMENTATION_RECIPES["segformer"].dice_present_only is True
    assert SEGMENTATION_RECIPES["unetpp"].dice_present_only is False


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
