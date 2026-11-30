"""WideResNet50-2 (torchvision v1.5 layout), defined here so torchvision is not needed.

Imports PyTorch at module level: only ``backbone.py`` imports this module, lazily, when a job
actually needs the network. Parameter names match the torchvision / timm state dict
(``conv1.weight``, ``layer2.0.downsample.0.weight``, ...), so a state dict loads with
``strict=True``.
"""

from __future__ import annotations

from typing import Final

import torch
from torch import Tensor, nn

BLOCKS_PER_LAYER: Final = (3, 4, 6, 3)
"""ResNet-50 depth."""

WIDTH_FACTOR: Final = 2
"""Wide ResNet-50-2: the 3x3 convolution of every bottleneck is twice as wide."""

EXPANSION: Final = 4
LAYER_CHANNELS: Final = (256, 512, 1024, 2048)
"""Output channels of layer1..layer4."""


class Bottleneck(nn.Module):
    """1x1 -> 3x3 (stride here, as in torchvision v1.5) -> 1x1, with a residual connection."""

    def __init__(self, in_channels: int, planes: int, stride: int) -> None:
        super().__init__()
        width = planes * WIDTH_FACTOR
        out_channels = planes * EXPANSION
        self.conv1 = nn.Conv2d(in_channels, width, kernel_size=1, bias=False)
        self.bn1 = nn.BatchNorm2d(width)
        self.conv2 = nn.Conv2d(width, width, kernel_size=3, stride=stride, padding=1, bias=False)
        self.bn2 = nn.BatchNorm2d(width)
        self.conv3 = nn.Conv2d(width, out_channels, kernel_size=1, bias=False)
        self.bn3 = nn.BatchNorm2d(out_channels)
        self.relu = nn.ReLU(inplace=True)
        self.downsample: nn.Module | None = None
        if stride != 1 or in_channels != out_channels:
            self.downsample = nn.Sequential(
                nn.Conv2d(in_channels, out_channels, kernel_size=1, stride=stride, bias=False),
                nn.BatchNorm2d(out_channels),
            )

    def forward(self, x: Tensor) -> Tensor:
        identity = x if self.downsample is None else self.downsample(x)
        out = self.relu(self.bn1(self.conv1(x)))
        out = self.relu(self.bn2(self.conv2(out)))
        out = self.bn3(self.conv3(out))
        return self.relu(out + identity)


def _make_layer(in_channels: int, planes: int, blocks: int, stride: int) -> nn.Sequential:
    layers = [Bottleneck(in_channels, planes, stride)]
    layers.extend(Bottleneck(planes * EXPANSION, planes, 1) for _ in range(blocks - 1))
    return nn.Sequential(*layers)


class WideResNet50(nn.Module):
    """The network up to ``layers`` residual stages (3 for the backbone, 4 + ``fc`` to validate).

    ``forward`` returns the outputs of layer2 and layer3 (and the logits when ``classifier``).
    """

    def __init__(self, layers: int = 3, classifier: bool = False) -> None:
        super().__init__()
        if not 3 <= layers <= 4 or (classifier and layers != 4):
            raise ValueError("unsupported configuration")
        self.conv1 = nn.Conv2d(3, 64, kernel_size=7, stride=2, padding=3, bias=False)
        self.bn1 = nn.BatchNorm2d(64)
        self.relu = nn.ReLU(inplace=True)
        self.maxpool = nn.MaxPool2d(kernel_size=3, stride=2, padding=1)
        self.layer1 = _make_layer(64, 64, BLOCKS_PER_LAYER[0], 1)
        self.layer2 = _make_layer(LAYER_CHANNELS[0], 128, BLOCKS_PER_LAYER[1], 2)
        self.layer3 = _make_layer(LAYER_CHANNELS[1], 256, BLOCKS_PER_LAYER[2], 2)
        self.layer4: nn.Sequential | None = None
        self.fc: nn.Linear | None = None
        if layers == 4:
            self.layer4 = _make_layer(LAYER_CHANNELS[2], 512, BLOCKS_PER_LAYER[3], 2)
        if classifier:
            self.fc = nn.Linear(LAYER_CHANNELS[3], 1000)

    def forward(self, x: Tensor) -> tuple[Tensor, ...]:
        x = self.maxpool(self.relu(self.bn1(self.conv1(x))))
        x = self.layer1(x)
        feature2 = self.layer2(x)
        feature3 = self.layer3(feature2)
        if self.layer4 is None or self.fc is None:
            return feature2, feature3
        pooled = torch.flatten(nn.functional.adaptive_avg_pool2d(self.layer4(feature3), 1), 1)
        return feature2, feature3, self.fc(pooled)
