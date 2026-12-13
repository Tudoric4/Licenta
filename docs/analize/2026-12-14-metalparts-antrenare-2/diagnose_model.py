"""Read-only diagnostic: runs a stored model on every image of a project and writes one CSV row
per image (probability, verdict, each model's score, predicted and true pixels per class).

Nothing is written under the data root. Predictions on training images are NOT out-of-fold
(the final networks saw them); only the test rows say something about generalisation.

Usage: python -I diagnose_model.py <data root> <storage key> <model key> <hashes.json>
       <images.csv> <output.csv>
images.csv columns (| separated, header): ImageId|FileKey|Label|Split|OriginalName|MaskKey|DefectPixels
"""

from __future__ import annotations

import csv
import json
import sys
import time
from pathlib import Path

import numpy as np

from licenta_ml.dataset_quality.imaging import load_mask, load_work_image
from licenta_ml.training.artifacts import load_bundle

BATCH = 8


def main() -> int:
    root = Path(sys.argv[1])
    storage = sys.argv[2].replace("-", "").lower()
    model = sys.argv[3].replace("-", "").lower()
    hashes = json.loads(Path(sys.argv[4]).read_text(encoding="utf-8-sig"))
    rows_in = list(csv.DictReader(Path(sys.argv[5]).open(encoding="utf-8-sig"), delimiter="|"))
    out_path = Path(sys.argv[6])

    import torch  # noqa: PLC0415

    device = "cuda" if torch.cuda.is_available() else "cpu"
    bundle = load_bundle(root, f"projects/{storage}/models/{model}", hashes, device)
    classes = list(bundle.active_classes)
    started = time.perf_counter()
    try:
        with out_path.open("w", newline="", encoding="utf-8") as handle:
            writer = csv.writer(handle)
            header = [
                "image_id", "split", "label", "original_name", "db_defect_pixels",
                "probability", "threshold", "is_defect", "defect_type",
                "patchcore", "segformer", "unetpp",
            ]
            for c in classes:
                header += [f"true_px_{c}", f"pred_px_{c}", f"inter_px_{c}"]
            writer.writerow(header)
            for start in range(0, len(rows_in), BATCH):
                chunk = rows_in[start : start + BATCH]
                images = [
                    load_work_image(root, f"projects/{storage}/work/{r['FileKey'].replace('-', '').lower()}.png")
                    for r in chunk
                ]
                predictions = bundle.predict(images)
                for r, p in zip(chunk, predictions, strict=True):
                    mask_key = (r.get("MaskKey") or "").strip()
                    if mask_key and mask_key.upper() != "NULL":
                        truth = load_mask(root, f"projects/{storage}/masks/{mask_key.replace('-', '').lower()}.png")
                    else:
                        truth = np.zeros((512, 512), dtype=np.uint8)
                    line = [
                        r["ImageId"], r["Split"], r["Label"], r["OriginalName"], r["DefectPixels"],
                        f"{p.defect_probability:.6f}", f"{bundle.threshold:.6f}", int(p.is_defect),
                        "" if p.defect_type is None else p.defect_type,
                        f"{p.scores['patchcore']:.5f}", f"{p.scores['segformer']:.5f}", f"{p.scores['unetpp']:.5f}",
                    ]
                    for c in classes:
                        t = truth == c
                        q = p.class_map == c
                        line += [int(t.sum()), int(q.sum()), int((t & q).sum())]
                    writer.writerow(line)
                print(f"{min(start + BATCH, len(rows_in))}/{len(rows_in)}", flush=True)
    finally:
        bundle.close()
    print(f"DONE {len(rows_in)} images in {time.perf_counter() - started:.1f} s on {device}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
