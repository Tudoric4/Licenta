"""Summarises the per-image diagnostic CSVs and the GPU telemetry. Read-only."""

from __future__ import annotations

import csv
import statistics
import sys
from collections import Counter, defaultdict
from pathlib import Path

SP = Path(sys.argv[1])


def load(name: str) -> list[dict]:
    with (SP / name).open(encoding="utf-8") as handle:
        return list(csv.DictReader(handle))


def confusion(rows: list[dict]) -> tuple[int, int, int, int]:
    tp = sum(1 for r in rows if r["label"] != "ok" and r["is_defect"] == "1")
    fn = sum(1 for r in rows if r["label"] != "ok" and r["is_defect"] == "0")
    fp = sum(1 for r in rows if r["label"] == "ok" and r["is_defect"] == "1")
    tn = sum(1 for r in rows if r["label"] == "ok" and r["is_defect"] == "0")
    return tp, fn, fp, tn


def parts(name: str) -> tuple[str, str, str]:
    bits = name.rsplit(".", 1)[0].split("_")
    return bits[0], bits[1] if len(bits) > 1 else "", bits[2] if len(bits) > 2 else ""


def quant(values: list[float], q: float) -> float:
    ordered = sorted(values)
    return ordered[min(len(ordered) - 1, int(q * len(ordered)))]


for run in ("run1", "run2"):
    rows = load(f"per-image-{run}.csv")
    print(f"===== {run} =====")
    print("labels:", Counter(r["label"] for r in rows), "splits:", Counter(r["split"] for r in rows))
    thr = float(rows[0]["threshold"])
    print("threshold", thr)
    for split in ("test", "train"):
        part = [r for r in rows if r["split"] == split]
        print(split, "TP,FN,FP,TN =", confusion(part))
        print("  FN ids:", [r["image_id"] for r in part if r["label"] != "ok" and r["is_defect"] == "0"])
        print("  FP ids:", [r["image_id"] for r in part if r["label"] == "ok" and r["is_defect"] == "1"])
    test = [r for r in rows if r["split"] == "test"]
    ok = sorted(float(r["probability"]) for r in test if r["label"] == "ok")
    bad = sorted(float(r["probability"]) for r in test if r["label"] != "ok")
    print("test OK prob: min %.4f med %.4f p90 %.4f p95 %.4f max %.4f" % (ok[0], statistics.median(ok), quant(ok, 0.9), quant(ok, 0.95), ok[-1]))
    print("test defect prob: min %.4f p05 %.4f p10 %.4f med %.4f max %.4f" % (bad[0], quant(bad, 0.05), quant(bad, 0.1), statistics.median(bad), bad[-1]))
    print("test OK top 8:", ["%.3f" % v for v in ok[-8:]])
    print("test defect bottom 8:", ["%.3f" % v for v in bad[:8]])
    # how many test images would be wrong at other thresholds
    for t in (0.05, 0.1, 0.2, 0.3, 0.4, 0.475, 0.5, 0.6, 0.7, 0.8):
        fn = sum(1 for v in bad if v < t)
        fp = sum(1 for v in ok if v >= t)
        print(f"  thr {t:.3f}: test FN {fn} FP {fp}")
    # borderline
    print("test rows within 0.25 of threshold or wrong:")
    for r in sorted(test, key=lambda r: float(r["probability"])):
        p = float(r["probability"])
        wrong = (r["label"] == "ok") != (r["is_defect"] == "0")
        if wrong or abs(p - thr) < 0.25:
            print("   id %s %s %s p=%.4f pc=%s sf=%s un=%s px=%s true1=%s pred1=%s true2=%s pred2=%s %s" % (
                r["image_id"], r["label"], r["original_name"], p, r["patchcore"], r["segformer"], r["unetpp"],
                r["db_defect_pixels"], r["true_px_1"], r["pred_px_1"], r["true_px_2"], r["pred_px_2"], "WRONG" if wrong else ""))
    # per series / condition
    print("per series (test): series -> n, ok, defect, FN, FP")
    table: dict = defaultdict(lambda: [0, 0, 0, 0, 0])
    for r in test:
        series, cond, kind = parts(r["original_name"])
        row = table[series]
        row[0] += 1
        if r["label"] == "ok":
            row[1] += 1
            row[4] += r["is_defect"] == "1"
        else:
            row[2] += 1
            row[3] += r["is_defect"] == "0"
    for key in sorted(table):
        print("  ", key, table[key])
    print("per condition token (all images): token -> n by split/label")
    cond_table: dict = defaultdict(Counter)
    for r in rows:
        series, cond, kind = parts(r["original_name"])
        cond_table[(cond, kind)][(r["split"], r["label"])] += 1
    for key in sorted(cond_table):
        print("  ", key, dict(cond_table[key]))
    # segmentation per class on test
    for c in ("1", "2"):
        tt = pp = ii = 0
        per_image = []
        zero_pred = 0
        n = 0
        for r in test:
            t, p, i = int(r[f"true_px_{c}"]), int(r[f"pred_px_{c}"]), int(r[f"inter_px_{c}"])
            tt += t
            pp += p
            ii += i
            if t > 0:
                n += 1
                union = t + p - i
                per_image.append(i / union if union else 0.0)
                zero_pred += p == 0
        union = tt + pp - ii
        print(f"class {c} test: images with truth {n}, pixel IoU (pooled) {ii / union if union else 0:.4f}, true px {tt}, pred px {pp}, inter {ii}, "
              f"mean per-image IoU {statistics.mean(per_image) if per_image else 0:.4f}, median {statistics.median(per_image) if per_image else 0:.4f}, images with 0 predicted px {zero_pred}")
        # predicted pixels of this class on images without this class (test)
        spill = [(r["image_id"], r["label"], int(r[f"pred_px_{c}"])) for r in test if int(r[f"true_px_{c}"]) == 0 and int(r[f"pred_px_{c}"]) > 0]
        print(f"   test images with class {c} predicted but absent: {len(spill)}; total px {sum(s[2] for s in spill)}; top {sorted(spill, key=lambda s: -s[2])[:6]}")
        # size buckets
        buckets: dict = defaultdict(list)
        for r in test:
            t, p, i = int(r[f"true_px_{c}"]), int(r[f"pred_px_{c}"]), int(r[f"inter_px_{c}"])
            if t == 0:
                continue
            b = "<=30" if t <= 30 else "31-100" if t <= 100 else "101-300" if t <= 300 else "301-1000" if t <= 1000 else ">1000"
            union = t + p - i
            buckets[b].append((i / union if union else 0.0, float(r["probability"]), r["is_defect"] == "1"))
        for b in ("<=30", "31-100", "101-300", "301-1000", ">1000"):
            if buckets[b]:
                v = buckets[b]
                print(f"     size {b}: n {len(v)}, mean IoU {statistics.mean(x[0] for x in v):.3f}, mean prob {statistics.mean(x[1] for x in v):.3f}, min prob {min(x[1] for x in v):.3f}, detected {sum(x[2] for x in v)}")
    # defect type correctness on test
    tc = Counter()
    for r in test:
        if r["label"] == "ok":
            continue
        truth = "1" if int(r["true_px_1"]) >= int(r["true_px_2"]) else "2"
        tc[(truth, r["defect_type"] or "none")] += 1
    print("test true type -> predicted type:", dict(tc))
    # each network alone on test (rank separation)
    for net in ("patchcore", "segformer", "unetpp"):
        okv = [float(r[net]) for r in test if r["label"] == "ok"]
        badv = [float(r[net]) for r in test if r["label"] != "ok"]
        wins = sum((b > o) + 0.5 * (b == o) for b in badv for o in okv)
        print(f"  {net}: test AUROC (recomputed) {wins / (len(okv) * len(badv)):.4f}; OK max {max(okv):.3f} med {statistics.median(okv):.3f}; defect min {min(badv):.3f} med {statistics.median(badv):.3f}")

print("===== run1 vs run2 on test =====")
a = {r["image_id"]: r for r in load("per-image-run1.csv")}
b = {r["image_id"]: r for r in load("per-image-run2.csv")}
moves = Counter()
for key, r1 in a.items():
    r2 = b[key]
    if r1["split"] != "test":
        continue
    moves[(r1["label"] if r1["label"] == "ok" else "defect", r1["is_defect"], r2["is_defect"])] += 1
print(dict(moves))

print("===== telemetry =====")
with (SP / "gpu-telemetry.csv").open(encoding="utf-8-sig") as handle:
    tele = [r for r in csv.DictReader(handle) if r["state"] == "running"]
print("samples", len(tele), "from", tele[0]["time"], "to", tele[-1]["time"])
for col in ("gpu_util_pct", "gpu_mem_used_mib", "gpu_temp_c", "gpu_power_w", "gpu_clock_mhz", "cpu_load_pct", "free_ram_mb"):
    vals = []
    for r in tele:
        try:
            vals.append(float(r[col]))
        except ValueError:
            pass
    print(f"  {col}: min {min(vals):.0f} p10 {quant(vals, 0.1):.0f} med {statistics.median(vals):.0f} mean {statistics.mean(vals):.1f} p90 {quant(vals, 0.9):.0f} max {max(vals):.0f}")
temps = [float(r["gpu_temp_c"]) for r in tele]
print("  share of samples with temp >= 85:", sum(t >= 85 for t in temps) / len(temps), ">= 87:", sum(t >= 87 for t in temps) / len(temps))
util = [float(r["gpu_util_pct"]) for r in tele]
print("  share of samples with util < 50:", sum(u < 50 for u in util) / len(util), " < 90:", sum(u < 90 for u in util) / len(util))
# half-hour profile
prof: dict = defaultdict(list)
for r in tele:
    prof[r["time"][11:13] + ":" + ("00" if int(r["time"][14:16]) < 30 else "30")].append(r)
for key in prof:
    v = prof[key]
    print("  ", key, "util %.0f mem %.0f temp %.0f power %.0f clock %.0f cpu %.0f freeRAM %.0f" % tuple(
        statistics.mean(float(x[c]) for x in v) for c in ("gpu_util_pct", "gpu_mem_used_mib", "gpu_temp_c", "gpu_power_w", "gpu_clock_mhz", "cpu_load_pct", "free_ram_mb")))
