#!/usr/bin/env python3
"""
Custom Engine #1 (Wave 4 Cinema Realism Overhaul):
Scripted Blender Python Fracture & Piece Forge
================================================================
Headless Blender 4.0+ generator for the Isometric Destruction Sandbox.

Generates:
  1. Interlocking, high-detail architectural intact meshes in `assets/meshes/intact/*.glb`
     (real-world Godot scale 1 unit = 1m, bottom-center origin (0, 0, 0), flush interlocking
     2.0m grid ends, sculpted relief courses/plinths/crowns, extruded window sills/lintels,
     dark-anodized `FrameMetal` + 2x2 mullions + recessed `GlassPane`, fluted columns,
     overhanging drip-edge floor slabs, bolted steel I-beams with stiffener ribs,
     standing-seam corrugated sloped roofs with overlapping ridge caps, 8-step stairs with
     side stringers, and gusseted diagonal truss I-struts with rivets).
  2. Sharp triangular / tetrahedral / diagonal-wedge jagged 3D fracture chunks in
     `assets/meshes/fractured/` (`*_frac_a.glb`, `*_frac_b.glb`, plus 16-shard triangular
     dagger `glass_pane_frac_a.glb`), honoring `GrainStretch` with exact 0.006m inter-chunk
     clearance so Godot Jolt convex hulls never explode on spawn:
       - Slot 0: `OuterFacade` (original exterior architectural faces)
       - Slot 1: `FractureInterior` (newly generated oblique bisect cut faces)
       - Slot 2: `Rebar` (3-5 bent/jagged dark steel rebar rods protruding 0.16-0.42m from
                 cut faces on `wall`, `floor_slab`, `pillar`, and `window_wall` chunks)

Usage:
  blender --background --python tools/blender_fracture_forge.py
  blender --background --python tools/blender_fracture_forge.py -- --piece wall --chunks 12 --bevel 0.02
"""

from __future__ import annotations

import argparse
import json
import math
import random
import struct
import sys
from pathlib import Path
from typing import Dict, List, Optional, Sequence, Tuple

import bpy
import bmesh
from mathutils import Matrix, Vector


# ==============================================================================
# Canonical Material Slot Names (synced across Blender, StructuralMeshFactory, PbrMaterialFactory)
# ==============================================================================

MAT_OUTER_FACADE = "OuterFacade"
MAT_FRACTURE_INTERIOR = "FractureInterior"
MAT_REBAR = "Rebar"
MAT_FRAME_METAL = "FrameMetal"
MAT_GLASS_PANE = "GlassPane"

REBAR_PIECE_IDS = frozenset({"wall", "floor_slab", "pillar", "window_wall"})


# ==============================================================================
# Fallback Catalog (mirrors src/Data/SandboxDataCatalog.cs + Wave 4 interlocking dims)
# ==============================================================================

DEFAULT_PIECES: List[dict] = [
    {
        "id": "wall",
        "display_name": "Wall",
        "size_meters": [2.0, 2.0, 0.36],
        "has_glass_pane": False,
        "bevel_width": 0.018,
        "fracture_chunk_count": 9,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/wall.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/wall_frac_a.glb",
            "res://assets/meshes/fractured/wall_frac_b.glb",
        ],
    },
    {
        "id": "window_wall",
        "display_name": "Window Wall",
        "size_meters": [2.0, 2.0, 0.36],
        "has_glass_pane": True,
        "bevel_width": 0.018,
        "fracture_chunk_count": 8,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/window_wall.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/window_wall_frac_a.glb",
            "res://assets/meshes/fractured/window_wall_frac_b.glb",
        ],
    },
    {
        "id": "pillar",
        "display_name": "Pillar",
        "size_meters": [0.62, 2.0, 0.62],
        "has_glass_pane": False,
        "bevel_width": 0.016,
        "fracture_chunk_count": 6,
        "grain_stretch": [0.6, 2.2, 0.6],
        "intact_mesh_path": "res://assets/meshes/intact/pillar.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/pillar_frac_a.glb",
            "res://assets/meshes/fractured/pillar_frac_b.glb",
        ],
    },
    {
        "id": "floor_slab",
        "display_name": "Floor Slab",
        "size_meters": [2.04, 0.36, 2.04],
        "has_glass_pane": False,
        "bevel_width": 0.016,
        "fracture_chunk_count": 10,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/floor_slab.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/floor_slab_frac_a.glb",
            "res://assets/meshes/fractured/floor_slab_frac_b.glb",
        ],
    },
    {
        "id": "beam",
        "display_name": "Beam / Girder",
        "size_meters": [2.0, 0.44, 0.44],
        "has_glass_pane": False,
        "bevel_width": 0.014,
        "fracture_chunk_count": 6,
        "grain_stretch": [2.4, 0.6, 0.6],
        "intact_mesh_path": "res://assets/meshes/intact/beam.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/beam_frac_a.glb",
            "res://assets/meshes/fractured/beam_frac_b.glb",
        ],
    },
    {
        "id": "sloped_roof",
        "display_name": "Sloped Roof",
        "size_meters": [2.04, 2.04, 2.04],
        "has_glass_pane": False,
        "bevel_width": 0.016,
        "fracture_chunk_count": 8,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/sloped_roof.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/sloped_roof_frac_a.glb",
            "res://assets/meshes/fractured/sloped_roof_frac_b.glb",
        ],
    },
    {
        "id": "stairs",
        "display_name": "Stairs / Ramp",
        "size_meters": [2.0, 2.0, 2.0],
        "has_glass_pane": False,
        "bevel_width": 0.014,
        "fracture_chunk_count": 8,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/stairs.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/stairs_frac_a.glb",
            "res://assets/meshes/fractured/stairs_frac_b.glb",
        ],
    },
    {
        "id": "support_brace",
        "display_name": "Support Brace",
        "size_meters": [2.0, 2.0, 0.36],
        "has_glass_pane": False,
        "bevel_width": 0.014,
        "fracture_chunk_count": 6,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/support_brace.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/support_brace_frac_a.glb",
            "res://assets/meshes/fractured/support_brace_frac_b.glb",
        ],
    },
]

# Minimum Wave 4 interlocking dimensions so catalog.json nominal sizes still get
# architectural overhangs & flush trim alignment without shrinking custom edits.
WAVE4_MIN_DIMS: Dict[str, Tuple[float, float, float]] = {
    "wall": (2.00, 2.00, 0.36),
    "window_wall": (2.00, 2.00, 0.36),
    "pillar": (0.62, 2.00, 0.62),
    "floor_slab": (2.04, 0.36, 2.04),
    "beam": (2.00, 0.44, 0.44),
    "sloped_roof": (2.04, 2.04, 2.04),
    "stairs": (2.00, 2.00, 2.00),
    "support_brace": (2.00, 2.00, 0.36),
}

DEFAULT_PROPS: List[dict] = [
    {
        "id": "explosive_barrel",
        "display_name": "Explosive Barrel",
        "radius": 0.38,
        "height": 1.05,
        "albedo_hex": "#C9392C",
        "mesh_path": "res://assets/meshes/intact/explosive_barrel.glb",
    },
    {
        "id": "fuel_tank",
        "display_name": "Pressurized Fuel Tank",
        "radius": 0.56,
        "height": 1.85,
        "albedo_hex": "#D97B1E",
        "mesh_path": "res://assets/meshes/intact/fuel_tank.glb",
    },
    {
        "id": "drop_weight",
        "display_name": "Heavy Drop-Weight",
        "radius": 1.10,
        "height": 1.35,
        "albedo_hex": "#2E343B",
        "mesh_path": "res://assets/meshes/intact/drop_weight.glb",
    },
]

# Window opening proportions relative to window_wall size_meters [W, H, D]
WINDOW_JAMB_FRAC = 0.20     # 0.40m jambs on 2m wall -> 1.20m clear opening
WINDOW_SILL_FRAC = 0.31     # 0.62m sill height
WINDOW_LINTEL_FRAC = 0.17   # 0.34m top lintel -> 1.04m clear opening height
WINDOW_FRAME_THICK = 0.052  # Dark-anodized perimeter aluminum casing thickness
GLASS_THICKNESS = 0.032
GLASS_CHUNK_COUNT = 16      # 16 razor-sharp triangular glass daggers!


# ==============================================================================
# JSON Loading & Key Normalization
# ==============================================================================

def _to_snake_key(key: str) -> str:
    out: List[str] = []
    for idx, ch in enumerate(key):
        if ch.isupper() and idx > 0 and key[idx - 1] != "_":
            prev_lower = key[idx - 1].islower()
            next_lower = (idx + 1 < len(key) and key[idx + 1].islower())
            if prev_lower or next_lower:
                out.append("_")
        out.append(ch.lower())
    return "".join(out)


def _normalize_record(rec: dict) -> dict:
    return {_to_snake_key(k): v for k, v in rec.items()}


def resolve_piece_size(pid: str, raw_size: Sequence[float]) -> List[float]:
    sz = [float(raw_size[0]), float(raw_size[1]), float(raw_size[2])]
    if pid in WAVE4_MIN_DIMS:
        mins = WAVE4_MIN_DIMS[pid]
        return [max(sz[0], mins[0]), max(sz[1], mins[1]), max(sz[2], mins[2])]
    return sz


def load_catalogs(
    catalog_path: Path, props_path: Path
) -> Tuple[Dict[str, dict], Dict[str, dict]]:
    pieces: Dict[str, dict] = {p["id"]: dict(p) for p in DEFAULT_PIECES}
    props: Dict[str, dict] = {p["id"]: dict(p) for p in DEFAULT_PROPS}

    if catalog_path.is_file():
        try:
            raw = json.loads(catalog_path.read_text(encoding="utf-8"))
            items = raw if isinstance(raw, list) else raw.get("pieces", [])
            for item in items:
                norm = _normalize_record(item)
                pid = norm.get("id")
                if pid:
                    merged = dict(pieces.get(pid, {}))
                    merged.update(norm)
                    pieces[pid] = merged
            print(f"[FractureForge] Loaded piece catalog overrides from {catalog_path}")
        except Exception as exc:
            print(f"[FractureForge] WARN: Failed reading {catalog_path} ({exc}); using defaults.")

    if props_path.is_file():
        try:
            raw = json.loads(props_path.read_text(encoding="utf-8"))
            items = raw if isinstance(raw, list) else raw.get("props", [])
            for item in items:
                norm = _normalize_record(item)
                pid = norm.get("id")
                if pid:
                    merged = dict(props.get(pid, {}))
                    merged.update(norm)
                    props[pid] = merged
            print(f"[FractureForge] Loaded prop catalog overrides from {props_path}")
        except Exception as exc:
            print(f"[FractureForge] WARN: Failed reading {props_path} ({exc}); using defaults.")

    return pieces, props


# ==============================================================================
# Blender Scene & Material Helpers
# ==============================================================================

def clear_scene() -> None:
    bpy.ops.wm.read_factory_settings(use_empty=True)


def hex_to_linear_rgba(hex_str: str, alpha: float = 1.0) -> Tuple[float, float, float, float]:
    s = hex_str.strip().lstrip("#")
    if len(s) != 6:
        return (0.62, 0.64, 0.67, alpha)
    r = int(s[0:2], 16) / 255.0
    g = int(s[2:4], 16) / 255.0
    b = int(s[4:6], 16) / 255.0

    def srgb_to_lin(c: float) -> float:
        return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4

    return (srgb_to_lin(r), srgb_to_lin(g), srgb_to_lin(b), alpha)


def make_pbr_material(
    name: str,
    albedo_hex: str = "#9EA4AA",
    roughness: float = 0.80,
    metallic: float = 0.04,
    transmission: float = 0.0,
    alpha: float = 1.0,
) -> bpy.types.Material:
    mat = bpy.data.materials.get(name)
    if mat is None:
        mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    bsdf = mat.node_tree.nodes.get("Principled BSDF")
    if bsdf is not None:
        bsdf.inputs["Base Color"].default_value = hex_to_linear_rgba(albedo_hex, 1.0)
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic
        if "Transmission Weight" in bsdf.inputs:
            bsdf.inputs["Transmission Weight"].default_value = transmission
        if "Alpha" in bsdf.inputs:
            bsdf.inputs["Alpha"].default_value = alpha
    if alpha < 0.99 or transmission > 0.05:
        mat.blend_method = "BLEND"
    return mat


def get_canonical_materials() -> Dict[str, bpy.types.Material]:
    return {
        MAT_OUTER_FACADE: make_pbr_material(
            MAT_OUTER_FACADE, albedo_hex="#9EA4AA", roughness=0.82, metallic=0.04
        ),
        MAT_FRACTURE_INTERIOR: make_pbr_material(
            MAT_FRACTURE_INTERIOR, albedo_hex="#7A7D80", roughness=0.94, metallic=0.01
        ),
        MAT_REBAR: make_pbr_material(
            MAT_REBAR, albedo_hex="#473830", roughness=0.58, metallic=0.86
        ),
        MAT_FRAME_METAL: make_pbr_material(
            MAT_FRAME_METAL, albedo_hex="#232830", roughness=0.30, metallic=0.88
        ),
        MAT_GLASS_PANE: make_pbr_material(
            MAT_GLASS_PANE, albedo_hex="#86BCCB", roughness=0.07, metallic=0.06, transmission=0.78, alpha=0.36
        ),
    }


def apply_box_projected_uvs(
    bm: bmesh.types.BMesh,
    world_offset: Vector = Vector((0.0, 0.0, 0.0)),
    uv_scale: float = 1.0,
) -> None:
    """World-scale box-projected UVs (1m = 1.0 UV unit) matching triplanar PBR shaders."""
    uv_layer = bm.loops.layers.uv.verify()
    bm.faces.ensure_lookup_table()
    for face in bm.faces:
        n = face.normal
        ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
        for loop in face.loops:
            p = loop.vert.co + world_offset
            if az >= ax and az >= ay:
                u, v = p.x * uv_scale, p.y * uv_scale
            elif ax >= ay:
                u, v = p.y * uv_scale, p.z * uv_scale
            else:
                u, v = p.x * uv_scale, p.z * uv_scale
            loop[uv_layer].uv = (u, v)


def finalize_bmesh_to_object(
    name: str,
    bm: bmesh.types.BMesh,
    materials: Sequence[bpy.types.Material],
    location: Vector = Vector((0.0, 0.0, 0.0)),
    smooth_angle_deg: float = 36.0,
    use_weighted_normals: bool = True,
    flat_shaded: bool = False,
    extras: Optional[dict] = None,
) -> bpy.types.Object:
    """Convert a validated BMesh with material indices into a Blender Mesh Object."""
    mesh = bpy.data.meshes.new(name)
    bm.to_mesh(mesh)
    bm.free()

    if flat_shaded:
        mesh.polygons.foreach_set("use_smooth", [False] * len(mesh.polygons))
    else:
        mesh.polygons.foreach_set("use_smooth", [True] * len(mesh.polygons))
        if hasattr(mesh, "use_auto_smooth"):
            mesh.use_auto_smooth = True
            mesh.auto_smooth_angle = math.radians(smooth_angle_deg)

    for mat in materials:
        mesh.materials.append(mat)
    mesh.update()

    obj = bpy.data.objects.new(name, mesh)
    obj.location = location
    bpy.context.scene.collection.objects.link(obj)

    if use_weighted_normals and not flat_shaded:
        mod = obj.modifiers.new(name="WeightedNormal", type="WEIGHTED_NORMAL")
        mod.keep_sharp = True
        mod.weight = 50

    if extras:
        for k, v in extras.items():
            obj[k] = v

    return obj


def export_objects_glb(objects: Sequence[bpy.types.Object], filepath: Path) -> None:
    filepath.parent.mkdir(parents=True, exist_ok=True)
    bpy.ops.object.select_all(action="DESELECT")
    for obj in objects:
        obj.select_set(True)
    if objects:
        bpy.context.view_layer.objects.active = objects[0]

    bpy.ops.export_scene.gltf(
        filepath=str(filepath),
        export_format="GLB",
        use_selection=True,
        export_yup=True,
        export_apply=True,
        export_normals=True,
        export_texcoords=True,
        export_materials="EXPORT",
        export_extras=True,
        export_animations=False,
        export_cameras=False,
        export_lights=False,
    )


# ==============================================================================
# BMesh Operations, Watertightness & Convexity Validators
# ==============================================================================

def merge_bmesh_with_material(
    dst: bmesh.types.BMesh,
    src: bmesh.types.BMesh,
    mat_idx: Optional[int] = None,
    free_src: bool = True,
) -> None:
    """Copy `src` directly into `dst`, assigning `mat_idx` if provided."""
    src.verts.ensure_lookup_table()
    src.faces.ensure_lookup_table()
    vmap = [dst.verts.new(v.co) for v in src.verts]
    for f in src.faces:
        try:
            nf = dst.faces.new([vmap[v.index] for v in f.verts])
            nf.material_index = f.material_index if mat_idx is None else mat_idx
        except ValueError:
            pass
    if free_src:
        src.free()


def set_all_faces_material(bm: bmesh.types.BMesh, mat_idx: int) -> None:
    for f in bm.faces:
        f.material_index = mat_idx


def check_bmesh_watertight(bm: bmesh.types.BMesh, label: str = "") -> Tuple[bool, str]:
    bm.verts.ensure_lookup_table()
    bm.edges.ensure_lookup_table()
    bm.faces.ensure_lookup_table()
    if len(bm.verts) < 4 or len(bm.faces) < 4:
        return False, f"{label}: too few verts/faces ({len(bm.verts)}/{len(bm.faces)})"
    bad_edges = [e for e in bm.edges if len(e.link_faces) != 2]
    if bad_edges:
        return False, f"{label}: {len(bad_edges)} non-2-manifold edges"
    vol = bm.calc_volume(signed=True)
    if vol <= 1e-7:
        return False, f"{label}: non-positive signed volume ({vol:.6e})"
    return True, f"ok (v={len(bm.verts)}, f={len(bm.faces)}, vol={vol:.4f})"


def check_bmesh_convex(bm: bmesh.types.BMesh, tol: float = 2.5e-3) -> bool:
    bm.verts.ensure_lookup_table()
    bm.faces.ensure_lookup_table()
    for f in bm.faces:
        if f.normal.length_squared < 1e-10:
            continue
        origin = f.verts[0].co
        n = f.normal
        for v in bm.verts:
            if (v.co - origin).dot(n) > tol:
                return False
    return True


def is_triangulated_strictly_manifold(test_bm: bmesh.types.BMesh) -> bool:
    ok_base, _ = check_bmesh_watertight(test_bm)
    if not ok_base:
        return False
    tri_bm = test_bm.copy()
    bmesh.ops.triangulate(tri_bm, faces=tri_bm.faces)
    edge_counts: Dict[Tuple[Tuple[int, int, int], Tuple[int, int, int]], int] = {}
    for f in tri_bm.faces:
        if len(f.verts) != 3:
            tri_bm.free()
            return False
        keys = [
            (round(v.co.x * 10000), round(v.co.y * 10000), round(v.co.z * 10000))
            for v in f.verts
        ]
        if keys[0] == keys[1] or keys[1] == keys[2] or keys[2] == keys[0]:
            tri_bm.free()
            return False
        for a, b in ((keys[0], keys[1]), (keys[1], keys[2]), (keys[2], keys[0])):
            ek = (a, b) if a < b else (b, a)
            edge_counts[ek] = edge_counts.get(ek, 0) + 1
    tri_bm.free()
    return all(cnt == 2 for cnt in edge_counts.values())


def compute_bmesh_volume_and_centroid(bm: bmesh.types.BMesh) -> Tuple[float, Vector]:
    bm_tri = bm.copy()
    bmesh.ops.triangulate(bm_tri, faces=bm_tri.faces)
    total_vol = 0.0
    weighted_c = Vector((0.0, 0.0, 0.0))
    for f in bm_tri.faces:
        v0, v1, v2 = f.verts[0].co, f.verts[1].co, f.verts[2].co
        vol6 = v0.dot(v1.cross(v2))
        total_vol += vol6
        weighted_c += (v0 + v1 + v2) * (vol6 * 0.25)
    bm_tri.free()
    vol = total_vol / 6.0
    if abs(vol) < 1e-9:
        avg = sum((v.co for v in bm.verts), Vector((0.0, 0.0, 0.0))) / max(1, len(bm.verts))
        return abs(vol), avg
    return abs(vol), weighted_c / total_vol


def apply_architectural_bevel(
    bm: bmesh.types.BMesh,
    bevel_width: float,
    segments: int = 2,
    angle_threshold_deg: float = 24.0,
    keep_x_ends_flush: Optional[float] = None,
) -> None:
    """Bevel sharp architectural edges while optionally keeping mating X-end seams crisp."""
    if bevel_width <= 1e-5:
        return
    bm.edges.ensure_lookup_table()
    bm.faces.ensure_lookup_table()
    angle_rad = math.radians(angle_threshold_deg)

    sharp_edges = []
    for e in bm.edges:
        if len(e.link_faces) != 2 or e.calc_face_angle(0.0) < angle_rad:
            continue
        if keep_x_ends_flush is not None:
            # Skip deep beveling of flush mating end-cap perimeter edges at |x| ~= half_w
            if (
                abs(abs(e.verts[0].co.x) - keep_x_ends_flush) < 0.005
                and abs(abs(e.verts[1].co.x) - keep_x_ends_flush) < 0.005
            ):
                continue
        sharp_edges.append(e)

    if not sharp_edges:
        return

    min_len = min((e.calc_length() for e in sharp_edges), default=bevel_width * 4.0)
    safe_offset = min(bevel_width, max(0.002, min_len * 0.24))

    bmesh.ops.bevel(
        bm,
        geom=sharp_edges,
        offset=safe_offset,
        offset_type="OFFSET",
        segments=segments,
        profile=0.5,
        affect="EDGES",
        clamp_overlap=True,
    )
    bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=1e-5)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)


# ==============================================================================
# Clean Manifold Primitive Builders (Blender Z-up; Y = -Godot_Z, Z = Godot_Y)
# ==============================================================================

def make_box_bmesh(
    x0: float, x1: float, y0: float, y1: float, z0: float, z1: float, mat_idx: int = 0
) -> bmesh.types.BMesh:
    bm = bmesh.new()
    v000 = bm.verts.new((x0, y0, z0))
    v100 = bm.verts.new((x1, y0, z0))
    v110 = bm.verts.new((x1, y1, z0))
    v010 = bm.verts.new((x0, y1, z0))
    v001 = bm.verts.new((x0, y0, z1))
    v101 = bm.verts.new((x1, y0, z1))
    v111 = bm.verts.new((x1, y1, z1))
    v011 = bm.verts.new((x0, y1, z1))

    for verts in (
        (v000, v010, v110, v100),  # bottom (-Z)
        (v001, v101, v111, v011),  # top (+Z)
        (v000, v100, v101, v001),  # front (-Y)
        (v010, v011, v111, v110),  # back (+Y)
        (v000, v001, v011, v010),  # left (-X)
        (v100, v110, v111, v101),  # right (+X)
    ):
        f = bm.faces.new(verts)
        f.material_index = mat_idx
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def make_extruded_polygon_x(
    poly_yz: Sequence[Tuple[float, float]], x0: float, x1: float, mat_idx: int = 0
) -> bmesh.types.BMesh:
    bm = bmesh.new()
    n = len(poly_yz)
    back_verts = [bm.verts.new((x0, y, z)) for (y, z) in poly_yz]
    front_verts = [bm.verts.new((x1, y, z)) for (y, z) in poly_yz]

    bm.faces.new(list(reversed(back_verts))).material_index = mat_idx
    bm.faces.new(front_verts).material_index = mat_idx
    for i in range(n):
        j = (i + 1) % n
        bm.faces.new((back_verts[i], back_verts[j], front_verts[j], front_verts[i])).material_index = mat_idx
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def make_extruded_polygon_y(
    poly_xz: Sequence[Tuple[float, float]], y0: float, y1: float, mat_idx: int = 0
) -> bmesh.types.BMesh:
    bm = bmesh.new()
    n = len(poly_xz)
    front_verts = [bm.verts.new((x, y0, z)) for (x, z) in poly_xz]
    back_verts = [bm.verts.new((x, y1, z)) for (x, z) in poly_xz]

    bm.faces.new(front_verts).material_index = mat_idx
    bm.faces.new(list(reversed(back_verts))).material_index = mat_idx
    for i in range(n):
        j = (i + 1) % n
        bm.faces.new((front_verts[i], front_verts[j], back_verts[j], back_verts[i])).material_index = mat_idx
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def make_oriented_box(
    p0: Vector, p1: Vector, width_y: float, thickness_perp: float, mat_idx: int = 0
) -> bmesh.types.BMesh:
    """Create a closed structural bar in the XZ plane running from p0 to p1."""
    axis = p1 - p0
    length = axis.length
    if length < 1e-5:
        return make_box_bmesh(-0.01, 0.01, -0.01, 0.01, -0.01, 0.01, mat_idx)
    u = axis / length
    v = Vector((0.0, 1.0, 0.0))
    w = u.cross(v).normalized()
    hy = width_y * 0.5
    ht = thickness_perp * 0.5

    bm = bmesh.new()
    def pt(base: Vector, sv: float, sw: float) -> bmesh.types.BMVert:
        return bm.verts.new(base + v * sv + w * sw)

    a0 = pt(p0, -hy, -ht)
    a1 = pt(p0, +hy, -ht)
    a2 = pt(p0, +hy, +ht)
    a3 = pt(p0, -hy, +ht)
    b0 = pt(p1, -hy, -ht)
    b1 = pt(p1, +hy, -ht)
    b2 = pt(p1, +hy, +ht)
    b3 = pt(p1, -hy, +ht)

    for verts in (
        (a0, a3, a2, a1),
        (b0, b1, b2, b3),
        (a0, a1, b1, b0),
        (a1, a2, b2, b1),
        (a2, a3, b3, b2),
        (a3, a0, b0, b3),
    ):
        bm.faces.new(verts).material_index = mat_idx
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def make_chamfered_square_ring(
    bm: bmesh.types.BMesh, z: float, half_w: float, half_d: float, corner_chamfer: float
) -> List[bmesh.types.BMVert]:
    c = min(corner_chamfer, half_w * 0.45, half_d * 0.45)
    pts = [
        (-half_w + c, -half_d),
        (half_w - c, -half_d),
        (half_w, -half_d + c),
        (half_w, half_d - c),
        (half_w - c, half_d),
        (-half_w + c, half_d),
        (-half_w, half_d - c),
        (-half_w, -half_d + c),
    ]
    return [bm.verts.new((x, y, z)) for (x, y) in pts]


def make_fluted_column_ring(
    bm: bmesh.types.BMesh,
    z: float,
    half_w: float,
    half_d: float,
    corner_chamfer: float,
    flute_depth: float,
    flute_half_span: float,
) -> List[bmesh.types.BMVert]:
    """
    20-vertex architectural chamfered square ring with crisp recessed vertical flute channels
    on all 4 faces (when flute_depth > 0), or clean matching 20-vertex square ring when 0.
    """
    c = min(corner_chamfer, half_w * 0.35, half_d * 0.35)
    fx = min(flute_half_span, half_w - c - 0.02)
    fy = min(flute_half_span, half_d - c - 0.02)
    fd = flute_depth
    flute_in = fx * 0.72
    flute_in_y = fy * 0.72

    pts = [
        # Bottom (-Y) face left -> right
        (-half_w + c, -half_d),
        (-fx, -half_d),
        (-flute_in, -half_d + fd),
        (flute_in, -half_d + fd),
        (fx, -half_d),
        (half_w - c, -half_d),
        # Right (+X) face bottom -> top
        (half_w, -half_d + c),
        (half_w, -fy),
        (half_w - fd, -flute_in_y),
        (half_w - fd, flute_in_y),
        (half_w, fy),
        (half_w, half_d - c),
        # Top (+Y) face right -> left
        (half_w - c, half_d),
        (fx, half_d),
        (flute_in, half_d - fd),
        (-flute_in, half_d - fd),
        (-fx, half_d),
        (-half_w + c, half_d),
        # Left (-X) face top -> bottom
        (-half_w, half_d - c),
        (-half_w, fy),
        (-half_w + fd, flute_in_y),
        (-half_w + fd, -flute_in_y),
        (-half_w, -fy),
        (-half_w, -half_d + c),
    ]
    return [bm.verts.new((x, y, z)) for (x, y) in pts]


def loft_rings_bmesh(
    rings: Sequence[Sequence[bmesh.types.BMVert]], bm: bmesh.types.BMesh, mat_idx: int = 0
) -> None:
    n = len(rings[0])
    bm.faces.new(list(reversed(rings[0]))).material_index = mat_idx
    bm.faces.new(list(rings[-1])).material_index = mat_idx
    for r_idx in range(len(rings) - 1):
        r0 = rings[r_idx]
        r1 = rings[r_idx + 1]
        for i in range(n):
            j = (i + 1) % n
            bm.faces.new((r0[i], r0[j], r1[j], r1[i])).material_index = mat_idx
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)


def make_lathed_bmesh(
    profile_rz: Sequence[Tuple[float, float]],
    segments: int = 24,
    cap_bottom: bool = True,
    cap_top: bool = True,
    mat_idx: int = 0,
) -> bmesh.types.BMesh:
    bm = bmesh.new()
    rings: List[List[bmesh.types.BMVert]] = []
    for r, z in profile_rz:
        ring = []
        for s in range(segments):
            ang = (2.0 * math.pi * s) / segments
            ring.append(bm.verts.new((r * math.cos(ang), r * math.sin(ang), z)))
        rings.append(ring)

    if cap_bottom and profile_rz[0][0] > 1e-5:
        bm.faces.new(list(reversed(rings[0]))).material_index = mat_idx
    if cap_top and profile_rz[-1][0] > 1e-5:
        bm.faces.new(rings[-1]).material_index = mat_idx

    for i in range(len(rings) - 1):
        r0, r1 = rings[i], rings[i + 1]
        for s in range(segments):
            sn = (s + 1) % segments
            bm.faces.new((r0[s], r0[sn], r1[sn], r1[s])).material_index = mat_idx

    bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=1e-6)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def make_hex_bolt_head(center: Vector, normal: Vector, radius: float, height: float, mat_idx: int = 0) -> bmesh.types.BMesh:
    """Create a closed watertight 6-sided structural bolt/rivet head seated along `normal`."""
    n = normal.normalized()
    up = Vector((0.0, 0.0, 1.0)) if abs(n.z) < 0.9 else Vector((1.0, 0.0, 0.0))
    u = n.cross(up).normalized()
    v = n.cross(u).normalized()

    bm = bmesh.new()
    base = center - n * (height * 0.25)  # slight embed so never floating
    top = center + n * height
    r0 = []
    r1 = []
    for s in range(6):
        ang = (2.0 * math.pi * s) / 6.0
        d = u * math.cos(ang) + v * math.sin(ang)
        r0.append(bm.verts.new(base + d * radius))
        r1.append(bm.verts.new(top + d * (radius * 0.88)))
    loft_rings_bmesh([r0, r1], bm, mat_idx=mat_idx)
    return bm


def add_torus_loop_to_bmesh(
    bm: bmesh.types.BMesh,
    center: Vector,
    major_rx: float,
    major_rz: float,
    minor_r: float,
    major_segs: int = 18,
    minor_segs: int = 8,
    mat_idx: int = 0,
) -> None:
    rings: List[List[bmesh.types.BMVert]] = []
    for i in range(major_segs):
        theta = (2.0 * math.pi * i) / major_segs
        cx = major_rx * math.cos(theta)
        cz = major_rz * math.sin(theta)
        tx = -major_rx * math.sin(theta)
        tz = major_rz * math.cos(theta)
        radial = Vector((tz, 0.0, -tx)).normalized()
        side = Vector((0.0, 1.0, 0.0))
        ring = []
        for j in range(minor_segs):
            phi = (2.0 * math.pi * j) / minor_segs
            offset = radial * (minor_r * math.cos(phi)) + side * (minor_r * math.sin(phi))
            ring.append(bm.verts.new(center + Vector((cx, 0.0, cz)) + offset))
        rings.append(ring)

    for i in range(major_segs):
        inext = (i + 1) % major_segs
        for j in range(minor_segs):
            jnext = (j + 1) % minor_segs
            bm.faces.new((rings[i][j], rings[inext][j], rings[inext][jnext], rings[i][jnext])).material_index = mat_idx
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)


def make_bent_rebar_tube(
    points: Sequence[Vector],
    radius: float,
    sides: int = 8,
    mat_idx: int = 2,
) -> bmesh.types.BMesh:
    """Loft a closed watertight bent steel rebar rod with tapered sheared tip along a 3D polyline."""
    bm = bmesh.new()
    rings: List[List[bmesh.types.BMVert]] = []
    n_pts = len(points)

    prev_u: Optional[Vector] = None
    for i, pt in enumerate(points):
        if i == 0:
            tangent = (points[1] - points[0]).normalized()
        elif i == n_pts - 1:
            tangent = (points[-1] - points[-2]).normalized()
        else:
            t0 = (points[i] - points[i - 1]).normalized()
            t1 = (points[i + 1] - points[i]).normalized()
            tangent = (t0 + t1)
            tangent = tangent.normalized() if tangent.length_squared > 1e-8 else t1

        if prev_u is None:
            ref = Vector((0.0, 0.0, 1.0)) if abs(tangent.z) < 0.9 else Vector((1.0, 0.0, 0.0))
            u = tangent.cross(ref).normalized()
        else:
            # Parallel transport frame to prevent twisting
            u = prev_u - tangent * prev_u.dot(tangent)
            if u.length_squared < 1e-8:
                ref = Vector((0.0, 0.0, 1.0)) if abs(tangent.z) < 0.9 else Vector((1.0, 0.0, 0.0))
                u = tangent.cross(ref).normalized()
            else:
                u.normalize()
        prev_u = u
        v = tangent.cross(u).normalized()

        # Subtle deformed-steel taper at sheared end
        r = radius * (0.76 if i == n_pts - 1 else 1.0)
        ring = []
        for s in range(sides):
            ang = (2.0 * math.pi * s) / sides
            ring.append(bm.verts.new(pt + (u * math.cos(ang) + v * math.sin(ang)) * r))
        rings.append(ring)

    loft_rings_bmesh(rings, bm, mat_idx=mat_idx)
    return bm


# ==============================================================================
# Wave 4 Interlocking Architectural Intact Piece Builders
# ==============================================================================

def build_wall_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x2.00x0.36m sculpted architectural wall with:
      - Bottom plinth skirt with chamfered water-table
      - Horizontal mid-course architectural reveal groove on front & back
      - Crown cornice trim band matching window_wall profile continuously
      - Flush interlocking end-caps at X = ±1.00m (zero gap between adjacent walls!)
      - Recessed vertical precast panel shadow pilasters
    """
    w, h, d = size
    hw = w * 0.5
    hd = d * 0.5
    plinth_y = hd + 0.022
    crown_y = hd + 0.022
    reveal_y = hd - 0.014

    # Continuous vertical profile in Blender (by, bz) extruded flush from -hw to +hw
    z_plinth = min(0.14, h * 0.08)
    z_plinth_top = z_plinth + 0.032
    z_rev0 = h * 0.475
    z_rev1 = h * 0.490
    z_rev2 = h * 0.510
    z_rev3 = h * 0.525
    z_crown_bot = h - min(0.16, h * 0.09)
    z_crown = h - min(0.125, h * 0.07)

    # Trace closed CCW cross-section in YZ plane
    poly_yz = [
        # Front (-Y) face bottom -> top
        (-plinth_y, 0.0),
        (-plinth_y, z_plinth),
        (-hd, z_plinth_top),
        (-hd, z_rev0),
        (-reveal_y, z_rev1),
        (-reveal_y, z_rev2),
        (-hd, z_rev3),
        (-hd, z_crown_bot),
        (-crown_y, z_crown),
        (-crown_y, h),
        # Back (+Y) face top -> bottom
        (crown_y, h),
        (crown_y, z_crown),
        (hd, z_crown_bot),
        (hd, z_rev3),
        (reveal_y, z_rev2),
        (reveal_y, z_rev1),
        (hd, z_rev0),
        (hd, z_plinth_top),
        (plinth_y, z_plinth),
        (plinth_y, 0.0),
    ]
    bm = make_extruded_polygon_x(poly_yz, -hw, hw, mat_idx=0)
    apply_architectural_bevel(bm, min(bevel, 0.008), segments=1, angle_threshold_deg=32.0, keep_x_ends_flush=hw)

    # Subtle architectural vertical panel relief trims embedded into upper/lower courses
    panel_x_margin = 0.085
    panel_protrude = 0.009
    for z0, z1 in ((z_plinth_top + 0.05, z_rev0 - 0.045), (z_rev3 + 0.045, z_crown_bot - 0.05)):
        panel = make_box_bmesh(
            -hw + panel_x_margin, hw - panel_x_margin,
            -(hd + panel_protrude), hd + panel_protrude,
            z0, z1,
            mat_idx=0,
        )
        apply_architectural_bevel(panel, 0.007, segments=1)
        merge_bmesh_with_material(bm, panel, mat_idx=0)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def get_window_glass_dims(size: Sequence[float]) -> Tuple[float, float, float, float]:
    """Returns (pane_w, pane_h, pane_d, sill_z_start) inside the dark anodized frame."""
    w, h, _d = size
    open_w = w * (1.0 - 2.0 * WINDOW_JAMB_FRAC)
    open_h = h * (1.0 - WINDOW_SILL_FRAC - WINDOW_LINTEL_FRAC)
    inset = WINDOW_FRAME_THICK * 0.85
    pane_w = max(0.12, open_w - 2.0 * inset)
    pane_h = max(0.12, open_h - 2.0 * inset)
    sill_z = h * WINDOW_SILL_FRAC + inset
    return pane_w, pane_h, GLASS_THICKNESS, sill_z


def build_window_wall_frame_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x2.00x0.36m deep recessed architectural window facade with:
      - Slot 0 (`OuterFacade`): flush interlocking quad-ring masonry/concrete facade,
        matching bottom plinth & top crown trim bands, PLUS projecting exterior stone
        window sill & lintel header!
      - Slot 1 (`FrameMetal`): deep recessed dark-anodized aluminum perimeter frame
        + crisp 2x2 architectural mullions!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    jamb = w * WINDOW_JAMB_FRAC
    sill = h * WINDOW_SILL_FRAC
    lintel_y = h * (1.0 - WINDOW_LINTEL_FRAC)
    open_hw = hw - jamb

    # 1. Core quad-ring wall around window opening (Slot 0 = OuterFacade)
    xs = [-hw, -open_hw, open_hw, hw]
    zs = [0.0, sill, lintel_y, h]

    bm = bmesh.new()
    front = [[bm.verts.new((xs[ix], -hd, zs[iz])) for ix in range(4)] for iz in range(4)]
    back = [[bm.verts.new((xs[ix], hd, zs[iz])) for ix in range(4)] for iz in range(4)]

    for iz in range(3):
        for ix in range(3):
            if ix == 1 and iz == 1:
                continue
            bm.faces.new((front[iz][ix], front[iz][ix + 1], front[iz + 1][ix + 1], front[iz + 1][ix])).material_index = 0
            bm.faces.new((back[iz][ix + 1], back[iz][ix], back[iz + 1][ix], back[iz + 1][ix + 1])).material_index = 0

    for ix in range(3):
        bm.faces.new((back[0][ix], back[0][ix + 1], front[0][ix + 1], front[0][ix])).material_index = 0
        bm.faces.new((front[3][ix], front[3][ix + 1], back[3][ix + 1], back[3][ix])).material_index = 0
    for iz in range(3):
        bm.faces.new((back[iz][0], front[iz][0], front[iz + 1][0], back[iz + 1][0])).material_index = 0
        bm.faces.new((front[iz][3], back[iz][3], back[iz + 1][3], front[iz + 1][3])).material_index = 0

    # Deep inner reveal surfaces
    bm.faces.new((front[1][1], front[1][2], back[1][2], back[1][1])).material_index = 0
    bm.faces.new((back[2][1], back[2][2], front[2][2], front[2][1])).material_index = 0
    bm.faces.new((front[1][1], back[1][1], back[2][1], front[2][1])).material_index = 0
    bm.faces.new((back[1][2], front[1][2], front[2][2], back[2][2])).material_index = 0

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    apply_architectural_bevel(bm, min(bevel, 0.010), segments=1, keep_x_ends_flush=hw)

    # 2. Matching bottom plinth skirt & crown cornice band (aligns continuously with wall.glb!)
    trim_y = hd + 0.022
    plinth = make_box_bmesh(-hw + 0.002, hw - 0.002, -trim_y, trim_y, 0.002, min(0.145, h * 0.08), mat_idx=0)
    apply_architectural_bevel(plinth, 0.008, segments=1, keep_x_ends_flush=hw - 0.002)
    merge_bmesh_with_material(bm, plinth, mat_idx=0)

    crown = make_box_bmesh(-hw + 0.002, hw - 0.002, -trim_y, trim_y, h - min(0.135, h * 0.075), h - 0.002, mat_idx=0)
    apply_architectural_bevel(crown, 0.008, segments=1, keep_x_ends_flush=hw - 0.002)
    merge_bmesh_with_material(bm, crown, mat_idx=0)

    # 3. Extruded stone/concrete projecting window sill & lintel header (Slot 0 = OuterFacade)
    sill_overhang_x = open_hw + 0.085
    sill_y = hd + 0.058
    sill_block = make_box_bmesh(
        -sill_overhang_x, sill_overhang_x,
        -sill_y, sill_y,
        sill - 0.085, sill + 0.012,
        mat_idx=0,
    )
    apply_architectural_bevel(sill_block, 0.010, segments=1)
    merge_bmesh_with_material(bm, sill_block, mat_idx=0)

    lintel_y_proj = hd + 0.048
    lintel_block = make_box_bmesh(
        -sill_overhang_x, sill_overhang_x,
        -lintel_y_proj, lintel_y_proj,
        lintel_y - 0.010, min(h - 0.145, lintel_y + 0.115),
        mat_idx=0,
    )
    apply_architectural_bevel(lintel_block, 0.010, segments=1)
    merge_bmesh_with_material(bm, lintel_block, mat_idx=0)

    # 4. Dark-anodized aluminum perimeter frame + 2x2 mullions (Slot 1 = FrameMetal)
    ft = WINDOW_FRAME_THICK
    frame_hy = min(hd * 0.56, 0.105)  # Deeply recessed inside the 0.36m masonry reveal!
    embed = 0.012

    # Perimeter 4 casing rails (horizontal head/sill + slightly inset vertical jambs so zero edges coincide!)
    jamb_hy = frame_hy * 0.95
    frame_bars = [
        # Bottom frame sill rail
        make_box_bmesh(-open_hw - embed, open_hw + embed, -frame_hy, frame_hy, sill - embed, sill + ft, mat_idx=1),
        # Top frame head rail
        make_box_bmesh(-open_hw - embed, open_hw + embed, -frame_hy, frame_hy, lintel_y - ft, lintel_y + embed, mat_idx=1),
        # Left jamb rail (embedded 8mm into head/sill rails, inset 5% in Y)
        make_box_bmesh(-open_hw - embed, -open_hw + ft, -jamb_hy, jamb_hy, sill + ft - 0.008, lintel_y - ft + 0.008, mat_idx=1),
        # Right jamb rail
        make_box_bmesh(open_hw - ft, open_hw + embed, -jamb_hy, jamb_hy, sill + ft - 0.008, lintel_y - ft + 0.008, mat_idx=1),
    ]
    # 2x2 architectural mullions (vertical center mullion + horizontal transom bar)
    mid_z = (sill + lintel_y) * 0.5
    mullion_hw = 0.022
    mullion_hy = frame_hy * 0.62
    frame_bars.extend([
        # Vertical center mullion
        make_box_bmesh(-mullion_hw, mullion_hw, -mullion_hy, mullion_hy, sill + ft - 0.010, lintel_y - ft + 0.010, mat_idx=1),
        # Horizontal center transom bar
        make_box_bmesh(-open_hw + ft - 0.010, open_hw - ft + 0.010, -mullion_hy * 0.92, mullion_hy * 0.92, mid_z - mullion_hw, mid_z + mullion_hw, mat_idx=1),
    ])

    for bar in frame_bars:
        apply_architectural_bevel(bar, 0.004, segments=1)
        merge_bmesh_with_material(bm, bar, mat_idx=1)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_glass_pane_bmesh(pane_w: float, pane_h: float, pane_d: float) -> bmesh.types.BMesh:
    bm = make_box_bmesh(-pane_w * 0.5, pane_w * 0.5, -pane_d * 0.5, pane_d * 0.5, 0.0, pane_h, mat_idx=0)
    apply_architectural_bevel(bm, 0.003, segments=1)
    return bm


def build_pillar_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    0.62x2.00x0.62m architectural column with stepped two-tier base plinth,
    chamfered fluted shaft (recessed channels on all 4 faces), and flush capital plate.
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    shaft_hw = hw * 0.74
    shaft_hd = hd * 0.74
    mid_hw = hw * 0.87
    mid_hd = hd * 0.87

    z_p1 = min(0.12, h * 0.07)
    z_p2 = min(0.20, h * 0.11)
    z_neck = min(0.26, h * 0.14)
    z_cap_flare = h - z_neck
    z_cap_mid = h - z_p2
    z_cap_top = h - z_p1

    bm = bmesh.new()
    flute_depth = min(0.026, shaft_hw * 0.12)
    flute_span = shaft_hw * 0.52

    spec_rings = [
        (0.0, hw, hd, 0.022, 0.0),
        (z_p1, hw, hd, 0.022, 0.0),
        (z_p1 + 0.015, mid_hw, mid_hd, 0.028, 0.0),
        (z_p2, mid_hw, mid_hd, 0.028, 0.0),
        (z_neck, shaft_hw, shaft_hd, 0.042, flute_depth),
        (z_cap_flare, shaft_hw, shaft_hd, 0.042, flute_depth),
        (z_cap_mid, mid_hw, mid_hd, 0.028, 0.0),
        (z_cap_top - 0.015, mid_hw, mid_hd, 0.028, 0.0),
        (z_cap_top, hw, hd, 0.022, 0.0),
        (h, hw, hd, 0.022, 0.0),
    ]
    rings = [
        make_fluted_column_ring(bm, z, rx, ry, ch, fd, flute_span)
        for (z, rx, ry, ch, fd) in spec_rings
    ]
    loft_rings_bmesh(rings, bm, mat_idx=0)
    apply_architectural_bevel(bm, min(bevel, 0.008), segments=1, angle_threshold_deg=35.0)
    return bm


def build_floor_slab_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.04x0.36x2.04m strictly convex architectural floor plate with chamfered soffit
    drip-edge overhang fascia lip that seamlessly seals story seams!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    soffit_inset = 0.034
    top_inset = 0.014

    bm = bmesh.new()
    spec_rings = [
        (0.0, hw - soffit_inset, hd - soffit_inset, 0.020),
        (h * 0.28, hw, hd, 0.016),
        (h * 0.88, hw, hd, 0.016),
        (h, hw - top_inset, hd - top_inset, 0.016),
    ]
    rings = [make_chamfered_square_ring(bm, z, rx, ry, ch) for (z, rx, ry, ch) in spec_rings]
    loft_rings_bmesh(rings, bm, mat_idx=0)
    return bm


def build_beam_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x0.44x0.44m authentic Bolted Steel I-Beam with top/bottom flanges, deep recessed
    central web, 3 pairs of vertical web stiffener ribs, bolted end-connection plates,
    and raised hexagonal structural bolts!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    plate_t = 0.028
    flange_h = h * 0.18
    fillet_h = h * 0.055
    web_hd = hd * 0.24

    # 1. Core extruded I-beam running between end-connection plates (embedded 6mm into plates)
    poly_yz = [
        (-hd, 0.0),
        (hd, 0.0),
        (hd, flange_h),
        (web_hd, flange_h + fillet_h),
        (web_hd, h - flange_h - fillet_h),
        (hd, h - flange_h),
        (hd, h),
        (-hd, h),
        (-hd, h - flange_h),
        (-web_hd, h - flange_h - fillet_h),
        (-web_hd, flange_h + fillet_h),
        (-hd, flange_h),
    ]
    bm = make_extruded_polygon_x(poly_yz, -(hw - plate_t + 0.006), hw - plate_t + 0.006, mat_idx=0)
    apply_architectural_bevel(bm, min(bevel, 0.008), segments=1, angle_threshold_deg=32.0)

    # 2. Heavy bolted end-connection plates flush at X = ±hw
    for sx in (-1.0, 1.0):
        x0 = -hw if sx < 0 else (hw - plate_t)
        x1 = (-hw + plate_t) if sx < 0 else hw
        end_plate = make_box_bmesh(x0, x1, -hd + 0.002, hd - 0.002, 0.002, h - 0.002, mat_idx=0)
        apply_architectural_bevel(end_plate, 0.006, segments=1, keep_x_ends_flush=hw)
        merge_bmesh_with_material(bm, end_plate, mat_idx=0)

        # Raised hex flange bolts near each end connection (top & side faces)
        bx = sx * (hw - plate_t - 0.065)
        for sy in (-1.0, 1.0):
            bolt_top = make_hex_bolt_head(
                Vector((bx, sy * (hd * 0.62), h)),
                Vector((0.0, 0.0, 1.0)),
                radius=0.022,
                height=0.016,
                mat_idx=0,
            )
            merge_bmesh_with_material(bm, bolt_top, mat_idx=0)

    # 3. Vertical web stiffener ribs (3 pairs along span at X = -0.50, 0.0, +0.50)
    rib_half_t = 0.018
    for rx in (-hw * 0.50, 0.0, hw * 0.50):
        for sy in (-1.0, 1.0):
            y0 = (web_hd - 0.008) if sy > 0 else -(hd - 0.012)
            y1 = (hd - 0.012) if sy > 0 else -(web_hd - 0.008)
            rib = make_box_bmesh(
                rx - rib_half_t, rx + rib_half_t,
                y0, y1,
                flange_h - 0.008, h - flange_h + 0.008,
                mat_idx=0,
            )
            apply_architectural_bevel(rib, 0.004, segments=1)
            merge_bmesh_with_material(bm, rib, mat_idx=0)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_sloped_roof_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.04x2.04x2.04m realistic Corrugated Standing-Seam Architectural Roof with:
      - Solid sloped structural gable deck & overhanging eaves fascia
      - 6 extruded standing-seam architectural ribs running ridge-to-eaves
      - Overlapping peak ridge cap trim so opposing gabled roofs meet with zero seam gap!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    fascia_h = min(0.18, h * 0.11)
    deck_top_z = h - 0.065  # Leave headroom for standing seams + peak ridge cap flush at `h`

    # 1. Core sloped structural roof deck (overhanging X = ±1.02, Y = ±1.02)
    poly_yz = [
        (-hd, 0.0),
        (hd, 0.0),
        (hd, deck_top_z),
        (-hd, fascia_h),
    ]
    bm = make_extruded_polygon_x(poly_yz, -hw, hw, mat_idx=0)
    apply_architectural_bevel(bm, min(bevel, 0.010), segments=1, keep_x_ends_flush=hw)

    # 2. 6 extruded standing-seam architectural roof ribs running ridge -> eaves
    slope_dy = 2.0 * hd
    slope_dz = deck_top_z - fascia_h
    slope_n = Vector((0.0, -slope_dz, slope_dy)).normalized()  # Outward roof slope normal
    rib_half_w = 0.024
    rib_proud = 0.052
    rib_embed = 0.025

    p_eaves = Vector((0.0, -hd + 0.014, fascia_h + (0.014 / slope_dy) * slope_dz))
    p_ridge = Vector((0.0, hd - 0.030, deck_top_z - (0.030 / slope_dy) * slope_dz))

    # 6 evenly spaced standing seams across the 2.04m width
    n_ribs = 6
    for i in range(n_ribs):
        tx = -hw + (w * (i + 0.5)) / n_ribs
        # Build a clean closed trapezoidal prism aligned to the roof slope
        b0 = p_eaves - slope_n * rib_embed
        t0 = p_eaves + slope_n * rib_proud
        b1 = p_ridge - slope_n * rib_embed
        t1 = p_ridge + slope_n * rib_proud

        rib_bm = bmesh.new()
        v_e_bl = rib_bm.verts.new((tx - rib_half_w, b0.y, b0.z))
        v_e_br = rib_bm.verts.new((tx + rib_half_w, b0.y, b0.z))
        v_e_tr = rib_bm.verts.new((tx + rib_half_w * 0.65, t0.y, t0.z))
        v_e_tl = rib_bm.verts.new((tx - rib_half_w * 0.65, t0.y, t0.z))

        v_r_bl = rib_bm.verts.new((tx - rib_half_w, b1.y, b1.z))
        v_r_br = rib_bm.verts.new((tx + rib_half_w, b1.y, b1.z))
        v_r_tr = rib_bm.verts.new((tx + rib_half_w * 0.65, t1.y, t1.z))
        v_r_tl = rib_bm.verts.new((tx - rib_half_w * 0.65, t1.y, t1.z))

        for verts in (
            (v_e_bl, v_e_br, v_e_tr, v_e_tl),
            (v_r_bl, v_r_tl, v_r_tr, v_r_br),
            (v_e_bl, v_e_tl, v_r_tl, v_r_bl),
            (v_e_br, v_r_br, v_r_tr, v_e_tr),
            (v_e_tl, v_e_tr, v_r_tr, v_r_tl),
            (v_e_bl, v_r_bl, v_r_br, v_e_br),
        ):
            rib_bm.faces.new(verts).material_index = 0
        bmesh.ops.recalc_face_normals(rib_bm, faces=rib_bm.faces)
        merge_bmesh_with_material(bm, rib_bm, mat_idx=0)

    # 3. Overlapping peak ridge cap flashing trim (extends slightly past +hd so gabled peaks seal tightly!)
    ridge_poly_yz = [
        (hd - 0.14, deck_top_z - 0.10),
        (hd + 0.025, deck_top_z - 0.04),
        (hd + 0.025, h),
        (hd - 0.06, h),
        (hd - 0.14, deck_top_z - 0.02),
    ]
    ridge_cap = make_extruded_polygon_x(ridge_poly_yz, -hw + 0.002, hw - 0.002, mat_idx=0)
    apply_architectural_bevel(ridge_cap, 0.007, segments=1, keep_x_ends_flush=hw - 0.002)
    merge_bmesh_with_material(bm, ridge_cap, mat_idx=0)

    # 4. Crisp eaves fascia drip-board along front eaves (-hd)
    eaves_board = make_box_bmesh(
        -hw + 0.002, hw - 0.002,
        -hd - 0.020, -hd + 0.035,
        0.004, fascia_h + 0.018,
        mat_idx=0,
    )
    apply_architectural_bevel(eaves_board, 0.006, segments=1, keep_x_ends_flush=hw - 0.002)
    merge_bmesh_with_material(bm, eaves_board, mat_idx=0)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_stairs_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x2.00x2.00m detailed 8-step architectural staircase with beveled risers/treads,
    flush landings, and paired sloped architectural side stringer / parapet rails!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    steps = 8
    step_run = d / steps
    step_rise = h / steps
    stringer_w = 0.115
    flight_hw = hw - stringer_w + 0.010  # Embed 1cm cleanly into side stringers

    # 1. Core 8-step architectural flight with beveled nosings
    poly_yz: List[Tuple[float, float]] = [(-hd, 0.0), (hd, 0.0), (hd, h)]
    for i in range(steps - 1, -1, -1):
        y_front = -hd + i * step_run
        z_top = (i + 1) * step_rise
        z_bot = i * step_rise
        poly_yz.append((y_front, z_top))
        if i > 0:
            poly_yz.append((y_front, z_bot))
    bm = make_extruded_polygon_x(poly_yz, -flight_hw, flight_hw, mat_idx=0)
    apply_architectural_bevel(bm, min(bevel, 0.011), segments=2)

    # 2. Paired architectural side stringer rails with sloped top parapet cap (flush top landing!)
    rail_proud = 0.24
    y_top_cap_start = hd - step_run * 1.15
    stringer_poly_yz = [
        (-hd, 0.0),
        (hd, 0.0),
        (hd, h),
        (y_top_cap_start, h),
        (-hd, step_rise + rail_proud),
    ]
    for sx in (-1.0, 1.0):
        x0 = -hw if sx < 0 else (hw - stringer_w)
        x1 = (-hw + stringer_w) if sx < 0 else hw
        rail = make_extruded_polygon_x(stringer_poly_yz, x0, x1, mat_idx=0)
        apply_architectural_bevel(rail, 0.010, segments=1, keep_x_ends_flush=hw)
        merge_bmesh_with_material(bm, rail, mat_idx=0)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_support_brace_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x2.00x0.36m real Gusseted Diagonal Truss I-Strut Bay with:
      - Top chord structural I-beam + vertical end-post I-columns
      - True 45-degree diagonal truss I-struts (flanges + recessed web)
      - Chamfered triangular steel gusset plates at all joints
      - Riveted steel end-connection plates & raised structural rivet rows!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    chord_h = h * 0.145      # 0.29m top chord depth
    post_w = w * 0.145       # 0.29m end post width
    flange_y = hd * 0.90     # Main I-member flange half-width (0.162m)
    web_y = hd * 0.36        # Recessed web half-width (0.065m)
    plate_t = 0.026

    bm = bmesh.new()

    # 1. Top Chord I-beam (Z in [h - chord_h, h], recessed web along Y)
    top_flange_t = chord_h * 0.22
    top_poly_yz = [
        (-flange_y, h - chord_h),
        (flange_y, h - chord_h),
        (flange_y, h - chord_h + top_flange_t),
        (web_y, h - chord_h + top_flange_t + 0.018),
        (web_y, h - top_flange_t - 0.018),
        (flange_y, h - top_flange_t),
        (flange_y, h),
        (-flange_y, h),
        (-flange_y, h - top_flange_t),
        (-web_y, h - top_flange_t - 0.018),
        (-web_y, h - chord_h + top_flange_t + 0.018),
        (-flange_y, h - chord_h + top_flange_t),
    ]
    top_chord = make_extruded_polygon_x(top_poly_yz, -(hw - plate_t + 0.008), hw - plate_t + 0.008, mat_idx=0)
    apply_architectural_bevel(top_chord, 0.006, segments=1)
    merge_bmesh_with_material(bm, top_chord, mat_idx=0)

    # 2. Left & right vertical end-post columns with recessed web + riveted steel end-plates
    for sx in (-1.0, 1.0):
        # End-connection plate flush at X = ±hw
        px0 = -hw if sx < 0 else (hw - plate_t)
        px1 = (-hw + plate_t) if sx < 0 else hw
        end_plate = make_box_bmesh(px0, px1, -hd + 0.004, hd - 0.004, 0.004, h - 0.004, mat_idx=0)
        apply_architectural_bevel(end_plate, 0.005, segments=1, keep_x_ends_flush=hw)
        merge_bmesh_with_material(bm, end_plate, mat_idx=0)

        # Base anchor shoe plate at Z = 0
        bx0 = (-hw + plate_t - 0.006) if sx < 0 else (hw - post_w - 0.025)
        bx1 = (-hw + post_w + 0.025) if sx < 0 else (hw - plate_t + 0.006)
        base_shoe = make_box_bmesh(bx0, bx1, -hd + 0.004, hd - 0.004, 0.0, 0.042, mat_idx=0)
        apply_architectural_bevel(base_shoe, 0.005, segments=1)
        merge_bmesh_with_material(bm, base_shoe, mat_idx=0)

        # Vertical post inner flange + web
        post_web_x0 = (-hw + plate_t - 0.006) if sx < 0 else (hw - post_w + 0.036)
        post_web_x1 = (-hw + post_w - 0.036) if sx < 0 else (hw - plate_t + 0.006)
        post_web = make_box_bmesh(post_web_x0, post_web_x1, -web_y, web_y, 0.034, h - chord_h + 0.014, mat_idx=0)
        merge_bmesh_with_material(bm, post_web, mat_idx=0)

        inner_fl_x0 = (-hw + post_w - 0.046) if sx < 0 else (hw - post_w)
        inner_fl_x1 = (-hw + post_w) if sx < 0 else (hw - post_w + 0.046)
        inner_fl = make_box_bmesh(inner_fl_x0, inner_fl_x1, -flange_y, flange_y, 0.034, h - chord_h + 0.014, mat_idx=0)
        apply_architectural_bevel(inner_fl, 0.005, segments=1)
        merge_bmesh_with_material(bm, inner_fl, mat_idx=0)

    # 3. Pair of true 45-degree diagonal truss I-struts (web + outer/inner flanges!)
    strut_z0 = h * 0.34
    strut_z1 = h - chord_h + 0.04
    crown_x = w * 0.06
    for sx in (-1.0, 1.0):
        p_knee = Vector((sx * (hw - post_w + 0.04), 0.0, strut_z0))
        p_crown = Vector((sx * crown_x, 0.0, strut_z1))
        axis = (p_crown - p_knee).normalized()
        perp = Vector((-axis.z, 0.0, axis.x))

        # Recessed diagonal web
        d_web = make_oriented_box(p_knee, p_crown, width_y=web_y * 2.0, thickness_perp=0.145, mat_idx=0)
        merge_bmesh_with_material(bm, d_web, mat_idx=0)

        # Two wide I-beam flanges sandwiching the diagonal web
        for side_sign in (-1.0, 1.0):
            off = perp * (side_sign * 0.088)
            d_flange = make_oriented_box(
                p_knee + off, p_crown + off,
                width_y=flange_y * 1.92,
                thickness_perp=0.042,
                mat_idx=0,
            )
            apply_architectural_bevel(d_flange, 0.004, segments=1)
            merge_bmesh_with_material(bm, d_flange, mat_idx=0)

    # 4. Chamfered triangular steel gusset plates + raised rivet rows at joints!
    gusset_y = hd  # Proud of flanges (0.18 vs 0.162) so gussets read crisply
    gusset_t = 0.022

    # Central crown triangular gusset plate (front & back)
    crown_gusset_xz = [
        (-0.34, h - chord_h + 0.05),
        (0.34, h - chord_h + 0.05),
        (0.22, h - chord_h - 0.24),
        (-0.22, h - chord_h - 0.24),
    ]
    for sy in (-1.0, 1.0):
        y0 = (gusset_y - gusset_t) if sy > 0 else -gusset_y
        y1 = gusset_y if sy > 0 else -(gusset_y - gusset_t)
        gp = make_extruded_polygon_y(crown_gusset_xz, y0, y1, mat_idx=0)
        apply_architectural_bevel(gp, 0.004, segments=1)
        merge_bmesh_with_material(bm, gp, mat_idx=0)

        # Raised structural rivets on central crown gusset
        for rx in (-0.18, 0.0, 0.18):
            for rz in (h - chord_h - 0.04, h - chord_h - 0.15):
                riv = make_hex_bolt_head(
                    Vector((rx, sy * gusset_y, rz)),
                    Vector((0.0, sy, 0.0)),
                    radius=0.018,
                    height=0.013,
                    mat_idx=0,
                )
                merge_bmesh_with_material(bm, riv, mat_idx=0)

    # Left & right lower knee gusset plates + rivets
    for sx in (-1.0, 1.0):
        x_out = sx * (hw - 0.04)
        x_in = sx * (hw - post_w - 0.20)
        knee_xz = [
            (x_out, strut_z0 - 0.18),
            (x_out, strut_z0 + 0.24),
            (x_in, strut_z0 + 0.14),
            (x_in, strut_z0 - 0.08),
        ]
        if sx < 0:
            knee_xz.reverse()
        for sy in (-1.0, 1.0):
            y0 = (gusset_y - gusset_t) if sy > 0 else -gusset_y
            y1 = gusset_y if sy > 0 else -(gusset_y - gusset_t)
            kg = make_extruded_polygon_y(knee_xz, y0, y1, mat_idx=0)
            apply_architectural_bevel(kg, 0.004, segments=1)
            merge_bmesh_with_material(bm, kg, mat_idx=0)

            for rz in (strut_z0 - 0.06, strut_z0 + 0.09):
                riv = make_hex_bolt_head(
                    Vector((sx * (hw - post_w * 0.52), sy * gusset_y, rz)),
                    Vector((0.0, sy, 0.0)),
                    radius=0.018,
                    height=0.013,
                    mat_idx=0,
                )
                merge_bmesh_with_material(bm, riv, mat_idx=0)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


# ==============================================================================
# Interactive Prop Builders (Watertight Beveled Industrial Props)
# ==============================================================================

def build_explosive_barrel_intact(radius: float, height: float) -> bmesh.types.BMesh:
    r = radius
    h = height
    r_body = r * 0.925
    r_chime = r * 0.985
    r_rib = r * 1.00
    profile = [
        (r_body * 0.94, 0.0),
        (r_chime, 0.008),
        (r_chime, h * 0.042),
        (r_body, h * 0.062),
        (r_body, h * 0.300),
        (r_rib, h * 0.320),
        (r_rib, h * 0.362),
        (r_body, h * 0.382),
        (r_body, h * 0.618),
        (r_rib, h * 0.638),
        (r_rib, h * 0.680),
        (r_body, h * 0.700),
        (r_body, h * 0.938),
        (r_chime, h * 0.958),
        (r_chime, h * 0.992),
        (r_body * 0.96, h),
        (r_body * 0.90, h),
        (r_body * 0.88, h * 0.968),
    ]
    bm = make_lathed_bmesh(profile, segments=24, cap_bottom=True, cap_top=True, mat_idx=0)

    bung = make_lathed_bmesh(
        [
            (r * 0.14, h * 0.960),
            (r * 0.14, h * 0.992),
            (r * 0.11, h * 1.000),
        ],
        segments=12,
        cap_bottom=True,
        cap_top=True,
        mat_idx=0,
    )
    bmesh.ops.translate(bung, verts=bung.verts, vec=Vector((r * 0.42, 0.0, 0.0)))
    merge_bmesh_with_material(bm, bung, mat_idx=0)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_fuel_tank_intact(radius: float, height: float) -> bmesh.types.BMesh:
    r = radius
    r_shell = r * 0.985
    h = height
    z_foot_top = h * 0.085
    z_bot_dome0 = h * 0.070
    z_cyl0 = h * 0.22
    z_cyl1 = h * 0.74
    z_top_dome1 = h * 0.885
    z_valve_top = h * 0.975

    profile: List[Tuple[float, float]] = [
        (r_shell * 0.80, 0.0),
        (r_shell * 0.84, 0.012),
        (r_shell * 0.76, z_foot_top),
    ]
    dome_steps = 5
    for i in range(1, dome_steps + 1):
        t = i / dome_steps
        ang = t * (math.pi * 0.5)
        rr = r_shell * (0.74 + 0.26 * math.sin(ang))
        zz = z_bot_dome0 + (z_cyl0 - z_bot_dome0) * (1.0 - math.cos(ang))
        profile.append((rr, zz))

    z_mid = (z_cyl0 + z_cyl1) * 0.5
    profile.extend([
        (r, z_cyl0 + 0.015),
        (r_shell, z_cyl0 + 0.045),
        (r_shell, z_mid - 0.025),
        (r, z_mid),
        (r_shell, z_mid + 0.025),
        (r_shell, z_cyl1 - 0.045),
        (r, z_cyl1 - 0.015),
        (r_shell, z_cyl1),
    ])

    for i in range(1, dome_steps + 1):
        t = i / dome_steps
        ang = t * (math.pi * 0.5)
        rr = r_shell * (0.24 + 0.76 * math.cos(ang))
        zz = z_cyl1 + (z_top_dome1 - z_cyl1) * math.sin(ang)
        profile.append((rr, zz))

    profile.extend([
        (r_shell * 0.24, z_top_dome1 + h * 0.03),
        (r_shell * 0.14, z_top_dome1 + h * 0.04),
        (r_shell * 0.14, z_valve_top),
        (r_shell * 0.26, z_valve_top + h * 0.008),
        (r_shell * 0.26, h),
        (r_shell * 0.21, h),
    ])

    bm = make_lathed_bmesh(profile, segments=24, cap_bottom=True, cap_top=True, mat_idx=0)
    collar_z = z_top_dome1 + h * 0.022
    add_torus_loop_to_bmesh(
        bm,
        center=Vector((0.0, 0.0, collar_z)),
        major_rx=r_shell * 0.42,
        major_rz=h * 0.065,
        minor_r=r_shell * 0.048,
        major_segs=16,
        minor_segs=8,
        mat_idx=0,
    )
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_drop_weight_intact(radius: float, height: float) -> bmesh.types.BMesh:
    half_w = radius * 0.96
    h = height
    body_top = h * 0.78
    pad_top = h * 0.835

    bm = bmesh.new()
    spec_rings = [
        (0.0, half_w * 0.96, half_w * 0.96, half_w * 0.14),
        (h * 0.04, half_w, half_w, half_w * 0.15),
        (h * 0.18, half_w, half_w, half_w * 0.15),
        (h * 0.24, half_w * 0.93, half_w * 0.93, half_w * 0.18),
        (body_top * 0.94, half_w * 0.78, half_w * 0.78, half_w * 0.17),
        (body_top, half_w * 0.72, half_w * 0.72, half_w * 0.16),
        (pad_top, half_w * 0.34, half_w * 0.34, half_w * 0.07),
    ]
    rings = [make_chamfered_square_ring(bm, z, rx, ry, ch) for (z, rx, ry, ch) in spec_rings]
    loft_rings_bmesh(rings, bm, mat_idx=0)
    apply_architectural_bevel(bm, 0.018, segments=1, angle_threshold_deg=26.0)

    minor_r = max(0.038, half_w * 0.048)
    ring_rz = max(0.04, (h - pad_top - minor_r) * 0.65)
    ring_center_z = h - minor_r - ring_rz
    ring_rx = half_w * 0.22
    add_torus_loop_to_bmesh(
        bm,
        center=Vector((0.0, 0.0, ring_center_z)),
        major_rx=ring_rx,
        major_rz=ring_rz,
        minor_r=minor_r,
        major_segs=18,
        minor_segs=8,
        mat_idx=0,
    )
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


# ==============================================================================
# Convex Sub-Part Decomposition (Internal Seams Pre-Tagged as FractureInterior!)
# ==============================================================================

def _tag_faces_matching_normal(bm: bmesh.types.BMesh, normal: Vector, plane_val: float, mat_idx: int, tol: float = 0.012) -> None:
    """Tag faces lying on an internal decomposition seam plane with FractureInterior (slot 1)."""
    n = normal.normalized()
    for f in bm.faces:
        if f.normal.dot(n) > 0.95:
            center_proj = f.calc_center_median().dot(n)
            if abs(center_proj - plane_val) <= tol:
                f.material_index = mat_idx


def build_convex_fracture_parts(
    piece_id: str, size: Sequence[float], bevel: float, shrink_margin: float
) -> List[bmesh.types.BMesh]:
    """
    Returns strictly convex, watertight BMeshes partitioning `piece_id`, with internal
    joint seams inset by `shrink_margin * 0.5` AND pre-tagged as `FractureInterior` (slot 1).
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    gap = shrink_margin * 0.5
    b = min(bevel, 0.012)

    if piece_id == "wall":
        bm = make_box_bmesh(-hw, hw, -hd, hd, 0.0, h, mat_idx=0)
        apply_architectural_bevel(bm, b, segments=1)
        return [bm]

    if piece_id == "floor_slab":
        return [build_floor_slab_intact(size, bevel)]

    if piece_id == "sloped_roof":
        fascia_h = min(0.18, h * 0.11)
        poly_yz = [(-hd, 0.0), (hd, 0.0), (hd, h), (-hd, fascia_h)]
        bm = make_extruded_polygon_x(poly_yz, -hw, hw, mat_idx=0)
        apply_architectural_bevel(bm, b, segments=1)
        return [bm]

    if piece_id == "glass_pane":
        return [build_glass_pane_bmesh(w, h, d)]

    if piece_id == "window_wall":
        jamb = w * WINDOW_JAMB_FRAC
        sill = h * WINDOW_SILL_FRAC
        lintel_y = h * (1.0 - WINDOW_LINTEL_FRAC)

        p_sill = make_box_bmesh(-hw, hw, -hd, hd, 0.0, sill - gap, mat_idx=0)
        p_lintel = make_box_bmesh(-hw, hw, -hd, hd, lintel_y + gap, h, mat_idx=0)
        p_left = make_box_bmesh(-hw, -hw + jamb, -hd, hd, sill + gap, lintel_y - gap, mat_idx=0)
        p_right = make_box_bmesh(hw - jamb, hw, -hd, hd, sill + gap, lintel_y - gap, mat_idx=0)

        for p in (p_sill, p_lintel, p_left, p_right):
            apply_architectural_bevel(p, min(b, 0.010), segments=1)

        # Tag internal jamb/sill/lintel snap joints as FractureInterior (1)
        _tag_faces_matching_normal(p_sill, Vector((0, 0, 1)), sill - gap, 1)
        _tag_faces_matching_normal(p_lintel, Vector((0, 0, -1)), -(lintel_y + gap), 1)
        _tag_faces_matching_normal(p_left, Vector((0, 0, -1)), -(sill + gap), 1)
        _tag_faces_matching_normal(p_left, Vector((0, 0, 1)), lintel_y - gap, 1)
        _tag_faces_matching_normal(p_right, Vector((0, 0, -1)), -(sill + gap), 1)
        _tag_faces_matching_normal(p_right, Vector((0, 0, 1)), lintel_y - gap, 1)
        return [p_sill, p_lintel, p_left, p_right]

    if piece_id == "pillar":
        shaft_scale = 0.76
        plinth_h = min(0.14, h * 0.10)
        neck_h = min(0.24, h * 0.14)
        cap_flare_z = h - neck_h
        cap_top_z = h - plinth_h

        p_base = bmesh.new()
        loft_rings_bmesh(
            [
                make_chamfered_square_ring(p_base, 0.0, hw, hd, 0.024),
                make_chamfered_square_ring(p_base, plinth_h, hw, hd, 0.024),
                make_chamfered_square_ring(p_base, neck_h - gap, hw * shaft_scale, hd * shaft_scale, 0.040),
            ],
            p_base,
            mat_idx=0,
        )
        _tag_faces_matching_normal(p_base, Vector((0, 0, 1)), neck_h - gap, 1)

        p_shaft = bmesh.new()
        loft_rings_bmesh(
            [
                make_chamfered_square_ring(p_shaft, neck_h + gap, hw * shaft_scale, hd * shaft_scale, 0.040),
                make_chamfered_square_ring(p_shaft, cap_flare_z - gap, hw * shaft_scale, hd * shaft_scale, 0.040),
            ],
            p_shaft,
            mat_idx=0,
        )
        _tag_faces_matching_normal(p_shaft, Vector((0, 0, -1)), -(neck_h + gap), 1)
        _tag_faces_matching_normal(p_shaft, Vector((0, 0, 1)), cap_flare_z - gap, 1)

        p_cap = bmesh.new()
        loft_rings_bmesh(
            [
                make_chamfered_square_ring(p_cap, cap_flare_z + gap, hw * shaft_scale, hd * shaft_scale, 0.040),
                make_chamfered_square_ring(p_cap, cap_top_z, hw, hd, 0.024),
                make_chamfered_square_ring(p_cap, h, hw, hd, 0.024),
            ],
            p_cap,
            mat_idx=0,
        )
        _tag_faces_matching_normal(p_cap, Vector((0, 0, -1)), -(cap_flare_z + gap), 1)
        return [p_base, p_shaft, p_cap]

    if piece_id == "beam":
        flange_h = h * 0.20
        web_hd = hd * 0.28
        p_bot = make_box_bmesh(-hw, hw, -hd, hd, 0.0, flange_h - gap, mat_idx=0)
        p_web = make_box_bmesh(-hw, hw, -web_hd, web_hd, flange_h + gap, h - flange_h - gap, mat_idx=0)
        p_top = make_box_bmesh(-hw, hw, -hd, hd, h - flange_h + gap, h, mat_idx=0)
        for p in (p_bot, p_web, p_top):
            apply_architectural_bevel(p, min(b, 0.007), segments=1)
        _tag_faces_matching_normal(p_bot, Vector((0, 0, 1)), flange_h - gap, 1)
        _tag_faces_matching_normal(p_web, Vector((0, 0, -1)), -(flange_h + gap), 1)
        _tag_faces_matching_normal(p_web, Vector((0, 0, 1)), h - flange_h - gap, 1)
        _tag_faces_matching_normal(p_top, Vector((0, 0, -1)), -(h - flange_h + gap), 1)
        return [p_bot, p_web, p_top]

    if piece_id == "stairs":
        # 4 paired convex stepped blocks (each spans 2 steps) so BSP slices them into sharp triangular wedges!
        blocks = 4
        block_run = d / blocks
        block_rise = h / blocks
        parts = []
        for i in range(blocks):
            y0 = -hd + i * block_run + (gap if i > 0 else 0.0)
            y1 = -hd + (i + 1) * block_run - (gap if i < blocks - 1 else 0.0)
            z1 = (i + 1) * block_rise
            box = make_box_bmesh(-hw, hw, y0, y1, 0.0, z1, mat_idx=0)
            apply_architectural_bevel(box, min(b, 0.009), segments=1)
            if i > 0:
                _tag_faces_matching_normal(box, Vector((0, -1, 0)), -y0, 1)
            if i < blocks - 1:
                _tag_faces_matching_normal(box, Vector((0, 1, 0)), y1, 1)
            parts.append(box)
        return parts

    if piece_id == "support_brace":
        chord_h = h * 0.145
        post_w = w * 0.145
        haunch_z0 = h * 0.34
        crown_hw = w * 0.08

        p_top = make_box_bmesh(-hw, hw, -hd, hd, h - chord_h + gap, h, mat_idx=0)
        p_left = make_box_bmesh(-hw, -hw + post_w - gap, -hd, hd, 0.0, h - chord_h - gap, mat_idx=0)
        p_right = make_box_bmesh(hw - post_w + gap, hw, -hd, hd, 0.0, h - chord_h - gap, mat_idx=0)
        p_lh = make_extruded_polygon_y(
            [
                (-hw + post_w + gap, haunch_z0 + gap),
                (-crown_hw - gap, h - chord_h - gap),
                (-hw + post_w + gap, h - chord_h - gap),
            ],
            -hd * 0.90,
            hd * 0.90,
            mat_idx=0,
        )
        p_rh = make_extruded_polygon_y(
            [
                (hw - post_w - gap, haunch_z0 + gap),
                (hw - post_w - gap, h - chord_h - gap),
                (crown_hw + gap, h - chord_h - gap),
            ],
            -hd * 0.90,
            hd * 0.90,
            mat_idx=0,
        )
        parts = [p_top, p_left, p_right, p_lh, p_rh]
        for p in parts:
            apply_architectural_bevel(p, min(b, 0.008), segments=1)
        _tag_faces_matching_normal(p_top, Vector((0, 0, -1)), -(h - chord_h + gap), 1)
        _tag_faces_matching_normal(p_left, Vector((0, 0, 1)), h - chord_h - gap, 1)
        _tag_faces_matching_normal(p_right, Vector((0, 0, 1)), h - chord_h - gap, 1)
        _tag_faces_matching_normal(p_lh, Vector((0, 0, 1)), h - chord_h - gap, 1)
        _tag_faces_matching_normal(p_lh, Vector((-1, 0, 0)), -(-hw + post_w + gap), 1)
        _tag_faces_matching_normal(p_rh, Vector((0, 0, 1)), h - chord_h - gap, 1)
        _tag_faces_matching_normal(p_rh, Vector((1, 0, 0)), hw - post_w - gap, 1)
        return parts

    bm = make_box_bmesh(-hw, hw, -hd, hd, 0.0, h, mat_idx=0)
    apply_architectural_bevel(bm, b, segments=1)
    return [bm]


# ==============================================================================
# Wave 4 Sharp Triangular / Diagonal-Wedge BSP Half-Space Fracture Engine
# ==============================================================================

def _bmesh_bounds(bm: bmesh.types.BMesh) -> Tuple[Vector, Vector]:
    xs = [v.co.x for v in bm.verts]
    ys = [v.co.y for v in bm.verts]
    zs = [v.co.z for v in bm.verts]
    return Vector((min(xs), min(ys), min(zs))), Vector((max(xs), max(ys), max(zs)))


def _convex_hull_2d(pts: Sequence[Tuple[float, float]]) -> List[Tuple[float, float]]:
    """Andrew's monotone chain 2D convex hull."""
    uniq = sorted(set((round(x, 5), round(y, 5)) for x, y in pts))
    if len(uniq) <= 2:
        return uniq

    def cross(o: Tuple[float, float], a: Tuple[float, float], b: Tuple[float, float]) -> float:
        return (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0])

    lower: List[Tuple[float, float]] = []
    for p in uniq:
        while len(lower) >= 2 and cross(lower[-2], lower[-1], p) <= 1e-7:
            lower.pop()
        lower.append(p)
    upper: List[Tuple[float, float]] = []
    for p in reversed(uniq):
        while len(upper) >= 2 and cross(upper[-2], upper[-1], p) <= 1e-7:
            upper.pop()
        upper.append(p)
    return lower[:-1] + upper[:-1]


def _cap_open_cut_loop_with_mat(bm: bmesh.types.BMesh, mat_idx: int) -> None:
    """Cap open boundary edges from bisect_plane and tag ALL newly created cut faces with `mat_idx`."""
    bm.edges.ensure_lookup_table()
    boundary = [e for e in bm.edges if e.is_boundary]
    if not boundary:
        return
    res = bmesh.ops.holes_fill(bm, edges=boundary, sides=0)
    for f in res.get("faces", []):
        f.material_index = mat_idx

    bm.edges.ensure_lookup_table()
    remaining = [e for e in bm.edges if e.is_boundary]
    if remaining:
        res2 = bmesh.ops.triangle_fill(bm, edges=remaining, use_beauty=True)
        for f in res2.get("faces", []):
            f.material_index = mat_idx

    bm.edges.ensure_lookup_table()
    remaining2 = [e for e in bm.edges if e.is_boundary]
    if remaining2:
        res3 = bmesh.ops.contextual_create(bm, geom=remaining2)
        for f in res3.get("faces", []):
            f.material_index = mat_idx


def _reconstruct_convex_preserving_materials(
    broken_bm: bmesh.types.BMesh,
    fallback_interior_mat: int = 1,
) -> bmesh.types.BMesh:
    """
    If a grazing bevel cut creates a folded micro-edge, rebuild exact convex hull while
    faithfully preserving OuterFacade (0) vs FractureInterior (1) face material assignments!
    """
    orig_planes: List[Tuple[Vector, Vector, int]] = []
    for f in broken_bm.faces:
        if f.normal.length_squared > 1e-10:
            orig_planes.append((f.calc_center_median().copy(), f.normal.copy(), f.material_index))

    hull_bm = bmesh.new()
    for v in broken_bm.verts:
        hull_bm.verts.new(v.co)
    bmesh.ops.remove_doubles(hull_bm, verts=hull_bm.verts, dist=5e-4)
    bmesh.ops.convex_hull(hull_bm, input=list(hull_bm.verts))
    unused = [v for v in hull_bm.verts if len(v.link_faces) == 0]
    if unused:
        bmesh.ops.delete(hull_bm, geom=unused, context="VERTS")
    bmesh.ops.dissolve_limit(
        hull_bm,
        angle_limit=math.radians(0.4),
        use_dissolve_boundaries=False,
        verts=list(hull_bm.verts),
        edges=list(hull_bm.edges),
    )
    bmesh.ops.recalc_face_normals(hull_bm, faces=hull_bm.faces)

    for f in hull_bm.faces:
        fc = f.calc_center_median()
        fn = f.normal
        best_mat = fallback_interior_mat
        best_score = -1.0
        for oc, on, omat in orig_planes:
            dot = fn.dot(on)
            if dot > 0.96:
                plane_dist = abs((fc - oc).dot(on))
                score = dot - plane_dist * 4.0
                if score > best_score:
                    best_score = score
                    best_mat = omat
        f.material_index = best_mat
    return hull_bm


def _clip_half_space(
    src_bm: bmesh.types.BMesh,
    plane_co: Vector,
    plane_no: Vector,
    interior_mat_idx: int = 1,
) -> Optional[bmesh.types.BMesh]:
    """Keep the half-space `(p - plane_co) . plane_no <= 0` and tag cut cap with `interior_mat_idx`."""
    bm = src_bm.copy()
    bm.verts.ensure_lookup_table()
    dists = [(v.co - plane_co).dot(plane_no) for v in bm.verts]
    if max(dists) <= 1e-5:
        return bm
    if min(dists) >= -1e-5:
        bm.free()
        return None

    geom = list(bm.verts) + list(bm.edges) + list(bm.faces)
    bmesh.ops.bisect_plane(
        bm,
        geom=geom,
        dist=1e-5,
        plane_co=plane_co,
        plane_no=plane_no,
        use_snap_center=False,
        clear_outer=True,
        clear_inner=False,
    )
    _cap_open_cut_loop_with_mat(bm, interior_mat_idx)
    bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=2e-4)
    bmesh.ops.dissolve_degenerate(bm, dist=2e-4, edges=bm.edges)
    bmesh.ops.dissolve_limit(
        bm,
        angle_limit=math.radians(0.4),
        use_dissolve_boundaries=False,
        verts=list(bm.verts),
        edges=list(bm.edges),
    )
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)

    if not is_triangulated_strictly_manifold(bm) and len(bm.verts) >= 4:
        rebuilt = _reconstruct_convex_preserving_materials(bm, fallback_interior_mat=interior_mat_idx)
        bm.free()
        bm = rebuilt

    ok, _ = check_bmesh_watertight(bm)
    if not ok or not is_triangulated_strictly_manifold(bm) or bm.calc_volume(signed=True) < 1.5e-5:
        bm.free()
        return None
    return bm


def _split_chunk_bsp(
    bm: bmesh.types.BMesh,
    plane_co: Vector,
    plane_no: Vector,
    half_gap: float,
    interior_mat_idx: int = 1,
    min_child_vol_frac: float = 0.14,
) -> Optional[Tuple[bmesh.types.BMesh, bmesh.types.BMesh]]:
    """
    Split a convex chunk into two strictly disjoint, convex, watertight children separated by
    exact `2 * half_gap` along `plane_no`, tagging both exposed cut caps with `interior_mat_idx`.
    """
    n = plane_no.normalized()
    parent_vol = max(1e-6, abs(bm.calc_volume(signed=True)))
    min_vol = max(2e-5, parent_vol * min_child_vol_frac)

    neg_bm = _clip_half_space(bm, plane_co - n * half_gap, n, interior_mat_idx=interior_mat_idx)
    if neg_bm is None or neg_bm.calc_volume(signed=True) < min_vol:
        if neg_bm is not None:
            neg_bm.free()
        return None

    pos_bm = _clip_half_space(bm, plane_co + n * half_gap, -n, interior_mat_idx=interior_mat_idx)
    if pos_bm is None or pos_bm.calc_volume(signed=True) < min_vol:
        neg_bm.free()
        if pos_bm is not None:
            pos_bm.free()
        return None

    return neg_bm, pos_bm


def _pick_triangular_split_plane(
    bm: bmesh.types.BMesh,
    grain_blender: Vector,
    rng: random.Random,
    piece_id: str,
    split_step: int,
    variant_sign: float,
) -> Tuple[Vector, Vector]:
    """
    Compute a dramatic sharp triangular / diagonal-wedge split plane `(plane_co, plane_no)`.
    - On flat/slab pieces (`wall`, `floor_slab`, `sloped_roof`, `window_wall`, `stairs`,
      `support_brace`): connects a sharp corner of the 2D convex silhouette to a point on
      the opposite longest edge (cutting rectangles into triangles, and triangles into sharper
      triangles!), then tilts the normal obliquely (`±12°..24°`) through thickness!
    - On grain-stretched elongated pieces (`pillar`, `beam`): cuts steep diagonal wedges &
      pointed lengthwise splinters angled `16°..36°` off the dominant grain axis!
    """
    bmin, bmax = _bmesh_bounds(bm)
    ext = bmax - bmin
    _, centroid = compute_bmesh_volume_and_centroid(bm)

    # Check if strongly grain-stretched (pillar / beam)
    g_vals = [grain_blender.x, grain_blender.y, grain_blender.z]
    g_ratio = max(g_vals) / max(0.05, min(g_vals))
    if g_ratio >= 1.8 and piece_id in ("pillar", "beam"):
        long_axis_idx = max(range(3), key=lambda i: g_vals[i])
        other_axes = [i for i in range(3) if i != long_axis_idx]
        # Alternate between steep diagonal shear-wedge cross-splits and pointed lengthwise splinters
        e_long = Vector((1.0 if long_axis_idx == 0 else 0.0, 1.0 if long_axis_idx == 1 else 0.0, 1.0 if long_axis_idx == 2 else 0.0))
        e_o1 = Vector((1.0 if other_axes[0] == 0 else 0.0, 1.0 if other_axes[0] == 1 else 0.0, 1.0 if other_axes[0] == 2 else 0.0))
        e_o2 = Vector((1.0 if other_axes[1] == 0 else 0.0, 1.0 if other_axes[1] == 1 else 0.0, 1.0 if other_axes[1] == 2 else 0.0))

        # Randomize azimuthal angle around the long axis
        az = rng.uniform(0.0, 2.0 * math.pi)
        trans = (e_o1 * math.cos(az) + e_o2 * math.sin(az)).normalized()

        # Steep diagonal wedge angle: 28°..56° from transverse so splinters have sharp pointed tips!
        if ext[long_axis_idx] > max(ext[other_axes[0]], ext[other_axes[1]]) * 1.35:
            # Cross-wedge snap with steep oblique angle (creates pointed triangular column/beam ends)
            tilt = rng.uniform(math.radians(32.0), math.radians(56.0)) * (1.0 if (split_step % 2 == 0) else -1.0) * variant_sign
            normal = (e_long * math.cos(tilt) + trans * math.sin(tilt)).normalized()
        else:
            # Lengthwise diagonal splinter cut
            tilt = rng.uniform(math.radians(14.0), math.radians(32.0)) * variant_sign
            normal = (trans * math.cos(tilt) + e_long * math.sin(tilt)).normalized()

        # Offset slightly along centroid for organic asymmetry
        jitter = Vector((
            rng.uniform(-ext.x * 0.09, ext.x * 0.09),
            rng.uniform(-ext.y * 0.09, ext.y * 0.09),
            rng.uniform(-ext.z * 0.09, ext.z * 0.09),
        ))
        return centroid + jitter, normal

    # Dominant 2D face axes = the 2 largest bounding-box axes (thin axis = thickness)
    dims = [(ext.x, 0), (ext.y, 1), (ext.z, 2)]
    dims.sort(key=lambda t: t[0], reverse=True)
    u_idx, v_idx, t_idx = dims[0][1], dims[1][1], dims[2][1]

    def axis_vec(idx: int) -> Vector:
        return Vector((1.0 if idx == 0 else 0.0, 1.0 if idx == 1 else 0.0, 1.0 if idx == 2 else 0.0))

    eu, ev, et = axis_vec(u_idx), axis_vec(v_idx), axis_vec(t_idx)

    # Project vertices onto (u, v) and take 2D convex hull
    pts_2d = [(v.co[u_idx], v.co[v_idx]) for v in bm.verts]
    hull = _convex_hull_2d(pts_2d)

    if len(hull) >= 3:
        # Find longest edge (A, B) of the 2D silhouette
        edge_lens = []
        nh = len(hull)
        for i in range(nh):
            a = hull[i]
            b = hull[(i + 1) % nh]
            d2 = (b[0] - a[0]) ** 2 + (b[1] - a[1]) ** 2
            edge_lens.append((d2, i))
        edge_lens.sort(reverse=True)

        # On first split of a 4-corner rectangle, cut directly corner-to-corner diagonally (pure triangles!)
        if split_step == 0 and nh == 4:
            # Choose '/' diagonal for variant +1 and '\' diagonal for variant -1
            if variant_sign > 0:
                p_start, p_end = hull[0], hull[2]
            else:
                p_start, p_end = hull[1], hull[3]
            # Slight organic jitter along perimeter so it looks naturally fractured, not CAD-sterile
            p_start = (
                p_start[0] + (hull[(1 if variant_sign > 0 else 2)][0] - p_start[0]) * rng.uniform(0.0, 0.14),
                p_start[1] + (hull[(1 if variant_sign > 0 else 2)][1] - p_start[1]) * rng.uniform(0.0, 0.14),
            )
            p_end = (
                p_end[0] + (hull[(3 if variant_sign > 0 else 0)][0] - p_end[0]) * rng.uniform(0.0, 0.14),
                p_end[1] + (hull[(3 if variant_sign > 0 else 0)][1] - p_end[1]) * rng.uniform(0.0, 0.14),
            )
        else:
            # Connect the farthest opposite corner vertex C to an organic interior point M on longest edge (A, B)!
            best_i = edge_lens[0][1]
            a = hull[best_i]
            b = hull[(best_i + 1) % nh]
            abx, aby = b[0] - a[0], b[1] - a[1]
            ab_len = math.hypot(abx, aby) + 1e-8
            # Find farthest vertex C from line AB
            c_idx = max(
                range(nh),
                key=lambda k: abs((hull[k][0] - a[0]) * aby - (hull[k][1] - a[1]) * abx) / ab_len,
            )
            p_start = hull[c_idx]
            frac = rng.uniform(0.30, 0.70)
            p_end = (a[0] + abx * frac, a[1] + aby * frac)

        du = p_end[0] - p_start[0]
        dv = p_end[1] - p_start[1]
        seg_len = math.hypot(du, dv)
        if seg_len > 1e-4:
            # In-plane normal perpendicular to cut line (p_start -> p_end)
            nu, nv = -dv / seg_len, du / seg_len
            n_inplane = (eu * nu + ev * nv).normalized()

            # Oblique 3D tilt through slab thickness (`±10°..22°`) for jagged 3D beveled stone wedges!
            max_tilt = 22.0 if ext[t_idx] > 0.12 else 8.0
            tilt_deg = rng.uniform(8.0, max_tilt) * (1.0 if rng.random() < 0.5 else -1.0)
            tilt_rad = math.radians(tilt_deg)
            normal = (n_inplane * math.cos(tilt_rad) + et * math.sin(tilt_rad)).normalized()

            mid_u = (p_start[0] + p_end[0]) * 0.5
            mid_v = (p_start[1] + p_end[1]) * 0.5
            plane_co = eu * mid_u + ev * mid_v + et * centroid[t_idx]
            return plane_co, normal

    # Fallback diagonal normal
    ang = rng.uniform(math.radians(25.0), math.radians(65.0)) * variant_sign
    normal = (eu * math.cos(ang) + ev * math.sin(ang) + et * rng.uniform(-0.25, 0.25)).normalized()
    return centroid, normal


def _generate_glass_dagger_shards(
    base_bm: bmesh.types.BMesh,
    target_chunks: int,
    shrink_margin: float,
    rng: random.Random,
) -> List[bmesh.types.BMesh]:
    """
    Generate `target_chunks` (default 16) razor-sharp radiating triangular glass daggers
    emanating from an off-center impact epicenter!
    """
    bmin, bmax = _bmesh_bounds(base_bm)
    ext = bmax - bmin
    half_gap = shrink_margin * 0.5

    # Off-center bullet/blast impact epicenter in the glass plane (X, Z)
    epi_x = bmin.x + ext.x * rng.uniform(0.36, 0.64)
    epi_y = (bmin.y + bmax.y) * 0.5
    epi_z = bmin.z + ext.z * rng.uniform(0.38, 0.64)
    epicenter = Vector((epi_x, epi_y, epi_z))

    # Build a radial fan of wedges around the impact epicenter
    n_radial = min(max(6, target_chunks // 2 + 2), target_chunks)
    base_angles = sorted(
        (2.0 * math.pi * i) / n_radial + rng.uniform(-0.18, 0.18)
        for i in range(n_radial)
    )

    chunks: List[bmesh.types.BMesh] = []
    for i in range(n_radial):
        a0 = base_angles[i]
        a1 = base_angles[(i + 1) % n_radial]
        # Ensure CCW wedge span < pi
        span = (a1 - a0) % (2.0 * math.pi)
        if span <= 0.08 or span >= math.pi - 0.05:
            continue

        # Ray 0 outward normal (pointing OUTSIDE wedge, i.e., clockwise from ray a0)
        n0 = Vector((math.sin(a0), 0.0, -math.cos(a0))).normalized()
        # Ray 1 outward normal (pointing OUTSIDE wedge, i.e., CCW from ray a1)
        n1 = Vector((-math.sin(a1), 0.0, math.cos(a1))).normalized()

        wedge = _clip_half_space(base_bm, epicenter - n0 * half_gap, n0, interior_mat_idx=0)
        if wedge is None:
            continue
        wedge2 = _clip_half_space(wedge, epicenter - n1 * half_gap, n1, interior_mat_idx=0)
        wedge.free()
        if wedge2 is not None:
            chunks.append(wedge2)

    # Subdivide largest radial wedges with oblique diagonal shatter chords until target_chunks!
    attempts = 0
    while len(chunks) < target_chunks and attempts < target_chunks * 12:
        attempts += 1
        # Pick largest wedge
        vols = [max(1e-7, abs(c.calc_volume(signed=True))) * rng.uniform(0.85, 1.20) for c in chunks]
        idx = max(range(len(chunks)), key=lambda i: vols[i])
        target_bm = chunks[idx]

        # Oblique shatter chord cutting diagonally across the wedge -> sharp triangular glass dagger + tip!
        plane_co, plane_no = _pick_triangular_split_plane(
            target_bm, Vector((1.0, 1.0, 1.0)), rng, "glass_pane", attempts, 1.0
        )
        # Keep glass fracture planes cleanly through-thickness (tiny Y tilt <= 4 deg)
        plane_no.y *= 0.15
        if plane_no.length_squared < 1e-8:
            continue
        plane_no.normalize()

        res = _split_chunk_bsp(target_bm, plane_co, plane_no, half_gap, interior_mat_idx=0, min_child_vol_frac=0.16)
        if res is not None:
            neg_bm, pos_bm = res
            target_bm.free()
            chunks[idx] = neg_bm
            chunks.append(pos_bm)

    return chunks


def _triangle_area_2d(tri: Tuple[Tuple[float, float], Tuple[float, float], Tuple[float, float]]) -> float:
    a, b, c = tri
    return 0.5 * abs((b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0]))


def _bsp_fracture_convex_part(
    part_bm: bmesh.types.BMesh,
    target_count: int,
    grain_blender: Vector,
    shrink_margin: float,
    rng: random.Random,
    piece_id: str,
    variant_sign: float,
) -> List[bmesh.types.BMesh]:
    """
    Recursively split a convex part into `target_count` unmistakable razor-sharp triangular
    wedges (3-corner oblique 3D triangular slabs/shards for walls, floor slabs, window walls,
    roofs, stairs, braces; steep diagonal pointed splinters for grain-stretched pillars/beams).
    """
    if target_count <= 1:
        return [part_bm]

    half_gap = shrink_margin * 0.5
    g_vals = [grain_blender.x, grain_blender.y, grain_blender.z]
    g_ratio = max(g_vals) / max(0.05, min(g_vals))

    # Grain-stretched elongated structural members (pillar & beam): steep diagonal shear wedges!
    if g_ratio >= 1.8 and piece_id in ("pillar", "beam"):
        chunks: List[bmesh.types.BMesh] = [part_bm]
        split_step = 0
        for _ in range(target_count * 14):
            if len(chunks) >= target_count:
                break
            vols = [max(1e-7, abs(c.calc_volume(signed=True))) * rng.uniform(0.78, 1.26) for c in chunks]
            idx = max(range(len(chunks)), key=lambda i: vols[i])
            parent = chunks[idx]
            plane_co, plane_no = _pick_triangular_split_plane(
                parent, grain_blender, rng, piece_id, split_step, variant_sign
            )
            res = _split_chunk_bsp(parent, plane_co, plane_no, half_gap, interior_mat_idx=1, min_child_vol_frac=0.14)
            if res is not None:
                neg_bm, pos_bm = res
                parent.free()
                chunks[idx] = neg_bm
                chunks.append(pos_bm)
                split_step += 1
        return chunks

    # Flat / slab / frame / roof / stair pieces: EXACT 2D-Triangle-Guided 3D Oblique Wedge BSP!
    bmin, bmax = _bmesh_bounds(part_bm)
    ext = bmax - bmin
    mid = (bmin + bmax) * 0.5

    # Pick dominant 2D face axes (u, v) and thin thickness axis (t)
    dims = [(ext.x, 0), (ext.y, 1), (ext.z, 2)]
    dims.sort(key=lambda pair: pair[0], reverse=True)
    u_idx, v_idx, t_idx = dims[0][1], dims[1][1], dims[2][1]

    def axis_vec(idx: int) -> Vector:
        return Vector((1.0 if idx == 0 else 0.0, 1.0 if idx == 1 else 0.0, 1.0 if idx == 2 else 0.0))

    eu, ev, et = axis_vec(u_idx), axis_vec(v_idx), axis_vec(t_idx)
    u0, u1 = bmin[u_idx], bmax[u_idx]
    v0, v1 = bmin[v_idx], bmax[v_idx]

    # Define 4 corners of the dominant 2D bounding rectangle
    c00 = (u0, v0)
    c10 = (u1, v0)
    c11 = (u1, v1)
    c01 = (u0, v1)

    def make_3d_cut_plane(
        p_a: Tuple[float, float], p_b: Tuple[float, float], max_tilt_deg: float = 12.0
    ) -> Tuple[Vector, Vector]:
        du = p_b[0] - p_a[0]
        dv = p_b[1] - p_a[1]
        seg_len = math.hypot(du, dv) + 1e-9
        # In-plane unit normal pointing left of (p_a -> p_b)
        nu, nv = -dv / seg_len, du / seg_len
        n_inplane = (eu * nu + ev * nv).normalized()
        # Subtle 3D oblique bevel tilt through thickness so fracture face angles sharply without blunting tips!
        tilt_deg = rng.uniform(4.5, max_tilt_deg) * (1.0 if rng.random() < 0.5 else -1.0)
        tilt_rad = math.radians(tilt_deg)
        normal = (n_inplane * math.cos(tilt_rad) + et * math.sin(tilt_rad)).normalized()
        plane_co = eu * ((p_a[0] + p_b[0]) * 0.5) + ev * ((p_a[1] + p_b[1]) * 0.5) + et * mid[t_idx]
        return plane_co, normal

    # Step 1: Cut rectangle corner-to-corner diagonally into 2 pure triangles!
    if variant_sign > 0:
        # '/' diagonal from c00 -> c11
        diag_a, diag_b = c00, c11
        tri_pos_init = (c00, c11, c01)  # left side of (c00 -> c11) => +n side
        tri_neg_init = (c00, c10, c11)  # right side of (c00 -> c11) => -n side
    else:
        # '\' diagonal from c10 -> c01
        diag_a, diag_b = c10, c01
        tri_pos_init = (c10, c01, c00)  # left side of (c10 -> c01) => +n side
        tri_neg_init = (c10, c11, c01)  # right side of (c10 -> c01) => -n side

    # Check whether the first diagonal split succeeds (note: sloped_roof is already triangular along one axis!)
    first_plane_co, first_plane_no = make_3d_cut_plane(diag_a, diag_b, max_tilt_deg=11.0)
    first_split = _split_chunk_bsp(part_bm, first_plane_co, first_plane_no, half_gap, interior_mat_idx=1, min_child_vol_frac=0.10)

    tri_chunks: List[Tuple[bmesh.types.BMesh, Tuple[Tuple[float, float], Tuple[float, float], Tuple[float, float]]]] = []
    if first_split is not None:
        neg_bm, pos_bm = first_split
        part_bm.free()
        # Match neg_bm / pos_bm to their exact 2D triangles by centroid sign!
        _, neg_c = compute_bmesh_volume_and_centroid(neg_bm)
        # Check which triangle centroid is on the negative side of first_plane_no
        t_neg_u = sum(p[0] for p in tri_neg_init) / 3.0
        t_neg_v = sum(p[1] for p in tri_neg_init) / 3.0
        t_neg_3d = eu * t_neg_u + ev * t_neg_v + et * mid[t_idx]
        if (t_neg_3d - first_plane_co).dot(first_plane_no) <= 0.0:
            tri_chunks.append((neg_bm, tri_neg_init))
            tri_chunks.append((pos_bm, tri_pos_init))
        else:
            tri_chunks.append((neg_bm, tri_pos_init))
            tri_chunks.append((pos_bm, tri_neg_init))
    else:
        # Already a triangular silhouette (e.g., support_brace haunch): extract its 3-corner hull!
        hull = _convex_hull_2d([(v.co[u_idx], v.co[v_idx]) for v in part_bm.verts])
        if len(hull) >= 3:
            tri_chunks.append((part_bm, (hull[0], hull[len(hull) // 3], hull[(2 * len(hull)) // 3])))
        else:
            tri_chunks.append((part_bm, (c00, c10, c11)))

    # Step 2: Recursively split the largest triangle from apex C to point M on longest edge (A, B)!
    max_attempts = target_count * 12
    for attempt in range(max_attempts):
        if len(tri_chunks) >= target_count:
            break

        # Choose largest triangle chunk (slightly weighted by random factor for natural shard scale mix)
        scores = [
            max(1e-7, abs(cbm.calc_volume(signed=True))) * rng.uniform(0.80, 1.25)
            for (cbm, _tri) in tri_chunks
        ]
        idx = max(range(len(tri_chunks)), key=lambda i: scores[i])
        parent_bm, (pa, pb, pc) = tri_chunks[idx]

        # Find the longest edge of triangle (pa, pb, pc) and its opposite sharp apex!
        edges = [
            ((pa[0] - pb[0]) ** 2 + (pa[1] - pb[1]) ** 2, pa, pb, pc),
            ((pb[0] - pc[0]) ** 2 + (pb[1] - pc[1]) ** 2, pb, pc, pa),
            ((pc[0] - pa[0]) ** 2 + (pc[1] - pa[1]) ** 2, pc, pa, pb),
        ]
        edges.sort(key=lambda item: item[0], reverse=True)
        _, ea, eb, apex = edges[0]

        frac = rng.uniform(0.32, 0.68)
        m_pt = (ea[0] + (eb[0] - ea[0]) * frac, ea[1] + (eb[1] - ea[1]) * frac)

        plane_co, plane_no = make_3d_cut_plane(apex, m_pt, max_tilt_deg=11.0)
        split_res = _split_chunk_bsp(parent_bm, plane_co, plane_no, half_gap, interior_mat_idx=1, min_child_vol_frac=0.14)
        if split_res is None:
            # Try splitting the second-longest edge if first was grazing
            _, ea, eb, apex = edges[1]
            m_pt = (ea[0] + (eb[0] - ea[0]) * 0.5, ea[1] + (eb[1] - ea[1]) * 0.5)
            plane_co, plane_no = make_3d_cut_plane(apex, m_pt, max_tilt_deg=8.0)
            split_res = _split_chunk_bsp(parent_bm, plane_co, plane_no, half_gap, interior_mat_idx=1, min_child_vol_frac=0.12)
            if split_res is None:
                continue

        neg_bm, pos_bm = split_res
        parent_bm.free()

        tri1 = (apex, ea, m_pt)
        tri2 = (apex, m_pt, eb)
        t1_3d = eu * ((tri1[0][0] + tri1[1][0] + tri1[2][0]) / 3.0) + ev * ((tri1[0][1] + tri1[1][1] + tri1[2][1]) / 3.0) + et * mid[t_idx]
        if (t1_3d - plane_co).dot(plane_no) <= 0.0:
            tri_chunks[idx] = (neg_bm, tri1)
            tri_chunks.append((pos_bm, tri2))
        else:
            tri_chunks[idx] = (neg_bm, tri2)
            tri_chunks.append((pos_bm, tri1))

    return [cbm for (cbm, _tri) in tri_chunks]


# ==============================================================================
# Bent Protruding Dark Steel Rebar Generator (Slot 2 = `Rebar`)
# ==============================================================================

def add_protruding_rebar_to_chunk(
    chunk_bm: bmesh.types.BMesh,
    rng: random.Random,
    min_rods: int = 3,
    max_rods: int = 5,
) -> int:
    """
    Merge 3-5 bent/jagged protruding dark steel rebar rods (material slot 2 = `Rebar`)
    sticking 0.16-0.42m out of `FractureInterior` (slot 1) cut faces of concrete chunks!
    Returns exact number of rebar rods added.
    """
    chunk_bm.faces.ensure_lookup_table()
    cut_faces = [
        f for f in chunk_bm.faces
        if f.material_index == 1 and f.calc_area() >= 0.008 and f.normal.length_squared > 1e-8
    ]
    if not cut_faces:
        return 0

    cut_faces.sort(key=lambda f: f.calc_area(), reverse=True)
    target_rods = rng.randint(min_rods, max_rods)

    # Collect well-spaced anchor points across the cut fracture faces
    anchors: List[Tuple[Vector, Vector]] = []
    min_spacing = 0.055

    # Round-robin across largest cut faces so rods sprout from multiple broken edges naturally
    candidate_faces = cut_faces[: min(4, len(cut_faces))]
    attempts = 0
    while len(anchors) < target_rods and attempts < target_rods * 16:
        attempts += 1
        face = candidate_faces[(attempts - 1) % len(candidate_faces)]
        fc = face.calc_center_median()
        fn = face.normal.normalized()
        # Sample an interior point safely away from sharp polygon perimeter
        rv = face.verts[rng.randrange(len(face.verts))].co
        blend = rng.uniform(0.10, 0.42) if attempts > len(candidate_faces) else rng.uniform(0.05, 0.25)
        pt = fc.lerp(rv, blend)

        if all((pt - a_pt).length >= min_spacing for a_pt, _ in anchors):
            anchors.append((pt, fn))

    # Guarantee at least `min_rods` if face is compact (tighter spacing fallback)
    if len(anchors) < min_rods and candidate_faces:
        face = candidate_faces[0]
        fc = face.calc_center_median()
        fn = face.normal.normalized()
        for v in face.verts:
            if len(anchors) >= min_rods:
                break
            pt = fc.lerp(v.co, 0.30)
            if all((pt - a_pt).length >= 0.028 for a_pt, _ in anchors):
                anchors.append((pt, fn))

    rods_added = 0
    for exit_pt, fn in anchors:
        radius = rng.uniform(0.011, 0.015)
        protrude_len = rng.uniform(0.16, 0.42)

        # Build orthonormal tangent frame on the cut face
        ref = Vector((0.0, 0.0, 1.0)) if abs(fn.z) < 0.88 else Vector((1.0, 0.0, 0.0))
        t1 = fn.cross(ref).normalized()
        t2 = fn.cross(t1).normalized()

        # Initial exit direction (mostly along cut face normal with realistic skew)
        skew_ang = rng.uniform(0.0, 2.0 * math.pi)
        skew_mag = rng.uniform(0.05, 0.22)
        dir0 = (fn + (t1 * math.cos(skew_ang) + t2 * math.sin(skew_ang)) * skew_mag).normalized()

        # Dramatic plastic shear bend mid-rod (18°..46°) as if torn violently in collapse!
        bend_az = rng.uniform(0.0, 2.0 * math.pi)
        bend_dir = (t1 * math.cos(bend_az) + t2 * math.sin(bend_az)).normalized()
        bend_ang = math.radians(rng.uniform(18.0, 46.0))
        dir1 = (dir0 * math.cos(bend_ang) + bend_dir * math.sin(bend_ang)).normalized()

        # Second slight jagged tip kink
        tip_ang = math.radians(rng.uniform(8.0, 24.0))
        bend_dir2 = (t1 * math.cos(bend_az + 1.1) + t2 * math.sin(bend_az + 1.1)).normalized()
        dir2 = (dir1 * math.cos(tip_ang) + bend_dir2 * math.sin(tip_ang)).normalized()

        seg1 = protrude_len * rng.uniform(0.32, 0.46)
        seg2 = protrude_len * rng.uniform(0.30, 0.42)
        seg3 = max(0.04, protrude_len - seg1 - seg2)

        p0 = exit_pt - dir0 * 0.045  # Embedded 4.5cm deep into concrete body
        p1 = exit_pt + dir0 * seg1
        p2 = p1 + dir1 * seg2
        p3 = p2 + dir2 * seg3

        rod_bm = make_bent_rebar_tube([p0, p1, p2, p3], radius=radius, sides=8, mat_idx=2)
        merge_bmesh_with_material(chunk_bm, rod_bm, mat_idx=2)
        rods_added += 1

    bmesh.ops.recalc_face_normals(chunk_bm, faces=chunk_bm.faces)
    return rods_added


# ==============================================================================
# Allocation & Pairwise SAT Non-Overlap Verification
# ==============================================================================

def _allocate_chunks_to_parts(
    parts: Sequence[bmesh.types.BMesh], target_chunks: int, rng: random.Random
) -> List[int]:
    k = len(parts)
    if k == 1:
        return [max(1, target_chunks)]

    vols = [max(1e-5, abs(p.calc_volume(signed=True))) * rng.uniform(0.74, 1.26) for p in parts]
    total_vol = sum(vols)

    if target_chunks <= k:
        return [1] * k

    remaining = target_chunks - k
    exact = [(remaining * v / total_vol) for v in vols]
    alloc = [1 + int(math.floor(e)) for e in exact]
    leftover = target_chunks - sum(alloc)
    remainders = sorted(range(k), key=lambda i: exact[i] - math.floor(exact[i]), reverse=True)
    for idx in remainders[:leftover]:
        alloc[idx] += 1
    return alloc


def verify_chunks_non_overlapping(
    chunks: Sequence[bmesh.types.BMesh], min_gap: float = 0.001, label: str = ""
) -> Tuple[bool, float]:
    n = len(chunks)
    if n < 2:
        return True, min_gap

    verts_list = [[v.co.copy() for v in c.verts] for c in chunks]
    planes_list = [
        [(f.verts[0].co.copy(), f.normal.copy()) for f in c.faces if f.normal.length_squared > 1e-10]
        for c in chunks
    ]
    centroids = [sum(vs, Vector((0.0, 0.0, 0.0))) / max(1, len(vs)) for vs in verts_list]

    min_measured = float("inf")
    for i in range(n):
        for j in range(i + 1, n):
            best_sep = float("-inf")
            for p0, normal in planes_list[i]:
                sep = min((v - p0).dot(normal) for v in verts_list[j])
                if sep > best_sep:
                    best_sep = sep
            for p0, normal in planes_list[j]:
                sep = min((v - p0).dot(normal) for v in verts_list[i])
                if sep > best_sep:
                    best_sep = sep
            axis = centroids[j] - centroids[i]
            if axis.length_squared > 1e-10:
                an = axis.normalized()
                sep = min(v.dot(an) for v in verts_list[j]) - max(v.dot(an) for v in verts_list[i])
                if sep > best_sep:
                    best_sep = sep
            if best_sep < min_measured:
                min_measured = best_sep
            if best_sep < min_gap:
                print(
                    f"[FractureForge] WARN: {label} chunks {i} & {j} clearance={best_sep:.5f}m < {min_gap:.5f}m"
                )
                return False, best_sep
    return True, min_measured


def generate_triangular_fracture_chunks(
    piece_id: str,
    size: Sequence[float],
    bevel: float,
    target_chunks: int,
    grain_stretch_godot: Sequence[float],
    shrink_margin: float,
    seed_value: int,
    variant_idx: int,
) -> List[bmesh.types.BMesh]:
    """
    Generate watertight, convex, non-overlapping sharp triangular / diagonal-wedge chunks.
    Swizzles Godot GrainStretch [gx, gy, gz] -> Blender (gx, gz, gy).
    """
    rng = random.Random(seed_value)
    grain_blender = Vector((
        float(grain_stretch_godot[0]),
        float(grain_stretch_godot[2]),  # Godot Z -> Blender Y
        float(grain_stretch_godot[1]),  # Godot Y (up) -> Blender Z (up)
    ))
    variant_sign = 1.0 if (variant_idx % 2 == 1) else -1.0

    if piece_id == "glass_pane":
        base_bm = build_glass_pane_bmesh(size[0], size[1], size[2])
        shards = _generate_glass_dagger_shards(base_bm, target_chunks, shrink_margin, rng)
        base_bm.free()
        return shards

    sub_parts = build_convex_fracture_parts(piece_id, size, bevel, shrink_margin)
    allocs = _allocate_chunks_to_parts(sub_parts, target_chunks, rng)

    chunks: List[bmesh.types.BMesh] = []
    for part_bm, part_count in zip(sub_parts, allocs):
        part_chunks = _bsp_fracture_convex_part(
            part_bm=part_bm,
            target_count=part_count,
            grain_blender=grain_blender,
            shrink_margin=shrink_margin,
            rng=rng,
            piece_id=piece_id,
            variant_sign=variant_sign,
        )
        chunks.extend(part_chunks)

    return chunks


# ==============================================================================
# GLB Binary Inspection Utility
# ==============================================================================

def inspect_glb_summary(filepath: Path) -> Tuple[int, List[str], List[str], List[float], List[float]]:
    data = filepath.read_bytes()
    if len(data) < 20 or data[:4] != b"glTF":
        raise ValueError(f"{filepath} is not a valid GLB file")
    chunk_len, chunk_type = struct.unpack_from("<II", data, 12)
    if chunk_type != 0x4E4F534A:
        raise ValueError(f"{filepath} missing JSON chunk")
    gltf = json.loads(data[20 : 20 + chunk_len].decode("utf-8"))
    nodes = gltf.get("nodes", [])
    meshes = gltf.get("meshes", [])
    accessors = gltf.get("accessors", [])
    materials = [m.get("name", "<unnamed>") for m in gltf.get("materials", [])]

    node_names = [n.get("name", "<unnamed>") for n in nodes]
    gmin = [float("inf")] * 3
    gmax = [float("-inf")] * 3

    for node in nodes:
        if "mesh" not in node:
            continue
        t = node.get("translation", [0.0, 0.0, 0.0])
        mesh = meshes[node["mesh"]]
        for prim in mesh.get("primitives", []):
            pos_acc_idx = prim.get("attributes", {}).get("POSITION")
            if pos_acc_idx is None:
                continue
            acc = accessors[pos_acc_idx]
            if "min" in acc and "max" in acc:
                for axis in range(3):
                    gmin[axis] = min(gmin[axis], acc["min"][axis] + t[axis])
                    gmax[axis] = max(gmax[axis], acc["max"][axis] + t[axis])

    return len(data), node_names, materials, gmin, gmax


# ==============================================================================
# Build Pipeline
# ==============================================================================

def build_intact_piece_glb(piece: dict, out_dir: Path, bevel_override: Optional[float] = None) -> dict:
    clear_scene()
    pid = piece["id"]
    size = resolve_piece_size(pid, piece.get("size_meters", [2.0, 2.0, 0.36]))
    bevel = float(bevel_override if bevel_override is not None else piece.get("bevel_width", 0.018))
    mats = get_canonical_materials()

    builders = {
        "wall": build_wall_intact,
        "window_wall": build_window_wall_frame_intact,
        "pillar": build_pillar_intact,
        "floor_slab": build_floor_slab_intact,
        "beam": build_beam_intact,
        "sloped_roof": build_sloped_roof_intact,
        "stairs": build_stairs_intact,
        "support_brace": build_support_brace_intact,
    }
    builder = builders.get(pid, build_wall_intact)
    bm = builder(size, bevel)

    ok, status = check_bmesh_watertight(bm, f"intact/{pid}")
    if not ok:
        raise RuntimeError(f"Watertight check failed: {status}")

    apply_box_projected_uvs(bm)

    has_glass = bool(piece.get("has_glass_pane", False) or pid == "window_wall")
    main_mats = [mats[MAT_OUTER_FACADE], mats[MAT_FRAME_METAL]] if has_glass else [mats[MAT_OUTER_FACADE]]

    main_obj = finalize_bmesh_to_object(
        name=f"{pid}_mesh",
        bm=bm,
        materials=main_mats,
        smooth_angle_deg=36.0,
        use_weighted_normals=True,
        extras={"piece_id": pid, "bevel_width": bevel},
    )
    export_list = [main_obj]

    if has_glass:
        pane_w, pane_h, pane_d, sill_z = get_window_glass_dims(size)
        glass_bm = build_glass_pane_bmesh(pane_w, pane_h, pane_d)
        ok_g, status_g = check_bmesh_watertight(glass_bm, "intact/window_wall:GlassPane")
        if not ok_g:
            raise RuntimeError(f"Watertight check failed: {status_g}")
        apply_box_projected_uvs(glass_bm, world_offset=Vector((0.0, 0.0, sill_z)))
        glass_obj = finalize_bmesh_to_object(
            name="GlassPane",
            bm=glass_bm,
            materials=[mats[MAT_GLASS_PANE]],
            location=Vector((0.0, 0.0, sill_z)),
            smooth_angle_deg=35.0,
            use_weighted_normals=False,
            extras={"piece_id": "glass_pane", "is_glass_pane": True},
        )
        glass_obj.parent = main_obj
        export_list.append(glass_obj)

    out_path = out_dir / "intact" / f"{pid}.glb"
    export_objects_glb(export_list, out_path)
    nbytes, nodes, mat_names, gmin, gmax = inspect_glb_summary(out_path)
    return {
        "file": str(out_path),
        "bytes": nbytes,
        "nodes": nodes,
        "materials": mat_names,
        "bounds_godot": ([round(x, 3) for x in gmin], [round(x, 3) for x in gmax]),
        "status": status,
    }


def build_intact_prop_glb(prop: dict, out_dir: Path) -> dict:
    clear_scene()
    pid = prop["id"]
    radius = float(prop.get("radius", 0.38))
    height = float(prop.get("height", 1.05))
    albedo_hex = str(prop.get("albedo_hex", "#9EA4AA"))

    if pid == "explosive_barrel":
        bm = build_explosive_barrel_intact(radius, height)
        mat = make_pbr_material("Mat_ExplosiveBarrel", albedo_hex=albedo_hex, roughness=0.42, metallic=0.38)
        smooth_deg = 42.0
    elif pid == "fuel_tank":
        bm = build_fuel_tank_intact(radius, height)
        mat = make_pbr_material("Mat_FuelTank", albedo_hex=albedo_hex, roughness=0.38, metallic=0.32)
        smooth_deg = 44.0
    elif pid == "drop_weight":
        bm = build_drop_weight_intact(radius, height)
        mat = make_pbr_material("Mat_DropWeight", albedo_hex=albedo_hex, roughness=0.48, metallic=0.78)
        smooth_deg = 36.0
    else:
        bm = build_explosive_barrel_intact(radius, height)
        mat = make_pbr_material(f"Mat_{pid}", albedo_hex=albedo_hex, roughness=0.5, metallic=0.3)
        smooth_deg = 40.0

    ok, status = check_bmesh_watertight(bm, f"intact/{pid}")
    if not ok:
        raise RuntimeError(f"Watertight check failed: {status}")

    apply_box_projected_uvs(bm)
    obj = finalize_bmesh_to_object(
        name=f"{pid}_mesh",
        bm=bm,
        materials=[mat],
        smooth_angle_deg=smooth_deg,
        use_weighted_normals=True,
        extras={"prop_id": pid, "radius": radius, "height": height},
    )

    out_path = out_dir / "intact" / f"{pid}.glb"
    export_objects_glb([obj], out_path)
    nbytes, nodes, mat_names, gmin, gmax = inspect_glb_summary(out_path)
    return {
        "file": str(out_path),
        "bytes": nbytes,
        "nodes": nodes,
        "materials": mat_names,
        "bounds_godot": ([round(x, 3) for x in gmin], [round(x, 3) for x in gmax]),
        "status": status,
    }


def build_fractured_variant_glb(
    piece_id: str,
    size: Sequence[float],
    bevel: float,
    chunk_count: int,
    grain_stretch_godot: Sequence[float],
    variant_suffix: str,
    variant_idx: int,
    seed_value: int,
    shrink_margin: float,
    out_dir: Path,
    is_glass: bool = False,
) -> dict:
    clear_scene()
    mats = get_canonical_materials()
    chunks = generate_triangular_fracture_chunks(
        piece_id=piece_id,
        size=size,
        bevel=bevel,
        target_chunks=chunk_count,
        grain_stretch_godot=grain_stretch_godot,
        shrink_margin=shrink_margin,
        seed_value=seed_value,
        variant_idx=variant_idx,
    )
    if not chunks:
        raise RuntimeError(f"Fracture produced 0 chunks for {piece_id}_{variant_suffix}")

    # Validate structural chunk bodies (watertight, strictly convex, 6mm SAT non-overlapping) BEFORE adding rebar!
    chunk_stats: List[Tuple[bmesh.types.BMesh, float, Vector]] = []
    total_vol = 0.0
    for idx, cbm in enumerate(chunks):
        ok, status = check_bmesh_watertight(cbm, f"{piece_id}_{variant_suffix}/Chunk_{idx:02d}")
        if not ok:
            raise RuntimeError(f"Fracture watertight check failed: {status}")
        if not check_bmesh_convex(cbm, tol=3e-3):
            raise RuntimeError(f"Fracture convexity check failed for {piece_id}_{variant_suffix}/Chunk_{idx:02d}")
        vol, centroid = compute_bmesh_volume_and_centroid(cbm)
        total_vol += vol
        chunk_stats.append((cbm, vol, centroid))

    sep_ok, min_gap = verify_chunks_non_overlapping(
        chunks,
        min_gap=max(0.001, shrink_margin * 0.4),
        label=f"{piece_id}_{variant_suffix}",
    )
    if not sep_ok:
        raise RuntimeError(
            f"Fracture non-overlap check failed for {piece_id}_{variant_suffix} (min_gap={min_gap:.5f}m)"
        )

    want_rebar = (not is_glass) and (piece_id in REBAR_PIECE_IDS)
    rebar_rng = random.Random(seed_value ^ 0x51A7BEEF)
    total_rebar_rods = 0

    chunk_objs: List[bpy.types.Object] = []
    for idx, (cbm, vol, centroid) in enumerate(chunk_stats):
        rods_in_chunk = 0
        if want_rebar:
            rods_in_chunk = add_protruding_rebar_to_chunk(cbm, rebar_rng, min_rods=3, max_rods=5)
            total_rebar_rods += rods_in_chunk
            ok_r, st_r = check_bmesh_watertight(cbm, f"{piece_id}_{variant_suffix}/Chunk_{idx:02d}+rebar")
            if not ok_r:
                raise RuntimeError(f"Rebar watertight check failed: {st_r}")

        # World-scale UVs BEFORE shifting to chunk's structural center-of-mass pivot!
        apply_box_projected_uvs(cbm)
        bmesh.ops.translate(cbm, verts=cbm.verts, vec=-centroid)
        mass_ratio = vol / max(1e-8, total_vol)

        if is_glass:
            chunk_mats = [mats[MAT_GLASS_PANE]]
        elif rods_in_chunk > 0:
            chunk_mats = [mats[MAT_OUTER_FACADE], mats[MAT_FRACTURE_INTERIOR], mats[MAT_REBAR]]
        else:
            chunk_mats = [mats[MAT_OUTER_FACADE], mats[MAT_FRACTURE_INTERIOR]]

        obj = finalize_bmesh_to_object(
            name=f"Chunk_{idx:02d}",
            bm=cbm,
            materials=chunk_mats,
            location=centroid,
            flat_shaded=True,
            use_weighted_normals=False,
            extras={
                "piece_id": piece_id,
                "variant": variant_suffix,
                "chunk_index": idx,
                "chunk_volume_m3": round(vol, 6),
                "chunk_mass_ratio": round(mass_ratio, 6),
                "rebar_rod_count": rods_in_chunk,
            },
        )
        chunk_objs.append(obj)

    out_path = out_dir / "fractured" / f"{piece_id}_{variant_suffix}.glb"
    export_objects_glb(chunk_objs, out_path)
    nbytes, nodes, mat_names, gmin, gmax = inspect_glb_summary(out_path)
    return {
        "file": str(out_path),
        "bytes": nbytes,
        "chunks": len(chunk_objs),
        "rebar_rods": total_rebar_rods,
        "materials": mat_names,
        "total_vol_m3": round(total_vol, 4),
        "min_gap_mm": round(min_gap * 1000.0, 2),
        "bounds_godot": ([round(x, 3) for x in gmin], [round(x, 3) for x in gmax]),
    }


def _deterministic_seed(base_seed: int, piece_id: str, variant_idx: int) -> int:
    acc = base_seed
    for ch in piece_id:
        acc = (acc * 131 + ord(ch)) & 0x7FFFFFFF
    return (acc ^ (variant_idx * 0x9E3779B1)) & 0x7FFFFFFF


# ==============================================================================
# CLI Entry Point
# ==============================================================================

def parse_cli_args() -> argparse.Namespace:
    argv = sys.argv
    script_args = argv[argv.index("--") + 1 :] if "--" in argv else []
    parser = argparse.ArgumentParser(
        description="Headless Blender Wave 4 Architectural Piece & Triangular Fracture Forge"
    )
    parser.add_argument(
        "--piece",
        type=str,
        default="all",
        help="Single piece/prop ID to rebuild (e.g. wall, window_wall, pillar, glass_pane, explosive_barrel) or 'all'",
    )
    parser.add_argument(
        "--chunks",
        type=int,
        default=None,
        help="Override fracture chunk count N for targeted architectural piece(s)",
    )
    parser.add_argument(
        "--bevel",
        type=float,
        default=None,
        help="Override architectural bevel width in meters for targeted piece(s)",
    )
    parser.add_argument(
        "--shrink",
        type=float,
        default=0.006,
        help="Inter-chunk shrinkage margin in meters (default: 0.006m)",
    )
    parser.add_argument(
        "--seed",
        type=int,
        default=20261226,
        help="Base deterministic RNG seed for fracture variants",
    )
    parser.add_argument(
        "--catalog",
        type=str,
        default=None,
        help="Optional path to data/pieces/catalog.json",
    )
    parser.add_argument(
        "--props",
        type=str,
        default=None,
        help="Optional path to data/pieces/props.json",
    )
    parser.add_argument(
        "--out-dir",
        type=str,
        default=None,
        help="Output meshes directory (default: <repo>/assets/meshes)",
    )
    return parser.parse_args(script_args)


def main() -> int:
    args = parse_cli_args()
    repo_root = Path(__file__).resolve().parent.parent
    catalog_path = Path(args.catalog) if args.catalog else (repo_root / "data" / "pieces" / "catalog.json")
    props_path = Path(args.props) if args.props else (repo_root / "data" / "pieces" / "props.json")
    out_dir = Path(args.out_dir) if args.out_dir else (repo_root / "assets" / "meshes")

    pieces, props = load_catalogs(catalog_path, props_path)
    target = args.piece.strip().lower()

    print(
        f"[FractureForge] Wave 4 Cinema Forge | Blender {bpy.app.version_string} "
        f"| target='{target}' | shrink={args.shrink:.4f}m | out='{out_dir}'"
    )

    built_intact: List[dict] = []
    built_fractured: List[dict] = []

    # 1. Architectural pieces (intact + frac_a + frac_b)
    for pid, spec in pieces.items():
        if target != "all" and target != pid.lower():
            continue

        intact_info = build_intact_piece_glb(spec, out_dir, bevel_override=args.bevel)
        built_intact.append(intact_info)
        print(
            f"  [INTACT] {pid:16s} -> {Path(intact_info['file']).name:22s} "
            f"({intact_info['bytes']:6d} B) mats={intact_info['materials']} "
            f"bounds={intact_info['bounds_godot']} {intact_info['status']}"
        )

        size = resolve_piece_size(pid, spec.get("size_meters", [2.0, 2.0, 0.36]))
        bevel = float(args.bevel if args.bevel is not None else spec.get("bevel_width", 0.018))
        n_chunks = int(args.chunks if args.chunks is not None else spec.get("fracture_chunk_count", 8))
        grain = [float(x) for x in spec.get("grain_stretch", [1.0, 1.0, 1.0])]

        for v_idx, v_suffix in enumerate(("frac_a", "frac_b")):
            seed_val = _deterministic_seed(args.seed, pid, v_idx + 1)
            f_info = build_fractured_variant_glb(
                piece_id=pid,
                size=size,
                bevel=bevel,
                chunk_count=n_chunks,
                grain_stretch_godot=grain,
                variant_suffix=v_suffix,
                variant_idx=v_idx + 1,
                seed_value=seed_val,
                shrink_margin=args.shrink,
                out_dir=out_dir,
                is_glass=False,
            )
            built_fractured.append(f_info)
            print(
                f"  [FRAC]   {pid:16s} -> {Path(f_info['file']).name:28s} "
                f"({f_info['bytes']:6d} B) chunks={f_info['chunks']:2d} rebar={f_info['rebar_rods']:2d} "
                f"mats={f_info['materials']} vol={f_info['total_vol_m3']:.3f}m3 gap={f_info['min_gap_mm']:.2f}mm"
            )

    # 2. Shattered Window Glass Pane (`glass_pane_frac_a.glb`: 16 razor-sharp triangular glass daggers!)
    if target in ("all", "window_wall", "glass_pane"):
        ww_spec = pieces.get("window_wall", DEFAULT_PIECES[1])
        ww_size = resolve_piece_size("window_wall", ww_spec.get("size_meters", [2.0, 2.0, 0.36]))
        pane_w, pane_h, pane_d, _sill_z = get_window_glass_dims(ww_size)
        glass_chunks = int(args.chunks) if (target == "glass_pane" and args.chunks is not None) else GLASS_CHUNK_COUNT
        g_info = build_fractured_variant_glb(
            piece_id="glass_pane",
            size=[pane_w, pane_h, pane_d],
            bevel=0.002,
            chunk_count=glass_chunks,
            grain_stretch_godot=[1.0, 1.0, 1.0],
            variant_suffix="frac_a",
            variant_idx=1,
            seed_value=_deterministic_seed(args.seed, "glass_pane", 1),
            shrink_margin=args.shrink,
            out_dir=out_dir,
            is_glass=True,
        )
        built_fractured.append(g_info)
        print(
            f"  [FRAC]   {'glass_pane':16s} -> {Path(g_info['file']).name:28s} "
            f"({g_info['bytes']:6d} B) chunks={g_info['chunks']:2d} mats={g_info['materials']} "
            f"vol={g_info['total_vol_m3']:.4f}m3 gap={g_info['min_gap_mm']:.2f}mm"
        )

    # 3. Interactive Props (intact only)
    for pid, pspec in props.items():
        if target != "all" and target != pid.lower():
            continue
        p_info = build_intact_prop_glb(pspec, out_dir)
        built_intact.append(p_info)
        print(
            f"  [PROP]   {pid:16s} -> {Path(p_info['file']).name:22s} "
            f"({p_info['bytes']:6d} B) bounds={p_info['bounds_godot']} {p_info['status']}"
        )

    if not built_intact and not built_fractured:
        print(f"[FractureForge] ERROR: Unknown --piece '{args.piece}'", file=sys.stderr)
        return 1

    print(
        f"[FractureForge] SUCCESS: Generated {len(built_intact)} intact GLBs and "
        f"{len(built_fractured)} triangular/rebar fractured GLBs (100% watertight & convex-verified)."
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
