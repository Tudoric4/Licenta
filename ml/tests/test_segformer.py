"""SegFormer-B0: the MiT-B0 encoder layout and the all-MLP head."""

from __future__ import annotations

from pathlib import Path

import numpy as np
import pytest

torch = pytest.importorskip("torch")

from licenta_ml.models.backbone import IMAGENET_MEAN, IMAGENET_STD, read_state_dict  # noqa: E402
from licenta_ml.models.pretrained import MIT_B0  # noqa: E402

from licenta_ml.models.mit import (  # noqa: E402
    DEPTHS,
    EMBED_DIMS,
    FILE_PREFIX,
    HEAD_KEYS,
    MiTB0,
    MiTB0Classifier,
)
from licenta_ml.models.segformer import DECODER_DIM, SegFormerB0  # noqa: E402

# Names and shapes of the published MiT-B0 ImageNet file (nvidia/mit-b0, Hugging Face layout):
# 192 encoder tensors under "segformer.encoder." plus the 1000-class classifier.
EXPECTED_SHAPES = {
    "patch_embeddings.0.proj.weight": (32, 3, 7, 7),
    "patch_embeddings.1.proj.weight": (64, 32, 3, 3),
    "patch_embeddings.2.proj.weight": (160, 64, 3, 3),
    "patch_embeddings.3.proj.weight": (256, 160, 3, 3),
    "patch_embeddings.3.layer_norm.bias": (256,),
    "block.0.0.attention.self.sr.weight": (32, 32, 8, 8),
    "block.1.1.attention.self.sr.weight": (64, 64, 4, 4),
    "block.2.0.attention.self.sr.weight": (160, 160, 2, 2),
    "block.2.0.attention.self.layer_norm.weight": (160,),
    "block.3.1.attention.self.query.weight": (256, 256),
    "block.3.0.attention.output.dense.weight": (256, 256),
    "block.0.1.mlp.dense1.weight": (128, 32),
    "block.2.1.mlp.dwconv.dwconv.weight": (640, 1, 3, 3),
    "block.1.0.mlp.dense2.weight": (64, 256),
    "block.0.0.layer_norm_1.weight": (32,),
    "block.3.1.layer_norm_2.bias": (256,),
    "layer_norm.2.weight": (160,),
}


def test_encoder_layout_matches_the_published_file() -> None:
    state = MiTB0().state_dict()
    assert len(state) == 192
    for name, shape in EXPECTED_SHAPES.items():
        assert tuple(state[name].shape) == shape, name
    # The last stage has no spatial reduction (sr_ratio 1): no sr convolution, no extra norm.
    assert not any(name.startswith("block.3.") and ".self.sr." in name for name in state)
    assert not any(name.startswith("block.3.") and ".self.layer_norm." in name for name in state)
    assert sum(1 for name in state if name.endswith("mlp.dwconv.dwconv.weight")) == sum(DEPTHS)


def test_classifier_wrapper_loads_a_file_layout_strictly() -> None:
    torch.manual_seed(0)
    source = MiTB0Classifier()
    file_state = {FILE_PREFIX + k: v for k, v in source.encoder.state_dict().items()}
    file_state.update({"classifier." + k: v for k, v in source.classifier.state_dict().items()})
    assert set(HEAD_KEYS) <= set(file_state)
    target = MiTB0Classifier()
    target.load_file_state(file_state)
    source.eval()
    target.eval()
    x = torch.randn(1, 3, 64, 64)
    torch.testing.assert_close(target(x), source(x))
    del file_state[FILE_PREFIX + "layer_norm.3.bias"]
    with pytest.raises(RuntimeError):
        MiTB0Classifier().load_file_state(file_state)


def test_stage_maps_have_strides_4_to_32() -> None:
    torch.manual_seed(0)
    features = MiTB0().eval()(torch.randn(1, 3, 128, 96))
    assert [tuple(f.shape) for f in features] == [
        (1, EMBED_DIMS[0], 32, 24),
        (1, EMBED_DIMS[1], 16, 12),
        (1, EMBED_DIMS[2], 8, 6),
        (1, EMBED_DIMS[3], 4, 3),
    ]


def test_head_fuses_four_scales_at_one_quarter() -> None:
    torch.manual_seed(0)
    model = SegFormerB0(num_classes=3).eval()
    seen: list[tuple[int, ...]] = []
    model.decode_head.fuse.register_forward_hook(lambda _m, inputs, _o: seen.append(tuple(inputs[0].shape)))
    out = model(torch.randn(2, 3, 64, 128))
    assert seen == [(2, DECODER_DIM * 4, 16, 32)]
    assert tuple(out.shape) == (2, 3, 64, 128)


def test_drop_path_rates_increase_and_eval_is_deterministic() -> None:
    torch.manual_seed(0)
    model = SegFormerB0(num_classes=2)
    x = torch.randn(2, 3, 64, 64)
    model.eval()
    torch.testing.assert_close(model(x), model(x), rtol=0, atol=0)
    rates = [block.drop_path.probability for stage in model.encoder.block for block in stage]
    assert rates[0] == 0.0 and rates[-1] == pytest.approx(0.1) and rates == sorted(rates)


needs_weights = pytest.mark.skipif(not MIT_B0.path().is_file(), reason="MiT-B0 weights not downloaded")

LANDSCAPE = Path(r"C:\Windows\Web\Wallpaper\ThemeC\img30.jpg")
"""A Windows wallpaper: a calm lake between a wooded, snowy hill and a grassy shore."""
LANDSCAPE_CLASSES = set(range(970, 981))
"""ImageNet 970-980: alp, bubble, cliff, coral reef, geyser, lakeside, promontory, sandbar,
seashore, valley, volcano (the "geological formation" classes)."""


@needs_weights
def test_file_matches_the_definition_exactly() -> None:
    from safetensors import safe_open

    with safe_open(str(MIT_B0.path()), framework="pt", device="cpu") as file:
        shapes = {name: tuple(file.get_slice(name).get_shape()) for name in file.keys()}  # noqa: SIM118
    expected = {
        FILE_PREFIX + name.removeprefix("encoder."): tuple(t.shape)
        for name, t in MiTB0Classifier().encoder.state_dict().items()
    }
    expected.update({"classifier.weight": (1000, 256), "classifier.bias": (1000,)})
    assert expected == shapes


@needs_weights
@pytest.mark.skipif(not LANDSCAPE.is_file(), reason="Windows wallpaper not available")
def test_pretrained_encoder_recognises_a_landscape() -> None:
    from PIL import Image

    network = MiTB0Classifier()
    network.load_file_state(read_state_dict(MIT_B0.path()))
    network.eval()
    with Image.open(LANDSCAPE) as image:
        rgb = image.convert("RGB")
        width, height = rgb.size
        side = min(width, height)
        left, top = (width - side) // 2, (height - side) // 2
        rgb = rgb.crop((left, top, left + side, top + side)).resize((224, 224), Image.BICUBIC)
        pixels = np.asarray(rgb, dtype=np.float32) / 255.0
    x = torch.from_numpy(pixels).permute(2, 0, 1).unsqueeze(0)
    mean = torch.tensor(IMAGENET_MEAN).view(1, 3, 1, 1)
    std = torch.tensor(IMAGENET_STD).view(1, 3, 1, 1)
    with torch.inference_mode():
        top5 = network((x - mean) / std).topk(5).indices[0].tolist()
    assert len(LANDSCAPE_CLASSES.intersection(top5)) >= 3
