#!/usr/bin/env python3
"""Stage the art of the Plant Food overlays for unity/Assets/Editor/PvZPlantFoodBuilder.cs.

The Plant Food clips are NOT added to the plants' own bundles (those carry hand-tuned events, controllers and anchors).
They become separate skin-shaped prefabs in one bundle, pvzplantfoodbundle, which the mod draws over the plant during a
burst (CoreLib PlantSkinOverlay). This script writes D:/PvZ2RipTest/plantfood_art/<prefab>/{*.png, sounds/*.ogg} and
spec.json (states, frames, pivots, events).

Anchors: a plant keeps whatever anchor its imported prefab has - it is read back from the pivot of one of its
imported idle frames (so retunes are honoured), never recomputed.

Usage: plantfood_art.py            (needs the plants' export_all folders and imported Unity folders)
"""
import hashlib
import json
import multiprocessing
import os
import re
import shutil
import sys
import traceback
from pathlib import Path

from PIL import Image, ImageChops

import pam_compositor
import plant_sounds
import rip_plant

TOOLS = Path(__file__).resolve().parent
EXPORT = Path("/mnt/d/PvZ2RipTest/export_all")
OUT = Path("/mnt/d/PvZ2RipTest/plantfood_art")
UNITY = TOOLS / "unity/Assets/plantrip"
PLANTS = {p["name"]: p for p in json.loads((TOOLS / "plants.json").read_text())}
FPS = 30
FADE = 60

_assets = {}
_anchors = {}


def pam(name):
    if name not in _assets:
        e = PLANTS[name]
        pam_compositor.IMAGE_DROP = e.get("image_drop") or {}
        pam_compositor.SKIP_IMAGE_SUFFIX = e.get("skip_image_suffix", "")
        _assets[name] = pam_compositor.PamAsset(e["pam_file"].replace(".PAM", ".pam.json"), e["resources_json"],
                                                e["atlas_png"], e["group_id"])
    return _assets[name]


def anchor(name):
    """(x, y) of the plant's anchor on the PAM canvas, from an imported idle frame's pivot."""
    if name not in _anchors:
        plant_dir = UNITY / name.lower() / "models/default/plant"
        # "idle", or the first idle-like clip of a plant with several (stage / tier idles).
        clip = plant_dir / "idle/idle.anim"
        if not clip.exists():
            clip = sorted(plant_dir.glob("*idle*/*.anim"))[0]
        folder = clip.parent
        # The first sprite the idle CLIP shows: the folder can hold leftover frames of an earlier import.
        first = re.search(r"guid: (\w+)", clip.read_text().split("m_PPtrCurves:")[1].split("m_SampleRate")[0]).group(1)
        png = next(Path(str(m)[:-len(".meta")]) for m in folder.glob("*.png.meta") if f"guid: {first}" in m.read_text())
        meta = (png.parent / (png.name + ".meta")).read_text()
        px, py = map(float, re.search(r"spritePivot: \{x: ([-\d.e]+), y: ([-\d.e]+)\}", meta).groups())
        w, h = Image.open(png).size
        m = json.loads((EXPORT / name / "frames/manifest.json").read_text())
        left, top, right, bottom = m[f"{folder.name}/{png.name}"]["bbox"]
        # The importer may have padded the frame (right / top) to a multiple of 4: the left and bottom edges stay.
        _anchors[name] = (left + px * w, bottom - py * h)
        print(f"  {name}: anchor on the canvas {_anchors[name]}")
    return _anchors[name]


def frame_number(path):
    return int(re.search(r"_(\d+)\.png$", path.name).group(1))


class Prefab:
    def __init__(self, name):
        self.dir = OUT / name
        shutil.rmtree(self.dir, ignore_errors=True)
        (self.dir / "sounds").mkdir(parents=True)
        self.spec = {"name": name, "states": []}
        self.files = {}

    def sprite(self, image, px, py):
        """Pads to a multiple of 4 (right / top, so left and bottom stay), stores once per distinct image + pivot."""
        w, h = image.size
        pw, ph = (w + 3) & ~3, (h + 3) & ~3
        padded = Image.new("RGBA", (pw, ph), (0, 0, 0, 0))
        padded.paste(image, (0, ph - h))
        px, py = px * w / pw, py * h / ph
        key = hashlib.md5(padded.tobytes()).hexdigest() + f"_{pw}x{ph}_{px:.5f}_{py:.5f}"
        if key not in self.files:
            self.files[key] = f"s{len(self.files):04d}.png"
            padded.save(self.dir / self.files[key])
        return {"file": self.files[key], "px": px, "py": py}

    def state(self, name, frames, loop=False, next_state="", sounds=(), attacks=()):
        events = [{"frame": f, "function": "PlaySound", "sound": self.sound(*s)} for f, *s in sounds]
        events = [e for e in events if e["sound"]]
        events += [{"frame": f, "function": "ExecuteAttack", "sound": ""} for f in attacks]
        self.spec["states"].append({"name": name, "fps": FPS, "loop": loop, "next": next_state,
                                    "frames": frames, "events": sorted(events, key=lambda e: e["frame"])})

    def sound(self, plant, wem, bank=None):
        src = EXPORT / plant / "sounds" / f"{wem}.ogg"
        if not src.exists():
            tmp = rip_plant.WORK / f"pf_{wem}_{os.getpid()}"
            shutil.rmtree(tmp, ignore_errors=True)
            plant_sounds.extract_wems(plant_sounds.SOUNDBANKS / bank, {wem}, tmp / "wem")
            rip_plant.convert_wems_to_ogg(tmp / "wem", tmp / "ogg")
            src = next((tmp / "ogg").glob("*.ogg"), None)
            if src is None:
                print(f"  {plant}: sound {wem} is not in {bank}")
                return None
        shutil.copy(src, self.dir / "sounds" / f"{wem}.ogg")
        return f"sounds/{wem}.ogg"

    def save(self):
        (self.dir / "spec.json").write_text(json.dumps(self.spec, indent=1))
        print(f"{self.spec['name']}: " + ", ".join(f"{s['name']}={len(s['frames'])}" for s in self.spec["states"])
              + f" ({len(self.files)} sprites)")


def rendered(prefab, plant, label, canvas=1600, clip_left=None):
    """Frames of a PAM label, anchored like the plant. clip_left: nothing left of that canvas x is drawn (soft edge)."""
    asset = pam(plant)
    start, end = next((s, e) for lbl, s, e in asset.label_ranges() if lbl == label)
    ax, ay = anchor(plant)
    frames = []
    for i in range(start, end + 1):
        image = asset.render_global_frame(i, canvas, (800, 800))
        if clip_left is not None:
            # A soft edge: nothing up to clip_left, then fading in over FADE pixels.
            ramp = Image.new("L", image.size, 255)
            ramp.paste(0, (0, 0, int(clip_left), image.height))
            step = Image.linear_gradient("L").rotate(90).resize((FADE, image.height))
            ramp.paste(step, (int(clip_left), 0))
            image.putalpha(ImageChops.multiply(image.getchannel("A"), ramp))
        bbox = image.getbbox() or (int(ax), int(ay) - 1, int(ax) + 1, int(ay))
        crop = image.crop(bbox)
        frames.append(prefab.sprite(crop, (ax - bbox[0]) / crop.width, (bbox[3] - ay) / crop.height))
    return frames


def exported(prefab, plant, label):
    """Frames already in the plant's export folder (labels the plant import leaves out, or upgraded looks)."""
    folder = EXPORT / plant / "frames" / label
    m = json.loads((EXPORT / plant / "frames/manifest.json").read_text())
    ax, ay = anchor(plant)
    frames = []
    for png in sorted(folder.glob("*.png"), key=frame_number):
        left, top, right, bottom = m[f"{label}/{png.name}"]["bbox"]
        image = Image.open(png).convert("RGBA")
        frames.append(prefab.sprite(image, (ax - left) / image.width, (bottom - ay) / image.height))
    return frames


# The plants whose overlay is just PvZ2's Plant Food clips: prefab -> (plants.json name, "state:label[*]>..."). A "*" loops
# (the mod plays "off" to end it). Sounds are the clips' own PlaySample commands, baked on the same frames.
AUTO = {
    "ultomato": ("ULTOMATO", "on:plantfood"),
    "primal_peashooter": ("PRIMAL_PEASHOOTER", "loop:plantfood*"),
    "electric_peashooter": ("ELECTRIC_PEASHOOTER", "on:plantfood"),
    "sourshot": ("SOURSHOT", "on:pf"),
    "firepeashooter": ("FIREPEASHOOTER", "on:plantfood>loop:plantfood_loop*;off:plantfood_end"),
    "homingthistle": ("HOMINGTHISTLE", "on:plantfood>loop:plantfood_loop*;off:plantfood_end"),
    "dartichoke": ("DARTICHOKE", "on:plantfood>loop:plantfood_loop*;off:plantfood_end"),
    "slingpea": ("SLINGPEA", "on:plantfood"),
    "citron": ("CITRON", "on:plantfood"),
    "akee": ("AKEE", "on:plantfood"),
    "pepperpult": ("PEPPERPULT", "on:plantfood"),
    "coconutcannon": ("COCONUTCANNON", "on:plantfood"),
    "banana": ("BANANA", "on:plantfood"),
    "missile_toe": ("MISSILE_TOE", "on:plantfood"),
    "dusklobber": ("DUSKLOBBER", "on:plantfood"),
    "applemortar": ("APPLEMORTAR", "on:plantfood"),
    "dandelion": ("DANDELION", "on:plantfood_on>mid:plantfood>end:plantfood_end"),
    "sakura": ("SAKURA", "on:plantfood"),
    "bowlingbulb": ("BOWLINGBULB", "on:plantfood_on>one:plantfood1>two:plantfood2>three:plantfood3"),
    "lightningreed": ("LIGHTNINGREED", "on:plantfood"),
    "electricblueberry": ("ELECTRICBLUEBERRY", "on:plantfood"),
    "springbean": ("SPRINGBEAN", "on:plantfood"),
    "stallia": ("STALLIA", "on:plantfood"),
    "stunion": ("STUNION", "on:plantfood_on>mid:plantfood>end:plantfood_off"),
    "cold_snapdragon": ("COLD_SNAPDRAGON", "on:plantfood"),
    "voltsnapdragon": ("VOLTSNAPDRAGON", "on:plantfood"),
    "phatbeets": ("PHATBEETS", "on:plantfood"),
    "wasabiwhip": ("WASABIWHIP", "on:plantfood_on>loop:plantfood*;off:plantfood_off"),
    "thornwhip": ("THORNWHIP", "on:plantfood"),
    "cornfettipopper": ("CORNFETTIPOPPER", "on:plantfood"),
    "bamboospartan": ("BAMBOOSPARTAN", "slam:pf_attack*"),
    "chardguard": ("CHARDGUARD", "on:plantfood"),
    "nightshade": ("NIGHTSHADE", "on:plantfood"),
    "ghostpepper": ("GHOSTPEPPER", "on:plantfood_start>loop:plantfood_loop*;off:plantfood_end"),
    "hammeruit": ("HAMMERUIT", "on:plantfood"),
    "pyroak": ("PYROAK", "on:plantfood"),
    "magnifying_grass": ("MAGNIFYING_GRASS", "on:plantfood_on>loop:plantfood*;off:plantfood_off"),
    "jackolantern": ("JACKOLANTERN", "on:plantfood"),
    "grimrose": ("GRIMROSE", "on:plantfood_start>loop:plantfood_loop*;off:plantfood_end"),
    "buttercup": ("BUTTERCUP", "on:plantfood"),
    "headbutter_lettuce": ("HEADBUTTER_LETTUCE", "on:plantfood_on>loop:plantfood_loop*;off:plantfood_off"),
    "hocus_crocus": ("HOCUS_CROCUS", "on:plantfood_start>loop:plantfood_loop*;off:plantfood_end"),
    "kiwibeast": ("KIWIBEAST", "on:plantfood_stage3"),
    "primal_wallnut": ("PRIMAL_WALLNUT", "on:plantfood_on>loop:plantfood*;worn:plantfood2*;off:plantfood_off"),
    "explodeonut": ("EXPLODEONUT", "on:plantfood_on>loop:plantfood*;worn:plantfood2*;off:plantfood_off"),
    "peanut": ("PEANUT", "on:plantfood_on>loop:plantfood*;off:plantfood_off"),
    "sweetpotato": ("SWEETPOTATO", "on:plantfood"),
    "hotdate": ("HOTDATE", "on:plantfood_on>mid:plantfood>end:plantfood_off"),
    "celerystalker": ("CELERYSTALKER", "on:plantfood_on>mid:plantfood>end:plantfood_off"),
    "chilibean": ("CHILIBEAN", "on:plantfood"),
    "primal_potatomine": ("PRIMAL_POTATOMINE", "on:plantfood_on>mid:plantfood>end:plantfood_off"),
    "primal_sunflower": ("PRIMAL_SUNFLOWER", "on:plantfood_on>mid:plantfood>end:plantfood_off"),
    "sunbean": ("SUNBEAN", "on:plantfood_on>loop:plantfood*"),
    "vamporcini": ("VAMPORCINI", "on:pf_start>mid:pf_loop>end:pf_end"),
    "aloe": ("ALOE", "on:plantfood_start>loop:plantfood_loop*;off:plantfood_end"),
    "lemonaid": ("LEMONAID", "on:plantfood"),
    "znakelily": ("ZNAKELILY", "on:plantfood"),
    "sweetheartsnare": ("SWEETHEARTSNARE", "on:plantfood_on"),
    "devourbloom": ("DEVOURBLOOM", "on:plantfood_on>mid:plantfood_replicate_attack>end:plantfood_off"),
    "snappea": ("SNAPPEA", "on:burrow_start>loop:burrow_loop*;fire:head_fire_pf_start>firing:head_fire_pf_loop*;end:head_fire_pf_end"),
    "iceweed": ("ICEWEED", "on:stage1_pf_start>loop:stage1_pf_loop*;off:stage1_pf_end"),
    "guacodile": ("GUACODILE", "on:plantfood"),
    "boomberry": ("BOOMBERRY", "on:plantfood"),
}


def event_sounds(plant, frame_index, count):
    """(frame, plant, wem, bank) for the PlaySample commands of the PAM frames of one label."""
    entry = PLANTS[plant]
    data = json.loads(Path(entry["pam_file"].replace(".PAM", ".pam.json")).read_text())
    out = []
    for i in range(count):
        for command in data["main_sprite"]["frame"][frame_index + i].get("command", []):
            if command["command"] not in ("PlaySample", "play_sound"):
                continue
            event = command["parameter"].split(",")[0]
            layers = plant_sounds.resolve_sample(event, Path(entry["bnk"]))
            if not layers:
                print(f"  {plant}: sound {event} not found")
                continue
            for layer in layers:
                # The first take of each layer: no random picks (stacked plants get loud).
                wem = layer["sounds"][0]
                bank = layer["banks"][str(wem)]
                if bank:
                    out.append((i, plant, wem, bank))
    return out


def auto(name):
    plant, chain = AUTO[name]
    p = Prefab(name)
    asset = pam(plant)
    ranges = {lbl: (s, e) for lbl, s, e in asset.label_ranges()}
    # ">" leads into the next state when played; ";" starts a state the code plays itself.
    parts = re.split(r"([>;])", chain)
    states = [(parts[i].split(":"), parts[i + 1] if i + 1 < len(parts) else "") for i in range(0, len(parts), 2)]
    for i, ((state, label), separator) in enumerate(states):
        loop = label.endswith("*")
        label = label.rstrip("*")
        start, end = ranges[label]
        next_state = states[i + 1][0][0] if separator == ">" and not loop else ""
        p.state(state, rendered(p, plant, label), loop=loop, next_state=next_state,
                sounds=event_sounds(plant, start, end - start + 1))
    p.save()


def blockoli():
    """The swing, then the plant with its two shields (the PvZ2 shield poses, from the export)."""
    p = Prefab("blockoli")
    asset = pam("BLOCKOLI")
    ranges = {lbl: (s, e) for lbl, s, e in asset.label_ranges()}

    def clip(state, label, **kw):
        start, end = ranges[label]
        p.state(state, rendered(p, "BLOCKOLI", label), sounds=event_sounds("BLOCKOLI", start, end - start + 1), **kw)

    clip("on", "plantfood_start", next_state="mid")
    clip("mid", "plantfood_loop", next_state="shield")
    clip("shield", "plantfood_shield_start", next_state="loop")
    p.state("loop", exported(p, "BLOCKOLI", "idle_with_shield"), loop=True)
    p.state("attack_start", exported(p, "BLOCKOLI", "attack_shield_start"), next_state="attack_loop")
    p.state("attack_loop", exported(p, "BLOCKOLI", "attack_shield_loop"), loop=True)
    p.state("attack_end", exported(p, "BLOCKOLI", "attack_shield_end"), next_state="loop")
    p.save()


def infinut():
    """The Plant Food clip with its two sounds (PvZ2 plays them from the engine, they are not in the PAM): the
    Plant Food cue, then the hologram's spawn sound as the force field comes up (frame 15)."""
    p = Prefab("infinut")
    start, end = next((s, e) for lbl, s, e in pam("INFINUT").label_ranges() if lbl == "plantfood")
    bank = "PLANT_INFINUT.BNK"
    p.state("on", rendered(p, "INFINUT", "plantfood"),
            sounds=event_sounds("INFINUT", start, end - start + 1)
            + [(0, "INFINUT", 141891613, bank), (15, "INFINUT", 561791385, bank)])
    p.save()


def infinut_shield():
    """Infi-nut's force field, one lane's panel (POPANIM_EFFECTS_INFINUT_PLANTFOOD_SHIELD): the skin of the shield
    segment plant the mod puts in every lane. Its own renderer: the panel's fading and pulsing are alphas on the sprite layers, which the plants' compositor
    does not pass down, and the PAM's positions are in 1200p units while the atlas is 1536p. The panel is
    made a little taller than a lane (so the lanes join up) and drawn ahead of its tile, on the side zombies come from:
    the anchor is 36 board pixels behind the panel's lower tip."""
    base = "/mnt/d/PvZ/ReverseEngineering/PvZ2-OBB-Rip/pvz2_original_unpacked/"
    folder = base + "IMAGES/768/FULL/EFFECTS/INFINUT_PLANTFOOD_SHIELD/"
    source = rip_plant.run_popstudio_decode_pam(Path(folder + "INFINUT_PLANTFOOD_SHIELD.PAM"))
    pam_compositor.IMAGE_DROP = {}
    pam_compositor.SKIP_IMAGE_SUFFIX = ""
    asset = pam_compositor.PamAsset(str(source), PLANTS["INFINUT"]["resources_json"],
                                    base + "ATLASES/PLANTHOLONUT_1536_00.PNG", "PlantHolonut_1536")
    scale, size, origin = 1536 / 1200, 900, (200, 200)

    def leaves(sprite, frame, matrix, alpha, out):
        frames = sprite["frame"]
        for _, layer in sorted(asset._replay(frames, max(0, min(frame, len(frames) - 1))).items()):
            world = pam_compositor.mat_mul(matrix, pam_compositor.to_matrix6(layer.get("transform")))
            a = alpha * (layer.get("color") or [1, 1, 1, 1])[3]
            if layer.get("sprite"):
                leaves(asset.pam["sprite"][layer["resource"]], layer.get("anim_frame_num", 0) or 0, world, a, out)
                continue
            crop, local = asset.image_rect_and_crop(layer["resource"])
            # The atlas art is 1536p, the PAM's units 1200p.
            shrink = (1 / scale, 0.0, 0.0, 1 / scale, 0.0, 0.0)
            out.append((pam_compositor.mat_mul(pam_compositor.mat_mul(world, local), shrink), a, crop))

    def frame_image(index):
        drawn = []
        leaves(asset.pam["main_sprite"], index, (1.0, 0.0, 0.0, 1.0, origin[0], origin[1]), 1.0, drawn)
        canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
        for matrix, alpha, crop in drawn:
            if alpha <= 0.001:
                continue
            a, b, c, d, tx, ty = pam_compositor.mat_invert(matrix)
            image = crop
            if alpha < 0.999:
                image = crop.copy()
                image.putalpha(image.getchannel("A").point(lambda v: int(v * alpha)))
            canvas.alpha_composite(image.transform((size, size), Image.AFFINE, (a, c, tx, b, d, ty),
                                                   resample=Image.BICUBIC))
        # Back up to the atlas' own pixels, the scale of the plants' art.
        return canvas.resize((round(size * scale), round(size * scale)), Image.BICUBIC)

    p = Prefab("infinut_shield")
    ranges = {lbl: (s, e) for lbl, s, e in asset.label_ranges()}
    steady = frame_image(ranges["plantfood_shieldIdle"][0])
    solid = steady.getchannel("A").point(lambda v: 255 if v > 40 else 0)
    left, top, right, bottom = solid.getbbox()
    tip = solid.crop((0, bottom - 3, solid.width, bottom)).getbbox()
    tip_x = (tip[0] + tip[2]) / 2
    # 255 px of panel over a lane of 100 board pixels (2.82 art pixels each), and a tenth more.
    grow = 1.1 * 100 * 2.82 / (bottom - top)
    ahead = 36 * 2.82

    def frames(label):
        out = []
        for i in range(ranges[label][0], ranges[label][1] + 1):
            image = frame_image(i)
            box = image.getbbox() or (int(tip_x), bottom - 1, int(tip_x) + 1, bottom)
            crop = image.crop(box)
            crop = crop.resize((max(1, round(crop.width * grow)), max(1, round(crop.height * grow))), Image.BICUBIC)
            out.append(p.sprite(crop, ((tip_x - box[0]) * grow - ahead) / crop.width,
                                (box[3] - bottom) * grow / crop.height))
        return out

    # "field", not "idle": the code plays it by name, and "idle" is never asked for.
    p.state("on", frames("plantfood_shieldON"), next_state="field")
    p.state("field", frames("plantfood_shieldIdle"), loop=True)
    p.state("damage1", frames("plantfood_shieldIdle_damage1"), loop=True)
    p.state("damage2", frames("plantfood_shieldIdle_damage2"), loop=True)
    p.save()


# Free effect art (no plant behind it), placed by the mod: the pieces of a Plant Food that fly, fall or sit on a zombie.
# prefab -> (PvZ2 effect folder under IMAGES/768, anchor, [(state, label, loop, next)]). Anchor: "center" of the art,
# "bottom" (stands on the ground), "ball" (the round head of a shot with a tail under it).
EFFECTS = {
    "fx_thorn": ("FULL/EFFECTS/SWEETHEARTSNARE_PROJECTILE", "center",
                 [("loop", "pf_projectile_loop", True, ""), ("end", "pf_projectile_end", False, "")]),
    "fx_saw": ("INITIAL/EFFECTS/ICEWEED_PROJECTILE", "bottom", [("loop", "animation", True, "")]),
    "fx_sawhit": ("INITIAL/EFFECTS/ICEWEED_PROJECTILE_HIT", "bottom", [("on", "animation", False, "")]),
    "fx_cloud": ("FULL/EFFECTS/LIGHTNINGREED_PLANTFOOD_CLOUD", "center",
                 [("on", "plant", False, "loop"), ("loop", "idle", True, ""), ("off", "die", False, "")]),
    "fx_leaf": ("FULL/EFFECTS/NIGHTSHADE_PROJECTILE", "center", [("loop", "animation", True, "")]),
    "fx_electroball": ("INITIAL/EFFECTS/ELECTRIC_PEASHOOTER_ELECTROBALL", "ball", [("loop", "animation3", True, "")]),
    "fx_electroball_small": ("INITIAL/EFFECTS/ELECTRIC_PEASHOOTER_ELECTROBALL", "ball",
                             [("loop", "animation5", True, "")]),
    "fx_stallia": ("INITIAL/EFFECTS/STALLIA_PF_EFFECT", "center", [("on", "animation", False, "")]),
    "fx_stallia_zombie": ("INITIAL/EFFECTS/STALLIA_ZOMBIE_EFFECT", "bottom", [("loop", "idle", True, "")]),
    "fx_sunburst": ("FULL/EFFECTS/SUNBEAN_PLANTFOOD_EFFECT_OVERLAY1", "center", [("on", "animation", False, "")]),
    "fx_sunglow": ("FULL/EFFECTS/SUNBEAN_PLANTFOOD_EFFECT_OVERLAY2", "bottom", [("loop", "animation", True, "")]),
}
PVZ2 = "/mnt/d/PvZ/ReverseEngineering/PvZ2-OBB-Rip/pvz2_original_unpacked/"
ATLAS_SCALE = 1536 / 1200


def effect_asset(folder):
    """The decoded effect PAM with whichever plant atlas holds its images."""
    directory = Path(PVZ2 + "IMAGES/768/" + folder)
    source = rip_plant.run_popstudio_decode_pam(next(f for f in directory.iterdir() if f.suffix.upper() == ".PAM"))
    ids = {i["name"].split("|")[-1] for i in json.loads(source.read_text())["image"]}
    resources = PLANTS["INFINUT"]["resources_json"]
    for group in json.loads(Path(resources).read_text())["groups"]:
        have = {r["id"]: r for r in group.get("resources", []) if "ax" in r}
        if ids <= set(have) and group.get("id", "").endswith("_1536"):
            atlas = have[next(iter(ids))]["parent"].replace("ATLASIMAGE_ATLAS_", "") + ".PNG"
            pam_compositor.IMAGE_DROP = {}
            pam_compositor.SKIP_IMAGE_SUFFIX = ""
            return pam_compositor.PamAsset(str(source), resources, PVZ2 + "ATLASES/" + atlas, group["id"])
    raise RuntimeError(f"no atlas group holds the images of {folder}")


def effect_frame(asset, index, size=1100, center=(1200 / 6, 1200 / 6)):
    """One frame, with the sprite layers' colours passed down (fades) and the 1536p atlas art fitted to the PAM's 1200p
    units, returned at the atlas' own pixel scale (the plants' art scale)."""
    width = round(size / ATLAS_SCALE)
    origin = (width / 2 - asset.pam.get("size", [390, 390])[0] / 2, width / 2 - asset.pam.get("size", [390, 390])[1] / 2)
    drawn = []

    def leaves(sprite, frame, matrix, color):
        frames = sprite["frame"]
        for _, layer in sorted(asset._replay(frames, max(0, min(frame, len(frames) - 1))).items()):
            world = pam_compositor.mat_mul(matrix, pam_compositor.to_matrix6(layer.get("transform")))
            tint = [a * b for a, b in zip(color, layer.get("color") or [1, 1, 1, 1])]
            if layer.get("sprite"):
                leaves(asset.pam["sprite"][layer["resource"]], layer.get("anim_frame_num", 0) or 0, world, tint)
                continue
            crop, local = asset.image_rect_and_crop(layer["resource"])
            if crop is None:
                continue
            shrink = (1 / ATLAS_SCALE, 0.0, 0.0, 1 / ATLAS_SCALE, 0.0, 0.0)
            drawn.append((pam_compositor.mat_mul(pam_compositor.mat_mul(world, local), shrink), tint, crop))

    leaves(asset.pam["main_sprite"], index, (1.0, 0.0, 0.0, 1.0, origin[0], origin[1]), [1, 1, 1, 1])
    canvas = Image.new("RGBA", (width, width), (0, 0, 0, 0))
    for matrix, tint, crop in drawn:
        if tint[3] <= 0.001:
            continue
        a, b, c, d, tx, ty = pam_compositor.mat_invert(matrix)
        image = crop
        if any(v < 0.999 for v in tint):
            image = Image.merge("RGBA", [band.point(lambda v, m=m: int(v * m)) for band, m in zip(crop.split(), tint)])
        canvas.alpha_composite(image.transform((width, width), Image.AFFINE, (a, c, tx, b, d, ty),
                                               resample=Image.BICUBIC))
    return canvas.resize((size, size), Image.BICUBIC)


def effect(name):
    folder, anchor_kind, states = EFFECTS[name]
    asset = effect_asset(folder)
    ranges = {lbl: (s, e) for lbl, s, e in asset.label_ranges()}
    images = {state: [effect_frame(asset, i) for i in range(ranges[label][0], ranges[label][1] + 1)]
              for state, label, _, _ in states}

    # One anchor for every state, taken from the fullest frame of the first looping one.
    reference = next((images[state] for state, _, loop, _ in states if loop), images[states[0][0]])
    best = max(reference, key=lambda im: sum(im.getchannel("A").histogram()[41:]))
    solid = best.getchannel("A").point(lambda v: 255 if v > 40 else 0)
    left, top, right, bottom = solid.getbbox()
    ax = (left + right) / 2
    ay = {"center": (top + bottom) / 2, "bottom": bottom, "ball": top + (right - left) / 2}[anchor_kind]

    p = Prefab(name)
    for state, _, loop, next_state in states:
        frames = []
        for image in images[state]:
            box = image.getbbox() or (int(ax), int(ay), int(ax) + 1, int(ay) + 1)
            crop = image.crop(box)
            frames.append(p.sprite(crop, (ax - box[0]) / crop.width, (box[3] - ay) / crop.height))
        p.state(state, frames, loop=loop, next_state=next_state)
    print(f"  {name}: {right - left}x{bottom - top} px")
    p.save()


def butter():
    """PvZ2's flying butter pat (one image), for the butters Headbutter Lettuce throws."""
    resources = json.loads(Path(PLANTS["INFINUT"]["resources_json"]).read_text())
    for group in resources["groups"]:
        for r in group.get("resources", []):
            if r.get("id") == "IMAGE_EFFECTS_KERNELPULT_PROJECTILE_BUTTER" and "ax" in r and group["id"].endswith("_1536"):
                atlas = Image.open(PVZ2 + "ATLASES/" + r["parent"].replace("ATLASIMAGE_ATLAS_", "") + ".PNG").convert("RGBA")
                image = atlas.crop((r["ax"], r["ay"], r["ax"] + r["aw"], r["ay"] + r["ah"]))
                p = Prefab("fx_butter")
                p.state("loop", [p.sprite(image, 0.5, 0.5)], loop=True)
                p.save()
                return
    raise RuntimeError("butter image not found")


def main():
    # "plantfood_art.py endurian snapdragon" restages only those prefabs.
    only = set(sys.argv[1:])
    if not only:
        shutil.rmtree(OUT, ignore_errors=True)

    if not only or "peapod" in only:
        p = Prefab("peapod")
        p.state("on", rendered(p, "PEAPOD", "plantfood_on"), next_state="loop")
        # The clips have no PlaySample: the normal launch sound on each of the five use_action frames of "plantfood".
        bnk = Path(PLANTS["PEAPOD"]["bnk"])
        throw = plant_sounds.resolve_sample("Play_Throw", bnk)[0]
        wem = throw["sounds"][0]
        sounds = [(f, "PEAPOD", wem, throw["banks"][str(wem)]) for f in (15, 47, 79, 111, 143)]
        p.state("loop", rendered(p, "PEAPOD", "plantfood"), next_state="off", sounds=sounds)
        p.state("off", rendered(p, "PEAPOD", "plantfood_off"))
        p.save()

    if not only or "megagatling" in only:
        p = Prefab("megagatling")
        storm = rendered(p, "MEGAGATLING", "plantfood")
        food = [(0, "MEGAGATLING", 873909881, "PLANT_PEANUT.BNK"), (0, "MEGAGATLING", 287910843, "PLANT_PEASHOOTER.BNK")]
        p.state("on", storm, next_state="loop", sounds=food)
        p.state("loop", storm, loop=True)
        p.save()

    if not only or "megagatling_stage2" in only:
        p = Prefab("megagatling_stage2")
        p.state("loop", exported(p, "MEGAGATLING", "idle_stage2"), loop=True)
        # The same five launch frames as the plain attack clip (PvZBundleBuilder.ExtraLaunchOffsets).
        p.state("attack", exported(p, "MEGAGATLING", "attack_stage2"), next_state="loop", attacks=(16, 19, 22, 25, 28))
        p.save()

    if not only or "snapdragon" in only:
        p = Prefab("snapdragon")
        p.state("on", rendered(p, "SNAPDRAGON", "plantfood"),
                sounds=[(3, "SNAPDRAGON", 697631437), (20, "SNAPDRAGON", 493528090), (44, "SNAPDRAGON", 568621413)],
                attacks=(44, 65))
        p.save()

    if not only or "laserbean" in only:
        p = Prefab("laserbean")
        p.state("on", rendered(p, "LASERBEAN", "plantfood_on"), next_state="loop",
                sounds=[(0, "LASERBEAN", 483541602)])
        # The clip draws PvZ2's own sweeping beam, far to the right (bigger canvas). Its tail behind the plant is cut off.
        p.state("loop", rendered(p, "LASERBEAN", "plantfood", canvas=3000, clip_left=anchor("LASERBEAN")[0] - 110),
                next_state="off", attacks=(30,))
        p.state("off", rendered(p, "LASERBEAN", "plantfood_off"))
        p.save()

    if not only or "endurian" in only:
        p = Prefab("endurian")
        armor = exported(p, "ENDURIAN", "armor")
        p.state("on", rendered(p, "ENDURIAN", "plantfood_on"), next_state="loop", sounds=[(0, "ENDURIAN", 734804079)])
        p.state("loop", armor, loop=True)
        p.state("attack_start", exported(p, "ENDURIAN", "attack_start"), next_state="attack_loop",
                sounds=[(7, "ENDURIAN", 721731997)])
        p.state("attack_loop", exported(p, "ENDURIAN", "attack_loop"), loop=True, sounds=[(2, "ENDURIAN", 29319202)])
        p.state("attack_end", exported(p, "ENDURIAN", "attack_end"), next_state="loop")
        p.save()

    if not only or "blockoli" in only:
        blockoli()

    if not only or "infinut" in only:
        infinut()

    if not only or "infinut_shield" in only:
        infinut_shield()

    for name in EFFECTS:
        if not only or name in only or "effects" in only:
            effect(name)

    if not only or "fx_butter" in only or "effects" in only:
        butter()

    wanted = [name for name in AUTO if not only or name in only]
    with multiprocessing.Pool(14) as pool:
        for name, error in pool.imap_unordered(try_auto, wanted):
            if error:
                print(f"!! {name}: {error}")


def try_auto(name):
    try:
        auto(name)
        return name, None
    except Exception:
        return name, traceback.format_exc()


if __name__ == "__main__":
    main()
