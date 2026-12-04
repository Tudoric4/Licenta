"""The segmentation entry point: interface, pretrained loading and its failures, model properties."""

from __future__ import annotations

import dataclasses
import hashlib
import json
import subprocess
import sys
from pathlib import Path
from typing import Any

import pytest

from licenta_ml.models import pretrained as registry
from licenta_ml.models import segmentation
from licenta_ml.models.segmentation import (
    SEGMENTATION_MODELS,
    PretrainedUnavailableError,
    build_segmentation_model,
    describe,
)

RESNET34_PRESENT = registry.RESNET34.path().is_file()
MIT_B0_PRESENT = registry.MIT_B0.path().is_file()


@pytest.mark.parametrize("module", ["licenta_ml.models.segmentation", "licenta_ml.models.pretrained"])
def test_import_does_not_import_torch(module: str) -> None:
    code = f"import sys, {module}; print('torch' in sys.modules)"
    completed = subprocess.run(
        [sys.executable, "-I", "-c", code], capture_output=True, text=True, timeout=120, check=False
    )
    assert completed.returncode == 0, completed.stderr
    assert completed.stdout.strip() == "False"


def test_models_list() -> None:
    assert SEGMENTATION_MODELS == ("segformer", "unetpp")


@pytest.mark.parametrize("name", SEGMENTATION_MODELS)
def test_describe_is_json_and_stable(name: str) -> None:
    first = describe(name)
    assert json.loads(json.dumps(first)) == first
    assert describe(name) == first
    assert first["input"]["mean"] == [0.485, 0.456, 0.406]
    assert first["input"]["std"] == [0.229, 0.224, 0.225]
    assert first["input"]["size_multiple"] == 32


def test_describe_names_the_pretrained_file() -> None:
    unetpp = describe("unetpp")
    assert unetpp["architecture"] == "unetplusplus" and unetpp["encoder"] == "resnet34"
    assert unetpp["pretrained"]["file"] == registry.RESNET34.file_name
    assert unetpp["pretrained"]["sha256"] == registry.RESNET34.sha256
    segformer = describe("segformer")
    assert segformer["architecture"] == "segformer-b0" and segformer["encoder"] == "mit-b0"
    assert segformer["pretrained"]["file"] == registry.MIT_B0.file_name
    assert segformer["pretrained"]["sha256"] == registry.MIT_B0.sha256
    assert "non-commercial" in segformer["pretrained"]["license"]


@pytest.mark.parametrize("name", ["", "unet", "SegFormer", None, 3])
def test_unknown_model_is_refused(name: Any) -> None:
    with pytest.raises(ValueError):
        describe(name)
    with pytest.raises(ValueError):
        build_segmentation_model(name, 2, pretrained=False)


@pytest.mark.parametrize("classes", [1, 0, -2, True, 2.0, "3"])
def test_fewer_than_two_classes_is_refused(classes: Any) -> None:
    with pytest.raises(ValueError):
        build_segmentation_model("unetpp", classes, pretrained=False)


# --- pretrained loading failures --------------------------------------------------------------


def _use_file(monkeypatch: pytest.MonkeyPatch, data: bytes, size: int | None = None) -> None:
    """Points the registry's ResNet-34 entry at a small file with the hash of ``data``."""
    entry = dataclasses.replace(
        registry.RESNET34,
        size=len(data) if size is None else size,
        sha256=hashlib.sha256(data).hexdigest(),
    )
    monkeypatch.setitem(registry.PRETRAINED_FILES, "resnet34", entry)


def _assert_unavailable(weights_dir: Path, name: str = "unetpp") -> None:
    with pytest.raises(PretrainedUnavailableError) as raised:
        build_segmentation_model(name, 2, weights_dir=weights_dir)
    message = str(raised.value)
    assert str(weights_dir) not in message and ".safetensors" not in message


@pytest.mark.parametrize("name", SEGMENTATION_MODELS)
def test_missing_file_raises(tmp_path: Path, name: str) -> None:
    _assert_unavailable(tmp_path, name)


def test_unregistered_file_raises(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.delitem(registry.PRETRAINED_FILES, "mit_b0")
    _assert_unavailable(tmp_path, "segformer")


def test_wrong_hash_raises_before_parsing(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    data = b"\0" * 4096
    _use_file(monkeypatch, data)
    (tmp_path / registry.RESNET34.file_name).write_bytes(b"\1" * 4096)
    parsed: list[Any] = []
    monkeypatch.setattr(segmentation.backbone, "read_state_dict", lambda *a, **k: parsed.append(a))
    _assert_unavailable(tmp_path)
    assert parsed == []


def test_truncated_file_raises(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    data = b"0123456789" * 100
    _use_file(monkeypatch, data)
    (tmp_path / registry.RESNET34.file_name).write_bytes(data[:-1])
    _assert_unavailable(tmp_path)


def test_right_hash_but_not_safetensors_raises(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    pytest.importorskip("torch")
    data = b"not a safetensors file" * 50
    _use_file(monkeypatch, data)
    (tmp_path / registry.RESNET34.file_name).write_bytes(data)
    _assert_unavailable(tmp_path)


def _fake_resnet_file(tmp_path: Path, monkeypatch: pytest.MonkeyPatch, edit: Any) -> dict[str, Any]:
    """A safetensors file in the timm layout from a seeded encoder, changed by ``edit``."""
    torch = pytest.importorskip("torch")
    from safetensors.torch import save_file

    from licenta_ml.models.resnet import ResNet34Classifier

    torch.manual_seed(123)
    source = ResNet34Classifier()
    state = {k.removeprefix("encoder."): v.contiguous() for k, v in source.state_dict().items()}
    edit(state)
    path = tmp_path / registry.RESNET34.file_name
    save_file(state, str(path))
    _use_file(monkeypatch, path.read_bytes())
    return state


def test_tampered_file_raises(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    _fake_resnet_file(tmp_path, monkeypatch, lambda state: None)
    path = tmp_path / registry.RESNET34.file_name
    data = bytearray(path.read_bytes())
    data[-10] ^= 0xFF
    path.write_bytes(bytes(data))
    _assert_unavailable(tmp_path)


def test_valid_file_loads_the_encoder_and_drops_only_the_head(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    torch = pytest.importorskip("torch")
    state = _fake_resnet_file(tmp_path, monkeypatch, lambda state: None)
    model = build_segmentation_model("unetpp", 3, weights_dir=tmp_path)
    assert model.training
    encoder = model.encoder.state_dict()
    assert set(encoder) == set(state) - {"fc.weight", "fc.bias"}
    for name, tensor in encoder.items():
        assert torch.equal(tensor, state[name]), name


@pytest.mark.parametrize(
    "edit",
    [
        lambda s: s.pop("layer3.1.bn2.running_var"),  # a buffer missing
        lambda s: s.pop("layer1.0.conv1.weight"),  # a parameter missing
        lambda s: s.update(extra=s["fc.bias"].clone()),  # an unexpected entry
        lambda s: s.update({"layer4.0.conv1.weight": s["layer4.0.conv1.weight"][:, :128].contiguous()}),
    ],
    ids=["missing-buffer", "missing-parameter", "unexpected-entry", "wrong-shape"],
)
def test_file_that_does_not_fit_raises(tmp_path: Path, monkeypatch: pytest.MonkeyPatch, edit: Any) -> None:
    _fake_resnet_file(tmp_path, monkeypatch, edit)
    _assert_unavailable(tmp_path)


@pytest.mark.skipif(not RESNET34_PRESENT, reason="ResNet-34 weights not downloaded")
def test_real_resnet34_file_loads_strictly() -> None:
    torch = pytest.importorskip("torch")
    from licenta_ml.models.backbone import read_state_dict

    model = build_segmentation_model("unetpp", 2)
    file_state = read_state_dict(registry.RESNET34.path())
    for name, tensor in model.encoder.state_dict().items():
        assert torch.equal(tensor, file_state[name]), name


@pytest.mark.skipif(not MIT_B0_PRESENT, reason="MiT-B0 weights not downloaded")
def test_real_mit_b0_file_loads_strictly() -> None:
    torch = pytest.importorskip("torch")
    from licenta_ml.models.backbone import read_state_dict

    model = build_segmentation_model("segformer", 2)
    file_state = read_state_dict(registry.MIT_B0.path())
    encoder = model.encoder.state_dict()
    assert len(encoder) == len(file_state) - 2  # everything but classifier.weight / .bias
    for name, tensor in encoder.items():
        assert torch.equal(tensor, file_state["segformer.encoder." + name]), name


# --- properties of the returned modules ------------------------------------------------------


def _model(name: str, classes: int = 2, seed: int = 0) -> Any:
    torch = pytest.importorskip("torch")
    torch.manual_seed(seed)
    return build_segmentation_model(name, classes, pretrained=False)


@pytest.mark.parametrize("name", SEGMENTATION_MODELS)
@pytest.mark.parametrize(("height", "width", "classes"), [(32, 32, 2), (64, 96, 4), (96, 64, 7)])
def test_output_has_input_resolution(name: str, height: int, width: int, classes: int) -> None:
    torch = pytest.importorskip("torch")
    model = _model(name, classes).eval()
    with torch.inference_mode():
        out = model(torch.randn(2, 3, height, width))
    assert tuple(out.shape) == (2, classes, height, width)
    assert out.dtype == torch.float32
    assert torch.isfinite(out).all()


@pytest.mark.parametrize("name", SEGMENTATION_MODELS)
def test_one_training_step_reaches_every_parameter(name: str) -> None:
    torch = pytest.importorskip("torch")
    model = _model(name, 3)
    optimizer = torch.optim.SGD(model.parameters(), lr=0.01)
    x = torch.randn(2, 3, 64, 64)
    target = torch.randint(0, 3, (2, 64, 64))
    before = {n: p.detach().clone() for n, p in model.named_parameters()}
    loss = torch.nn.functional.cross_entropy(model(x), target)
    loss.backward()
    for parameter_name, parameter in model.named_parameters():
        assert parameter.grad is not None, parameter_name
        assert torch.isfinite(parameter.grad).all(), parameter_name
        assert parameter.grad.abs().sum() > 0, parameter_name
    optimizer.step()
    assert all(not torch.equal(p, before[n]) for n, p in model.named_parameters())


@pytest.mark.parametrize("name", SEGMENTATION_MODELS)
def test_eval_is_deterministic_and_batch_independent(name: str) -> None:
    torch = pytest.importorskip("torch")
    model = _model(name).eval()
    x = torch.randn(3, 3, 64, 64)
    with torch.inference_mode():
        first, second, alone = model(x), model(x), model(x[1:2])
    torch.testing.assert_close(first, second, rtol=0, atol=0)
    # Untrained batch norms (running statistics 0 / 1) let activations grow large, so the
    # tolerance of a different batch size (another summation order) is relative to the scale.
    scale = first.abs().max().item()
    torch.testing.assert_close(alone, first[1:2], rtol=1e-4, atol=1e-5 * scale)


@pytest.mark.parametrize("name", SEGMENTATION_MODELS)
def test_same_seed_gives_the_same_network(name: str) -> None:
    torch = pytest.importorskip("torch")
    a, b = _model(name, seed=5).state_dict(), _model(name, seed=5).state_dict()
    assert all(torch.equal(a[k], b[k]) for k in a)
    c = _model(name, seed=6).state_dict()
    assert not all(torch.equal(a[k], c[k]) for k in a)


@pytest.mark.parametrize("name", SEGMENTATION_MODELS)
def test_state_dict_round_trips_through_safetensors(name: str, tmp_path: Path) -> None:
    torch = pytest.importorskip("torch")
    from safetensors.torch import load_file, save_file

    trained = _model(name, 3, seed=1)
    # One step so the batch-norm statistics differ from a fresh network.
    torch.nn.functional.cross_entropy(
        trained(torch.randn(2, 3, 64, 64)), torch.randint(0, 3, (2, 64, 64))
    ).backward()
    trained.eval()
    path = tmp_path / "model.safetensors"
    save_file({k: v.contiguous() for k, v in trained.state_dict().items()}, str(path))
    restored = _model(name, 3, seed=2)
    restored.load_state_dict(load_file(str(path)), strict=True)
    restored.eval()
    x = torch.randn(2, 3, 64, 64)
    with torch.inference_mode():
        torch.testing.assert_close(restored(x), trained(x), rtol=0, atol=0)


@pytest.mark.parametrize("name", SEGMENTATION_MODELS)
def test_channels_last_gives_the_same_result(name: str) -> None:
    torch = pytest.importorskip("torch")
    model = _model(name).eval()
    x = torch.randn(2, 3, 64, 64)
    with torch.inference_mode():
        reference = model(x)
        model = model.to(memory_format=torch.channels_last)
        result = model(x.contiguous(memory_format=torch.channels_last))
    scale = reference.abs().max().item()  # see test_eval_is_deterministic_and_batch_independent
    torch.testing.assert_close(result, reference, rtol=1e-4, atol=1e-5 * scale)


@pytest.mark.parametrize("name", SEGMENTATION_MODELS)
def test_mixed_precision_step_on_cuda(name: str) -> None:
    torch = pytest.importorskip("torch")
    if not torch.cuda.is_available():
        pytest.skip("CUDA not available")
    model = _model(name).cuda().to(memory_format=torch.channels_last)
    try:
        x = torch.randn(2, 3, 64, 64, device="cuda").contiguous(memory_format=torch.channels_last)
        target = torch.randint(0, 2, (2, 64, 64), device="cuda")
        with torch.autocast(device_type="cuda", dtype=torch.float16):
            out = model(x)
            loss = torch.nn.functional.cross_entropy(out, target)
        assert out.dtype == torch.float32 and tuple(out.shape) == (2, 2, 64, 64)
        loss.backward()
        assert all(torch.isfinite(p.grad).all() for p in model.parameters())
    finally:
        del model
        torch.cuda.empty_cache()
