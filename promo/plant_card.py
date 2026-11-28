import os
from PIL import Image

ASSETS = os.environ.get("PROMO_ASSETS", os.path.join(os.path.dirname(os.path.abspath(__file__)), "assets"))   # local only, not in git

BLANK = os.path.join(ASSETS, 'zomb', 'SPR_SeedPackets_Zombies_Versus_31.png')          # the game's own blank Versus frame, 188x258
WINDOW = (22, 45, 176, 189)                                    # picture window inside it (x0, y0, x1, y1)


def blank_without_brain(path=BLANK):
    """The game's blank Versus card without the brain: the cost box is uniform left to right, so the brain's corner is
    rebuilt from a clean column of the same card (x=112) and, for the box's right edge, the untouched pixels at x=180."""
    im = Image.open(path).convert('RGBA')
    px = im.load()
    for y in range(192, 250):
        clean = px[112, y]
        for x in range(119, 180):
            px[x, y] = clean if x <= 176 else px[180, y]
    return im


def plant_card(icon_path, blank=None, pad=6):
    blank = blank or blank_without_brain()
    card = blank.copy()
    ic = Image.open(icon_path).convert('RGBA')
    ic = ic.crop(ic.getchannel('A').getbbox())
    x0, y0, x1, y1 = WINDOW
    bw, bh = x1 - x0 - pad * 2, y1 - y0 - pad
    s = min(bw / ic.width, bh / ic.height)
    ic = ic.resize((max(1, int(ic.width * s)), max(1, int(ic.height * s))), Image.LANCZOS)
    card.alpha_composite(ic, (x0 + (x1 - x0 - ic.width) // 2, y1 - ic.height - 3))
    return card
