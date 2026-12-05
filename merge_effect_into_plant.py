#!/usr/bin/env python3
"""
Merge a ripped effect into its plant's own frame set, so that the effect is drawn by the PLANT's skin (one object, one
Animator) instead of by a separate effect prefab.

Used for Lava Guava: the lava pool (LAVAGUAVA_LAVA) is a real Lava Guava plant in a "lava state" that plays the
clips lava_loop / lava_end of its own skin, and the pool's appearance is composited into the tail of the plant's
`attack` clip (the eruption melts into the pool, exactly where PvZ2 starts the effect: the PAM's spawn_lava command).

plants.json, per plant, a list "merge_effects":
    {
      "effect":      "lava",        # export_all/<PLANT>/effects/<effect>/frames (rip_plant.py --effects-only)
      "into":        "attack",      # plant clip that the effect's spawn/loop frames are composited UNDER, from `at_frame` on
      "at_frame":    91,            # 0-based keyframe of `into` where the effect's first frame starts (spawn_lava marker)
      "spawn":       "spawn",       # effect label played once from at_frame ...
      "loop":        "loop",        # ... then this one repeated until `into` ends
      "loop_label":  "lava_loop",   # new plant label: the loop, rotated so it continues where the composite stopped
      "end":         "end",         # effect label copied as a plant label ...
      "end_label":   "lava_end",
      "dx":          1.5,           # effect anchor - plant anchor, art px, x to the right (PlantEffectSpawner: dx / dyDown)
      "dy_down":     61.0           # ... and DOWN
    }

What it does to export_all/<PLANT>/frames (manifest.tsv + manifest.json + label folders):
  * keeps a pristine copy of the plant's frames in export_all/<PLANT>/frames_unmerged/ the first time (re-running restores from it first,
    so the script is idempotent);
  * `into` frames at_frame..end: effect frame (under) + plant frame (over), cropped symmetric about the plant anchor x, pivot y from the
    plant anchor (the exporter's convention: fixed bottom-middle anchor, pivot_y = (frame bottom - anchor y) / height);
  * new labels loop_label / end_label: the effect's frames with the pivot moved from the effect anchor to the plant anchor
    (pivot_x_px - dx, pivot_y_px + dy_down), i.e. the same placement PlantEffectSpawner.Spawn(dx, dyDown) gave the separate prefab;
  * moves export_all/<PLANT>/effects/<effect> to effects_merged/<effect>, so ImportPlantEffects no longer makes a prefab of it.

Order: rip_plant.py (plant + --effects-only) -> this script -> the Unity import/build (PvZBundleBuilder.ImportAndBuildAllRipped).
Usage:  python3 merge_effect_into_plant.py LAVAGUAVA [export_root]
"""
import json
import os
import shutil
import sys

from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))


def read_tsv(path):
    rows = []
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.rstrip("\n")
            if not line.strip():
                continue
            label, name, px, py = line.split("\t")[:4]
            rows.append([label, name, float(px), float(py)])
    return rows


def write_tsv(path, rows):
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        for label, name, px, py in rows:
            f.write(f"{label}\t{name}\t{px!r}\t{py!r}\n")


def anchor_of(entry):
    """Anchor (x, y down) in PAM canvas pixels of one exported frame (None for an empty 1x1 placeholder)."""
    if entry.get("bbox") is None:
        return None
    x0, y0, x1, y1 = entry["bbox"]
    w, h = entry["size"]
    return (x0 + x1) / 2.0, y1 - entry["pivot"][1] * h


def main():
    plant = sys.argv[1].upper()
    export_root = sys.argv[2] if len(sys.argv) > 2 else "D:/PvZ2RipTest/export_all"
    if os.name != "nt" and export_root[1:3] == ":/":
        export_root = "/mnt/" + export_root[0].lower() + export_root[2:]

    cfg = None
    with open(os.path.join(HERE, "plants.json"), encoding="utf-8") as f:
        data = json.load(f)
    for p in data if isinstance(data, list) else data.get("plants", data):
        if isinstance(p, dict) and p.get("name") == plant:
            cfg = p.get("merge_effects")
    if not cfg:
        print(f"{plant}: no merge_effects in plants.json")
        return 1

    plant_dir = os.path.join(export_root, plant)
    frames_dir = os.path.join(plant_dir, "frames")
    backup_dir = os.path.join(plant_dir, "frames_unmerged")

    # Idempotent: always start from the pristine rip.
    if not os.path.isdir(backup_dir):
        shutil.copytree(frames_dir, backup_dir)
        print(f"saved the unmerged frames to {backup_dir}")
    else:
        shutil.rmtree(frames_dir)
        shutil.copytree(backup_dir, frames_dir)
        print(f"restored the unmerged frames from {backup_dir}")

    rows = read_tsv(os.path.join(frames_dir, "manifest.tsv"))
    with open(os.path.join(frames_dir, "manifest.json"), encoding="utf-8") as f:
        mjson = json.load(f)

    for m in cfg:
        name = m["effect"]
        eff_dir = os.path.join(plant_dir, "effects", name)
        merged_dir = os.path.join(plant_dir, "effects_merged", name)
        if not os.path.isdir(eff_dir):
            eff_dir = merged_dir
        eff_frames = os.path.join(eff_dir, "frames")
        erows = read_tsv(os.path.join(eff_frames, "manifest.tsv"))
        with open(os.path.join(eff_frames, "manifest.json"), encoding="utf-8") as f:
            ejson = json.load(f)

        def effect_label(label):
            return [r[1] for r in erows if r[0] == label]

        spawn, loop, end = effect_label(m["spawn"]), effect_label(m["loop"]), effect_label(m["end"])
        dx, dy = float(m["dx"]), float(m["dy_down"])
        into, at = m["into"], int(m["at_frame"])

        # ---- composite the tail of the plant clip ----
        into_rows = [r for r in rows if r[0] == into]
        n = len(into_rows)
        for k in range(n - at):
            row = into_rows[at + k]
            fname = row[1]
            pkey = f"{into}/{fname}"
            pent = mjson[pkey]
            efile = spawn[k] if k < len(spawn) else loop[(k - len(spawn)) % len(loop)]
            elabel = m["spawn"] if k < len(spawn) else m["loop"]
            eent = ejson[f"{elabel}/{efile}"]

            pa = anchor_of(pent)
            if pa is None:
                # an empty plant frame: the anchor of its neighbours (they all share it)
                ref = next(mjson[f"{into}/{r[1]}"] for r in into_rows if mjson[f"{into}/{r[1]}"].get("bbox"))
                pa = anchor_of(ref)
            ax, ay = pa

            boxes = [eent["bbox"]] + ([pent["bbox"]] if pent.get("bbox") else [])
            X0 = min(b[0] for b in boxes)
            Y0 = min(b[1] for b in boxes)
            X1 = max(b[2] for b in boxes)
            Y1 = max(b[3] for b in boxes)
            half = int(-(-max(ax - X0, X1 - ax) // 1))
            left = int(round(ax)) - half
            width = 2 * half
            top = int(round(Y0))
            height = int(round(Y1 - Y0))

            canvas = Image.new("RGBA", (width, height), (0, 0, 0, 0))
            eimg = Image.open(os.path.join(eff_frames, elabel, efile)).convert("RGBA")
            canvas.alpha_composite(eimg, (int(round(eent["bbox"][0])) - left, int(round(eent["bbox"][1])) - top))
            if pent.get("bbox"):
                pimg = Image.open(os.path.join(frames_dir, into, fname)).convert("RGBA")
                canvas.alpha_composite(pimg, (int(round(pent["bbox"][0])) - left, int(round(pent["bbox"][1])) - top))
            canvas.save(os.path.join(frames_dir, into, fname))

            pivot_y = (top + height - ay) / height
            row[2], row[3] = 0.5, pivot_y
            mjson[pkey] = {"bbox": [float(left), float(top), float(left + width), float(top + height)],
                           "pivot": [0.5, pivot_y], "size": [width, height]}
        print(f"{plant}: composited {n - at} frames of '{into}' (from keyframe {at}) with the '{name}' effect")

        # ---- the loop continues where the composite stopped (the loop is periodic, so it is just rotated) ----
        tail = n - at
        start = (tail - len(spawn)) % len(loop)

        def add_label(new_label, src_label, files):
            os.makedirs(os.path.join(frames_dir, new_label), exist_ok=True)
            for i, efile in enumerate(files, 1):
                eent = ejson[f"{src_label}/{efile}"]
                w, h = eent["size"]
                px = (eent["pivot"][0] * w - dx) / w
                py = (eent["pivot"][1] * h + dy) / h
                out = f"frame_{i}.png"
                shutil.copyfile(os.path.join(eff_frames, src_label, efile), os.path.join(frames_dir, new_label, out))
                rows.append([new_label, out, px, py])
                mjson[f"{new_label}/{out}"] = {"bbox": eent["bbox"], "pivot": [px, py], "size": eent["size"]}

        add_label(m["loop_label"], m["loop"], loop[start:] + loop[:start])
        add_label(m["end_label"], m["end"], end)
        print(f"{plant}: labels {m['loop_label']} ({len(loop)} frames, starts at loop frame {start + 1}) and "
              f"{m['end_label']} ({len(end)} frames) added")

        if os.path.isdir(os.path.join(plant_dir, "effects", name)):
            os.makedirs(os.path.dirname(merged_dir), exist_ok=True)
            if os.path.isdir(merged_dir):
                shutil.rmtree(merged_dir)
            shutil.move(os.path.join(plant_dir, "effects", name), merged_dir)
            print(f"moved effects/{name} to effects_merged/{name}")

    write_tsv(os.path.join(frames_dir, "manifest.tsv"), rows)
    with open(os.path.join(frames_dir, "manifest.json"), "w", encoding="utf-8") as f:
        json.dump(mjson, f, indent=1)
    return 0


if __name__ == "__main__":
    sys.exit(main())
