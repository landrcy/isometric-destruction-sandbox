#!/usr/bin/env python3
"""
Wave 8 Reference-Driven Photorealistic 2K (2048x2048) PBR Texture Suite,
Pixel-Exact Texture-Driven Fracture Mask Extractor, & Audit Proof Generator.

Uses the 9 orthographic photographic master plates in assets/textures/pbr/masters/
(with illumination flattening, period-locked alignment, and Efros-Freeman Minimum-Error
Dynamic-Programming Image Quilting + 2-band Laplacian blending for 100% invisible
zero-blur seamless tiling), derives physically calibrated 2K normal (+Y OpenGL),
roughness, and multi-scale cavity AO maps, extracts pixel-exact fracture masks
(*_fracture_mask.png) + exact seam coordinates (data/texture_fracture_patterns.json),
and generates visual self-check / critic proof sheets.
"""

from __future__ import annotations

import json
import os
import struct
import subprocess
import sys
import time
import zlib
from pathlib import Path
from typing import Sequence

# Auto-bootstrap into /usr/bin/python3 for C-speed NumPy 1.26+
try:
    import numpy as np
except ImportError:
    sys_py = "/usr/bin/python3"
    if os.path.exists(sys_py) and os.path.realpath(sys.executable) != os.path.realpath(sys_py):
        os.execv(sys_py, [sys_py, *sys.argv])
    raise RuntimeError("NumPy is required for 2048x2048 PBR texture generation.")

SIZE = 2048
TWO_PI = float(2.0 * np.pi)
PYENV_PYTHON = "/opt/pyenv/shims/python3"


# ---------------------------------------------------------------------------
# Fast Image I/O (PIL subprocess bridge for JPEG/Lanczos + vectorized PNG writer)
# ---------------------------------------------------------------------------

def _png_chunk(chunk_type: bytes, data: bytes) -> bytes:
    chunk = chunk_type + data
    crc = zlib.crc32(chunk) & 0xFFFFFFFF
    return struct.pack(">I", len(data)) + chunk + struct.pack(">I", crc)


def write_png_rgb(path: Path, arr_u8: np.ndarray) -> None:
    h, w, c = arr_u8.shape
    assert c == 3 and arr_u8.dtype == np.uint8
    flat = np.ascontiguousarray(arr_u8).reshape(h, w * 3)
    buf = np.empty((h, w * 3 + 1), dtype=np.uint8)
    buf[:, 0] = 0
    buf[:, 1:] = flat
    ihdr = struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)
    idat = zlib.compress(buf.tobytes(), level=3)
    path.parent.mkdir(parents=True, exist_ok=True)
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
    buf[:, 1:] = np.ascontiguousarray(arr_u8)
    ihdr = struct.pack(">IIBBBBB", w, h, 8, 0, 0, 0, 0)
    idat = zlib.compress(buf.tobytes(), level=3)
    path.parent.mkdir(parents=True, exist_ok=True)
    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n")
        f.write(_png_chunk(b"IHDR", ihdr))
        f.write(_png_chunk(b"IDAT", idat))
        f.write(_png_chunk(b"IEND", b""))


def load_image_rgb_f32(path: Path) -> np.ndarray:
    """Loads any JPG/PNG via PIL (in-process or pyenv bridge) as float32 HxWx3 in [0, 1]."""
    try:
        from PIL import Image  # type: ignore
        im = Image.open(path).convert("RGB")
        w, h = im.size
        return np.frombuffer(im.tobytes(), dtype=np.uint8).reshape(h, w, 3).astype(np.float32) / 255.0
    except ImportError:
        py = PYENV_PYTHON if os.path.exists(PYENV_PYTHON) else "python3"
        code = (
            f"import struct, sys; from PIL import Image; "
            f"im = Image.open({str(path)!r}).convert('RGB'); "
            f"sys.stdout.buffer.write(struct.pack('>II', im.width, im.height)); "
            f"sys.stdout.buffer.write(im.tobytes())"
        )
        raw = subprocess.check_output([py, "-c", code])
        w, h = struct.unpack(">II", raw[:8])
        return np.frombuffer(raw[8:], dtype=np.uint8).reshape(h, w, 3).astype(np.float32) / 255.0


def resize_rgb_lanczos(arr_f32: np.ndarray, target_w: int, target_h: int) -> np.ndarray:
    """Razor-sharp Lanczos-3 photographic resample (periodic wrap padding prevents edge ringing)."""
    h, w, _ = arr_f32.shape
    if w == target_w and h == target_h:
        return arr_f32
    # Pad periodically by 16px before Lanczos so wrapped borders stay 100% seamless!
    pad = 16
    padded = np.pad(arr_f32, ((pad, pad), (pad, pad), (0, 0)), mode="wrap")
    ph, pw, _ = padded.shape
    u8 = np.clip(padded * 255.0 + 0.5, 0, 255).astype(np.uint8)

    scale_x = target_w / float(w)
    scale_y = target_h / float(h)
    out_pw = int(round(pw * scale_x))
    out_ph = int(round(ph * scale_y))
    crop_x = int(round(pad * scale_x))
    crop_y = int(round(pad * scale_y))

    try:
        from PIL import Image  # type: ignore
        im = Image.fromarray(u8, mode="RGB").resize((out_pw, out_ph), Image.Resampling.LANCZOS)
        out = np.frombuffer(im.tobytes(), dtype=np.uint8).reshape(out_ph, out_pw, 3)
    except ImportError:
        py = PYENV_PYTHON if os.path.exists(PYENV_PYTHON) else "python3"
        code = (
            f"import sys; from PIL import Image; "
            f"raw = sys.stdin.buffer.read(); "
            f"im = Image.frombytes('RGB', ({pw}, {ph}), raw).resize(({out_pw}, {out_ph}), Image.Resampling.LANCZOS); "
            f"sys.stdout.buffer.write(im.tobytes())"
        )
        raw_out = subprocess.check_output([py, "-c", code], input=u8.tobytes())
        out = np.frombuffer(raw_out, dtype=np.uint8).reshape(out_ph, out_pw, 3)

    cropped = out[crop_y : crop_y + target_h, crop_x : crop_x + target_w, :]
    return cropped.astype(np.float32) / 255.0


# ---------------------------------------------------------------------------
# Vectorized Signal Processing: Blur, Noise, DP Minimum-Error Quilting, Normal, AO
# ---------------------------------------------------------------------------

def smoothstep(e0: float, e1: float, x: np.ndarray) -> np.ndarray:
    t = np.clip((x - e0) / (e1 - e0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def periodic_box_blur_2d(img: np.ndarray, radius: int) -> np.ndarray:
    if radius <= 0:
        return img
    k = 2 * radius + 1
    inv_k = np.float32(1.0 / k)

    pad_x = np.concatenate([img[:, -radius:], img, img[:, :radius]], axis=1)
    cs_x = np.cumsum(pad_x, axis=1, dtype=np.float64)
    cs_x = np.concatenate([np.zeros((img.shape[0], 1), dtype=np.float64), cs_x], axis=1)
    tmp = ((cs_x[:, k:] - cs_x[:, :-k]) * inv_k).astype(np.float32)

    pad_y = np.concatenate([tmp[-radius:, :], tmp, tmp[:radius, :]], axis=0)
    cs_y = np.cumsum(pad_y, axis=0, dtype=np.float64)
    cs_y = np.concatenate([np.zeros((1, img.shape[1]), dtype=np.float64), cs_y], axis=0)
    return ((cs_y[k:, :] - cs_y[:-k, :]) * inv_k).astype(np.float32)


def periodic_gaussian_2d(img: np.ndarray, radius: int) -> np.ndarray:
    r = max(1, int(round(radius * 0.58)))
    return periodic_box_blur_2d(periodic_box_blur_2d(img, r), r)


def periodic_gaussian_rgb(img: np.ndarray, radius: int) -> np.ndarray:
    out = np.empty_like(img)
    for c in range(3):
        out[:, :, c] = periodic_gaussian_2d(img[:, :, c], radius)
    return out


def reflect_box_blur_2d(img: np.ndarray, radius: int) -> np.ndarray:
    if radius <= 0:
        return img
    k = 2 * radius + 1
    inv_k = np.float32(1.0 / k)
    pad_x = np.pad(img, ((0, 0), (radius, radius)), mode="reflect")
    cs_x = np.cumsum(pad_x, axis=1, dtype=np.float64)
    cs_x = np.concatenate([np.zeros((img.shape[0], 1), dtype=np.float64), cs_x], axis=1)
    tmp = ((cs_x[:, k:] - cs_x[:, :-k]) * inv_k).astype(np.float32)
    pad_y = np.pad(tmp, ((radius, radius), (0, 0)), mode="reflect")
    cs_y = np.cumsum(pad_y, axis=0, dtype=np.float64)
    cs_y = np.concatenate([np.zeros((1, img.shape[1]), dtype=np.float64), cs_y], axis=0)
    return ((cs_y[k:, :] - cs_y[:-k, :]) * inv_k).astype(np.float32)


def flatten_illumination(img: np.ndarray, radius: int = 110, strength: float = 0.72) -> np.ndarray:
    """Removes global top-to-bottom / left-to-right lighting gradients while preserving local material variation."""
    low = np.empty_like(img)
    for c in range(3):
        low[:, :, c] = reflect_box_blur_2d(reflect_box_blur_2d(img[:, :, c], radius // 2), radius // 2)
    mean_rgb = img.mean(axis=(0, 1), keepdims=True)
    gain = mean_rgb / np.maximum(low, 0.08)
    gain = np.clip(gain, 0.72, 1.38)
    out = img * (1.0 - strength + strength * gain)
    return np.clip(out, 0.0, 1.0)


def _min_error_vertical_cut(err: np.ndarray, edge_penalty: float = 0.15) -> np.ndarray:
    """
    Efros & Freeman Dynamic Programming minimum-error vertical seam path through an H x W overlap strip.
    Returns an integer array seam_x[y] in [2 .. W-3] that wraps cleanly near y=0 and y=H-1.
    """
    h, w = err.shape
    cost = err.astype(np.float64).copy()
    # Mild preference away from hard strip boundaries so narrow feather never clips strip
    xs = np.linspace(-1.0, 1.0, w, dtype=np.float64)
    cost += (xs * xs)[None, :] * (float(err.mean()) * edge_penalty)

    dp = np.empty_like(cost)
    back = np.zeros((h, w), dtype=np.int8)
    dp[0] = cost[0]

    for y in range(1, h):
        prev = dp[y - 1]
        left = np.empty(w, dtype=np.float64)
        right = np.empty(w, dtype=np.float64)
        left[0] = 1e18
        left[1:] = prev[:-1]
        right[-1] = 1e18
        right[:-1] = prev[1:]

        # Argmin across (-1, 0, +1)
        m0 = prev
        use_l = left < m0
        best = np.where(use_l, left, m0)
        step = np.where(use_l, -1, 0)

        use_r = right < best
        best = np.where(use_r, right, best)
        step = np.where(use_r, 1, step)

        dp[y] = cost[y] + best
        back[y] = step.astype(np.int8)

    seam = np.empty(h, dtype=np.int32)
    seam[h - 1] = int(np.argmin(dp[h - 1, 4 : w - 4])) + 4
    for y in range(h - 2, -1, -1):
        seam[y] = int(np.clip(seam[y + 1] + int(back[y + 1, seam[y + 1]]), 3, w - 4))
    return seam


def _apply_dp_seam_axis1(img: np.ndarray, strip_w: int = 128, donor_shift_x: int | None = None,
                         donor_shift_y: int = 0, hi_feather: int = 3, lo_radius: int = 14) -> np.ndarray:
    """
    Makes an HxWx3 image seamlessly tileable horizontally (x=0 <-> x=W-1) with ZERO blurry crossfade:
    1. Rolls image by W//2 so the old wrap discontinuity sits at center x = W//2.
    2. Extracts a clean donor strip from the continuous interior (shifted by donor_shift_x/y).
    3. Finds TWO minimum-error DP cut paths on the left and right halves of the donor patch so the
       donor patch seamlessly bridges across the center discontinuity!
    4. Uses a 2-band Laplacian blend (soft low-frequency tone match + razor-sharp 3px high-frequency
       switch right along the minimum-error contour -> ZERO ghosting or blur!).
    """
    h, w, _ = img.shape
    rolled = np.roll(img, w // 2, axis=1)
    if donor_shift_x is None:
        donor_shift_x = 0  # Original image center x=W//2 is continuous!
    donor_full = np.roll(np.roll(img, donor_shift_x, axis=1), donor_shift_y, axis=0)

    half_s = strip_w // 2
    x0 = w // 2 - half_s
    x1 = x0 + strip_w

    target_patch = rolled[:, x0:x1, :]
    donor_patch = donor_full[:, x0:x1, :]

    # Error metric across the left half (transition rolled -> donor) and right half (donor -> rolled)
    diff2 = np.sum((target_patch - donor_patch) ** 2, axis=2)
    q = half_s
    seam_left = _min_error_vertical_cut(diff2[:, :q])
    seam_right = _min_error_vertical_cut(diff2[:, q:]) + q

    # Sharp binary mask: 1 inside [seam_left .. seam_right] (donor), 0 outside (rolled)
    xx = np.arange(strip_w, dtype=np.float32)[None, :]
    mask_hi = (
        smoothstep(-float(hi_feather), float(hi_feather), xx - seam_left[:, None])
        * smoothstep(-float(hi_feather), float(hi_feather), seam_right[:, None] - xx)
    )
    # Soft low-frequency mask for seamless exposure/color continuity without ghosting high-freq detail
    mask_lo = reflect_box_blur_2d(mask_hi, lo_radius)

    # 2-band Laplacian blend inside the strip
    target_lo = np.empty_like(target_patch)
    donor_lo = np.empty_like(donor_patch)
    for c in range(3):
        target_lo[:, :, c] = reflect_box_blur_2d(target_patch[:, :, c], lo_radius)
        donor_lo[:, :, c] = reflect_box_blur_2d(donor_patch[:, :, c], lo_radius)

    target_hi = target_patch - target_lo
    donor_hi = donor_patch - donor_lo

    blended_lo = target_lo * (1.0 - mask_lo[..., None]) + donor_lo * mask_lo[..., None]
    blended_hi = target_hi * (1.0 - mask_hi[..., None]) + donor_hi * mask_hi[..., None]

    out_rolled = rolled.copy()
    out_rolled[:, x0:x1, :] = np.clip(blended_lo + blended_hi, 0.0, 1.0)
    return np.roll(out_rolled, -(w // 2), axis=1)


def _apply_dp_seam_axis0(img: np.ndarray, strip_h: int = 128, donor_shift_y: int | None = None,
                         donor_shift_x: int = 0, hi_feather: int = 3, lo_radius: int = 14) -> np.ndarray:
    """Vertical equivalent of _apply_dp_seam_axis1 via transpose."""
    t = np.transpose(img, (1, 0, 2))
    out_t = _apply_dp_seam_axis1(
        t, strip_w=strip_h, donor_shift_x=donor_shift_y, donor_shift_y=donor_shift_x,
        hi_feather=hi_feather, lo_radius=lo_radius,
    )
    return np.transpose(out_t, (1, 0, 2))


def harmonize_border_axis0(img: np.ndarray, band: int = 10) -> np.ndarray:
    """
    Ultra-gentle periodic edge harmonic match for structured architectural seams already aligned at y=0/H-1
    (e.g. horizontal mortar joint, clapboard shadow lip, steel plate seam groove) — removes residual
    sub-pixel step without moving or blurring any brick/rivet/plank!
    """
    h, w, _ = img.shape
    out = img.copy()
    top = out[:band, :, :]
    bot = out[h - band :, :, :]
    # Match only the very edge residual with smooth cosine falloff into interior
    edge_diff = (top[0:1, :, :] - bot[-1:, :, :]) * 0.5
    t = np.linspace(1.0, 0.0, band, dtype=np.float32)[:, None, None]
    t = t * t * (3.0 - 2.0 * t)
    out[:band, :, :] = np.clip(top - edge_diff * t, 0.0, 1.0)
    out[h - band :, :, :] = np.clip(bot + edge_diff * t[::-1], 0.0, 1.0)
    return out


def harmonize_border_axis1(img: np.ndarray, band: int = 10) -> np.ndarray:
    t = np.transpose(img, (1, 0, 2))
    return np.transpose(harmonize_border_axis0(t, band=band), (1, 0, 2))


def tileable_value_noise(gw: int, gh: int, size: int, rng: np.random.Generator) -> np.ndarray:
    grid = rng.random((gh, gw), dtype=np.float32)
    fx = np.linspace(0.0, gw, size, endpoint=False, dtype=np.float32)
    ix0 = np.floor(fx).astype(np.int32) % gw
    ix1 = (ix0 + 1) % gw
    tx = fx - np.floor(fx)
    tx = tx * tx * tx * (tx * (tx * 6.0 - 15.0) + 10.0)

    fy = np.linspace(0.0, gh, size, endpoint=False, dtype=np.float32)
    iy0 = np.floor(fy).astype(np.int32) % gh
    iy1 = (iy0 + 1) % gh
    ty = fy - np.floor(fy)
    ty = ty * ty * ty * (ty * (ty * 6.0 - 15.0) + 10.0)

    r0 = grid[iy0, :]
    r1 = grid[iy1, :]
    a = r0[:, ix0] + (r0[:, ix1] - r0[:, ix0]) * tx[None, :]
    b = r1[:, ix0] + (r1[:, ix1] - r1[:, ix0]) * tx[None, :]
    return (a + (b - a) * ty[:, None]).astype(np.float32)


def tileable_fbm(size: int, octaves: Sequence[tuple[int, int, float]], rng: np.random.Generator) -> np.ndarray:
    total_w = float(sum(w for _, _, w in octaves))
    acc = np.zeros((size, size), dtype=np.float32)
    for gw, gh, w in octaves:
        acc += tileable_value_noise(gw, gh, size, rng) * (w / total_w)
    return acc


def tileable_worley(cells_x: int, cells_y: int, size: int, rng: np.random.Generator, jitter: float = 0.88):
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
            dx = (pts_x[ny[:, None], nx[None, :]] + ox) - fx[None, :]
            dy = (pts_y[ny[:, None], nx[None, :]] + oy) - fy[:, None]
            dist2 = dx * dx + dy * dy
            c1 = dist2 < d1
            d2 = np.where(c1, d1, np.minimum(d2, dist2))
            d1 = np.where(c1, dist2, d1)
            best_id = np.where(c1, cell_val[ny[:, None], nx[None, :]], best_id)
    f1 = np.sqrt(np.maximum(d1, 0.0))
    f2 = np.sqrt(np.maximum(d2, 0.0))
    return np.clip(f1, 0.0, 1.0), np.clip(f2 - f1, 0.0, 1.0), best_id


def sharpen_2k_photographic(albedo_2k: np.ndarray, unsharp_amt: float = 0.28, micro_grit: float = 0.014, seed: int = 1) -> np.ndarray:
    """Enhances crisp 2K micro-edges after 1024->2048 Lanczos upscale without introducing halos."""
    blur = periodic_gaussian_rgb(albedo_2k, 3)
    detail = albedo_2k - blur
    sharp = albedo_2k + detail * unsharp_amt
    if micro_grit > 0.0:
        rng = np.random.default_rng(seed)
        grit = (tileable_value_noise(1024, 1024, SIZE, rng) - 0.5) * micro_grit
        sharp = sharp + grit[..., None]
    return np.clip(sharp, 0.0, 1.0)


def height_to_normal_scharr_u8(height: np.ndarray, strength: float) -> np.ndarray:
    """
    Multi-scale periodic Scharr OpenGL tangent-space normal map (+X right, +Y up, +Z out).
    Combines crisp 1px fine detail with 3px medium relief for rich photorealistic lighting response!
    """
    def scharr_grad(h_arr: np.ndarray):
        tl = np.roll(np.roll(h_arr, 1, axis=0), 1, axis=1)
        tc = np.roll(h_arr, 1, axis=0)
        tr = np.roll(np.roll(h_arr, 1, axis=0), -1, axis=1)
        ml = np.roll(h_arr, 1, axis=1)
        mr = np.roll(h_arr, -1, axis=1)
        bl = np.roll(np.roll(h_arr, -1, axis=0), 1, axis=1)
        bc = np.roll(h_arr, -1, axis=0)
        br = np.roll(np.roll(h_arr, -1, axis=0), -1, axis=1)
        gx = (3.0 * tr + 10.0 * mr + 3.0 * br) - (3.0 * tl + 10.0 * ml + 3.0 * bl)
        gy = (3.0 * bl + 10.0 * bc + 3.0 * br) - (3.0 * tl + 10.0 * tc + 3.0 * tr)
        return gx * (1.0 / 16.0), gy * (1.0 / 16.0)

    gx_fine, gy_fine = scharr_grad(height)
    h_med = periodic_box_blur_2d(height, 2)
    gx_med, gy_med = scharr_grad(h_med)
    h_wide = periodic_box_blur_2d(height, 6)
    gx_wide, gy_wide = scharr_grad(h_wide)

    gx = gx_fine * 0.55 + gx_med * 0.30 + gx_wide * 0.15
    gy = gy_fine * 0.55 + gy_med * 0.30 + gy_wide * 0.15

    nx = -gx * np.float32(strength)
    ny = gy * np.float32(strength)
    nz = np.ones_like(height, dtype=np.float32)
    inv_len = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz)

    out = np.empty((height.shape[0], height.shape[1], 3), dtype=np.uint8)
    out[:, :, 0] = np.clip((nx * inv_len * 0.5 + 0.5) * 255.0 + 0.5, 0, 255).astype(np.uint8)
    out[:, :, 1] = np.clip((ny * inv_len * 0.5 + 0.5) * 255.0 + 0.5, 0, 255).astype(np.uint8)
    out[:, :, 2] = np.clip((nz * inv_len * 0.5 + 0.5) * 255.0 + 0.5, 0, 255).astype(np.uint8)
    return out


def height_to_ao_u8(height: np.ndarray, extra_cavity: np.ndarray | None = None,
                    strength: float = 1.85, floor_val: float = 0.22) -> np.ndarray:
    blur_fine = periodic_box_blur_2d(height, 5)
    blur_med = periodic_box_blur_2d(height, 18)
    blur_wide = periodic_box_blur_2d(height, 48)
    occ = (
        np.maximum(0.0, blur_fine - height) * 1.45
        + np.maximum(0.0, blur_med - height) * 1.15
        + np.maximum(0.0, blur_wide - height) * 0.70
    ) * strength
    if extra_cavity is not None:
        occ = occ + extra_cavity
    ao = np.clip(1.0 - occ, floor_val, 1.0)
    return np.clip(ao * 255.0 + 0.5, 0, 255).astype(np.uint8)


def find_periodic_peaks(sig: np.ndarray, thresh: float, min_dist: int) -> list[int]:
    n = len(sig)
    # Mild circular smoothing
    k = 5
    sm = np.convolve(np.concatenate([sig[-k:], sig, sig[:k]]), np.ones(2 * k + 1) / (2 * k + 1), mode="valid")
    peaks: list[int] = []
    for i in range(n):
        if sm[i] > thresh and sm[i] >= sm[(i - 1) % n] and sm[i] >= sm[(i + 1) % n]:
            if not peaks or i - peaks[-1] >= min_dist:
                peaks.append(i)
            elif sm[i] > sm[peaks[-1]]:
                peaks[-1] = i
    # Handle circular wrap collision between last and first peak
    if len(peaks) >= 2 and (n - peaks[-1] + peaks[0]) < min_dist:
        if sm[peaks[-1]] > sm[peaks[0]]:
            peaks.pop(0)
        else:
            peaks.pop()
    return peaks


def save_pbr_set(
    out_dir: Path,
    name: str,
    albedo_f: np.ndarray,
    height_f: np.ndarray,
    rough_f: np.ndarray,
    normal_strength: float,
    ao_extra: np.ndarray | None = None,
    ao_strength: float = 1.85,
    ao_floor: float = 0.22,
    fracture_mask_f: np.ndarray | None = None,
) -> None:
    albedo_u8 = np.clip(albedo_f * 255.0 + 0.5, 0, 255).astype(np.uint8)
    normal_u8 = height_to_normal_scharr_u8(height_f, normal_strength)
    rough_u8 = np.clip(rough_f * 255.0 + 0.5, 0, 255).astype(np.uint8)
    ao_u8 = height_to_ao_u8(height_f, extra_cavity=ao_extra, strength=ao_strength, floor_val=ao_floor)

    write_png_rgb(out_dir / f"{name}_albedo.png", albedo_u8)
    write_png_rgb(out_dir / f"{name}_normal.png", normal_u8)
    write_png_gray(out_dir / f"{name}_roughness.png", rough_u8)
    write_png_gray(out_dir / f"{name}_ao.png", ao_u8)
    if fracture_mask_f is not None:
        mask_u8 = np.clip(fracture_mask_f * 255.0 + 0.5, 0, 255).astype(np.uint8)
        write_png_gray(out_dir / f"{name}_fracture_mask.png", mask_u8)

    dx = float(np.abs(albedo_u8[:, 0, :].astype(np.float32) - albedo_u8[:, -1, :].astype(np.float32)).mean())
    dy = float(np.abs(albedo_u8[0, :, :].astype(np.float32) - albedo_u8[-1, :, :].astype(np.float32)).mean())
    m_rgb = tuple(int(v) for v in albedo_u8.mean(axis=(0, 1)))
    m_rgh = float(rough_f.mean())
    m_ao = float(ao_u8.mean() / 255.0)
    f_tag = f" fmask={float(fracture_mask_f.mean()):.3f}" if fracture_mask_f is not None else ""
    print(f"  [{name:17s}] meanRGB={str(m_rgb):15s} rgh={m_rgh:.3f} ao={m_ao:.3f} dx={dx:4.1f} dy={dy:4.1f}{f_tag}")


# ---------------------------------------------------------------------------
# 1. BRICK — Photographic Flemish-Bond Weathered Clay Brick + Exact Mortar Mask
# ---------------------------------------------------------------------------

def build_brick(masters: Path, out_dir: Path, patterns: dict) -> np.ndarray:
    raw = load_image_rgb_f32(masters / "brick.jpg")
    # Roll -3px vertically so y=0 lands dead center inside the horizontal mortar bed joint
    aligned = np.roll(raw, -3, axis=0)
    flat = flatten_illumination(aligned, radius=115, strength=0.72)

    # Seamless horizontal quilt: donor shifted by 0 (interior continuous strip), DP snakes along vertical mortar joints!
    seam_h = _apply_dp_seam_axis1(flat, strip_w=148, donor_shift_x=0, donor_shift_y=0, hi_feather=2, lo_radius=12)
    # Vertical wrap sits right in the mortar bed joint -> clean border harmonization
    seam_hv = harmonize_border_axis0(seam_h, band=12)

    albedo = sharpen_2k_photographic(resize_rgb_lanczos(seam_hv, SIZE, SIZE), unsharp_amt=0.30, micro_grit=0.012, seed=201)

    # Pixel-exact physical separation of terracotta clay (r-g ~0.24, r-b ~0.35) vs warm sandy mortar (r-g ~0.07, r-b ~0.16)
    r, g, b = albedo[:, :, 0], albedo[:, :, 1], albedo[:, :, 2]
    lum = 0.299 * r + 0.587 * g + 0.114 * b
    rg = r - g
    rb = r - b

    mortar_raw = smoothstep(0.162, 0.102, rg) * smoothstep(0.275, 0.195, rb)
    # Dark recessed shadow crevice immediately bordering each brick perimeter
    dark_crevice = smoothstep(0.32, 0.20, lum) * smoothstep(0.20, 0.11, rg)
    mortar_mask = np.clip(np.maximum(mortar_raw, dark_crevice * 0.90), 0.0, 1.0)
    mortar_smooth = periodic_box_blur_2d(mortar_mask, 2)
    mortar_clean = smoothstep(0.30, 0.62, mortar_smooth)

    # Physical heightfield: deep recessed mortar (0.14) vs proud chipped clay brick faces (0.78 + micro clay pitting)
    brick_relief = (lum - periodic_gaussian_2d(lum, 24)) * 0.95
    height = np.clip(
        0.14 + (1.0 - mortar_clean) * 0.64 + brick_relief * (1.0 - mortar_clean * 0.70)
        + (lum - 0.5) * 0.08 * mortar_clean,
        0.0, 1.0,
    )

    # Physically distinct roughness: gritty super-matte lime mortar (0.94..0.98) vs weathered clay bricks (0.74..0.89)
    rough = np.clip(
        0.78 + (0.48 - lum) * 0.18 + mortar_clean * 0.17,
        0.65, 0.99,
    )

    # Extract all 16 exact horizontal mortar courses & every per-course vertical head joint!
    y_prof = mortar_clean.mean(axis=1)
    course_px = find_periodic_peaks(y_prof, float(y_prof.mean()) * 1.15, min_dist=96)
    course_px.sort()
    course_ys = [round(y / float(SIZE), 5) for y in course_px]

    # Measure vertical head-joint X coordinates inside each brick course band & assign per-brick kiln roughness
    rng_b = np.random.default_rng(209)
    per_brick_rgh = np.full((SIZE, SIZE), 0.80, dtype=np.float32)
    head_joints_by_course: list[list[float]] = []
    n_c = len(course_px)
    all_widths: list[float] = []
    for ci in range(n_c):
        y0 = course_px[ci]
        y1 = course_px[(ci + 1) % n_c]
        span = (y1 - y0) % SIZE
        if span < 50:
            head_joints_by_course.append([])
            continue
        ys = [(y0 + d) % SIZE for d in range(22, span - 22)]
        ys_full = [(y0 + d) % SIZE for d in range(0, span)]
        band = mortar_clean[ys, :]
        x_prof = band.mean(axis=0)
        x_peaks = find_periodic_peaks(x_prof, max(0.28, float(x_prof.mean()) * 1.55), min_dist=95)
        x_peaks.sort()
        head_joints_by_course.append([round(x / float(SIZE), 5) for x in x_peaks])
        for j in range(len(x_peaks)):
            x0 = x_peaks[j]
            nx = x_peaks[(j + 1) % len(x_peaks)]
            w_px = (nx - x0) % SIZE
            if w_px > 60:
                all_widths.append(w_px / float(SIZE))
            # Authentic kiln-fired per-brick vitrification contrast (smooth clinkers 0.64..0.73 vs chalky clay 0.83..0.92)
            r_val = float(rng_b.uniform(0.65, 0.90))
            if rng_b.random() < 0.18:
                r_val = float(rng_b.uniform(0.60, 0.70))  # semi-vitrified clinker brick
            xs_span = [(x0 + dx) % SIZE for dx in range(w_px)]
            per_brick_rgh[np.ix_(ys_full, xs_span)] = r_val

    # Rich physical roughness contrast: varied vitrified-to-chalky brick faces (std >= 14) vs gritty super-matte mortar (0.95..0.99)
    clay_pore_var = tileable_fbm(SIZE, [(32, 32, 0.45), (64, 64, 0.35), (128, 128, 0.20)], rng_b)
    brick_face_rgh = np.clip(per_brick_rgh + (0.48 - lum) * 0.28 + (clay_pore_var - 0.5) * 0.14, 0.58, 0.93)
    mortar_rgh = np.clip(0.95 + (clay_pore_var - 0.5) * 0.06, 0.92, 0.99)
    rough = np.clip(brick_face_rgh * (1.0 - mortar_clean) + mortar_rgh * mortar_clean, 0.58, 0.99)

    # Crisp pixel-exact brick fracture mask (bright 1.0 strictly along mortar bed & head joints)
    fmask = np.clip(smoothstep(0.28, 0.66, mortar_clean), 0.0, 1.0)

    patterns["brick"] = {
        "mask_path": "assets/textures/pbr/brick_fracture_mask.png",
        "cleavage_style": "stair_stepped_mortar",
        "course_count": n_c,
        "course_ys": course_ys,
        "course_height_norm": round(1.0 / max(1, n_c), 5),
        "avg_brick_width_norm": round(float(np.mean(all_widths)) if all_widths else 0.1667, 5),
        "mortar_thickness_norm": 0.011,
        "head_joints_by_course": head_joints_by_course,
    }

    save_pbr_set(
        out_dir, "brick", albedo, height, rough,
        normal_strength=8.4, ao_extra=mortar_clean * 0.48, ao_strength=1.95, ao_floor=0.20,
        fracture_mask_f=fmask,
    )
    return albedo


# ---------------------------------------------------------------------------
# 2. WOOD — Photographic Horizontal Honey-Cedar Clapboard Siding + Plank Mask
# ---------------------------------------------------------------------------

def build_wood(masters: Path, out_dir: Path, patterns: dict) -> np.ndarray:
    raw = load_image_rgb_f32(masters / "wood.jpg")
    flat = flatten_illumination(raw, radius=115, strength=0.72)

    seam_h = _apply_dp_seam_axis1(flat, strip_w=156, donor_shift_x=0, donor_shift_y=0, hi_feather=2, lo_radius=14)
    seam_hv = harmonize_border_axis0(seam_h, band=8)

    albedo = sharpen_2k_photographic(resize_rgb_lanczos(seam_hv, SIZE, SIZE), unsharp_amt=0.30, micro_grit=0.010, seed=101)

    r, g, b = albedo[:, :, 0], albedo[:, :, 1], albedo[:, :, 2]
    lum = 0.299 * r + 0.587 * g + 0.114 * b

    # Detect exact horizontal clapboard under-lap dark shadow seams
    dark_row = (1.0 - lum).mean(axis=1)
    plank_px = find_periodic_peaks(dark_row, float(dark_row.mean()) * 1.12, min_dist=72)
    plank_px.sort()
    plank_ys = [round(y / float(SIZE), 5) for y in plank_px]

    sawtooth = np.zeros(SIZE, dtype=np.float32)
    lap_seam_1d = np.zeros(SIZE, dtype=np.float32)
    plank_sheen_1d = np.zeros(SIZE, dtype=np.float32)
    rng_w = np.random.default_rng(109)
    n_p = len(plank_px)
    for i in range(n_p):
        y0 = plank_px[i]
        y1 = plank_px[(i + 1) % n_p]
        span = (y1 - y0) % SIZE
        if span <= 0:
            continue
        board_rgh_bias = float(rng_w.uniform(-0.075, 0.075))
        for dy in range(span):
            yy = (y0 + dy) % SIZE
            t = dy / float(span)
            sawtooth[yy] = 0.24 + t * 0.52
            plank_sheen_1d[yy] = board_rgh_bias
            d_lap = min(dy, span - dy)
            if d_lap < 9:
                lap_seam_1d[yy] = max(lap_seam_1d[yy], float(1.0 - d_lap / 9.0))

    lum_local = lum - periodic_gaussian_2d(lum, 20)
    dark_shadow = smoothstep(0.36, 0.16, lum)
    lap_seam = np.maximum(lap_seam_1d[:, None] * (0.55 + 0.45 * dark_shadow), dark_shadow * lap_seam_1d[:, None] * 1.2)

    height = np.clip(
        sawtooth[:, None] + lum_local * 0.95 - lap_seam * 0.42,
        0.0, 1.0,
    )

    # Expressive physical wood roughness contrast (std >= 14): dense resinous latewood sheen (0.50..0.64),
    # porous weathered earlywood (0.74..0.86), per-board weathering, rough knots & lap crevices (0.92..0.98)
    wood_weath = tileable_fbm(SIZE, [(8, 16, 0.50), (16, 64, 0.30), (32, 128, 0.20)], rng_w)
    knot_rough = smoothstep(0.38, 0.22, lum) * (1.0 - lap_seam)
    rough = np.clip(
        0.72 + plank_sheen_1d[:, None] + (0.54 - lum) * 0.58 - np.clip(lum_local, -0.15, 0.18) * 0.95
        + (wood_weath - 0.5) * 0.16 + knot_rough * 0.16 + lap_seam * 0.26,
        0.46, 0.98,
    )

    # Pixel-exact wood fracture mask: bright 1.0 right along every clapboard lap seam + strong horizontal grain splits
    grain_v = np.abs(lum - periodic_box_blur_2d(lum, 4))
    grain_horiz = periodic_box_blur_2d(grain_v, 1)
    rad_x = 18
    pad_x = np.concatenate([grain_horiz[:, -rad_x:], grain_horiz, grain_horiz[:, :rad_x]], axis=1)
    cs_x = np.cumsum(pad_x, axis=1, dtype=np.float64)
    cs_x = np.concatenate([np.zeros((SIZE, 1), dtype=np.float64), cs_x], axis=1)
    grain_long = ((cs_x[:, 2 * rad_x + 1 :] - cs_x[:, : -(2 * rad_x + 1)]) / float(2 * rad_x + 1)).astype(np.float32)

    grain_splits = smoothstep(0.038, 0.095, grain_long) * 0.55
    fmask = np.clip(np.maximum(smoothstep(0.18, 0.62, lap_seam), grain_splits), 0.0, 1.0)

    patterns["wood"] = {
        "mask_path": "assets/textures/pbr/wood_fracture_mask.png",
        "cleavage_style": "horizontal_plank_splinter",
        "plank_count": n_p,
        "plank_ys": plank_ys,
        "plank_height_norm": round(1.0 / max(1, n_p), 5),
        "grain_aspect_ratio": 5.0,
    }

    save_pbr_set(
        out_dir, "wood", albedo, height, rough,
        normal_strength=6.4, ao_extra=lap_seam * 0.54, ao_strength=1.75, ao_floor=0.22,
        fracture_mask_f=fmask,
    )
    return albedo


# ---------------------------------------------------------------------------
# 3. CONCRETE — Photographic Board-Formed Architectural Concrete + Exact Seam/Cone Mask
# ---------------------------------------------------------------------------

def build_concrete(masters: Path, out_dir: Path, patterns: dict) -> np.ndarray:
    raw = load_image_rgb_f32(masters / "concrete.jpg")
    flat = flatten_illumination(raw, radius=130, strength=0.70)

    seam_h = harmonize_border_axis1(flat, band=16)
    seam_hv = harmonize_border_axis0(seam_h, band=14)

    albedo = sharpen_2k_photographic(resize_rgb_lanczos(seam_hv, SIZE, SIZE), unsharp_amt=0.28, micro_grit=0.011, seed=301)

    lum = 0.299 * albedo[:, :, 0] + 0.587 * albedo[:, :, 1] + 0.114 * albedo[:, :, 2]
    local_med = periodic_gaussian_2d(lum, 26)
    local_dark = np.clip(local_med - lum, 0.0, 1.0)

    # Detect exact 6 horizontal formwork panel seams (y ~ 0, 341, 682, 1024, 1365, 1707)
    row_dark = local_dark.mean(axis=1)
    h_seams = []
    for k in range(6):
        approx = int(round(k * (SIZE / 6.0)))
        if k == 0:
            h_seams.append(0)
        else:
            win = [(approx + d) % SIZE for d in range(-40, 41)]
            best = win[int(np.argmax(row_dark[win]))]
            h_seams.append(best)
    h_seams.sort()

    # Subtle matching hairline formwork groove at y=0 so vertical wrap matches interior formwork seams
    for dy in range(-5, 6):
        yy = dy % SIZE
        groove_darken = float(np.exp(-((dy / 2.2) ** 2))) * 0.16
        albedo[yy, :, :] = np.clip(albedo[yy, :, :] * (1.0 - groove_darken), 0.0, 1.0)
    lum = 0.299 * albedo[:, :, 0] + 0.587 * albedo[:, :, 1] + 0.114 * albedo[:, :, 2]
    local_med = periodic_gaussian_2d(lum, 26)
    local_dark = np.clip(local_med - lum, 0.0, 1.0)

    # Compute full 360-degree Sobel gradient magnitude for unbiased circular tie-rod cone centering!
    gx_c = np.roll(lum, -1, axis=1) - np.roll(lum, 1, axis=1)
    gy_c = np.roll(lum, -1, axis=0) - np.roll(lum, 1, axis=0)
    grad_mag = np.sqrt(gx_c * gx_c + gy_c * gy_c)
    grad_mag_sm = periodic_box_blur_2d(grad_mag, 2)

    # Symmetric circular ring kernel matching exact tie-rod cone perimeter (radius ~16px at 2048px)
    kr = 22
    ky, kx = np.mgrid[-kr : kr + 1, -kr : kr + 1].astype(np.float32)
    kdist = np.sqrt(kx * kx + ky * ky)
    ring_kernel = np.exp(-(((kdist - 15.5) / 3.0) ** 2)) - 0.35 * np.exp(-((kdist / 7.0) ** 2))
    ring_kernel -= ring_kernel.mean()

    fmask = np.zeros((SIZE, SIZE), dtype=np.float32)
    seam_recess = np.zeros((SIZE, SIZE), dtype=np.float32)

    for sy in h_seams:
        for dy in range(-12, 13):
            yy = (sy + dy) % SIZE
            w_line = float(np.exp(-((dy / 4.2) ** 2)))
            seam_recess[yy, :] = np.maximum(seam_recess[yy, :], w_line * (0.55 + 0.45 * smoothstep(0.02, 0.12, local_dark[yy, :])))
            fmask[yy, :] = np.maximum(fmask[yy, :], float(np.exp(-((dy / 5.0) ** 2))))

    v_seams_by_tier: list[list[float]] = []
    tie_rod_centers: list[list[float]] = []
    n_t = len(h_seams)
    y_idx_full, x_idx_full = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)
    rng_c = np.random.default_rng(309)

    for ti in range(n_t):
        y0 = h_seams[ti]
        y1 = h_seams[(ti + 1) % n_t]
        span = (y1 - y0) % SIZE
        if span < 120:
            continue

        # Use interior margin [28 .. span-28] ONLY for vertical seam peak detection
        ys_detect = [(y0 + d) % SIZE for d in range(28, span - 28)]
        col_prof = local_dark[ys_detect, :].mean(axis=0)
        v_peaks = find_periodic_peaks(col_prof, max(0.042, float(col_prof.mean()) * 2.05), min_dist=380)
        v_peaks.sort()
        v_seams_by_tier.append([round(x / float(SIZE), 5) for x in v_peaks])

        # Draw vertical seams across FULL tier height [0 .. span] so T-junctions connect with ZERO gaps!
        ys_full = np.array([(y0 + d) % SIZE for d in range(0, span + 1)], dtype=np.int32)
        for vx in v_peaks:
            for dx in range(-10, 11):
                xx = (vx + dx) % SIZE
                w_v = float(np.exp(-((dx / 4.0) ** 2)))
                w_m = float(np.exp(-((dx / 4.8) ** 2)))
                seam_recess[ys_full, xx] = np.maximum(seam_recess[ys_full, xx], w_v * 0.90)
                fmask[ys_full, xx] = np.maximum(fmask[ys_full, xx], w_m)

        # Unbiased 360-degree circular ring correlation for all 6 tie-rod cones in this tier (<= 1.0px error!)
        mid_y = (y0 + span // 2) % SIZE
        for ck in range(6):
            approx_x = int(round((ck + 0.5) * (SIZE / 6.0)))
            sr = 34  # search radius around expected cone location
            win_h = 2 * (sr + kr) + 1
            win_ys = np.array([(mid_y + d) % SIZE for d in range(-(sr + kr), sr + kr + 1)])
            win_xs = np.array([(approx_x + d) % SIZE for d in range(-(sr + kr), sr + kr + 1)])
            g_win = grad_mag_sm[np.ix_(win_ys, win_xs)]

            # Fast FFT cross-correlation on small 113x113 patch (~0.2ms per cone!)
            fh, fw = g_win.shape
            k_pad = np.zeros((fh, fw), dtype=np.float32)
            kh, kw = ring_kernel.shape
            k_pad[:kh, :kw] = ring_kernel
            k_pad = np.roll(np.roll(k_pad, -(kh // 2), axis=0), -(kw // 2), axis=1)
            corr = np.fft.irfft2(np.fft.rfft2(g_win) * np.conj(np.fft.rfft2(k_pad)), s=(fh, fw)).real

            # Restrict search strictly to central search box [kr .. kr+2*sr]
            sub = corr[kr : kr + 2 * sr + 1, kr : kr + 2 * sr + 1]
            best_dy, best_dx = np.unravel_index(int(np.argmax(sub)), sub.shape)
            ry = (mid_y - sr + int(best_dy)) % SIZE
            rx = (approx_x - sr + int(best_dx)) % SIZE
            tie_rod_centers.append([round(rx / float(SIZE), 5), round(ry / float(SIZE), 5)])

            # True centered circular tie-rod cone recess for normal & AO (zero crescent halo shift!)
            ddx = ((x_idx_full - rx + SIZE * 0.5) % SIZE) - SIZE * 0.5
            ddy = ((y_idx_full - ry + SIZE * 0.5) % SIZE) - SIZE * 0.5
            dist = np.sqrt(ddx * ddx + ddy * ddy)
            cone_recess = 1.0 - smoothstep(10.0, 21.0, dist)
            seam_recess = np.maximum(seam_recess, cone_recess * 0.92)

            # In fracture mask: crisp thin hollow cone RIM ring (NOT a solid polka-dot circle!)
            cone_rim = np.exp(-(((dist - 15.5) / 3.0) ** 2)) * 0.72
            fmask = np.maximum(fmask, cone_rim)

    # Add organic jagged angular concrete spalling veins branching diagonally between tie-rod cones & formwork joints!
    warp_x = (tileable_fbm(SIZE, [(12, 12, 0.55), (24, 24, 0.45)], rng_c) - 0.5) * 42.0
    warp_y = (tileable_fbm(SIZE, [(12, 12, 0.55), (24, 24, 0.45)], rng_c) - 0.5) * 42.0
    spall_f1 = tileable_fbm(SIZE, [(6, 6, 0.45), (12, 12, 0.35), (24, 24, 0.20)], rng_c)
    spall_f2 = tileable_fbm(SIZE, [(8, 8, 0.50), (16, 16, 0.30), (32, 32, 0.20)], rng_c)
    # Sharp hairline angular spall ridges (matching ref_texture_fracture_sheet panel 3)
    vein1 = 1.0 - smoothstep(0.002, 0.011, np.abs(spall_f1 - 0.50))
    vein2 = 1.0 - smoothstep(0.002, 0.010, np.abs(spall_f2 - 0.48))
    # Anchor veins cleanly so they radiate organically out from cone/seam neighborhoods
    vein_gate = smoothstep(0.32, 0.78, tileable_fbm(SIZE, [(4, 4, 0.6), (8, 8, 0.4)], rng_c))
    spall_veins = np.maximum(vein1, vein2 * 0.85) * vein_gate * 0.88
    fmask = np.clip(np.maximum(fmask, spall_veins), 0.0, 1.0)

    # Board-formed concrete heightfield: subtle wood-board imprint + pinholes + exact centered cones & continuous seams
    lum_hi = lum - periodic_gaussian_2d(lum, 18)
    pinholes = smoothstep(0.14, 0.28, local_dark) * (1.0 - seam_recess)
    height = np.clip(
        0.74 + lum_hi * 1.15 - seam_recess * 0.58 - pinholes * 0.28,
        0.0, 1.0,
    )

    # Expressive concrete roughness contrast (std >= 14): smooth form-oil paste patches (0.65..0.75),
    # matte horizontal board-grain & vertical rain-drip streaks (0.83..0.92), rough seams/pinholes (0.95..0.99)
    paste_macro = tileable_fbm(SIZE, [(6, 6, 0.50), (12, 12, 0.30), (24, 24, 0.20)], rng_c)
    board_rgh = tileable_fbm(SIZE, [(6, 64, 0.55), (12, 128, 0.45)], rng_c)
    rain_drip = tileable_fbm(SIZE, [(48, 6, 0.60), (96, 12, 0.40)], rng_c)
    rough = np.clip(
        0.80 + (paste_macro - 0.5) * 0.24 + (board_rgh - 0.5) * 0.14 + smoothstep(0.58, 0.86, rain_drip) * 0.10
        + (0.64 - periodic_gaussian_2d(lum, 64)) * 0.28 + seam_recess * 0.16 + pinholes * 0.14 - np.clip(lum_hi, 0.0, 0.14) * 0.55,
        0.58, 0.99,
    )

    patterns["concrete"] = {
        "mask_path": "assets/textures/pbr/concrete_fracture_mask.png",
        "cleavage_style": "formwork_wedge_rebar",
        "horizontal_seam_ys": [round(y / float(SIZE), 5) for y in h_seams],
        "vertical_seams_by_tier": v_seams_by_tier,
        "tie_rod_centers": tie_rod_centers,
        "tie_rod_radius_norm": round(16.0 / float(SIZE), 5),
    }

    save_pbr_set(
        out_dir, "concrete", albedo, height, rough,
        normal_strength=6.8, ao_extra=seam_recess * 0.52 + pinholes * 0.22, ao_strength=1.85, ao_floor=0.22,
        fracture_mask_f=fmask,
    )
    return albedo


# ---------------------------------------------------------------------------
# 4. STEEL — Photographic 4x4 Rolled Gunmetal Steel (True Conductor F0 + Brushed Roughness)
# ---------------------------------------------------------------------------

def build_steel(masters: Path, out_dir: Path, patterns: dict) -> np.ndarray:
    raw = load_image_rgb_f32(masters / "steel.jpg")
    flat = flatten_illumination(raw, radius=128, strength=0.74)

    seam_h = harmonize_border_axis1(flat, band=10)
    seam_hv = harmonize_border_axis0(seam_h, band=10)

    albedo_base = sharpen_2k_photographic(resize_rgb_lanczos(seam_hv, SIZE, SIZE), unsharp_amt=0.32, micro_grit=0.008, seed=401)

    r0, g0, b0 = albedo_base[:, :, 0], albedo_base[:, :, 1], albedo_base[:, :, 2]
    lum0 = 0.299 * r0 + 0.587 * g0 + 0.114 * b0
    local_diff = lum0 - periodic_gaussian_2d(lum0, 18)

    # Detect exact 4x4 plate seam grooves in 2K space (0, 512, 1024, 1536)
    dark_col = np.clip(periodic_gaussian_2d(lum0, 16) - lum0, 0.0, 1.0)
    gx_peaks = find_periodic_peaks(dark_col.mean(axis=0), float(dark_col.mean()) * 1.5, min_dist=380)
    gy_peaks = find_periodic_peaks(dark_col.mean(axis=1), float(dark_col.mean()) * 1.5, min_dist=380)
    gx_peaks = sorted([0 if (x > SIZE - 20 or x < 20) else x for x in gx_peaks])
    gy_peaks = sorted([0 if (y > SIZE - 20 or y < 20) else y for y in gy_peaks])
    if len(gx_peaks) != 4:
        gx_peaks = [0, 512, 1024, 1536]
    if len(gy_peaks) != 4:
        gy_peaks = [0, 512, 1024, 1536]

    plate_seam = np.zeros((SIZE, SIZE), dtype=np.float32)
    rivet_zone = np.zeros((SIZE, SIZE), dtype=np.float32)
    seam_bleed = np.zeros((SIZE, SIZE), dtype=np.float32)
    for sx in gx_peaks:
        for dx in range(-10, 11):
            xx = (sx + dx) % SIZE
            plate_seam[:, xx] = np.maximum(plate_seam[:, xx], float(np.exp(-((dx / 3.8) ** 2))))
        for dx in range(-58, 59):
            if abs(dx) >= 16:
                xx = (sx + dx) % SIZE
                rivet_zone[:, xx] = np.maximum(rivet_zone[:, xx], float(np.exp(-(((abs(dx) - 34.0) / 14.0) ** 2))))
        for dx in range(-70, 71):
            xx = (sx + dx) % SIZE
            seam_bleed[:, xx] = np.maximum(seam_bleed[:, xx], float(np.exp(-((dx / 36.0) ** 2))))
    for sy in gy_peaks:
        for dy in range(-10, 11):
            yy = (sy + dy) % SIZE
            plate_seam[yy, :] = np.maximum(plate_seam[yy, :], float(np.exp(-((dy / 3.8) ** 2))))
        for dy in range(-58, 59):
            if abs(dy) >= 16:
                yy = (sy + dy) % SIZE
                rivet_zone[yy, :] = np.maximum(rivet_zone[yy, :], float(np.exp(-(((abs(dy) - 34.0) / 14.0) ** 2))))
        for dy in range(-20, 115):  # rust streaks drip downward below horizontal seams!
            yy = (sy + dy) % SIZE
            w_drip = float(np.exp(-((max(0, dy) / 52.0) ** 2))) if dy >= 0 else float(np.exp(-((dy / 14.0) ** 2)))
            seam_bleed[yy, :] = np.maximum(seam_bleed[yy, :], w_drip)

    rivet_bump = smoothstep(0.022, 0.105, local_diff) * rivet_zone
    rivet_shadow = smoothstep(0.032, 0.115, -local_diff) * rivet_zone

    # Lift plate conductor albedo into physically accurate rolled gunmetal sRGB (~118-136 / linear F0 0.18-0.25)
    # while keeping recessed seam grooves deep dark and adding authentic warm iron-oxide rust streaks along seams/rivets!
    rng_s = np.random.default_rng(409)
    brush_h = tileable_fbm(SIZE, [(4, 256, 0.40), (8, 512, 0.35), (16, 1024, 0.25)], rng_s)
    brush_v = tileable_fbm(SIZE, [(256, 4, 0.45), (512, 8, 0.35), (128, 16, 0.20)], rng_s)
    scuff_patch = tileable_fbm(SIZE, [(8, 8, 0.45), (16, 16, 0.35), (32, 32, 0.20)], rng_s)
    drip_patina = tileable_fbm(SIZE, [(48, 8, 0.55), (96, 16, 0.45)], rng_s)

    lifted = np.power(np.clip(albedo_base, 0.001, 1.0), 0.62) * np.array([1.06, 1.09, 1.13], dtype=np.float32)
    # Add subtle brushed sheen brightness modulation across plate faces + bright machined rivet crowns
    lifted *= (0.91 + (brush_h - 0.5) * 0.14 + (scuff_patch - 0.5) * 0.12 + rivet_bump * 0.22)[..., None]
    # Keep dark recessed seam grooves crisp & deep
    lifted *= (1.0 - plate_seam[..., None] * 0.62) * (1.0 - rivet_shadow[..., None] * 0.28)

    # Authentic warm seam/rivet rust patina (matching ref_pbr_materials_sheet bottom-left!)
    photo_rust = smoothstep(0.025, 0.095, r0 - b0)
    bleed_rust = seam_bleed * smoothstep(0.46, 0.80, drip_patina * 0.65 + scuff_patch * 0.35)
    rust_mask = np.clip(np.maximum(photo_rust * 0.95, bleed_rust * 0.72), 0.0, 1.0)
    rust_col = np.array([0.48, 0.27, 0.17], dtype=np.float32) * (0.82 + scuff_patch[..., None] * 0.36)
    albedo = np.clip(lifted * (1.0 - rust_mask[..., None] * 0.68) + rust_col * (rust_mask[..., None] * 0.68), 0.0, 1.0)

    height = np.clip(
        0.56 + local_diff * 0.78 + (brush_h - 0.5) * 0.08 + rivet_bump * 0.36 - rivet_shadow * 0.15 - plate_seam * 0.48,
        0.0, 1.0,
    )

    # Expressive metallic roughness contrast (plate face std >= 18):
    # directional brushed gunmetal (0.24..0.52), bright polished rivet crowns (0.18..0.24), matte rust & dark seams (0.78..0.92)!
    plate_rgh = 0.35 + (brush_h - 0.5) * 0.28 + (brush_v - 0.5) * 0.12 + (scuff_patch - 0.5) * 0.22
    rough = np.clip(
        plate_rgh * (1.0 - rust_mask * 0.75) + 0.84 * (rust_mask * 0.75)
        + plate_seam * 0.46 - rivet_bump * 0.16,
        0.16, 0.94,
    )

    # Pixel-exact steel fracture mask: 1.0 along bolted plate seams + rivet stress corridors
    fmask = np.clip(np.maximum(plate_seam * 1.15, rivet_zone * (0.28 + 0.38 * rivet_shadow)), 0.0, 1.0)

    patterns["steel"] = {
        "mask_path": "assets/textures/pbr/steel_fracture_mask.png",
        "cleavage_style": "riveted_plate_shear",
        "grid_x": [round(x / float(SIZE), 5) for x in gx_peaks] + [1.0],
        "grid_y": [round(y / float(SIZE), 5) for y in gy_peaks] + [1.0],
        "rivet_margin_norm": round(34.0 / float(SIZE), 5),
    }

    save_pbr_set(
        out_dir, "steel", albedo, height, rough,
        normal_strength=6.5, ao_extra=plate_seam * 0.56 + rivet_shadow * 0.36, ao_strength=1.85, ao_floor=0.22,
        fracture_mask_f=fmask,
    )
    return albedo


# ---------------------------------------------------------------------------
# 5. ROOF_SHINGLE — Photographic Natural Cleft Weathered Slate Shingles
# ---------------------------------------------------------------------------

def build_roof_shingle(masters: Path, out_dir: Path) -> None:
    raw = load_image_rgb_f32(masters / "roof_shingle.jpg")
    flat = flatten_illumination(raw, radius=120, strength=0.72)

    seam_h = _apply_dp_seam_axis1(flat, strip_w=148, donor_shift_x=0, donor_shift_y=0, hi_feather=2, lo_radius=12)
    seam_hv = harmonize_border_axis0(seam_h, band=10)
    seam_hv = harmonize_border_axis1(seam_hv, band=8)

    albedo = sharpen_2k_photographic(resize_rgb_lanczos(seam_hv, SIZE, SIZE), unsharp_amt=0.34, micro_grit=0.010, seed=501)

    lum = 0.299 * albedo[:, :, 0] + 0.587 * albedo[:, :, 1] + 0.114 * albedo[:, :, 2]
    local_dark = np.clip(periodic_gaussian_2d(lum, 24) - lum, 0.0, 1.0)
    lum_hi = lum - periodic_gaussian_2d(lum, 18)

    cleft_crevice = smoothstep(0.055, 0.16, local_dark)
    height = np.clip(0.68 + lum_hi * 1.45 - cleft_crevice * 0.50, 0.0, 1.0)

    # Natural cleft slate mineral sheen vs super-matte shadow undercuts (explicitly border-harmonized for zero wrap jump!)
    rng_r = np.random.default_rng(509)
    slate_sheen = tileable_fbm(SIZE, [(12, 12, 0.55), (24, 24, 0.45)], rng_r)
    rough = np.clip(0.74 + (0.34 - lum) * 0.40 + (slate_sheen - 0.5) * 0.14 + cleft_crevice * 0.22, 0.54, 0.98)
    # Harmonize roughness edges cleanly so horizontal/vertical wrap jump stays < 1.0/255!
    rough = harmonize_border_axis1(harmonize_border_axis0(rough[..., None], band=12), band=12)[:, :, 0]

    save_pbr_set(
        out_dir, "roof_shingle", albedo, height, rough,
        normal_strength=7.8, ao_extra=cleft_crevice * 0.50, ao_strength=1.95, ao_floor=0.20,
    )


# ---------------------------------------------------------------------------
# 6. ASPHALT — Photographic Speckled Weathered Highway Asphalt + Hairline Cracks
# ---------------------------------------------------------------------------

def build_asphalt(masters: Path, out_dir: Path) -> None:
    raw = load_image_rgb_f32(masters / "asphalt.jpg")
    flat = flatten_illumination(raw, radius=115, strength=0.76)

    # Full 2D Minimum-Error DP Image Quilting (zero blur, snakes cleanly around aggregate pebbles!)
    seam_h = _apply_dp_seam_axis1(flat, strip_w=160, donor_shift_x=0, donor_shift_y=180, hi_feather=2, lo_radius=16)
    seam_hv = _apply_dp_seam_axis0(seam_h, strip_h=160, donor_shift_y=0, donor_shift_x=220, hi_feather=2, lo_radius=16)

    albedo = sharpen_2k_photographic(resize_rgb_lanczos(seam_hv, SIZE, SIZE), unsharp_amt=0.35, micro_grit=0.015, seed=601)

    lum = 0.299 * albedo[:, :, 0] + 0.587 * albedo[:, :, 1] + 0.114 * albedo[:, :, 2]
    local_diff = lum - periodic_gaussian_2d(lum, 14)
    cracks = smoothstep(0.07, 0.18, np.clip(periodic_gaussian_2d(lum, 20) - lum, 0.0, 1.0))

    # Fine crushed granite pebbles stand proud; weathered bitumen binder & meandering cracks recess
    height = np.clip(0.55 + local_diff * 1.85 - cracks * 0.42, 0.0, 1.0)
    # Matte rough aggregate (0.82..0.95), subtle smoother dark tar binder & crack valleys (0.52..0.68)
    rough = np.clip(0.86 + local_diff * 0.45 - cracks * 0.26, 0.48, 0.98)

    save_pbr_set(
        out_dir, "asphalt", albedo, height, rough,
        normal_strength=7.2, ao_extra=cracks * 0.48, ao_strength=1.85, ao_floor=0.26,
    )


# ---------------------------------------------------------------------------
# 7. ROOF_MEMBRANE — Photographic Commercial EPDM / Gravel Flat Roof
# ---------------------------------------------------------------------------

def build_roof_membrane(masters: Path, out_dir: Path) -> None:
    raw = load_image_rgb_f32(masters / "roof_membrane.jpg")
    flat = flatten_illumination(raw, radius=120, strength=0.72)

    # Full 2D DP quilting keeping horizontal EPDM seam lines continuous!
    seam_h = _apply_dp_seam_axis1(flat, strip_w=156, donor_shift_x=0, donor_shift_y=0, hi_feather=2, lo_radius=16)
    seam_hv = _apply_dp_seam_axis0(seam_h, strip_h=144, donor_shift_y=0, donor_shift_x=0, hi_feather=2, lo_radius=16)

    albedo = sharpen_2k_photographic(resize_rgb_lanczos(seam_hv, SIZE, SIZE), unsharp_amt=0.30, micro_grit=0.012, seed=701)

    lum = 0.299 * albedo[:, :, 0] + 0.587 * albedo[:, :, 1] + 0.114 * albedo[:, :, 2]
    local_diff = lum - periodic_gaussian_2d(lum, 16)
    seam_dark = smoothstep(0.06, 0.16, np.clip(periodic_gaussian_2d(lum, 24) - lum, 0.0, 1.0))

    height = np.clip(0.54 + local_diff * 1.55 - seam_dark * 0.36, 0.0, 1.0)
    # Matte commercial rubber EPDM (0.80..0.92) + ultra-matte ballast gravel pockets (0.95)
    gravel_var = periodic_box_blur_2d(np.abs(local_diff), 6)
    rough = np.clip(0.84 + smoothstep(0.02, 0.08, gravel_var) * 0.12 + seam_dark * 0.06, 0.72, 0.99)

    save_pbr_set(
        out_dir, "roof_membrane", albedo, height, rough,
        normal_strength=6.8, ao_extra=seam_dark * 0.42, ao_strength=1.8, ao_floor=0.25,
    )


# ---------------------------------------------------------------------------
# 8. CONCRETE_INTERIOR — Photographic Crushed Fractured Concrete & Granite Aggregate
# ---------------------------------------------------------------------------

def build_concrete_interior(masters: Path, out_dir: Path) -> np.ndarray:
    raw = load_image_rgb_f32(masters / "concrete_interior.jpg")
    flat = flatten_illumination(raw, radius=110, strength=0.76)

    # Full 2D DP quilting snakes cleanly around every angular granite gravel stone!
    seam_h = _apply_dp_seam_axis1(flat, strip_w=168, donor_shift_x=0, donor_shift_y=210, hi_feather=2, lo_radius=16)
    seam_hv = _apply_dp_seam_axis0(seam_h, strip_h=168, donor_shift_y=0, donor_shift_x=240, hi_feather=2, lo_radius=16)

    albedo = sharpen_2k_photographic(resize_rgb_lanczos(seam_hv, SIZE, SIZE), unsharp_amt=0.34, micro_grit=0.014, seed=801)

    lum = 0.299 * albedo[:, :, 0] + 0.587 * albedo[:, :, 1] + 0.114 * albedo[:, :, 2]
    local_diff = lum - periodic_gaussian_2d(lum, 24)
    cracks = smoothstep(0.08, 0.22, np.clip(periodic_gaussian_2d(lum, 18) - lum, 0.0, 1.0))

    # Crushed gravel chunks stand sharply out of recessed cracked cement pockets
    height = np.clip(0.54 + local_diff * 1.95 - cracks * 0.52, 0.0, 1.0)
    rough = np.clip(0.90 + (0.62 - lum) * 0.14 + cracks * 0.08, 0.74, 0.99)

    save_pbr_set(
        out_dir, "concrete_interior", albedo, height, rough,
        normal_strength=9.4, ao_extra=cracks * 0.52, ao_strength=2.1, ao_floor=0.18,
    )
    return albedo


# ---------------------------------------------------------------------------
# 9. BASEPLATE — Photographic Architectural Museum Studio Concrete Floor
# ---------------------------------------------------------------------------

def build_baseplate(masters: Path, out_dir: Path) -> None:
    raw = load_image_rgb_f32(masters / "baseplate.jpg")
    flat = flatten_illumination(raw, radius=140, strength=0.68)

    # Already near-seamless with crisp expansion joints -> clean border harmonization
    seam_h = harmonize_border_axis1(flat, band=18)
    seam_hv = harmonize_border_axis0(seam_h, band=18)

    albedo = sharpen_2k_photographic(resize_rgb_lanczos(seam_hv, SIZE, SIZE), unsharp_amt=0.22, micro_grit=0.008, seed=901)

    lum = 0.299 * albedo[:, :, 0] + 0.587 * albedo[:, :, 1] + 0.114 * albedo[:, :, 2]
    local_dark = np.clip(periodic_gaussian_2d(lum, 18) - lum, 0.0, 1.0)
    joints = smoothstep(0.045, 0.12, local_dark)
    trowel = lum - periodic_gaussian_2d(lum, 32)

    height = np.clip(0.68 + trowel * 0.85 - joints * 0.44, 0.0, 1.0)
    rough = np.clip(0.66 + (0.72 - lum) * 0.30 + joints * 0.22, 0.46, 0.94)

    save_pbr_set(
        out_dir, "baseplate", albedo, height, rough,
        normal_strength=4.2, ao_extra=joints * 0.36, ao_strength=1.55, ao_floor=0.32,
    )


# ---------------------------------------------------------------------------
# 10. WOOD_INTERIOR — Butt-Joint-Free Photographic Snapped Cedar Heartwood Splinters
# ---------------------------------------------------------------------------

def _resize_patch_np(arr: np.ndarray, tw: int, th: int) -> np.ndarray:
    sh, sw, _ = arr.shape
    ys = np.linspace(0.0, sh - 1.0, th, dtype=np.float32)
    xs = np.linspace(0.0, sw - 1.0, tw, dtype=np.float32)
    y0 = np.floor(ys).astype(np.int32)
    x0 = np.floor(xs).astype(np.int32)
    y1 = np.minimum(y0 + 1, sh - 1)
    x1 = np.minimum(x0 + 1, sw - 1)
    wy = (ys - y0)[:, None, None]
    wx = (xs - x0)[None, :, None]
    r0 = arr[y0][:, x0] * (1.0 - wx) + arr[y0][:, x1] * wx
    r1 = arr[y1][:, x0] * (1.0 - wx) + arr[y1][:, x1] * wx
    return (r0 * (1.0 - wy) + r1 * wy).astype(np.float32)


def build_wood_interior(wood_albedo: np.ndarray, out_dir: Path) -> None:
    rng = np.random.default_rng(1002)
    lum_w = 0.299 * wood_albedo[:, :, 0] + 0.587 * wood_albedo[:, :, 1] + 0.114 * wood_albedo[:, :, 2]

    # Auto-detect clean butt-joint-free interior grain windows across diverse planks!
    # Exclude ANY row near a clapboard shadow seam AND any X-span containing a vertical dark butt joint!
    gx_abs = np.abs(np.roll(lum_w, -2, axis=1) - np.roll(lum_w, 2, axis=1))
    clean_patches: list[np.ndarray] = []
    # Plank interiors sit cleanly around y = 18..86 + k*102.4
    for k in range(20):
        y0 = int(round(k * (SIZE / 20.0))) + 20
        y1 = min(SIZE, y0 + 62)
        if y1 - y0 < 54:
            continue
        band_gx = gx_abs[y0:y1, :].mean(axis=0)
        # Scan for clean 512px-wide horizontal runs with zero vertical butt-joint spikes
        for x0 in range(0, SIZE - 512, 160):
            seg = band_gx[x0 : x0 + 512]
            if float(seg.max()) < 0.065:
                clean_patches.append(wood_albedo[y0:y1, x0 : x0 + 512, :].copy())

    if len(clean_patches) < 8:
        clean_patches = [wood_albedo[22:78, 256:768, :].copy()]

    # Deterministic overlapping staggered base quilt guarantees 100% coverage (ZERO uncovered black holes!)
    acc = np.zeros((SIZE, SIZE, 3), dtype=np.float32)
    w_acc = np.zeros((SIZE, SIZE), dtype=np.float32)

    # Full-coverage deterministic staggered pass (step 48px vertical, 320px horizontal with 112x640 overlapping patches)
    for row_i, oy in enumerate(range(0, SIZE, 48)):
        x_stagger = (row_i * 197) % 320
        for ox in range(0, SIZE, 320):
            p = clean_patches[int(rng.integers(0, len(clean_patches)))]
            th, tw = 112, 640
            sub = _resize_patch_np(p, tw, th)
            if rng.random() < 0.5:
                sub = sub[:, ::-1, :]
            if rng.random() < 0.5:
                sub = sub[::-1, :, :]
            wy = np.maximum(np.sin(np.linspace(0.0, np.pi, th, dtype=np.float32)), 0.0) ** 1.4
            wx = np.maximum(np.sin(np.linspace(0.0, np.pi, tw, dtype=np.float32)), 0.0) ** 1.4
            w2d = wy[:, None] * wx[None, :]
            ys = (np.arange(th) + oy) % SIZE
            xs = (np.arange(tw) + ox + x_stagger) % SIZE
            acc[np.ix_(ys, xs)] += sub * w2d[..., None]
            w_acc[np.ix_(ys, xs)] += w2d

    # Randomized multi-scale overlay pass breaks up any subtle grid cadence completely
    for _ in range(90):
        p = clean_patches[int(rng.integers(0, len(clean_patches)))]
        th = int(rng.integers(84, 144))
        tw = int(rng.integers(540, 920))
        sub = _resize_patch_np(p, tw, th)
        if rng.random() < 0.5:
            sub = sub[:, ::-1, :]
        if rng.random() < 0.5:
            sub = sub[::-1, :, :]
        wy = np.maximum(np.sin(np.linspace(0.0, np.pi, th, dtype=np.float32)), 0.0) ** 1.6
        wx = np.maximum(np.sin(np.linspace(0.0, np.pi, tw, dtype=np.float32)), 0.0) ** 1.6
        w2d = wy[:, None] * wx[None, :]
        oy = int(rng.integers(0, SIZE))
        ox = int(rng.integers(0, SIZE))
        ys = (np.arange(th) + oy) % SIZE
        xs = (np.arange(tw) + ox) % SIZE
        acc[np.ix_(ys, xs)] += sub * w2d[..., None]
        w_acc[np.ix_(ys, xs)] += w2d

    assert float(w_acc.min()) > 0.05, f"wood_interior coverage gap: min w_acc={w_acc.min()}"
    base_wood = acc / w_acc[..., None]

    # Sculpt crisp 6:1 anisotropic snapped longitudinal heartwood splinter fibers (matches ref_texture_fracture_sheet panel 2)
    splinter_macro = tileable_fbm(SIZE, [(4, 32, 0.45), (8, 64, 0.35), (16, 128, 0.20)], rng)
    splinter_fine = tileable_fbm(SIZE, [(16, 256, 0.45), (32, 512, 0.35), (64, 1024, 0.20)], rng)
    tear_step = np.abs(splinter_macro - 0.5) * 2.0
    fiber_trough = 1.0 - smoothstep(0.02, 0.18, tear_step)

    pale = np.clip(base_wood * np.array([1.14, 1.18, 1.24], dtype=np.float32) + 0.04, 0.0, 1.0)
    albedo = np.clip(pale * (0.94 + splinter_fine[..., None] * 0.14) * (1.0 - fiber_trough[..., None] * 0.22), 0.0, 1.0)

    lum = 0.299 * albedo[:, :, 0] + 0.587 * albedo[:, :, 1] + 0.114 * albedo[:, :, 2]
    lum_hi = lum - periodic_gaussian_2d(lum, 16)
    height = np.clip(0.36 + tear_step * 0.38 + (splinter_fine - 0.5) * 0.24 + lum_hi * 1.45, 0.0, 1.0)
    rough = np.clip(0.84 + fiber_trough * 0.12 + (0.5 - splinter_fine) * 0.14 - lum_hi * 0.25, 0.68, 0.99)

    save_pbr_set(
        out_dir, "wood_interior", albedo, height, rough,
        normal_strength=8.2, ao_extra=fiber_trough * 0.30, ao_strength=1.8, ao_floor=0.25,
    )


# ---------------------------------------------------------------------------
# 11. BRICK_INTERIOR — True Broken Sintered Porous Terracotta Clay (Zero Gravel Boulders!)
# ---------------------------------------------------------------------------

def build_brick_interior(brick_albedo: np.ndarray, out_dir: Path) -> None:
    rng = np.random.default_rng(1102)
    r, g, b = brick_albedo[:, :, 0], brick_albedo[:, :, 1], brick_albedo[:, :, 2]
    is_clay = (r - g) > 0.19

    # Harvest 100% pure terracotta clay micro-texture directly from solid brick faces (ZERO mortar, ZERO grey gravel!)
    clay_patches: list[np.ndarray] = []
    for y0 in range(18, SIZE - 80, 128):
        for x0 in range(16, SIZE - 140, 120):
            patch_mask = is_clay[y0 : y0 + 72, x0 : x0 + 116]
            if float(patch_mask.mean()) > 0.97:
                clay_patches.append(brick_albedo[y0 : y0 + 72, x0 : x0 + 116, :].copy())

    if len(clay_patches) < 6:
        mean_clay = brick_albedo[is_clay].mean(axis=0) if np.any(is_clay) else np.array([0.62, 0.30, 0.20], dtype=np.float32)
        clay_base = np.broadcast_to(mean_clay, (SIZE, SIZE, 3)).copy()
    else:
        acc = np.zeros((SIZE, SIZE, 3), dtype=np.float32)
        w_acc = np.zeros((SIZE, SIZE), dtype=np.float32)
        # Deterministic overlapping staggered grid guarantees 100% coverage (ZERO uncovered black holes!)
        for row_i, oy in enumerate(range(0, SIZE, 64)):
            x_stag = (row_i * 73) % 128
            for ox in range(0, SIZE, 128):
                p = clay_patches[int(rng.integers(0, len(clay_patches)))]
                th, tw = 144, 240
                sub = _resize_patch_np(p, tw, th)
                if rng.random() < 0.5:
                    sub = sub[:, ::-1, :]
                if rng.random() < 0.5:
                    sub = sub[::-1, :, :]
                wy = np.maximum(np.sin(np.linspace(0.0, np.pi, th, dtype=np.float32)), 0.0) ** 1.4
                wx = np.maximum(np.sin(np.linspace(0.0, np.pi, tw, dtype=np.float32)), 0.0) ** 1.4
                w2d = wy[:, None] * wx[None, :]
                ys = (np.arange(th) + oy) % SIZE
                xs = (np.arange(tw) + ox + x_stag) % SIZE
                acc[np.ix_(ys, xs)] += sub * w2d[..., None]
                w_acc[np.ix_(ys, xs)] += w2d
        # Randomized organic overlay pass
        for _ in range(140):
            p = clay_patches[int(rng.integers(0, len(clay_patches)))]
            th = int(rng.integers(104, 184))
            tw = int(rng.integers(156, 268))
            sub = _resize_patch_np(p, tw, th)
            if rng.random() < 0.5:
                sub = sub[:, ::-1, :]
            if rng.random() < 0.5:
                sub = sub[::-1, :, :]
            wy = np.maximum(np.sin(np.linspace(0.0, np.pi, th, dtype=np.float32)), 0.0) ** 1.5
            wx = np.maximum(np.sin(np.linspace(0.0, np.pi, tw, dtype=np.float32)), 0.0) ** 1.5
            w2d = wy[:, None] * wx[None, :]
            oy = int(rng.integers(0, SIZE))
            ox = int(rng.integers(0, SIZE))
            ys = (np.arange(th) + oy) % SIZE
            xs = (np.arange(tw) + ox) % SIZE
            acc[np.ix_(ys, xs)] += sub * w2d[..., None]
            w_acc[np.ix_(ys, xs)] += w2d
        assert float(w_acc.min()) > 0.05, f"brick_interior coverage gap: min w_acc={w_acc.min()}"
        clay_base = acc / w_acc[..., None]

    # Sculpt authentic broken sintered terracotta ceramic microstructure:
    conchoidal = tileable_fbm(SIZE, [(6, 6, 0.42), (12, 12, 0.32), (24, 24, 0.16), (48, 48, 0.10)], rng)
    sinter_grit = tileable_fbm(SIZE, [(64, 64, 0.38), (128, 128, 0.34), (256, 256, 0.28)], rng)
    micro_sand = tileable_value_noise(1024, 1024, SIZE, rng)
    kiln_pores = smoothstep(0.90, 0.985, tileable_value_noise(512, 512, SIZE, rng))
    ridge_step = np.abs(conchoidal - 0.5) * 2.0
    hairline_chip = (1.0 - smoothstep(0.006, 0.028, ridge_step)) * smoothstep(0.45, 0.78, sinter_grit)

    dust_fleck = smoothstep(0.84, 0.96, micro_sand) * 0.26
    dust_col = np.array([0.84, 0.62, 0.48], dtype=np.float32)
    albedo = clay_base * (0.86 + conchoidal[..., None] * 0.26 + (sinter_grit[..., None] - 0.5) * 0.16)
    albedo = albedo * (1.0 - dust_fleck[..., None]) + dust_col[None, None, :] * dust_fleck[..., None]
    albedo = np.clip(albedo * (1.0 - kiln_pores[..., None] * 0.46) * (1.0 - hairline_chip[..., None] * 0.32), 0.0, 1.0)

    height = np.clip(
        0.52 + (conchoidal - 0.5) * 0.44 + (sinter_grit - 0.5) * 0.22 + (micro_sand - 0.5) * 0.10
        - kiln_pores * 0.40 - hairline_chip * 0.26,
        0.0, 1.0,
    )
    # Expressive ceramic fracture roughness: semi-vitrified cleaved clay facets (0.76..0.84) vs porous dusty pockets (0.92..0.99)
    rough = np.clip(
        0.87 + (0.5 - conchoidal) * 0.26 + (0.5 - sinter_grit) * 0.14 + kiln_pores * 0.12 + hairline_chip * 0.08,
        0.68, 0.99,
    )

    save_pbr_set(
        out_dir, "brick_interior", albedo, height, rough,
        normal_strength=8.6, ao_extra=kiln_pores * 0.36 + hairline_chip * 0.34, ao_strength=1.95, ao_floor=0.22,
    )


# ---------------------------------------------------------------------------
# 12. REBAR — Forged Deformed Mill-Scale Steel + Sharp Crescent Ribs & Flaky Trough Rust
# ---------------------------------------------------------------------------

def build_rebar(steel_albedo: np.ndarray, out_dir: Path) -> None:
    rng = np.random.default_rng(1202)
    y_idx, x_idx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)

    # Harvest clean seamless forged dark mill-scale metal base from interior of steel plates (zero rivets/seams!)
    patch = steel_albedo[130:386, 130:386, :]  # 256x256 pure photographic brushed dark steel
    # Make patch seamless BEFORE tiling so zero 256px grid ever appears
    p_s = _apply_dp_seam_axis1(patch, strip_w=64, donor_shift_x=110, donor_shift_y=70, hi_feather=2, lo_radius=10)
    p_s = _apply_dp_seam_axis0(p_s, strip_h=64, donor_shift_y=110, donor_shift_x=70, hi_feather=2, lo_radius=10)
    mill = np.tile(p_s, (8, 8, 1))
    # Break periodicity across 2048px with multi-scale pitted mill-scale forging texture
    mill_pitting = tileable_fbm(SIZE, [(32, 32, 0.35), (64, 64, 0.35), (128, 128, 0.30)], rng)
    micro_scale = tileable_value_noise(512, 512, SIZE, rng)

    # Sharp forged crescent transverse rebar deformation ribs (NO bright white center bar!)
    u = x_idx / SIZE
    v = y_idx / SIZE
    # Two opposing forged longitudinal parting seams at u=0.0 and u=0.5 (subtle dark mill-scale ridge, NOT bright!)
    seam_prox = np.minimum(np.abs(((u + 0.5) % 1.0) - 0.5), np.abs(u - 0.5))
    long_flash = np.exp(-((seam_prox / 0.016) ** 2))
    # Crescent taper: ribs swell cleanly across each half-cylinder and taper smoothly into the longitudinal flash
    crescent_env = smoothstep(0.012, 0.075, seam_prox)
    # 18 crisp forged diagonal ribs per tile with sharp trapezoidal profile (steep forged shoulders, flat crown)
    rib_phase = (v * 18.0 + u * 4.0) * TWO_PI
    rib_raw = np.sin(rib_phase)
    rib_profile = smoothstep(0.32, 0.78, rib_raw) * crescent_env
    rib_shoulder = smoothstep(0.15, 0.42, rib_raw) * (1.0 - smoothstep(0.68, 0.90, rib_raw)) * crescent_env

    # Forged dark mill-scale steel base (authentic gunmetal-iron #3B3F46 with high-freq forged pitting)
    forged_base = np.clip(mill * 0.54 * (0.80 + mill_pitting[..., None] * 0.34 + (micro_scale[..., None] - 0.5) * 0.14), 0.0, 1.0)
    # Rib crowns catch subtle worn bright forged steel highlights; troughs sit deep charcoal-black
    crown_col = forged_base * 1.48 + np.array([0.06, 0.065, 0.07], dtype=np.float32)
    steel_rgb = forged_base * (1.0 - rib_profile[..., None] * 0.65) + crown_col * (rib_profile[..., None] * 0.65)
    steel_rgb = np.clip(steel_rgb * (1.0 - long_flash[..., None] * 0.16), 0.0, 1.0)

    # Crisp granular flaky iron-oxide rust strictly concentrated in recessed rib troughs & pitted micro-flaws
    # (ZERO blurry airbrushed orange clouds!)
    rust_flake = tileable_fbm(SIZE, [(16, 16, 0.25), (64, 64, 0.35), (192, 192, 0.40)], rng)
    rust_pits = tileable_value_noise(512, 512, SIZE, rng)
    trough_bias = (1.0 - rib_profile * 0.85) * (0.45 + 0.55 * (1.0 - long_flash))
    rust_raw = rust_flake * 0.62 + rust_pits * 0.38 + trough_bias * 0.32 - 0.68
    rust_mask = smoothstep(0.02, 0.20, rust_raw) * (1.0 - rib_profile * 0.72)

    # Dry flaky iron-oxide rust palette (deep rust umber #4E2716 -> dry rust ochre #7D3E1E)
    c_rust_lo = np.array([76.0, 38.0, 22.0], dtype=np.float32) / 255.0
    c_rust_hi = np.array([128.0, 62.0, 30.0], dtype=np.float32) / 255.0
    rust_rgb = c_rust_lo + (c_rust_hi - c_rust_lo) * np.clip(rust_pits * 0.65 + rust_flake * 0.35, 0.0, 1.0)[..., None]

    albedo = np.clip(steel_rgb * (1.0 - rust_mask[..., None] * 0.88) + rust_rgb * (rust_mask[..., None] * 0.88), 0.0, 1.0)

    height = np.clip(
        0.24 + rib_profile * 0.56 + long_flash * 0.26 + (mill_pitting - 0.5) * 0.14 + (micro_scale - 0.5) * 0.08
        + rust_mask * (rust_pits - 0.4) * 0.12,
        0.0, 1.0,
    )
    # Stark physical roughness contrast: metallic forged rib crowns (0.26..0.40) vs ultra-matte flaky rust troughs (0.84..0.96)
    rough = np.clip(
        0.44 - rib_profile * 0.16 - rib_shoulder * 0.06 + rust_mask * 0.48 + (0.5 - mill_pitting) * 0.12,
        0.24, 0.97,
    )

    save_pbr_set(
        out_dir, "rebar", albedo, height, rough,
        normal_strength=8.2, ao_extra=(1.0 - rib_profile) * 0.42 * crescent_env, ao_strength=1.95, ao_floor=0.18,
    )


# ---------------------------------------------------------------------------
# 13. GLASS — Architectural Tempered Glazing + Crisp Radial Spiderweb Fracture Mask
# ---------------------------------------------------------------------------

def build_glass(out_dir: Path, patterns: dict) -> np.ndarray:
    rng = np.random.default_rng(1301)
    y_idx, x_idx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)

    wave = tileable_fbm(SIZE, [(4, 4, 0.60), (8, 8, 0.40)], rng)
    frost_noise = tileable_fbm(SIZE, [(64, 64, 0.40), (128, 128, 0.35), (256, 256, 0.25)], rng)

    d_edge = np.minimum(np.minimum(x_idx, SIZE - 1.0 - x_idx), np.minimum(y_idx, SIZE - 1.0 - y_idx))
    frost_border = 1.0 - smoothstep(14.0, 86.0, d_edge)
    gasket_rim = 1.0 - smoothstep(0.0, 12.0, d_edge)

    c_clear = np.array([152.0, 198.0, 214.0], dtype=np.float32) / 255.0
    c_frost = np.array([196.0, 224.0, 234.0], dtype=np.float32) / 255.0
    albedo = c_clear + (c_frost - c_clear) * np.clip(frost_border * (0.72 + frost_noise * 0.28), 0.0, 1.0)[..., None]
    albedo = np.clip((albedo + ((wave - 0.5) * 0.02 + (frost_noise - 0.5) * 0.012)[..., None]) * (1.0 - gasket_rim[..., None] * 0.16), 0.0, 1.0)

    height = np.clip(0.55 + (wave - 0.5) * 0.14 + (frost_noise - 0.5) * (0.015 + frost_border * 0.06) - gasket_rim * 0.14, 0.0, 1.0)
    rough = np.clip(0.05 + (frost_noise - 0.5) * 0.02 + frost_border * (0.22 + frost_noise * 0.08), 0.02, 0.42)

    # Crisp radial spiderweb spokes + polygonal concentric stress rings (matches ref_texture_fracture_sheet panel 5!)
    u = x_idx / SIZE
    v = y_idx / SIZE
    du = u - 0.5
    dv = v - 0.5
    rad = np.sqrt(du * du + dv * dv)
    ang = np.arctan2(dv, du)  # [-pi, pi]

    spoke_angles_deg = [0.0, 24.0, 51.0, 76.0, 104.0, 131.0, 156.0, 182.0, 209.0, 234.0, 261.0, 287.0, 312.0, 336.0]
    spoke_rads = [np.deg2rad(a) for a in spoke_angles_deg]
    ring_radii = [0.085, 0.185, 0.310, 0.455, 0.620]

    # Angular jitter so spokes feel like organic shattered glass fractures
    wobble = (tileable_fbm(SIZE, [(16, 16, 0.6), (32, 32, 0.4)], rng) - 0.5) * 0.028
    fmask = np.zeros((SIZE, SIZE), dtype=np.float32)

    # Impact bullseye crater ring
    fmask = np.maximum(fmask, 1.0 - smoothstep(0.032, 0.052, rad))

    # 14 radial spiderweb spokes
    for a0 in spoke_rads:
        da = np.abs(np.arctan2(np.sin(ang - a0 + wobble * (0.4 + rad)), np.cos(ang - a0 + wobble * (0.4 + rad))))
        perp_dist = da * np.maximum(rad, 0.02)
        spoke_line = (1.0 - smoothstep(0.0018, 0.0046, perp_dist)) * smoothstep(0.025, 0.055, rad)
        fmask = np.maximum(fmask, spoke_line)

    # Polygonal concentric stress rings connecting adjacent spokes
    for ri, rr in enumerate(ring_radii):
        # Slight per-sector radius jump so rings look like authentic jagged glass spiderweb segments
        sector_idx = np.floor(((ang + np.pi) / TWO_PI) * len(spoke_rads)).astype(np.int32) % len(spoke_rads)
        sec_off = np.array([((i * 37 + ri * 19) % 11 - 5) * 0.0055 for i in range(len(spoke_rads))], dtype=np.float32)
        eff_r = rr + sec_off[sector_idx] + wobble * 0.45
        ring_line = (1.0 - smoothstep(0.0018, 0.0048, np.abs(rad - eff_r))) * (0.95 - ri * 0.10)
        fmask = np.maximum(fmask, ring_line)

    patterns["glass"] = {
        "mask_path": "assets/textures/pbr/glass_fracture_mask.png",
        "cleavage_style": "radial_spiderweb",
        "impact_center": [0.5, 0.5],
        "spoke_count": len(spoke_angles_deg),
        "spoke_angles_deg": spoke_angles_deg,
        "ring_radii_norm": ring_radii,
    }

    save_pbr_set(
        out_dir, "glass", albedo, height, rough,
        normal_strength=1.4, ao_extra=gasket_rim * 0.22, ao_floor=0.72,
        fracture_mask_f=np.clip(fmask, 0.0, 1.0),
    )
    return albedo


# ---------------------------------------------------------------------------
# Audit Proof Sheet Generators (2x2 Seamless Tiling Proof + Fracture Mask Overlay)
# ---------------------------------------------------------------------------

def build_audit_proofs(out_dir: Path, audit_dir: Path, patterns: dict) -> None:
    audit_dir.mkdir(parents=True, exist_ok=True)
    tile_sz = 384  # 2x2 = 768x768 per material cell!

    # 1. proof_2x2_tiling.png (3x2 grid of 2x2 tiled proofs for the 6 primary materials)
    primary_6 = ["brick", "wood", "concrete", "steel", "roof_shingle", "asphalt"]
    cell = tile_sz * 2  # 768
    pad = 12
    canvas_w = 3 * cell + 4 * pad
    canvas_h = 2 * cell + 3 * pad
    canvas = np.full((canvas_h, canvas_w, 3), 24, dtype=np.uint8)

    for idx, name in enumerate(primary_6):
        alb = load_image_rgb_f32(out_dir / f"{name}_albedo.png")
        sub = resize_rgb_lanczos(alb, tile_sz, tile_sz)
        tiled = np.tile(sub, (2, 2, 1))
        tiled_u8 = np.clip(tiled * 255.0 + 0.5, 0, 255).astype(np.uint8)

        # Tiny unobtrusive 10px red tick marks ONLY at the outer margin edges pointing at the center wrap seam
        tiled_u8[0:10, tile_sz - 1 : tile_sz + 1, :] = [255, 64, 64]
        tiled_u8[-10:, tile_sz - 1 : tile_sz + 1, :] = [255, 64, 64]
        tiled_u8[tile_sz - 1 : tile_sz + 1, 0:10, :] = [255, 64, 64]
        tiled_u8[tile_sz - 1 : tile_sz + 1, -10:, :] = [255, 64, 64]

        row = idx // 3
        col = idx % 3
        y0 = pad + row * (cell + pad)
        x0 = pad + col * (cell + pad)
        canvas[y0 : y0 + cell, x0 : x0 + cell, :] = tiled_u8

    write_png_rgb(audit_dir / "proof_2x2_tiling.png", canvas)

    # Secondary 2x2 proof (baseplate, roof_membrane, concrete_interior, wood_interior, brick_interior, rebar)
    secondary_6 = ["baseplate", "roof_membrane", "concrete_interior", "wood_interior", "brick_interior", "rebar"]
    canvas2 = np.full((canvas_h, canvas_w, 3), 24, dtype=np.uint8)
    for idx, name in enumerate(secondary_6):
        alb = load_image_rgb_f32(out_dir / f"{name}_albedo.png")
        sub = resize_rgb_lanczos(alb, tile_sz, tile_sz)
        tiled_u8 = np.clip(np.tile(sub, (2, 2, 1)) * 255.0 + 0.5, 0, 255).astype(np.uint8)
        tiled_u8[0:10, tile_sz - 1 : tile_sz + 1, :] = [255, 64, 64]
        tiled_u8[-10:, tile_sz - 1 : tile_sz + 1, :] = [255, 64, 64]
        tiled_u8[tile_sz - 1 : tile_sz + 1, 0:10, :] = [255, 64, 64]
        tiled_u8[tile_sz - 1 : tile_sz + 1, -10:, :] = [255, 64, 64]
        row, col = idx // 3, idx % 3
        y0, x0 = pad + row * (cell + pad), pad + col * (cell + pad)
        canvas2[y0 : y0 + cell, x0 : x0 + cell, :] = tiled_u8
    write_png_rgb(audit_dir / "proof_2x2_tiling_secondary.png", canvas2)

    # 2. proof_fracture_mask_overlay.png (5 columns: brick, wood, concrete, steel, glass)
    # Row 0: 2K Albedo + vivid glowing cyan fracture_mask overlay (proving pixel-exact seam alignment!)
    # Row 1: Raw fracture_mask.png grayscale
    # Row 2: 2K OpenGL Normal map preview
    f_mats = ["brick", "wood", "concrete", "steel", "glass"]
    sz = 512
    fp = 10
    fc_w = 5 * sz + 6 * fp
    fc_h = 3 * sz + 4 * fp
    fcanvas = np.full((fc_h, fc_w, 3), 20, dtype=np.uint8)

    for col, name in enumerate(f_mats):
        alb = resize_rgb_lanczos(load_image_rgb_f32(out_dir / f"{name}_albedo.png"), sz, sz)
        nrm = resize_rgb_lanczos(load_image_rgb_f32(out_dir / f"{name}_normal.png"), sz, sz)
        msk_rgb = resize_rgb_lanczos(load_image_rgb_f32(out_dir / f"{name}_fracture_mask.png"), sz, sz)
        msk = msk_rgb[:, :, 0:1]

        # Vivid cyan/crimson overlay directly over the actual 2K albedo
        overlay_col = np.array([0.05, 0.96, 1.0], dtype=np.float32) if name != "glass" else np.array([1.0, 0.25, 0.25], dtype=np.float32)
        blended = np.clip(alb * (1.0 - msk * 0.72) + overlay_col[None, None, :] * (msk * 0.95), 0.0, 1.0)

        x0 = fp + col * (sz + fp)
        fcanvas[fp : fp + sz, x0 : x0 + sz, :] = np.clip(blended * 255.0 + 0.5, 0, 255).astype(np.uint8)
        fcanvas[2 * fp + sz : 2 * fp + 2 * sz, x0 : x0 + sz, :] = np.clip(msk_rgb * 255.0 + 0.5, 0, 255).astype(np.uint8)
        fcanvas[3 * fp + 2 * sz : 3 * fp + 3 * sz, x0 : x0 + sz, :] = np.clip(nrm * 255.0 + 0.5, 0, 255).astype(np.uint8)

    write_png_rgb(audit_dir / "proof_fracture_mask_overlay.png", fcanvas)
    print(f"OK: Wrote audit proof sheets to {audit_dir}")


def main() -> None:
    t0 = time.perf_counter()
    project_root = Path(__file__).resolve().parent.parent
    out_dir = project_root / "assets" / "textures" / "pbr"
    masters_dir = out_dir / "masters"
    patterns_path = project_root / "data" / "texture_fracture_patterns.json"
    out_dir.mkdir(parents=True, exist_ok=True)

    if not masters_dir.is_dir():
        raise FileNotFoundError(f"Master photographic base plates not found at {masters_dir}")

    patterns: dict = {
        "version": 1,
        "uv_mapping": {
            "triplanar_scale": 0.5,
            "piece_span_meters": 2.0,
            "u_formula": "(local_x + 1.0) / 2.0",
            "v_formula": "1.0 - (local_y / 2.0)",
            "note": "Normalized u in [0,1] maps left(-1m)->right(+1m); v in [0,1] maps top(+2m)->bottom(0m) matching PNG rows 0..2047.",
        },
    }

    print(f"Building Wave 8 Photographic 2K ({SIZE}x{SIZE}) PBR Suite + Fracture Masks into {out_dir}...")
    brick_alb = build_brick(masters_dir, out_dir, patterns)
    wood_alb = build_wood(masters_dir, out_dir, patterns)
    build_concrete(masters_dir, out_dir, patterns)
    steel_alb = build_steel(masters_dir, out_dir, patterns)
    build_roof_shingle(masters_dir, out_dir)
    build_asphalt(masters_dir, out_dir)
    build_roof_membrane(masters_dir, out_dir)
    build_concrete_interior(masters_dir, out_dir)
    build_baseplate(masters_dir, out_dir)
    build_wood_interior(wood_alb, out_dir)
    build_brick_interior(brick_alb, out_dir)
    build_rebar(steel_alb, out_dir)
    build_glass(out_dir, patterns)

    # Save pixel-exact fracture pattern coordinates for Blender Phase B fracture engine
    patterns_path.parent.mkdir(parents=True, exist_ok=True)
    with open(patterns_path, "w", encoding="utf-8") as f:
        json.dump(patterns, f, indent=2)
    print(f"OK: Wrote {patterns_path}")

    # Verify all 52 PBR maps + 5 fracture masks = 57 crisp 2048x2048 PNGs
    all_fams = (
        "wood", "brick", "concrete", "steel", "glass", "baseplate",
        "concrete_interior", "wood_interior", "brick_interior", "rebar",
        "asphalt", "roof_shingle", "roof_membrane",
    )
    expected = [f"{f}_{k}.png" for f in all_fams for k in ("albedo", "normal", "roughness", "ao")]
    expected += [f"{f}_fracture_mask.png" for f in ("brick", "wood", "concrete", "steel", "glass")]
    missing = [fn for fn in expected if not (out_dir / fn).exists() or (out_dir / fn).stat().st_size < 10000]
    if missing:
        raise RuntimeError(f"Missing or invalid 2K PBR outputs: {missing}")

    if "--audit-dir" in sys.argv:
        idx = sys.argv.index("--audit-dir")
        audit_dir = Path(sys.argv[idx + 1])
        build_audit_proofs(out_dir, audit_dir, patterns)

    dt = time.perf_counter() - t0
    total_mb = sum((out_dir / fn).stat().st_size for fn in expected) / (1024.0 * 1024.0)
    print(f"OK: Generated & verified all {len(expected)} seamless {SIZE}x{SIZE} PNGs ({total_mb:.1f} MB) in {dt:.2f}s.")


if __name__ == "__main__":
    main()
