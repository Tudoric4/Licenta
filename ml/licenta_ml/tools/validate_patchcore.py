"""Validates the PatchCore implementation on a category of the public MVTec AD dataset.

    python -I -m licenta_ml.tools.validate_patchcore <mvtec_root> <category> [options]

The dataset is used only locally and never enters the repository (docs/plan.md, Pasul 6: an
image-level AUROC below 0.98 means the implementation is wrong). ``fit`` sees only
``<category>/train/good``; ``score`` sees ``<category>/test/*`` (``good`` = OK, anything else
= defect). Two geometries:

- ``app``: what the application does - the picture fitted into the 512x512 working copy
  (aspect kept, black padding; MVTec pictures are square, so a plain resize), then PatchCore
  resizes it to ``input_size``;
- ``paper``: the published protocol - resize to 256, centre crop 224, ``input_size`` 224.

Only PNG files are read, through Pillow, with a size limit; nothing from the dataset folder is
executed or imported. Prints the image-level AUROC, the time of fit and score and the peak GPU
memory allocated by this process.
"""

from __future__ import annotations

import argparse
import dataclasses
import re
import sys
import time
from collections.abc import Iterator, Sequence
from pathlib import Path
from typing import Final

import numpy as np
import numpy.typing as npt
from PIL import Image

from licenta_ml.dataset_quality.estimate import auroc
from licenta_ml.models.patchcore import DEFAULT_CONFIG, PatchCore

WORK_SIZE: Final = 512
PAPER_RESIZE: Final = 256
PAPER_CROP: Final = 224
MAX_FILE_BYTES: Final = 32 * 1024 * 1024
MAX_SIDE: Final = 4096
_NAME: Final = re.compile(r"^[a-z0-9_]{1,64}$")
SCORE_CHUNK: Final = 32


def _resolve_inside(root: Path, *parts: str) -> Path:
    for part in parts:
        if not _NAME.fullmatch(part):
            raise ValueError("invalid name")
    path = root.joinpath(*parts).resolve(strict=True)
    if not path.is_relative_to(root) or not path.is_dir():
        raise ValueError("not a folder inside the dataset root")
    return path


def _png_files(folder: Path) -> list[Path]:
    files = []
    for path in sorted(folder.iterdir()):
        if path.is_symlink() or not path.is_file() or path.suffix.lower() != ".png":
            continue
        if path.stat().st_size > MAX_FILE_BYTES:
            raise ValueError(f"file too large: {path.name}")
        files.append(path)
    return files


def read_picture(path: Path, protocol: str) -> npt.NDArray[np.uint8]:
    """RGB uint8 picture in the protocol's geometry."""
    with Image.open(path, formats=["PNG"]) as image:
        if not (1 <= image.width <= MAX_SIDE and 1 <= image.height <= MAX_SIDE):
            raise ValueError(f"image size out of range: {path.name}")
        rgb = image.convert("RGB")
    with rgb:
        if protocol == "app":
            scale = min(WORK_SIZE / rgb.width, WORK_SIZE / rgb.height)
            width = max(1, min(WORK_SIZE, round(rgb.width * scale)))
            height = max(1, min(WORK_SIZE, round(rgb.height * scale)))
            with rgb.resize((width, height), Image.Resampling.BILINEAR) as fitted:
                canvas = Image.new("RGB", (WORK_SIZE, WORK_SIZE), (0, 0, 0))
                canvas.paste(fitted, ((WORK_SIZE - width) // 2, (WORK_SIZE - height) // 2))
            with canvas:
                return np.asarray(canvas, dtype=np.uint8).copy()
        scale = PAPER_RESIZE / min(rgb.width, rgb.height)
        size = (max(PAPER_RESIZE, round(rgb.width * scale)), max(PAPER_RESIZE, round(rgb.height * scale)))
        with rgb.resize(size, Image.Resampling.BILINEAR) as resized:
            left = (size[0] - PAPER_CROP) // 2
            top = (size[1] - PAPER_CROP) // 2
            with resized.crop((left, top, left + PAPER_CROP, top + PAPER_CROP)) as cropped:
                return np.asarray(cropped, dtype=np.uint8).copy()


def _stream(paths: Sequence[Path], protocol: str) -> Iterator[npt.NDArray[np.uint8]]:
    for path in paths:
        yield read_picture(path, protocol)


def run(root: Path, category: str, protocol: str, input_size: int, seed: int, device: str | None,
        coreset_ratio: float, max_memory_patches: int) -> dict[str, float]:
    from licenta_ml.models.backbone import import_torch, load_backbone  # noqa: PLC0415

    torch = import_torch()
    base = _resolve_inside(root.resolve(strict=True), category)
    train = _png_files(_resolve_inside(base, "train", "good"))
    test_root = _resolve_inside(base, "test")
    test_files: list[Path] = []
    labels: list[int] = []
    for kind in sorted(p.name for p in test_root.iterdir() if p.is_dir() and not p.is_symlink()):
        files = _png_files(_resolve_inside(test_root, kind))
        test_files.extend(files)
        labels.extend([0 if kind == "good" else 1] * len(files))

    config = dataclasses.replace(
        DEFAULT_CONFIG,
        input_size=PAPER_CROP if protocol == "paper" else input_size,
        coreset_ratio=coreset_ratio,
        max_memory_patches=max_memory_patches,
    )
    backbone = load_backbone(device=device)
    model: PatchCore | None = None
    try:
        cuda = backbone.device == "cuda"
        if cuda:
            torch.cuda.synchronize()
            torch.cuda.reset_peak_memory_stats()
        started = time.perf_counter()
        model = PatchCore.fit(_stream(train, protocol), backbone, seed=seed, config=config, count=len(train))
        if cuda:
            torch.cuda.synchronize()
        fit_seconds = time.perf_counter() - started
        fit_peak = torch.cuda.max_memory_allocated() if cuda else 0
        if cuda:
            torch.cuda.reset_peak_memory_stats()
        started = time.perf_counter()
        scores = []
        for start in range(0, len(test_files), SCORE_CHUNK):
            chunk = [read_picture(p, protocol) for p in test_files[start : start + SCORE_CHUNK]]
            scores.append(model.score(chunk, backbone)[0])
        if cuda:
            torch.cuda.synchronize()
        score_seconds = time.perf_counter() - started
        score_peak = torch.cuda.max_memory_allocated() if cuda else 0
        memory_patches = model.memory_patches
    finally:
        if model is not None:
            model.close()
        backbone.close()

    values = np.concatenate(scores)
    truth = np.asarray(labels)
    return {
        "auroc": auroc(values[truth == 0], values[truth == 1]),
        "train": len(train),
        "test_ok": int((truth == 0).sum()),
        "test_defect": int((truth == 1).sum()),
        "input_size": config.input_size,
        "memory_patches": memory_patches,
        "fit_seconds": fit_seconds,
        "score_seconds": score_seconds,
        "score_ms_per_image": 1000 * score_seconds / len(test_files),
        "fit_peak_mib": fit_peak / 2**20,
        "score_peak_mib": score_peak / 2**20,
    }


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("root", type=Path, help="folder holding the extracted MVTec AD categories")
    parser.add_argument("category", nargs="+", help="e.g. bottle metal_nut zipper")
    parser.add_argument("--protocol", choices=("app", "paper", "both"), default="both")
    parser.add_argument("--input-size", type=int, nargs="+", default=[DEFAULT_CONFIG.input_size])
    parser.add_argument("--seed", type=int, default=0)
    parser.add_argument("--device", choices=("cuda", "cpu"), default=None)
    parser.add_argument("--coreset-ratio", type=float, default=DEFAULT_CONFIG.coreset_ratio)
    parser.add_argument("--max-memory-patches", type=int, default=DEFAULT_CONFIG.max_memory_patches)
    args = parser.parse_args(argv)
    protocols = ("app", "paper") if args.protocol == "both" else (args.protocol,)
    below = False
    for category in args.category:
        for protocol in protocols:
            sizes = args.input_size if protocol == "app" else [PAPER_CROP]
            for size in sizes:
                result = run(args.root, category, protocol, size, args.seed, args.device,
                             args.coreset_ratio, args.max_memory_patches)
                below |= result["auroc"] < 0.98
                print(
                    f"{category:<10} {protocol:<5} input={result['input_size']:<3} "
                    f"AUROC={result['auroc']:.4f} train={result['train']} "
                    f"test={result['test_ok']}ok/{result['test_defect']}defect "
                    f"bank={result['memory_patches']} fit={result['fit_seconds']:.1f}s "
                    f"score={result['score_ms_per_image']:.1f}ms/img "
                    f"peakVRAM fit={result['fit_peak_mib']:.0f}MiB score={result['score_peak_mib']:.0f}MiB",
                    flush=True,
                )
    return 1 if below else 0


if __name__ == "__main__":
    sys.exit(main())
