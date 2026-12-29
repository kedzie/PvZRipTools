#!/usr/bin/env python3
"""Full per-plant rip pipeline: PAM decode -> frame render -> WEM extract/convert
-> export to a Windows-visible dir ready for PvZRipImporter.ImportPlant.

Usage: rip_plant.py <plant_json_entry_index_or_name> [--all]
       rip_plant.py --effects-only <name> [<name> ...]   (re-rip just the plants.json "effects", leave the
                                                          rest of the export and rip_results.json untouched)
"""
import json
import os
import shutil
import subprocess
import sys
import traceback
from pathlib import Path

from PIL import Image

TOOLS_DIR = Path(__file__).resolve().parent
WORK = Path("/mnt/d/PvZ2RipTest/rip_work")
EXPORT_WIN_ROOT = Path("/mnt/d/PvZ2RipTest/export_all")
POPSTUDIO_EXE = r"D:\PvZ\ReverseEngineering\PopStudio-src\PopStudio.ConsoleProject\bin\Release\net9.0\win-x64\PopStudio.exe"
WW2OGG_EXE = r"D:\PvZ\ReverseEngineering\PvZRipTools\tools\ww2ogg\ww2ogg.exe"
WW2OGG_PCB = r"D:\PvZ\ReverseEngineering\PvZRipTools\tools\ww2ogg\packed_codebooks_aoTuV_603.bin"
PAM_COMPOSITOR = TOOLS_DIR / "pam_compositor.py"
BNK_EXTRACT = TOOLS_DIR / "bnk_extract.py"

sys.path.insert(0, str(TOOLS_DIR))
from bnk_extract import extract_bnk  # noqa: E402
import plant_sounds  # noqa: E402
import check_roof


def to_windows_path(p: Path) -> str:
    s = str(p.resolve())
    assert s.startswith("/mnt/d/"), f"not on D: drive: {s}"
    return "D:\\" + s[len("/mnt/d/"):].replace("/", "\\")


def run_popstudio_decode_pam(pam_file: Path):
    """Decodes a PAM to <name>.pam.json beside it (once: an existing decode is reused).

    PopStudio's console build does not exit after the job (it sits reading the closed stdin), and killing
    the WSL-side wrapper leaves the Windows process behind - dozens of them once made the PC crawl. So it
    is started from PowerShell, which waits for the finished file and then stops that process itself."""
    out = Path(str(pam_file)[:-4] + ".pam.json")
    if out.exists() and out.stat().st_mtime >= pam_file.stat().st_mtime and _is_json(out):
        return out
    win_path = to_windows_path(pam_file)
    win_out = to_windows_path(out)
    ps = (
        f"$p = Start-Process -FilePath '{POPSTUDIO_EXE}' -ArgumentList '\"{win_path}\"','180' -PassThru -WindowStyle Hidden; "
        f"$p.PriorityClass = 'BelowNormal'; $deadline = (Get-Date).AddSeconds(120); $size = -1; "
        f"while ((Get-Date) -lt $deadline -and -not $p.HasExited) {{ Start-Sleep -Milliseconds 700; "
        f"$f = Get-Item -LiteralPath '{win_out}' -ErrorAction SilentlyContinue; "
        f"if ($f -and $f.Length -gt 0 -and $f.Length -eq $size) {{ break }}; if ($f) {{ $size = $f.Length }} }}; "
        f"if (-not $p.HasExited) {{ Stop-Process -Id $p.Id -Force }}"
    )
    subprocess.run(["powershell.exe", "-NoProfile", "-Command", ps], capture_output=True, timeout=150)
    if not out.exists() or not _is_json(out):
        raise RuntimeError(f"DecodePam did not produce {out}")
    return out


def _is_json(path: Path) -> bool:
    try:
        with open(path, encoding="utf-8-sig") as f:
            json.load(f)
        return True
    except (OSError, ValueError):
        return False


def run_pam_compositor(pam_json, resources_json, atlas_png, group_id, out_dir: Path, skip_image_suffix: str = "",
                       anchor: str = "standing", anchor_clips: str = "", anchor_x_shift: float = 0, anchor_median: bool = False, image_drop: dict = None):
    out_dir.mkdir(parents=True, exist_ok=True)
    result = subprocess.run(
        ["python3", str(PAM_COMPOSITOR), str(pam_json), str(resources_json), str(atlas_png), group_id,
         "--all", str(out_dir), "--anchor", anchor],
        capture_output=True, text=True,
        env={**os.environ, "PAM_SKIP_IMAGE_SUFFIX": skip_image_suffix, "PAM_ANCHOR_CLIPS": anchor_clips, "PAM_ANCHOR_X_SHIFT": str(anchor_x_shift), "PAM_ANCHOR_MEDIAN": "1" if anchor_median else "0",
             "PAM_IMAGE_DROP": json.dumps(image_drop or {})},
    )
    if result.returncode != 0:
        raise RuntimeError(f"pam_compositor failed: {result.stdout}\n{result.stderr}")
    if not (out_dir / "manifest.tsv").exists():
        raise RuntimeError(f"pam_compositor did not produce manifest.tsv: {result.stdout}")
    return result.stdout.strip()


def convert_wems_to_ogg(wem_dir: Path, ogg_dir: Path):
    ogg_dir.mkdir(parents=True, exist_ok=True)
    wems = sorted(wem_dir.glob("*.wem"))
    if not wems:
        return 0
    bat_lines = ["@echo off"]
    raw_ogg_dir_win = to_windows_path(ogg_dir)
    for wem in wems:
        wem_win = to_windows_path(wem)
        raw_ogg_win = f"{raw_ogg_dir_win}\\{wem.stem}_raw.ogg"
        bat_lines.append(f'"{WW2OGG_EXE}" "{wem_win}" --pcb "{WW2OGG_PCB}" -o "{raw_ogg_win}"')
    bat_path = wem_dir / "convert.bat"
    bat_path.write_text("\r\n".join(bat_lines) + "\r\n")
    bat_win = to_windows_path(bat_path)
    subprocess.run(["bash", "-c", f'cmd.exe /c "{bat_win}"'], capture_output=True, text=True, timeout=120)

    converted = 0
    wav_tmp = ogg_dir / "_tmp.wav"
    for wem in wems:
        raw_ogg = ogg_dir / f"{wem.stem}_raw.ogg"
        clean_ogg = ogg_dir / f"{wem.stem}.ogg"
        if not raw_ogg.exists():
            continue
        r1 = subprocess.run(["ffmpeg", "-y", "-v", "error", "-i", str(raw_ogg), str(wav_tmp)],
                             capture_output=True, text=True)
        if r1.returncode != 0 or not wav_tmp.exists():
            continue
        r2 = subprocess.run(["ffmpeg", "-y", "-v", "error", "-i", str(wav_tmp), "-c:a", "libvorbis", "-q:a", "5",
                              str(clean_ogg)], capture_output=True, text=True)
        raw_ogg.unlink()
        if wav_tmp.exists():
            wav_tmp.unlink()
        if r2.returncode == 0 and clean_ogg.exists():
            converted += 1
    return converted


# UI_SEEDPACKETS_*.PNG (unlike every PLANT*.PNG body atlas) comes out of the
# PTX->PNG conversion with R and B swapped. Its .PTX header's pixel-format
# field is 0, where every plant body atlas's is 147 - whatever tool did the
# conversion decodes format 147 correctly but gets format 0's channel order
# wrong. Confirmed by sampling: the raw UI_SEEDPACKETS crop for FirePeashooter
# is dominated by (0,0,192)/(0,96,224) blues, which is exactly FirePeashooter's
# real red/orange (192,0,0)/(224,96,0) with R and B swapped, while every body
# atlas (which renders correctly in-game) samples fine as-is. Fixing the
# upstream converter isn't practical here, so swap it back at the one point
# this atlas is ever read - if a future icon source atlas turns out to need
# the same fix, key this off the .PTX header's format field instead of the
# filename.
def crop_seedpacket(seedpacket: dict, out_png: Path, frames_dir: Path = None) -> str:
    """Always R/B-swaps UI_SEEDPACKETS tiles (confirmed by eye for every shipped plant AND Dusk
    Lobber - a green body with purple thorns is the correct look). An automatic "does the packet
    match the body frames" heuristic was tried and was WRONG for Dusk Lobber, because its body
    frames render blue for a different reason (see README "Known issues"); don't reintroduce it.
    `frames_dir` is accepted and ignored so callers don't break."""
    atlas = Image.open(seedpacket["atlas_png"]).convert("RGBA")
    note = "raw"
    if Path(seedpacket["atlas_png"]).name.upper().startswith("UI_SEEDPACKETS"):
        r, g, b, a = atlas.split()
        atlas = Image.merge("RGBA", (b, g, r, a))
        note = "R/B swapped (atlas default)"
    ax, ay, aw, ah = seedpacket["rect"]
    crop = atlas.crop((ax, ay, ax + aw, ay + ah))
    out_png.parent.mkdir(parents=True, exist_ok=True)
    crop.save(out_png)
    return note


def rip_effects(entry: dict, export_dir: Path, work_dir: Path) -> list:
    """Extra animated effects a plant spawns on its own (plants.json "effects": a list of
    {"name", "pam", optional "atlas_png"/"group_id" (default: the plant's), "hold_frames", "fade_frames"}).
    Chilly Pepper's CHILLYPEPPER_TILE_ICE (the ice patch left on every tile of its lane) is the first.
    Each one is composited like a projectile and exported to <export>/effects/<name>/frames, plus an
    effect.json with the optional hold/fade extension the Unity importer appends to the clip (the PAM
    just stops on its last frame; the game decides when the effect goes away). Returns status lines."""
    msgs = []
    for fx in entry.get("effects") or []:
        name = fx["name"]
        try:
            fx_json = run_popstudio_decode_pam(Path(fx["pam"]))
            fx_frames = work_dir / f"effect_{name}_frames"
            if fx_frames.exists():
                shutil.rmtree(fx_frames)
            msg = run_pam_compositor(fx_json, entry["resources_json"],
                                     fx.get("atlas_png", entry["atlas_png"]),
                                     fx.get("group_id", entry["group_id"]), fx_frames, anchor="lowest")
            dest = export_dir / "effects" / name
            if dest.exists():
                shutil.rmtree(dest)
            dest.mkdir(parents=True)
            shutil.copytree(fx_frames, dest / "frames")
            keep = fx.get("labels")
            if keep:
                # "labels": keep only these clips (a PAM often carries random variants of the same effect;
                # the unused ones would only cost bundle size). Folders and manifest entries are filtered.
                for child in list((dest / "frames").iterdir()):
                    if child.is_dir() and child.name not in keep:
                        shutil.rmtree(child)
                mj = dest / "frames" / "manifest.json"
                if mj.exists():
                    data = json.load(open(mj))
                    json.dump({k: v for k, v in data.items() if k.split("/")[0] in keep}, open(mj, "w"), indent=2)
                mt = dest / "frames" / "manifest.tsv"
                if mt.exists():
                    lines = [l for l in open(mt).read().splitlines() if l.split("\t")[0] in keep]
                    open(mt, "w").write("\n".join(lines) + "\n")
            with open(dest / "effect.json", "w") as f:
                # frame_rate: the effect PAM's own (24 for some, 30 for others); the importer uses it for this
                # effect's clip instead of the plant's rate.
                json.dump({"hold_frames": int(fx.get("hold_frames", 0)),
                           "fade_frames": int(fx.get("fade_frames", 0)),
                           "frame_rate": float(json.load(open(fx_json)).get("frame_rate", 0))}, f, indent=2)
            msgs.append(f"effect {name}: {msg}")
        except Exception as e:
            msgs.append(f"effect {name}: FAILED: {e}")
    return msgs


def rip_plant(entry: dict) -> dict:
    name = entry["name"]
    plant_work = WORK / name
    if plant_work.exists():
        shutil.rmtree(plant_work)
    plant_work.mkdir(parents=True)

    pam_json = run_popstudio_decode_pam(Path(entry["pam_file"]))

    frames_dir = plant_work / "frames"
    compositor_msg = run_pam_compositor(pam_json, entry["resources_json"], entry["atlas_png"],
                                         entry["group_id"], frames_dir,
                                         skip_image_suffix=entry.get("skip_image_suffix", ""),
                                         anchor_clips=",".join(entry.get("anchor_clips", [])), anchor_x_shift=entry.get("anchor_x_shift", 0), anchor_median=bool(entry.get("anchor_median", False)),
                                         image_drop=entry.get("image_drop"))

    wem_dir = plant_work / "wem"
    try:
        wem_ids = extract_bnk(Path(entry["bnk"]), wem_dir)
    except ValueError as e:
        # Some plant banks are an empty 32-byte header (e.g. PLANT_PRIMALSUNFLOWER.BNK): the plant's
        # sounds live in shared banks, which plant_sounds.py below resolves and rips on its own.
        print(f"    {entry['name']}: no embedded media in its own bank ({e})")
        wem_ids = []

    sounds_dir = plant_work / "sounds"
    n_converted = convert_wems_to_ogg(wem_dir, sounds_dir)

    export_dir = EXPORT_WIN_ROOT / name
    if export_dir.exists():
        shutil.rmtree(export_dir)
    (export_dir / "frames").parent.mkdir(parents=True, exist_ok=True)
    shutil.copytree(frames_dir, export_dir / "frames")
    shutil.copytree(sounds_dir, export_dir / "sounds")

    projectile_msg = None
    impact_msg = None
    projectile = entry.get("projectile")
    if projectile:
        if projectile.get("attached_pam"):
            try:
                proj_pam_json = run_popstudio_decode_pam(Path(projectile["attached_pam"]))
                proj_frames = plant_work / "projectile_frames"
                # The projectile art can live in another atlas than the plant's (Mega Gatling's giant
                # pea is in LEVELCOMMON): optional "atlas_png"/"group_id" in the projectile block.
                projectile_msg = run_pam_compositor(proj_pam_json, entry["resources_json"],
                                                      projectile.get("atlas_png", entry["atlas_png"]),
                                                      projectile.get("group_id", entry["group_id"]), proj_frames, anchor="lowest")
                shutil.copytree(proj_frames, export_dir / "projectile" / "frames")
            except Exception as e:
                projectile_msg = f"FAILED: {e}"
        if projectile.get("impact_pam"):
            try:
                hit_pam_json = run_popstudio_decode_pam(Path(projectile["impact_pam"]))
                hit_frames = plant_work / "projectile_hit_frames"
                # The impact art can be in yet another atlas than the projectile's (Sling Pea's splat is in LEVELCOMMON):
                # optional "impact_atlas_png"/"impact_group_id" in the projectile block.
                impact_msg = run_pam_compositor(hit_pam_json, entry["resources_json"],
                                                  projectile.get("impact_atlas_png", projectile.get("atlas_png", entry["atlas_png"])),
                                                  projectile.get("impact_group_id", projectile.get("group_id", entry["group_id"])), hit_frames, anchor="lowest")
                shutil.copytree(hit_frames, export_dir / "projectile_hit" / "frames")
            except Exception as e:
                impact_msg = f"FAILED: {e}"

    effects_msg = rip_effects(entry, export_dir, plant_work)

    seedpacket_ok = False
    seedpacket = entry.get("seedpacket")
    if seedpacket:
        try:
            seed_note = crop_seedpacket(seedpacket, export_dir / "seedpacket" / f"SPR_SeedPacket_{entry['camel']}.png",
                                        export_dir / "frames")
            print(f"    seed packet: {seed_note}")
            seedpacket_ok = True
            try:
                import make_cards   # every plant ships the full Bloom & Doom card, not the bare PvZ2 icon
                print(f"    seed card: {make_cards.card_for_dir(str(export_dir))}")
            except Exception as card_error:
                print(f"    seed card FAILED: {card_error}")
        except Exception:
            seedpacket_ok = False

    # Frame-driven sound events (PlaySample commands in the PAM -> GLOBAL_DATA.BNK events ->
    # WEM ids) + any shared-bank sounds they use. See plant_sounds.py / README "Sounds".
    sounds_msg = None
    try:
        written = plant_sounds.write_manifests(entry, export_dir)
        n_shared = plant_sounds.extract_shared_sounds(entry, [m for _, m, _ in written if m], export_dir)
        n_events = sum(len(a["events"]) for _, m, _ in written if m for a in m["animations"])
        sounds_msg = f"{n_events} sound event(s), {n_shared} shared sound(s) ripped"
    except Exception as e:
        sounds_msg = f"FAILED: {e}"

    return {
        "name": name,
        "frames_msg": compositor_msg,
        "sounds_msg": sounds_msg,
        "wem_total": len(wem_ids),
        "ogg_converted": n_converted,
        "projectile_msg": projectile_msg,
        "impact_msg": impact_msg,
        "effects_msg": effects_msg,
        "seedpacket_ok": seedpacket_ok,
        "export_dir": str(export_dir),
    }


def main():
    with open(TOOLS_DIR / "plants.json") as f:
        plants = json.load(f)

    if len(sys.argv) > 1 and sys.argv[1] == "--effects-only":
        # Re-rip only the "effects" of the named plants: the plant's own frames/sounds/seed packet and
        # rip_results.json are left exactly as they are.
        names = set(sys.argv[2:])
        rc = 0
        for entry in [p for p in plants if p["name"] in names]:
            work_dir = WORK / entry["name"]
            work_dir.mkdir(parents=True, exist_ok=True)
            for m in rip_effects(entry, EXPORT_WIN_ROOT / entry["name"], work_dir):
                print(f"{entry['name']}: {m}")
                rc |= m.find("FAILED") >= 0
        sys.exit(rc)

    if len(sys.argv) > 1 and sys.argv[1] == "--all":
        targets = plants
    else:
        names = set(sys.argv[1:])
        targets = [p for p in plants if p["name"] in names]

    # Roof rule (check_roof.py): the plants already in the mod must still agree with their "shot" before anything new is ripped.
    wrong = check_roof.problems()
    if wrong:
        sys.exit("roof rule broken, fix these first:\n  " + "\n  ".join(wrong))

    results = []
    failures = []
    for entry in targets:
        try:
            check_roof.require_shot(entry)   # no default: does its shot clear the roof slope?
            res = rip_plant(entry)
            results.append(res)
            extras = []
            if res["projectile_msg"]:
                extras.append(f"proj={'OK' if not res['projectile_msg'].startswith('FAILED') else 'FAIL'}")
            if res["impact_msg"]:
                extras.append(f"hit={'OK' if not res['impact_msg'].startswith('FAILED') else 'FAIL'}")
            for m in res.get("effects_msg") or []:
                extras.append(f"[{m}]")
            if res["seedpacket_ok"]:
                extras.append("seed=OK")
            if res.get("sounds_msg"):
                extras.append(f"events: {res['sounds_msg']}")
            extra_str = f" | {' '.join(extras)}" if extras else ""
            print(f"OK  {entry['name']}: {res['frames_msg']} | wem {res['ogg_converted']}/{res['wem_total']}{extra_str}")
        except Exception as e:
            failures.append((entry["name"], str(e)))
            print(f"FAIL {entry['name']}: {e}")
            traceback.print_exc()

    print(f"\n{len(results)} succeeded, {len(failures)} failed")
    with open(TOOLS_DIR / "rip_results.json", "w") as f:
        json.dump({"results": results, "failures": failures}, f, indent=2)


if __name__ == "__main__":
    main()
