"""Mix Transformer MiT-B0 (Xie et al., 2021): the SegFormer encoder, defined in the project.

Four stages; each starts with an overlapping patch embedding (strided convolution + layer norm)
and stacks transformer blocks made of efficient self-attention (keys and values come from a
spatially reduced sequence: a strided convolution with kernel = stride = ``sr_ratio``, then a
layer norm) and a Mix-FFN (linear -> 3x3 depthwise convolution -> GELU -> linear). Every stage
ends with a layer norm and is returned as a (N, C, H, W) map at strides 4, 8, 16 and 32.

Parameter names follow the Hugging Face ``SegformerModel`` layout without the
``segformer.encoder.`` prefix (``patch_embeddings.0.proj.weight``,
``block.0.0.attention.self.sr.weight``, ``layer_norm.3.bias``, ...), the layout of the only
``safetensors`` publications of these weights. Imports PyTorch at module level: only
``segmentation.py`` imports this module, lazily.
"""

from __future__ import annotations

from typing import Final

from torch import Tensor, nn
from torch.nn import functional

EMBED_DIMS: Final = (32, 64, 160, 256)
NUM_HEADS: Final = (1, 2, 5, 8)
DEPTHS: Final = (2, 2, 2, 2)
SR_RATIOS: Final = (8, 4, 2, 1)
MLP_RATIO: Final = 4
PATCH_KERNELS: Final = (7, 3, 3, 3)
PATCH_STRIDES: Final = (4, 2, 2, 2)
DROP_PATH_RATE: Final = 0.1
"""Stochastic depth of the original B0 training recipe, increasing linearly over the blocks."""

BLOCK_NORM_EPS: Final = 1e-6
"""Layer norms of the blocks and of the stage outputs (NVlabs SegFormer); the others use 1e-5."""

FILE_PREFIX: Final = "segformer.encoder."
HEAD_KEYS: Final = ("classifier.weight", "classifier.bias")
"""The ImageNet classifier of the file: dropped by name when only the encoder is loaded."""


class OverlapPatchEmbed(nn.Module):
    def __init__(self, in_channels: int, dim: int, kernel: int, stride: int) -> None:
        super().__init__()
        self.proj = nn.Conv2d(in_channels, dim, kernel, stride=stride, padding=kernel // 2)
        self.layer_norm = nn.LayerNorm(dim)

    def forward(self, x: Tensor) -> tuple[Tensor, int, int]:
        x = self.proj(x)
        height, width = x.shape[2], x.shape[3]
        return self.layer_norm(x.flatten(2).transpose(1, 2)), height, width


class EfficientSelfAttention(nn.Module):
    def __init__(self, dim: int, heads: int, sr_ratio: int) -> None:
        super().__init__()
        self.heads = heads
        self.query = nn.Linear(dim, dim)
        self.key = nn.Linear(dim, dim)
        self.value = nn.Linear(dim, dim)
        self.sr_ratio = sr_ratio
        self.sr: nn.Conv2d | None = None
        self.layer_norm: nn.LayerNorm | None = None
        if sr_ratio > 1:
            self.sr = nn.Conv2d(dim, dim, kernel_size=sr_ratio, stride=sr_ratio)
            self.layer_norm = nn.LayerNorm(dim)

    def forward(self, x: Tensor, height: int, width: int) -> Tensor:
        batch, length, dim = x.shape
        context = x
        if self.sr is not None and self.layer_norm is not None:
            spatial = x.transpose(1, 2).reshape(batch, dim, height, width)
            context = self.layer_norm(self.sr(spatial).flatten(2).transpose(1, 2))
        head_dim = dim // self.heads

        def split(t: Tensor) -> Tensor:
            return t.reshape(batch, -1, self.heads, head_dim).transpose(1, 2)

        attended = functional.scaled_dot_product_attention(
            split(self.query(x)), split(self.key(context)), split(self.value(context))
        )
        return attended.transpose(1, 2).reshape(batch, length, dim)


class SelfOutput(nn.Module):
    def __init__(self, dim: int) -> None:
        super().__init__()
        self.dense = nn.Linear(dim, dim)

    def forward(self, x: Tensor) -> Tensor:
        return self.dense(x)


class Attention(nn.Module):
    def __init__(self, dim: int, heads: int, sr_ratio: int) -> None:
        super().__init__()
        self.self = EfficientSelfAttention(dim, heads, sr_ratio)
        self.output = SelfOutput(dim)

    def forward(self, x: Tensor, height: int, width: int) -> Tensor:
        return self.output(self.self(x, height, width))


class DepthwiseConv(nn.Module):
    def __init__(self, dim: int) -> None:
        super().__init__()
        self.dwconv = nn.Conv2d(dim, dim, 3, padding=1, groups=dim)

    def forward(self, x: Tensor, height: int, width: int) -> Tensor:
        batch, _, channels = x.shape
        spatial = x.transpose(1, 2).reshape(batch, channels, height, width)
        return self.dwconv(spatial).flatten(2).transpose(1, 2)


class MixFFN(nn.Module):
    def __init__(self, dim: int, hidden: int) -> None:
        super().__init__()
        self.dense1 = nn.Linear(dim, hidden)
        self.dwconv = DepthwiseConv(hidden)
        self.dense2 = nn.Linear(hidden, dim)

    def forward(self, x: Tensor, height: int, width: int) -> Tensor:
        return self.dense2(functional.gelu(self.dwconv(self.dense1(x), height, width)))


class DropPath(nn.Module):
    """Stochastic depth per sample; the identity in eval mode."""

    def __init__(self, probability: float) -> None:
        super().__init__()
        self.probability = probability

    def forward(self, x: Tensor) -> Tensor:
        if not self.training or self.probability == 0.0:
            return x
        keep = 1.0 - self.probability
        mask = x.new_empty((x.shape[0],) + (1,) * (x.dim() - 1)).bernoulli_(keep)
        return x * mask / keep


class Block(nn.Module):
    def __init__(self, dim: int, heads: int, sr_ratio: int, drop_path: float) -> None:
        super().__init__()
        self.layer_norm_1 = nn.LayerNorm(dim, eps=BLOCK_NORM_EPS)
        self.attention = Attention(dim, heads, sr_ratio)
        self.drop_path = DropPath(drop_path)
        self.layer_norm_2 = nn.LayerNorm(dim, eps=BLOCK_NORM_EPS)
        self.mlp = MixFFN(dim, dim * MLP_RATIO)

    def forward(self, x: Tensor, height: int, width: int) -> Tensor:
        x = x + self.drop_path(self.attention(self.layer_norm_1(x), height, width))
        return x + self.drop_path(self.mlp(self.layer_norm_2(x), height, width))


class MiTB0(nn.Module):
    """``forward`` returns the four stage maps (strides 4, 8, 16, 32; channels ``EMBED_DIMS``)."""

    def __init__(self) -> None:
        super().__init__()
        total = sum(DEPTHS)
        rates = [DROP_PATH_RATE * index / (total - 1) for index in range(total)]
        self.patch_embeddings = nn.ModuleList()
        self.block = nn.ModuleList()
        self.layer_norm = nn.ModuleList()
        in_channels = 3
        first = 0
        for stage, dim in enumerate(EMBED_DIMS):
            self.patch_embeddings.append(
                OverlapPatchEmbed(in_channels, dim, PATCH_KERNELS[stage], PATCH_STRIDES[stage])
            )
            self.block.append(
                nn.ModuleList(
                    Block(dim, NUM_HEADS[stage], SR_RATIOS[stage], rates[first + index])
                    for index in range(DEPTHS[stage])
                )
            )
            self.layer_norm.append(nn.LayerNorm(dim, eps=BLOCK_NORM_EPS))
            in_channels = dim
            first += DEPTHS[stage]
        self.apply(_init_weights)

    def forward(self, x: Tensor) -> list[Tensor]:
        features: list[Tensor] = []
        for embed, blocks, norm in zip(self.patch_embeddings, self.block, self.layer_norm):
            x, height, width = embed(x)
            for block in blocks:
                x = block(x, height, width)
            x = norm(x)
            x = x.transpose(1, 2).reshape(x.shape[0], -1, height, width)
            features.append(x)
        return features


class MiTB0Classifier(nn.Module):
    """The encoder plus the ImageNet head: only to check the pretrained file (tests, tools)."""

    def __init__(self) -> None:
        super().__init__()
        self.encoder = MiTB0()
        self.classifier = nn.Linear(EMBED_DIMS[-1], 1000)

    def forward(self, x: Tensor) -> Tensor:
        return self.classifier(self.encoder(x)[-1].mean(dim=(2, 3)))

    def load_file_state(self, state: dict[str, Tensor]) -> None:
        head = {name.removeprefix("classifier."): state[name] for name in HEAD_KEYS}
        self.encoder.load_state_dict(
            {
                name.removeprefix(FILE_PREFIX): tensor
                for name, tensor in state.items()
                if name not in HEAD_KEYS
            },
            strict=True,
        )
        self.classifier.load_state_dict(head, strict=True)


def _init_weights(module: nn.Module) -> None:
    if isinstance(module, nn.Linear):
        nn.init.trunc_normal_(module.weight, std=0.02)
        if module.bias is not None:
            nn.init.zeros_(module.bias)
    elif isinstance(module, nn.LayerNorm):
        nn.init.ones_(module.weight)
        nn.init.zeros_(module.bias)
    elif isinstance(module, nn.Conv2d):
        fan_out = module.kernel_size[0] * module.kernel_size[1] * module.out_channels
        fan_out //= module.groups
        nn.init.normal_(module.weight, mean=0.0, std=(2.0 / fan_out) ** 0.5)
        if module.bias is not None:
            nn.init.zeros_(module.bias)

