"""SegFormer-B0: the MiT-B0 encoder and the all-MLP decode head (Xie et al., 2021).

The head projects each of the four stage maps to ``DECODER_DIM`` channels with a linear layer,
upsamples them to 1/4 of the input, concatenates them (deepest first, as in the reference
implementation), fuses them with a 1x1 convolution + batch norm + ReLU, applies dropout and a
1x1 classifier, and the logits are upsampled bilinearly to the input resolution.

Imports PyTorch at module level: only ``segmentation.py`` imports this module, lazily.
"""

from __future__ import annotations

from typing import Final

import torch
from torch import Tensor, nn
from torch.nn import functional

from licenta_ml.models.mit import EMBED_DIMS, MiTB0

DECODER_DIM: Final = 256
"""Width of the B0 decode head."""

DROPOUT: Final = 0.1


class MLPProjection(nn.Module):
    """A linear layer applied to every pixel of a (N, C, H, W) map."""

    def __init__(self, in_channels: int, out_channels: int) -> None:
        super().__init__()
        self.proj = nn.Linear(in_channels, out_channels)

    def forward(self, x: Tensor) -> Tensor:
        batch, _, height, width = x.shape
        projected = self.proj(x.flatten(2).transpose(1, 2))
        return projected.transpose(1, 2).reshape(batch, -1, height, width)


class AllMLPHead(nn.Module):
    def __init__(self, num_classes: int) -> None:
        super().__init__()
        self.projections = nn.ModuleList(MLPProjection(dim, DECODER_DIM) for dim in EMBED_DIMS)
        self.fuse = nn.Sequential(
            nn.Conv2d(DECODER_DIM * len(EMBED_DIMS), DECODER_DIM, kernel_size=1, bias=False),
            nn.BatchNorm2d(DECODER_DIM),
            nn.ReLU(inplace=True),
        )
        self.dropout = nn.Dropout(DROPOUT)
        self.classifier = nn.Conv2d(DECODER_DIM, num_classes, kernel_size=1)
        for module in self.modules():
            if isinstance(module, nn.Linear):
                nn.init.trunc_normal_(module.weight, std=0.02)
                nn.init.zeros_(module.bias)
            elif isinstance(module, nn.Conv2d):
                nn.init.kaiming_normal_(module.weight, mode="fan_out", nonlinearity="relu")
                if module.bias is not None:
                    nn.init.zeros_(module.bias)

    def forward(self, features: list[Tensor]) -> Tensor:
        size = features[0].shape[2:]
        projected = [
            functional.interpolate(proj(feature), size=size, mode="bilinear", align_corners=False)
            if index > 0
            else proj(feature)
            for index, (proj, feature) in enumerate(zip(self.projections, features))
        ]
        fused = self.fuse(torch.cat(projected[::-1], dim=1))
        return self.classifier(self.dropout(fused))


class SegFormerB0(nn.Module):
    def __init__(self, num_classes: int) -> None:
        super().__init__()
        self.encoder = MiTB0()
        self.decode_head = AllMLPHead(num_classes)

    def forward(self, x: Tensor) -> Tensor:
        logits = self.decode_head(self.encoder(x))
        upsampled = functional.interpolate(
            logits, size=x.shape[2:], mode="bilinear", align_corners=False
        )
        return upsampled.float()
