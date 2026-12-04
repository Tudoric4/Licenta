"""U-Net++ over ResNet-34: the encoder layout, the nested decoder, the ImageNet check."""

from __future__ import annotations

from pathlib import Path

import numpy as np
import pytest

torch = pytest.importorskip("torch")

from licenta_ml.models.backbone import IMAGENET_MEAN, IMAGENET_STD, read_state_dict  # noqa: E402
from licenta_ml.models.pretrained import RESNET34  # noqa: E402
from licenta_ml.models.resnet import (  # noqa: E402
    FEATURE_CHANNELS,
    HEAD_KEYS,
    ResNet34Classifier,
    ResNet34Encoder,
)
from licenta_ml.models.unetpp import DECODER_CHANNELS, NestedDecoder, UNetPlusPlus  # noqa: E402

needs_weights = pytest.mark.skipif(not RESNET34.path().is_file(), reason="ResNet-34 weights not downloaded")

LANDSCAPE = Path(r"C:\Windows\Web\Wallpaper\ThemeC\img30.jpg")
"""A Windows wallpaper: a calm lake between a wooded, snowy hill and a grassy shore."""
LANDSCAPE_CLASSES = set(range(970, 981))
"""ImageNet 970-980: alp, bubble, cliff, coral reef, geyser, lakeside, promontory, sandbar,
seashore, valley, volcano (the "geological formation" classes)."""


def test_encoder_returns_five_levels_with_strides_2_to_32() -> None:
    torch.manual_seed(0)
    features = ResNet34Encoder().eval()(torch.randn(1, 3, 128, 64))
    assert [tuple(f.shape) for f in features] == [
        (1, channels, 128 // stride, 64 // stride)
        for channels, stride in zip(FEATURE_CHANNELS, (2, 4, 8, 16, 32))
    ]


def test_encoder_layout_is_resnet34() -> None:
    state = ResNet34Encoder().state_dict()
    convs = [n for n, t in state.items() if n.endswith(".weight") and t.dim() == 4]
    # 1 stem + 2 per basic block (3+4+6+3 = 16 blocks) + 3 downsample shortcuts.
    assert len(convs) == 1 + 2 * 16 + 3
    assert tuple(state["layer4.2.conv2.weight"].shape) == (512, 512, 3, 3)
    assert tuple(state["layer2.0.downsample.0.weight"].shape) == (128, 64, 1, 1)
    assert "layer1.0.downsample.0.weight" not in state
    assert "fc.weight" not in state


def test_decoder_has_every_nested_node() -> None:
    decoder = NestedDecoder()
    expected = {f"x_{i}_{j}" for j in range(1, 5) for i in range(5 - j)}
    assert set(decoder.nodes) == expected and len(expected) == 10
    # X(0, 4) concatenates X(0, 0..3) and the upsampled X(1, 3).
    first = decoder.nodes["x_0_4"][0]
    assert first.in_channels == FEATURE_CHANNELS[0] + 3 * DECODER_CHANNELS[0] + DECODER_CHANNELS[1]
    first = decoder.nodes["x_3_1"][0]
    assert first.in_channels == FEATURE_CHANNELS[3] + FEATURE_CHANNELS[4]


def test_every_nested_node_is_used() -> None:
    torch.manual_seed(0)
    model = UNetPlusPlus(num_classes=2).eval()
    called: list[str] = []
    for name, node in model.decoder.nodes.items():
        node.register_forward_hook(lambda _m, _i, _o, name=name: called.append(name))
    model(torch.randn(1, 3, 64, 64))
    assert sorted(called) == sorted(model.decoder.nodes)


@needs_weights
def test_file_matches_the_definition_exactly() -> None:
    from safetensors import safe_open

    with safe_open(str(RESNET34.path()), framework="pt", device="cpu") as file:
        shapes = {name: tuple(file.get_slice(name).get_shape()) for name in file.keys()}  # noqa: SIM118
    model = ResNet34Classifier()
    expected = {n.removeprefix("encoder."): tuple(t.shape) for n, t in model.state_dict().items()}
    assert expected == shapes
    assert set(HEAD_KEYS) <= set(shapes)


@needs_weights
@pytest.mark.skipif(not LANDSCAPE.is_file(), reason="Windows wallpaper not available")
def test_pretrained_encoder_recognises_a_landscape() -> None:
    from PIL import Image

    network = ResNet34Classifier()
    network.load_file_state(read_state_dict(RESNET34.path()))
    network.eval()
    with Image.open(LANDSCAPE) as image:
        rgb = image.convert("RGB")
        width, height = rgb.size
        side = min(width, height)
        left, top = (width - side) // 2, (height - side) // 2
        rgb = rgb.crop((left, top, left + side, top + side)).resize((288, 288), Image.BICUBIC)
        pixels = np.asarray(rgb, dtype=np.float32) / 255.0
    x = torch.from_numpy(pixels).permute(2, 0, 1).unsqueeze(0)
    mean = torch.tensor(IMAGENET_MEAN).view(1, 3, 1, 1)
    std = torch.tensor(IMAGENET_STD).view(1, 3, 1, 1)
    with torch.inference_mode():
        top5 = network((x - mean) / std).topk(5).indices[0].tolist()
    assert top5[0] == 975  # lakeside
    assert len(LANDSCAPE_CLASSES.intersection(top5)) >= 3
