#!/usr/bin/env python3
"""
Photorealistic 2K (2048x2048) Seamless Architectural PBR Texture Suite Generator
for Isometric 3D Destruction Sandbox (Wave 4 Cinema Realism Overhaul).

Generates 40 crisp tileable 2048x2048 PNG PBR maps (*_albedo.png, *_normal.png
[OpenGL +Y up], *_roughness.png, *_ao.png) into assets/textures/pbr/ for:
  1. wood              (weathered architectural cedar planks, organic knots, micro-pores)
  2. brick             (kiln-fired running-bond terracotta bricks, gritty lime mortar, rain patina)
  3. concrete          (board-formed cast concrete, tie-rod cones, rain streaks, micro-pitting)
  4. steel             (anodized brushed gunmetal directional streaks, panel rivets, patina)
  5. glass             (architectural tempered glazing, frosted edge gasket, optical micro-wave)
  6. baseplate         (photorealistic weathered studio concrete slabs + expansion joints)
  7. concrete_interior (raw fractured crushed concrete + Worley gravel aggregate stones)
  8. wood_interior     (freshly snapped pale splintered heartwood tear fibers)
  9. brick_interior    (raw broken porous kiln-fired terracotta clay core + grog pores)
 10. rebar             (oxidized dark mill-scale steel with rust patina & diagonal helical ribs)
"""

from __future__ import annotations

import os
import struct
import sys
import time
import zlib
from pathlib import Path
from typing import Sequence

# Ensure C-speed NumPy is loaded (Ubuntu installs python3-numpy under /usr/bin/python3)
try:
    import numpy as np
except ImportError:
    sys_py = "/usr/bin/python3"
    if os.path.exists(sys_py) and os.path.realpath(sys.executable) != os.path.realpath(sys_py):
        os.execv(sys_py, [sys_py, *sys.argv])
    raise RuntimeError("NumPy is required for 2048x2048 PBR texture generation.")

SIZE = 2048
TWO_PI = float(2.0 * np.pi)


# ---------------------------------------------------------------------------
# Fast Vectorized PNG Writer (zero PIL dependency, ~0.25s per 2K PNG)
# ---------------------------------------------------------------------------

def _png_chunk(chunk_type: bytes, data: bytes) -> bytes:
    chunk = chunk_type + data
    crc = zlib.crc32(chunk) & 0xFFFFFFFF
    return struct.pack(">I", len(data)) + chunk + struct.pack(">I", crc)


def write_png_rgb(path: Path, arr_u8: np.ndarray) -> None:
    h, w, c = arr_u8.shape
    assert c == 3 and arr_u8.dtype == np.uint8
    flat = arr_u8.reshape(h, w * 3)
    buf = np.empty((h, w * 3 + 1), dtype=np.uint8)
    buf[:, 0] = 0  # Filter None
    buf[:, 1:] = flat
    ihdr = struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)
    idat = zlib.compress(buf.tobytes(), level=3)
    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n")
        f.write(_png_chunk(b"IHDR", ihdr))
        f.write(_png_chunk(b"IDAT", idat))
        f.write(_png_chunk(b"IEND", b""))


def write_png_gray(path: Path, arr_u8: np.ndarray) -> None:
    h, w = arr_u8.shape
    assert arr_u8.dtype == np.uint8
    buf = np.empty((h, w + 1), dtype=np.uint8)
    buf[:, 0] = 0
    buf[:, 1:] = arr_u8
    ihdr = struct.pack(">IIBBBBB", w, h, 8, 0, 0, 0, 0)
    idat = zlib.compress(buf.tobytes(), level=3)
    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n")
        f.write(_png_chunk(b"IHDR", ihdr))
        f.write(_png_chunk(b"IDAT", idat))
        f.write(_png_chunk(b"IEND", b""))


# ---------------------------------------------------------------------------
# Vectorized Seamless 2D Noise, Worley Cellular, Blur, OpenGL Normal & Cavity AO
# ---------------------------------------------------------------------------

def smoothstep(e0: float, e1: float, x: np.ndarray) -> np.ndarray:
    t = np.clip((x - e0) / (e1 - e0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def tileable_value_noise(
    gw: int,
    gh: int,
    size: int,
    rng: np.random.Generator,
) -> np.ndarray:
    """100% seamlessly tileable quintic-interpolated 2D value noise in [0, 1]."""
    grid = rng.random((gh, gw), dtype=np.float32)

    fx_all = np.linspace(0.0, gw, size, endpoint=False, dtype=np.float32)
    ix0 = np.floor(fx_all).astype(np.int32) % gw
    ix1 = (ix0 + 1) % gw
    tx = fx_all - np.floor(fx_all)
    tx = tx * tx * tx * (tx * (tx * 6.0 - 15.0) + 10.0)

    fy_all = np.linspace(0.0, gh, size, endpoint=False, dtype=np.float32)
    iy0 = np.floor(fy_all).astype(np.int32) % gh
    iy1 = (iy0 + 1) % gh
    ty = fy_all - np.floor(fy_all)
    ty = ty * ty * ty * (ty * (ty * 6.0 - 15.0) + 10.0)

    r0 = grid[iy0, :]
    r1 = grid[iy1, :]
    v00 = r0[:, ix0]
    v01 = r0[:, ix1]
    v10 = r1[:, ix0]
    v11 = r1[:, ix1]

    a = v00 + (v01 - v00) * tx[None, :]
    b = v10 + (v11 - v10) * tx[None, :]
    return (a + (b - a) * ty[:, None]).astype(np.float32)


def tileable_fbm(
    size: int,
    octaves: Sequence[tuple[int, int, float]],
    rng: np.random.Generator,
) -> np.ndarray:
    total_w = float(sum(w for _, _, w in octaves))
    acc = np.zeros((size, size), dtype=np.float32)
    for gw, gh, w in octaves:
        acc += tileable_value_noise(gw, gh, size, rng) * (w / total_w)
    return acc


def tileable_worley(
    cells_x: int,
    cells_y: int,
    size: int,
    rng: np.random.Generator,
    jitter: float = 0.85,
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """
    Fast vectorized periodic 2D Worley cellular noise returning (f1, f2_minus_f1, cell_id_hash)
    all in float32 [0, 1] range. Great for crushed concrete gravel aggregate & fracture facets.
    """
    pts_x = (0.5 - 0.5 * jitter) + jitter * rng.random((cells_y, cells_x), dtype=np.float32)
    pts_y = (0.5 - 0.5 * jitter) + jitter * rng.random((cells_y, cells_x), dtype=np.float32)
    cell_val = rng.random((cells_y, cells_x), dtype=np.float32)

    gx = np.linspace(0.0, cells_x, size, endpoint=False, dtype=np.float32)
    gy = np.linspace(0.0, cells_y, size, endpoint=False, dtype=np.float32)
    cx = np.floor(gx).astype(np.int32)
    cy = np.floor(gy).astype(np.int32)
    fx = gx - cx
    fy = gy - cy

    d1 = np.full((size, size), 1e9, dtype=np.float32)
    d2 = np.full((size, size), 1e9, dtype=np.float32)
    best_id = np.zeros((size, size), dtype=np.float32)

    for oy in (-1, 0, 1):
        ny = (cy + oy) % cells_y
        for ox in (-1, 0, 1):
            nx = (cx + ox) % cells_x
            px = pts_x[ny[:, None], nx[None, :]] + ox
            py = pts_y[ny[:, None], nx[None, :]] + oy
            dx = px - fx[None, :]
            dy = py - fy[:, None]
            dist2 = dx * dx + dy * dy

            closer1 = dist2 < d1
            d2 = np.where(closer1, d1, np.minimum(d2, dist2))
            d1 = np.where(closer1, dist2, d1)
            best_id = np.where(closer1, cell_val[ny[:, None], nx[None, :]], best_id)

    f1 = np.sqrt(np.maximum(d1, 0.0))
    f2 = np.sqrt(np.maximum(d2, 0.0))
    edge = np.clip(f2 - f1, 0.0, 1.0)
    return np.clip(f1, 0.0, 1.0), edge, best_id


def periodic_box_blur(img: np.ndarray, radius: int) -> np.ndarray:
    """Fast O(N) periodic 2D box blur using cumulative sums (exact wrap-around)."""
    if radius <= 0:
        return img
    k = 2 * radius + 1
    inv_k = np.float32(1.0 / k)

    # Horizontal pass
    pad_x = np.concatenate([img[:, -radius:], img, img[:, :radius]], axis=1)
    cs_x = np.cumsum(pad_x, axis=1, dtype=np.float64)
    cs_x = np.concatenate([np.zeros((img.shape[0], 1), dtype=np.float64), cs_x], axis=1)
    tmp = ((cs_x[:, k:] - cs_x[:, :-k]) * inv_k).astype(np.float32)

    # Vertical pass
    pad_y = np.concatenate([tmp[-radius:, :], tmp, tmp[:radius, :]], axis=0)
    cs_y = np.cumsum(pad_y, axis=0, dtype=np.float64)
    cs_y = np.concatenate([np.zeros((1, img.shape[1]), dtype=np.float64), cs_y], axis=0)
    return ((cs_y[k:, :] - cs_y[:-k, :]) * inv_k).astype(np.float32)


def height_to_normal_u8(height: np.ndarray, strength: float) -> np.ndarray:
    """Seamless OpenGL tangent-space normal map (+X right, +Y up/top, +Z out) via 3x3 Sobel."""
    tl = np.roll(np.roll(height, 1, axis=0), 1, axis=1)
    tc = np.roll(height, 1, axis=0)
    tr = np.roll(np.roll(height, 1, axis=0), -1, axis=1)
    ml = np.roll(height, 1, axis=1)
    mr = np.roll(height, -1, axis=1)
    bl = np.roll(np.roll(height, -1, axis=0), 1, axis=1)
    bc = np.roll(height, -1, axis=0)
    br = np.roll(np.roll(height, -1, axis=0), -1, axis=1)

    gx = (tr + 2.0 * mr + br) - (tl + 2.0 * ml + bl)
    gy = (bl + 2.0 * bc + br) - (tl + 2.0 * tc + tr)

    scale = np.float32(strength * 0.25)
    nx = -gx * scale
    ny = gy * scale
    nz = np.ones_like(height, dtype=np.float32)
    inv_len = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz)

    out = np.empty((height.shape[0], height.shape[1], 3), dtype=np.uint8)
    out[:, :, 0] = np.clip((nx * inv_len * 0.5 + 0.5) * 255.0 + 0.5, 0, 255).astype(np.uint8)
    out[:, :, 1] = np.clip((ny * inv_len * 0.5 + 0.5) * 255.0 + 0.5, 0, 255).astype(np.uint8)
    out[:, :, 2] = np.clip((nz * inv_len * 0.5 + 0.5) * 255.0 + 0.5, 0, 255).astype(np.uint8)
    return out


def height_to_ao_u8(
    height: np.ndarray,
    extra_cavity: np.ndarray | None = None,
    strength: float = 1.65,
    floor_val: float = 0.28,
) -> np.ndarray:
    """Multi-scale horizon/cavity Ambient Occlusion map from heightfield."""
    blur_fine = periodic_box_blur(height, 5)
    blur_med = periodic_box_blur(height, 18)
    blur_wide = periodic_box_blur(height, 48)
    # Recessed pixels below local surroundings get occluded
    cav_fine = np.maximum(0.0, blur_fine - height)
    cav_med = np.maximum(0.0, blur_med - height)
    cav_wide = np.maximum(0.0, blur_wide - height)
    occ = (cav_fine * 1.4 + cav_med * 1.1 + cav_wide * 0.7) * strength
    if extra_cavity is not None:
        occ = occ + extra_cavity
    ao = np.clip(1.0 - occ, floor_val, 1.0)
    return np.clip(ao * 255.0 + 0.5, 0, 255).astype(np.uint8)


def save_pbr_set(
    out_dir: Path,
    name: str,
    albedo_f: np.ndarray,
    height_f: np.ndarray,
    rough_f: np.ndarray,
    normal_strength: float,
    ao_extra: np.ndarray | None = None,
    ao_strength: float = 1.65,
    ao_floor: float = 0.26,
) -> None:
    albedo_u8 = np.clip(albedo_f * 255.0 + 0.5, 0, 255).astype(np.uint8)
    normal_u8 = height_to_normal_u8(height_f, normal_strength)
    rough_u8 = np.clip(rough_f * 255.0 + 0.5, 0, 255).astype(np.uint8)
    ao_u8 = height_to_ao_u8(height_f, extra_cavity=ao_extra, strength=ao_strength, floor_val=ao_floor)

    write_png_rgb(out_dir / f"{name}_albedo.png", albedo_u8)
    write_png_rgb(out_dir / f"{name}_normal.png", normal_u8)
    write_png_gray(out_dir / f"{name}_roughness.png", rough_u8)
    write_png_gray(out_dir / f"{name}_ao.png", ao_u8)

    # Seamless edge check
    dx = np.abs(albedo_u8[:, 0, :].astype(np.float32) - albedo_u8[:, -1, :].astype(np.float32)).mean()
    dy = np.abs(albedo_u8[0, :, :].astype(np.float32) - albedo_u8[-1, :, :].astype(np.float32)).mean()
    m_rgb = tuple(int(v) for v in albedo_u8.mean(axis=(0, 1)))
    m_rgh = float(rough_f.mean())
    m_ao = float(ao_u8.mean() / 255.0)
    print(f"  [{name:17s}] meanRGB={str(m_rgb):15s} meanRgh={m_rgh:.3f} meanAO={m_ao:.3f} edgeDelta={(dx+dy)*0.5:.2f}")


# ---------------------------------------------------------------------------
# 1. WOOD — Weathered Architectural Cedar Planks + Knots + Micro-Fibers
# ---------------------------------------------------------------------------

def generate_wood(out_dir: Path) -> None:
    rng = np.random.default_rng(101)
    y_idx, x_idx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)

    warp = tileable_fbm(SIZE, [(4, 16, 0.50), (8, 32, 0.30), (16, 64, 0.20)], rng)
    fibers = tileable_fbm(SIZE, [(8, 128, 0.40), (16, 256, 0.35), (32, 512, 0.25)], rng)
    pores = tileable_fbm(SIZE, [(32, 512, 0.55), (64, 1024, 0.45)], rng)
    weather = tileable_fbm(SIZE, [(4, 4, 0.55), (8, 8, 0.45)], rng)

    num_planks = 8
    plank_h = SIZE // num_planks  # 256 px per cedar board
    plank_idx = (y_idx // plank_h).astype(np.int32)
    y_in = y_idx - plank_idx * plank_h

    seams_x = np.array([290, 1180, 640, 1620, 410, 1340, 880, 1810], dtype=np.float32)
    phases = np.array([0.0, 1.4, 2.9, 4.3, 0.8, 2.2, 3.8, 5.1], dtype=np.float32)
    tones = np.array([1.04, 0.94, 1.01, 0.96, 1.03, 0.92, 0.99, 1.05], dtype=np.float32)
    warms = np.array([1.03, 0.97, 1.01, 1.04, 0.96, 1.02, 0.99, 1.03], dtype=np.float32)

    p_seam_x = seams_x[plank_idx]
    p_phase = phases[plank_idx]
    p_tone = tones[plank_idx]
    p_warm = warms[plank_idx]

    dist_h = np.minimum(y_in, plank_h - 1.0 - y_in)
    dx_seam = np.abs(((x_idx - p_seam_x + SIZE * 0.5) % SIZE) - SIZE * 0.5)

    # Organic cedar knots (deflect grain rings + dark resin core)
    knots = [
        (610.0, 130.0, 74.0, 26.0),
        (1620.0, 395.0, 62.0, 22.0),
        (360.0, 650.0, 68.0, 24.0),
        (1240.0, 910.0, 58.0, 21.0),
        (820.0, 1165.0, 70.0, 25.0),
        (1710.0, 1410.0, 56.0, 20.0),
        (480.0, 1680.0, 66.0, 23.0),
        (1420.0, 1925.0, 60.0, 22.0),
    ]
    knot_disp = np.zeros((SIZE, SIZE), dtype=np.float32)
    knot_dark = np.zeros((SIZE, SIZE), dtype=np.float32)
    for kx, ky, krx, kry in knots:
        ddx = ((x_idx - kx + SIZE * 0.5) % SIZE) - SIZE * 0.5
        ddy = ((y_idx - ky + SIZE * 0.5) % SIZE) - SIZE * 0.5
        r2 = (ddx / krx) ** 2 + (ddy / kry) ** 2
        mask = r2 < 5.0
        knot_disp[mask] += np.exp(-r2[mask] * 1.1) * 1.8
        core = r2 < 1.3
        knot_dark[core] = np.maximum(knot_dark[core], np.exp(-r2[core] * 2.6))

    ring_coord = (
        (y_in / plank_h) * 7.2
        + (warp - 0.5) * 3.4
        + np.sin(x_idx * (TWO_PI / SIZE) + p_phase) * 0.35
        + knot_disp
        + p_phase
    )
    ring = np.power(0.5 + 0.5 * np.sin(ring_coord * TWO_PI), 0.72)
    grain = np.clip(ring * 0.58 + fibers * 0.30 + pores * 0.12, 0.0, 1.0)

    # Crisp V-chamfer seams + subtle weathered dark grain fissures
    h_groove = 1.0 - smoothstep(1.5, 11.0, dist_h)
    v_groove = 1.0 - smoothstep(1.0, 7.5, dx_seam)
    groove = np.maximum(h_groove, v_groove * 0.92)
    micro_pore = smoothstep(0.84, 0.96, pores)

    # Subtle weathered nail pins inset near butt joints
    nail_mask = np.zeros((SIZE, SIZE), dtype=np.float32)
    for dy_off in (58.0, plank_h - 58.0):
        dn_y = np.abs(y_in - dy_off)
        dn_x = np.abs(dx_seam - 26.0)
        d_nail = np.sqrt(dn_x * dn_x + dn_y * dn_y)
        nail_mask = np.maximum(nail_mask, 1.0 - smoothstep(3.5, 7.5, d_nail))

    c_dark = np.array([96.0, 68.0, 44.0], dtype=np.float32) / 255.0
    c_mid = np.array([142.0, 110.0, 80.0], dtype=np.float32) / 255.0
    c_light = np.array([170.0, 136.0, 102.0], dtype=np.float32) / 255.0
    c_seam = np.array([40.0, 28.0, 18.0], dtype=np.float32) / 255.0
    c_silver = np.array([128.0, 120.0, 110.0], dtype=np.float32) / 255.0

    t_lo = np.clip(grain * 2.0, 0.0, 1.0)[..., None]
    t_hi = np.clip((grain - 0.5) * 2.0, 0.0, 1.0)[..., None]
    base_col = np.where(
        (grain < 0.5)[..., None],
        c_dark + (c_mid - c_dark) * t_lo,
        c_mid + (c_light - c_mid) * t_hi,
    )

    long_grad = 1.0 + 0.025 * np.sin(x_idx * (TWO_PI / SIZE) + p_phase)
    tone_rgb = np.stack([p_tone * p_warm * long_grad, p_tone * long_grad, p_tone * (2.0 - p_warm) * long_grad], axis=-1)
    albedo = base_col * tone_rgb
    # Authentic outdoor weathered cedar silver-grey patina + resin knots + pore darkening
    albedo = albedo * (1.0 - weather[..., None] * 0.16) + c_silver * (weather[..., None] * 0.14)
    albedo *= (1.0 - knot_dark[..., None] * 0.46)
    albedo *= (1.0 - micro_pore[..., None] * 0.16)
    albedo = albedo * (1.0 - groove[..., None] * 0.86) + c_seam * (groove[..., None] * 0.86)
    albedo = albedo * (1.0 - nail_mask[..., None] * 0.58) + np.array([0.14, 0.14, 0.15], dtype=np.float32) * (nail_mask[..., None] * 0.58)

    height = np.clip(
        0.74 + (grain - 0.5) * 0.16 + (fibers - 0.5) * 0.09 - micro_pore * 0.10 - groove * 0.62 - knot_dark * 0.09 - nail_mask * 0.25,
        0.0,
        1.0,
    )
    rough = np.clip(
        0.72 + (1.0 - grain) * 0.14 + micro_pore * 0.12 + weather * 0.09 + groove * 0.20 + knot_dark * 0.09,
        0.50,
        0.98,
    )
    save_pbr_set(out_dir, "wood", albedo, height, rough, normal_strength=5.4, ao_extra=groove * 0.62 + nail_mask * 0.35)


# ---------------------------------------------------------------------------
# 2. BRICK — 2K Kiln-Fired Running-Bond Terracotta + Gritty Lime Mortar + Patina
# ---------------------------------------------------------------------------

def generate_brick(out_dir: Path) -> None:
    rng = np.random.default_rng(202)
    y_idx, x_idx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)

    clay_broad = tileable_fbm(SIZE, [(8, 8, 0.40), (16, 16, 0.35), (32, 32, 0.25)], rng)
    clay_grit = tileable_fbm(SIZE, [(64, 64, 0.40), (128, 128, 0.35), (256, 256, 0.25)], rng)
    micro_sand = tileable_fbm(SIZE, [(256, 256, 0.55), (512, 512, 0.45)], rng)
    edge_wob = tileable_fbm(SIZE, [(16, 16, 0.45), (32, 32, 0.35), (64, 64, 0.20)], rng)
    rain_streak = tileable_fbm(SIZE, [(32, 4, 0.55), (64, 8, 0.45)], rng)

    courses = 16         # 128px per course
    bricks_per_row = 8   # 256px per brick
    course_h = SIZE // courses
    brick_w = SIZE // bricks_per_row
    mortar_half = 8.5

    wob = (edge_wob - 0.5) * 6.5
    wy = (y_idx + wob * 0.72) % SIZE
    course_idx = (wy // course_h).astype(np.int32) % courses
    y_in = wy - course_idx * course_h

    stagger = np.where((course_idx & 1) == 1, brick_w // 2, 0).astype(np.float32)
    wx = (x_idx + stagger + wob) % SIZE
    col_idx = (wx // brick_w).astype(np.int32) % bricks_per_row
    x_in = wx - col_idx * brick_w

    dx_edge = np.minimum(x_in, brick_w - x_in)
    dy_edge = np.minimum(y_in, course_h - y_in)
    d_edge = np.minimum(dx_edge, dy_edge)

    cx = np.maximum(0.0, 20.0 - dx_edge)
    cy = np.maximum(0.0, 20.0 - dy_edge)
    eff_edge = d_edge - np.maximum(0.0, np.sqrt(cx * cx + cy * cy) - 11.0) * 0.55

    brick_mask = smoothstep(mortar_half - 1.5, mortar_half + 7.5, eff_edge)
    bevel_rim = smoothstep(mortar_half + 1.5, mortar_half + 20.0, eff_edge)

    # Per-brick kiln-fired color & relief variation
    p_dr = rng.uniform(-22.0, 22.0, size=(courses, bricks_per_row)).astype(np.float32)
    p_dg = rng.uniform(-14.0, 14.0, size=(courses, bricks_per_row)).astype(np.float32)
    p_db = rng.uniform(-11.0, 11.0, size=(courses, bricks_per_row)).astype(np.float32)
    p_kiln = rng.uniform(0.80, 1.09, size=(courses, bricks_per_row)).astype(np.float32)
    # Occasional darker over-fired clinker brick
    clinker = rng.random((courses, bricks_per_row)) < 0.14
    p_kiln[clinker] *= 0.76
    p_h = rng.uniform(-0.055, 0.055, size=(courses, bricks_per_row)).astype(np.float32)
    p_r = rng.uniform(-0.05, 0.05, size=(courses, bricks_per_row)).astype(np.float32)

    dr = p_dr[course_idx, col_idx]
    dg = p_dg[course_idx, col_idx]
    db = p_db[course_idx, col_idx]
    kiln = p_kiln[course_idx, col_idx]
    hb = p_h[course_idx, col_idx]
    rb = p_r[course_idx, col_idx]

    edge_fire = 0.84 + 0.18 * bevel_rim
    mottle = 0.82 + clay_broad * 0.26 + (clay_grit - 0.5) * 0.14 + (micro_sand - 0.5) * 0.08
    # Authentic mineral rain patina, subtle white efflorescence dust & clay pores
    clay_pit = smoothstep(0.86, 0.97, micro_sand)
    patina = 1.0 - rain_streak * 0.14
    efflor = smoothstep(0.74, 0.94, clay_broad * 0.6 + rain_streak * 0.4) * 0.10

    br = ((136.0 + dr * 0.85) * kiln * edge_fire * mottle * patina) / 255.0 + efflor
    bg = ((73.0 + dg * 0.80) * kiln * edge_fire * mottle * patina) / 255.0 + efflor
    bb = ((60.0 + db * 0.80) * kiln * edge_fire * mottle * patina) / 255.0 + efflor * 0.95
    brick_rgb = np.stack([br, bg, bb], axis=-1) * (1.0 - clay_pit[..., None] * 0.20)

    # Gritty weathered architectural lime-grey mortar
    mortar_ao = 0.76 + 0.24 * smoothstep(0.0, mortar_half, d_edge)
    crease_ao = 1.0 - 0.28 * np.exp(-((eff_edge - mortar_half) ** 2) * 0.09)
    m_grit = (0.84 + clay_grit * 0.18 + (micro_sand - 0.5) * 0.14) * mortar_ao * crease_ao
    mortar_base = np.array([170.0, 165.0, 157.0], dtype=np.float32) / 255.0
    mortar_rgb = mortar_base[None, None, :] * m_grit[..., None]

    albedo = np.clip(mortar_rgb + (brick_rgb - mortar_rgb) * brick_mask[..., None], 0.0, 1.0)

    h_mortar = 0.16 + clay_grit * 0.07 + micro_sand * 0.05
    h_brick = 0.72 + bevel_rim * 0.16 + hb + (clay_broad - 0.5) * 0.08 + (clay_grit - 0.5) * 0.06 - clay_pit * 0.12
    height = np.clip(h_mortar + (h_brick - h_mortar) * brick_mask, 0.0, 1.0)

    r_mortar = 0.95 + (micro_sand - 0.5) * 0.05
    r_brick = 0.87 + rb + (1.0 - clay_broad) * 0.08 + clay_pit * 0.08
    rough = np.clip(r_mortar + (r_brick - r_mortar) * brick_mask, 0.72, 0.99)

    mortar_cav = (1.0 - brick_mask) * 0.48
    save_pbr_set(out_dir, "brick", albedo, height, rough, normal_strength=7.5, ao_extra=mortar_cav)


# ---------------------------------------------------------------------------
# 3. CONCRETE — 2K Board-Formed Architectural Cast Concrete + Tie-Holes & Rain
# ---------------------------------------------------------------------------

def generate_concrete(out_dir: Path) -> None:
    rng = np.random.default_rng(303)
    y_idx, x_idx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)

    mottle = tileable_fbm(SIZE, [(4, 4, 0.40), (8, 8, 0.28), (16, 16, 0.18), (32, 32, 0.14)], rng)
    board_grain = tileable_fbm(SIZE, [(8, 128, 0.50), (16, 256, 0.50)], rng)
    aggregate = tileable_fbm(SIZE, [(64, 64, 0.35), (128, 128, 0.35), (256, 256, 0.30)], rng)
    micro_grain = tileable_fbm(SIZE, [(256, 256, 0.55), (512, 512, 0.45)], rng)
    rain_streak = tileable_fbm(SIZE, [(32, 4, 0.55), (64, 8, 0.45)], rng)
    pit_raw = tileable_value_noise(512, 512, SIZE, rng)

    # 2x4 architectural Tadao-Ando formwork panels (1024w x 512h)
    panel_w = 1024
    panel_h = 512
    px_idx = (x_idx // panel_w).astype(np.int32)
    py_idx = (y_idx // panel_h).astype(np.int32)
    x_loc = x_idx - px_idx * panel_w
    y_loc = y_idx - py_idx * panel_h

    dx_seam = np.minimum(x_loc, panel_w - 1.0 - x_loc)
    dy_seam = np.minimum(y_loc, panel_h - 1.0 - y_loc)
    seam = np.maximum(1.0 - smoothstep(1.0, 7.5, dy_seam), 1.0 - smoothstep(1.0, 7.5, dx_seam))

    panel_tints = np.array(
        [[1.02, 0.98], [0.985, 1.015], [1.012, 0.975], [0.982, 1.022]],
        dtype=np.float32,
    )
    pt = panel_tints[py_idx, px_idx]

    # Subtle architectural tie-rod cone holes (2 per formwork panel) + realistic rain drips
    tie_recess = np.zeros((SIZE, SIZE), dtype=np.float32)
    tie_rim = np.zeros((SIZE, SIZE), dtype=np.float32)
    drip_stain = np.zeros((SIZE, SIZE), dtype=np.float32)
    for py in range(4):
        cy = py * panel_h + panel_h * 0.5
        for px in range(2):
            for hx_off in (256.0, 768.0):
                hx = px * panel_w + hx_off
                ddx = ((x_idx - hx + SIZE * 0.5) % SIZE) - SIZE * 0.5
                ddy = ((y_idx - cy + SIZE * 0.5) % SIZE) - SIZE * 0.5
                d = np.sqrt(ddx * ddx + ddy * ddy)
                tie_recess = np.maximum(tie_recess, 1.0 - smoothstep(9.0, 24.0, d))
                tie_rim = np.maximum(tie_rim, np.exp(-((d - 25.5) ** 2) * 0.045) * 0.25)
                drip_m = (ddy > 12.0) & (ddy < 190.0) & (np.abs(ddx) < 28.0)
                if np.any(drip_m):
                    drip_val = (1.0 - smoothstep(12.0, 190.0, ddy[drip_m])) * np.exp(-(ddx[drip_m] ** 2) / 150.0) * 0.14
                    drip_stain[drip_m] = np.maximum(drip_stain[drip_m], drip_val)

    # Subtle architectural grime & water-drip weathering right under horizontal formwork panel seams
    seam_runoff = (1.0 - smoothstep(4.0, 96.0, y_loc)) * (0.45 + rain_streak * 0.75) * 0.11

    # Sparse crisp micro air-voids + hairline curing crazing
    pit = smoothstep(0.925, 0.985, pit_raw)
    hairline = 1.0 - smoothstep(0.004, 0.020, np.abs(tileable_fbm(SIZE, [(16, 16, 0.6), (32, 32, 0.4)], rng) - 0.5))
    hairline *= smoothstep(0.55, 0.78, mottle) * 0.45

    lum = (
        pt
        * (0.86 + mottle * 0.18 + (board_grain - 0.5) * 0.055 + (aggregate - 0.5) * 0.08 + (micro_grain - 0.5) * 0.065)
        * (1.0 - rain_streak * 0.09)
        * (1.0 - seam_runoff)
        * (1.0 - seam * 0.38)
        * (1.0 - tie_recess * 0.50)
        * (1.0 - drip_stain * 1.25)
        * (1.0 - pit * 0.32)
        * (1.0 - hairline * 0.24)
    )
    warm = (mottle - 0.5) * (9.0 / 255.0)
    base = np.array([154.0, 157.0, 161.0], dtype=np.float32) / 255.0
    albedo = np.stack([
        base[0] * lum + warm,
        base[1] * lum + warm * 0.45,
        base[2] * lum - warm * 0.45,
    ], axis=-1)

    height = np.clip(
        0.76
        + (mottle - 0.5) * 0.06
        + (board_grain - 0.5) * 0.04
        + (aggregate - 0.5) * 0.07
        + (micro_grain - 0.5) * 0.05
        + tie_rim * 0.06
        - seam * 0.38
        - tie_recess * 0.58
        - pit * 0.34
        - hairline * 0.18,
        0.0,
        1.0,
    )
    rough = np.clip(
        0.84 + (0.5 - mottle) * 0.13 + (aggregate - 0.5) * 0.09 + seam * 0.12 + tie_recess * 0.12 + pit * 0.14 + rain_streak * 0.05 + seam_runoff * 0.25,
        0.62,
        0.98,
    )
    save_pbr_set(out_dir, "concrete", albedo, height, rough, normal_strength=6.2, ao_extra=seam * 0.40 + tie_recess * 0.56 + pit * 0.22)


# ---------------------------------------------------------------------------
# 4. STEEL — 2K Anodized Brushed Gunmetal + Directional Streaks + Rivets + Patina
# ---------------------------------------------------------------------------

def generate_steel(out_dir: Path) -> None:
    rng = np.random.default_rng(404)
    y_idx, x_idx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)

    brush_fine = tileable_fbm(SIZE, [(4, 256, 0.38), (8, 512, 0.34), (16, 1024, 0.28)], rng)
    brush_broad = tileable_fbm(SIZE, [(4, 64, 0.55), (8, 128, 0.45)], rng)
    patina_cloud = tileable_fbm(SIZE, [(8, 8, 0.50), (16, 16, 0.30), (32, 32, 0.20)], rng)
    micro_scratch = tileable_fbm(SIZE, [(16, 512, 0.5), (64, 512, 0.5)], rng)

    # 4x4 machined architectural gunmetal steel plates (512x512 each)
    plate_sz = 512
    px_idx = (x_idx // plate_sz).astype(np.int32)
    py_idx = (y_idx // plate_sz).astype(np.int32)
    xl = x_idx - px_idx * plate_sz
    yl = y_idx - py_idx * plate_sz

    dx_s = np.minimum(xl, plate_sz - 1.0 - xl)
    dy_s = np.minimum(yl, plate_sz - 1.0 - yl)
    d_seam = np.minimum(dx_s, dy_s)
    seam_groove = 1.0 - smoothstep(1.2, 6.2, d_seam)
    edge_hi = np.exp(-((d_seam - 10.5) ** 2) * 0.04) * 0.12

    plate_shade = rng.uniform(0.94, 1.05, size=(4, 4)).astype(np.float32)[py_idx, px_idx]

    # Rivet bolts along panel borders (vectorized modulo inside each 512x512 plate)
    inset = 36.0
    rivet_coords = [
        (inset, inset), (plate_sz - inset, inset),
        (inset, plate_sz - inset), (plate_sz - inset, plate_sz - inset),
        (plate_sz * 0.5, inset), (plate_sz * 0.5, plate_sz - inset),
        (inset, plate_sz * 0.5), (plate_sz - inset, plate_sz * 0.5),
    ]
    rivet_dome = np.zeros((SIZE, SIZE), dtype=np.float32)
    rivet_collar = np.zeros((SIZE, SIZE), dtype=np.float32)
    for rx, ry in rivet_coords:
        d = np.sqrt((xl - rx) ** 2 + (yl - ry) ** 2)
        in_dome = d < 13.5
        t = np.clip(d / 13.5, 0.0, 1.0)
        rivet_dome = np.maximum(rivet_dome, np.where(in_dome, np.sqrt(np.maximum(0.0, 1.0 - t * t)), 0.0))
        rivet_collar = np.maximum(rivet_collar, np.exp(-((d - 15.5) ** 2) * 0.16))

    # Subtle edge oxidation / oil patina near panel seams
    seam_patina = (1.0 - smoothstep(4.0, 48.0, d_seam)) * patina_cloud

    base_steel = np.array([58.0, 65.0, 75.0], dtype=np.float32) / 255.0
    patina_rust = np.array([82.0, 58.0, 44.0], dtype=np.float32) / 255.0

    lum = (
        plate_shade
        * (0.86 + brush_fine * 0.16 + (brush_broad - 0.5) * 0.10 + (patina_cloud - 0.5) * 0.08 + edge_hi)
        * (1.0 - seam_groove * 0.62)
        * (1.0 - rivet_collar * 0.30)
        + rivet_dome * 0.13
    )
    albedo = base_steel[None, None, :] * lum[..., None]
    albedo = albedo * (1.0 - seam_patina[..., None] * 0.25) + patina_rust[None, None, :] * (seam_patina[..., None] * 0.25)

    height = np.clip(
        0.55
        + (brush_fine - 0.5) * 0.07
        + (micro_scratch - 0.5) * 0.04
        - seam_groove * 0.42
        - rivet_collar * 0.12
        + rivet_dome * 0.38,
        0.0,
        1.0,
    )
    rough = np.clip(
        0.34
        + (brush_fine - 0.5) * 0.24
        + (brush_broad - 0.5) * 0.10
        + seam_patina * 0.22
        + seam_groove * 0.36
        - rivet_dome * 0.14,
        0.12,
        0.84,
    )
    save_pbr_set(out_dir, "steel", albedo, height, rough, normal_strength=5.0, ao_extra=seam_groove * 0.48 + rivet_collar * 0.32)


# ---------------------------------------------------------------------------
# 5. GLASS — 2K Architectural Tempered Glazing + Frosted Edge Gasket
# ---------------------------------------------------------------------------

def generate_glass(out_dir: Path) -> None:
    rng = np.random.default_rng(505)
    y_idx, x_idx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)

    wave = tileable_fbm(SIZE, [(4, 4, 0.60), (8, 8, 0.40)], rng)
    frost_noise = tileable_fbm(SIZE, [(64, 64, 0.40), (128, 128, 0.35), (256, 256, 0.25)], rng)

    d_edge = np.minimum(np.minimum(x_idx, SIZE - 1.0 - x_idx), np.minimum(y_idx, SIZE - 1.0 - y_idx))
    frost_border = 1.0 - smoothstep(18.0, 110.0, d_edge)
    gasket_rim = 1.0 - smoothstep(0.0, 14.0, d_edge)

    c_clear = np.array([188.0, 228.0, 238.0], dtype=np.float32) / 255.0
    c_frost = np.array([224.0, 241.0, 246.0], dtype=np.float32) / 255.0
    frost_amt = np.clip(frost_border * (0.72 + frost_noise * 0.28), 0.0, 1.0)[..., None]

    albedo = c_clear + (c_frost - c_clear) * frost_amt
    albedo += ((wave - 0.5) * 0.025 + (frost_noise - 0.5) * 0.015)[..., None]
    albedo *= (1.0 - gasket_rim[..., None] * 0.14)

    height = np.clip(0.55 + (wave - 0.5) * 0.16 + (frost_noise - 0.5) * (0.015 + frost_border * 0.07) - gasket_rim * 0.14, 0.0, 1.0)
    rough = np.clip(0.055 + (frost_noise - 0.5) * 0.025 + frost_border * (0.24 + frost_noise * 0.08), 0.025, 0.44)
    save_pbr_set(out_dir, "glass", albedo, height, rough, normal_strength=1.4, ao_extra=gasket_rim * 0.22, ao_floor=0.72)


# ---------------------------------------------------------------------------
# 6. BASEPLATE — 2K Photorealistic Weathered Cast Architectural Studio Concrete
# ---------------------------------------------------------------------------

def generate_baseplate(out_dir: Path) -> None:
    rng = np.random.default_rng(606)
    y_idx, x_idx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)

    macro = tileable_fbm(SIZE, [(4, 4, 0.45), (8, 8, 0.30), (16, 16, 0.25)], rng)
    trowel = tileable_fbm(SIZE, [(16, 32, 0.50), (32, 64, 0.50)], rng)
    mineral = tileable_fbm(SIZE, [(64, 64, 0.35), (128, 128, 0.35), (256, 256, 0.30)], rng)
    speckle = tileable_fbm(SIZE, [(256, 256, 0.55), (512, 512, 0.45)], rng)
    stain = tileable_fbm(SIZE, [(4, 4, 0.65), (8, 8, 0.35)], rng)
    pit_raw = tileable_value_noise(512, 512, SIZE, rng)

    # 2x2 large poured architectural concrete slabs (1024px = 4m bays at world scale 0.125)
    slab = 1024
    sx_idx = (x_idx // slab).astype(np.int32)
    sy_idx = (y_idx // slab).astype(np.int32)
    xl = x_idx - sx_idx * slab
    yl = y_idx - sy_idx * slab

    dx_j = np.minimum(xl, slab - 1.0 - xl)
    dy_j = np.minimum(yl, slab - 1.0 - yl)
    exp_joint = np.maximum(1.0 - smoothstep(1.2, 6.5, dx_j), 1.0 - smoothstep(1.2, 6.5, dy_j))
    slab_tone = np.array([[1.015, 0.985], [0.990, 1.010]], dtype=np.float32)[sy_idx, sx_idx]

    pit = smoothstep(0.935, 0.988, pit_raw)
    weather_stain = smoothstep(0.62, 0.88, stain) * 0.11

    base = np.array([204.0, 210.0, 217.0], dtype=np.float32) / 255.0
    lum = (
        slab_tone
        * (0.91 + (macro - 0.5) * 0.15 + (trowel - 0.5) * 0.06 + (mineral - 0.5) * 0.08 + (speckle - 0.5) * 0.06)
        * (1.0 - weather_stain)
        * (1.0 - exp_joint * 0.28)
        * (1.0 - pit * 0.22)
    )
    warm = (macro - 0.5) * (6.0 / 255.0) - weather_stain * 0.015
    albedo = np.stack([base[0] * lum + warm, base[1] * lum + warm * 0.35, base[2] * lum - warm * 0.4], axis=-1)

    height = np.clip(
        0.65
        + (macro - 0.5) * 0.07
        + (trowel - 0.5) * 0.05
        + (mineral - 0.5) * 0.07
        + (speckle - 0.5) * 0.05
        - exp_joint * 0.34
        - pit * 0.28,
        0.0,
        1.0,
    )
    rough = np.clip(
        0.66 + (0.5 - macro) * 0.16 + (trowel - 0.5) * 0.10 + (speckle - 0.5) * 0.08 + exp_joint * 0.20 + pit * 0.16 - weather_stain * 0.25,
        0.44,
        0.92,
    )
    save_pbr_set(out_dir, "baseplate", albedo, height, rough, normal_strength=3.8, ao_extra=exp_joint * 0.34 + pit * 0.18)


# ---------------------------------------------------------------------------
# 7. CONCRETE_INTERIOR — Raw Crushed Fracture Concrete + Gravel Aggregate
# ---------------------------------------------------------------------------

def generate_concrete_interior(out_dir: Path) -> None:
    rng = np.random.default_rng(707)

    # Multi-scale crushed angular aggregate stones embedded in raw dusty Portland cement
    f1_big, edge_big, id_big = tileable_worley(24, 24, SIZE, rng, jitter=0.90)
    f1_med, edge_med, id_med = tileable_worley(56, 56, SIZE, rng, jitter=0.92)
    f1_sml, edge_sml, id_sml = tileable_worley(128, 128, SIZE, rng, jitter=0.92)

    fracture_crags = tileable_fbm(SIZE, [(8, 8, 0.35), (16, 16, 0.30), (32, 32, 0.20), (64, 64, 0.15)], rng)
    cement_dust = tileable_fbm(SIZE, [(64, 64, 0.40), (128, 128, 0.35), (256, 256, 0.25)], rng)

    # Select ~35% of big cells & ~40% of medium cells as exposed fractured gravel stones
    big_stone = (id_big > 0.62).astype(np.float32) * smoothstep(0.03, 0.16, edge_big)
    med_stone = (id_med > 0.58).astype(np.float32) * smoothstep(0.04, 0.18, edge_med) * (1.0 - big_stone * 0.75)
    sml_grit = smoothstep(0.05, 0.22, edge_sml)

    # Raw dusty pale-cool fractured cement mortar matrix
    cement_col = np.array([152.0, 155.0, 158.0], dtype=np.float32) / 255.0
    cement_rgb = cement_col[None, None, :] * (0.76 + fracture_crags * 0.28 + (cement_dust - 0.5) * 0.18)[..., None]

    # Contrasting gravel aggregate colors (dark basalt, slate grey, warm quartz pebbles)
    stone_shade_big = np.where(id_big > 0.84, 0.46, np.where(id_big > 0.72, 0.86, 0.64)).astype(np.float32)
    stone_warm_big = np.where(id_big > 0.72, 0.03, -0.015).astype(np.float32)
    stone_rgb_big = np.stack([
        stone_shade_big + stone_warm_big,
        stone_shade_big + stone_warm_big * 0.5,
        stone_shade_big - stone_warm_big * 0.6,
    ], axis=-1) * (0.85 + cement_dust[..., None] * 0.24)

    stone_shade_med = np.where(id_med > 0.80, 0.42, 0.78).astype(np.float32)
    stone_rgb_med = np.repeat(stone_shade_med[..., None], 3, axis=-1) * (0.86 + cement_dust[..., None] * 0.22)

    albedo = cement_rgb * (1.0 - big_stone[..., None]) + stone_rgb_big * big_stone[..., None]
    albedo = albedo * (1.0 - med_stone[..., None] * 0.85) + stone_rgb_med * (med_stone[..., None] * 0.85)

    # Jagged fracture crack lines & deep broken voids
    cracks = (1.0 - smoothstep(0.01, 0.06, edge_big)) * 0.65 + (1.0 - smoothstep(0.01, 0.05, edge_med)) * 0.35
    albedo *= (1.0 - cracks[..., None] * 0.42)

    # High-relief jagged fracture heightfield
    height = np.clip(
        0.46
        + (fracture_crags - 0.5) * 0.34
        + big_stone * (0.28 - f1_big * 0.22)
        + med_stone * (0.18 - f1_med * 0.14)
        + sml_grit * 0.07
        + (cement_dust - 0.5) * 0.08
        - cracks * 0.34,
        0.0,
        1.0,
    )
    rough = np.clip(0.92 + (1.0 - fracture_crags) * 0.07 - big_stone * 0.10 + cracks * 0.06, 0.76, 0.99)
    save_pbr_set(out_dir, "concrete_interior", albedo, height, rough, normal_strength=9.5, ao_extra=cracks * 0.48, ao_strength=2.1, ao_floor=0.20)


# ---------------------------------------------------------------------------
# 8. WOOD_INTERIOR — Freshly Snapped Pale Splintered Inner Timber Grain
# ---------------------------------------------------------------------------

def generate_wood_interior(out_dir: Path) -> None:
    rng = np.random.default_rng(808)
    splinters = tileable_fbm(SIZE, [(8, 256, 0.38), (16, 512, 0.34), (32, 1024, 0.28)], rng)
    tear_ridges = tileable_fbm(SIZE, [(4, 64, 0.50), (8, 128, 0.30), (16, 256, 0.20)], rng)
    fine_fiber = tileable_fbm(SIZE, [(32, 512, 0.50), (64, 1024, 0.50)], rng)

    # Sharp jagged splinter valleys where fibers tore apart
    tear_sharp = np.abs(tear_ridges - 0.5) * 2.0
    c_pale = np.array([224.0, 190.0, 140.0], dtype=np.float32) / 255.0
    c_mid = np.array([196.0, 152.0, 102.0], dtype=np.float32) / 255.0
    c_trough = np.array([138.0, 98.0, 60.0], dtype=np.float32) / 255.0

    mix_t = np.clip(splinters * 0.65 + fine_fiber * 0.35, 0.0, 1.0)[..., None]
    albedo = c_mid + (c_pale - c_mid) * mix_t
    valley = (1.0 - smoothstep(0.04, 0.28, tear_sharp))[..., None]
    albedo = albedo * (1.0 - valley * 0.55) + c_trough * (valley * 0.55)

    height = np.clip(0.32 + tear_sharp * 0.42 + (splinters - 0.5) * 0.28 + (fine_fiber - 0.5) * 0.14, 0.0, 1.0)
    rough = np.clip(0.86 + (1.0 - splinters) * 0.10 + (1.0 - tear_sharp) * 0.08, 0.72, 0.99)
    save_pbr_set(out_dir, "wood_interior", albedo, height, rough, normal_strength=8.2, ao_extra=(1.0 - tear_sharp) * 0.35, ao_strength=1.9)


# ---------------------------------------------------------------------------
# 9. BRICK_INTERIOR — Raw Fractured Porous Terracotta Clay Core
# ---------------------------------------------------------------------------

def generate_brick_interior(out_dir: Path) -> None:
    rng = np.random.default_rng(909)
    _, edge_shatter, id_shatter = tileable_worley(28, 28, SIZE, rng, jitter=0.92)
    clay_core = tileable_fbm(SIZE, [(8, 8, 0.35), (16, 16, 0.30), (32, 32, 0.20), (64, 64, 0.15)], rng)
    grog = tileable_fbm(SIZE, [(128, 128, 0.50), (256, 256, 0.50)], rng)
    pores_raw = tileable_value_noise(512, 512, SIZE, rng)

    # Fired porous clay voids + pale grog sand flecks + broken conchoidal ridges
    pore_void = smoothstep(0.86, 0.97, pores_raw)
    grog_fleck = smoothstep(0.82, 0.94, grog)
    crack = 1.0 - smoothstep(0.015, 0.085, edge_shatter)

    c_deep = np.array([148.0, 62.0, 44.0], dtype=np.float32) / 255.0
    c_bright = np.array([196.0, 96.0, 68.0], dtype=np.float32) / 255.0
    c_dust = np.array([216.0, 162.0, 134.0], dtype=np.float32) / 255.0

    t = np.clip(clay_core * 0.72 + id_shatter * 0.28, 0.0, 1.0)[..., None]
    albedo = c_deep + (c_bright - c_deep) * t
    albedo = albedo * (1.0 - grog_fleck[..., None] * 0.35) + c_dust * (grog_fleck[..., None] * 0.35)
    albedo *= (1.0 - pore_void[..., None] * 0.45) * (1.0 - crack[..., None] * 0.36)

    height = np.clip(
        0.54 + (clay_core - 0.5) * 0.34 + (id_shatter - 0.5) * 0.14 + (grog - 0.5) * 0.10 - pore_void * 0.38 - crack * 0.30,
        0.0,
        1.0,
    )
    rough = np.clip(0.90 + (1.0 - clay_core) * 0.08 + pore_void * 0.08, 0.78, 0.99)
    save_pbr_set(out_dir, "brick_interior", albedo, height, rough, normal_strength=8.8, ao_extra=crack * 0.42 + pore_void * 0.34, ao_strength=2.0)


# ---------------------------------------------------------------------------
# 10. REBAR — Oxidized Dark Structural Steel with Rust Patina & Helical Ribs
# ---------------------------------------------------------------------------

def generate_rebar(out_dir: Path) -> None:
    rng = np.random.default_rng(1010)
    y_idx, x_idx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)

    rust_macro = tileable_fbm(SIZE, [(8, 8, 0.45), (16, 16, 0.30), (32, 32, 0.25)], rng)
    rust_grit = tileable_fbm(SIZE, [(64, 64, 0.45), (128, 128, 0.35), (256, 256, 0.20)], rng)
    mill_scale = tileable_fbm(SIZE, [(16, 128, 0.55), (32, 256, 0.45)], rng)

    # Diagonal helical structural rebar deformation ribs (periodic in both X & Y!)
    u = x_idx / SIZE
    v = y_idx / SIZE
    # 16 diagonal ribs + 2 longitudinal weld ridges per tile
    diag_phase = (v * 16.0 + u * 4.0) * TWO_PI
    rib_wave = np.power(np.maximum(0.0, np.sin(diag_phase)), 3.2)
    long_ridge = np.power(np.maximum(0.0, np.cos(u * 2.0 * TWO_PI)), 16.0)
    ribs = np.clip(np.maximum(rib_wave * 0.85, long_ridge), 0.0, 1.0)

    # Oxidized rust concentrates in rib valleys while peaks retain dark forged steel mill scale
    rust_mask = smoothstep(0.36, 0.74, rust_macro * 0.72 + rust_grit * 0.28 - ribs * 0.22)

    c_steel = np.array([46.0, 50.0, 56.0], dtype=np.float32) / 255.0
    c_peak = np.array([86.0, 92.0, 100.0], dtype=np.float32) / 255.0
    c_rust_dark = np.array([102.0, 48.0, 26.0], dtype=np.float32) / 255.0
    c_rust_bright = np.array([158.0, 76.0, 36.0], dtype=np.float32) / 255.0

    steel_rgb = (c_steel + (c_peak - c_steel) * ribs[..., None]) * (0.82 + mill_scale[..., None] * 0.30)
    rust_rgb = c_rust_dark + (c_rust_bright - c_rust_dark) * rust_grit[..., None]

    albedo = np.clip(steel_rgb * (1.0 - rust_mask[..., None]) + rust_rgb * rust_mask[..., None], 0.0, 1.0)
    height = np.clip(0.30 + ribs * 0.52 + (rust_grit - 0.5) * 0.14 + (mill_scale - 0.5) * 0.06, 0.0, 1.0)
    rough = np.clip(0.42 + rust_mask * 0.44 + (rust_grit - 0.5) * 0.10 - ribs * 0.12, 0.24, 0.96)

    save_pbr_set(out_dir, "rebar", albedo, height, rough, normal_strength=7.5, ao_extra=(1.0 - ribs) * 0.38)


# ---------------------------------------------------------------------------
# 11. ASPHALT — 2K Weathered Highway Aggregate Asphalt + Tire Wear & Road Grit
# ---------------------------------------------------------------------------

def generate_asphalt(out_dir: Path) -> None:
    rng = np.random.default_rng(1111)
    y_idx, x_idx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)

    # Multi-scale crushed bituminous aggregate stone grit (fine & medium highway gravel)
    _, edge_stone, id_stone = tileable_worley(96, 96, SIZE, rng, jitter=0.92)
    grit_fine = tileable_fbm(SIZE, [(128, 128, 0.35), (256, 256, 0.35), (512, 512, 0.30)], rng)
    micro_sand = tileable_value_noise(1024, 1024, SIZE, rng)
    patch_wear = tileable_fbm(SIZE, [(4, 4, 0.45), (8, 8, 0.35), (16, 16, 0.20)], rng)
    crack_field = tileable_fbm(SIZE, [(8, 8, 0.55), (16, 16, 0.30), (32, 32, 0.15)], rng)

    # Longitudinal twin highway wheel-track wear lanes running horizontally along X (road length),
    # centered symmetrically around v = 0.0 (local Z = 0.0 centerline of 2.0m road_deck!)
    u = x_idx / SIZE
    v = y_idx / SIZE
    dist_center_v = np.abs(((v + 0.5) % 1.0) - 0.5)  # 0.0 at road centerline (v=0/1), 0.5 at curbs
    track1 = np.exp(-((dist_center_v - 0.23) / 0.11) ** 2)
    tire_tracks = np.clip(track1, 0.0, 1.0) * (0.72 + 0.28 * patch_wear)

    # Sparse sealed tar hairline cracks
    tar_crack = (1.0 - smoothstep(0.005, 0.020, np.abs(crack_field - 0.5))) * smoothstep(0.54, 0.76, patch_wear)

    # Fine exposed lighter mineral flecks embedded in dark weathered bitumen binder
    stone_fleck = (id_stone > 0.76).astype(np.float32) * smoothstep(0.04, 0.20, edge_stone)
    pale_quartz = smoothstep(0.86, 0.96, micro_sand)

    # Subtle weathered center dashed highway lane marking running horizontally along X at Z=0
    dash_u = (u * 2.0) % 1.0
    stripe_geo = (1.0 - smoothstep(0.014, 0.020, dist_center_v)) * smoothstep(0.14, 0.17, dash_u) * (1.0 - smoothstep(0.64, 0.67, dash_u))
    # Aggregate peaks poke through aged road paint naturally
    paint_wear = stripe_geo * smoothstep(0.28, 0.72, grit_fine * 0.65 + patch_wear * 0.35) * 0.62

    base_asphalt = np.array([48.0, 51.0, 56.0], dtype=np.float32) / 255.0
    stone_col = np.array([96.0, 99.0, 104.0], dtype=np.float32) / 255.0
    tar_col = np.array([22.0, 24.0, 27.0], dtype=np.float32) / 255.0
    paint_col = np.array([186.0, 174.0, 128.0], dtype=np.float32) / 255.0  # Faded aged highway yellow-ivory

    lum = 0.78 + patch_wear * 0.28 + (grit_fine - 0.5) * 0.24 + (micro_sand - 0.5) * 0.14
    lum *= (1.0 - tire_tracks * 0.20)
    albedo = base_asphalt[None, None, :] * lum[..., None]
    albedo = albedo * (1.0 - stone_fleck[..., None] * 0.42) + stone_col[None, None, :] * (stone_fleck[..., None] * 0.42)
    albedo += (pale_quartz * 0.08)[..., None]
    albedo = albedo * (1.0 - tar_crack[..., None] * 0.72) + tar_col[None, None, :] * (tar_crack[..., None] * 0.72)
    albedo = albedo * (1.0 - paint_wear[..., None]) + paint_col[None, None, :] * paint_wear[..., None]
    albedo = np.clip(albedo, 0.0, 1.0)

    height = np.clip(
        0.52
        + (grit_fine - 0.5) * 0.26
        + (micro_sand - 0.5) * 0.16
        + stone_fleck * 0.18
        + (patch_wear - 0.5) * 0.08
        - tire_tracks * 0.05
        - tar_crack * 0.34,
        0.0,
        1.0,
    )
    # Matte aggregate asphalt (~0.84..0.94), smoother rubber-polished wheel tracks (~0.66), glossy tar seams (~0.36)
    rough = np.clip(
        0.87 + (0.5 - grit_fine) * 0.10 + (0.5 - micro_sand) * 0.08 - tire_tracks * 0.18 - tar_crack * 0.44 + paint_wear * 0.05,
        0.34,
        0.98,
    )
    save_pbr_set(out_dir, "asphalt", albedo, height, rough, normal_strength=6.8, ao_extra=tar_crack * 0.45, ao_strength=1.8, ao_floor=0.28)


# ---------------------------------------------------------------------------
# 12. ROOF_SHINGLE — 2K Weathered Charcoal-Slate Overlapping Architectural Shingles
# ---------------------------------------------------------------------------

def generate_roof_shingle(out_dir: Path) -> None:
    rng = np.random.default_rng(1212)
    y_idx, x_idx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)

    granule_fine = tileable_fbm(SIZE, [(128, 128, 0.38), (256, 256, 0.34), (512, 512, 0.28)], rng)
    granule_micro = tileable_value_noise(1024, 1024, SIZE, rng)
    weather_streak = tileable_fbm(SIZE, [(16, 4, 0.55), (32, 8, 0.45)], rng)
    moss_mottle = tileable_fbm(SIZE, [(8, 8, 0.55), (16, 16, 0.45)], rng)

    # 16 overlapping architectural roof shingle courses (128px each) x 8 staggered tabs (256px wide)
    courses = 16
    tabs_per_row = 8
    course_h = SIZE // courses      # 128 px
    tab_w = SIZE // tabs_per_row    # 256 px

    course_idx = (y_idx // course_h).astype(np.int32) % courses
    y_in = y_idx - course_idx * course_h

    # Architectural half-tab stagger + slight irregular offset per course
    course_offsets = np.array([0, 128, 64, 192, 32, 160, 96, 224] * 2, dtype=np.float32)
    wx = (x_idx + course_offsets[course_idx]) % SIZE
    tab_idx = (wx // tab_w).astype(np.int32) % tabs_per_row
    x_in = wx - tab_idx * tab_w

    # Per-shingle weathered charcoal-slate tonal & subtle mineral tint variation
    t_val = rng.uniform(0.80, 1.18, size=(courses, tabs_per_row)).astype(np.float32)
    t_warm = rng.uniform(-0.012, 0.012, size=(courses, tabs_per_row)).astype(np.float32)
    t_thick = rng.uniform(-0.04, 0.05, size=(courses, tabs_per_row)).astype(np.float32)

    tv = t_val[course_idx, tab_idx]
    tw = t_warm[course_idx, tab_idx]
    tt = t_thick[course_idx, tab_idx]

    # Crisp overlapping horizontal course lip shadow (bottom of each course casts deep shadow onto course below)
    # y_in = 0 is top of exposed course (tucked right under the upper course's overhanging butt edge!)
    top_under_lip = 1.0 - smoothstep(0.0, 22.0, y_in)
    bottom_butt_bevel = smoothstep(course_h - 9.0, course_h - 1.0, y_in)
    # Vertical cutout slot between adjacent shingle tabs (8px architectural notch)
    dx_slot = np.minimum(x_in, tab_w - x_in)
    tab_slot = (1.0 - smoothstep(2.5, 9.5, dx_slot)) * smoothstep(8.0, 26.0, y_in)

    # Architectural laminated double-thickness tab step on alternating tabs
    lam_tab = ((tab_idx + course_idx) & 1).astype(np.float32) * smoothstep(14.0, 24.0, y_in)

    # Slate charcoal base (#363B42) with crisp granule texture & rain weathering
    base = np.array([54.0, 59.0, 66.0], dtype=np.float32) / 255.0
    gran = 0.80 + granule_fine * 0.28 + (granule_micro - 0.5) * 0.16
    shadow_line = (1.0 - top_under_lip * 0.62) * (1.0 - tab_slot * 0.58)
    rain_fade = 1.0 - weather_streak * 0.14

    r = (base[0] + tw) * tv * gran * shadow_line * rain_fade * (1.0 + lam_tab * 0.06)
    g = (base[1] + tw * 0.5) * tv * gran * shadow_line * rain_fade * (1.0 + lam_tab * 0.06)
    b = (base[2] - tw * 0.5) * tv * gran * shadow_line * rain_fade * (1.0 + lam_tab * 0.06)
    albedo = np.stack([r, g, b], axis=-1)

    # Faint subtle muted lichen/mineral dust under shingle eaves
    dust_speck = smoothstep(0.76, 0.94, moss_mottle * 0.6 + weather_streak * 0.4) * top_under_lip * 0.16
    albedo = albedo * (1.0 - dust_speck[..., None]) + np.array([0.24, 0.26, 0.25], dtype=np.float32) * dust_speck[..., None]
    albedo = np.clip(albedo, 0.0, 1.0)

    # Sawtooth overlapping shingle height profile: ramps upward from top tuck (y_in=0) to thick butt edge (y_in=course_h)
    ramp = (y_in / float(course_h)) * 0.42
    height = np.clip(
        0.34
        + ramp
        + lam_tab * 0.14
        + tt
        + (granule_fine - 0.5) * 0.12
        + (granule_micro - 0.5) * 0.10
        - tab_slot * 0.38
        - bottom_butt_bevel * 0.16,
        0.0,
        1.0,
    )
    rough = np.clip(
        0.84 + (0.5 - granule_fine) * 0.10 + (0.5 - granule_micro) * 0.08 + top_under_lip * 0.10 + tab_slot * 0.10,
        0.68,
        0.99,
    )
    save_pbr_set(out_dir, "roof_shingle", albedo, height, rough, normal_strength=7.4, ao_extra=top_under_lip * 0.52 + tab_slot * 0.48, ao_strength=1.9, ao_floor=0.20)


# ---------------------------------------------------------------------------
# 13. ROOF_MEMBRANE — 2K Weathered Commercial Gravel Ballast / EPDM Flat Roof
# ---------------------------------------------------------------------------

def generate_roof_membrane(out_dir: Path) -> None:
    rng = np.random.default_rng(1313)
    y_idx, x_idx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)

    _, edge_grav, id_grav = tileable_worley(84, 84, SIZE, rng, jitter=0.92)
    gravel_fine = tileable_fbm(SIZE, [(64, 64, 0.35), (128, 128, 0.35), (256, 256, 0.30)], rng)
    grit_micro = tileable_value_noise(1024, 1024, SIZE, rng)
    puddle_stain = tileable_fbm(SIZE, [(4, 4, 0.48), (8, 8, 0.32), (16, 16, 0.20)], rng)

    # Commercial rolled EPDM / bitumen membrane heat-welded seam bands (every 512px)
    band_w = 512
    x_loc = x_idx % band_w
    dx_seam = np.minimum(x_loc, band_w - 1.0 - x_loc)
    epdm_seam = 1.0 - smoothstep(2.0, 12.0, dx_seam)
    seam_lip = np.exp(-((dx_seam - 14.0) ** 2) * 0.04) * 0.16

    # Crushed ballast gravel pebbles scattered across the dark commercial roof membrane
    pebble = (id_grav > 0.54).astype(np.float32) * smoothstep(0.04, 0.20, edge_grav)
    pebble_tone = np.where(id_grav > 0.82, 0.42, np.where(id_grav > 0.68, 0.30, 0.22)).astype(np.float32)

    # Weathered dried rainwater dust rings on flat commercial roof
    ring_band = np.exp(-((puddle_stain - 0.58) / 0.06) ** 2) * 0.10
    damp_patch = smoothstep(0.62, 0.86, puddle_stain) * 0.16

    base_epdm = np.array([69.0, 74.0, 82.0], dtype=np.float32) / 255.0  # #454A52
    lum = (0.82 + gravel_fine * 0.24 + (grit_micro - 0.5) * 0.14) * (1.0 - damp_patch) * (1.0 - epdm_seam * 0.32)
    albedo = base_epdm[None, None, :] * lum[..., None]
    pebble_rgb = np.stack([pebble_tone + 0.008, pebble_tone + 0.006, pebble_tone + 0.012], axis=-1) * (0.84 + gravel_fine[..., None] * 0.28)
    albedo = albedo * (1.0 - pebble[..., None] * 0.65) + pebble_rgb * (pebble[..., None] * 0.65)
    albedo += ring_band[..., None] * np.array([0.48, 0.47, 0.44], dtype=np.float32)[None, None, :]
    albedo = np.clip(albedo, 0.0, 1.0)

    height = np.clip(
        0.48
        + (gravel_fine - 0.5) * 0.20
        + (grit_micro - 0.5) * 0.12
        + pebble * 0.24
        + seam_lip * 0.10
        - epdm_seam * 0.22,
        0.0,
        1.0,
    )
    # Completely matte commercial gravel/EPDM roof (0.82..0.97) — ZERO swimming-pool reflection!
    rough = np.clip(
        0.90 + (0.5 - gravel_fine) * 0.08 + pebble * 0.06 - damp_patch * 0.12 + epdm_seam * 0.05,
        0.74,
        0.99,
    )
    save_pbr_set(out_dir, "roof_membrane", albedo, height, rough, normal_strength=6.4, ao_extra=epdm_seam * 0.30, ao_strength=1.8, ao_floor=0.28)


def main() -> None:
    t0 = time.perf_counter()
    project_root = Path(__file__).resolve().parent.parent
    out_dir = project_root / "assets" / "textures" / "pbr"
    out_dir.mkdir(parents=True, exist_ok=True)

    generators = {
        "wood": generate_wood,
        "brick": generate_brick,
        "concrete": generate_concrete,
        "steel": generate_steel,
        "glass": generate_glass,
        "baseplate": generate_baseplate,
        "concrete_interior": generate_concrete_interior,
        "wood_interior": generate_wood_interior,
        "brick_interior": generate_brick_interior,
        "rebar": generate_rebar,
        "asphalt": generate_asphalt,
        "roof_shingle": generate_roof_shingle,
        "roof_membrane": generate_roof_membrane,
    }

    selected = list(generators.keys())
    if "--only" in sys.argv:
        idx = sys.argv.index("--only")
        selected = [a for a in sys.argv[idx + 1 :] if a in generators]
        if not selected:
            raise ValueError(f"No valid material names after --only. Valid: {list(generators.keys())}")

    print(f"Generating 2K ({SIZE}x{SIZE}) seamless PBR texture sets ({len(selected)} sets) into {out_dir}...")
    for name in selected:
        generators[name](out_dir)

    kinds = ("albedo", "normal", "roughness", "ao")
    expected = [f"{f}_{k}.png" for f in generators.keys() for k in kinds]
    missing = [fn for fn in expected if not (out_dir / fn).exists() or (out_dir / fn).stat().st_size == 0]
    if missing:
        raise RuntimeError(f"Missing or empty 2K PBR textures: {missing}")

    dt = time.perf_counter() - t0
    total_mb = sum((out_dir / fn).stat().st_size for fn in expected) / (1024.0 * 1024.0)
    print(f"OK: Verified all {len(expected)} seamless {SIZE}x{SIZE} PNGs ({total_mb:.1f} MB) in {dt:.2f}s.")


if __name__ == "__main__":
    main()

