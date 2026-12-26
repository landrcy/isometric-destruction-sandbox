#!/usr/bin/env python3
"""
Custom Engine #1: Scripted Blender Python Fracture & Piece Forge
================================================================
Headless Blender 4.0+ generator for the Isometric Destruction Sandbox.

Generates:
  1. Crisp, architectural, low-poly beveled intact meshes in `assets/meshes/intact/*.glb`
     (real-world Godot scale 1 unit = 1m, bottom-center origin (0, 0, 0), clean box-projected
     UVs, face-weighted architectural normals, 100% watertight manifold geometry).
  2. Watertight, convex, non-overlapping 3D Voronoi / half-space-bisect fractured variants
     (`*_frac_a.glb`, `*_frac_b.glb`, plus `glass_pane_frac_a.glb`) in `assets/meshes/fractured/`,
     honoring `GrainStretch` and applying a 0.006m inter-chunk shrinkage margin so Godot Jolt
     convex shapes never interpenetrate or explode on spawn.

Usage:
  blender --background --python tools/blender_fracture_forge.py
  blender --background --python tools/blender_fracture_forge.py -- --piece wall --chunks 12 --bevel 0.02
"""

from __future__ import annotations

import argparse
import json
import math
import os
import random
import struct
import sys
from pathlib import Path
from typing import Dict, List, Optional, Sequence, Tuple

import bpy
import bmesh
from mathutils import Matrix, Vector


# ==============================================================================
# Fallback Catalog (exact mirror of src/Data/SandboxDataCatalog.cs defaults)
# ==============================================================================

DEFAULT_PIECES: List[dict] = [
    {
        "id": "wall",
        "display_name": "Wall",
        "size_meters": [2.0, 2.0, 0.35],
        "has_glass_pane": False,
        "bevel_width": 0.022,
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
        "size_meters": [2.0, 2.0, 0.35],
        "has_glass_pane": True,
        "bevel_width": 0.022,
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
        "size_meters": [0.55, 2.0, 0.55],
        "has_glass_pane": False,
        "bevel_width": 0.020,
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
        "size_meters": [2.0, 0.32, 2.0],
        "has_glass_pane": False,
        "bevel_width": 0.020,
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
        "size_meters": [2.0, 0.42, 0.42],
        "has_glass_pane": False,
        "bevel_width": 0.018,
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
        "size_meters": [2.0, 2.0, 2.0],
        "has_glass_pane": False,
        "bevel_width": 0.022,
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
        "bevel_width": 0.016,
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
        "bevel_width": 0.018,
        "fracture_chunk_count": 6,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/support_brace.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/support_brace_frac_a.glb",
            "res://assets/meshes/fractured/support_brace_frac_b.glb",
        ],
    },
]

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
WINDOW_JAMB_FRAC = 0.21     # Left/right jamb each 21% of W (0.42m on 2m wall -> 1.16m clear opening)
WINDOW_SILL_FRAC = 0.34     # Bottom sill 34% of H (0.68m on 2m wall)
WINDOW_LINTEL_FRAC = 0.19   # Top lintel 19% of H (0.38m on 2m wall -> 0.94m clear opening)
GLASS_THICKNESS = 0.036
GLASS_INSET = 0.010
GLASS_CHUNK_COUNT = 10


# ==============================================================================
# JSON Loading & Key Normalization
# ==============================================================================

def _to_snake_key(key: str) -> str:
    """Normalize PascalCase / camelCase / snake_case keys to snake_case."""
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


def apply_box_projected_uvs(bm: bmesh.types.BMesh, world_offset: Vector = Vector((0.0, 0.0, 0.0)), uv_scale: float = 1.0) -> None:
    """
    Deterministic world-scale box-projected UVs (1m = 1.0 UV unit).
    Matches triplanar PBR shaders seamlessly across intact exteriors and interior Voronoi cuts.
    """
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
    material: bpy.types.Material,
    location: Vector = Vector((0.0, 0.0, 0.0)),
    smooth_angle_deg: float = 38.0,
    use_weighted_normals: bool = True,
    flat_shaded: bool = False,
    extras: Optional[dict] = None,
) -> bpy.types.Object:
    """Convert a validated BMesh to a Blender Mesh Object with clean normals & UVs."""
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

    mesh.materials.append(material)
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
# Watertightness, Volume & Convexity Validators
# ==============================================================================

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


def check_bmesh_convex(bm: bmesh.types.BMesh, tol: float = 2e-3) -> bool:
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


def compute_bmesh_volume_and_centroid(bm: bmesh.types.BMesh) -> Tuple[float, Vector]:
    """Exact signed tetrahedron volume and volume-weighted centroid of a closed BMesh."""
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
) -> None:
    if bevel_width <= 1e-5:
        return
    bm.edges.ensure_lookup_table()
    bm.faces.ensure_lookup_table()
    angle_rad = math.radians(angle_threshold_deg)
    sharp_edges = [
        e for e in bm.edges
        if len(e.link_faces) == 2 and e.calc_face_angle(0.0) >= angle_rad
    ]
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
    x0: float, x1: float, y0: float, y1: float, z0: float, z1: float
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

    bm.faces.new((v000, v010, v110, v100))  # bottom (-Z)
    bm.faces.new((v001, v101, v111, v011))  # top (+Z)
    bm.faces.new((v000, v100, v101, v001))  # front (-Y)
    bm.faces.new((v010, v011, v111, v110))  # back (+Y)
    bm.faces.new((v000, v001, v011, v010))  # left (-X)
    bm.faces.new((v100, v110, v111, v101))  # right (+X)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def make_extruded_polygon_x(
    poly_yz: Sequence[Tuple[float, float]], x0: float, x1: float
) -> bmesh.types.BMesh:
    """Extrude a closed 2D (by, bz) polygon along X from x0 to x1."""
    bm = bmesh.new()
    n = len(poly_yz)
    back_verts = [bm.verts.new((x0, y, z)) for (y, z) in poly_yz]
    front_verts = [bm.verts.new((x1, y, z)) for (y, z) in poly_yz]

    bm.faces.new(list(reversed(back_verts)))
    bm.faces.new(front_verts)
    for i in range(n):
        j = (i + 1) % n
        bm.faces.new((back_verts[i], back_verts[j], front_verts[j], front_verts[i]))
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def make_extruded_polygon_y(
    poly_xz: Sequence[Tuple[float, float]], y0: float, y1: float
) -> bmesh.types.BMesh:
    """Extrude a closed 2D (bx, bz) polygon along Blender Y from y0 to y1."""
    bm = bmesh.new()
    n = len(poly_xz)
    front_verts = [bm.verts.new((x, y0, z)) for (x, z) in poly_xz]
    back_verts = [bm.verts.new((x, y1, z)) for (x, z) in poly_xz]

    bm.faces.new(front_verts)
    bm.faces.new(list(reversed(back_verts)))
    for i in range(n):
        j = (i + 1) % n
        bm.faces.new((front_verts[i], front_verts[j], back_verts[j], back_verts[i]))
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def make_chamfered_square_ring(
    bm: bmesh.types.BMesh, z: float, half_w: float, half_d: float, corner_chamfer: float
) -> List[bmesh.types.BMVert]:
    """Create an 8-vertex CCW chamfered rectangle ring at height z."""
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


def loft_rings_bmesh(rings: Sequence[Sequence[bmesh.types.BMVert]], bm: bmesh.types.BMesh) -> None:
    """Connect stacked equal-length rings into a closed watertight solid."""
    n = len(rings[0])
    bm.faces.new(list(reversed(rings[0])))
    bm.faces.new(list(rings[-1]))
    for r_idx in range(len(rings) - 1):
        r0 = rings[r_idx]
        r1 = rings[r_idx + 1]
        for i in range(n):
            j = (i + 1) % n
            bm.faces.new((r0[i], r0[j], r1[j], r1[i]))
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)


def make_lathed_bmesh(
    profile_rz: Sequence[Tuple[float, float]],
    segments: int = 24,
    cap_bottom: bool = True,
    cap_top: bool = True,
) -> bmesh.types.BMesh:
    """Revolve a (radius, z) profile around the Z axis into a 100% watertight solid."""
    bm = bmesh.new()
    rings: List[List[bmesh.types.BMVert]] = []
    for r, z in profile_rz:
        ring = []
        for s in range(segments):
            ang = (2.0 * math.pi * s) / segments
            ring.append(bm.verts.new((r * math.cos(ang), r * math.sin(ang), z)))
        rings.append(ring)

    if cap_bottom and profile_rz[0][0] > 1e-5:
        bm.faces.new(list(reversed(rings[0])))
    if cap_top and profile_rz[-1][0] > 1e-5:
        bm.faces.new(rings[-1])

    for i in range(len(rings) - 1):
        r0, r1 = rings[i], rings[i + 1]
        for s in range(segments):
            sn = (s + 1) % segments
            bm.faces.new((r0[s], r0[sn], r1[sn], r1[s]))

    bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=1e-6)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def add_torus_loop_to_bmesh(
    bm: bmesh.types.BMesh,
    center: Vector,
    major_rx: float,
    major_rz: float,
    minor_r: float,
    major_segs: int = 18,
    minor_segs: int = 8,
) -> None:
    """Add a closed manifold forged lifting-ring torus in the XZ plane to an existing BMesh."""
    rings: List[List[bmesh.types.BMVert]] = []
    for i in range(major_segs):
        theta = (2.0 * math.pi * i) / major_segs
        cx = major_rx * math.cos(theta)
        cz = major_rz * math.sin(theta)
        # Tangent in XZ plane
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
            bm.faces.new((rings[i][j], rings[inext][j], rings[inext][jnext], rings[i][jnext]))
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)


# ==============================================================================
# Intact Architectural Piece Builders
# ==============================================================================

def build_wall_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    w, h, d = size
    bm = make_box_bmesh(-w * 0.5, w * 0.5, -d * 0.5, d * 0.5, 0.0, h)
    apply_architectural_bevel(bm, bevel, segments=2)
    return bm


def build_window_wall_frame_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    Pure quad-ring manifold window wall frame with open architectural recess.
    Zero boolean artifacts; exact outer bounds W x H x D.
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    jamb = w * WINDOW_JAMB_FRAC
    sill = h * WINDOW_SILL_FRAC
    lintel_y = h * (1.0 - WINDOW_LINTEL_FRAC)

    xs = [-hw, -hw + jamb, hw - jamb, hw]
    zs = [0.0, sill, lintel_y, h]

    bm = bmesh.new()
    # Grid of vertices on front (y = -hd) and back (y = +hd)
    front = [[bm.verts.new((xs[ix], -hd, zs[iz])) for ix in range(4)] for iz in range(4)]
    back = [[bm.verts.new((xs[ix], hd, zs[iz])) for ix in range(4)] for iz in range(4)]

    # 8 quads on front & back (skip center cell ix=1, iz=1)
    for iz in range(3):
        for ix in range(3):
            if ix == 1 and iz == 1:
                continue
            bm.faces.new((front[iz][ix], front[iz][ix + 1], front[iz + 1][ix + 1], front[iz + 1][ix]))
            bm.faces.new((back[iz][ix + 1], back[iz][ix], back[iz + 1][ix], back[iz + 1][ix + 1]))

    # Outer perimeter ring (12 quads)
    for ix in range(3):
        # bottom (iz=0)
        bm.faces.new((back[0][ix], back[0][ix + 1], front[0][ix + 1], front[0][ix]))
        # top (iz=3)
        bm.faces.new((front[3][ix], front[3][ix + 1], back[3][ix + 1], back[3][ix]))
    for iz in range(3):
        # left (ix=0)
        bm.faces.new((back[iz][0], front[iz][0], front[iz + 1][0], back[iz + 1][0]))
        # right (ix=3)
        bm.faces.new((front[iz][3], back[iz][3], back[iz + 1][3], front[iz + 1][3]))

    # Inner window opening reveals (4 quads)
    # sill face (iz=1, ix=1->2, normal +Z)
    bm.faces.new((front[1][1], front[1][2], back[1][2], back[1][1]))
    # lintel soffit (iz=2, ix=1->2, normal -Z)
    bm.faces.new((back[2][1], back[2][2], front[2][2], front[2][1]))
    # left jamb reveal (ix=1, iz=1->2, normal +X)
    bm.faces.new((front[1][1], back[1][1], back[2][1], front[2][1]))
    # right jamb reveal (ix=2, iz=1->2, normal -X)
    bm.faces.new((back[1][2], front[1][2], front[2][2], back[2][2]))

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    apply_architectural_bevel(bm, bevel, segments=2)
    return bm


def get_window_glass_dims(size: Sequence[float]) -> Tuple[float, float, float, float]:
    """Returns (pane_w, pane_h, pane_d, sill_z_start) for GlassPane child & fracture."""
    w, h, _d = size
    open_w = w * (1.0 - 2.0 * WINDOW_JAMB_FRAC)
    open_h = h * (1.0 - WINDOW_SILL_FRAC - WINDOW_LINTEL_FRAC)
    pane_w = max(0.10, open_w - 2.0 * GLASS_INSET)
    pane_h = max(0.10, open_h - 2.0 * GLASS_INSET)
    sill_z = h * WINDOW_SILL_FRAC + GLASS_INSET
    return pane_w, pane_h, GLASS_THICKNESS, sill_z


def build_glass_pane_bmesh(pane_w: float, pane_h: float, pane_d: float) -> bmesh.types.BMesh:
    """Bottom-center origin (0, 0, 0) architectural glass pane."""
    bm = make_box_bmesh(-pane_w * 0.5, pane_w * 0.5, -pane_d * 0.5, pane_d * 0.5, 0.0, pane_h)
    apply_architectural_bevel(bm, 0.004, segments=1)
    return bm


def build_pillar_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """Architectural column with base plinth, necking chamfer, chamfered shaft, and capital trim."""
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    shaft_scale = 0.78
    plinth_h = min(0.16, h * 0.12)
    neck_h = min(0.23, h * 0.16)
    cap_flare_z = h - neck_h
    cap_top_z = h - plinth_h

    bm = bmesh.new()
    spec_rings = [
        (0.0, hw, hd, 0.025),
        (plinth_h, hw, hd, 0.025),
        (neck_h, hw * shaft_scale, hd * shaft_scale, 0.042),
        (cap_flare_z, hw * shaft_scale, hd * shaft_scale, 0.042),
        (cap_top_z, hw, hd, 0.025),
        (h, hw, hd, 0.025),
    ]
    rings = [make_chamfered_square_ring(bm, z, rx, ry, ch) for (z, rx, ry, ch) in spec_rings]
    loft_rings_bmesh(rings, bm)
    apply_architectural_bevel(bm, min(bevel, 0.015), segments=2, angle_threshold_deg=28.0)
    return bm


def build_floor_slab_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    w, h, d = size
    bm = make_box_bmesh(-w * 0.5, w * 0.5, -d * 0.5, d * 0.5, 0.0, h)
    apply_architectural_bevel(bm, bevel, segments=2)
    return bm


def build_beam_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """Structural architectural I-beam profile extruded lengthwise along X."""
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    flange_h = h * 0.20
    fillet_h = h * 0.055
    web_hd = hd * 0.32

    # 12-vertex closed I-beam cross-section in Blender (by, bz)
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
    bm = make_extruded_polygon_x(poly_yz, -hw, hw)
    apply_architectural_bevel(bm, min(bevel, 0.012), segments=2, angle_threshold_deg=30.0)
    return bm


def build_sloped_roof_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    Architectural sloped roof wedge with crisp eaves fascia lip.
    High ridge at Godot -Z (Blender +Y = +D/2), low eaves at Godot +Z (Blender -Y = -D/2).
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    fascia_h = min(0.14, h * 0.12)
    poly_yz = [
        (-hd, 0.0),
        (hd, 0.0),
        (hd, h),
        (-hd, fascia_h),
    ]
    bm = make_extruded_polygon_x(poly_yz, -hw, hw)
    apply_architectural_bevel(bm, bevel, segments=2)
    return bm


def build_stairs_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    6-step architectural staircase ascending from Godot +Z (Blender -Y) up to Godot -Z (Blender +Y).
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    steps = 6
    step_run = d / steps
    step_rise = h / steps

    poly_yz: List[Tuple[float, float]] = [(-hd, 0.0), (hd, 0.0), (hd, h)]
    # Walk steps back down from top-back (+hd, h) to front-bottom (-hd, 0)
    for i in range(steps - 1, -1, -1):
        y_front = -hd + i * step_run
        z_top = (i + 1) * step_rise
        z_bot = i * step_rise
        poly_yz.append((y_front, z_top))
        if i > 0:
            poly_yz.append((y_front, z_bot))
    # Final riser goes cleanly back to (-hd, 0.0)
    bm = make_extruded_polygon_x(poly_yz, -hw, hw)
    apply_architectural_bevel(bm, min(bevel, 0.014), segments=2)
    return bm


def build_support_brace_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    Architectural diagonal truss arch portal frame (`2x2x0.36m`).
    Single closed 10-vertex polygon extruded along Blender Y; solid connections on
    bottom legs, side posts, and top chord with dramatic 45-degree diagonal truss haunches.
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    leg_w = w * 0.16          # 0.32m wide legs
    chord_h = h * 0.16        # 0.32m deep top chord
    haunch_z0 = h * 0.42      # 0.84m up the leg where diagonal truss springs
    crown_hw = w * 0.11       # 0.44m flat crown span under center top chord

    poly_xz = [
        (-hw, 0.0),
        (-hw + leg_w, 0.0),
        (-hw + leg_w, haunch_z0),
        (-crown_hw, h - chord_h),
        (crown_hw, h - chord_h),
        (hw - leg_w, haunch_z0),
        (hw - leg_w, 0.0),
        (hw, 0.0),
        (hw, h),
        (-hw, h),
    ]
    bm = make_extruded_polygon_y(poly_xz, -hd, hd)
    apply_architectural_bevel(bm, min(bevel, 0.015), segments=2)
    return bm


# ==============================================================================
# Interactive Prop Builders
# ==============================================================================

def build_explosive_barrel_intact(radius: float, height: float) -> bmesh.types.BMesh:
    """Beveled ribbed steel 55-gallon drum with rolling hoops, rolled chimes & recessed top lid."""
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
    bm = make_lathed_bmesh(profile, segments=24, cap_bottom=True, cap_top=True)

    # Add manifold raised steel bung cap tucked flush within top chime height `h`
    bung = make_lathed_bmesh(
        [
            (r * 0.14, h * 0.960),
            (r * 0.14, h * 0.992),
            (r * 0.11, h * 1.000),
        ],
        segments=12,
        cap_bottom=True,
        cap_top=True,
    )
    bmesh.ops.translate(bung, verts=bung.verts, vec=Vector((r * 0.42, 0.0, 0.0)))
    tmp_mesh = bpy.data.meshes.new("_tmp_bung")
    bung.to_mesh(tmp_mesh)
    bung.free()
    bm.from_mesh(tmp_mesh)
    bpy.data.meshes.remove(tmp_mesh)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_fuel_tank_intact(radius: float, height: float) -> bmesh.types.BMesh:
    """
    Industrial pressurized vertical LPG/fuel cylinder with flared base skirt,
    ellipsoidal pressure domes, weld seam bands, protective valve collar & top valve wheel.
    """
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
    # Lower ellipsoidal pressure dome
    dome_steps = 5
    for i in range(1, dome_steps + 1):
        t = i / dome_steps
        ang = t * (math.pi * 0.5)
        rr = r_shell * (0.74 + 0.26 * math.sin(ang))
        zz = z_bot_dome0 + (z_cyl0 - z_bot_dome0) * (1.0 - math.cos(ang))
        profile.append((rr, zz))

    # Main pressurized shell with crisp equatorial weld band (outer radius <= r)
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

    # Upper ellipsoidal pressure dome
    for i in range(1, dome_steps + 1):
        t = i / dome_steps
        ang = t * (math.pi * 0.5)
        rr = r_shell * (0.24 + 0.76 * math.cos(ang))
        zz = z_cyl1 + (z_top_dome1 - z_cyl1) * math.sin(ang)
        profile.append((rr, zz))

    # Top brass/steel valve boss & stem
    profile.extend([
        (r_shell * 0.24, z_top_dome1 + h * 0.03),
        (r_shell * 0.14, z_top_dome1 + h * 0.04),
        (r_shell * 0.14, z_valve_top),
        (r_shell * 0.26, z_valve_top + h * 0.008),
        (r_shell * 0.26, h),
        (r_shell * 0.21, h),
    ])

    bm = make_lathed_bmesh(profile, segments=24, cap_bottom=True, cap_top=True)

    # Add manifold protective top guard collar ring around valve
    collar_z = z_top_dome1 + h * 0.022
    add_torus_loop_to_bmesh(
        bm,
        center=Vector((0.0, 0.0, collar_z)),
        major_rx=r_shell * 0.42,
        major_rz=h * 0.065,
        minor_r=r_shell * 0.048,
        major_segs=16,
        minor_segs=8,
    )
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_drop_weight_intact(radius: float, height: float) -> bmesh.types.BMesh:
    """
    Chamfered heavy cast-iron demolition drop-weight block with forged top lifting ring!
    """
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
    loft_rings_bmesh(rings, bm)
    apply_architectural_bevel(bm, 0.018, segments=1, angle_threshold_deg=26.0)

    # Forged steel lifting ring / shackle loop seated into top pad (top flush with `h`)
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
    )
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


# ==============================================================================
# Convex Sub-Part Decomposition for Non-Convex Architectural Pieces
# ==============================================================================

def build_convex_fracture_parts(
    piece_id: str, size: Sequence[float], bevel: float, shrink_margin: float
) -> List[bmesh.types.BMesh]:
    """
    Returns a list of disjoint, strictly convex, watertight BMeshes that partition the
    exact silhouette of `piece_id`, with internal seams already inset by `shrink_margin * 0.5`
    so every resulting Voronoi chunk is guaranteed 100% convex, watertight, and non-overlapping.
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    gap = shrink_margin * 0.5  # 0.003m per side -> exact 0.006m between adjacent parts
    b = min(bevel, 0.014)

    if piece_id == "wall":
        return [build_wall_intact(size, bevel)]

    if piece_id == "floor_slab":
        return [build_floor_slab_intact(size, bevel)]

    if piece_id == "sloped_roof":
        return [build_sloped_roof_intact(size, bevel)]

    if piece_id == "glass_pane":
        return [build_glass_pane_bmesh(w, h, d)]

    if piece_id == "window_wall":
        jamb = w * WINDOW_JAMB_FRAC
        sill = h * WINDOW_SILL_FRAC
        lintel_y = h * (1.0 - WINDOW_LINTEL_FRAC)
        parts = [
            # Bottom sill
            make_box_bmesh(-hw, hw, -hd, hd, 0.0, sill - gap),
            # Top lintel
            make_box_bmesh(-hw, hw, -hd, hd, lintel_y + gap, h),
            # Left jamb
            make_box_bmesh(-hw, -hw + jamb, -hd, hd, sill + gap, lintel_y - gap),
            # Right jamb
            make_box_bmesh(hw - jamb, hw, -hd, hd, sill + gap, lintel_y - gap),
        ]
        for p in parts:
            apply_architectural_bevel(p, b, segments=1)
        return parts

    if piece_id == "pillar":
        shaft_scale = 0.78
        plinth_h = min(0.16, h * 0.12)
        neck_h = min(0.23, h * 0.16)
        cap_flare_z = h - neck_h
        cap_top_z = h - plinth_h

        # Base plinth + lower taper (convex!)
        p_base = bmesh.new()
        loft_rings_bmesh(
            [
                make_chamfered_square_ring(p_base, 0.0, hw, hd, 0.025),
                make_chamfered_square_ring(p_base, plinth_h, hw, hd, 0.025),
                make_chamfered_square_ring(p_base, neck_h - gap, hw * shaft_scale, hd * shaft_scale, 0.042),
            ],
            p_base,
        )
        # Main column shaft (convex!)
        p_shaft = bmesh.new()
        loft_rings_bmesh(
            [
                make_chamfered_square_ring(p_shaft, neck_h + gap, hw * shaft_scale, hd * shaft_scale, 0.042),
                make_chamfered_square_ring(p_shaft, cap_flare_z - gap, hw * shaft_scale, hd * shaft_scale, 0.042),
            ],
            p_shaft,
        )
        # Upper capital flare + abacus cap (convex!)
        p_cap = bmesh.new()
        loft_rings_bmesh(
            [
                make_chamfered_square_ring(p_cap, cap_flare_z + gap, hw * shaft_scale, hd * shaft_scale, 0.042),
                make_chamfered_square_ring(p_cap, cap_top_z, hw, hd, 0.025),
                make_chamfered_square_ring(p_cap, h, hw, hd, 0.025),
            ],
            p_cap,
        )
        return [p_base, p_shaft, p_cap]

    if piece_id == "beam":
        flange_h = h * 0.21
        web_hd = hd * 0.34
        parts = [
            # Bottom flange
            make_box_bmesh(-hw, hw, -hd, hd, 0.0, flange_h - gap),
            # Center web
            make_box_bmesh(-hw, hw, -web_hd, web_hd, flange_h + gap, h - flange_h - gap),
            # Top flange
            make_box_bmesh(-hw, hw, -hd, hd, h - flange_h + gap, h),
        ]
        for p in parts:
            apply_architectural_bevel(p, min(b, 0.008), segments=1)
        return parts

    if piece_id == "stairs":
        steps = 6
        step_run = d / steps
        step_rise = h / steps
        parts = []
        for i in range(steps):
            y0 = -hd + i * step_run + (gap if i > 0 else 0.0)
            y1 = -hd + (i + 1) * step_run - (gap if i < steps - 1 else 0.0)
            z1 = (i + 1) * step_rise
            box = make_box_bmesh(-hw, hw, y0, y1, 0.0, z1)
            apply_architectural_bevel(box, min(b, 0.010), segments=1)
            parts.append(box)
        return parts

    if piece_id == "support_brace":
        leg_w = w * 0.16
        chord_h = h * 0.16
        haunch_z0 = h * 0.42
        crown_hw = w * 0.11

        p_top = make_box_bmesh(-hw, hw, -hd, hd, h - chord_h + gap, h)
        p_left = make_box_bmesh(-hw, -hw + leg_w - gap, -hd, hd, 0.0, h - chord_h - gap)
        p_right = make_box_bmesh(hw - leg_w + gap, hw, -hd, hd, 0.0, h - chord_h - gap)

        # Left & right triangular diagonal truss haunches (strictly convex prisms!)
        p_lh = make_extruded_polygon_y(
            [
                (-hw + leg_w + gap, haunch_z0 + gap),
                (-crown_hw - gap, h - chord_h - gap),
                (-hw + leg_w + gap, h - chord_h - gap),
            ],
            -hd,
            hd,
        )
        p_rh = make_extruded_polygon_y(
            [
                (hw - leg_w - gap, haunch_z0 + gap),
                (hw - leg_w - gap, h - chord_h - gap),
                (crown_hw + gap, h - chord_h - gap),
            ],
            -hd,
            hd,
        )
        parts = [p_top, p_left, p_right, p_lh, p_rh]
        for p in parts:
            apply_architectural_bevel(p, min(b, 0.010), segments=1)
        return parts

    # Generic fallback for any custom piece ID in catalog.json
    return [build_wall_intact(size, bevel)]


# ==============================================================================
# Real 3D Voronoi / Half-Space Bisect Fracture Generator
# ==============================================================================

def _bmesh_bounds(bm: bmesh.types.BMesh) -> Tuple[Vector, Vector]:
    xs = [v.co.x for v in bm.verts]
    ys = [v.co.y for v in bm.verts]
    zs = [v.co.z for v in bm.verts]
    return Vector((min(xs), min(ys), min(zs))), Vector((max(xs), max(ys), max(zs)))


def _point_inside_convex_bmesh(bm: bmesh.types.BMesh, pt: Vector, margin: float = 0.008) -> bool:
    for f in bm.faces:
        if (pt - f.verts[0].co).dot(f.normal) > -margin:
            return False
    return True


def _generate_voronoi_seeds(
    bm: bmesh.types.BMesh,
    count: int,
    grain_stretch_blender: Vector,
    rng: random.Random,
    is_thin_glass: bool = False,
) -> List[Vector]:
    """
    Generate `count` well-distributed interior Voronoi seeds via anisotropic farthest-point
    candidate sampling so chunks have natural organic variation without microscopic slivers.
    """
    bmin, bmax = _bmesh_bounds(bm)
    ext = bmax - bmin
    center = (bmin + bmax) * 0.5

    if count <= 1:
        _, centroid = compute_bmesh_volume_and_centroid(bm)
        return [centroid]

    # Build a rich pool of strictly interior candidate points
    pad_frac = 0.08
    candidates: List[Vector] = []
    max_attempts = max(600, count * 90)
    thin_x = ext.x < 0.40
    thin_y = ext.y < 0.40
    thin_z = ext.z < 0.40

    for _ in range(max_attempts):
        if is_thin_glass:
            # Through-thickness angular shards: keep Y near center of the glass sheet
            x = rng.uniform(bmin.x + ext.x * 0.06, bmax.x - ext.x * 0.06)
            y = center.y + rng.uniform(-ext.y * 0.04, ext.y * 0.04)
            z = rng.uniform(bmin.z + ext.z * 0.06, bmax.z - ext.z * 0.06)
        else:
            # For thin structural axes (wall depth 0.35m, floor slab 0.32m), moderate depth jitter
            # yields clean through-thickness architectural chunks with angled 3D fracture faces.
            rx = (0.32, 0.68) if thin_x else (pad_frac, 1.0 - pad_frac)
            ry = (0.32, 0.68) if thin_y else (pad_frac, 1.0 - pad_frac)
            rz = (0.32, 0.68) if thin_z else (pad_frac, 1.0 - pad_frac)
            x = bmin.x + ext.x * rng.uniform(*rx)
            y = bmin.y + ext.y * rng.uniform(*ry)
            z = bmin.z + ext.z * rng.uniform(*rz)
        pt = Vector((x, y, z))
        if _point_inside_convex_bmesh(bm, pt, margin=min(0.004, min(ext.x, ext.y, ext.z) * 0.08)):
            candidates.append(pt)
            if len(candidates) >= max(160, count * 28):
                break

    if len(candidates) < count:
        # Guaranteed fallback along dominant interior axis around centroid
        _, centroid = compute_bmesh_volume_and_centroid(bm)
        while len(candidates) < count:
            jitter = Vector((
                rng.uniform(-ext.x * 0.25, ext.x * 0.25),
                rng.uniform(-ext.y * 0.25, ext.y * 0.25),
                rng.uniform(-ext.z * 0.25, ext.z * 0.25),
            ))
            candidates.append(centroid + jitter)

    inv_s = Vector((
        1.0 / max(0.05, grain_stretch_blender.x),
        1.0 / max(0.05, grain_stretch_blender.y),
        1.0 / max(0.05, grain_stretch_blender.z),
    ))

    def aniso_dist_sq(a: Vector, b: Vector) -> float:
        d = a - b
        return (d.x * inv_s.x) ** 2 + (d.y * inv_s.y) ** 2 + (d.z * inv_s.z) ** 2

    # Farthest-point sampling with slight organic randomness (pick among top-3 farthest)
    seeds: List[Vector] = [candidates[rng.randrange(len(candidates))]]
    while len(seeds) < count:
        scored = []
        for c in candidates:
            min_d = min(aniso_dist_sq(c, s) for s in seeds)
            scored.append((min_d, c))
        scored.sort(key=lambda t: t[0], reverse=True)
        top_k = min(4, len(scored))
        chosen = scored[rng.randrange(top_k)][1]
        seeds.append(chosen)

    return seeds


def _cap_open_cut_loop(bm: bmesh.types.BMesh) -> None:
    """Cap open boundary edges created by bmesh.ops.bisect_plane."""
    bm.edges.ensure_lookup_table()
    boundary = [e for e in bm.edges if e.is_boundary]
    if not boundary:
        return
    bmesh.ops.holes_fill(bm, edges=boundary, sides=0)
    bm.edges.ensure_lookup_table()
    remaining = [e for e in bm.edges if e.is_boundary]
    if remaining:
        bmesh.ops.triangle_fill(bm, edges=remaining, use_beauty=True)
    bm.edges.ensure_lookup_table()
    remaining2 = [e for e in bm.edges if e.is_boundary]
    if remaining2:
        bmesh.ops.contextual_create(bm, geom=remaining2)


def _bisect_voronoi_cell(
    base_bm: bmesh.types.BMesh,
    seed_idx: int,
    seeds: Sequence[Vector],
    grain_stretch_blender: Vector,
    shrink_margin: float,
) -> Optional[bmesh.types.BMesh]:
    """
    Clip a convex base BMesh against all anisotropic Voronoi half-space bisector planes
    for `seeds[seed_idx]`, pulling each plane inward by `shrink_margin * 0.5`.
    """
    bm = base_bm.copy()
    seed_a = seeds[seed_idx]
    inv_s2 = Vector((
        1.0 / (max(0.05, grain_stretch_blender.x) ** 2),
        1.0 / (max(0.05, grain_stretch_blender.y) ** 2),
        1.0 / (max(0.05, grain_stretch_blender.z) ** 2),
    ))

    neighbors: List[Tuple[float, Vector]] = []
    for j, seed_b in enumerate(seeds):
        if j == seed_idx:
            continue
        diff = seed_b - seed_a
        dsq = diff.x * diff.x * inv_s2.x + diff.y * diff.y * inv_s2.y + diff.z * diff.z * inv_s2.z
        neighbors.append((dsq, seed_b))
    neighbors.sort(key=lambda t: t[0])

    half_gap = shrink_margin * 0.5
    for _, seed_b in neighbors:
        if len(bm.verts) < 4 or len(bm.faces) < 4:
            bm.free()
            return None
        diff = seed_b - seed_a
        raw_n = Vector((diff.x * inv_s2.x, diff.y * inv_s2.y, diff.z * inv_s2.z))
        if raw_n.length_squared < 1e-12:
            continue
        n = raw_n.normalized()
        plane_co = (seed_a + seed_b) * 0.5 - n * half_gap

        bm.verts.ensure_lookup_table()
        signed_dists = [(v.co - plane_co).dot(n) for v in bm.verts]
        if max(signed_dists) <= 1e-5:
            continue
        if min(signed_dists) >= -1e-5:
            bm.free()
            return None

        geom = list(bm.verts) + list(bm.edges) + list(bm.faces)
        bmesh.ops.bisect_plane(
            bm,
            geom=geom,
            dist=1e-5,
            plane_co=plane_co,
            plane_no=n,
            use_snap_center=False,
            clear_outer=True,
            clear_inner=False,
        )
        _cap_open_cut_loop(bm)
        bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=1e-4)
        bmesh.ops.dissolve_degenerate(bm, dist=1e-4, edges=bm.edges)
        bmesh.ops.recalc_face_normals(bm, faces=bm.faces)

    # Clean final geometry and guarantee strictly 2-manifold watertight convex polyhedron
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

    def _is_triangulated_strictly_manifold(test_bm: bmesh.types.BMesh) -> bool:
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

    if not _is_triangulated_strictly_manifold(bm) and len(bm.verts) >= 4:
        # Clean exact convex polyhedron reconstruction for any grazing bevel fold
        hull_bm = bmesh.new()
        for v in bm.verts:
            hull_bm.verts.new(v.co)
        bmesh.ops.remove_doubles(hull_bm, verts=hull_bm.verts, dist=5e-4)
        bmesh.ops.convex_hull(hull_bm, input=list(hull_bm.verts))
        # Remove any interior/unused verts left by convex_hull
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
        bm.free()
        bm = hull_bm

    ok, _ = check_bmesh_watertight(bm)
    if not ok or bm.calc_volume(signed=True) < 2e-5:
        bm.free()
        return None

    return bm


def _allocate_chunks_to_parts(
    parts: Sequence[bmesh.types.BMesh], target_chunks: int, rng: random.Random
) -> List[int]:
    """
    Allocate `target_chunks` across convex sub-parts proportionally to volume (Hamilton method)
    with gentle seeded jitter so `frac_a` and `frac_b` break across visibly distinct members.
    """
    k = len(parts)
    if k == 1:
        return [max(1, target_chunks)]

    vols = [max(1e-5, abs(p.calc_volume(signed=True))) * rng.uniform(0.72, 1.28) for p in parts]
    total_vol = sum(vols)

    if target_chunks <= k:
        # At least 1 chunk per structural sub-part so silhouette remains complete
        return [1] * k

    # Start with 1 chunk per part, then distribute remaining chunks by jittered volume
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
    """
    Verify every pair of convex chunks is strictly separated by a separating plane
    with clearance >= min_gap (prevents Jolt Physics convex interpenetration explosions).
    Returns (all_separated, minimum_measured_clearance).
    """
    n = len(chunks)
    if n < 2:
        return True, min_gap

    verts_list = [[v.co.copy() for v in c.verts] for c in chunks]
    planes_list = [
        [(f.verts[0].co.copy(), f.normal.copy()) for f in c.faces if f.normal.length_squared > 1e-10]
        for c in chunks
    ]
    centroids = [
        sum(vs, Vector((0.0, 0.0, 0.0))) / max(1, len(vs))
        for vs in verts_list
    ]

    min_measured = float("inf")
    for i in range(n):
        for j in range(i + 1, n):
            best_sep = float("-inf")
            # Test face normals of chunk i
            for p0, normal in planes_list[i]:
                sep = min((v - p0).dot(normal) for v in verts_list[j])
                if sep > best_sep:
                    best_sep = sep
            # Test face normals of chunk j
            for p0, normal in planes_list[j]:
                sep = min((v - p0).dot(normal) for v in verts_list[i])
                if sep > best_sep:
                    best_sep = sep
            # Also test centroid-to-centroid axis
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


def generate_voronoi_chunks(
    piece_id: str,
    size: Sequence[float],
    bevel: float,
    target_chunks: int,
    grain_stretch_godot: Sequence[float],
    shrink_margin: float,
    seed_value: int,
) -> List[bmesh.types.BMesh]:
    """
    Generate watertight, convex, non-overlapping 3D Voronoi chunks for `piece_id`.
    Swizzles Godot GrainStretch [gx, gy, gz] -> Blender (gx, gz, gy).
    """
    rng = random.Random(seed_value)
    grain_blender = Vector((
        float(grain_stretch_godot[0]),
        float(grain_stretch_godot[2]),  # Godot Z -> Blender Y
        float(grain_stretch_godot[1]),  # Godot Y (up) -> Blender Z (up)
    ))

    sub_parts = build_convex_fracture_parts(piece_id, size, bevel, shrink_margin)
    allocs = _allocate_chunks_to_parts(sub_parts, target_chunks, rng)
    is_glass = (piece_id == "glass_pane")

    chunks: List[bmesh.types.BMesh] = []
    for part_bm, part_count in zip(sub_parts, allocs):
        if part_count <= 1:
            chunks.append(part_bm)
            continue

        seeds = _generate_voronoi_seeds(part_bm, part_count, grain_blender, rng, is_thin_glass=is_glass)
        for s_idx in range(len(seeds)):
            cell_bm = _bisect_voronoi_cell(part_bm, s_idx, seeds, grain_blender, shrink_margin)
            if cell_bm is not None:
                chunks.append(cell_bm)
        part_bm.free()

    return chunks


# ==============================================================================
# GLB Binary Inspection Utility (post-export verification)
# ==============================================================================

def inspect_glb_summary(filepath: Path) -> Tuple[int, List[str], List[float], List[float]]:
    """Parse GLB JSON chunk directly to verify node names & Godot-space bounding box."""
    data = filepath.read_bytes()
    if len(data) < 20 or data[:4] != b"glTF":
        raise ValueError(f"{filepath} is not a valid GLB file")
    chunk_len, chunk_type = struct.unpack_from("<II", data, 12)
    if chunk_type != 0x4E4F534A:  # 'JSON'
        raise ValueError(f"{filepath} missing JSON chunk")
    gltf = json.loads(data[20 : 20 + chunk_len].decode("utf-8"))
    nodes = gltf.get("nodes", [])
    meshes = gltf.get("meshes", [])
    accessors = gltf.get("accessors", [])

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

    return len(data), node_names, gmin, gmax


# ==============================================================================
# Build Pipeline
# ==============================================================================

def build_intact_piece_glb(piece: dict, out_dir: Path, bevel_override: Optional[float] = None) -> dict:
    clear_scene()
    pid = piece["id"]
    size = [float(x) for x in piece.get("size_meters", [2.0, 2.0, 0.35])]
    bevel = float(bevel_override if bevel_override is not None else piece.get("bevel_width", 0.02))

    mat_arch = make_pbr_material("Mat_Architectural", albedo_hex="#9EA4AA", roughness=0.82, metallic=0.04)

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
    main_obj = finalize_bmesh_to_object(
        name=f"{pid}_mesh",
        bm=bm,
        material=mat_arch,
        smooth_angle_deg=38.0,
        use_weighted_normals=True,
        extras={"piece_id": pid, "bevel_width": bevel},
    )
    export_list = [main_obj]

    # Window Wall includes separate named child `GlassPane`
    if piece.get("has_glass_pane", False) or pid == "window_wall":
        pane_w, pane_h, pane_d, sill_z = get_window_glass_dims(size)
        glass_bm = build_glass_pane_bmesh(pane_w, pane_h, pane_d)
        ok_g, status_g = check_bmesh_watertight(glass_bm, "intact/window_wall:GlassPane")
        if not ok_g:
            raise RuntimeError(f"Watertight check failed: {status_g}")
        apply_box_projected_uvs(glass_bm, world_offset=Vector((0.0, 0.0, sill_z)))
        mat_glass = make_pbr_material(
            "Mat_ArchitecturalGlass",
            albedo_hex="#BFE5EE",
            roughness=0.08,
            metallic=0.05,
            transmission=0.76,
            alpha=0.35,
        )
        glass_obj = finalize_bmesh_to_object(
            name="GlassPane",
            bm=glass_bm,
            material=mat_glass,
            location=Vector((0.0, 0.0, sill_z)),
            smooth_angle_deg=35.0,
            use_weighted_normals=False,
            extras={"piece_id": "glass_pane", "is_glass_pane": True},
        )
        glass_obj.parent = main_obj
        export_list.append(glass_obj)

    out_path = out_dir / "intact" / f"{pid}.glb"
    export_objects_glb(export_list, out_path)
    nbytes, nodes, gmin, gmax = inspect_glb_summary(out_path)
    return {
        "file": str(out_path),
        "bytes": nbytes,
        "nodes": nodes,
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
        material=mat,
        smooth_angle_deg=smooth_deg,
        use_weighted_normals=True,
        extras={"prop_id": pid, "radius": radius, "height": height},
    )

    out_path = out_dir / "intact" / f"{pid}.glb"
    export_objects_glb([obj], out_path)
    nbytes, nodes, gmin, gmax = inspect_glb_summary(out_path)
    return {
        "file": str(out_path),
        "bytes": nbytes,
        "nodes": nodes,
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
    seed_value: int,
    shrink_margin: float,
    out_dir: Path,
    is_glass: bool = False,
) -> dict:
    clear_scene()
    chunks = generate_voronoi_chunks(
        piece_id=piece_id,
        size=size,
        bevel=bevel,
        target_chunks=chunk_count,
        grain_stretch_godot=grain_stretch_godot,
        shrink_margin=shrink_margin,
        seed_value=seed_value,
    )
    if not chunks:
        raise RuntimeError(f"Voronoi fracture produced 0 chunks for {piece_id}_{variant_suffix}")

    if is_glass:
        mat = make_pbr_material(
            "Mat_ArchitecturalGlass",
            albedo_hex="#BFE5EE",
            roughness=0.08,
            metallic=0.05,
            transmission=0.76,
            alpha=0.38,
        )
    else:
        mat = make_pbr_material("Mat_Architectural", albedo_hex="#9EA4AA", roughness=0.82, metallic=0.04)

    # Compute exact volume & centroid for every chunk first so mass ratios sum to 1.0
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

    chunk_objs: List[bpy.types.Object] = []
    for idx, (cbm, vol, centroid) in enumerate(chunk_stats):
        # Project world-space UVs BEFORE shifting vertices to chunk's own center-of-mass pivot!
        apply_box_projected_uvs(cbm)
        bmesh.ops.translate(cbm, verts=cbm.verts, vec=-centroid)
        mass_ratio = vol / max(1e-8, total_vol)

        obj = finalize_bmesh_to_object(
            name=f"Chunk_{idx:02d}",
            bm=cbm,
            material=mat,
            location=centroid,
            flat_shaded=True,
            use_weighted_normals=False,
            extras={
                "piece_id": piece_id,
                "variant": variant_suffix,
                "chunk_index": idx,
                "chunk_volume_m3": round(vol, 6),
                "chunk_mass_ratio": round(mass_ratio, 6),
            },
        )
        chunk_objs.append(obj)

    out_path = out_dir / "fractured" / f"{piece_id}_{variant_suffix}.glb"
    export_objects_glb(chunk_objs, out_path)
    nbytes, nodes, gmin, gmax = inspect_glb_summary(out_path)
    return {
        "file": str(out_path),
        "bytes": nbytes,
        "chunks": len(chunk_objs),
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
        description="Headless Blender 3D Architectural Piece & Voronoi Fracture Forge"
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
        help="Inter-chunk Voronoi shrinkage margin in meters (default: 0.006m)",
    )
    parser.add_argument(
        "--seed",
        type=int,
        default=20261226,
        help="Base deterministic RNG seed for Voronoi variants",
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
        f"[FractureForge] Blender {bpy.app.version_string} | target='{target}' "
        f"| shrink={args.shrink:.4f}m | out='{out_dir}'"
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
            f"({intact_info['bytes']:6d} B) bounds={intact_info['bounds_godot']} {intact_info['status']}"
        )

        size = [float(x) for x in spec.get("size_meters", [2.0, 2.0, 0.35])]
        bevel = float(args.bevel if args.bevel is not None else spec.get("bevel_width", 0.02))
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
                seed_value=seed_val,
                shrink_margin=args.shrink,
                out_dir=out_dir,
                is_glass=False,
            )
            built_fractured.append(f_info)
            print(
                f"  [FRAC]   {pid:16s} -> {Path(f_info['file']).name:28s} "
                f"({f_info['bytes']:6d} B) chunks={f_info['chunks']:2d} vol={f_info['total_vol_m3']:.3f}m3 "
                f"gap={f_info['min_gap_mm']:.2f}mm"
            )

    # 2. Shattered Window Glass Pane (`glass_pane_frac_a.glb`)
    if target in ("all", "window_wall", "glass_pane"):
        ww_spec = pieces.get("window_wall", DEFAULT_PIECES[1])
        ww_size = [float(x) for x in ww_spec.get("size_meters", [2.0, 2.0, 0.35])]
        pane_w, pane_h, pane_d, _sill_z = get_window_glass_dims(ww_size)
        glass_chunks = int(args.chunks) if (target == "glass_pane" and args.chunks is not None) else GLASS_CHUNK_COUNT
        g_info = build_fractured_variant_glb(
            piece_id="glass_pane",
            size=[pane_w, pane_h, pane_d],
            bevel=0.003,
            chunk_count=glass_chunks,
            grain_stretch_godot=[1.0, 1.0, 1.0],
            variant_suffix="frac_a",
            seed_value=_deterministic_seed(args.seed, "glass_pane", 1),
            shrink_margin=args.shrink,
            out_dir=out_dir,
            is_glass=True,
        )
        built_fractured.append(g_info)
        print(
            f"  [FRAC]   {'glass_pane':16s} -> {Path(g_info['file']).name:28s} "
            f"({g_info['bytes']:6d} B) chunks={g_info['chunks']:2d} vol={g_info['total_vol_m3']:.4f}m3 "
            f"gap={g_info['min_gap_mm']:.2f}mm"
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
        f"{len(built_fractured)} fractured GLBs (all watertight & convex-verified)."
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
