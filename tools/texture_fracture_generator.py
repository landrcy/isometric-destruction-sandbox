#!/usr/bin/env python3
"""
Wave 8 Phase B: True Texture-Driven Per-Material Fracture Generator
===================================================================
Reads pixel-extracted texture seam coordinates from `data/texture_fracture_patterns.json`
(matching `arch_pbr_slice.gdshader` canonical 2.0m triplanar mapping:
  u = (local_x + 1.0) / 2.0  <=>  local_x = u * 2.0 - 1.0
  v = 1.0 - (local_z / 2.0)  <=>  local_z = (1.0 - v) * 2.0
) and generates material-specific watertight fracture GLBs:
  `assets/meshes/fractured/<piece>_<material>_frac_{a,b}.glb`

Five physically & visually authentic texture-aligned cleavage engines matching
`ref_texture_fracture_sheet`:
  1. `brick`    — Exact 16-course stair-stepped zigzag mortar cleavage + 4-5 loose whole/half bricks!
  2. `wood`     — Exact 20-plank horizontal clapboard seam splits + 5:1 fibrous jagged grain splinters!
  3. `concrete` — Formwork seam & tie-rod weak-point angular spalling wedges + cross-tied bent `Rebar`!
  4. `steel`    — Riveted panel-seam shear + ductile outward-flared/buckled flange lips + sheared rivets!
  5. `glass`    — Exact 14-spoke spiderweb radial cleavage + concentric impact ring triangular daggers!

Usage:
  blender --background --python-exit-code 1 --python tools/texture_fracture_generator.py
  blender --background --python-exit-code 1 --python tools/texture_fracture_generator.py -- --material brick --piece wall
"""

from __future__ import annotations

import argparse
import json
import math
import random
import sys
from collections import deque
from pathlib import Path
from typing import Dict, List, Optional, Sequence, Set, Tuple

import bpy
import bmesh
from mathutils import Vector

# Import shared BMesh, material, rebar, and GLB utilities from blender_fracture_forge.py
SCRIPT_DIR = Path(__file__).resolve().parent
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

import blender_fracture_forge as forge


# ==============================================================================
# Per-Material Piece Matrix (Exact Wave 8 Track 2 Phase B Coverage)
# ==============================================================================

MATERIAL_PIECE_MATRIX: Dict[str, List[str]] = {
    "brick": ["wall", "window_wall", "door_wall", "pillar"],
    "wood": ["wall", "window_wall", "door_wall", "pillar", "floor_slab", "beam", "sloped_roof", "stairs"],
    "concrete": ["wall", "window_wall", "door_wall", "pillar", "floor_slab", "road_deck", "beam", "stairs", "support_brace"],
    "steel": ["wall", "curtain_wall", "door_wall", "pillar", "floor_slab", "beam", "truss_span", "support_brace", "stairs"],
    "glass": ["wall", "window_wall", "curtain_wall", "floor_slab"],
}


def load_texture_patterns(repo_root: Path) -> dict:
    path = repo_root / "data" / "texture_fracture_patterns.json"
    if not path.is_file():
        raise FileNotFoundError(f"Missing texture fracture patterns JSON: {path}")
    return json.loads(path.read_text(encoding="utf-8"))


# Canonical 2.0m UV <-> Blender local coordinate transforms (matches arch_pbr_slice.gdshader line 183!)
def u_to_x(u: float) -> float:
    return u * 2.0 - 1.0


def v_to_z(v: float) -> float:
    return (1.0 - v) * 2.0


def apply_canonical_2m_uvs(bm: bmesh.types.BMesh) -> None:
    """
    Exact mirror of `arch_pbr_slice.gdshader` canonical 2.0m triplanar UV mapping:
      - Front (-Y, Godot +Z): u = x*0.5 + 0.5, v = z*0.5  (PNG v=0 at top Z=2, v=1 at bottom Z=0!)
      - Back  (+Y, Godot -Z): u = -x*0.5 + 0.5, v = z*0.5
      - Sides (±X):           u = y*0.5 + 0.5, v = z*0.5
      - Top/Bottom (±Z):      u = x*0.5 + 0.5, v = y*0.5 + 0.5
    Applied BEFORE recentering chunks around COM so both Godot & Blender stay pixel-locked!
    """
    uv_layer = bm.loops.layers.uv.verify()
    bm.faces.ensure_lookup_table()
    for face in bm.faces:
        n = face.normal
        ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
        for loop in face.loops:
            p = loop.vert.co
            if az >= ax and az >= ay:
                u, v = p.x * 0.5 + 0.5, p.y * 0.5 + 0.5
            elif ax >= ay:
                sx = 1.0 if n.x >= 0.0 else -1.0
                u, v = sx * p.y * 0.5 + 0.5, p.z * 0.5
            else:
                # Blender -Y corresponds to Godot +Z (front face, sz = +1 -> u = +p.x*0.5 + 0.5)
                sz = 1.0 if n.y <= 0.0 else -1.0
                u, v = sz * p.x * 0.5 + 0.5, p.z * 0.5
            loop[uv_layer].uv = (u, v)


def _opening_hole_xz(piece_id: str, size: Sequence[float]) -> Optional[Tuple[float, float, float, float]]:
    w, h, _d = size
    hw = w * 0.5
    if piece_id == "window_wall":
        jamb = w * forge.WINDOW_JAMB_FRAC
        sill = h * forge.WINDOW_SILL_FRAC
        lintel = min(1.66, h * (1.0 - forge.WINDOW_LINTEL_FRAC))
        return (-hw + jamb, hw - jamb, sill, lintel)
    if piece_id == "door_wall":
        ohw = min(forge.DOOR_OPEN_HALF_W, w * 0.34)
        oh = min(forge.DOOR_OPEN_H, h - 0.14)
        return (-ohw, ohw, 0.0, oh)
    return None


# ==============================================================================
# ENGINE 1: BRICK — True 3D Stair-Stepped Mortar-Course & Running-Bond Cleavage!
# ==============================================================================

def _extrude_grid_cluster_2manifold(
    cells: Set[Tuple[int, int]],
    xs: Sequence[float],
    zs: Sequence[float],
    y0: float,
    y1: float,
    all_occupied: Set[Tuple[int, int]],
    half_gap: float,
) -> Optional[bmesh.types.BMesh]:
    """
    Build a GUARANTEED 100% 2-manifold watertight extruded masonry cluster from a connected
    set of grid cells `(ix, iz)`!
      - Front (-Y) & Back (+Y) wall faces -> Slot 0 (`OuterFacade`)
      - Exterior piece boundary perimeter walls -> Slot 0 (`OuterFacade`)
      - Exposed inter-chunk mortar fracture step faces -> Slot 1 (`FractureInterior`), inset
        cleanly by `half_gap` along crack boundaries!
    """
    if not cells:
        return None

    vx_set: Set[Tuple[int, int]] = set()
    for ix, iz in cells:
        vx_set.add((ix, iz))
        vx_set.add((ix + 1, iz))
        vx_set.add((ix, iz + 1))
        vx_set.add((ix + 1, iz + 1))

    def cell_state(ix: int, iz: int) -> int:
        if (ix, iz) in cells:
            return 2
        if (ix, iz) in all_occupied:
            return 1
        return 0

    corner_pos: Dict[Tuple[int, int], Tuple[float, float]] = {}
    for vx, vz in vx_set:
        x_base, z_base = xs[vx], zs[vz]
        bl = cell_state(vx - 1, vz - 1)
        br = cell_state(vx, vz - 1)
        tl = cell_state(vx - 1, vz)
        tr = cell_state(vx, vz)

        dx = 0.0
        dz = 0.0
        has_left_crack = (bl == 1 and br == 2) or (tl == 1 and tr == 2)
        has_right_crack = (br == 1 and bl == 2) or (tr == 1 and tl == 2)
        has_bot_crack = (bl == 1 and tl == 2) or (br == 1 and tr == 2)
        has_top_crack = (tl == 1 and bl == 2) or (tr == 1 and br == 2)

        if has_left_crack and not has_right_crack:
            dx = +half_gap
        elif has_right_crack and not has_left_crack:
            dx = -half_gap
        if has_bot_crack and not has_top_crack:
            dz = +half_gap
        elif has_top_crack and not has_bot_crack:
            dz = -half_gap

        corner_pos[(vx, vz)] = (x_base + dx, z_base + dz)

    bm = bmesh.new()
    vf: Dict[Tuple[int, int], bmesh.types.BMVert] = {}
    vb: Dict[Tuple[int, int], bmesh.types.BMVert] = {}
    for key, (px, pz) in corner_pos.items():
        vf[key] = bm.verts.new((px, y0, pz))
        vb[key] = bm.verts.new((px, y1, pz))

    for ix, iz in cells:
        c00 = (ix, iz)
        c10 = (ix + 1, iz)
        c11 = (ix + 1, iz + 1)
        c01 = (ix, iz + 1)

        bm.faces.new((vf[c00], vf[c10], vf[c11], vf[c01])).material_index = 0
        bm.faces.new((vb[c10], vb[c00], vb[c01], vb[c11])).material_index = 0

        if (ix, iz - 1) not in cells:
            mat = 1 if (ix, iz - 1) in all_occupied else 0
            bm.faces.new((vb[c00], vb[c10], vf[c10], vf[c00])).material_index = mat
        if (ix, iz + 1) not in cells:
            mat = 1 if (ix, iz + 1) in all_occupied else 0
            bm.faces.new((vf[c01], vf[c11], vb[c11], vb[c01])).material_index = mat
        if (ix - 1, iz) not in cells:
            mat = 1 if (ix - 1, iz) in all_occupied else 0
            bm.faces.new((vb[c00], vf[c00], vf[c01], vb[c01])).material_index = mat
        if (ix + 1, iz) not in cells:
            mat = 1 if (ix + 1, iz) in all_occupied else 0
            bm.faces.new((vf[c10], vb[c10], vb[c11], vf[c11])).material_index = mat

    bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=1e-5)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)

    ok, _ = forge.check_bmesh_watertight(bm)
    if not ok or not forge.is_triangulated_strictly_manifold(bm):
        bm.free()
        return None
    return bm


def _split_diagonal_pinches(cells: Set[Tuple[int, int]]) -> List[Set[Tuple[int, int]]]:
    """Guarantee every cell cluster is 4-connected AND has ZERO checkerboard diagonal pinches."""
    work = set(cells)
    extracted: List[Set[Tuple[int, int]]] = []

    def components_4(s: Set[Tuple[int, int]]) -> List[Set[Tuple[int, int]]]:
        rem = set(s)
        comps = []
        while rem:
            start = next(iter(rem))
            q = deque([start])
            comp = {start}
            rem.remove(start)
            while q:
                cx, cz = q.popleft()
                for nx, nz in ((cx - 1, cz), (cx + 1, cz), (cx, cz - 1), (cx, cz + 1)):
                    if (nx, nz) in rem:
                        rem.remove((nx, nz))
                        comp.add((nx, nz))
                        q.append((nx, nz))
            comps.append(comp)
        return comps

    def has_pinch(comp: Set[Tuple[int, int]]) -> Optional[Tuple[int, int]]:
        for ix, iz in comp:
            if (ix + 1, iz + 1) in comp and (ix + 1, iz) not in comp and (ix, iz + 1) not in comp:
                return (ix + 1, iz + 1)
            if (ix + 1, iz - 1) in comp and (ix + 1, iz) not in comp and (ix, iz - 1) not in comp:
                return (ix + 1, iz - 1)
        return None

    queue = deque(components_4(work))
    while queue:
        comp = queue.popleft()
        pinch_cell = has_pinch(comp)
        if pinch_cell is None:
            extracted.append(comp)
        else:
            comp.remove(pinch_cell)
            extracted.append({pinch_cell})
            for sub in components_4(comp):
                queue.append(sub)
    return extracted


def generate_brick_mortar_fracture(
    piece_id: str,
    size: Sequence[float],
    patterns: dict,
    shrink_margin: float,
    seed_value: int,
    variant_idx: int,
) -> List[bmesh.types.BMesh]:
    """
    Exact PIXEL-ALIGNED stair-stepped brick mortar cleavage + 5 loose complete bricks!
    Snaps EVERY single horizontal bed-joint to `course_ys` AND EVERY single vertical tooth
    AND loose whole brick strictly to that EXACT course's `head_joints_by_course[png_row]`!
    """
    rng = random.Random(seed_value)
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    half_gap = shrink_margin * 0.5
    brick_pat = patterns["brick"]

    if piece_id == "pillar":
        # Alternating stair-stepped brick column courses (staggered brick heights across left/right halves!)
        zs_raw = sorted(v_to_z(v) for v in brick_pat["course_ys"])
        zs = [0.0] + [z for z in zs_raw if 0.04 < z < h - 0.04] + [h]
        n_r = len(zs) - 1
        xs_p = [-hw, 0.0, hw]
        occ_p = {(ix, iz) for ix in range(2) for iz in range(n_r)}
        cmap_p: Dict[Tuple[int, int], int] = {}
        for iz in range(n_r):
            # Step left vs right half by 1 brick course at every tier break -> authentic toothed brick column!
            cmap_p[(0, iz)] = iz // 4
            cmap_p[(1, iz)] = (iz + (1 if variant_idx == 1 else 2)) // 4
        grp_p: Dict[int, Set[Tuple[int, int]]] = {}
        for cell, cid in cmap_p.items():
            grp_p.setdefault(cid, set()).add(cell)
        chunks_p: List[bmesh.types.BMesh] = []
        for cid in sorted(grp_p.keys()):
            for comp in _split_diagonal_pinches(grp_p[cid]):
                cbm = _extrude_grid_cluster_2manifold(comp, xs_p, zs, -hd, hd, occ_p, half_gap)
                if cbm is not None and cbm.calc_volume(signed=True) > 1.5e-4:
                    chunks_p.append(cbm)
                elif cbm is not None:
                    cbm.free()
        return chunks_p

    # Exact 16 horizontal mortar bed joints (bottom Z=0 -> top Z=h)
    zs_raw = sorted(v_to_z(v) for v in brick_pat["course_ys"])
    zs = [0.0] + [z for z in zs_raw if 0.03 < z < h - 0.03] + [h]
    n_rows = len(zs) - 1

    head_joints_png = brick_pat.get("head_joints_by_course", [])
    per_row_joint_xs: List[List[float]] = []
    raw_xs = [-hw, hw]
    for iz in range(n_rows):
        png_r = max(0, min(len(head_joints_png) - 1, (n_rows - 1) - iz)) if head_joints_png else 0
        row_js = sorted(u_to_x(u) for u in (head_joints_png[png_r] if head_joints_png else []) if -hw + 0.025 < u_to_x(u) < hw - 0.025)
        if not row_js:
            bw = 0.25
            off = 0.125 if (iz % 2 == 1) else 0.0
            row_js = [-hw + off + k * bw for k in range(1, 9) if -hw + 0.03 < -hw + off + k * bw < hw - 0.03]
        per_row_joint_xs.append(row_js)
        raw_xs.extend(row_js)

    hole = _opening_hole_xz(piece_id, size)
    if hole is not None:
        raw_xs.extend([hole[0], hole[1]])

    raw_xs.sort()
    xs: List[float] = [raw_xs[0]]
    for xv in raw_xs[1:]:
        if xv - xs[-1] >= 0.014:
            xs.append(xv)
        else:
            xs[-1] = (xs[-1] + xv) * 0.5
    xs[0], xs[-1] = -hw, hw
    n_cols = len(xs) - 1

    def nearest_col_idx(x_val: float) -> int:
        return min(range(len(xs)), key=lambda i: abs(xs[i] - x_val))

    occupied: Set[Tuple[int, int]] = set()
    for iz in range(n_rows):
        zc = 0.5 * (zs[iz] + zs[iz + 1])
        for ix in range(n_cols):
            xc = 0.5 * (xs[ix] + xs[ix + 1])
            if hole is not None:
                hx0, hx1, hz0, hz1 = hole
                if hx0 < xc < hx1 and hz0 < zc < hz1:
                    continue
            occupied.add((ix, iz))

    sign = 1 if variant_idx == 1 else -1
    target_x = -0.24 if sign > 0 else 0.24
    fault_col_by_row: List[int] = []
    for iz in range(n_rows):
        row_js = per_row_joint_xs[iz]
        step_x = (0.095 * sign) if (iz % 3 != 2) else (-0.115 * sign)
        target_x = max(-0.42, min(0.42, target_x + step_x))
        snapped_x = min(row_js, key=lambda jx: abs(jx - target_x))
        if iz > 0 and abs(snapped_x - xs[fault_col_by_row[-1]]) < 0.03 and len(row_js) > 1:
            alts = sorted(row_js, key=lambda jx: abs(jx - target_x))
            snapped_x = alts[1]
        fault_col_by_row.append(max(1, min(n_cols - 1, nearest_col_idx(snapped_x))))

    # Add 1-course stair-step jogs on horizontal tier breaks (never ruler-straight horizontal shelves!)
    left_z_breaks = sorted([int(n_rows * 0.34), int(n_rows * 0.68)]) if sign > 0 else sorted([int(n_rows * 0.30), int(n_rows * 0.64)])
    right_z_breaks = sorted([int(n_rows * 0.44), int(n_rows * 0.78)]) if sign > 0 else sorted([int(n_rows * 0.38), int(n_rows * 0.72)])

    def row_jog(ix: int, base_row: int, step_col_x: float) -> int:
        # Step down/up by 1 brick course at an exact head joint `step_col_x`
        return base_row + (1 if xs[ix] > step_col_x else 0)

    l_jog1_x = min(per_row_joint_xs[left_z_breaks[0]], key=lambda jx: abs(jx - (-0.56)))
    l_jog2_x = min(per_row_joint_xs[left_z_breaks[1]], key=lambda jx: abs(jx - (-0.42)))
    r_jog1_x = min(per_row_joint_xs[right_z_breaks[0]], key=lambda jx: abs(jx - 0.56))
    r_jog2_x = min(per_row_joint_xs[right_z_breaks[1]], key=lambda jx: abs(jx - 0.42))

    cluster_map: Dict[Tuple[int, int], int] = {}
    for ix, iz in occupied:
        fc = fault_col_by_row[iz]
        if ix < fc:
            b0 = row_jog(ix, left_z_breaks[0], l_jog1_x)
            b1 = row_jog(ix, left_z_breaks[1], l_jog2_x)
            cid = 0 if iz < b0 else (1 if iz < b1 else 2)
        else:
            b0 = row_jog(ix, right_z_breaks[0], r_jog1_x)
            b1 = row_jog(ix, right_z_breaks[1], r_jog2_x)
            cid = 3 if iz < b0 else (4 if iz < b1 else 5)
        cluster_map[(ix, iz)] = cid

    next_cid = 6
    loose_rows = [2, 5, 8, 11, 13] if sign > 0 else [3, 6, 9, 12, 14]
    for lr in loose_rows:
        if lr >= n_rows:
            continue
        row_js = [-hw] + per_row_joint_xs[lr] + [hw]
        fx = xs[fault_col_by_row[lr]]
        best_span = None
        for bi in range(len(row_js) - 1):
            bx0, bx1 = row_js[bi], row_js[bi + 1]
            if (abs(bx0 - fx) < 0.03 or abs(bx1 - fx) < 0.03) and 0.14 <= (bx1 - bx0) <= 0.42:
                best_span = (bx0, bx1)
                if (lr % 2 == 0 and abs(bx0 - fx) < 0.03) or (lr % 2 == 1 and abs(bx1 - fx) < 0.03):
                    break
        if best_span is not None:
            c_lo = nearest_col_idx(best_span[0])
            c_hi = nearest_col_idx(best_span[1])
            brick_cells = [(ix, lr) for ix in range(c_lo, c_hi) if (ix, lr) in occupied]
            if brick_cells:
                for cell in brick_cells:
                    cluster_map[cell] = next_cid
                next_cid += 1

    grouped: Dict[int, Set[Tuple[int, int]]] = {}
    for cell, cid in cluster_map.items():
        grouped.setdefault(cid, set()).add(cell)

    chunks: List[bmesh.types.BMesh] = []
    for cid in sorted(grouped.keys()):
        for clean_comp in _split_diagonal_pinches(grouped[cid]):
            cbm = _extrude_grid_cluster_2manifold(clean_comp, xs, zs, -hd, hd, occupied, half_gap)
            if cbm is not None and cbm.calc_volume(signed=True) > 1.5e-4:
                chunks.append(cbm)
            elif cbm is not None:
                cbm.free()

    return chunks


# ==============================================================================
# ENGINE 2: WOOD — Per-Plank Staggered Horizontal Clapboards + 6:1-10:1 Fibrous Splinters!
# ==============================================================================

def generate_wood_plank_splinter_fracture(
    piece_id: str,
    size: Sequence[float],
    patterns: dict,
    bevel: float,
    shrink_margin: float,
    seed_value: int,
    variant_idx: int,
) -> List[bmesh.types.BMesh]:
    """
    True Timber Clapboard & Fibrous Splinter Fracture (1:1 match to ref_texture_fracture_sheet Panel 2!):
      - NEVER slices 3-4 planks at once with a single geometric diagonal triangle!
      - Cleaves strictly along `plank_ys` into 1-plank & 2-plank horizontal strips (10-13 rows!),
        snapping EACH individual plank row at a strongly staggered horizontal X position!
      - Carves narrow 5-11 deg acute fibrous needle splinters (0.4-1.0 plank tall, 6:1-10:1 aspect!)
        right along the snapped plank grain ends!
    """
    rng = random.Random(seed_value)
    w, h, d = size
    half_gap = shrink_margin * 0.5
    wood_pat = patterns["wood"]
    sign = 1.0 if variant_idx == 1 else -1.0

    if piece_id == "pillar":
        return forge.generate_triangular_fracture_chunks(
            "pillar", size, bevel, 7, [0.40, 3.8, 0.40], shrink_margin, seed_value, variant_idx
        )

    if piece_id == "beam":
        return forge.generate_triangular_fracture_chunks(
            "beam", size, bevel, 8, [3.8, 0.40, 0.40], shrink_margin, seed_value, variant_idx
        )

    if piece_id in ("floor_slab", "sloped_roof", "stairs"):
        base_parts = forge.build_convex_fracture_parts(piece_id, size, bevel, shrink_margin)
        chunks: List[bmesh.types.BMesh] = []
        for part in base_parts:
            bmin, bmax = forge._bmesh_bounds(part)
            axis_i = 1 if piece_id != "stairs" else 2
            a0, a1 = bmin[axis_i], bmax[axis_i]
            n_strips = max(3, min(6, int(round((a1 - a0) / 0.28))))
            strips = [part]
            for si in range(1, n_strips):
                cut_v = a0 + (a1 - a0) * (si / n_strips)
                n_vec = Vector((0.0, 1.0, 0.0)) if axis_i == 1 else Vector((0.0, 0.0, 1.0))
                co = Vector((0.0, cut_v, 0.0)) if axis_i == 1 else Vector((0.0, 0.0, cut_v))
                new_strips = []
                for st in strips:
                    res = forge._split_chunk_bsp(st, co, n_vec, half_gap, interior_mat_idx=1, min_child_vol_frac=0.05)
                    if res is not None:
                        st.free()
                        new_strips.extend(res)
                    else:
                        new_strips.append(st)
                strips = new_strips

            for idx_s, st in enumerate(strips):
                smin, smax = forge._bmesh_bounds(st)
                cx = smin.x + (smax.x - smin.x) * rng.uniform(0.24, 0.76)
                ang = math.radians(rng.uniform(7.0, 14.0)) * (1.0 if idx_s % 2 == 0 else -1.0) * sign
                n_sp = Vector((math.sin(ang), math.cos(ang), rng.uniform(-0.04, 0.04))).normalized()
                co_sp = Vector((cx, 0.5 * (smin.y + smax.y), 0.5 * (smin.z + smax.z)))
                res = forge._split_chunk_bsp(st, co_sp, n_sp, half_gap, interior_mat_idx=1, min_child_vol_frac=0.10)
                if res is not None:
                    st.free()
                    chunks.extend(res)
                else:
                    chunks.append(st)
        return chunks

    # Architectural wood clapboard walls (`wall`, `window_wall`, `door_wall`):
    # Split STRICTLY along `plank_ys` into 1-plank & 2-plank horizontal boards (11-12 narrow rows!)
    plank_zs = sorted(v_to_z(v) for v in wood_pat["plank_ys"])
    plank_zs = [0.0] + [z for z in plank_zs if 0.035 < z < h - 0.035] + [h]
    n_p = len(plank_zs) - 1
    if variant_idx == 1:
        # 12 individual 1-plank and 2-plank horizontal siding boards (MAX 2 planks tall = 0.20m!)
        seam_indices = [0, 2, 3, 5, 6, 8, 9, 11, 13, 14, 16, 18, n_p]
    else:
        seam_indices = [0, 1, 3, 5, 6, 8, 10, 11, 13, 15, 16, 18, n_p]
    seam_indices = sorted(set(min(n_p, max(0, i)) for i in seam_indices))

    base_parts = forge.build_convex_fracture_parts(piece_id, size, bevel, shrink_margin)
    plank_strips: List[bmesh.types.BMesh] = list(base_parts)

    for si in seam_indices[1:-1]:
        z_cut = plank_zs[si]
        next_strips: List[bmesh.types.BMesh] = []
        for st in plank_strips:
            smin, smax = forge._bmesh_bounds(st)
            if smin.z + 0.04 < z_cut < smax.z - 0.04:
                res = forge._split_chunk_bsp(
                    st, Vector((0.0, 0.0, z_cut)), Vector((0.0, 0.0, 1.0)),
                    half_gap * 0.85, interior_mat_idx=1, min_child_vol_frac=0.03,
                )
                if res is not None:
                    st.free()
                    next_strips.extend(res)
                    continue
            next_strips.append(st)
        plank_strips = next_strips

    # Snap EACH 1-or-2-plank board at its OWN strongly staggered X position!
    # Plus cleave razor-thin 5-10 deg horizontal fibrous needle splinters (6:1-10:1 aspect!) along snapped ends!
    stagger_pattern = [0.22, 0.66, 0.34, 0.78, 0.28, 0.58, 0.18, 0.72, 0.42, 0.64, 0.26, 0.54]
    final_chunks: List[bmesh.types.BMesh] = []
    for idx_p, st in enumerate(plank_strips):
        smin, smax = forge._bmesh_bounds(st)
        span_x = smax.x - smin.x
        span_z = smax.z - smin.z
        if span_x < 0.45:
            final_chunks.append(st)
            continue

        # Strongly staggered horizontal snap X per individual board (ragged jagged stair-broken board ends!)
        base_f = stagger_pattern[(idx_p + (variant_idx - 1) * 3) % len(stagger_pattern)]
        x_snap = smin.x + span_x * min(0.82, max(0.18, base_f + rng.uniform(-0.06, 0.06)))

        # Steep jagged cross-grain snap (60-78 deg from horizontal -> short ragged snapped board end, NOT a huge diagonal triangle!)
        # Alternating on some single-plank boards with razor-thin 6-11 deg longitudinal fibrous splinter tears!
        if span_z <= 0.125:
            # Thin single-plank board -> razor-sharp 6-11 deg horizontal fibrous needle splinter (8:1 aspect!)
            fib_ang = math.radians(rng.uniform(6.0, 11.0)) * (1.0 if idx_p % 2 == 0 else -1.0) * sign
            plane_no = Vector((math.sin(fib_ang), rng.uniform(-0.06, 0.06), math.cos(fib_ang))).normalized()
        else:
            # 2-plank board -> ragged cross-grain snap with jagged bevel tooth, THEN peel a narrow 6:1 wood splinter off its tip!
            snap_ang = math.radians(rng.uniform(54.0, 74.0)) * (1.0 if idx_p % 2 == 0 else -1.0) * sign
            plane_no = Vector((math.sin(snap_ang), rng.uniform(-0.10, 0.10), math.cos(snap_ang))).normalized()

        plane_co = Vector((x_snap, 0.0, 0.5 * (smin.z + smax.z)))
        res = forge._split_chunk_bsp(st, plane_co, plane_no, half_gap, interior_mat_idx=1, min_child_vol_frac=0.06)
        if res is not None:
            st.free()
            a_bm, b_bm = res
            # Peel a razor-sharp 5-9 deg narrow needle wood splinter (6:1-10:1 aspect!) off one half of every other 2-plank strip!
            if span_z > 0.14 and (idx_p % 2 == 0):
                target_half = b_bm if (idx_p % 4 == 0) else a_bm
                other_half = a_bm if (idx_p % 4 == 0) else b_bm
                tmin, tmax = forge._bmesh_bounds(target_half)
                sp_ang = math.radians(rng.uniform(5.5, 9.5)) * (1.0 if idx_p % 4 == 0 else -1.0)
                n_sp = Vector((math.sin(sp_ang), 0.05, math.cos(sp_ang))).normalized()
                # Slice strictly along the outer grain edge to detach a real slender pointed wood splinter!
                c_sp = Vector((0.5 * (tmin.x + tmax.x), 0.0, tmin.z + (tmax.z - tmin.z) * 0.34))
                res_sp = forge._split_chunk_bsp(target_half, c_sp, n_sp, half_gap * 0.85, interior_mat_idx=1, min_child_vol_frac=0.06)
                if res_sp is not None:
                    target_half.free()
                    final_chunks.extend([other_half, res_sp[0], res_sp[1]])
                    continue
            final_chunks.extend([a_bm, b_bm])
        else:
            final_chunks.append(st)

    return final_chunks


# ==============================================================================
# ENGINE 3: CONCRETE — Formwork Seams + Tie-Rod Cones + Angular Wedges + Cross-Tied Rebar!
# ==============================================================================

def _add_cross_tied_rebar_to_chunk(
    chunk_bm: bmesh.types.BMesh, rng: random.Random, min_rods: int = 3, max_rods: int = 6, is_horizontal_slab: bool = False
) -> int:
    """
    Build an unmistakable 3D STRUCTURAL STEEL REBAR GRID CAGE (1:1 Panel 3 of ref_texture_fracture_sheet!):
      - Orients deformed steel rebar rods (`r=0.015-0.018m`, length `0.30-0.50m`) cleanly along
        authentic wall-plane structural axes (`±X` horizontal & `±Z` vertical; or `±X`/`±Y` for floor slabs!)
        emerging boldly out of broken `FractureInterior` formwork & spalling faces!
      - Welds 1-2 perpendicular cross-tie rebar bars (`r=0.013m`) visibly bridging protruding rods!
    """
    chunk_bm.faces.ensure_lookup_table()
    cut_faces = [
        f for f in chunk_bm.faces
        if f.material_index == 1 and f.calc_area() >= 0.012 and f.normal.length_squared > 1e-8
    ]
    if not cut_faces:
        return 0
    cut_faces.sort(key=lambda f: f.calc_area(), reverse=True)
    # Smaller rubble stones (< 0.04 m3) only get 1-2 short stubs; big formwork slabs get full bold rebar mats!
    vol, _ = forge.compute_bmesh_volume_and_centroid(chunk_bm)
    if vol < 0.035:
        target_rods = rng.randint(1, 2)
    else:
        target_rods = rng.randint(min_rods, max_rods)

    anchors: List[Tuple[Vector, Vector]] = []
    candidate_faces = cut_faces[: min(3, len(cut_faces))]

    attempts = 0
    while len(anchors) < target_rods and attempts < target_rods * 18:
        attempts += 1
        face = candidate_faces[(attempts - 1) % len(candidate_faces)]
        fc = face.calc_center_median()
        fn = face.normal.normalized()
        rv = face.verts[rng.randrange(len(face.verts))].co
        pt = fc.lerp(rv, rng.uniform(0.08, 0.45))
        if all((pt - a_pt).length >= 0.065 for a_pt, _ in anchors):
            anchors.append((pt, fn))

    rods_added = 0
    protruding_midpoints: List[Tuple[Vector, Vector, Vector]] = []

    for exit_pt, fn in anchors:
        radius = rng.uniform(0.015, 0.018) if vol >= 0.035 else rng.uniform(0.012, 0.015)
        protrude_len = rng.uniform(0.30, 0.50) if vol >= 0.035 else rng.uniform(0.14, 0.24)

        # Snap primary rod emergence strictly toward the dominant structural grid axis (`±X` or `±Z`, or `±X`/`±Y` for slab)
        # blended gently with face normal so rebar emerges visibly IN THE WALL PLANE out into the fracture cavity!
        if is_horizontal_slab:
            grid_axes = [Vector((1, 0, 0)), Vector((-1, 0, 0)), Vector((0, 1, 0)), Vector((0, -1, 0))]
        else:
            grid_axes = [Vector((1, 0, 0)), Vector((-1, 0, 0)), Vector((0, 0, 1)), Vector((0, 0, -1))]

        best_axis = max(grid_axes, key=lambda ax: ax.dot(fn))
        if best_axis.dot(fn) > 0.20:
            dir0 = (best_axis * 0.80 + fn * 0.20).normalized()
        else:
            dir0 = fn

        ref = Vector((0.0, 1.0, 0.0)) if abs(dir0.y) < 0.88 else Vector((1.0, 0.0, 0.0))
        t1 = dir0.cross(ref).normalized()
        t2 = dir0.cross(t1).normalized()

        # Subtle outward ductile blast bend (`12-26 deg`) so rods look genuinely torqued under demolition!
        bend_az = rng.uniform(0.0, 2.0 * math.pi)
        bend_dir = (t1 * math.cos(bend_az) + t2 * math.sin(bend_az)).normalized()
        bend_ang = math.radians(rng.uniform(10.0, 24.0))
        dir1 = (dir0 * math.cos(bend_ang) + bend_dir * math.sin(bend_ang)).normalized()
        tip_ang = math.radians(rng.uniform(8.0, 18.0))
        dir2 = (dir1 * math.cos(tip_ang) + (t1 * math.cos(bend_az + 0.8) + t2 * math.sin(bend_az + 0.8)) * math.sin(tip_ang)).normalized()

        seg1 = protrude_len * 0.44
        seg2 = protrude_len * 0.34
        seg3 = max(0.06, protrude_len - seg1 - seg2)
        p0 = exit_pt - dir0 * 0.055
        p1 = exit_pt + dir0 * seg1
        p2 = p1 + dir1 * seg2
        p3 = p2 + dir2 * seg3

        rod_bm = forge.make_bent_rebar_tube([p0, p1, p2, p3], radius=radius, sides=8, mat_idx=2)
        forge.merge_bmesh_with_material(chunk_bm, rod_bm, mat_idx=2)
        protruding_midpoints.append((p1, p2, dir0))
        rods_added += 1

    # Weld up to 2 bold perpendicular cross-tie rebar bars bridging nearby parallel protruding rods (true exposed steel mat!)
    ties_added = 0
    for i in range(len(protruding_midpoints)):
        if ties_added >= 2:
            break
        p_a1, p_a2, d_a = protruding_midpoints[i]
        for j in range(i + 1, len(protruding_midpoints)):
            p_b1, p_b2, d_b = protruding_midpoints[j]
            dist = (p_b1 - p_a1).length
            if d_a.dot(d_b) > 0.72 and 0.08 <= dist <= 0.65:
                tie_dir = (p_b1 - p_a1).normalized()
                # Offset slightly outward along -Y (visible front face!) so cross-tie cleanly crosses over rods without coincident edges!
                off = Vector((0.0, -0.022, 0.0)) if not is_horizontal_slab else Vector((0.0, 0.0, 0.022))
                tie_bm = forge.make_bent_rebar_tube(
                    [p_a1 + off - tie_dir * 0.07, p_a1 + off, p_b1 + off, p_b1 + off + tie_dir * 0.07],
                    radius=0.013, sides=8, mat_idx=2,
                )
                forge.merge_bmesh_with_material(chunk_bm, tie_bm, mat_idx=2)
                rods_added += 1
                ties_added += 1
                break

    bmesh.ops.recalc_face_normals(chunk_bm, faces=chunk_bm.faces)
    return rods_added


def generate_concrete_formwork_fracture(
    piece_id: str,
    size: Sequence[float],
    patterns: dict,
    bevel: float,
    target_chunks: int,
    shrink_margin: float,
    seed_value: int,
    variant_idx: int,
) -> List[bmesh.types.BMesh]:
    """
    True Reinforced Board-Formed Concrete Spalling Fracture (1:1 Panel 3 of ref_texture_fracture_sheet!):
      - Cleaves outer slabs cleanly along BOTH horizontal AND vertical formwork seams
        (`horizontal_seam_ys`, `vertical_seams_by_tier`) + circular `tie_rod_centers`!
      - Carves a jagged central angular SPALLING CAVITY yielding 5-7 smaller crushed concrete
        rubble chunks (0.14-0.34m) alongside 4 bold formwork-aligned structural concrete slabs!
    """
    rng = random.Random(seed_value)
    w, h, d = size
    half_gap = shrink_margin * 0.5
    conc_pat = patterns["concrete"]
    sign = 1.0 if variant_idx == 1 else -1.0

    if piece_id in ("pillar", "beam"):
        grain = [0.6, 2.3, 0.6] if piece_id == "pillar" else [2.4, 0.6, 0.6]
        return forge.generate_triangular_fracture_chunks(
            piece_id, size, bevel, target_chunks, grain, shrink_margin, seed_value, variant_idx
        )

    sub_parts = forge.build_convex_fracture_parts(piece_id, size, bevel, shrink_margin)
    if piece_id in ("wall", "window_wall", "door_wall"):
        h_seams = sorted(v_to_z(v) for v in conc_pat["horizontal_seam_ys"] if 0.20 < v < 0.82)
        v_tiers = conc_pat.get("vertical_seams_by_tier", [[0.1665, 0.833], [0.5]])
        v_seams = sorted(set(u_to_x(u) for tier in v_tiers for u in tier if 0.12 < u < 0.88))

        # 1. Cut along BOTH an authentic horizontal formwork joint AND a stepped vertical formwork seam!
        #    Creates stepped L/rectangular board-formed outer concrete panels (NOT a symmetric X/V!)
        z_h1 = h_seams[len(h_seams) // 2] if h_seams else 1.00
        z_h2 = h_seams[max(0, len(h_seams) // 2 - 1)] if len(h_seams) > 1 else 0.67
        x_v1 = v_seams[len(v_seams) // 2] if v_seams else 0.0
        x_v_side = v_seams[0] if (v_seams and sign > 0) else (v_seams[-1] if v_seams else 0.66 * sign)

        work: List[bmesh.types.BMesh] = list(sub_parts)
        # Split vertically near central formwork seam (with 10-deg organic concrete tear tilt)
        nxt = []
        for p in work:
            pmin, pmax = forge._bmesh_bounds(p)
            if pmin.x + 0.25 < x_v1 < pmax.x - 0.25:
                n_v = Vector((1.0, 0.05 * sign, 0.16 * sign)).normalized()
                res = forge._split_chunk_bsp(p, Vector((x_v1 + 0.08 * sign, 0.0, h * 0.5)), n_v, half_gap, interior_mat_idx=1, min_child_vol_frac=0.16)
                if res is not None:
                    p.free()
                    nxt.extend(res)
                    continue
            nxt.append(p)
        work = nxt

        # Step horizontal formwork joints differently on left vs right halves (staggered formwork tier step!)
        stepped: List[bmesh.types.BMesh] = []
        for idx_p, p in enumerate(work):
            z_cut = z_h1 if (idx_p % 2 == 0) else z_h2
            pmin, pmax = forge._bmesh_bounds(p)
            if pmin.z + 0.24 < z_cut < pmax.z - 0.24:
                n_h = Vector((0.08 * (-1.0 if idx_p % 2 else 1.0), 0.04, 1.0)).normalized()
                res = forge._split_chunk_bsp(p, Vector((0.5 * (pmin.x + pmax.x), 0.0, z_cut)), n_h, half_gap, interior_mat_idx=1, min_child_vol_frac=0.14)
                if res is not None:
                    p.free()
                    stepped.extend(res)
                    continue
            stepped.append(p)

        # 2. Carve an irregular CENTRAL ANGULAR SPALLING CAVITY right where the 4 formwork slabs meet!
        #    Keep the 4 outer formwork corners intact & bold, and shatter ONLY their inner corner wedges
        #    into 6-8 smaller angular concrete rubble chunks (0.14-0.34m) matching Panel 3!
        cavity_center = Vector((x_v1 + 0.06 * sign, 0.0, 0.5 * (z_h1 + z_h2) + 0.05))
        final_chunks: List[bmesh.types.BMesh] = []
        rubble_zones: List[bmesh.types.BMesh] = []

        for idx_s, slab in enumerate(stepped):
            _, s_cent = forge.compute_bmesh_volume_and_centroid(slab)
            to_cav = cavity_center - s_cent
            to_cav.y = 0.0
            if to_cav.length > 0.15:
                in_dir = to_cav.normalized()
                # Slice off the jagged inner corner facing the blast cavity at a 30-55 deg spall plane!
                spall_pt = cavity_center - in_dir * rng.uniform(0.32, 0.48)
                n_sp = (in_dir + Vector((rng.uniform(-0.22, 0.22), rng.uniform(-0.14, 0.14), rng.uniform(-0.22, 0.22)))).normalized()
                res = forge._split_chunk_bsp(slab, spall_pt, n_sp, half_gap, interior_mat_idx=1, min_child_vol_frac=0.06)
                if res is not None:
                    slab.free()
                    # Outer slab is on the negative side (-n_sp); inner spall corner is on +n_sp!
                    c0_v, c0_p = forge.compute_bmesh_volume_and_centroid(res[0])
                    c1_v, c1_p = forge.compute_bmesh_volume_and_centroid(res[1])
                    if (c0_p - cavity_center).length > (c1_p - cavity_center).length:
                        final_chunks.append(res[0])
                        rubble_zones.append(res[1])
                    else:
                        final_chunks.append(res[1])
                        rubble_zones.append(res[0])
                    continue
            final_chunks.append(slab)

        # Shatter the spalled inner corners into 6-8 irregular angular crushed concrete rubble chunks!
        for r_idx, rz in enumerate(rubble_zones):
            r_chunks = forge._bsp_fracture_convex_part(
                rz, 2 if r_idx < 3 else 1, Vector((1.0, 1.0, 1.0)), shrink_margin, rng, piece_id, sign * (1.0 if r_idx % 2 == 0 else -1.0)
            )
            final_chunks.extend(r_chunks)

        return final_chunks

    allocs = forge._allocate_chunks_to_parts(sub_parts, target_chunks, rng)
    chunks = []
    for pbm, pcnt in zip(sub_parts, allocs):
        chunks.extend(
            forge._bsp_fracture_convex_part(
                pbm, pcnt, Vector((1.0, 1.0, 1.0)), shrink_margin, rng, piece_id, sign
            )
        )
    return chunks


# ==============================================================================
# ENGINE 4: STEEL — Torn Riveted Seam Shear + Warped/Curled Flanges & Plates!
# ==============================================================================

def _build_subdivided_ibeam_bmesh(w: float, h: float, d: float, n_rings: int = 20) -> bmesh.types.BMesh:
    """Watertight wide-flange steel I-beam with `n_rings` axial stations for curved ductile flange curls!"""
    hw, hd = w * 0.5, d * 0.5
    fl_h = h * 0.175
    web_hy = hd * 0.22
    profile_yz = [
        (-hd, 0.0), (hd, 0.0), (hd, fl_h), (web_hy, fl_h + 0.014),
        (web_hy, h - fl_h - 0.014), (hd, h - fl_h), (hd, h), (-hd, h),
        (-hd, h - fl_h), (-web_hy, h - fl_h - 0.014), (-web_hy, fl_h + 0.014), (-hd, fl_h),
    ]
    bm = bmesh.new()
    rings: List[List[bmesh.types.BMVert]] = []
    for ri in range(n_rings + 1):
        xv = -hw + (w * ri) / n_rings
        rings.append([bm.verts.new((xv, py, pz)) for (py, pz) in profile_yz])

    n_pts = len(profile_yz)
    for ri in range(n_rings):
        r0, r1 = rings[ri], rings[ri + 1]
        for k in range(n_pts):
            kn = (k + 1) % n_pts
            bm.faces.new((r0[k], r0[kn], r1[kn], r1[k])).material_index = 0

    bm.faces.new(list(reversed(rings[0]))).material_index = 0
    bm.faces.new(list(rings[-1])).material_index = 0
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def _build_subdivided_steel_plate_bmesh(
    x0: float, x1: float, y0: float, y1: float, z0: float, z1: float,
    nx: int = 5, nz: int = 5,
    torn_left: bool = False, torn_right: bool = False, torn_bot: bool = False, torn_top: bool = False,
    rng: Optional[random.Random] = None,
) -> bmesh.types.BMesh:
    """
    Build a GUARANTEED 100% 2-manifold watertight subdivided structural steel armor plate
    (`nx × nz` grid on front & back faces!) with:
      - Jagged torn metallic shear-tooth retraction strictly along torn seam boundaries (ZERO flat ruler lines!)
      - Smooth plastic ductile metal warp/curl bend along torn edges!
      - Exterior faces = Slot 0 (`OuterFacade`); torn sheared perimeter lips = Slot 1 (`FractureInterior`)!
    """
    r = rng or random.Random(42)
    dx = (x1 - x0) / nx
    dz = (z1 - z0) / nz

    # Precompute smooth plastic Y-warp + jagged inward X/Z tear teeth for every grid node (ix, iz)
    pos_front: Dict[Tuple[int, int], Vector] = {}
    pos_back: Dict[Tuple[int, int], Vector] = {}
    curl_sign = 1.0 if r.random() > 0.5 else -1.0

    for iz in range(nz + 1):
        vz_frac = iz / nz
        for ix in range(nx + 1):
            vx_frac = ix / nx
            px = x0 + ix * dx
            pz = z0 + iz * dz
            py_warp = 0.0

            # Jagged inward metallic tear teeth along sheared seams (always retract INWARD so zero overlap!)
            if torn_left and ix == 0 and 0 < iz < nz:
                px += r.uniform(0.014, 0.052)
            if torn_right and ix == nx and 0 < iz < nz:
                px -= r.uniform(0.014, 0.052)
            if torn_bot and iz == 0 and 0 < ix < nx:
                pz += r.uniform(0.014, 0.052)
            if torn_top and iz == nz and 0 < ix < nx:
                pz -= r.uniform(0.014, 0.052)

            # Smooth ductile steel curl/buckle near torn seam edges (`0.04-0.075m` out-of-plane steel curl!)
            edge_prox = 0.0
            if torn_left:
                edge_prox = max(edge_prox, max(0.0, 1.0 - vx_frac * 2.2) ** 2)
            if torn_right:
                edge_prox = max(edge_prox, max(0.0, 1.0 - (1.0 - vx_frac) * 2.2) ** 2)
            if torn_bot:
                edge_prox = max(edge_prox, max(0.0, 1.0 - vz_frac * 2.2) ** 2)
            if torn_top:
                edge_prox = max(edge_prox, max(0.0, 1.0 - (1.0 - vz_frac) * 2.2) ** 2)

            if edge_prox > 0.001:
                # Asymmetric wave buckle so sheared metal plates twist organically like real steel!
                wave = math.sin(vx_frac * 3.8 + vz_frac * 2.9 + curl_sign) * 0.45 + 0.55
                py_warp = curl_sign * 0.068 * edge_prox * wave

            pos_front[(ix, iz)] = Vector((px, y0 + py_warp, pz))
            pos_back[(ix, iz)] = Vector((px, y1 + py_warp, pz))

    bm = bmesh.new()
    vf = {k: bm.verts.new(v) for k, v in pos_front.items()}
    vb = {k: bm.verts.new(v) for k, v in pos_back.items()}

    # Front (-Y) and Back (+Y) subdivided plate skins (Slot 0 = OuterFacade)
    for iz in range(nz):
        for ix in range(nx):
            bm.faces.new((vf[(ix, iz)], vf[(ix + 1, iz)], vf[(ix + 1, iz + 1)], vf[(ix, iz + 1)])).material_index = 0
            bm.faces.new((vb[(ix + 1, iz)], vb[(ix, iz)], vb[(ix, iz + 1)], vb[(ix + 1, iz + 1)])).material_index = 0

    # 4 Perimeter edge walls (Slot 1 = FractureInterior on torn sheared edges, Slot 0 on intact outer edges!)
    for ix in range(nx):
        bm.faces.new((vb[(ix, 0)], vb[(ix + 1, 0)], vf[(ix + 1, 0)], vf[(ix, 0)])).material_index = 1 if torn_bot else 0
        bm.faces.new((vf[(ix, nz)], vf[(ix + 1, nz)], vb[(ix + 1, nz)], vb[(ix, nz)])).material_index = 1 if torn_top else 0
    for iz in range(nz):
        bm.faces.new((vb[(0, iz)], vf[(0, iz)], vf[(0, iz + 1)], vb[(0, iz + 1)])).material_index = 1 if torn_left else 0
        bm.faces.new((vf[(nx, iz)], vb[(nx, iz)], vb[(nx, iz + 1)], vf[(nx, iz + 1)])).material_index = 1 if torn_right else 0

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)

    # Line rows of PROUD HEXAGONAL STEEL RIVETS strictly along `rivet_margin` (0.042m) inside EVERY torn seam edge!
    riv_m = 0.048
    if torn_left and (z1 - z0) > 0.25:
        for k in range(4):
            rz = z0 + (z1 - z0) * ((k + 0.5) / 4.0)
            iz_i = min(nz, max(0, int(round(((k + 0.5) / 4.0) * nz))))
            yw = pos_front[(0, iz_i)].y - y0
            for sy, yf in ((-1.0, y0 + yw), (1.0, y1 + yw)):
                forge.merge_bmesh_with_material(bm, forge.make_hex_bolt_head(Vector((x0 + riv_m, yf, rz)), Vector((0.0, sy, 0.0)), 0.015, 0.012, mat_idx=0), mat_idx=0)
    if torn_right and (z1 - z0) > 0.25:
        for k in range(4):
            rz = z0 + (z1 - z0) * ((k + 0.5) / 4.0)
            iz_i = min(nz, max(0, int(round(((k + 0.5) / 4.0) * nz))))
            yw = pos_front[(nx, iz_i)].y - y0
            for sy, yf in ((-1.0, y0 + yw), (1.0, y1 + yw)):
                forge.merge_bmesh_with_material(bm, forge.make_hex_bolt_head(Vector((x1 - riv_m, yf, rz)), Vector((0.0, sy, 0.0)), 0.015, 0.012, mat_idx=0), mat_idx=0)
    if torn_bot and (x1 - x0) > 0.25:
        for k in range(3):
            rx = x0 + (x1 - x0) * ((k + 0.5) / 3.0)
            ix_i = min(nx, max(0, int(round(((k + 0.5) / 3.0) * nx))))
            yw = pos_front[(ix_i, 0)].y - y0
            for sy, yf in ((-1.0, y0 + yw), (1.0, y1 + yw)):
                forge.merge_bmesh_with_material(bm, forge.make_hex_bolt_head(Vector((rx, yf, z0 + riv_m)), Vector((0.0, sy, 0.0)), 0.015, 0.012, mat_idx=0), mat_idx=0)
    if torn_top and (x1 - x0) > 0.25:
        for k in range(3):
            rx = x0 + (x1 - x0) * ((k + 0.5) / 3.0)
            ix_i = min(nx, max(0, int(round(((k + 0.5) / 3.0) * nx))))
            yw = pos_front[(ix_i, nz)].y - y0
            for sy, yf in ((-1.0, y0 + yw), (1.0, y1 + yw)):
                forge.merge_bmesh_with_material(bm, forge.make_hex_bolt_head(Vector((rx, yf, z1 - riv_m)), Vector((0.0, sy, 0.0)), 0.015, 0.012, mat_idx=0), mat_idx=0)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def _apply_ductile_ibeam_tear_and_curl(
    chunk_bm: bmesh.types.BMesh,
    flare_amp: float,
    rng: random.Random,
) -> List[float]:
    """
    Dramatically deform sheared I-beam cut faces into JAGGED TORN METAL EDGES with asymmetric
    outward-peeled top & bottom steel flange curls (1:1 Panel 4 of ref_texture_fracture_sheet!),
    strictly retracting jagged teeth INWARD toward the chunk center so rest-state X-clearance
    remains strictly non-overlapping! Returns X positions of sheared end seams.
    """
    chunk_bm.verts.ensure_lookup_table()
    chunk_bm.faces.ensure_lookup_table()
    bmin, bmax = forge._bmesh_bounds(chunk_bm)
    mid_x = 0.5 * (bmin.x + bmax.x)
    mid_z = 0.5 * (bmin.z + bmax.z)

    cut_verts: Set[bmesh.types.BMVert] = set()
    seam_xs: List[float] = []
    for f in chunk_bm.faces:
        if f.material_index == 1 and f.normal.length_squared > 1e-8:
            seam_xs.append(f.calc_center_median().x)
            for v in f.verts:
                cut_verts.add(v)
    if not cut_verts:
        return []

    cut_pts = [v.co.copy() for v in cut_verts]
    reach = 0.30

    # 1. Serrate cut-face vertices INWARD along X to create a jagged ripped-metal tear profile (NO laser-flat plane!)
    for v in cut_verts:
        inward_x = -1.0 if v.co.x >= mid_x else 1.0
        # Deeper tear notch in central web vs jagged asymmetric lip on top/bottom flange wings!
        is_web = abs(v.co.y) < 0.065
        if is_web:
            retract = rng.uniform(0.032, 0.075)
        else:
            retract = rng.uniform(0.008, 0.052) * (1.25 if v.co.y > 0 else 0.85)
        v.co.x += inward_x * retract

    # 2. Peel BOTH top & bottom steel flange wings dramatically & asymmetrically outward near sheared ends!
    for v in chunk_bm.verts:
        d_min = min((v.co - cp).length for cp in cut_pts)
        if d_min < reach:
            t = (1.0 - d_min / reach) ** 2.0
            sz = 1.0 if v.co.z >= mid_z else -1.0
            sy = 1.0 if v.co.y >= 0.0 else -1.0
            wing_w = min(1.0, max(0.10, (abs(v.co.y) - 0.025) / 0.13))
            asym = 1.25 if (sy * sz > 0) else 0.78
            v.co.z += sz * flare_amp * asym * t * wing_w
            v.co.y += sy * (flare_amp * 0.72) * asym * t * wing_w

    bmesh.ops.recalc_face_normals(chunk_bm, faces=chunk_bm.faces)

    # Deduplicate distinct sheared end X coordinates (left end vs right end)
    distinct_xs: List[float] = []
    for sx in sorted(seam_xs):
        if not distinct_xs or abs(sx - distinct_xs[-1]) > 0.12:
            distinct_xs.append(sx)
    return distinct_xs


def generate_steel_riveted_shear_fracture(
    piece_id: str,
    size: Sequence[float],
    patterns: dict,
    bevel: float,
    target_chunks: int,
    shrink_margin: float,
    seed_value: int,
    variant_idx: int,
) -> List[bmesh.types.BMesh]:
    """
    True Riveted Structural Steel Shear & Ductile Buckling (1:1 Panel 4 of ref_texture_fracture_sheet!):
      - `beam`: 20-station wide-flange I-beam sheared jaggedly right across its mid-span bolted splice
        w/ jagged torn lips, dramatic asymmetric outward-curled top & bottom flanges, AND bolted 2x3
        riveted splice plates mounted RIGHT AT THE TORN SEAM EDGE!
      - `wall` / `floor_slab` / `door_wall`: cleaved STRICTLY along `grid_x`/`grid_y` bolted steel
        panel seams into warped/buckled riveted steel armor plates w/ jagged sheared seam teeth & rows
        of proud rivets hugging EVERY torn seam margin (ZERO brittle stone polygons!).
      - `truss_span` / `support_brace` / `curtain_wall` / `pillar` / `stairs`: structural flanged steel
        member tears w/ flared metal lips & riveted splice brackets!
    """
    rng = random.Random(seed_value)
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    half_gap = shrink_margin * 0.5
    steel_pat = patterns["steel"]
    sign = 1.0 if variant_idx == 1 else -1.0

    grid_xs = sorted(u_to_x(u) for u in steel_pat["grid_x"] if 0.1 < u < 0.9)
    grid_zs = sorted(v_to_z(v) for v in steel_pat["grid_y"] if 0.1 < v < 0.9)

    # 1. HERO STRUCTURAL STEEL I-BEAM (`beam_steel_frac_{a,b}` — Panel 4!)
    if piece_id == "beam":
        ibeam_bm = _build_subdivided_ibeam_bmesh(w, h, d, n_rings=22)
        pieces_work: List[bmesh.types.BMesh] = [ibeam_bm]
        # Bold 3-segment break tearing RIGHT through the central riveted splice plate (x=0.0) + one end shear!
        cut_xs = [0.0, -0.58] if variant_idx == 1 else [-0.08, 0.54]
        for gx in cut_xs:
            nxt = []
            for p in pieces_work:
                pmin, pmax = forge._bmesh_bounds(p)
                if pmin.x + 0.18 < gx < pmax.x - 0.18:
                    n_sh = Vector((1.0, rng.uniform(-0.15, 0.15), rng.uniform(-0.28, 0.28) * sign)).normalized()
                    res = forge._split_chunk_bsp(p, Vector((gx, 0.0, h * 0.5)), n_sh, half_gap * 2.0, interior_mat_idx=1, min_child_vol_frac=0.14)
                    if res is not None:
                        p.free()
                        nxt.extend(res)
                        continue
                nxt.append(p)
            pieces_work = nxt

        web_hy = hd * 0.22
        for cbm in pieces_work:
            cmin_pre, cmax_pre = forge._bmesh_bounds(cbm)
            seam_xs = _apply_ductile_ibeam_tear_and_curl(cbm, flare_amp=0.088, rng=rng)
            # Mount bolted 2x3 riveted web splice plates RIGHT AT THE TORN SEAM EDGE (exact Panel 4 detail!)
            for sx_seam in seam_xs:
                # Offset plate 11cm inward from the torn seam lip so rivets hug the ruptured fracture edge!
                inward = -1.0 if sx_seam > 0.5 * (cmin_pre.x + cmax_pre.x) else 1.0
                px_edge = sx_seam + inward * 0.042
                px_in = sx_seam + inward * 0.205
                x_lo, x_hi = min(px_edge, px_in), max(px_edge, px_in)
                if x_lo < cmin_pre.x + 0.02 or x_hi > cmax_pre.x - 0.02:
                    continue
                for sy in (-1.0, 1.0):
                    y0 = (web_hy - 0.004) if sy > 0 else -(web_hy + 0.024)
                    y1 = (web_hy + 0.024) if sy > 0 else -(web_hy - 0.004)
                    sp = forge.make_box_bmesh(x_lo, x_hi, y0, y1, h * 0.22, h * 0.78, mat_idx=0)
                    forge.apply_architectural_bevel(sp, 0.003, segments=1)
                    forge.merge_bmesh_with_material(cbm, sp, mat_idx=0)
                    ry = sy * (web_hy + 0.024)
                    # 2 columns x 3 rows of bold raised hexagonal rivets hugging the torn splice!
                    for rx_f in (0.28, 0.72):
                        rx = x_lo + (x_hi - x_lo) * rx_f
                        for rz in (h * 0.30, h * 0.50, h * 0.70):
                            forge.merge_bmesh_with_material(
                                cbm, forge.make_hex_bolt_head(Vector((rx, ry, rz)), Vector((0.0, sy, 0.0)), 0.015, 0.013, mat_idx=0), mat_idx=0
                            )
        return pieces_work

    # 2. RIVETED STRUCTURAL STEEL PLATES (`wall_steel`, `door_wall_steel` — ZERO brittle stone polygons!)
    if piece_id == "door_wall":
        ohw = min(forge.DOOR_OPEN_HALF_W, w * 0.34)
        oh = min(forge.DOOR_OPEN_H, h - 0.14)
        z_mid_l = grid_zs[1] if len(grid_zs) > 1 else 0.95
        z_mid_r = grid_zs[0] if (len(grid_zs) > 0 and variant_idx == 1) else (grid_zs[1] if len(grid_zs) > 1 else 1.05)
        door_rects = [
            (-hw, -ohw, 0.0, z_mid_l, False, False, False, True),
            (-hw, -ohw, z_mid_l, oh, False, False, True, True),
            (ohw, hw, 0.0, z_mid_r, False, False, False, True),
            (ohw, hw, z_mid_r, oh, False, False, True, True),
            (-hw, 0.0, oh, h, False, True, True, False),
            (0.0, hw, oh, h, True, False, True, False),
        ]
        plate_chunks: List[bmesh.types.BMesh] = []
        for x0, x1, z0, z1, t_l, t_r, t_b, t_t in door_rects:
            p_bm = _build_subdivided_steel_plate_bmesh(
                x0 + (half_gap if t_l else 0.0), x1 - (half_gap if t_r else 0.0),
                -hd, hd,
                z0 + (half_gap if t_b else 0.0), z1 - (half_gap if t_t else 0.0),
                nx=4, nz=4, torn_left=t_l, torn_right=t_r, torn_bot=t_b, torn_top=t_t, rng=rng,
            )
            plate_chunks.append(p_bm)
        return plate_chunks

    if piece_id == "wall":
        # Cleave strictly along real `grid_x` (-0.5, 0.0, +0.5) & `grid_y` (0.5, 1.0, 1.5) riveted panel seams!
        xs_grid = [-hw, grid_xs[0] if len(grid_xs) > 0 else -0.5, grid_xs[1] if len(grid_xs) > 1 else 0.0, grid_xs[2] if len(grid_xs) > 2 else 0.5, hw]
        zs_grid = [0.0, grid_zs[0] if len(grid_zs) > 0 else 0.5, grid_zs[1] if len(grid_zs) > 1 else 1.0, grid_zs[2] if len(grid_zs) > 2 else 1.5, h]
        if variant_idx == 1:
            panel_rects = [
                (0, 2, 0, 2), (2, 4, 0, 1), (2, 4, 1, 2),
                (0, 1, 2, 4), (1, 3, 2, 3), (3, 4, 2, 4),
                (1, 3, 3, 4),
            ]
        else:
            panel_rects = [
                (0, 1, 0, 2), (1, 3, 0, 1), (3, 4, 0, 2),
                (1, 3, 1, 3), (0, 2, 2, 4), (2, 4, 3, 4),
                (3, 4, 2, 3),
            ]
        plate_chunks = []
        for ix0, ix1, iz0, iz1 in panel_rects:
            x0, x1 = xs_grid[ix0], xs_grid[ix1]
            z0, z1 = zs_grid[iz0], zs_grid[iz1]
            t_l, t_r = (ix0 > 0), (ix1 < 4)
            t_b, t_t = (iz0 > 0), (iz1 < 4)
            p_bm = _build_subdivided_steel_plate_bmesh(
                x0 + (half_gap if t_l else 0.0), x1 - (half_gap if t_r else 0.0),
                -hd, hd,
                z0 + (half_gap if t_b else 0.0), z1 - (half_gap if t_t else 0.0),
                nx=5, nz=5, torn_left=t_l, torn_right=t_r, torn_bot=t_b, torn_top=t_t, rng=rng,
            )
            plate_chunks.append(p_bm)
        return plate_chunks

    # 3. RIVETED STEEL FLOOR DECK (`floor_slab_steel` — warped bolted deck plates strictly on grid_x/grid_y!)
    if piece_id == "floor_slab":
        xs_grid = [-hw, -0.5, 0.0, 0.5, hw]
        ys_grid = [-hd, -0.5, 0.0, 0.5, hd]
        rects = [(0, 2, 0, 2), (2, 4, 0, 2), (0, 2, 2, 4), (2, 4, 2, 4)] if variant_idx == 1 else [(0, 2, 0, 3), (2, 4, 0, 2), (0, 2, 3, 4), (2, 4, 2, 4)]
        chunks_fs: List[bmesh.types.BMesh] = []
        for ix0, ix1, iy0, iy1 in rects:
            # Build horizontal warped steel deck plate (reuse plate builder in XZ then rotate 90 deg around X!)
            x0, x1 = xs_grid[ix0] + (half_gap if ix0 > 0 else 0.0), xs_grid[ix1] - (half_gap if ix1 < 4 else 0.0)
            y0, y1 = ys_grid[iy0] + (half_gap if iy0 > 0 else 0.0), ys_grid[iy1] - (half_gap if iy1 < 4 else 0.0)
            bm_p = _build_subdivided_steel_plate_bmesh(x0, x1, -h * 0.5, h * 0.5, y0, y1, nx=4, nz=4, torn_left=(ix0 > 0), torn_right=(ix1 < 4), torn_bot=(iy0 > 0), torn_top=(iy1 < 4), rng=rng)
            # Rotate +90 deg about X so plate lies horizontally in XY with thickness Z in [0, h]
            from mathutils import Matrix
            bmesh.ops.rotate(bm_p, cent=Vector((0, 0, 0)), matrix=Matrix.Rotation(math.pi * 0.5, 3, "X"), verts=bm_p.verts)
            bmesh.ops.translate(bm_p, verts=bm_p.verts, vec=Vector((0.0, 0.0, h * 0.5)))
            bmesh.ops.recalc_face_normals(bm_p, faces=bm_p.faces)
            # Tag top deck face as RoofMembrane (slot 3 -> remapped to slot 2 on steel!)
            for f in bm_p.faces:
                if f.normal.z > 0.78 and f.calc_center_median().z > h * 0.75:
                    f.material_index = 3
            chunks_fs.append(bm_p)
        return chunks_fs

    # 4. STRUCTURAL TRUSS / BRACE / CURTAIN / PILLAR / STAIRS STEEL MEMBERS (sheared flanged steel members + rivets!)
    sub_parts = forge.build_convex_fracture_parts(piece_id, size, bevel, shrink_margin)
    pieces_work = list(sub_parts)
    # Shear each structural steel sub-member cleanly across its mid-span bolted splice into riveted sheared steel struts!
    out_chunks: List[bmesh.types.BMesh] = []
    for idx_m, part in enumerate(pieces_work):
        pmin, pmax = forge._bmesh_bounds(part)
        ext = pmax - pmin
        long_ax = max(range(3), key=lambda i: ext[i])
        if ext[long_ax] > 0.65:
            cut_pos = 0.5 * (pmin + pmax)
            cut_pos[long_ax] += rng.uniform(-0.16, 0.16) * sign
            n_sh = Vector((0.0, 0.0, 0.0))
            n_sh[long_ax] = 1.0
            n_sh[(long_ax + 1) % 3] = rng.uniform(-0.24, 0.24)
            n_sh.normalize()
            res = forge._split_chunk_bsp(part, cut_pos, n_sh, half_gap * 1.6, interior_mat_idx=1, min_child_vol_frac=0.18)
            if res is not None:
                part.free()
                out_chunks.extend(res)
                continue
        out_chunks.append(part)

    # Add visible bolted steel splice rivets near sheared ends on truss/brace/curtain/pillar members!
    for cbm in out_chunks:
        cbm.faces.ensure_lookup_table()
        cut_centers = [f.calc_center_median() for f in cbm.faces if f.material_index == 1]
        if not cut_centers:
            continue
        ext_faces = sorted([f for f in cbm.faces if f.material_index == 0 and f.calc_area() >= 0.02], key=lambda f: f.calc_area(), reverse=True)
        for face in ext_faces[:2]:
            fn = face.normal.normalized()
            fc = face.calc_center_median()
            # Pull rivet row close to the sheared cut face (hugging the fracture seam!)
            nearest_cut = min(cut_centers, key=lambda cp: (cp - fc).length)
            riv_base = fc.lerp(nearest_cut, 0.58)
            tang = fn.cross(Vector((0, 0, 1)) if abs(fn.z) < 0.85 else Vector((1, 0, 0))).normalized()
            for off_k in (-0.045, 0.0, 0.045):
                forge.merge_bmesh_with_material(cbm, forge.make_hex_bolt_head(riv_base + tang * off_k, fn, 0.014, 0.011, mat_idx=0), mat_idx=0)
    return out_chunks


# ==============================================================================
# ENGINE 5: GLASS — Asymmetric Organic Spiderweb + Staggered Oblique Rings & Long Daggers!
# ==============================================================================

def generate_glass_spiderweb_fracture(
    piece_id: str,
    size: Sequence[float],
    patterns: dict,
    shrink_margin: float,
    seed_value: int,
    variant_idx: int,
) -> List[bmesh.types.BMesh]:
    """
    Organic Asymmetric Tempered Glass Spiderweb Fracture (1:1 Panel 5 of ref_texture_fracture_sheet!):
      - Off-center organic impact epicenter (`(0.41, 0.56)` / `(0.59, 0.43)`) — NEVER dead-center dartboard!
      - Irregular radial spoke spacing (`12°-38°` mixing razor needle wedges w/ wider outer shards!)
      - Independently STAGGERED & ±14°-tilted concentric ring chords per sector (ZERO uniform circular rings!)
      - Leaves 4-5 long unbroken full-length razor-sharp triangular glass daggers shooting to outer edges!
    """
    rng = random.Random(seed_value)
    w, h, d = size
    half_gap = shrink_margin * 0.5
    is_horizontal = (piece_id == "floor_slab")

    if piece_id == "glass_pane":
        base_bm = forge.build_glass_pane_bmesh(w, h, d)
    else:
        if is_horizontal:
            base_bm = forge.make_box_bmesh(-w * 0.5, w * 0.5, -d * 0.5, d * 0.5, 0.0, min(h, 0.14), mat_idx=0)
        else:
            base_bm = forge.make_box_bmesh(-w * 0.5, w * 0.5, -min(d, 0.06) * 0.5, min(d, 0.06) * 0.5, 0.0, h, mat_idx=0)

    bmin, bmax = forge._bmesh_bounds(base_bm)
    ext = bmax - bmin

    # Off-center organic impact epicenter (exact Panel 5 feel!)
    ic_u, ic_v = (0.42, 0.55) if variant_idx == 1 else (0.58, 0.44)
    if is_horizontal:
        epicenter = Vector((bmin.x + ext.x * ic_u, bmin.y + ext.y * ic_v, 0.5 * (bmin.z + bmax.z)))
        span_r = 0.5 * max(ext.x, ext.y)
    else:
        epicenter = Vector((bmin.x + ext.x * ic_u, 0.5 * (bmin.y + bmax.y), bmin.z + ext.z * (1.0 - ic_v)))
        span_r = 0.5 * max(ext.x, ext.z)

    # Irregular organic spoke angles (mixing 14-deg needle wedges with 34-deg wide outer panes -> ZERO bicycle-wheel symmetry!)
    base_gaps = [16, 28, 19, 36, 14, 25, 33, 17, 29, 21, 35, 15, 27, 23, 22]
    total_g = sum(base_gaps)
    angles_deg: List[float] = []
    acc = 7.0 if variant_idx == 1 else 23.0
    for g in base_gaps:
        angles_deg.append(acc % 360.0)
        acc += (g * 360.0) / total_g
    angles_rad = sorted(math.radians(a) for a in angles_deg)

    chunks: List[bmesh.types.BMesh] = []
    n_spokes = len(angles_rad)
    # 4-5 sectors remain LONG UNBROKEN RAZOR-SHARP TRIANGULAR DAGGERS shooting to outer pane corners!
    long_dagger_sectors = {1, 5, 8, 12} if variant_idx == 1 else {0, 4, 9, 13}

    for i in range(n_spokes):
        a0 = angles_rad[i]
        a1 = angles_rad[(i + 1) % n_spokes]
        span = (a1 - a0) % (2.0 * math.pi)
        if span <= 0.08 or span >= math.pi - 0.05:
            continue
        a_mid = a0 + span * 0.5

        if is_horizontal:
            n0 = Vector((math.sin(a0), -math.cos(a0), 0.0)).normalized()
            n1 = Vector((-math.sin(a1), math.cos(a1), 0.0)).normalized()
            radial_dir = Vector((math.cos(a_mid), math.sin(a_mid), 0.0)).normalized()
            tang_dir = Vector((-math.sin(a_mid), math.cos(a_mid), 0.0)).normalized()
        else:
            n0 = Vector((math.sin(a0), 0.0, -math.cos(a0))).normalized()
            n1 = Vector((-math.sin(a1), 0.0, math.cos(a1))).normalized()
            radial_dir = Vector((math.cos(a_mid), 0.0, math.sin(a_mid))).normalized()
            tang_dir = Vector((-math.sin(a_mid), 0.0, math.cos(a_mid))).normalized()

        w1 = forge._clip_half_space(base_bm, epicenter - n0 * (half_gap * 0.72), n0, interior_mat_idx=0)
        if w1 is None:
            continue
        wedge = forge._clip_half_space(w1, epicenter - n1 * (half_gap * 0.72), n1, interior_mat_idx=0)
        w1.free()
        if wedge is None:
            continue

        # Irregular jagged central bullet/impact hole (varies per spoke between 0.08*span_r and 0.19*span_r!)
        r_hole_i = span_r * rng.uniform(0.08, 0.19)
        hole_tilt = rng.uniform(-0.22, 0.22)
        hole_n = (-(radial_dir + tang_dir * hole_tilt)).normalized()
        crater_cut = forge._clip_half_space(wedge, epicenter + radial_dir * r_hole_i, hole_n, interior_mat_idx=0)
        if crater_cut is not None:
            wedge.free()
            wedge = crater_cut

        if i in long_dagger_sectors:
            # Leave as a dramatic full-length unbroken razor-sharp triangular glass dagger!
            chunks.append(wedge)
            continue

        # Independently staggered concentric cobweb chords per sector w/ ±15 deg oblique tilt (ZERO dartboard rings!)
        # Alternating sectors get 1 or 2 staggered chords at wildly distinct radii!
        if i % 3 == 0:
            ring_targets = [span_r * rng.uniform(0.28, 0.44), span_r * rng.uniform(0.62, 0.84)]
        else:
            ring_targets = [span_r * rng.uniform(0.42, 0.68)]

        cur_pieces = [wedge]
        for r_t in ring_targets:
            tilt = math.radians(rng.uniform(-16.0, 16.0))
            chord_n = (radial_dir * math.cos(tilt) + tang_dir * math.sin(tilt)).normalized()
            nxt_p = []
            for seg in cur_pieces:
                res = forge._split_chunk_bsp(
                    seg, epicenter + radial_dir * r_t, chord_n,
                    half_gap * 0.70, interior_mat_idx=0, min_child_vol_frac=0.025,
                )
                if res is not None:
                    seg.free()
                    nxt_p.extend(res)
                else:
                    nxt_p.append(seg)
            cur_pieces = nxt_p
        chunks.extend(cur_pieces)

    base_bm.free()
    return chunks


# ==============================================================================
# Export Pipeline for Texture-Driven Per-Material Fractured GLBs
# ==============================================================================

def export_material_fractured_glb(
    piece_id: str,
    mat_family: str,
    size: Sequence[float],
    bevel: float,
    chunk_count: int,
    variant_suffix: str,
    variant_idx: int,
    seed_value: int,
    shrink_margin: float,
    patterns: dict,
    out_dir: Path,
    filename_override: Optional[str] = None,
) -> dict:
    forge.clear_scene()
    mats = forge.get_canonical_materials()
    is_glass = (mat_family == "glass")

    if mat_family == "brick":
        chunks = generate_brick_mortar_fracture(piece_id, size, patterns, shrink_margin, seed_value, variant_idx)
    elif mat_family == "wood":
        chunks = generate_wood_plank_splinter_fracture(piece_id, size, patterns, bevel, shrink_margin, seed_value, variant_idx)
    elif mat_family == "concrete":
        chunks = generate_concrete_formwork_fracture(piece_id, size, patterns, bevel, chunk_count, shrink_margin, seed_value, variant_idx)
    elif mat_family == "steel":
        chunks = generate_steel_riveted_shear_fracture(piece_id, size, patterns, bevel, chunk_count, shrink_margin, seed_value, variant_idx)
    elif mat_family == "glass":
        chunks = generate_glass_spiderweb_fracture(piece_id, size, patterns, shrink_margin, seed_value, variant_idx)
    else:
        raise ValueError(f"Unknown material family: {mat_family}")

    if not chunks:
        raise RuntimeError(f"0 chunks generated for {piece_id}_{mat_family}_{variant_suffix}")

    chunk_stats: List[Tuple[bmesh.types.BMesh, float, Vector]] = []
    total_vol = 0.0
    for idx, cbm in enumerate(chunks):
        ok, st = forge.check_bmesh_watertight(cbm, f"{piece_id}_{mat_family}_{variant_suffix}/Chunk_{idx:02d}")
        if not ok:
            raise RuntimeError(f"Watertight check failed: {st}")
        vol, centroid = forge.compute_bmesh_volume_and_centroid(cbm)
        total_vol += vol
        chunk_stats.append((cbm, vol, centroid))

    # Concrete reinforced pieces get bent protruding + cross-tied steel Rebar rods!
    want_rebar = (mat_family == "concrete") and (piece_id in forge.REBAR_PIECE_IDS)
    is_road = (piece_id == "road_deck") and (not is_glass)
    is_floor = (piece_id == "floor_slab") and (mat_family in ("concrete", "steel"))
    is_roof = (piece_id == "sloped_roof") and (not is_glass)
    rebar_rng = random.Random(seed_value ^ 0x51A7BEEF)
    total_rebar_rods = 0

    chunk_objs: List[bpy.types.Object] = []
    for idx, (cbm, vol, centroid) in enumerate(chunk_stats):
        rods_in_chunk = 0
        if want_rebar:
            rods_in_chunk = _add_cross_tied_rebar_to_chunk(
                cbm, rebar_rng, min_rods=3, max_rods=6, is_horizontal_slab=(piece_id in ("floor_slab", "road_deck"))
            )
            total_rebar_rods += rods_in_chunk
            ok_r, st_r = forge.check_bmesh_watertight(cbm, f"{piece_id}_{mat_family}/Chunk_{idx:02d}+rebar")
            if not ok_r:
                raise RuntimeError(f"Rebar watertight check failed: {st_r}")

        # Apply canonical 2.0m-locked UVs BEFORE recentering around chunk COM so UVs stay pixel-locked!
        apply_canonical_2m_uvs(cbm)
        bmesh.ops.translate(cbm, verts=cbm.verts, vec=-centroid)
        mass_ratio = vol / max(1e-8, total_vol)

        if is_glass:
            chunk_mats = [mats[forge.MAT_GLASS_PANE]]
        elif is_road and rods_in_chunk > 0:
            chunk_mats = [mats[forge.MAT_OUTER_FACADE], mats[forge.MAT_FRACTURE_INTERIOR], mats[forge.MAT_REBAR], mats[forge.MAT_ASPHALT_ROAD]]
        elif is_floor and rods_in_chunk > 0:
            chunk_mats = [mats[forge.MAT_OUTER_FACADE], mats[forge.MAT_FRACTURE_INTERIOR], mats[forge.MAT_REBAR], mats[forge.MAT_ROOF_MEMBRANE]]
        elif is_floor and mat_family == "steel":
            # Remap slot 3 -> slot 2 (no rebar on steel)
            for f in cbm.faces:
                if f.material_index == 3:
                    f.material_index = 2
            chunk_mats = [mats[forge.MAT_OUTER_FACADE], mats[forge.MAT_FRACTURE_INTERIOR], mats[forge.MAT_ROOF_MEMBRANE]]
        elif is_roof:
            chunk_mats = [mats[forge.MAT_OUTER_FACADE], mats[forge.MAT_FRACTURE_INTERIOR], mats[forge.MAT_ROOF_SHINGLE]]
        elif rods_in_chunk > 0:
            chunk_mats = [mats[forge.MAT_OUTER_FACADE], mats[forge.MAT_FRACTURE_INTERIOR], mats[forge.MAT_REBAR]]
        else:
            # Ensure no stray mat_idx > 1 on non-rebar chunks
            for f in cbm.faces:
                if f.material_index > 1:
                    f.material_index = 0
            chunk_mats = [mats[forge.MAT_OUTER_FACADE], mats[forge.MAT_FRACTURE_INTERIOR]]

        obj = forge.finalize_bmesh_to_object(
            name=f"Chunk_{idx:02d}",
            bm=cbm,
            materials=chunk_mats,
            location=centroid,
            flat_shaded=True,
            use_weighted_normals=False,
            extras={
                "piece_id": piece_id,
                "material_family": mat_family,
                "variant": variant_suffix,
                "chunk_index": idx,
                "chunk_volume_m3": round(vol, 6),
                "chunk_mass_ratio": round(mass_ratio, 6),
                "rebar_rod_count": rods_in_chunk,
            },
        )
        chunk_objs.append(obj)

    fname = filename_override or f"{piece_id}_{mat_family}_{variant_suffix}.glb"
    out_path = out_dir / "fractured" / fname
    forge.export_objects_glb(chunk_objs, out_path)
    nbytes, _nodes, mat_names, gmin, gmax = forge.inspect_glb_summary(out_path)
    return {
        "file": str(out_path),
        "bytes": nbytes,
        "chunks": len(chunk_objs),
        "rebar_rods": total_rebar_rods,
        "materials": mat_names,
        "total_vol_m3": round(total_vol, 4),
    }


def main() -> int:
    argv = sys.argv
    script_args = argv[argv.index("--") + 1 :] if "--" in argv else []
    parser = argparse.ArgumentParser(description="Wave 8 Phase B Texture-Driven Per-Material Fracture Generator")
    parser.add_argument("--material", type=str, default="all", help="Single material family (brick/wood/concrete/steel/glass) or 'all'")
    parser.add_argument("--piece", type=str, default="all", help="Single piece ID or 'all'")
    parser.add_argument("--shrink", type=float, default=0.006, help="Inter-chunk clearance margin (default: 0.006m)")
    parser.add_argument("--seed", type=int, default=20261227, help="Base deterministic RNG seed")
    parser.add_argument("--out-dir", type=str, default=None)
    args = parser.parse_args(script_args)

    repo_root = Path(__file__).resolve().parent.parent
    out_dir = Path(args.out_dir) if args.out_dir else (repo_root / "assets" / "meshes")
    patterns = load_texture_patterns(repo_root)
    pieces_dict = {p["id"]: p for p in forge.DEFAULT_PIECES}

    mat_filter = args.material.strip().lower()
    piece_filter = args.piece.strip().lower()

    print(f"[TexFracture] Wave 8 Phase B | Blender {bpy.app.version_string} | material='{mat_filter}' | piece='{piece_filter}'")
    total_built = 0

    for mat_family, piece_ids in MATERIAL_PIECE_MATRIX.items():
        if mat_filter != "all" and mat_filter != mat_family:
            continue
        for pid in piece_ids:
            if piece_filter != "all" and piece_filter != pid:
                continue
            spec = pieces_dict[pid]
            size = forge.resolve_wave8_size(pid, spec["size_meters"])
            bevel = float(spec.get("bevel_width", 0.014))
            n_chunks = int(spec.get("fracture_chunk_count", 9))

            for v_idx, v_suffix in enumerate(("frac_a", "frac_b")):
                seed_val = forge._deterministic_seed(args.seed, f"{pid}_{mat_family}", v_idx + 1)
                info = export_material_fractured_glb(
                    piece_id=pid,
                    mat_family=mat_family,
                    size=size,
                    bevel=bevel,
                    chunk_count=n_chunks,
                    variant_suffix=v_suffix,
                    variant_idx=v_idx + 1,
                    seed_value=seed_val,
                    shrink_margin=args.shrink,
                    patterns=patterns,
                    out_dir=out_dir,
                )
                total_built += 1
                print(
                    f"  [TEX-FRAC] {Path(info['file']).name:34s} ({info['bytes']:6d} B) "
                    f"chunks={info['chunks']:2d} rebar={info['rebar_rods']:2d} mats={info['materials']}"
                )

    # Also regenerate `glass_pane_frac_a.glb` with the exact 14-spoke spiderweb + concentric ring fracture!
    if (mat_filter in ("all", "glass")) and (piece_filter in ("all", "glass_pane", "window_wall", "curtain_wall")):
        ww_size = forge.resolve_wave8_size("window_wall", [2.0, 2.0, 0.28])
        pw, ph, pd, _z0 = forge.get_window_glass_dims(ww_size)
        g_info = export_material_fractured_glb(
            piece_id="glass_pane",
            mat_family="glass",
            size=[pw, ph, pd],
            bevel=0.002,
            chunk_count=20,
            variant_suffix="frac_a",
            variant_idx=1,
            seed_value=forge._deterministic_seed(args.seed, "glass_pane_spiderweb", 1),
            shrink_margin=args.shrink,
            patterns=patterns,
            out_dir=out_dir,
            filename_override="glass_pane_frac_a.glb",
        )
        total_built += 1
        print(
            f"  [TEX-FRAC] {Path(g_info['file']).name:34s} ({g_info['bytes']:6d} B) "
            f"chunks={g_info['chunks']:2d} mats={g_info['materials']}"
        )

    print(f"[TexFracture] SUCCESS: Built {total_built} texture-driven per-material fractured GLBs (100% watertight)!")
    return 0


if __name__ == "__main__":
    sys.exit(main())
