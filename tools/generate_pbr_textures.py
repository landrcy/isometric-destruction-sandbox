#!/usr/bin/env python3
"""
Procedural Seamless 512x512 Architectural PBR Texture Generator
for Isometric 3D Destruction Sandbox ("Houdini Architectural Render").

Generates tileable *_albedo.png, *_normal.png (OpenGL +Y up), and *_roughness.png
into assets/textures/pbr/ for:
  - wood      (warm directional cedar grain + staggered plank seams)
  - brick     (architectural running-bond terracotta bricks + recessed lime mortar)
  - concrete  (board-formed cast concrete + tie-rod cone holes + micro-pitting)
  - steel     (anodized brushed gunmetal directional streaks + panel rivets)
  - glass     (architectural frosted edge tint + tempered reflection micro-wave)
  - baseplate (smooth light museum plaster / cast studio slab)

Uses Pillow (PIL) with zero numpy dependency; runs deterministically in a few seconds.
"""

from __future__ import annotations

import array
import math
import os
import random
import struct
import time
import zlib
from pathlib import Path
from typing import Sequence

try:
    from PIL import Image, ImageFilter
    HAS_PIL = True
except ImportError:
    HAS_PIL = False

SIZE = 512


def clamp(v: float, lo: float = 0.0, hi: float = 1.0) -> float:
    if v < lo:
        return lo
    if v > hi:
        return hi
    return v


def lerp(a: float, b: float, t: float) -> float:
    return a + (b - a) * t


def smoothstep(edge0: float, edge1: float, x: float) -> float:
    if edge1 == edge0:
        return 0.0 if x < edge0 else 1.0
    t = clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


# ---------------------------------------------------------------------------
# Pure-Python PNG fallback writer (used only if Pillow is unavailable)
# ---------------------------------------------------------------------------

def _png_chunk(chunk_type: bytes, data: bytes) -> bytes:
    chunk = chunk_type + data
    crc = zlib.crc32(chunk) & 0xFFFFFFFF
    return struct.pack(">I", len(data)) + chunk + struct.pack(">I", crc)


def write_png_rgb(path: Path, width: int, height: int, rgb_bytes: bytearray) -> None:
    if HAS_PIL:
        img = Image.frombytes("RGB", (width, height), bytes(rgb_bytes))
        img.save(path, format="PNG", optimize=True)
        return
    raw = bytearray()
    stride = width * 3
    for y in range(height):
        raw.append(0)  # Filter None
        start = y * stride
        raw.extend(rgb_bytes[start : start + stride])
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    idat = zlib.compress(bytes(raw), level=6)
    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n")
        f.write(_png_chunk(b"IHDR", ihdr))
        f.write(_png_chunk(b"IDAT", idat))
        f.write(_png_chunk(b"IEND", b""))


def write_png_gray(path: Path, width: int, height: int, gray_bytes: bytearray) -> None:
    if HAS_PIL:
        img = Image.frombytes("L", (width, height), bytes(gray_bytes))
        img.save(path, format="PNG", optimize=True)
        return
    raw = bytearray()
    for y in range(height):
        raw.append(0)
        start = y * width
        raw.extend(gray_bytes[start : start + width])
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 0, 0, 0, 0)
    idat = zlib.compress(bytes(raw), level=6)
    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n")
        f.write(_png_chunk(b"IHDR", ihdr))
        f.write(_png_chunk(b"IDAT", idat))
        f.write(_png_chunk(b"IEND", b""))


# ---------------------------------------------------------------------------
# Fast 100% seamlessly tileable multi-octave noise using Pillow BICUBIC
# ---------------------------------------------------------------------------

def tileable_noise_2d(gw: int, gh: int, size: int, rng: random.Random) -> array.array:
    """
    Generate a seamlessly tileable (size x size) float buffer in [0, 1]
    from a periodic (gw x gh) grid. Both gw and gh must divide size.
    """
    assert size % gw == 0 and size % gh == 0
    grid = [[rng.random() for _ in range(gw)] for _ in range(gh)]

    if HAS_PIL:
        pad = 2
        pw = gw + 2 * pad
        ph = gh + 2 * pad
        padded = array.array("f", [0.0]) * (pw * ph)
        for y in range(ph):
            sy = (y - pad) % gh
            row_src = grid[sy]
            row_off = y * pw
            for x in range(pw):
                padded[row_off + x] = row_src[(x - pad) % gw]

        im = Image.frombytes("F", (pw, ph), padded.tobytes())
        scale_x = size // gw
        scale_y = size // gh
        up_w = pw * scale_x
        up_h = ph * scale_y
        im_up = im.resize((up_w, up_h), resample=Image.Resampling.BICUBIC)
        crop_x = pad * scale_x
        crop_y = pad * scale_y
        im_crop = im_up.crop((crop_x, crop_y, crop_x + size, crop_y + size))
        out = array.array("f")
        out.frombytes(im_crop.tobytes())
        # Clamp tiny bicubic overshoot
        for i in range(len(out)):
            v = out[i]
            if v < 0.0:
                out[i] = 0.0
            elif v > 1.0:
                out[i] = 1.0
        return out

    # Pure Python bilinear-smoothstep fallback
    out = array.array("f", [0.0]) * (size * size)
    sx_step = gw / size
    sy_step = gh / size
    for y in range(size):
        fy = y * sy_step
        y0 = int(fy) % gh
        y1 = (y0 + 1) % gh
        ty = fy - int(fy)
        ty = ty * ty * (3.0 - 2.0 * ty)
        r0 = grid[y0]
        r1 = grid[y1]
        off = y * size
        for x in range(size):
            fx = x * sx_step
            x0 = int(fx) % gw
            x1 = (x0 + 1) % gw
            tx = fx - int(fx)
            tx = tx * tx * (3.0 - 2.0 * tx)
            a = r0[x0] + (r0[x1] - r0[x0]) * tx
            b = r1[x0] + (r1[x1] - r1[x0]) * tx
            out[off + x] = a + (b - a) * ty
    return out


def tileable_fbm(
    size: int,
    octaves: Sequence[tuple[int, int, float]],
    rng: random.Random,
) -> array.array:
    """Weighted sum of tileable anisotropic/isotropic noise octaves, normalized to [0, 1]."""
    total_w = sum(w for _, _, w in octaves)
    acc = array.array("f", [0.0]) * (size * size)
    inv_w = 1.0 / total_w
    for gw, gh, weight in octaves:
        layer = tileable_noise_2d(gw, gh, size, rng)
        w = weight * inv_w
        for i in range(size * size):
            acc[i] += layer[i] * w
    return acc


def tileable_gaussian_blur(buf: array.array, size: int, radius: float) -> array.array:
    """Seamlessly blur a float buffer using periodic 3x3 tiling + PIL GaussianBlur."""
    if not HAS_PIL or radius <= 0.1:
        return buf
    pad = min(size // 4, max(4, int(math.ceil(radius * 3.0))))
    pw = size + 2 * pad
    padded = array.array("f", [0.0]) * (pw * pw)
    for y in range(pw):
        sy = (y - pad) % size
        src_off = sy * size
        dst_off = y * pw
        for x in range(pw):
            padded[dst_off + x] = buf[src_off + ((x - pad) % size)]
    im = Image.frombytes("F", (pw, pw), padded.tobytes())
    im = im.filter(ImageFilter.GaussianBlur(radius=radius))
    im = im.crop((pad, pad, pad + size, pad + size))
    out = array.array("f")
    out.frombytes(im.tobytes())
    return out


# ---------------------------------------------------------------------------
# OpenGL Tangent-Space Normal Map from Seamless Heightfield
# ---------------------------------------------------------------------------

def height_to_normal_rgb(height: array.array, size: int, strength: float) -> bytearray:
    """
    Compute seamless OpenGL tangent-space normal map (+X right, +Y up/top, +Z out)
    from a periodic (size x size) heightfield using a 3x3 Sobel operator.
    """
    out = bytearray(size * size * 3)
    mask = size - 1  # size is power-of-two (512)
    scale = strength * 0.25  # 3x3 Sobel kernel weights sum to 4 on each side

    for y in range(size):
        ym = ((y - 1) & mask) * size
        y0 = y * size
        yp = ((y + 1) & mask) * size
        row_out = y * size * 3
        for x in range(size):
            xm = (x - 1) & mask
            xp = (x + 1) & mask

            tl = height[ym + xm]
            tc = height[ym + x]
            tr = height[ym + xp]
            ml = height[y0 + xm]
            mr = height[y0 + xp]
            bl = height[yp + xm]
            bc = height[yp + x]
            br = height[yp + xp]

            # dh/dx (positive right) and dh/dy_img (positive down)
            gx = (tr + 2.0 * mr + br) - (tl + 2.0 * ml + bl)
            gy = (bl + 2.0 * bc + br) - (tl + 2.0 * tc + tr)

            # OpenGL normal: nx = -dh/dx, ny = +dh/dy_img, nz = 1.0
            nx = -gx * scale
            ny = gy * scale
            nz = 1.0
            inv_len = 1.0 / math.sqrt(nx * nx + ny * ny + nz * nz)
            nx *= inv_len
            ny *= inv_len
            nz *= inv_len

            idx = row_out + x * 3
            out[idx] = int(clamp(nx * 0.5 + 0.5) * 255.0 + 0.5)
            out[idx + 1] = int(clamp(ny * 0.5 + 0.5) * 255.0 + 0.5)
            out[idx + 2] = int(clamp(nz * 0.5 + 0.5) * 255.0 + 0.5)
    return out


def floats_to_gray_bytes(buf: array.array) -> bytearray:
    out = bytearray(len(buf))
    for i, v in enumerate(buf):
        out[i] = int(clamp(v) * 255.0 + 0.5)
    return out


def compute_stats(rgb: bytearray, rough: array.array) -> tuple[tuple[int, int, int], float]:
    n = len(rough)
    sr = sg = sb = 0
    for i in range(0, len(rgb), 3):
        sr += rgb[i]
        sg += rgb[i + 1]
        sb += rgb[i + 2]
    mean_rgb = (sr // n, sg // n, sb // n)
    mean_r = sum(rough) / n
    return mean_rgb, mean_r


def check_seamless(rgb: bytearray, size: int) -> float:
    """Returns average absolute RGB difference between opposite wrapping edges."""
    diff_sum = 0.0
    for y in range(size):
        i0 = (y * size) * 3
        i1 = (y * size + size - 1) * 3
        diff_sum += abs(rgb[i0] - rgb[i1]) + abs(rgb[i0 + 1] - rgb[i1 + 1]) + abs(rgb[i0 + 2] - rgb[i1 + 2])
    for x in range(size):
        i0 = x * 3
        i1 = ((size - 1) * size + x) * 3
        diff_sum += abs(rgb[i0] - rgb[i1]) + abs(rgb[i0 + 1] - rgb[i1 + 1]) + abs(rgb[i0 + 2] - rgb[i1 + 2])
    return diff_sum / (size * 6.0)


# ---------------------------------------------------------------------------
# 1. WOOD — Warm Directional Cedar Grain + Staggered Plank Seams
# ---------------------------------------------------------------------------

def generate_wood(out_dir: Path) -> None:
    rng = random.Random(101)
    # Anisotropic directional wood fiber + broad grain warp
    warp = tileable_fbm(SIZE, [(4, 16, 0.55), (8, 32, 0.30), (16, 64, 0.15)], rng)
    fibers = tileable_fbm(SIZE, [(8, 128, 0.45), (16, 256, 0.35), (32, 256, 0.20)], rng)
    micro = tileable_fbm(SIZE, [(64, 128, 0.6), (128, 256, 0.4)], rng)

    num_planks = 4
    plank_h = SIZE // num_planks  # 128 px
    plank_seams_x = [88, 312, 196, 428]
    plank_phase = [0.0, 1.85, 3.7, 5.1]
    plank_tone = [1.03, 0.95, 1.01, 0.96]
    plank_warm = [1.02, 0.98, 1.00, 1.03]

    # Small subtle cedar knots (periodic coordinates)
    knots = [
        (162.0, 66.0, 22.0, 8.5),
        (418.0, 202.0, 18.0, 7.0),
        (104.0, 344.0, 20.0, 8.0),
        (348.0, 452.0, 16.0, 6.5),
    ]

    rgb = bytearray(SIZE * SIZE * 3)
    height = array.array("f", [0.0]) * (SIZE * SIZE)
    rough = array.array("f", [0.0]) * (SIZE * SIZE)

    # Warm cedar tones (calibrated around SandboxDataCatalog #B78A5B)
    c_light = (212.0, 165.0, 115.0)
    c_mid = (183.0, 138.0, 91.0)
    c_dark = (138.0, 95.0, 56.0)
    c_seam = (64.0, 42.0, 24.0)

    two_pi = 2.0 * math.pi
    for y in range(SIZE):
        plank_idx = y // plank_h
        y_in_plank = y - plank_idx * plank_h
        dist_h_seam = min(y_in_plank, plank_h - 1 - y_in_plank)
        seam_x = plank_seams_x[plank_idx]
        phase = plank_phase[plank_idx]
        p_tone = plank_tone[plank_idx]
        p_warm = plank_warm[plank_idx]

        row_off = y * SIZE
        rgb_row = row_off * 3

        for x in range(SIZE):
            idx = row_off + x
            # Periodic distance to vertical butt joint within this plank
            dx_seam = abs(((x - seam_x + SIZE // 2) % SIZE) - SIZE // 2)
            # Smooth longitudinal tonal gradient along the continuous plank (periodic)
            sub_shift = 0.02 * math.sin(x * two_pi / SIZE + phase)

            # Knot deflection
            knot_disp = 0.0
            knot_dark = 0.0
            for kx, ky, krx, kry in knots:
                ddx = ((x - kx + SIZE * 0.5) % SIZE) - SIZE * 0.5
                ddy = ((y - ky + SIZE * 0.5) % SIZE) - SIZE * 0.5
                nx = ddx / krx
                ny = ddy / kry
                r2 = nx * nx + ny * ny
                if r2 < 4.5:
                    fall = math.exp(-r2 * 1.15)
                    knot_disp += fall * 1.65
                    if r2 < 1.2:
                        knot_dark = max(knot_dark, math.exp(-r2 * 2.8))

            # Warped cedar growth rings along plank length (horizontal grain)
            w_val = warp[idx]
            f_val = fibers[idx]
            m_val = micro[idx]

            # Periodic horizontal phase + vertical ring frequency
            ring_coord = (
                (y_in_plank / plank_h) * 6.5
                + (w_val - 0.5) * 3.1
                + math.sin(x * two_pi / SIZE + phase) * 0.35
                + knot_disp
                + phase
            )
            ring_wave = 0.5 + 0.5 * math.sin(ring_coord * two_pi)
            # Sharpen latewood rings slightly for realistic cedar banding
            ring = math.pow(ring_wave, 0.72)

            # Blend broad rings with fine fibrous streaks
            grain = clamp(ring * 0.62 + f_val * 0.28 + m_val * 0.10)

            # Seam groove bevel profile (3.5px horizontal V-groove, 2.5px vertical butt groove)
            h_groove = 1.0 - smoothstep(0.5, 4.0, float(dist_h_seam))
            v_groove = 1.0 - smoothstep(0.4, 2.8, float(dx_seam))
            groove = max(h_groove, v_groove * 0.88)

            # Base color ramp
            if grain < 0.5:
                t = grain * 2.0
                r = lerp(c_dark[0], c_mid[0], t)
                g = lerp(c_dark[1], c_mid[1], t)
                b = lerp(c_dark[2], c_mid[2], t)
            else:
                t = (grain - 0.5) * 2.0
                r = lerp(c_mid[0], c_light[0], t)
                g = lerp(c_mid[1], c_light[1], t)
                b = lerp(c_mid[2], c_light[2], t)

            # Plank variation & knot core darkening
            tone = p_tone + sub_shift
            r = r * tone * p_warm * (1.0 - knot_dark * 0.42)
            g = g * tone * (1.0 - knot_dark * 0.48)
            b = b * tone * (1.0 - knot_dark * 0.52)

            # Recessed dark seam AO
            r = lerp(r, c_seam[0], groove * 0.85)
            g = lerp(g, c_seam[1], groove * 0.85)
            b = lerp(b, c_seam[2], groove * 0.85)

            p3 = rgb_row + x * 3
            rgb[p3] = int(clamp(r, 0.0, 255.0))
            rgb[p3 + 1] = int(clamp(g, 0.0, 255.0))
            rgb[p3 + 2] = int(clamp(b, 0.0, 255.0))

            # Height: raised plank face with subtle grain relief + crisp chamfered grooves
            h = 0.72 + (grain - 0.5) * 0.14 + (f_val - 0.5) * 0.07 - groove * 0.58 - knot_dark * 0.08
            height[idx] = clamp(h)

            # Roughness: smoother satin wood face, rougher pores/latewood/grooves
            rgh = 0.66 + (1.0 - grain) * 0.14 + (m_val - 0.5) * 0.08 + groove * 0.20 + knot_dark * 0.10
            rough[idx] = clamp(rgh, 0.42, 0.96)

    normal_rgb = height_to_normal_rgb(height, SIZE, strength=3.4)
    write_png_rgb(out_dir / "wood_albedo.png", SIZE, SIZE, rgb)
    write_png_rgb(out_dir / "wood_normal.png", SIZE, SIZE, normal_rgb)
    write_png_gray(out_dir / "wood_roughness.png", SIZE, SIZE, floats_to_gray_bytes(rough))
    mean_rgb, mean_r = compute_stats(rgb, rough)
    print(f"  [wood]      meanRGB={mean_rgb}  meanRough={mean_r:.3f}  edgeDelta={check_seamless(rgb, SIZE):.2f}")


# ---------------------------------------------------------------------------
# 2. BRICK — Architectural Running-Bond Terracotta Bricks + Recessed Mortar
# ---------------------------------------------------------------------------

def generate_brick(out_dir: Path) -> None:
    rng = random.Random(202)
    clay_broad = tileable_fbm(SIZE, [(8, 8, 0.45), (16, 16, 0.35), (32, 32, 0.20)], rng)
    clay_grit = tileable_fbm(SIZE, [(64, 64, 0.55), (128, 128, 0.30), (256, 256, 0.15)], rng)
    edge_wobble = tileable_fbm(SIZE, [(16, 16, 0.5), (32, 32, 0.35), (64, 64, 0.15)], rng)

    courses = 8          # 64px per brick course
    bricks_per_row = 4   # 128px per brick
    course_h = SIZE // courses
    brick_w = SIZE // bricks_per_row
    mortar_half = 3.2    # ~6.4px crisp mortar joints

    # Deterministic per-brick kiln color & slight height variation
    brick_palettes = []
    for row in range(courses):
        row_data = []
        for col in range(bricks_per_row):
            # Subtle warm architectural terracotta variations
            dr = rng.uniform(-16.0, 18.0)
            dg = rng.uniform(-11.0, 12.0)
            db = rng.uniform(-9.0, 9.0)
            # Occasional slightly darker kiln-fired brick
            kiln = rng.uniform(0.87, 1.07)
            h_bias = rng.uniform(-0.04, 0.04)
            r_bias = rng.uniform(-0.04, 0.05)
            row_data.append((dr, dg, db, kiln, h_bias, r_bias))
        brick_palettes.append(row_data)

    base_brick = (176.0, 91.0, 69.0)    # Authentic architectural terracotta (#B05B45)
    mortar_col = (204.0, 199.0, 189.0)  # Pale architectural lime-sand mortar

    rgb = bytearray(SIZE * SIZE * 3)
    height = array.array("f", [0.0]) * (SIZE * SIZE)
    rough = array.array("f", [0.0]) * (SIZE * SIZE)

    for y in range(SIZE):
        row_off = y * SIZE
        rgb_row = row_off * 3
        for x in range(SIZE):
            idx = row_off + x
            wob = (edge_wobble[idx] - 0.5) * 2.4
            wy = (y + wob * 0.75) % SIZE
            course_idx = int(wy // course_h) % courses
            y_in_course = wy - course_idx * course_h

            # Running bond half-brick stagger on odd courses
            stagger = (brick_w // 2) if (course_idx & 1) else 0
            wx = (x + stagger + wob) % SIZE
            col_idx = int(wx // brick_w) % bricks_per_row
            x_in_brick = wx - col_idx * brick_w

            # Distance from nearest brick face edge
            dx_edge = min(x_in_brick, brick_w - x_in_brick)
            dy_edge = min(y_in_course, course_h - y_in_course)
            d_edge = min(dx_edge, dy_edge)

            # Rounded corner bevel on bricks
            cx = max(0.0, 7.5 - dx_edge)
            cy = max(0.0, 7.5 - dy_edge)
            corner_dist = math.sqrt(cx * cx + cy * cy)
            eff_edge = d_edge - max(0.0, corner_dist - 4.2) * 0.55

            # 0 = deep mortar, 1 = full raised brick face
            brick_mask = smoothstep(mortar_half - 0.6, mortar_half + 3.2, eff_edge)
            bevel_rim = smoothstep(mortar_half + 0.5, mortar_half + 7.5, eff_edge)

            dr, dg, db, kiln, h_bias, r_bias = brick_palettes[course_idx][col_idx]
            cb = clay_broad[idx]
            cg = clay_grit[idx]

            # Brick surface color with subtle clay mottling & slightly darker edge firing
            edge_fire = lerp(0.88, 1.02, bevel_rim)
            mottle = 0.86 + cb * 0.24 + (cg - 0.5) * 0.14
            br = (base_brick[0] + dr) * kiln * edge_fire * mottle
            bg = (base_brick[1] + dg) * kiln * edge_fire * mottle
            bb = (base_brick[2] + db) * kiln * edge_fire * mottle

            # Mortar color with gritty lime sand texture & subtle contact AO under brick lip
            mortar_ao = lerp(0.84, 1.0, smoothstep(0.0, mortar_half, d_edge))
            # Slightly darken right at brick-mortar crease
            crease_ao = 1.0 - 0.16 * math.exp(-((eff_edge - mortar_half) ** 2) * 0.45)
            m_grit = 0.90 + cg * 0.18
            mr = mortar_col[0] * m_grit * mortar_ao * crease_ao
            mg = mortar_col[1] * m_grit * mortar_ao * crease_ao
            mb = mortar_col[2] * m_grit * mortar_ao * crease_ao

            r = lerp(mr, br, brick_mask)
            g = lerp(mg, bg, brick_mask)
            b = lerp(mb, bb, brick_mask)

            p3 = rgb_row + x * 3
            rgb[p3] = int(clamp(r, 0.0, 255.0))
            rgb[p3 + 1] = int(clamp(g, 0.0, 255.0))
            rgb[p3 + 2] = int(clamp(b, 0.0, 255.0))

            # Heightfield: deep recessed rough mortar + crisp beveled brick face + sandy relief
            h_mortar = 0.18 + cg * 0.08
            h_brick = 0.72 + bevel_rim * 0.14 + h_bias + (cb - 0.5) * 0.07 + (cg - 0.5) * 0.06
            height[idx] = clamp(lerp(h_mortar, h_brick, brick_mask))

            # Roughness: matte terracotta clay + rougher lime mortar
            r_mortar = 0.94 + (cg - 0.5) * 0.06
            r_brick = 0.82 + r_bias + (1.0 - cb) * 0.08 + (cg - 0.5) * 0.08
            rough[idx] = clamp(lerp(r_mortar, r_brick, brick_mask), 0.65, 0.99)

    normal_rgb = height_to_normal_rgb(height, SIZE, strength=5.2)
    write_png_rgb(out_dir / "brick_albedo.png", SIZE, SIZE, rgb)
    write_png_rgb(out_dir / "brick_normal.png", SIZE, SIZE, normal_rgb)
    write_png_gray(out_dir / "brick_roughness.png", SIZE, SIZE, floats_to_gray_bytes(rough))
    mean_rgb, mean_r = compute_stats(rgb, rough)
    print(f"  [brick]     meanRGB={mean_rgb}  meanRough={mean_r:.3f}  edgeDelta={check_seamless(rgb, SIZE):.2f}")


# ---------------------------------------------------------------------------
# 3. CONCRETE — Board-Formed Cast Concrete + Tie-Rod Cone Holes + Micro-Pits
# ---------------------------------------------------------------------------

def generate_concrete(out_dir: Path) -> None:
    rng = random.Random(303)
    mottle = tileable_fbm(SIZE, [(4, 4, 0.42), (8, 8, 0.30), (16, 16, 0.18), (32, 32, 0.10)], rng)
    board_grain = tileable_fbm(SIZE, [(8, 64, 0.55), (16, 128, 0.45)], rng)
    aggregate = tileable_fbm(SIZE, [(64, 64, 0.50), (128, 128, 0.32), (256, 256, 0.18)], rng)
    pit_field = tileable_noise_2d(256, 256, SIZE, rng)

    # 2x4 Tadao-Ando style architectural formwork panels (256w x 128h)
    panel_w = 256
    panel_h = 128
    panel_tint = [
        [1.015, 0.985],
        [0.990, 1.010],
        [1.008, 0.980],
        [0.988, 1.018],
    ]

    # Tie-rod cone holes (2 per panel, cleanly symmetric)
    tie_holes: list[tuple[float, float]] = []
    for py in range(4):
        cy = py * panel_h + panel_h * 0.5
        for px in range(2):
            tie_holes.append((px * panel_w + 64.0, cy))
            tie_holes.append((px * panel_w + 192.0, cy))

    base_col = (165.0, 171.0, 177.0)  # Clean architectural studio concrete (#A5ABB1)
    rgb = bytearray(SIZE * SIZE * 3)
    height = array.array("f", [0.0]) * (SIZE * SIZE)
    rough = array.array("f", [0.0]) * (SIZE * SIZE)

    for y in range(SIZE):
        py_idx = y // panel_h
        y_local = y - py_idx * panel_h
        dy_seam = min(y_local, panel_h - 1 - y_local)
        row_off = y * SIZE
        rgb_row = row_off * 3

        for x in range(SIZE):
            idx = row_off + x
            px_idx = x // panel_w
            x_local = x - px_idx * panel_w
            dx_seam = min(x_local, panel_w - 1 - x_local)

            # Formwork reveal seam (crisp 2.2px architectural chamfer line)
            seam = max(
                1.0 - smoothstep(0.3, 2.3, float(dy_seam)),
                1.0 - smoothstep(0.3, 2.3, float(dx_seam)),
            )

            # Recessed circular tie-rod cone holes + subtle vertical rain streak below
            tie_recess = 0.0
            tie_rim = 0.0
            drip_stain = 0.0
            for hx, hy in tie_holes:
                ddx = ((x - hx + SIZE * 0.5) % SIZE) - SIZE * 0.5
                ddy = ((y - hy + SIZE * 0.5) % SIZE) - SIZE * 0.5
                dist2 = ddx * ddx + ddy * ddy
                if dist2 < 144.0:  # radius 12px check
                    dist = math.sqrt(dist2)
                    # Conical recess radius 6.5px
                    if dist < 8.5:
                        tie_recess = max(tie_recess, 1.0 - smoothstep(2.5, 7.2, dist))
                        # Faint raised concrete collar lip at r ~ 7.5px
                        tie_rim = max(tie_rim, math.exp(-((dist - 7.6) ** 2) * 0.55) * 0.25)
                # Subtle architectural runoff stain below tie-hole
                if 4.0 < ddy < 44.0 and abs(ddx) < 7.0:
                    drip_stain = max(
                        drip_stain,
                        (1.0 - smoothstep(4.0, 44.0, ddy))
                        * math.exp(-(ddx * ddx) / 10.0)
                        * 0.09,
                    )

            # Micro air-void pitting (sparse tiny recessed pores from cast pouring)
            pf = pit_field[idx]
            pit = smoothstep(0.905, 0.975, pf)

            m = mottle[idx]
            bg_val = board_grain[idx]
            ag = aggregate[idx]
            pt = panel_tint[py_idx][px_idx]

            # Luminance variation: clean architectural mottling + faint board-form imprint
            lum = (
                pt
                * (0.90 + m * 0.16 + (bg_val - 0.5) * 0.045 + (ag - 0.5) * 0.08)
                * (1.0 - seam * 0.28)
                * (1.0 - tie_recess * 0.40)
                * (1.0 - drip_stain)
                * (1.0 - pit * 0.22)
            )
            # Subtle cool-warm mineral shift
            warm_shift = (m - 0.5) * 6.0
            r = base_col[0] * lum + warm_shift
            g = base_col[1] * lum + warm_shift * 0.4
            b = base_col[2] * lum - warm_shift * 0.5

            p3 = rgb_row + x * 3
            rgb[p3] = int(clamp(r, 0.0, 255.0))
            rgb[p3 + 1] = int(clamp(g, 0.0, 255.0))
            rgb[p3 + 2] = int(clamp(b, 0.0, 255.0))

            # Heightfield
            h = (
                0.76
                + (m - 0.5) * 0.05
                + (bg_val - 0.5) * 0.04
                + (ag - 0.5) * 0.06
                + tie_rim * 0.06
                - seam * 0.34
                - tie_recess * 0.52
                - pit * 0.24
            )
            height[idx] = clamp(h)

            # Roughness: troweled cast concrete ~0.78..0.90, rougher pits & tie holes
            rgh = (
                0.82
                + (0.5 - m) * 0.14
                + (ag - 0.5) * 0.09
                + seam * 0.12
                + tie_recess * 0.13
                + pit * 0.14
            )
            rough[idx] = clamp(rgh, 0.62, 0.98)

    normal_rgb = height_to_normal_rgb(height, SIZE, strength=3.6)
    write_png_rgb(out_dir / "concrete_albedo.png", SIZE, SIZE, rgb)
    write_png_rgb(out_dir / "concrete_normal.png", SIZE, SIZE, normal_rgb)
    write_png_gray(out_dir / "concrete_roughness.png", SIZE, SIZE, floats_to_gray_bytes(rough))
    mean_rgb, mean_r = compute_stats(rgb, rough)
    print(f"  [concrete]  meanRGB={mean_rgb}  meanRough={mean_r:.3f}  edgeDelta={check_seamless(rgb, SIZE):.2f}")


# ---------------------------------------------------------------------------
# 4. STEEL — Anodized Brushed Gunmetal + Directional Streaks + Panel Rivets
# ---------------------------------------------------------------------------

def generate_steel(out_dir: Path) -> None:
    rng = random.Random(404)
    # Strongly anisotropic horizontal brushed-metal streaks
    brush_fine = tileable_fbm(SIZE, [(4, 128, 0.45), (8, 256, 0.35), (16, 256, 0.20)], rng)
    brush_broad = tileable_fbm(SIZE, [(4, 32, 0.60), (8, 64, 0.40)], rng)
    anodize_cloud = tileable_fbm(SIZE, [(4, 4, 0.55), (8, 8, 0.45)], rng)

    # 2x2 architectural structural steel plates (256x256)
    plate_sz = 256
    plate_shade = [[1.02, 0.97], [0.98, 1.03]]

    # Machined corner rivets inset 18px from each plate edge
    rivets: list[tuple[float, float]] = []
    inset = 18.0
    for py in range(2):
        y0 = py * plate_sz
        for px in range(2):
            x0 = px * plate_sz
            rivets.extend([
                (x0 + inset, y0 + inset),
                (x0 + plate_sz - inset, y0 + inset),
                (x0 + inset, y0 + plate_sz - inset),
                (x0 + plate_sz - inset, y0 + plate_sz - inset),
                (x0 + plate_sz * 0.5, y0 + inset),
                (x0 + plate_sz * 0.5, y0 + plate_sz - inset),
                (x0 + inset, y0 + plate_sz * 0.5),
                (x0 + plate_sz - inset, y0 + plate_sz * 0.5),
            ])

    base_steel = (84.0, 95.0, 108.0)  # Sleek anodized gunmetal (#545F6C)
    rgb = bytearray(SIZE * SIZE * 3)
    height = array.array("f", [0.0]) * (SIZE * SIZE)
    rough = array.array("f", [0.0]) * (SIZE * SIZE)

    for y in range(SIZE):
        py_idx = y // plate_sz
        yl = y - py_idx * plate_sz
        dy_seam = min(yl, plate_sz - 1 - yl)
        row_off = y * SIZE
        rgb_row = row_off * 3

        for x in range(SIZE):
            idx = row_off + x
            px_idx = x // plate_sz
            xl = x - px_idx * plate_sz
            dx_seam = min(xl, plate_sz - 1 - xl)
            d_seam = min(dx_seam, dy_seam)

            # Crisp machined panel seam + subtle bright chamfered bevel highlight right beside seam
            seam_groove = 1.0 - smoothstep(0.4, 2.2, float(d_seam))
            edge_highlight = math.exp(-((d_seam - 3.6) ** 2) * 0.45) * 0.10

            # Raised hemispherical structural rivets with tiny collar recess
            rivet_dome = 0.0
            rivet_collar = 0.0
            for rx, ry in rivets:
                ddx = ((x - rx + SIZE * 0.5) % SIZE) - SIZE * 0.5
                ddy = ((y - ry + SIZE * 0.5) % SIZE) - SIZE * 0.5
                d2 = ddx * ddx + ddy * ddy
                if d2 < 81.0:
                    d = math.sqrt(d2)
                    if d < 5.0:
                        t = d / 5.0
                        rivet_dome = max(rivet_dome, math.sqrt(max(0.0, 1.0 - t * t)))
                    elif d < 7.2:
                        rivet_collar = max(rivet_collar, math.exp(-((d - 5.6) ** 2) * 1.4))

            bf = brush_fine[idx]
            bb = brush_broad[idx]
            ac = anodize_cloud[idx]
            ps = plate_shade[py_idx][px_idx]

            # Albedo: subtle gunmetal brushed sheen + edge machining highlight + dark seams
            lum = (
                ps
                * (0.89 + bf * 0.14 + (bb - 0.5) * 0.08 + (ac - 0.5) * 0.06 + edge_highlight)
                * (1.0 - seam_groove * 0.58)
                * (1.0 - rivet_collar * 0.25)
            )
            # Slightly brighter machined rivet head
            lum += rivet_dome * 0.11

            r = base_steel[0] * lum
            g = base_steel[1] * lum
            b = base_steel[2] * lum

            p3 = rgb_row + x * 3
            rgb[p3] = int(clamp(r, 0.0, 255.0))
            rgb[p3 + 1] = int(clamp(g, 0.0, 255.0))
            rgb[p3 + 2] = int(clamp(b, 0.0, 255.0))

            # Height: brushed micro-grooves + crisp recessed plate seams + domed rivets
            h = (
                0.56
                + (bf - 0.5) * 0.06
                + (bb - 0.5) * 0.03
                - seam_groove * 0.38
                - rivet_collar * 0.08
                + rivet_dome * 0.36
            )
            height[idx] = clamp(h)

            # Roughness: strong expressive directional brushed streaks (0.22..0.46), glossy rivet caps
            rgh = (
                0.34
                + (bf - 0.5) * 0.22
                + (bb - 0.5) * 0.10
                + (ac - 0.5) * 0.05
                + seam_groove * 0.34
                - rivet_dome * 0.12
            )
            rough[idx] = clamp(rgh, 0.14, 0.78)

    normal_rgb = height_to_normal_rgb(height, SIZE, strength=3.1)
    write_png_rgb(out_dir / "steel_albedo.png", SIZE, SIZE, rgb)
    write_png_rgb(out_dir / "steel_normal.png", SIZE, SIZE, normal_rgb)
    write_png_gray(out_dir / "steel_roughness.png", SIZE, SIZE, floats_to_gray_bytes(rough))
    mean_rgb, mean_r = compute_stats(rgb, rough)
    print(f"  [steel]     meanRGB={mean_rgb}  meanRough={mean_r:.3f}  edgeDelta={check_seamless(rgb, SIZE):.2f}")


# ---------------------------------------------------------------------------
# 5. GLASS — Subtle Architectural Frosted Edge Tint + Crisp Reflection Noise
# ---------------------------------------------------------------------------

def generate_glass(out_dir: Path) -> None:
    rng = random.Random(505)
    # Tempered glass subtle low-frequency reflection wave + crisp micro frost speckle
    wave = tileable_fbm(SIZE, [(4, 4, 0.65), (8, 8, 0.35)], rng)
    frost_noise = tileable_fbm(SIZE, [(64, 64, 0.45), (128, 128, 0.35), (256, 256, 0.20)], rng)

    # Architectural curtain-wall pane edge frosting (soft 24px frosted perimeter frame)
    c_clear = (191.0, 229.0, 238.0)   # #BFE5EE matching SandboxDataCatalog
    c_frost = (224.0, 241.0, 246.0)   # Pale architectural frosted edge tint

    rgb = bytearray(SIZE * SIZE * 3)
    height = array.array("f", [0.0]) * (SIZE * SIZE)
    rough = array.array("f", [0.0]) * (SIZE * SIZE)

    for y in range(SIZE):
        dy_edge = min(y, SIZE - 1 - y)
        row_off = y * SIZE
        rgb_row = row_off * 3
        for x in range(SIZE):
            idx = row_off + x
            dx_edge = min(x, SIZE - 1 - x)
            d_edge = min(dx_edge, dy_edge)

            # Soft frosted border fading inward over ~26px + crisp 3px bevel rim
            frost_border = 1.0 - smoothstep(6.0, 32.0, float(d_edge))
            bevel_edge = 1.0 - smoothstep(0.0, 4.0, float(d_edge))

            wv = wave[idx]
            fn = frost_noise[idx]

            # Albedo: cool architectural ice-blue pane transitioning to frosted pale border
            frost_amt = clamp(frost_border * (0.72 + fn * 0.28))
            r = lerp(c_clear[0], c_frost[0], frost_amt) + (wv - 0.5) * 6.0 + (fn - 0.5) * 4.0
            g = lerp(c_clear[1], c_frost[1], frost_amt) + (wv - 0.5) * 5.0 + (fn - 0.5) * 4.0
            b = lerp(c_clear[2], c_frost[2], frost_amt) + (wv - 0.5) * 4.0 + (fn - 0.5) * 3.0

            # Faint architectural edge-tint darken right on the glass gasket line
            r *= 1.0 - bevel_edge * 0.08
            g *= 1.0 - bevel_edge * 0.06
            b *= 1.0 - bevel_edge * 0.05

            p3 = rgb_row + x * 3
            rgb[p3] = int(clamp(r, 0.0, 255.0))
            rgb[p3 + 1] = int(clamp(g, 0.0, 255.0))
            rgb[p3 + 2] = int(clamp(b, 0.0, 255.0))

            # Height: ultra-subtle tempered reflection undulation + micro frost grain on border
            h = 0.55 + (wv - 0.5) * 0.14 + (fn - 0.5) * (0.015 + frost_border * 0.06) - bevel_edge * 0.10
            height[idx] = clamp(h)

            # Roughness: mirror-clear center (0.05..0.09), frosted matte perimeter (0.24..0.34)
            rgh = 0.065 + (fn - 0.5) * 0.025 + frost_border * (0.22 + fn * 0.07)
            rough[idx] = clamp(rgh, 0.03, 0.42)

    normal_rgb = height_to_normal_rgb(height, SIZE, strength=0.75)
    write_png_rgb(out_dir / "glass_albedo.png", SIZE, SIZE, rgb)
    write_png_rgb(out_dir / "glass_normal.png", SIZE, SIZE, normal_rgb)
    write_png_gray(out_dir / "glass_roughness.png", SIZE, SIZE, floats_to_gray_bytes(rough))
    mean_rgb, mean_r = compute_stats(rgb, rough)
    print(f"  [glass]     meanRGB={mean_rgb}  meanRough={mean_r:.3f}  edgeDelta={check_seamless(rgb, SIZE):.2f}")


# ---------------------------------------------------------------------------
# 6. BASEPLATE — Smooth Light Museum Plaster / Cast Studio Concrete Slab
# ---------------------------------------------------------------------------

def generate_baseplate(out_dir: Path) -> None:
    rng = random.Random(606)
    # Soft museum gallery plaster clouding + fine quartz mineral micro-grain
    cloud = tileable_fbm(SIZE, [(4, 4, 0.50), (8, 8, 0.30), (16, 16, 0.20)], rng)
    trowel = tileable_fbm(SIZE, [(16, 32, 0.55), (32, 64, 0.45)], rng)
    mineral = tileable_fbm(SIZE, [(64, 64, 0.45), (128, 128, 0.35), (256, 256, 0.20)], rng)

    base_plaster = (232.0, 235.0, 239.0)  # Clean bright Houdini studio slab (#E8EBEF)
    rgb = bytearray(SIZE * SIZE * 3)
    height = array.array("f", [0.0]) * (SIZE * SIZE)
    rough = array.array("f", [0.0]) * (SIZE * SIZE)

    for y in range(SIZE):
        row_off = y * SIZE
        rgb_row = row_off * 3
        for x in range(SIZE):
            idx = row_off + x
            c = cloud[idx]
            tr = trowel[idx]
            mn = mineral[idx]

            # Subtle, refined gallery plaster luminance modulation
            lum = 0.96 + (c - 0.5) * 0.07 + (tr - 0.5) * 0.03 + (mn - 0.5) * 0.035
            warm = (c - 0.5) * 2.5
            r = base_plaster[0] * lum + warm
            g = base_plaster[1] * lum + warm * 0.4
            b = base_plaster[2] * lum - warm * 0.3

            p3 = rgb_row + x * 3
            rgb[p3] = int(clamp(r, 0.0, 255.0))
            rgb[p3 + 1] = int(clamp(g, 0.0, 255.0))
            rgb[p3 + 2] = int(clamp(b, 0.0, 255.0))

            h = 0.55 + (c - 0.5) * 0.05 + (tr - 0.5) * 0.04 + (mn - 0.5) * 0.05
            height[idx] = clamp(h)

            # Soft architectural satin plaster roughness (0.58..0.72)
            rgh = 0.65 + (0.5 - c) * 0.10 + (tr - 0.5) * 0.06 + (mn - 0.5) * 0.05
            rough[idx] = clamp(rgh, 0.52, 0.78)

    normal_rgb = height_to_normal_rgb(height, SIZE, strength=1.15)
    write_png_rgb(out_dir / "baseplate_albedo.png", SIZE, SIZE, rgb)
    write_png_rgb(out_dir / "baseplate_normal.png", SIZE, SIZE, normal_rgb)
    write_png_gray(out_dir / "baseplate_roughness.png", SIZE, SIZE, floats_to_gray_bytes(rough))
    mean_rgb, mean_r = compute_stats(rgb, rough)
    print(f"  [baseplate] meanRGB={mean_rgb}  meanRough={mean_r:.3f}  edgeDelta={check_seamless(rgb, SIZE):.2f}")


def main() -> None:
    t0 = time.perf_counter()
    project_root = Path(__file__).resolve().parent.parent
    out_dir = project_root / "assets" / "textures" / "pbr"
    out_dir.mkdir(parents=True, exist_ok=True)

    print(f"Generating 512x512 seamless PBR texture sets into {out_dir} (PIL={HAS_PIL})...")
    generate_wood(out_dir)
    generate_brick(out_dir)
    generate_concrete(out_dir)
    generate_steel(out_dir)
    generate_glass(out_dir)
    generate_baseplate(out_dir)

    expected = [
        f"{mat}_{kind}.png"
        for mat in ("wood", "brick", "concrete", "steel", "glass", "baseplate")
        for kind in ("albedo", "normal", "roughness")
    ]
    missing = []
    for fname in expected:
        p = out_dir / fname
        if not p.exists() or p.stat().st_size == 0:
            missing.append(fname)
    if missing:
        raise RuntimeError(f"Missing or empty texture outputs: {missing}")

    dt = time.perf_counter() - t0
    print(f"OK: Generated all {len(expected)} seamless 512x512 PNGs in {dt:.2f}s.")


if __name__ == "__main__":
    main()
