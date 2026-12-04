"""ResNet-34 (torchvision / timm layout), defined here so torchvision and timm are not needed.

The encoder of U-Net++. Imports PyTorch at module level: only ``segmentation.py`` imports this
module, lazily. Parameter names match the timm state dict (``conv1.weight``,
``layer2.0.downsample.0.weight``, ..., ``fc.weight``), so the file loads with ``strict=True``.
"""

from __future__ import annotations

from typing import Final

import torch
from torch import Tensor, nn

BLOCKS_PER_LAYER: Final = (3, 4, 6, 3)
"""ResNet-34 depth (basic blocks)."""

STEM_CHANNELS: Final = 64
LAYER_CHANNELS: Final = (64, 128, 256, 512)
FEATURE_CHANNELS: Final = (STEM_CHANNELS, *LAYER_CHANNELS)
"""Channels of the five pyramid levels (strides 2, 4, 8, 16, 32)."""

HEAD_KEYS: Final = ("fc.weight", "fc.bias")
"""The ImageNet classifier of the file: dropped by name when only the encoder is loaded."""


class BasicBlock(nn.Module):
    """3x3 (stride here) -> 3x3, with a residual connection."""

    def __init__(self, in_channels: int, out_channels: int, stride: int) -> None:
        super().__init__()
        self.conv1 = nn.Conv2d(in_channels, out_channels, 3, stride=stride, padding=1, bias=False)
        self.bn1 = nn.BatchNorm2d(out_channels)
        self.conv2 = nn.Conv2d(out_channels, out_channels, 3, padding=1, bias=False)
        self.bn2 = nn.BatchNorm2d(out_channels)
        self.relu = nn.ReLU(inplace=True)
        self.downsample: nn.Module | None = None
        if stride != 1 or in_channels != out_channels:
            self.downsample = nn.Sequential(
                nn.Conv2d(in_channels, out_channels, 1, stride=stride, bias=False),
                nn.BatchNorm2d(out_channels),
            )

    def forward(self, x: Tensor) -> Tensor:
        identity = x if self.downsample is None else self.downsample(x)
        out = self.relu(self.bn1(self.conv1(x)))
        out = self.bn2(self.conv2(out))
        return self.relu(out + identity)


def _make_layer(in_channels: int, out_channels: int, blocks: int, stride: int) -> nn.Sequential:
    layers = [BasicBlock(in_channels, out_channels, stride)]
    layers.extend(BasicBlock(out_channels, out_channels, 1) for _ in range(blocks - 1))
    return nn.Sequential(*layers)


class ResNet34Encoder(nn.Module):
    """``forward`` returns the five pyramid levels: stem (1/2), layer1 (1/4) ... layer4 (1/32)."""

    def __init__(self) -> None:
        super().__init__()
        self.conv1 = nn.Conv2d(3, STEM_CHANNELS, kernel_size=7, stride=2, padding=3, bias=False)
        self.bn1 = nn.BatchNorm2d(STEM_CHANNELS)
        self.relu = nn.ReLU(inplace=True)
        self.maxpool = nn.MaxPool2d(kernel_size=3, stride=2, padding=1)
        channels = STEM_CHANNELS
        for index, (out_channels, blocks) in enumerate(zip(LAYER_CHANNELS, BLOCKS_PER_LAYER)):
            stride = 1 if index == 0 else 2
            self.add_module(f"layer{index + 1}", _make_layer(channels, out_channels, blocks, stride))
            channels = out_channels
        _init_resnet(self)

    def forward(self, x: Tensor) -> list[Tensor]:
        stem = self.relu(self.bn1(self.conv1(x)))
        feature1 = self.layer1(self.maxpool(stem))
        feature2 = self.layer2(feature1)
        feature3 = self.layer3(feature2)
        feature4 = self.layer4(feature3)
        return [stem, feature1, feature2, feature3, feature4]


class ResNet34Classifier(nn.Module):
    """The encoder plus the ImageNet head: only to check the pretrained file (tests, tools)."""

    def __init__(self) -> None:
        super().__init__()
        self.encoder = ResNet34Encoder()
        self.fc = nn.Linear(LAYER_CHANNELS[-1], 1000)

    def forward(self, x: Tensor) -> Tensor:
        pooled = torch.flatten(nn.functional.adaptive_avg_pool2d(self.encoder(x)[-1], 1), 1)
        return self.fc(pooled)

    def load_file_state(self, state: dict[str, Tensor]) -> None:
        head = {name.removeprefix("fc."): state[name] for name in HEAD_KEYS}
        self.encoder.load_state_dict(
            {name: tensor for name, tensor in state.items() if name not in HEAD_KEYS}, strict=True
        )
        self.fc.load_state_dict(head, strict=True)


def _init_resnet(module: nn.Module) -> None:
    for child in module.modules():
        if isinstance(child, nn.Conv2d):
            nn.init.kaiming_normal_(child.weight, mode="fan_out", nonlinearity="relu")
        elif isinstance(child, nn.BatchNorm2d):
            nn.init.ones_(child.weight)
            nn.init.zeros_(child.bias)
