"""Draws the PhoneDots logo and writes every icon file: python brand/make.py  (needs: pip install pillow)"""
import math
from pathlib import Path
from PIL import Image, ImageDraw

BLUE, WHITE = "#5A88B4", "#FFFFFF"  # the blue is as easy to see on white as on black
root = Path(__file__).resolve().parent.parent
body = (106, 16, 406, 496)  # on a 512 x 512 canvas
corner, step, dot = 92, 90, 29
dots = [(256, 256)] + [(256 + step * math.cos(math.radians(60 * i - 90)), 256 + step * math.sin(math.radians(60 * i - 90))) for i in range(6)]


def picture(size):
    scale = 8  # drawn larger and shrunk, for smooth edges
    big = Image.new("RGBA", (size * scale, size * scale), (90, 136, 180, 0))
    pen, k = ImageDraw.Draw(big), size * scale / 512
    pen.rounded_rectangle([v * k for v in body], corner * k, BLUE)
    for x, y in dots:
        pen.ellipse([(x - dot) * k, (y - dot) * k, (x + dot) * k, (y + dot) * k], WHITE)
    return big.resize((size, size), Image.LANCZOS)


circles = "".join(f'<circle cx="{x:.1f}" cy="{y:.1f}" r="{dot}"/>' for x, y in dots)
(root / "brand/logo.svg").write_text(
    f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512"><rect x="{body[0]}" y="{body[1]}" width="{body[2] - body[0]}" height="{body[3] - body[1]}" '
    f'rx="{corner}" fill="{BLUE}"/><g fill="{WHITE}">{circles}</g></svg>\n', encoding="utf-8", newline="\n")
picture(512).save(root / "brand/logo.png")
sizes = (16, 20, 24, 32, 40, 48, 64, 128, 256)
picture(256).save(root / "app/phonedots.ico", sizes=[(s, s) for s in sizes], append_images=[picture(s) for s in sizes[:-1]])
for s in (48, 128, 256):
    picture(s).save(root / f"packaging/linux/phonedots-{s}.png")
