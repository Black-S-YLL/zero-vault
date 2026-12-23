#!/usr/bin/env python3
"""Generate the ZERO VAULT application icon (Windows ICO + PNG).

Redrawn for the v4.0.1 taskbar fix: the old artwork was too busy at 16-32 px.
This version keeps the brand's midnight tile, cyan -> violet ring and keyhole,
but uses a bolder silhouette, a warmer two-tone tile and a full multi-size ICO
(16, 20, 24, 32, 40, 48, 64, 128, 256) so Windows taskbar / Explorer / Alt+Tab
all pick a native resolution instead of a blurry scaled bitmap.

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
    """Piecewise-linear multi-stop gradient. t, colors normalized."""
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


def ellipse_mask(cx, cy, rx, ry=None):
    if ry is None:
        ry = rx
    m = Image.new("L", (S, S), 0)
    ImageDraw.Draw(m).ellipse(
        ((cx - rx) * S, (cy - ry) * S, (cx + rx) * S, (cy + ry) * S), fill=255
    )
    return m


def composite_color_alpha(canvas, color_rgb, alpha_float):
    """Alpha-over a pure color/gradient (premultiplied float) onto RGBA canvas."""
    alpha = np.clip(alpha_float, 0.0, 1.0)[..., None]
    color = np.asarray(color_rgb, dtype=np.float32)
    if color.ndim == 1:
        color = np.broadcast_to(color, (S, S, 3))
    layer = np.dstack([np.clip(color, 0, 255), alpha * 255.0]).astype(np.uint8)
    return Image.alpha_composite(canvas, Image.fromarray(layer, "RGBA"))


# ------------------------------------------------------------------ build layers
canvas = Image.new("RGBA", (S, S), (0, 0, 0, 0))

# Rounded tile mask (a little larger than old icons so the taskbar silhouette reads well).
margin, radius = 0.045, 0.215
tile_mask_img = Image.new("L", (S, S), 0)
ImageDraw.Draw(tile_mask_img).rounded_rectangle(
    (margin * S, margin * S, (1 - margin) * S, (1 - margin) * S), radius=radius * S, fill=255
)
tile = np.asarray(tile_mask_img, dtype=np.float32) / 255.0

# Midnight aurora tile: richer teal top-left -> navy centre -> violet bottom-right.
t = np.clip((0.58 * X + 0.42 * Y - 0.06) / 0.88, 0, 1)
bg = stops(t, [
    (0.00, rgb("#0B5C72")),
    (0.30, rgb("#0B3550")),
    (0.55, rgb("#0A1B35")),
    (0.80, rgb("#221A52")),
    (1.00, rgb("#4C238C")),
])
# add two soft lights so the tile is not a flat gradient
bg += (radial_glow(0.15, 0.10, 0.62, 2.2) * 0.55)[..., None] * (rgb("#38D6F2") - bg) * 0.55
bg += (radial_glow(0.90, 0.93, 0.68, 2.0) * 0.62)[..., None] * (rgb("#A855F7") - bg) * 0.42
# quiet dark pool behind the glyph gives contrast at every size
pool = radial_glow(0.5, 0.5, 0.40, 1.5)
bg = bg * (1 - 0.34 * pool[..., None]) + rgb("#040B17") * (0.34 * pool[..., None])
canvas = composite_color_alpha(canvas, bg, tile)

# luminous rim
rim_outer = Image.new("L", (S, S), 0)
ImageDraw.Draw(rim_outer).rounded_rectangle(
    (margin * S, margin * S, (1 - margin) * S, (1 - margin) * S), radius=radius * S, fill=255
)
rim_inner = Image.new("L", (S, S), 0)
inset = 0.0125
ImageDraw.Draw(rim_inner).rounded_rectangle(
    ((margin + inset) * S, (margin + inset) * S, (1 - margin - inset) * S, (1 - margin - inset) * S),
    radius=(radius - inset) * S,
    fill=255,
)
rim = (np.asarray(rim_outer, np.float32) - np.asarray(rim_inner, np.float32)) / 255.0
rim = np.clip(rim, 0, 1) * tile
tr = np.clip((X + Y) * 0.5, 0, 1)
rim_color = stops(tr, [(0.0, rgb("#B8F5FF")), (0.45, rgb("#60D9F7")), (1.0, rgb("#C4A8FF"))])
rim_strength = (0.72 - 0.36 * t)
canvas = composite_color_alpha(canvas, rim_color, rim * rim_strength)

# central inset disc (dark glass)
cx, cy = 0.5, 0.5
ring_outer_r = 0.310
ring_inner_r = 0.238
disc = np.asarray(ellipse_mask(cx, cy, ring_inner_r * 1.015), np.float32) / 255.0 * tile
disc_r = np.clip(np.sqrt((X - 0.5) ** 2 + (Y - 0.5) ** 2) / ring_inner_r, 0, 1)
disc_color = stops(disc_r, [(0.0, rgb("#123A55")), (0.55, rgb("#081A2D")), (1.0, rgb("#040B17"))])
canvas = composite_color_alpha(canvas, disc_color, disc * 0.97)

# ring glow
ring_hi = Image.new("L", (S, S), 0)
d = ImageDraw.Draw(ring_hi)
d.ellipse(((cx - ring_outer_r) * S, (cy - ring_outer_r) * S, (cx + ring_outer_r) * S, (cy + ring_outer_r) * S), fill=255)
d.ellipse(((cx - ring_inner_r) * S, (cy - ring_inner_r) * S, (cx + ring_inner_r) * S, (cy + ring_inner_r) * S), fill=0)
ring = np.asarray(ring_hi, dtype=np.float32) / 255.0
ring_glow = np.asarray(ring_hi.filter(ImageFilter.GaussianBlur(0.024 * S)), dtype=np.float32) / 255.0
ring_color = stops(np.clip(0.55 * (X - 0.18) + 0.45 * (Y - 0.18), 0, 1), [
    (0.00, rgb("#8CF4FF")),
    (0.35, rgb("#2DD4F5")),
    (0.68, rgb("#5CA8FF")),
    (1.00, rgb("#A78BFA")),
])
canvas = composite_color_alpha(canvas, ring_color, ring_glow * 0.46 * tile)
canvas = composite_color_alpha(canvas, ring_color, ring * tile)

# keyhole glyph (solid bright silhouette; no hairline details that blur at 16-24 px)
key = Image.new("L", (S, S), 0)
kd = ImageDraw.Draw(key)
hx, hy, hr = 0.5, 0.445, 0.066
kd.ellipse(((hx - hr) * S, (hy - hr) * S, (hx + hr) * S, (hy + hr) * S), fill=255)
# classic keyhole silhouette: narrow neck flaring to a wide, softly rounded foot
stem = [
    (0.5 - 0.030, 0.472),
    (0.5 + 0.030, 0.472),
    (0.5 + 0.079, 0.627),
    (0.5 + 0.071, 0.657),
    (0.5 - 0.071, 0.657),
    (0.5 - 0.079, 0.627),
]
kd.polygon([(x * S, y * S) for x, y in stem], fill=255)
kd.rounded_rectangle(
    ((0.5 - 0.079) * S, 0.560 * S, (0.5 + 0.079) * S, 0.667 * S), radius=0.036 * S, fill=255
)
key_a = np.asarray(key, dtype=np.float32) / 255.0
key_glow = np.asarray(key.filter(ImageFilter.GaussianBlur(0.022 * S)), dtype=np.float32) / 255.0
canvas = composite_color_alpha(canvas, rgb("#31DFFF"), key_glow * 0.40 * tile)
key_color = stops(np.clip((Y - 0.36) / 0.31, 0, 1), [
    (0.00, rgb("#FFFFFF")),
    (0.45, rgb("#D7FAFF")),
    (1.00, rgb("#76EBFF")),
])
canvas = composite_color_alpha(canvas, key_color, key_a * tile)

# Two orbit beads on the ring: cyan upper-right, violet lower-left (echoes the dual-key idea).
ring_mid = (ring_outer_r + ring_inner_r) / 2
for angle_deg, tint in [(-42.0, rgb("#B9F8FF")), (138.0, rgb("#D8C5FF"))]:
    a = np.deg2rad(angle_deg)
    bx, by = 0.5 + ring_mid * np.cos(a), 0.5 + ring_mid * np.sin(a)
    halo = radial_glow(bx, by, 0.064, 2.4)
    canvas = composite_color_alpha(canvas, tint, halo * 0.42 * tile)
    socket = np.asarray(ellipse_mask(bx, by, 0.043), np.float32) / 255.0
    canvas = composite_color_alpha(canvas, rgb("#071728"), socket * 0.96 * tile)
    bead = np.asarray(ellipse_mask(bx, by, 0.031), np.float32) / 255.0
    canvas = composite_color_alpha(canvas, tint, bead * tile)

# final outer anti-alias clip: never leak glow outside rounded tile
canvas.putalpha(Image.fromarray((np.asarray(canvas, np.float32)[..., 3] * tile).clip(0, 255).astype(np.uint8), "L"))

# ------------------------------------------------------------------ export
ASSETS.mkdir(parents=True, exist_ok=True)
WWWROOT_ASSETS.mkdir(parents=True, exist_ok=True)

master = canvas.resize((1024, 1024), Image.Resampling.LANCZOS)
master.save(ASSETS / "zero-vault-1024.png", optimize=True)
ico_sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
canvas.resize((256, 256), Image.Resampling.LANCZOS).save(
    ASSETS / "zero-vault.ico", format="ICO", sizes=[(s, s) for s in ico_sizes], bitmap_format="bmp"
)
canvas.resize((512, 512), Image.Resampling.LANCZOS).save(WWWROOT_ASSETS / "icon.png", optimize=True)
print("wrote:", ASSETS / "zero-vault.ico", ASSETS / "zero-vault-1024.png", WWWROOT_ASSETS / "icon.png")
