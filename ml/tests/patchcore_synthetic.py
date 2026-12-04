"""A tiny stand-in for the WideResNet backbone and small synthetic pictures for the PatchCore tests.

``TinyBackbone`` has the backbone's geometry (layer2 at stride 8, layer3 at stride 16) but only
a few channels computed from local colour statistics with fixed random weights, so a fit and a
score take milliseconds on the CPU and a coloured blob is clearly "unusual".
"""

from __future__ import annotations

from typing import Any

import numpy as np
import numpy.typing as npt

SIZE = 128


class TinyBackbone:
    def __init__(self, device: str = "cpu") -> None:
        import torch  # noqa: PLC0415

        self._torch = torch
        self.device = device
        generator = torch.Generator().manual_seed(1234)
        self._weight2 = torch.randn(5, 6, generator=generator).to(device)
        self._weight3 = torch.randn(7, 6, generator=generator).to(device)
        self.calls = 0

    def features(self, batch: Any) -> tuple[Any, Any]:
        torch = self._torch
        functional = torch.nn.functional
        self.calls += 1
        with torch.inference_mode():
            outputs = []
            for stride, weight in ((8, self._weight2), (16, self._weight3)):
                mean = functional.avg_pool2d(batch, stride)
                spread = (functional.avg_pool2d(batch * batch, stride) - mean * mean).clamp_(min=0).sqrt_()
                stats = torch.cat((mean, spread), dim=1)  # [N, 6, h, w]
                outputs.append(torch.tanh(torch.einsum("oc,nchw->nohw", weight, stats)))
            return outputs[0].float(), outputs[1].float()


def normal_picture(seed: int, size: int = SIZE) -> npt.NDArray[np.uint8]:
    """A smooth gradient with a little light change and sensor noise."""
    generator = np.random.default_rng((11, seed))
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32) / size
    base = np.stack((90 + 60 * xx, 120 + 40 * yy, 100 + 30 * (xx + yy)), axis=-1)
    light = 1.0 + generator.uniform(-0.04, 0.04)
    noise = generator.normal(0.0, 2.0, size=(size, size, 3))
    return np.clip(base * light + noise, 0, 255).astype(np.uint8)


def anomalous_picture(seed: int, size: int = SIZE) -> tuple[npt.NDArray[np.uint8], tuple[int, int]]:
    """A normal picture with a saturated square; returns it and the square's centre (y, x)."""
    picture = normal_picture(10_000 + seed, size)
    generator = np.random.default_rng((12, seed))
    side = size // 5
    top, left = (int(v) for v in generator.integers(8, size - side - 8, size=2))
    picture[top : top + side, left : left + side] = (250, 20, 20)
    return picture, (top + side // 2, left + side // 2)
