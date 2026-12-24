#!/usr/bin/env python3
"""Generate the KEYCOFFER (钥匣) application icon (Windows ICO + PNG).

The mark is a luminous, compact coffer (chest) with a bold keyhole cutout on
a midnight aurora tile. Deliberately simple silhouette: it stays readable at
16-24 px in the Windows taskbar and Explorer, while the full-resolution master
keeps soft gradients and glass-like rim light.

Requires: Pillow + numpy.  Usage: python scripts/make-app-icon.py
"""
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "assets"
WWWROOT_ASSETS = ROOT / "wwwroot" / "assets"

S = 2048
COORD = (np.arange(S, dtype=np.float32) + 0.5) / S
Y, X = np.meshgrid(COORD, COORD, indexing="ij")


def rgb(hex_color):
    h = hex_color.lstrip("#")
    return np.array([int(h[0:2], 16), int(h[2:4], 16), int(h[4:6], 16)], dtype=np.float32)


def stops(t, colors):
    """Piecewise-linear multi-stop gradient. t and colors normalized."""
    out = np.zeros(t.shape + (3,), dtype=np.float32)
    for i in range(len(colors) - 1):
        p0, c0 = colors[i]
        p1, c1 = colors[i + 1]
        seg = np.clip((t - p0) / max(1e-6, p1 - p0), 0.0, 1.0)
        mask = (t >= p0) & (t <= p1) if i == 0 else (t > p0) & (t <= p1)
        out[mask] = (c0[None, :] * (1.0 - seg[mask, None]) + c1[None, :] * seg[mask, None])
    out[t <= colors[0][0]] = colors[0][1]
    out[t >= colors[-1][0]] = colors[-1][1]
    return out


def radial_glow(cx, cy, radius, power=2.0):
    d = np.sqrt((X - cx) ** 2 + (Y - cy) ** 2) / radius
    return np.clip(1.0 - d, 0.0, 1.0) ** power


def composite_color_alpha(canvas, color_rgb, alpha_float):
    """Alpha-over a pure color/gradient (float) onto an RGBA canvas."""
    alpha = np.clip(alpha_float, 0.0, 1.0)[..., None]
    color = np.asarray(color_rgb, dtype=np.float32)
    if color.ndim == 1:
        color = np.broadcast_to(color, (S, S, 3))
    layer = np.dstack([np.clip(color, 0, 255), alpha * 255.0]).astype(np.uint8)
    return Image.alpha_composite(canvas, Image.fromarray(layer, "RGBA"))


def heart_mask():
    """Combined coffer silhouette (lid + body) for glow and shading."""
    m = Image.new("L", (S, S), 0)
    d = ImageDraw.Draw(m)
    # lid: rounded shoulders, squared lower corners
    d.rounded_rectangle((0.218 * S, 0.252 * S, 0.782 * S, 0.565 * S), radius=0.128 * S, fill=255)
    d.rectangle((0.218 * S, 0.40 * S, 0.782 * S, 0.502 * S), fill=255)
    # body
    d.rounded_rectangle((0.262 * S, 0.528 * S, 0.738 * S, 0.748 * S), radius=0.055 * S, fill=255)
    return m


# ------------------------------------------------------------------ tile
canvas = Image.new("RGBA", (S, S), (0, 0, 0, 0))

margin, radius = 0.045, 0.215
tile_mask_img = Image.new("L", (S, S), 0)
ImageDraw.Draw(tile_mask_img).rounded_rectangle(
    (margin * S, margin * S, (1 - margin) * S, (1 - margin) * S), radius=radius * S, fill=255
)
tile = np.asarray(tile_mask_img, dtype=np.float32) / 255.0

# Midnight aurora tile: deep teal top-left -> navy centre -> violet bottom-right.
t = np.clip((0.58 * X + 0.42 * Y - 0.05) / 0.9, 0, 1)
bg = stops(t, [
    (0.00, rgb("#0A6878")),
    (0.30, rgb("#0A3754")),
    (0.55, rgb("#081A35")),
    (0.80, rgb("#251A5C")),
    (1.00, rgb("#55259B")),
])
bg += (radial_glow(0.14, 0.09, 0.60, 2.2) * 0.55)[..., None] * (rgb("#35D7EF") - bg) * 0.52
bg += (radial_glow(0.91, 0.94, 0.66, 2.0) * 0.62)[..., None] * (rgb("#B05CFF") - bg) * 0.42
# dark pool for contrast behind the mark
pool = radial_glow(0.5, 0.49, 0.38, 1.6)
bg = bg * (1 - 0.36 * pool[..., None]) + rgb("#030A17") * (0.36 * pool[..., None])
canvas = composite_color_alpha(canvas, bg, tile)

# luminous rounded rim
rim_outer = Image.new("L", (S, S), 0)
ImageDraw.Draw(rim_outer).rounded_rectangle(
    (margin * S, margin * S, (1 - margin) * S, (1 - margin) * S), radius=radius * S, fill=255
)
rim_inner = Image.new("L", (S, S), 0)
inset = 0.012
ImageDraw.Draw(rim_inner).rounded_rectangle(
    ((margin + inset) * S, (margin + inset) * S, (1 - margin - inset) * S, (1 - margin - inset) * S),
    radius=(radius - inset) * S,
    fill=255,
)
rim = np.clip((np.asarray(rim_outer, np.float32) - np.asarray(rim_inner, np.float32)) / 255.0, 0, 1) * tile
rim_color = stops(np.clip((X + Y) * 0.5, 0, 1), [
    (0.0, rgb("#B8F5FF")), (0.45, rgb("#5ED6FA")), (1.0, rgb("#CBA8FF")),
])
canvas = composite_color_alpha(canvas, rim_color, rim * (0.72 - 0.34 * t))

# ------------------------------------------------------------------ coffer glow + aura
coffer_mask = heart_mask()
coffer = np.asarray(coffer_mask, dtype=np.float32) / 255.0
glow = np.asarray(coffer_mask.filter(ImageFilter.GaussianBlur(0.034 * S)), dtype=np.float32) / 255.0
glow_color = stops(np.clip(0.55 * (X - 0.16) + 0.45 * (Y - 0.16), 0, 1), [
    (0.0, rgb("#57EBFF")), (0.55, rgb("#5D9DFF")), (1.0, rgb("#B68CFF")),
])
canvas = composite_color_alpha(canvas, glow_color, glow * 0.58 * tile)
canvas = composite_color_alpha(canvas, rgb("#4CE5FF"), radial_glow(0.5, 0.48, 0.36, 2.3) * 0.16 * tile)

# ------------------------------------------------------------------ lid
lid = Image.new("L", (S, S), 0)
ld = ImageDraw.Draw(lid)
ld.rounded_rectangle((0.218 * S, 0.252 * S, 0.782 * S, 0.565 * S), radius=0.128 * S, fill=255)
ld.rectangle((0.218 * S, 0.40 * S, 0.782 * S, 0.502 * S), fill=255)
lid_a = np.asarray(lid, dtype=np.float32) / 255.0

lid_t = np.clip(0.55 * (X - 0.22) / 0.56 + 0.55 * (Y - 0.25) / 0.26, 0.0, 1.0)
lid_color = stops(lid_t, [
    (0.00, rgb("#F0FEFF")),
    (0.16, rgb("#9DF4FF")),
    (0.46, rgb("#31D9F7")),
    (0.74, rgb("#4FA7FF")),
    (1.00, rgb("#9B7CFF")),
])
# glossy highlight on the top curve
sheen = np.exp(-(((X - 0.44) / 0.24) ** 2 + ((Y - 0.305) / 0.036) ** 2))
canvas = composite_color_alpha(canvas, lid_color, lid_a * tile)
canvas = composite_color_alpha(canvas, rgb("#FFFFFF"), lid_a * sheen * 0.34 * tile)

# tiny counter-light along the lid's flat lower edge gives it a crafted bevel
edge = np.clip(1.0 - np.abs(Y - 0.496) / 0.011, 0, 1) * np.clip(1.0 - np.abs(X - 0.5) / 0.275, 0, 1)
canvas = composite_color_alpha(canvas, rgb("#D7FBFF"), lid_a * edge * 0.34 * tile)

# ------------------------------------------------------------------ body
body = Image.new("L", (S, S), 0)
ImageDraw.Draw(body).rounded_rectangle(
    (0.262 * S, 0.528 * S, 0.738 * S, 0.748 * S), radius=0.055 * S, fill=255
)
body_a = np.asarray(body, dtype=np.float32) / 255.0
body_t = np.clip(0.62 * (X - 0.26) / 0.48 + 0.40 * (Y - 0.52) / 0.23, 0.0, 1.0)
body_color = stops(body_t, [
    (0.00, rgb("#25C5F1")),
    (0.32, rgb("#239AF2")),
    (0.68, rgb("#5B7BF9")),
    (1.00, rgb("#9671FB")),
])
canvas = composite_color_alpha(canvas, body_color, body_a * tile)
# vertical glass shading: brighter centre, deeper sides
side_shade = np.clip(1.0 - np.abs(X - 0.5) / 0.25, 0, 1) ** 0.7
canvas = composite_color_alpha(canvas, rgb("#07142C"), body_a * (1.0 - side_shade) * 0.18 * tile)
# narrow highlight at top of body
body_edge = np.clip(1.0 - np.abs(Y - 0.542) / 0.010, 0, 1) * np.clip(1.0 - np.abs(X - 0.5) / 0.228, 0, 1)
canvas = composite_color_alpha(canvas, rgb("#D4FAFF"), body_a * body_edge * 0.55 * tile)

# ------------------------------------------------------------------ keyhole cutout (on body)
key = Image.new("L", (S, S), 0)
kd = ImageDraw.Draw(key)
hx, hy, hr = 0.5, 0.605, 0.052
kd.ellipse(((hx - hr) * S, (hy - hr) * S, (hx + hr) * S, (hy + hr) * S), fill=255)
stem = [
    (0.5 - 0.025, 0.620),
    (0.5 + 0.025, 0.620),
    (0.5 + 0.050, 0.693),
    (0.5 + 0.043, 0.708),
    (0.5 - 0.043, 0.708),
    (0.5 - 0.050, 0.693),
]
kd.polygon([(x * S, y * S) for x, y in stem], fill=255)
key_a = np.asarray(key, dtype=np.float32) / 255.0
# inner shadow / darkening around the keyhole
key_soft = np.asarray(key.filter(ImageFilter.GaussianBlur(0.012 * S)), dtype=np.float32) / 255.0
canvas = composite_color_alpha(canvas, rgb("#041021"), key_soft * 0.32 * body_a * tile)
canvas = composite_color_alpha(canvas, rgb("#040D1C"), key_a * body_a * tile)
# faint rim light at the lower-right of the keyhole
key_hi = np.asarray(key.filter(ImageFilter.GaussianBlur(0.006 * S)), dtype=np.float32) / 255.0 - key_a
canvas = composite_color_alpha(canvas, rgb("#8DEBFF"), np.clip(key_hi, 0, 1) * 0.38 * body_a * tile)

# ------------------------------------------------------------------ small jewel rivets on the body
for jx, tint in [(0.315, rgb("#B8F7FF")), (0.685, rgb("#E0D1FF"))]:
    jy, jr, jg = 0.602, 0.015, 0.030
    halo = radial_glow(jx, jy, jg, 2.4)
    canvas = composite_color_alpha(canvas, tint, halo * 0.42 * body_a * tile)
    m = Image.new("L", (S, S), 0)
    ImageDraw.Draw(m).ellipse(((jx - jr) * S, (jy - jr) * S, (jx + jr) * S, (jy + jr) * S), fill=255)
    ja = np.asarray(m, dtype=np.float32) / 255.0
    canvas = composite_color_alpha(canvas, tint, ja * body_a * tile)

# clip glow to the rounded tile (no leakage outside the transparent corners)
alpha = np.asarray(canvas, dtype=np.float32)[..., 3] * tile
canvas.putalpha(Image.fromarray(np.clip(alpha, 0, 255).astype(np.uint8), "L"))

# ------------------------------------------------------------------ export
ASSETS.mkdir(parents=True, exist_ok=True)
WWWROOT_ASSETS.mkdir(parents=True, exist_ok=True)

master = canvas.resize((1024, 1024), Image.Resampling.LANCZOS)
master.save(ASSETS / "keycoffer-1024.png", optimize=True)
ico_sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
# Build each ICO frame directly from the 2048 master for crisp downsampling.
canvas.resize((256, 256), Image.Resampling.LANCZOS).save(
    ASSETS / "keycoffer.ico", format="ICO", sizes=[(s, s) for s in ico_sizes], bitmap_format="bmp"
)
canvas.resize((512, 512), Image.Resampling.LANCZOS).save(WWWROOT_ASSETS / "icon.png", optimize=True)
print("wrote:", ASSETS / "keycoffer.ico", ASSETS / "keycoffer-1024.png", WWWROOT_ASSETS / "icon.png")
