"""U-Net++ (Zhou et al., 2018) over a ResNet-34 encoder, defined in the project.

Dense nested skip connections: node X(i, j) at pyramid level i (stride 2^(i+1)) and column j
sees every earlier node of its own level, X(i, 0..j-1), plus the upsampled X(i+1, j-1).
X(i, 0) are the encoder levels. The last column, X(0, 4) at 1/2 resolution, goes through one
more upsampling block to full resolution and a 1x1 convolution to the class logits. No deep
supervision (only the final output is used).

Imports PyTorch at module level: only ``segmentation.py`` imports this module, lazily.
"""

from __future__ import annotations

from typing import Final

import torch
from torch import Tensor, nn
from torch.nn import functional

from licenta_ml.models.resnet import FEATURE_CHANNELS, ResNet34Encoder

DECODER_CHANNELS: Final = (32, 64, 128, 256)
"""Channels of the nested nodes at levels 0..3 (strides 2, 4, 8, 16)."""

FINAL_CHANNELS: Final = 16
"""Channels of the full-resolution block before the classifier."""


class ConvBlock(nn.Sequential):
    """(3x3 convolution -> batch norm -> ReLU) twice."""

    def __init__(self, in_channels: int, out_channels: int) -> None:
        super().__init__(
            nn.Conv2d(in_channels, out_channels, 3, padding=1, bias=False),
            nn.BatchNorm2d(out_channels),
            nn.ReLU(inplace=True),
            nn.Conv2d(out_channels, out_channels, 3, padding=1, bias=False),
            nn.BatchNorm2d(out_channels),
            nn.ReLU(inplace=True),
        )


def _node_name(level: int, column: int) -> str:
    return f"x_{level}_{column}"


class NestedDecoder(nn.Module):
    """The U-Net++ decoder: ``forward`` takes the five encoder levels, returns X(0, 4)."""

    def __init__(
        self,
        encoder_channels: tuple[int, ...] = FEATURE_CHANNELS,
        decoder_channels: tuple[int, ...] = DECODER_CHANNELS,
    ) -> None:
        super().__init__()
        self.depth = len(encoder_channels) - 1
        if len(decoder_channels) != self.depth:
            raise ValueError("one decoder width per level below the deepest")

        def width(level: int, column: int) -> int:
            return encoder_channels[level] if column == 0 else decoder_channels[level]

        self.nodes = nn.ModuleDict()
        for column in range(1, self.depth + 1):
            for level in range(self.depth - column + 1):
                same_level = sum(width(level, c) for c in range(column))
                below = width(level + 1, column - 1)
                self.nodes[_node_name(level, column)] = ConvBlock(
                    same_level + below, decoder_channels[level]
                )

    def forward(self, features: list[Tensor]) -> Tensor:
        grid: dict[tuple[int, int], Tensor] = {
            (level, 0): feature for level, feature in enumerate(features)
        }
        for column in range(1, self.depth + 1):
            for level in range(self.depth - column + 1):
                below = grid[(level + 1, column - 1)]
                upsampled = functional.interpolate(below, scale_factor=2.0, mode="nearest")
                inputs = [grid[(level, c)] for c in range(column)]
                inputs.append(upsampled)
                node = self.nodes[_node_name(level, column)]
                grid[(level, column)] = node(torch.cat(inputs, dim=1))
        return grid[(0, self.depth)]


class UNetPlusPlus(nn.Module):
    """ResNet-34 encoder + nested decoder + full-resolution block + 1x1 classifier."""

    def __init__(self, num_classes: int) -> None:
        super().__init__()
        self.encoder = ResNet34Encoder()
        self.decoder = NestedDecoder()
        self.final = ConvBlock(DECODER_CHANNELS[0], FINAL_CHANNELS)
        self.classifier = nn.Conv2d(FINAL_CHANNELS, num_classes, kernel_size=1)
        for module in (self.decoder, self.final, self.classifier):
            _init_decoder(module)

    def forward(self, x: Tensor) -> Tensor:
        top = self.decoder(self.encoder(x))
        full = self.final(functional.interpolate(top, scale_factor=2.0, mode="nearest"))
        return self.classifier(full).float()


def _init_decoder(module: nn.Module) -> None:
    for child in module.modules():
        if isinstance(child, nn.Conv2d):
            nn.init.kaiming_normal_(child.weight, mode="fan_out", nonlinearity="relu")
            if child.bias is not None:
                nn.init.zeros_(child.bias)
        elif isinstance(child, nn.BatchNorm2d):
            nn.init.ones_(child.weight)
            nn.init.zeros_(child.bias)
