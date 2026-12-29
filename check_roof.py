#!/usr/bin/env python3
"""Roof rule: whether a plant's shot clears the roof slope is a decision made per plant, never a default.

Every plants.json entry that is ported carries "shot":
  lob       arcs, falls, floats or homes over the lawn - the rising roof must not stop it
  straight  flies along the lane - the roof slope stops it, like a pea
  none      fires nothing

and every CustomProjectileDefinition in the mod has to set m_crashesIntoRoofSlope itself (CoreLib's own
value is true, which silently broke Apple Mortar and the other hand-flown lobbers on the roof).

    python3 check_roof.py     lists what is wrong; exit code 1 if anything is
"""
import json
import re
import sys
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parent
PLANTS_DIR = TOOLS_DIR.parent.parent / "PvZReCompleteCollection" / "Plants"
SHOTS = ("lob", "straight", "none")
ORIGINALS = {"Bloomerang"}   # Draco's own plants: not ours to change, and not registered in Complete Collection 2


def key(name):
    return name.replace("_", "").lower()


def require_shot(entry):
    if entry.get("shot") not in SHOTS:
        raise ValueError(f'{entry["name"]}: add "shot" to its plants.json entry - "lob", "straight" or "none" '
                         "(see check_roof.py; check the PvZ2 wiki, there is no default)")


def projectiles():
    """(C# file stem, class name, class body) of every custom projectile definition of the mod."""
    for path in sorted(PLANTS_DIR.rglob("*.cs")):
        if path.stem in ORIGINALS:
            continue
        text = path.read_text(encoding="utf-8-sig")
        starts = [m.start() for m in re.finditer(r"^\s*(?:public |internal )?(?:sealed |abstract )?class ", text, re.M)]
        for start, end in zip(starts, starts[1:] + [len(text)]):
            body = text[start:end]
            head = re.search(r"class (\w+)\s*:\s*CustomProjectileDefinition\b", body)
            if head:
                yield path.stem, head[1], body


def problems():
    if not PLANTS_DIR.is_dir():
        return []
    # "cs" names the C# file where it differs from the PvZ2 name (BANANA -> BananaLauncher).
    plants = json.loads((TOOLS_DIR / "plants.json").read_text(encoding="utf-8"))
    shots = {key(p[field]): p["shot"] for p in plants if p.get("shot") for field in ("camel", "name", "cs") if p.get(field)}
    found = []
    for stem, cls, body in projectiles():
        flag = re.search(r"^\s*m_crashesIntoRoofSlope\s*=\s*(true|false)\s*;", body, re.M)
        if not flag:
            found.append(f"{stem}.cs {cls}: does not set m_crashesIntoRoofSlope")
            continue
        shot = shots.get(key(stem))
        if shot not in SHOTS:
            found.append(f'{stem}.cs {cls}: plants.json has no "shot" for {stem}')
        elif shot == "none" or (flag[1] == "true") != (shot == "straight"):
            found.append(f'{stem}.cs {cls}: m_crashesIntoRoofSlope = {flag[1]} but plants.json says "{shot}"')
    return found


if __name__ == "__main__":
    wrong = problems()
    print("\n".join(wrong) if wrong else "roof rule: all projectiles decided")
    sys.exit(1 if wrong else 0)
