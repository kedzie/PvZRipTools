#!/usr/bin/env python3
"""
Re-pins an already exported plant to a different ground line / horizontal centre WITHOUT re-ripping it (a re-rip takes ~30 min a plant).

The exporter's rule (pam_compositor.py, anchor="standing"): the ground line is the lowest bottom edge over every clip whose label contains "idle".
A plant whose idle fidgets or growth clips reach far below its resting pose (Electric Blueberry: 50 art px, Missile Toe: 38, Citron's idle2: 55)
then hangs that far ABOVE the ground / the pot. plants.json can name the clips that define the ground ("anchor_clips", exact labels, same as the
exporter's PAM_ANCHOR_CLIPS) and a horizontal shift of the anchor ("anchor_x_shift", art px, + = the anchor moves right, so the plant moves left in
the world: for a plant whose art is lopsided, Pepper-pult's bowl sticks out to the left of its body).

This script applies those two keys to the export in export_all/<PLANT>/frames: only the PIVOTS change (manifest.json + manifest.tsv), the PNGs stay.
    pivot_y' = (frame bottom - new ground) / frame height          (same formula the exporter writes)
    pivot_x' = 0.5 + x_shift / frame width
The first run keeps the original manifests as manifest.orig.json / manifest.orig.tsv and every run starts from those, so it is idempotent.
"anchor_drop" moves single clips down onto the ground, for art that is drawn above it (Zoybean Pod's first two growth stages):
{clip: {"px": art px, "clamp": true = no further than the frame's own bottom edge reaches the ground (a transition that dips), "from": first
frame number it applies to}}.
A fresh re-rip with the same plants.json keys gives the same result.  Anything in code that is placed relative to the plant (mouth offsets,
effect offsets) is relative to the art anchor, so it moves with it: see the plant's file header.

Usage: python3 retune_anchor.py NAME [NAME ...]  [--export /mnt/d/PvZ2RipTest/export_all]  (names as in plants.json)
"""
import json
import shutil
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent


def retune(entry, export_root):
    name = entry["name"]
    clips = [c.lower() for c in entry.get("anchor_clips", [])]
    shift = float(entry.get("anchor_x_shift", 0))
    frames = Path(export_root) / name / "frames"
    orig_json = frames / "manifest.orig.json"
    if not orig_json.exists():
        shutil.copy2(frames / "manifest.json", orig_json)
        shutil.copy2(frames / "manifest.tsv", frames / "manifest.orig.tsv")
    manifest = json.load(open(orig_json))

    ground = None
    if clips:
        bottoms = [v["bbox"][3] for k, v in manifest.items() if k.split("/")[0].lower() in clips and v.get("bbox")]
        if not bottoms:
            raise SystemExit(f"{name}: none of the anchor clips {clips} exist")
        bottoms.sort()
        ground = bottoms[len(bottoms) // 2] if entry.get("anchor_median") else max(bottoms)

    out = {}
    for key, v in manifest.items():
        w, h = v["size"]
        px, py = v["pivot"]
        if ground is not None and v.get("bbox"):
            py = (v["bbox"][3] - ground) / float(max(1, h))
        px = px + shift / float(max(1, w))
        label, fname = key.split("/", 1)
        drop = entry.get("anchor_drop", {}).get(label)
        if drop and v.get("bbox") and int(fname.split("_")[-1].split(".")[0]) >= drop.get("from", 0):
            amount = drop["px"]
            if drop.get("clamp"):
                # the ground line as exported, from this frame's own pivot
                exported_ground = v["bbox"][3] - v["pivot"][1] * v["size"][1]
                amount = max(0.0, min(amount, exported_ground - v["bbox"][3]))
            py += amount / float(max(1, h))
        out[key] = {"bbox": v["bbox"], "pivot": [px, py], "size": v["size"]}
    json.dump(out, open(frames / "manifest.json", "w"), indent=2)
    with open(frames / "manifest.tsv", "w") as f:
        for key, v in out.items():
            label, fname = key.split("/", 1)
            f.write(f"{label}\t{fname}\t{v['pivot'][0]}\t{v['pivot'][1]}\n")
    old = max(v["bbox"][3] - v["pivot"][1] * v["size"][1] for v in manifest.values() if v.get("bbox"))
    print(f"{name}: ground {'unchanged' if ground is None else f'{ground:.0f} (was anchor y {old:.0f}, art moves down {old - ground:.0f} px)'}, x shift {shift:+.0f}")


def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    export_root = "/mnt/d/PvZ2RipTest/export_all"
    if "--export" in sys.argv:
        export_root = sys.argv[sys.argv.index("--export") + 1]
        args = [a for a in args if a != export_root]
    plants = {e["name"]: e for e in json.load(open(HERE / "plants.json"))}
    for name in args:
        retune(plants[name], export_root)


if __name__ == "__main__":
    main()
