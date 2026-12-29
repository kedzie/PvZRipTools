"""Turns every plant's ripped seed packet icon into the full "Bloom & Doom Seed Co" card (promo/plant_card.py), in place.

export_all/<PLANT>/seedpacket/SPR_SeedPacket_<Name>.png is what the Unity importer ships, so after this every plant's packet is a card.
The untouched PvZ2 icon is kept at export_all/<PLANT>/seedpacket_icon/ (outside seedpacket/, so the builder never picks it up).
A packet that is already 188x258 is a card and is left alone. rip_plant.py calls this for each plant it rips; run it by hand with no
arguments to convert everything, or with plant folder names.
"""
import os, sys, shutil
from PIL import Image

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "promo"))
import plant_card

EXPORT = "/mnt/d/PvZ2RipTest/export_all"
CARD_SIZE = (188, 258)


def card_for_dir(plant_dir, blank=None):
    sp = os.path.join(plant_dir, "seedpacket")
    if not os.path.isdir(sp):
        return None
    pngs = [f for f in os.listdir(sp) if f.lower().endswith(".png")]
    if not pngs:
        return None
    path = os.path.join(sp, pngs[0])
    if Image.open(path).size == CARD_SIZE:
        return "already a card"
    keep = os.path.join(plant_dir, "seedpacket_icon")
    os.makedirs(keep, exist_ok=True)
    shutil.copy2(path, os.path.join(keep, pngs[0]))
    plant_card.plant_card(path, blank).save(path)
    return "card made"


if __name__ == "__main__":
    blank = plant_card.blank_without_brain()
    names = sys.argv[1:] or sorted(os.listdir(EXPORT))
    for n in names:
        r = card_for_dir(os.path.join(EXPORT, n), blank)
        if r:
            print(f"{n}: {r}")
