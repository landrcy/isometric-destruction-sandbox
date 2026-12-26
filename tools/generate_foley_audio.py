#!/usr/bin/env python3
"""
Procedural Realistic Foley WAV Bank Generator for Isometric Destruction Sandbox.

Synthesizes 27 layered, velocity-ready 16-bit 44.1 kHz mono WAV foley files
into assets/audio/ using pure Python 3 standard library DSP:
  - Impact banks (3 distinct variations each to prevent machine-gunning):
      wood_impact_0..2.wav
      brick_impact_0..2.wav
      concrete_impact_0..2.wav
      steel_impact_0..2.wav
      glass_shatter_0..2.wav
  - Blast bank (2 heavy layered explosions):
      blast_heavy_0..1.wav
  - One-shot tactical & build SFX:
      c4_beep.wav, build_snap.wav, build_overload.wav, ui_click.wav, fuel_skitter.wav
  - Seamless equal-power crossfaded continuous loops:
      creak_loop.wav, fire_roar_loop.wav, water_hose_loop.wav,
      steam_hiss_loop.wav, rewind_sweep_loop.wav
"""

from __future__ import annotations

import argparse
import array
import math
import os
import random
import sys
import time
import wave
from pathlib import Path
from typing import Callable, List, Sequence, Tuple

SAMPLE_RATE = 44100
TWO_PI = 2.0 * math.pi


# ---------------------------------------------------------------------------
# Core DSP Primitives (pure Python, optimized for fast local loops)
# ---------------------------------------------------------------------------

def make_zeros(n: int) -> List[float]:
    return [0.0] * n


def white_noise(n: int, rng: random.Random) -> List[float]:
    rand = rng.random
    return [rand() * 2.0 - 1.0 for _ in range(n)]


def pink_noise(n: int, rng: random.Random) -> List[float]:
    """Paul Kellet 7-pole pink noise approximation (~1/f spectral rolloff)."""
    rand = rng.random
    b0 = b1 = b2 = b3 = b4 = b5 = b6 = 0.0
    out = [0.0] * n
    for i in range(n):
        w = rand() * 2.0 - 1.0
        b0 = 0.99886 * b0 + w * 0.0555179
        b1 = 0.99332 * b1 + w * 0.0750759
        b2 = 0.96900 * b2 + w * 0.1538520
        b3 = 0.86650 * b3 + w * 0.3104856
        b4 = 0.55000 * b4 + w * 0.5329522
        b5 = -0.7616 * b5 - w * 0.0168980
        out[i] = (b0 + b1 + b2 + b3 + b4 + b5 + b6 + w * 0.5362) * 0.11
        b6 = w * 0.115926
    return out


def biquad_filter(
    buf: Sequence[float],
    mode: str,
    freq: float,
    q: float = 0.707,
    gain_db: float = 0.0,
    sr: int = SAMPLE_RATE,
) -> List[float]:
    """Direct Form II Transposed RBJ Audio EQ Cookbook biquad filter."""
    f = max(20.0, min(freq, sr * 0.45))
    q_val = max(0.25, q)
    w0 = TWO_PI * f / sr
    cos_w0 = math.cos(w0)
    sin_w0 = math.sin(w0)
    alpha = sin_w0 / (2.0 * q_val)

    if mode == "lp":
        b0 = (1.0 - cos_w0) * 0.5
        b1 = 1.0 - cos_w0
        b2 = b0
        a0 = 1.0 + alpha
        a1 = -2.0 * cos_w0
        a2 = 1.0 - alpha
    elif mode == "hp":
        b0 = (1.0 + cos_w0) * 0.5
        b1 = -(1.0 + cos_w0)
        b2 = b0
        a0 = 1.0 + alpha
        a1 = -2.0 * cos_w0
        a2 = 1.0 - alpha
    elif mode == "bp":
        b0 = alpha
        b1 = 0.0
        b2 = -alpha
        a0 = 1.0 + alpha
        a1 = -2.0 * cos_w0
        a2 = 1.0 - alpha
    elif mode == "peak":
        a_amp = 10.0 ** (gain_db / 40.0)
        b0 = 1.0 + alpha * a_amp
        b1 = -2.0 * cos_w0
        b2 = 1.0 - alpha * a_amp
        a0 = 1.0 + alpha / a_amp
        a1 = -2.0 * cos_w0
        a2 = 1.0 - alpha / a_amp
    else:
        raise ValueError(f"Unsupported biquad mode: {mode}")

    inv_a0 = 1.0 / a0
    b0 *= inv_a0
    b1 *= inv_a0
    b2 *= inv_a0
    a1 *= inv_a0
    a2 *= inv_a0

    n = len(buf)
    out = [0.0] * n
    z1 = 0.0
    z2 = 0.0
    for i in range(n):
        x = buf[i]
        y = b0 * x + z1
        z1 = b1 * x - a1 * y + z2
        z2 = b2 * x - a2 * y
        out[i] = y
    return out


def dc_block(buf: List[float], pole: float = 0.996, periodic: bool = False) -> List[float]:
    n = len(buf)
    if n == 0:
        return []
    out = [0.0] * n
    prev_x = 0.0
    prev_y = 0.0
    if periodic:
        # Warm up filter state over the end of the loop so sample 0 wraps seamlessly
        warmup = min(n, 4096)
        start = n - warmup
        for i in range(start, n):
            x = buf[i]
            y = x - prev_x + pole * prev_y
            prev_x = x
            prev_y = y
    for i in range(n):
        x = buf[i]
        y = x - prev_x + pole * prev_y
        prev_x = x
        prev_y = y
        out[i] = y
    return out


def add_damped_mode(
    buf: List[float],
    start_sec: float,
    freq: float,
    amp: float,
    tau_sec: float,
    attack_sec: float = 0.0015,
    phase: float = 0.0,
    sr: int = SAMPLE_RATE,
) -> None:
    """
    Adds an exponentially decaying sinusoid using a complex phasor recurrence
    (no trig/exp per sample after attack).
    """
    n = len(buf)
    start_idx = int(start_sec * sr)
    if start_idx >= n or amp == 0.0 or tau_sec <= 0.0:
        return
    if start_idx < 0:
        start_idx = 0

    dur_samples = min(n - start_idx, int(tau_sec * 7.5 * sr) + 16)
    w = TWO_PI * freq / sr
    decay = math.exp(-1.0 / max(1.0, tau_sec * sr))
    dr = decay * math.cos(w)
    di = decay * math.sin(w)

    c = amp * math.cos(phase)
    s = amp * math.sin(phase)

    atk_samples = max(1, int(attack_sec * sr))
    inv_atk = 1.0 / atk_samples

    end_idx = start_idx + dur_samples
    atk_end = min(end_idx, start_idx + atk_samples)

    idx = start_idx
    k = 0
    while idx < atk_end:
        env = k * inv_atk
        buf[idx] += s * env
        c_next = c * dr - s * di
        s = c * di + s * dr
        c = c_next
        idx += 1
        k += 1

    while idx < end_idx:
        buf[idx] += s
        c_next = c * dr - s * di
        s = c * di + s * dr
        c = c_next
        idx += 1


def add_pitch_sweep_thud(
    buf: List[float],
    start_sec: float,
    f_start: float,
    f_end: float,
    sweep_tau: float,
    amp: float,
    amp_tau: float,
    attack_sec: float = 0.002,
    harmonic2: float = 0.15,
    sr: int = SAMPLE_RATE,
) -> None:
    """Pitch-dropping low-end body punch (essential for concrete, wood, blasts)."""
    n = len(buf)
    start_idx = max(0, int(start_sec * sr))
    dur = min(n - start_idx, int(amp_tau * 7.0 * sr) + 16)
    if dur <= 0:
        return

    inv_sr = 1.0 / sr
    inv_sweep = 1.0 / max(1e-4, sweep_tau)
    inv_amp = 1.0 / max(1e-4, amp_tau)
    atk_n = max(1, int(attack_sec * sr))
    inv_atk = 1.0 / atk_n
    f_delta = f_start - f_end

    sin = math.sin
    exp = math.exp
    phase = 0.0
    for i in range(dur):
        t = i * inv_sr
        f = f_end + f_delta * exp(-t * inv_sweep)
        phase += TWO_PI * f * inv_sr
        env = amp * exp(-t * inv_amp)
        if i < atk_n:
            env *= i * inv_atk
        val = sin(phase)
        if harmonic2 != 0.0:
            val += harmonic2 * sin(phase * 2.0)
        buf[start_idx + i] += val * env


def add_filtered_noise_burst(
    buf: List[float],
    start_sec: float,
    dur_sec: float,
    amp: float,
    mode: str,
    freq: float,
    q: float,
    attack_sec: float,
    decay_tau: float,
    rng: random.Random,
    use_pink: bool = False,
    sr: int = SAMPLE_RATE,
) -> None:
    """Adds a shaped, filtered stochastic burst (grit, crack, crumble, snap)."""
    n = len(buf)
    start_idx = max(0, int(start_sec * sr))
    length = min(n - start_idx, int(dur_sec * sr))
    if length <= 4:
        return

    raw = pink_noise(length, rng) if use_pink else white_noise(length, rng)
    filtered = biquad_filter(raw, mode, freq, q, sr=sr)

    atk_n = max(1, int(attack_sec * sr))
    inv_atk = 1.0 / atk_n
    decay_step = math.exp(-1.0 / max(1.0, decay_tau * sr))
    env = amp

    for i in range(length):
        g = env * (i * inv_atk) if i < atk_n else env
        buf[start_idx + i] += filtered[i] * g
        env *= decay_step


def mix_into(dst: List[float], src: Sequence[float], gain: float = 1.0) -> None:
    n = min(len(dst), len(src))
    for i in range(n):
        dst[i] += src[i] * gain


def apply_fade(buf: List[float], fade_in_ms: float = 1.5, fade_out_ms: float = 15.0) -> None:
    n = len(buf)
    fi = min(n // 2, int(SAMPLE_RATE * fade_in_ms * 0.001))
    fo = min(n // 2, int(SAMPLE_RATE * fade_out_ms * 0.001))
    if fi > 1:
        inv_fi = 1.0 / fi
        for i in range(fi):
            buf[i] *= i * inv_fi
    if fo > 1:
        inv_fo = 1.0 / fo
        start = n - fo
        for i in range(fo):
            buf[start + i] *= 1.0 - (i + 1) * inv_fo


def make_seamless_loop(extended_buf: Sequence[float], loop_samples: int) -> List[float]:
    """
    Equal-power overlap-add loop fold: takes a buffer of length (loop_samples + fade)
    and folds the extra tail onto the head with cos/sin power-preserving crossfade,
    eliminating boundary clicks and RMS dips.
    """
    fade = len(extended_buf) - loop_samples
    if fade <= 16:
        return list(extended_buf[:loop_samples])

    out = list(extended_buf[:loop_samples])
    half_pi = math.pi * 0.5
    inv_fade = 1.0 / fade
    sin = math.sin
    cos = math.cos
    for i in range(fade):
        u = i * inv_fade
        w_head = sin(u * half_pi)
        w_tail = cos(u * half_pi)
        out[i] = out[i] * w_head + extended_buf[loop_samples + i] * w_tail
    return out


def master_polish(
    buf: List[float],
    drive: float = 1.15,
    target_peak: float = 0.90,
    is_loop: bool = False,
    fade_in_ms: float = 1.0,
    fade_out_ms: float = 18.0,
) -> List[float]:
    """DC-block, soft-saturate for warm punch, normalize cleanly, and guard edges."""
    clean = dc_block(buf, periodic=is_loop)
    if is_loop:
        # Run a second wrap-consistent pass of DC mean removal so loop stays centered.
        mean = sum(clean) / max(1, len(clean))
        clean = [x - mean for x in clean]

    peak_pre = max((abs(x) for x in clean), default=0.0)
    if peak_pre < 1e-9:
        return clean

    # Normalize into saturation stage so drive behaves consistently across sounds
    inv_pre = 1.0 / peak_pre
    tanh = math.tanh
    norm_tanh = 1.0 / tanh(drive) if drive > 0.05 else 1.0
    shaped = [tanh(x * inv_pre * drive) * norm_tanh * target_peak for x in clean]

    if not is_loop:
        apply_fade(shaped, fade_in_ms=fade_in_ms, fade_out_ms=fade_out_ms)

    # Final hard safety ceiling below 0 dBFS
    peak_post = max((abs(x) for x in shaped), default=0.0)
    if peak_post > 0.97:
        s = 0.96 / peak_post
        shaped = [x * s for x in shaped]
    return shaped


# ---------------------------------------------------------------------------
# Foley Synthesizers
# ---------------------------------------------------------------------------

def synth_wood_impact(variant: int) -> List[float]:
    """Resonant woody knock + hollow timber cavity + splinter fiber crack."""
    rng = random.Random(1000 + variant * 137)
    dur = 0.56 + variant * 0.04
    n = int(dur * SAMPLE_RATE)
    buf = make_zeros(n)

    pitch_mul = [0.94, 1.03, 1.12][variant]
    # 1. Woody body thump with slight compression pitch drop
    add_pitch_sweep_thud(
        buf, 0.0,
        f_start=230.0 * pitch_mul,
        f_end=132.0 * pitch_mul,
        sweep_tau=0.022,
        amp=0.68,
        amp_tau=0.052,
        attack_sec=0.0012,
        harmonic2=0.22,
    )

    # 2. Timber bar / panel modal resonances (slightly inharmonic wooden partials)
    modes = [
        (168.0, 0.45, 0.055),
        (355.0, 0.36, 0.038),
        (615.0, 0.25, 0.026),
        (980.0, 0.18, 0.019),
        (1460.0, 0.12, 0.013),
    ]
    for f_base, a, tau in modes:
        f = f_base * pitch_mul * rng.uniform(0.96, 1.04)
        add_damped_mode(buf, 0.0005, f, a, tau * rng.uniform(0.9, 1.15), 0.001, rng.uniform(0, TWO_PI))

    # 3. Hollow box cavity resonance
    add_filtered_noise_burst(
        buf, 0.0, 0.11, 0.85, "bp", 410.0 * pitch_mul, 3.2, 0.001, 0.028, rng, use_pink=True
    )

    # 4. Crisp fiber splinter cracks in the first 75 ms
    crack_count = 3 + variant % 2
    for c in range(crack_count):
        t_c = 0.001 + c * rng.uniform(0.011, 0.022)
        f_c = rng.uniform(2100.0, 4600.0)
        add_filtered_noise_burst(
            buf, t_c, 0.045, rng.uniform(0.45, 0.85), "bp", f_c, 2.0, 0.0004, rng.uniform(0.005, 0.011), rng
        )

    # 5. Secondary small wooden plank bounce / clatter
    for b in range(3):
        t_b = 0.095 + b * rng.uniform(0.055, 0.115)
        b_amp = rng.uniform(0.11, 0.22) * (0.72 ** b)
        b_pitch = pitch_mul * rng.uniform(1.15, 1.55)
        add_damped_mode(buf, t_b, 260.0 * b_pitch, b_amp, 0.024, 0.0008, rng.uniform(0, TWO_PI))
        add_damped_mode(buf, t_b, 690.0 * b_pitch, b_amp * 0.6, 0.015, 0.0008, rng.uniform(0, TWO_PI))
        add_filtered_noise_burst(buf, t_b, 0.03, b_amp * 1.4, "bp", 1700.0 * b_pitch, 2.4, 0.0005, 0.008, rng)

    return master_polish(buf, drive=1.25, target_peak=0.88, fade_in_ms=0.5, fade_out_ms=22.0)


def synth_brick_impact(variant: int) -> List[float]:
    """Dry gritty ceramic clack + dense clay knock + granular mortar crumble."""
    rng = random.Random(2000 + variant * 211)
    dur = 0.62 + variant * 0.04
    n = int(dur * SAMPLE_RATE)
    buf = make_zeros(n)

    pitch_mul = [0.95, 1.04, 1.13][variant]
    # 1. Dense masonry knock
    add_pitch_sweep_thud(
        buf, 0.0,
        f_start=185.0 * pitch_mul,
        f_end=98.0 * pitch_mul,
        sweep_tau=0.018,
        amp=0.55,
        amp_tau=0.038,
        attack_sec=0.0008,
        harmonic2=0.18,
    )

    # 2. Dry brittle ceramic/terracotta clack modes
    ceramic_modes = [
        (890.0, 0.36, 0.022),
        (1580.0, 0.34, 0.018),
        (2340.0, 0.26, 0.014),
        (3380.0, 0.18, 0.010),
    ]
    for f_base, a, tau in ceramic_modes:
        f = f_base * pitch_mul * rng.uniform(0.94, 1.06)
        add_damped_mode(buf, 0.0, f, a, tau, 0.0004, rng.uniform(0, TWO_PI))

    # 3. Sharp dry impact snap
    add_filtered_noise_burst(
        buf, 0.0, 0.06, 1.15, "bp", 2200.0 * pitch_mul, 1.4, 0.0004, 0.012, rng
    )
    add_filtered_noise_burst(
        buf, 0.004, 0.09, 0.72, "bp", 820.0 * pitch_mul, 1.8, 0.001, 0.024, rng, use_pink=True
    )

    # 4. Granular clay & mortar crumble cascade (26 crisp stone micro-grains)
    grain_count = 24 + variant * 3
    for g in range(grain_count):
        frac = g / grain_count
        t_g = 0.024 + (frac ** 1.35) * (dur - 0.14) + rng.uniform(-0.008, 0.012)
        t_g = max(0.012, t_g)
        amp_g = rng.uniform(0.09, 0.32) * ((1.0 - frac * 0.72) ** 1.1)
        f_g = rng.uniform(1150.0, 5200.0)
        tau_g = rng.uniform(0.0035, 0.013)
        add_filtered_noise_burst(buf, t_g, tau_g * 5.0 + 0.01, amp_g, "bp", f_g, rng.uniform(1.8, 3.8), 0.0004, tau_g, rng)
        if g % 4 == 0:
            # Occasional larger clay chip clink
            add_damped_mode(buf, t_g, rng.uniform(1100.0, 2900.0), amp_g * 0.35, 0.012, 0.0004, rng.uniform(0, TWO_PI))

    return master_polish(buf, drive=1.30, target_peak=0.89, fade_in_ms=0.4, fade_out_ms=25.0)


def synth_concrete_impact(variant: int) -> List[float]:
    """Heavy sub-bass slab thud + gritty mid crunch + tumbling rubble cascade."""
    rng = random.Random(3000 + variant * 179)
    dur = 0.82 + variant * 0.05
    n = int(dur * SAMPLE_RATE)
    buf = make_zeros(n)

    pitch_mul = [0.92, 1.0, 1.09][variant]
    # 1. Massive low-end slab thud
    add_pitch_sweep_thud(
        buf, 0.0,
        f_start=122.0 * pitch_mul,
        f_end=38.0 * pitch_mul,
        sweep_tau=0.068,
        amp=0.95,
        amp_tau=0.165,
        attack_sec=0.0018,
        harmonic2=0.28,
    )

    # 2. Sub rumble pressure bed
    add_filtered_noise_burst(
        buf, 0.0, 0.42, 1.10, "lp", 175.0 * pitch_mul, 0.9, 0.003, 0.135, rng, use_pink=True
    )

    # 3. Heavy concrete slab crunch (mid-range fracture crack)
    add_filtered_noise_burst(
        buf, 0.0, 0.18, 0.92, "bp", 540.0 * pitch_mul, 1.1, 0.001, 0.048, rng, use_pink=True
    )
    add_filtered_noise_burst(
        buf, 0.003, 0.09, 0.72, "bp", 1650.0 * pitch_mul, 1.4, 0.0005, 0.020, rng
    )

    # 4. Heavy stone chunk tumbles + gravel grit tail
    chunk_count = 32 + variant * 4
    for c in range(chunk_count):
        frac = c / chunk_count
        t_c = 0.042 + (frac ** 1.25) * (dur - 0.16) + rng.uniform(-0.01, 0.015)
        t_c = max(0.015, t_c)
        decay_env = (1.0 - frac * 0.78) ** 1.15
        if c % 5 == 0:
            # Heavier concrete chunk bounce
            add_pitch_sweep_thud(
                buf, t_c,
                f_start=rng.uniform(140.0, 220.0),
                f_end=rng.uniform(65.0, 95.0),
                sweep_tau=0.015,
                amp=rng.uniform(0.14, 0.28) * decay_env,
                amp_tau=0.032,
                attack_sec=0.0008,
                harmonic2=0.1,
            )
        f_grit = rng.uniform(420.0, 3400.0)
        tau_g = rng.uniform(0.006, 0.024)
        add_filtered_noise_burst(
            buf, t_c, tau_g * 5.0 + 0.015,
            rng.uniform(0.12, 0.38) * decay_env,
            "bp", f_grit, rng.uniform(1.3, 2.8), 0.0008, tau_g, rng, use_pink=(c % 2 == 0)
        )

    return master_polish(buf, drive=1.40, target_peak=0.92, fade_in_ms=0.6, fade_out_ms=30.0)


def synth_steel_impact(variant: int) -> List[float]:
    """Metallic inharmonic girder clang with shimmering beating ring + structural strike."""
    rng = random.Random(4000 + variant * 257)
    dur = 1.05 + variant * 0.07
    n = int(dur * SAMPLE_RATE)
    buf = make_zeros(n)

    base_f = [268.0, 312.0, 358.0][variant]
    # 1. Heavy structural strike thump + bright hammer attack transient
    add_pitch_sweep_thud(
        buf, 0.0,
        f_start=155.0,
        f_end=78.0,
        sweep_tau=0.022,
        amp=0.45,
        amp_tau=0.055,
        attack_sec=0.0008,
        harmonic2=0.25,
    )
    add_filtered_noise_burst(
        buf, 0.0, 0.04, 1.05, "hp", 2600.0, 0.9, 0.0003, 0.008, rng
    )
    add_filtered_noise_burst(
        buf, 0.0, 0.07, 0.65, "bp", 1250.0, 1.5, 0.0004, 0.015, rng
    )

    # 2. Inharmonic beam/plate eigenmodes with subtle detuned beating siblings
    ratios = [
        (1.00, 0.42, 0.34),
        (1.48, 0.36, 0.30),
        (2.11, 0.31, 0.27),
        (2.63, 0.25, 0.22),
        (3.24, 0.21, 0.18),
        (3.93, 0.16, 0.15),
        (4.76, 0.13, 0.12),
        (5.58, 0.10, 0.095),
        (6.47, 0.075, 0.075),
        (7.72, 0.055, 0.055),
    ]
    for r, a, tau in ratios:
        f1 = base_f * r * rng.uniform(0.985, 1.015)
        if f1 > 14000.0:
            continue
        ph = rng.uniform(0.0, TWO_PI)
        add_damped_mode(buf, 0.0, f1, a, tau, 0.0005, ph)
        # Beating doublet for authentic structural steel shimmer
        detune_hz = rng.uniform(1.8, 5.5) * (1.0 if rng.random() > 0.5 else -1.0)
        add_damped_mode(buf, 0.0, f1 + detune_hz, a * 0.55, tau * 0.92, 0.0006, rng.uniform(0.0, TWO_PI))

    # 3. Subtle secondary steel rattle clink
    t_clink = rng.uniform(0.11, 0.19)
    add_damped_mode(buf, t_clink, base_f * 3.12, 0.10, 0.08, 0.0005, rng.uniform(0, TWO_PI))
    add_damped_mode(buf, t_clink, base_f * 5.04, 0.08, 0.05, 0.0005, rng.uniform(0, TWO_PI))

    return master_polish(buf, drive=1.22, target_peak=0.89, fade_in_ms=0.4, fade_out_ms=35.0)


def synth_glass_shatter(variant: int) -> List[float]:
    """Sharp crystalline fracture snap + cascading high-frequency glass tinkles."""
    rng = random.Random(5000 + variant * 313)
    dur = 0.85 + variant * 0.06
    n = int(dur * SAMPLE_RATE)
    buf = make_zeros(n)

    # 1. Razor-sharp pane fracture snap
    add_filtered_noise_burst(buf, 0.0, 0.04, 1.25, "hp", 3200.0, 0.8, 0.0002, 0.006, rng)
    add_filtered_noise_burst(buf, 0.0, 0.08, 0.75, "bp", 1900.0, 1.4, 0.0003, 0.014, rng)
    add_filtered_noise_burst(buf, 0.008, 0.19, 0.42, "hp", 5800.0, 0.7, 0.002, 0.045, rng)

    # 2. Initial violent pane burst + cascading delicate shard tinkles
    shard_count = 46 + variant * 5
    for s in range(shard_count):
        frac = s / shard_count
        if s < 14:
            # Dense fracture burst in first 90 ms
            t_s = rng.uniform(0.002, 0.095)
            a_s = rng.uniform(0.14, 0.28)
        else:
            # Sparkling falling/bouncing shard cascade
            u = (s - 14) / max(1, shard_count - 14)
            t_s = 0.065 + (u ** 1.35) * (dur - 0.17) + rng.uniform(-0.015, 0.02)
            t_s = max(0.015, t_s)
            a_s = rng.uniform(0.07, 0.20) * (1.0 - 0.65 * u)

        f1 = rng.uniform(2850.0, 9600.0)
        f2 = min(14500.0, f1 * rng.uniform(1.31, 1.92))
        tau_s = rng.uniform(0.014, 0.052)
        add_damped_mode(buf, t_s, f1, a_s, tau_s, 0.0003, rng.uniform(0.0, TWO_PI))
        add_damped_mode(buf, t_s, f2, a_s * 0.62, tau_s * 0.72, 0.0003, rng.uniform(0.0, TWO_PI))
        if s % 3 == 0:
            add_filtered_noise_burst(buf, t_s, 0.015, a_s * 0.85, "hp", 5200.0, 1.0, 0.0002, 0.003, rng)

    return master_polish(buf, drive=1.12, target_peak=0.87, fade_in_ms=0.3, fade_out_ms=28.0)


def synth_blast_heavy(variant: int) -> List[float]:
    """Punchy sub-bass shockwave + crackling combustion roar + architectural debris tail."""
    rng = random.Random(6000 + variant * 409)
    dur = 2.15 + variant * 0.15
    n = int(dur * SAMPLE_RATE)
    buf = make_zeros(n)

    pitch_mul = 0.94 if variant == 0 else 1.05

    # 1. Violent supersonic shock front (0-35 ms)
    add_filtered_noise_burst(buf, 0.0, 0.06, 1.55, "bp", 1400.0 * pitch_mul, 0.6, 0.0002, 0.014, rng)
    add_filtered_noise_burst(buf, 0.0, 0.03, 1.20, "hp", 2800.0, 0.7, 0.0002, 0.007, rng)

    # 2. Deep visceral sub-bass shockwave drop
    add_pitch_sweep_thud(
        buf, 0.0,
        f_start=138.0 * pitch_mul,
        f_end=27.0 * pitch_mul,
        sweep_tau=0.145,
        amp=1.35,
        amp_tau=0.46,
        attack_sec=0.0012,
        harmonic2=0.32,
    )
    add_pitch_sweep_thud(
        buf, 0.018,
        f_start=72.0 * pitch_mul,
        f_end=24.0 * pitch_mul,
        sweep_tau=0.22,
        amp=0.75,
        amp_tau=0.62,
        attack_sec=0.006,
        harmonic2=0.18,
    )

    # 3. Roaring fireball & shockwave rumble bed (pink noise shaped into low + mid layers)
    roar_raw = pink_noise(n, rng)
    roar_low = biquad_filter(roar_raw, "lp", 230.0 * pitch_mul, 0.85)
    roar_mid = biquad_filter(roar_raw, "bp", 680.0 * pitch_mul, 0.75)

    inv_sr = 1.0 / SAMPLE_RATE
    exp = math.exp
    sin = math.sin
    p1 = rng.uniform(0, TWO_PI)
    p2 = rng.uniform(0, TWO_PI)
    for i in range(n):
        t = i * inv_sr
        atk = min(1.0, t / 0.008)
        # Billowing modulation gives authentic thunderous blast roll
        billow = 0.78 + 0.22 * sin(TWO_PI * 5.2 * t + p1) + 0.14 * sin(TWO_PI * 11.7 * t + p2)
        env_low = atk * exp(-t / 0.56) * billow
        env_mid = atk * exp(-t / 0.34) * (0.75 + 0.25 * billow)
        buf[i] += roar_low[i] * env_low * 1.45 + roar_mid[i] * env_mid * 0.95

    # 4. Pressure crackle bursts inside the roar (0.04s - 0.95s)
    for k in range(28):
        t_k = 0.025 + (k / 28.0) ** 1.3 * 0.95 + rng.uniform(-0.01, 0.015)
        t_k = max(0.01, t_k)
        env_k = math.exp(-t_k / 0.45)
        add_filtered_noise_burst(
            buf, t_k, 0.05, rng.uniform(0.30, 0.75) * env_k,
            "bp", rng.uniform(900.0, 3800.0), rng.uniform(1.2, 2.5),
            0.0005, rng.uniform(0.006, 0.018), rng
        )

    # 5. Falling masonry/debris scatter tail (0.28s - end)
    debris_count = 36
    for d in range(debris_count):
        u = d / debris_count
        t_d = 0.26 + (u ** 1.15) * (dur - 0.42) + rng.uniform(-0.02, 0.03)
        t_d = max(0.20, t_d)
        a_d = rng.uniform(0.08, 0.28) * (1.0 - 0.72 * u)
        add_filtered_noise_burst(
            buf, t_d, 0.05, a_d,
            "bp", rng.uniform(480.0, 3200.0), rng.uniform(1.4, 3.0),
            0.0006, rng.uniform(0.006, 0.020), rng, use_pink=(d % 2 == 0)
        )
        if d % 6 == 0:
            add_pitch_sweep_thud(
                buf, t_d, 155.0, 62.0, 0.018, a_d * 0.65, 0.036, 0.001, 0.1
            )

    return master_polish(buf, drive=1.65, target_peak=0.95, fade_in_ms=0.4, fade_out_ms=65.0)


def synth_c4_beep() -> List[float]:
    """Crisp tactical armed piezo chirp with tiny relay click."""
    rng = random.Random(7001)
    dur = 0.16
    n = int(dur * SAMPLE_RATE)
    buf = make_zeros(n)

    # Tiny tactile switch click on onset
    add_filtered_noise_burst(buf, 0.0, 0.012, 0.35, "bp", 3800.0, 2.2, 0.0002, 0.002, rng)

    # Crisp dual-harmonic piezo tone (~2720 Hz + subtle 2nd harmonic)
    inv_sr = 1.0 / SAMPLE_RATE
    sin = math.sin
    f0 = 2720.0
    for i in range(n):
        t = i * inv_sr
        if t < 0.0025:
            env = t / 0.0025
        elif t < 0.072:
            env = 1.0
        else:
            env = math.exp(-(t - 0.072) / 0.016)
        tone = sin(TWO_PI * f0 * t) + 0.16 * sin(TWO_PI * (f0 * 2.0) * t) + 0.06 * sin(TWO_PI * (f0 * 3.0) * t)
        buf[i] += tone * env * 0.72

    return master_polish(buf, drive=1.08, target_peak=0.80, fade_in_ms=0.5, fade_out_ms=10.0)


def synth_build_snap() -> List[float]:
    """Crisp tactile architectural thock when snapping a building piece into grid."""
    rng = random.Random(7002)
    dur = 0.145
    n = int(dur * SAMPLE_RATE)
    buf = make_zeros(n)

    # Deep satisfying wooden/mechanical thock body
    add_pitch_sweep_thud(
        buf, 0.0,
        f_start=310.0,
        f_end=150.0,
        sweep_tau=0.014,
        amp=0.82,
        amp_tau=0.028,
        attack_sec=0.0007,
        harmonic2=0.14,
    )
    # Crisp mechanical detent click
    add_damped_mode(buf, 0.0, 920.0, 0.24, 0.012, 0.0004, 0.0)
    add_damped_mode(buf, 0.0, 2150.0, 0.16, 0.007, 0.0003, 0.4)
    add_filtered_noise_burst(buf, 0.0, 0.02, 0.55, "bp", 2600.0, 2.0, 0.0003, 0.004, rng)

    return master_polish(buf, drive=1.18, target_peak=0.84, fade_in_ms=0.3, fade_out_ms=12.0)


def synth_build_overload() -> List[float]:
    """Structural stress warning groan culminating in a crisp overload fracture snap."""
    rng = random.Random(7003)
    dur = 0.88
    n = int(dur * SAMPLE_RATE)
    buf = make_zeros(n)

    # 1. Straining structural groan (0.0s - 0.48s) using stick-slip harmonic buzz
    groan_len = int(0.52 * SAMPLE_RATE)
    groan = [0.0] * groan_len
    inv_sr = 1.0 / SAMPLE_RATE
    phase = 0.0
    sin = math.sin
    for i in range(groan_len):
        t = i * inv_sr
        # Pitch strains upward with irregular stick-slip jitter
        f = 78.0 + 52.0 * (t / 0.52) ** 1.3 + 9.0 * sin(TWO_PI * 19.0 * t)
        phase += TWO_PI * f * inv_sr
        # Saw-like harmonic series for wood/steel friction groan
        saw = (
            sin(phase)
            + 0.65 * sin(2.0 * phase)
            + 0.45 * sin(3.0 * phase)
            + 0.30 * sin(4.0 * phase)
            + 0.20 * sin(5.0 * phase)
        )
        stick_slip = 0.65 + 0.35 * sin(TWO_PI * 14.5 * t) * sin(TWO_PI * 5.2 * t)
        env = min(1.0, t / 0.05) * (1.0 if t < 0.42 else max(0.0, 1.0 - (t - 0.42) / 0.10))
        groan[i] = saw * stick_slip * env

    # Shape groan through dual woody/metallic structural formants
    g1 = biquad_filter(groan, "bp", 260.0, 2.8)
    g2 = biquad_filter(groan, "bp", 680.0, 3.2)
    for i in range(groan_len):
        buf[i] += g1[i] * 0.72 + g2[i] * 0.45

    # 2. Sharp overload fracture snap at 0.40s
    snap_t = 0.40
    add_pitch_sweep_thud(buf, snap_t, 165.0, 52.0, 0.045, 0.92, 0.11, 0.001, 0.22)
    add_filtered_noise_burst(buf, snap_t, 0.08, 1.25, "bp", 2200.0, 1.5, 0.0004, 0.015, rng)
    add_filtered_noise_burst(buf, snap_t + 0.015, 0.14, 0.85, "bp", 780.0, 1.4, 0.001, 0.038, rng, use_pink=True)

    # 3. Trailing collapse debris crackles
    for k in range(14):
        tk = snap_t + 0.04 + k * rng.uniform(0.022, 0.036)
        if tk < dur - 0.05:
            add_filtered_noise_burst(
                buf, tk, 0.04, rng.uniform(0.14, 0.35) * (1.0 - k / 16.0),
                "bp", rng.uniform(900.0, 3600.0), 2.0, 0.0005, 0.010, rng
            )

    return master_polish(buf, drive=1.35, target_peak=0.90, fade_in_ms=2.0, fade_out_ms=30.0)


def synth_ui_click() -> List[float]:
    """Minimalist, refined studio UI tactile click."""
    rng = random.Random(7004)
    dur = 0.065
    n = int(dur * SAMPLE_RATE)
    buf = make_zeros(n)

    add_damped_mode(buf, 0.0, 1520.0, 0.55, 0.0075, 0.0003, 0.0)
    add_damped_mode(buf, 0.0, 3250.0, 0.28, 0.0045, 0.0002, 0.5)
    add_pitch_sweep_thud(buf, 0.0, 520.0, 260.0, 0.006, 0.38, 0.009, 0.0003, 0.0)
    add_filtered_noise_burst(buf, 0.0, 0.010, 0.32, "bp", 4200.0, 1.8, 0.0002, 0.0022, rng)

    return master_polish(buf, drive=1.05, target_peak=0.72, fade_in_ms=0.2, fade_out_ms=6.0)


def synth_fuel_skitter() -> List[float]:
    """Pressurized ruptured gas tank jetting hiss + frantic valve whistle + metal bounces."""
    rng = random.Random(7005)
    dur = 1.55
    n = int(dur * SAMPLE_RATE)
    buf = make_zeros(n)

    raw_w = white_noise(n, rng)
    raw_p = pink_noise(n, rng)
    jet_hi = biquad_filter(raw_w, "hp", 2400.0, 0.75)
    jet_mid = biquad_filter(raw_p, "bp", 1550.0, 1.2)
    jet_low = biquad_filter(raw_p, "bp", 420.0, 1.0)

    inv_sr = 1.0 / SAMPLE_RATE
    sin = math.sin
    whistle_phase = 0.0
    for i in range(n):
        t = i * inv_sr
        # Fast onset burst, rising pressurized panic, tapering slightly right before boom
        atk = min(1.0, t / 0.035)
        tail = 1.0 if t < 1.38 else max(0.0, 1.0 - (t - 1.38) / 0.17)
        sputter = 0.72 + 0.28 * sin(TWO_PI * 19.5 * t) * sin(TWO_PI * 6.3 * t + 0.7)
        thrust_swell = 0.85 + 0.25 * (t / dur)
        env = atk * tail * sputter * thrust_swell

        # High-pressure nozzle whistle sweeping erratically
        f_w = 2450.0 + 480.0 * sin(TWO_PI * 4.2 * t) + 190.0 * sin(TWO_PI * 13.7 * t)
        whistle_phase += TWO_PI * f_w * inv_sr
        whistle = 0.14 * sin(whistle_phase) * (0.6 + 0.4 * sin(TWO_PI * 8.5 * t))

        buf[i] += (jet_hi[i] * 0.78 + jet_mid[i] * 0.65 + jet_low[i] * 0.42 + whistle) * env

    # Metallic pressurized cylinder skitter clanks against concrete floor
    for c in range(9):
        t_c = 0.08 + c * rng.uniform(0.11, 0.18)
        if t_c >= dur - 0.10:
            break
        base_f = rng.uniform(440.0, 620.0)
        a_c = rng.uniform(0.10, 0.22)
        add_damped_mode(buf, t_c, base_f, a_c, 0.045, 0.0005, rng.uniform(0, TWO_PI))
        add_damped_mode(buf, t_c, base_f * 1.78, a_c * 0.7, 0.032, 0.0005, rng.uniform(0, TWO_PI))
        add_damped_mode(buf, t_c, base_f * 2.91, a_c * 0.5, 0.022, 0.0005, rng.uniform(0, TWO_PI))

    return master_polish(buf, drive=1.28, target_peak=0.88, fade_in_ms=4.0, fade_out_ms=35.0)


# ---------------------------------------------------------------------------
# Seamless Continuous Loops
# ---------------------------------------------------------------------------

def synth_creak_loop() -> List[float]:
    """Seamless wood & steel structural tension groan loop for God-Hand pull."""
    rng = random.Random(8001)
    loop_dur = 2.40
    fade_dur = 0.55
    loop_n = int(loop_dur * SAMPLE_RATE)
    ext_n = loop_n + int(fade_dur * SAMPLE_RATE)

    inv_sr = 1.0 / SAMPLE_RATE
    sin = math.sin

    # Periodic stick-slip tension pulse train (exact integer cycles over loop_dur)
    lfo_f1 = 2.0 / loop_dur  # 2 slow strain swells per loop
    lfo_f2 = 5.0 / loop_dur
    raw = [0.0] * ext_n
    phase = 0.0
    for i in range(ext_n):
        t = i * inv_sr
        # Stick-slip micro-creak rate modulates organically
        f = 62.0 + 18.0 * sin(TWO_PI * lfo_f1 * t) + 7.0 * sin(TWO_PI * lfo_f2 * t + 1.1)
        phase += TWO_PI * f * inv_sr
        # Sharp stick-slip pulse with rich upper harmonics
        s = (
            sin(phase)
            + 0.72 * sin(2.0 * phase)
            + 0.52 * sin(3.0 * phase)
            + 0.38 * sin(4.0 * phase)
            + 0.25 * sin(5.0 * phase)
            + 0.16 * sin(7.0 * phase)
        )
        # Friction micro-chatter envelope
        chatter = 0.58 + 0.26 * sin(TWO_PI * (17.0 / loop_dur) * t) + 0.16 * sin(TWO_PI * (29.0 / loop_dur) * t + 0.4)
        raw[i] = s * chatter

    # Wood + steel structural body formants
    f_wood = biquad_filter(raw, "bp", 225.0, 3.0)
    f_mid = biquad_filter(raw, "bp", 540.0, 3.4)
    f_metal = biquad_filter(raw, "bp", 1240.0, 4.2)

    buf = make_zeros(ext_n)
    mix_into(buf, f_wood, 0.75)
    mix_into(buf, f_mid, 0.52)
    mix_into(buf, f_metal, 0.30)

    # Subtle fiber-stress micro-ticks scattered evenly
    for k in range(38):
        tk = rng.uniform(0.05, loop_dur + fade_dur - 0.06)
        add_filtered_noise_burst(
            buf, tk, 0.025, rng.uniform(0.10, 0.26),
            "bp", rng.uniform(1400.0, 4200.0), 2.8, 0.0004, rng.uniform(0.003, 0.009), rng
        )

    looped = make_seamless_loop(buf, loop_n)
    return master_polish(looped, drive=1.22, target_peak=0.82, is_loop=True)


def synth_fire_roar_loop() -> List[float]:
    """Seamless crackling blaze: warm convective flame roar + leaping mid flames + ember pops."""
    rng = random.Random(8002)
    loop_dur = 2.80
    fade_dur = 0.65
    loop_n = int(loop_dur * SAMPLE_RATE)
    ext_n = loop_n + int(fade_dur * SAMPLE_RATE)

    p_noise = pink_noise(ext_n, rng)
    w_noise = white_noise(ext_n, rng)

    low_roar = biquad_filter(p_noise, "lp", 210.0, 0.8)
    mid_flame = biquad_filter(p_noise, "bp", 520.0, 0.9)
    air_lick = biquad_filter(w_noise, "bp", 1750.0, 0.85)

    inv_sr = 1.0 / SAMPLE_RATE
    sin = math.sin
    buf = make_zeros(ext_n)
    for i in range(ext_n):
        t = i * inv_sr
        # Convective flame billowing
        b_low = 0.78 + 0.14 * sin(TWO_PI * (3.0 / loop_dur) * t) + 0.08 * sin(TWO_PI * (7.0 / loop_dur) * t + 1.2)
        b_mid = 0.72 + 0.18 * sin(TWO_PI * (5.0 / loop_dur) * t + 0.6) + 0.10 * sin(TWO_PI * (11.0 / loop_dur) * t)
        b_air = 0.65 + 0.25 * sin(TWO_PI * (9.0 / loop_dur) * t + 2.1)
        buf[i] = low_roar[i] * b_low * 1.35 + mid_flame[i] * b_mid * 0.82 + air_lick[i] * b_air * 0.22

    # Organic wood-ember crackles & sparks across the entire extended bed
    crackle_count = 75
    for _ in range(crackle_count):
        tk = rng.uniform(0.02, loop_dur + fade_dur - 0.04)
        a_k = rng.uniform(0.14, 0.55)
        f_k = rng.uniform(2200.0, 7400.0)
        add_filtered_noise_burst(
            buf, tk, 0.018, a_k, "bp", f_k, rng.uniform(1.6, 3.2),
            0.0002, rng.uniform(0.0018, 0.0055), rng
        )

    looped = make_seamless_loop(buf, loop_n)
    return master_polish(looped, drive=1.25, target_peak=0.85, is_loop=True)


def synth_water_hose_loop() -> List[float]:
    """Seamless pressurized turbulent fire-hose spray + hydraulic rush + splash bubbles."""
    rng = random.Random(8003)
    loop_dur = 2.40
    fade_dur = 0.55
    loop_n = int(loop_dur * SAMPLE_RATE)
    ext_n = loop_n + int(fade_dur * SAMPLE_RATE)

    p_noise = pink_noise(ext_n, rng)
    w_noise = white_noise(ext_n, rng)

    pipe_low = biquad_filter(p_noise, "bp", 260.0, 0.9)
    jet_body = biquad_filter(p_noise, "bp", 1250.0, 0.75)
    spray_mist = biquad_filter(w_noise, "hp", 3400.0, 0.75)

    inv_sr = 1.0 / SAMPLE_RATE
    sin = math.sin
    buf = make_zeros(ext_n)
    for i in range(ext_n):
        t = i * inv_sr
        turb1 = 0.82 + 0.12 * sin(TWO_PI * (4.0 / loop_dur) * t) + 0.06 * sin(TWO_PI * (13.0 / loop_dur) * t + 0.8)
        turb2 = 0.80 + 0.14 * sin(TWO_PI * (7.0 / loop_dur) * t + 1.5) + 0.06 * sin(TWO_PI * (19.0 / loop_dur) * t)
        buf[i] = pipe_low[i] * turb1 * 0.72 + jet_body[i] * turb2 * 1.15 + spray_mist[i] * turb1 * 0.42

    # Turbulent liquid bubble/droplet upward-chirp blips
    for _ in range(55):
        tb = rng.uniform(0.02, loop_dur + fade_dur - 0.05)
        f_start = rng.uniform(480.0, 1450.0)
        # Bubble pops chirp slightly upward in frequency
        add_pitch_sweep_thud(
            buf, tb,
            f_start=f_start * 0.78,
            f_end=f_start * 1.32,
            sweep_tau=0.012,
            amp=rng.uniform(0.035, 0.085),
            amp_tau=0.014,
            attack_sec=0.002,
            harmonic2=0.0,
        )

    looped = make_seamless_loop(buf, loop_n)
    return master_polish(looped, drive=1.18, target_peak=0.84, is_loop=True)


def synth_steam_hiss_loop() -> List[float]:
    """Seamless sizzling hot vapor hiss + subtle boiling water-on-ember sputter."""
    rng = random.Random(8004)
    loop_dur = 2.20
    fade_dur = 0.50
    loop_n = int(loop_dur * SAMPLE_RATE)
    ext_n = loop_n + int(fade_dur * SAMPLE_RATE)

    w_noise = white_noise(ext_n, rng)
    p_noise = pink_noise(ext_n, rng)

    vapor_air = biquad_filter(w_noise, "hp", 2200.0, 0.7)
    sizzle_mid = biquad_filter(w_noise, "bp", 4800.0, 1.3)
    plume_body = biquad_filter(p_noise, "bp", 1350.0, 1.0)

    inv_sr = 1.0 / SAMPLE_RATE
    sin = math.sin
    buf = make_zeros(ext_n)
    for i in range(ext_n):
        t = i * inv_sr
        swell = 0.80 + 0.14 * sin(TWO_PI * (3.0 / loop_dur) * t) + 0.06 * sin(TWO_PI * (8.0 / loop_dur) * t + 0.9)
        buf[i] = (vapor_air[i] * 0.58 + sizzle_mid[i] * 0.48 + plume_body[i] * 0.36) * swell

    # Sizzling micro-spatter droplets hitting hot surface
    for _ in range(95):
        ts = rng.uniform(0.02, loop_dur + fade_dur - 0.03)
        add_filtered_noise_burst(
            buf, ts, 0.014, rng.uniform(0.08, 0.26),
            "hp", rng.uniform(3600.0, 8200.0), 1.2,
            0.0002, rng.uniform(0.0015, 0.0045), rng
        )

    looped = make_seamless_loop(buf, loop_n)
    return master_polish(looped, drive=1.12, target_peak=0.82, is_loop=True)


def synth_rewind_sweep_loop() -> List[float]:
    """Seamless filtered hypnotic reverse-time whoosh with ethereal harmonic tape-rewind shimmer."""
    rng = random.Random(8005)
    loop_dur = 2.40
    fade_dur = 0.60
    loop_n = int(loop_dur * SAMPLE_RATE)
    ext_n = loop_n + int(fade_dur * SAMPLE_RATE)

    inv_sr = 1.0 / SAMPLE_RATE
    sin = math.sin
    cos = math.cos
    exp = math.exp

    # 1. Dual staggered reverse-envelope filtered whooshes (2 cycles per loop, half-cycle offset)
    p_noise = pink_noise(ext_n, rng)
    band_lo = biquad_filter(p_noise, "bp", 380.0, 1.8)
    band_mid = biquad_filter(p_noise, "bp", 960.0, 2.2)
    band_hi = biquad_filter(p_noise, "bp", 2300.0, 2.4)

    cycle_dur = loop_dur / 3.0  # Exact 3 hypnotic reverse swells per loop
    buf = make_zeros(ext_n)

    # Harmonic ethereal fifth/octave chord frequencies rounded to integer cycles over loop_dur
    # so phase is 100% continuous across the loop seam!
    def quantize_freq(f_target: float) -> float:
        return round(f_target * loop_dur) / loop_dur

    harmonics = [
        (quantize_freq(185.0), 0.16),
        (quantize_freq(277.5), 0.13),
        (quantize_freq(370.0), 0.11),
        (quantize_freq(555.0), 0.08),
        (quantize_freq(740.0), 0.05),
    ]

    for i in range(ext_n):
        t = i * inv_sr
        # Two staggered reverse-suction envelopes (slow exponential rise -> crisp soft-reset)
        u1 = (t % cycle_dur) / cycle_dur
        u2 = ((t + cycle_dur * 0.5) % cycle_dur) / cycle_dur

        # Smooth reverse-suction shape: ramps smoothly up, drops gently at end (no click)
        rev1 = (u1 ** 2.2) * (1.0 - max(0.0, (u1 - 0.90) / 0.10))
        rev2 = (u2 ** 2.2) * (1.0 - max(0.0, (u2 - 0.90) / 0.10))

        # Sweeping spectral emphasis: low -> mid -> bright reverse whoosh
        whoosh1 = rev1 * (
            band_lo[i] * (1.0 - u1) * 1.15
            + band_mid[i] * sin(math.pi * u1) * 1.05
            + band_hi[i] * (u1 ** 1.4) * 0.95
        )
        whoosh2 = rev2 * (
            band_lo[i] * (1.0 - u2) * 1.05
            + band_mid[i] * sin(math.pi * u2) * 0.95
            + band_hi[i] * (u2 ** 1.4) * 0.85
        )

        # Ethereal reverse-tape harmonic bed with subtle upward pitch shimmer
        shimmer = 0.0
        mod = 0.55 + 0.45 * (rev1 * 0.65 + rev2 * 0.65)
        for f_h, a_h in harmonics:
            shimmer += a_h * sin(TWO_PI * f_h * t + 0.35 * sin(TWO_PI * (3.0 / loop_dur) * t))

        buf[i] = (whoosh1 + whoosh2) * 0.92 + shimmer * mod * 0.55

    looped = make_seamless_loop(buf, loop_n)
    return master_polish(looped, drive=1.15, target_peak=0.83, is_loop=True)


# ---------------------------------------------------------------------------
# WAV Serialization & Automated Verification
# ---------------------------------------------------------------------------

def write_wav_mono_16bit(path: Path, samples: Sequence[float], sr: int = SAMPLE_RATE) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    pcm = array.array("h")
    append = pcm.append
    for x in samples:
        v = int(round(max(-1.0, min(1.0, x)) * 32767.0))
        if v > 32767:
            v = 32767
        elif v < -32768:
            v = -32768
        append(v)

    if sys.byteorder != "little":
        pcm.byteswap()

    with wave.open(str(path), "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(sr)
        wf.writeframes(pcm.tobytes())


def verify_wav(path: Path, is_loop: bool) -> Tuple[int, float, float, float, float]:
    """Re-reads WAV from disk and returns (frames, duration_s, peak, rms, seam_jump)."""
    with wave.open(str(path), "rb") as wf:
        assert wf.getnchannels() == 1, f"{path.name}: expected mono"
        assert wf.getsampwidth() == 2, f"{path.name}: expected 16-bit PCM"
        assert wf.getframerate() == SAMPLE_RATE, f"{path.name}: expected {SAMPLE_RATE} Hz"
        n_frames = wf.getnframes()
        assert n_frames > 0, f"{path.name}: empty WAV"
        raw = wf.readframes(n_frames)

    pcm = array.array("h")
    pcm.frombytes(raw)
    if sys.byteorder != "little":
        pcm.byteswap()

    inv = 1.0 / 32768.0
    peak = 0.0
    sq_sum = 0.0
    for s in pcm:
        f = s * inv
        af = abs(f)
        if af > peak:
            peak = af
        sq_sum += f * f
    rms = math.sqrt(sq_sum / n_frames)
    seam_ratio = 0.0
    if is_loop and n_frames > 2:
        seam_jump = abs((pcm[-1] - pcm[0]) * inv)
        avg_step = sum(abs(pcm[i] - pcm[i - 1]) for i in range(1, min(n_frames, 8000))) * inv / min(n_frames - 1, 7999)
        seam_ratio = seam_jump / max(1e-5, avg_step)
        assert seam_ratio < 5.0, f"{path.name}: loop seam discontinuity detected (ratio={seam_ratio:.2f})"
    assert peak > 0.15, f"{path.name}: audio too quiet (peak={peak:.4f})"
    assert rms > 0.005, f"{path.name}: RMS suspiciously low (rms={rms:.5f})"
    return n_frames, n_frames / SAMPLE_RATE, peak, rms, seam_ratio


def build_manifest() -> List[Tuple[str, bool, Callable[[], List[float]]]]:
    manifest: List[Tuple[str, bool, Callable[[], List[float]]]] = []
    for i in range(3):
        manifest.append((f"wood_impact_{i}.wav", False, lambda v=i: synth_wood_impact(v)))
    for i in range(3):
        manifest.append((f"brick_impact_{i}.wav", False, lambda v=i: synth_brick_impact(v)))
    for i in range(3):
        manifest.append((f"concrete_impact_{i}.wav", False, lambda v=i: synth_concrete_impact(v)))
    for i in range(3):
        manifest.append((f"steel_impact_{i}.wav", False, lambda v=i: synth_steel_impact(v)))
    for i in range(3):
        manifest.append((f"glass_shatter_{i}.wav", False, lambda v=i: synth_glass_shatter(v)))
    for i in range(2):
        manifest.append((f"blast_heavy_{i}.wav", False, lambda v=i: synth_blast_heavy(v)))

    manifest.extend([
        ("c4_beep.wav", False, synth_c4_beep),
        ("build_snap.wav", False, synth_build_snap),
        ("build_overload.wav", False, synth_build_overload),
        ("ui_click.wav", False, synth_ui_click),
        ("fuel_skitter.wav", False, synth_fuel_skitter),
        ("creak_loop.wav", True, synth_creak_loop),
        ("fire_roar_loop.wav", True, synth_fire_roar_loop),
        ("water_hose_loop.wav", True, synth_water_hose_loop),
        ("steam_hiss_loop.wav", True, synth_steam_hiss_loop),
        ("rewind_sweep_loop.wav", True, synth_rewind_sweep_loop),
    ])
    return manifest


def main() -> int:
    parser = argparse.ArgumentParser(description="Generate procedural 16-bit 44.1 kHz mono foley WAV banks.")
    default_out = Path(__file__).resolve().parent.parent / "assets" / "audio"
    parser.add_argument("--output-dir", type=Path, default=default_out, help="Output directory for WAV files.")
    args = parser.parse_args()

    out_dir: Path = args.output_dir
    out_dir.mkdir(parents=True, exist_ok=True)

    t0 = time.perf_counter()
    manifest = build_manifest()
    total_bytes = 0

    print(f"[generate_foley_audio] Synthesizing {len(manifest)} 16-bit 44.1 kHz mono WAV files into {out_dir}...")
    for filename, is_loop, synth_fn in manifest:
        samples = synth_fn()
        out_path = out_dir / filename
        write_wav_mono_16bit(out_path, samples, SAMPLE_RATE)
        frames, dur_s, peak, rms, seam = verify_wav(out_path, is_loop)
        size = out_path.stat().st_size
        total_bytes += size
        tag = f"loop seam_ratio={seam:.2f}x" if is_loop else "one-shot"
        print(
            f"  OK  {filename:<24s}  {dur_s:5.2f}s  {size/1024:6.1f} KB  "
            f"peak={peak:.2f}  rms={rms:.3f}  ({tag})"
        )

    elapsed = time.perf_counter() - t0
    print(
        f"[generate_foley_audio] Generated & verified {len(manifest)} WAV files "
        f"({total_bytes / 1024:.1f} KB total) in {elapsed:.2f}s."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
