#!/usr/bin/env python3
"""
Custom Engine #1 (Wave 6 — Zero-Roblox Cinema Architecture & Triangular Fracture Forge):
Scripted Blender Python Fracture & Piece Forge
========================================================================================
Headless Blender 4.0+ generator for the Isometric Destruction Sandbox.

Generates ALL 43 watertight .glb assets:
  1. 13 sleek, real-world-proportioned architectural intact meshes + 3 industrial props in
     `assets/meshes/intact/*.glb` (real-world Godot scale 1 unit = 1m, bottom-center origin
     (0, 0, 0), flush 2.0m interlocking grid ends, world-scale box-projected UVs, face-weighted
     architectural normals, canonical material slots: `OuterFacade`, `FrameMetal`, `GlassPane`,
     `AsphaltRoad`):
       - `wall.glb` (2.00x2.00x0.28m slender wall with thin plinth, reveal joints & crown)
       - `window_wall.glb` (2.00x2.00x0.28m sleek window, slim 0.04m FrameMetal mullions + GlassPane)
       - `curtain_wall.glb` (2.00x2.00x0.22m Manhattan 85% skyscraper glazing + slim mullions)
       - `door_wall.glb` (2.00x2.00x0.28m recessed doorway, awning, threshold, corrugated door + transom GlassPane)
       - `pillar.glb` (0.38x2.00x0.38m slender chamfered fluted column with base/capital collars)
       - `floor_slab.glb` (2.02x0.26x2.02m slim concrete deck with cornice & underside joist coffers)
       - `road_deck.glb` (2.02x0.34x2.04m highway bridge deck: AsphaltRoad + concrete curbs + steel guardrails)
       - `beam.glb` (2.00x0.34x0.32m slender bolted steel I-beam girder with stiffeners & bolts)
       - `sloped_roof.glb` (2.04x1.35x2.16m thin 0.18m pitched ~31 deg roof shell with rafter tails & ribs)
       - `stairs.glb` (2.00x2.00x2.00m 8-step open-stringer staircase with slim FrameMetal handrails)
       - `support_brace.glb` (2.00x2.00x0.28m slender flanged diagonal structural brace + riveted gussets)
       - `truss_span.glb` (2.00x2.00x0.34m slender multi-member steel Warren Lattice Bridge Truss)
       - `rooftop_hvac.glb` (1.85x1.35x1.85m louvered HVAC chillers, circular exhaust fans, ducts, vent & mast)
       - Props: `explosive_barrel.glb`, `fuel_tank.glb`, `drop_weight.glb`
  2. 27 sharp triangular / diagonal-wedge jagged 3D fracture assets in `assets/meshes/fractured/`
     (`*_frac_a.glb`, `*_frac_b.glb` for all 13 pieces + 16-dagger `glass_pane_frac_a.glb`),
     honoring `GrainStretch` with exact 0.006m inter-chunk SAT clearance, dual `OuterFacade` +
     `FractureInterior` slots (`+ AsphaltRoad` on `road_deck`), and 3-5 bent protruding dark
     steel `Rebar` rods (0.16-0.42m) on reinforced structural pieces.

Usage:
  blender --background --python tools/blender_fracture_forge.py
  blender --background --python tools/blender_fracture_forge.py -- --piece wall --chunks 12 --bevel 0.016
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
from mathutils import Vector


# ==============================================================================
# Canonical Material Slot Names (synced across Blender, StructuralMeshFactory, PbrMaterialFactory)
# ==============================================================================

MAT_OUTER_FACADE = "OuterFacade"
MAT_FRACTURE_INTERIOR = "FractureInterior"
MAT_REBAR = "Rebar"
MAT_FRAME_METAL = "FrameMetal"
MAT_GLASS_PANE = "GlassPane"
MAT_ASPHALT_ROAD = "AsphaltRoad"
MAT_ROOF_SHINGLE = "RoofShingle"
MAT_ROOF_MEMBRANE = "RoofMembrane"

REBAR_PIECE_IDS = frozenset({"wall", "window_wall", "door_wall", "pillar", "floor_slab", "road_deck"})


# ==============================================================================
# Wave 7 Canonical 13-Piece + 3-Prop Catalog (exact mirror of SandboxDataCatalog.cs)
# ==============================================================================

DEFAULT_PIECES: List[dict] = [
    {
        "id": "wall",
        "display_name": "Wall",
        "size_meters": [2.0, 2.0, 0.28],
        "has_glass_pane": False,
        "bevel_width": 0.016,
        "fracture_chunk_count": 10,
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
        "size_meters": [2.0, 2.0, 0.28],
        "has_glass_pane": True,
        "bevel_width": 0.016,
        "fracture_chunk_count": 9,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/window_wall.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/window_wall_frac_a.glb",
            "res://assets/meshes/fractured/window_wall_frac_b.glb",
        ],
    },
    {
        "id": "curtain_wall",
        "display_name": "Curtain Wall",
        "size_meters": [2.0, 2.0, 0.22],
        "has_glass_pane": True,
        "bevel_width": 0.012,
        "fracture_chunk_count": 8,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/curtain_wall.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/curtain_wall_frac_a.glb",
            "res://assets/meshes/fractured/curtain_wall_frac_b.glb",
        ],
    },
    {
        "id": "door_wall",
        "display_name": "Door / Bay Wall",
        "size_meters": [2.0, 2.0, 0.28],
        "has_glass_pane": True,
        "bevel_width": 0.016,
        "fracture_chunk_count": 9,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/door_wall.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/door_wall_frac_a.glb",
            "res://assets/meshes/fractured/door_wall_frac_b.glb",
        ],
    },
    {
        "id": "pillar",
        "display_name": "Pillar",
        "size_meters": [0.38, 2.0, 0.38],
        "has_glass_pane": False,
        "bevel_width": 0.014,
        "fracture_chunk_count": 7,
        "grain_stretch": [0.6, 2.3, 0.6],
        "intact_mesh_path": "res://assets/meshes/intact/pillar.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/pillar_frac_a.glb",
            "res://assets/meshes/fractured/pillar_frac_b.glb",
        ],
    },
    {
        "id": "floor_slab",
        "display_name": "Floor Slab",
        "size_meters": [2.0, 0.26, 2.0],
        "has_glass_pane": False,
        "bevel_width": 0.014,
        "fracture_chunk_count": 11,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/floor_slab.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/floor_slab_frac_a.glb",
            "res://assets/meshes/fractured/floor_slab_frac_b.glb",
        ],
    },
    {
        "id": "road_deck",
        "display_name": "Road Deck",
        "size_meters": [2.02, 0.34, 2.04],
        "has_glass_pane": False,
        "bevel_width": 0.014,
        "fracture_chunk_count": 10,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/road_deck.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/road_deck_frac_a.glb",
            "res://assets/meshes/fractured/road_deck_frac_b.glb",
        ],
    },
    {
        "id": "beam",
        "display_name": "Beam / Girder",
        "size_meters": [2.0, 0.34, 0.32],
        "has_glass_pane": False,
        "bevel_width": 0.012,
        "fracture_chunk_count": 7,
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
        "size_meters": [2.0, 1.20, 2.06],
        "has_glass_pane": False,
        "bevel_width": 0.014,
        "fracture_chunk_count": 9,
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
        "bevel_width": 0.012,
        "fracture_chunk_count": 9,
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
        "size_meters": [2.0, 2.0, 0.28],
        "has_glass_pane": False,
        "bevel_width": 0.012,
        "fracture_chunk_count": 7,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/support_brace.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/support_brace_frac_a.glb",
            "res://assets/meshes/fractured/support_brace_frac_b.glb",
        ],
    },
    {
        "id": "truss_span",
        "display_name": "Lattice Truss",
        "size_meters": [2.0, 2.0, 0.34],
        "has_glass_pane": False,
        "bevel_width": 0.010,
        "fracture_chunk_count": 8,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/truss_span.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/truss_span_frac_a.glb",
            "res://assets/meshes/fractured/truss_span_frac_b.glb",
        ],
    },
    {
        "id": "rooftop_hvac",
        "display_name": "Rooftop HVAC",
        "size_meters": [1.85, 1.35, 1.85],
        "has_glass_pane": False,
        "bevel_width": 0.012,
        "fracture_chunk_count": 7,
        "grain_stretch": [1.0, 1.0, 1.0],
        "intact_mesh_path": "res://assets/meshes/intact/rooftop_hvac.glb",
        "fracture_variant_paths": [
            "res://assets/meshes/fractured/rooftop_hvac_frac_a.glb",
            "res://assets/meshes/fractured/rooftop_hvac_frac_b.glb",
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

# Sleek Wave 6 window & curtain-wall glazing proportions
WINDOW_JAMB_FRAC = 0.18     # 0.36m jambs on 2.0m wall -> 1.28m generous clear opening
WINDOW_SILL_FRAC = 0.32     # 0.64m sill height
WINDOW_LINTEL_FRAC = 0.14   # 0.28m lintel -> 1.08m tall window opening
WINDOW_FRAME_THICK = 0.038  # Slim 0.038m dark-anodized aluminum frame (NOT chunky!)
CURTAIN_SPANDREL_H = 0.26   # Clean 0.26m floor-edge concrete spandrel band
CURTAIN_MULLION_W = 0.044   # Razor-slim 0.044m dark-anodized curtain mullions
DOOR_OPEN_HALF_W = 0.56     # 1.12m wide recessed architectural doorway
DOOR_OPEN_H = 1.80
DOOR_TRANSOM_Z = 1.46       # Glazed upper transom from Z=1.46..1.77
GLASS_THICKNESS = 0.028
GLASS_CHUNK_COUNT = 16      # 16 razor-sharp radiating triangular glass daggers!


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


def load_catalogs(
    catalog_path: Path, props_path: Path, explicit_catalog: bool = False
) -> Tuple[Dict[str, dict], Dict[str, dict]]:
    pieces: Dict[str, dict] = {p["id"]: dict(p) for p in DEFAULT_PIECES}
    props: Dict[str, dict] = {p["id"]: dict(p) for p in DEFAULT_PROPS}

    if catalog_path.is_file():
        try:
            raw = json.loads(catalog_path.read_text(encoding="utf-8"))
            items = raw if isinstance(raw, list) else raw.get("pieces", [])
            item_ids = {_normalize_record(it).get("id") for it in items if isinstance(it, dict)}
            # Guard against stale pre-Wave-6 8-piece catalog.json overwriting Wave 6 slender dims
            if explicit_catalog or "curtain_wall" in item_ids:
                for item in items:
                    norm = _normalize_record(item)
                    pid = norm.get("id")
                    if pid:
                        merged = dict(pieces.get(pid, {}))
                        merged.update(norm)
                        pieces[pid] = merged
                print(f"[FractureForge] Loaded piece catalog overrides from {catalog_path} ({len(items)} entries)")
            else:
                print(
                    f"[FractureForge] Note: {catalog_path} is pre-Wave-6 ({len(items)} pieces); "
                    f"using canonical Wave 6 13-piece slender specs."
                )
        except Exception as exc:
            print(f"[FractureForge] WARN: Failed reading {catalog_path} ({exc}); using Wave 6 defaults.")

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
# Blender Scene & Canonical PBR Materials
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
    albedo_hex: str = "#95989C",
    roughness: float = 0.82,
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
            MAT_OUTER_FACADE, albedo_hex="#95989C", roughness=0.84, metallic=0.04
        ),
        MAT_FRACTURE_INTERIOR: make_pbr_material(
            MAT_FRACTURE_INTERIOR, albedo_hex="#737679", roughness=0.95, metallic=0.01
        ),
        MAT_REBAR: make_pbr_material(
            MAT_REBAR, albedo_hex="#47372F", roughness=0.58, metallic=0.86
        ),
        MAT_FRAME_METAL: make_pbr_material(
            MAT_FRAME_METAL, albedo_hex="#232830", roughness=0.30, metallic=0.88
        ),
        MAT_GLASS_PANE: make_pbr_material(
            MAT_GLASS_PANE, albedo_hex="#557D8F", roughness=0.06, metallic=0.08, transmission=0.78, alpha=0.36
        ),
        MAT_ASPHALT_ROAD: make_pbr_material(
            MAT_ASPHALT_ROAD, albedo_hex="#2D3035", roughness=0.90, metallic=0.02
        ),
        MAT_ROOF_SHINGLE: make_pbr_material(
            MAT_ROOF_SHINGLE, albedo_hex="#363B42", roughness=0.86, metallic=0.04
        ),
        MAT_ROOF_MEMBRANE: make_pbr_material(
            MAT_ROOF_MEMBRANE, albedo_hex="#454A52", roughness=0.90, metallic=0.02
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
    segments: int = 1,
    angle_threshold_deg: float = 26.0,
    keep_x_ends_flush: Optional[float] = None,
) -> None:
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
    """Closed structural bar in the XZ plane running from p0 to p1."""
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

    a0, a1, a2, a3 = pt(p0, -hy, -ht), pt(p0, +hy, -ht), pt(p0, +hy, +ht), pt(p0, -hy, +ht)
    b0, b1, b2, b3 = pt(p1, -hy, -ht), pt(p1, +hy, -ht), pt(p1, +hy, +ht), pt(p1, -hy, +ht)

    for verts in (
        (a0, a3, a2, a1), (b0, b1, b2, b3),
        (a0, a1, b1, b0), (a1, a2, b2, b1),
        (a2, a3, b3, b2), (a3, a0, b0, b3),
    ):
        bm.faces.new(verts).material_index = mat_idx
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def make_oriented_box_yz(
    p0: Vector, p1: Vector, width_x: float, thickness_perp: float, mat_idx: int = 0
) -> bmesh.types.BMesh:
    """Closed structural bar in the YZ plane running from p0 to p1 (for stair stringers/rafters)."""
    axis = p1 - p0
    length = axis.length
    if length < 1e-5:
        return make_box_bmesh(-0.01, 0.01, -0.01, 0.01, -0.01, 0.01, mat_idx)
    u = axis / length
    v = Vector((1.0, 0.0, 0.0))
    w = v.cross(u).normalized()
    hx = width_x * 0.5
    ht = thickness_perp * 0.5

    bm = bmesh.new()
    def pt(base: Vector, sv: float, sw: float) -> bmesh.types.BMVert:
        return bm.verts.new(base + v * sv + w * sw)

    a0, a1, a2, a3 = pt(p0, -hx, -ht), pt(p0, +hx, -ht), pt(p0, +hx, +ht), pt(p0, -hx, +ht)
    b0, b1, b2, b3 = pt(p1, -hx, -ht), pt(p1, +hx, -ht), pt(p1, +hx, +ht), pt(p1, -hx, +ht)

    for verts in (
        (a0, a3, a2, a1), (b0, b1, b2, b3),
        (a0, a1, b1, b0), (a1, a2, b2, b1),
        (a2, a3, b3, b2), (a3, a0, b0, b3),
    ):
        bm.faces.new(verts).material_index = mat_idx
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def make_cylinder_segment(
    p0: Vector, p1: Vector, radius: float, segments: int = 12, mat_idx: int = 0
) -> bmesh.types.BMesh:
    """Closed watertight cylinder along arbitrary 3D segment p0 -> p1."""
    axis = p1 - p0
    if axis.length_squared < 1e-10:
        return make_box_bmesh(-0.01, 0.01, -0.01, 0.01, -0.01, 0.01, mat_idx)
    n = axis.normalized()
    ref = Vector((0.0, 0.0, 1.0)) if abs(n.z) < 0.9 else Vector((1.0, 0.0, 0.0))
    u = n.cross(ref).normalized()
    v = n.cross(u).normalized()

    bm = bmesh.new()
    r0 = []
    r1 = []
    for s in range(segments):
        ang = (2.0 * math.pi * s) / segments
        d = u * math.cos(ang) + v * math.sin(ang)
        r0.append(bm.verts.new(p0 + d * radius))
        r1.append(bm.verts.new(p1 + d * radius))
    loft_rings_bmesh([r0, r1], bm, mat_idx=mat_idx)
    return bm


def make_hollow_cylinder_ring(
    center: Vector, r_outer: float, r_inner: float, height: float, segments: int = 16, mat_idx: int = 1
) -> bmesh.types.BMesh:
    """Closed watertight hollow circular fan shroud ring sitting vertically from center.z to center.z + height."""
    bm = bmesh.new()
    ob, ot, ib, it = [], [], [], []
    z0 = center.z
    z1 = center.z + height
    for s in range(segments):
        ang = (2.0 * math.pi * s) / segments
        ca, sa = math.cos(ang), math.sin(ang)
        ob.append(bm.verts.new((center.x + r_outer * ca, center.y + r_outer * sa, z0)))
        ot.append(bm.verts.new((center.x + r_outer * ca, center.y + r_outer * sa, z1)))
        ib.append(bm.verts.new((center.x + r_inner * ca, center.y + r_inner * sa, z0)))
        it.append(bm.verts.new((center.x + r_inner * ca, center.y + r_inner * sa, z1)))

    for s in range(segments):
        sn = (s + 1) % segments
        # Outer wall
        bm.faces.new((ob[s], ob[sn], ot[sn], ot[s])).material_index = mat_idx
        # Inner wall (reversed winding)
        bm.faces.new((ib[sn], ib[s], it[s], it[sn])).material_index = mat_idx
        # Top lip
        bm.faces.new((ot[s], ot[sn], it[sn], it[s])).material_index = mat_idx
        # Bottom lip
        bm.faces.new((ob[sn], ob[s], ib[s], ib[sn])).material_index = mat_idx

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
    c = min(corner_chamfer, half_w * 0.35, half_d * 0.35)
    fx = min(flute_half_span, half_w - c - 0.014)
    fy = min(flute_half_span, half_d - c - 0.014)
    fd = flute_depth
    fi = fx * 0.72
    fiy = fy * 0.72

    pts = [
        (-half_w + c, -half_d), (-fx, -half_d), (-fi, -half_d + fd), (fi, -half_d + fd), (fx, -half_d), (half_w - c, -half_d),
        (half_w, -half_d + c), (half_w, -fy), (half_w - fd, -fiy), (half_w - fd, fiy), (half_w, fy), (half_w, half_d - c),
        (half_w - c, half_d), (fx, half_d), (fi, half_d - fd), (-fi, half_d - fd), (-fx, half_d), (-half_w + c, half_d),
        (-half_w, half_d - c), (-half_w, fy), (-half_w + fd, fiy), (-half_w + fd, -fiy), (-half_w, -fy), (-half_w, -half_d + c),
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
    n = normal.normalized()
    up = Vector((0.0, 0.0, 1.0)) if abs(n.z) < 0.9 else Vector((1.0, 0.0, 0.0))
    u = n.cross(up).normalized()
    v = n.cross(u).normalized()

    bm = bmesh.new()
    base = center - n * (height * 0.25)
    top = center + n * height
    r0, r1 = [], []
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
            tangent = t0 + t1
            tangent = tangent.normalized() if tangent.length_squared > 1e-8 else t1

        if prev_u is None:
            ref = Vector((0.0, 0.0, 1.0)) if abs(tangent.z) < 0.9 else Vector((1.0, 0.0, 0.0))
            u = tangent.cross(ref).normalized()
        else:
            u = prev_u - tangent * prev_u.dot(tangent)
            if u.length_squared < 1e-8:
                ref = Vector((0.0, 0.0, 1.0)) if abs(tangent.z) < 0.9 else Vector((1.0, 0.0, 0.0))
                u = tangent.cross(ref).normalized()
            else:
                u.normalize()
        prev_u = u
        v = tangent.cross(u).normalized()

        r = radius * (0.76 if i == n_pts - 1 else 1.0)
        ring = [
            bm.verts.new(pt + (u * math.cos(2.0 * math.pi * s / sides) + v * math.sin(2.0 * math.pi * s / sides)) * r)
            for s in range(sides)
        ]
        rings.append(ring)

    loft_rings_bmesh(rings, bm, mat_idx=mat_idx)
    return bm


# ==============================================================================
# Wave 6 Zero-Roblox Architectural Intact Piece Builders (All 13 Pieces!)
# ==============================================================================

def build_wall_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x2.00x0.28m slender architectural wall with thin plinth base, two crisp fine
    horizontal precast reveal joints, subtle top cornice drip, and flush interlocking ends.
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    plinth_y = hd + 0.014
    crown_y = hd + 0.012
    rev_y = hd - 0.009

    z_p0 = min(0.095, h * 0.055)
    z_p1 = z_p0 + 0.022
    r1_a, r1_b, r1_c, r1_d = h * 0.330, h * 0.336, h * 0.348, h * 0.354
    r2_a, r2_b, r2_c, r2_d = h * 0.665, h * 0.671, h * 0.683, h * 0.689
    z_c0 = h - min(0.095, h * 0.055)
    z_c1 = h - min(0.072, h * 0.042)

    poly_yz = [
        (-plinth_y, 0.0), (-plinth_y, z_p0), (-hd, z_p1),
        (-hd, r1_a), (-rev_y, r1_b), (-rev_y, r1_c), (-hd, r1_d),
        (-hd, r2_a), (-rev_y, r2_b), (-rev_y, r2_c), (-hd, r2_d),
        (-hd, z_c0), (-crown_y, z_c1), (-crown_y, h),
        (crown_y, h), (crown_y, z_c1), (hd, z_c0),
        (hd, r2_d), (rev_y, r2_c), (rev_y, r2_b), (hd, r2_a),
        (hd, r1_d), (rev_y, r1_c), (rev_y, r1_b), (hd, r1_a),
        (hd, z_p1), (plinth_y, z_p0), (plinth_y, 0.0),
    ]
    bm = make_extruded_polygon_x(poly_yz, -hw, hw, mat_idx=0)
    apply_architectural_bevel(bm, min(bevel, 0.006), segments=1, angle_threshold_deg=35.0, keep_x_ends_flush=hw)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def get_window_glass_dims(size: Sequence[float]) -> Tuple[float, float, float, float]:
    w, h, _d = size
    open_w = w * (1.0 - 2.0 * WINDOW_JAMB_FRAC)
    open_h = h * (1.0 - WINDOW_SILL_FRAC - WINDOW_LINTEL_FRAC)
    inset = WINDOW_FRAME_THICK * 0.82
    pane_w = max(0.14, open_w - 2.0 * inset)
    pane_h = max(0.14, open_h - 2.0 * inset)
    sill_z = h * WINDOW_SILL_FRAC + inset
    return pane_w, pane_h, GLASS_THICKNESS, sill_z


def build_window_wall_frame_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x2.00x0.28m sleek architectural window wall with:
      - Slot 0 (`OuterFacade`): slender flush facade matching wall.glb plinth/crown,
        plus thin projecting exterior stone sill & header lintel.
      - Slot 1 (`FrameMetal`): razor-slim 0.038m dark-anodized perimeter casing &
        sleek 2-over-2 architectural mullions!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    jamb = w * WINDOW_JAMB_FRAC
    sill = h * WINDOW_SILL_FRAC
    lintel_y = h * (1.0 - WINDOW_LINTEL_FRAC)
    open_hw = hw - jamb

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

    # Deep recessed inner reveal faces
    bm.faces.new((front[1][1], front[1][2], back[1][2], back[1][1])).material_index = 0
    bm.faces.new((back[2][1], back[2][2], front[2][2], front[2][1])).material_index = 0
    bm.faces.new((front[1][1], back[1][1], back[2][1], front[2][1])).material_index = 0
    bm.faces.new((back[1][2], front[1][2], front[2][2], back[2][2])).material_index = 0

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    apply_architectural_bevel(bm, min(bevel, 0.008), segments=1, keep_x_ends_flush=hw)

    # Matching slender plinth & crown trim aligning continuously with wall.glb
    plinth = make_box_bmesh(-hw + 0.002, hw - 0.002, -(hd + 0.014), hd + 0.014, 0.002, min(0.098, h * 0.055), mat_idx=0)
    apply_architectural_bevel(plinth, 0.005, segments=1, keep_x_ends_flush=hw - 0.002)
    merge_bmesh_with_material(bm, plinth, mat_idx=0)

    crown = make_box_bmesh(-hw + 0.002, hw - 0.002, -(hd + 0.012), hd + 0.012, h - min(0.082, h * 0.048), h - 0.002, mat_idx=0)
    apply_architectural_bevel(crown, 0.005, segments=1, keep_x_ends_flush=hw - 0.002)
    merge_bmesh_with_material(bm, crown, mat_idx=0)

    # Thin projecting stone exterior sill & header lintel (sleek architectural proportions!)
    sill_overhang_x = open_hw + 0.072
    sill_block = make_box_bmesh(
        -sill_overhang_x, sill_overhang_x,
        -(hd + 0.042), hd + 0.042,
        sill - 0.058, sill + 0.008,
        mat_idx=0,
    )
    apply_architectural_bevel(sill_block, 0.007, segments=1)
    merge_bmesh_with_material(bm, sill_block, mat_idx=0)

    lintel_block = make_box_bmesh(
        -sill_overhang_x, sill_overhang_x,
        -(hd + 0.032), hd + 0.032,
        lintel_y - 0.006, min(h - 0.090, lintel_y + 0.075),
        mat_idx=0,
    )
    apply_architectural_bevel(lintel_block, 0.007, segments=1)
    merge_bmesh_with_material(bm, lintel_block, mat_idx=0)

    # Slim 0.038m dark-anodized FrameMetal casing & sleek mullions (distinct Y depths -> zero coincident edges)
    ft = WINDOW_FRAME_THICK
    frame_hy = min(hd * 0.52, 0.072)
    jamb_hy = frame_hy * 0.92
    embed = 0.010

    transom_z = sill + (lintel_y - sill) * 0.64  # Sleek architectural transom proportion (taller lower glass!)
    frame_bars = [
        make_box_bmesh(-open_hw - embed, open_hw + embed, -frame_hy, frame_hy, sill - embed, sill + ft, mat_idx=1),
        make_box_bmesh(-open_hw - embed, open_hw + embed, -frame_hy, frame_hy, lintel_y - ft, lintel_y + embed, mat_idx=1),
        make_box_bmesh(-open_hw - embed, -open_hw + ft, -jamb_hy, jamb_hy, sill + ft - 0.006, lintel_y - ft + 0.006, mat_idx=1),
        make_box_bmesh(open_hw - ft, open_hw + embed, -jamb_hy, jamb_hy, sill + ft - 0.006, lintel_y - ft + 0.006, mat_idx=1),
        # Slim 0.030m vertical center mullion
        make_box_bmesh(-0.015, 0.015, -(frame_hy * 0.70), frame_hy * 0.70, sill + ft - 0.008, lintel_y - ft + 0.008, mat_idx=1),
        # Slim 0.028m horizontal upper transom bar
        make_box_bmesh(-open_hw + ft - 0.008, open_hw - ft + 0.008, -(frame_hy * 0.60), frame_hy * 0.60, transom_z - 0.014, transom_z + 0.014, mat_idx=1),
    ]
    for bar in frame_bars:
        apply_architectural_bevel(bar, 0.003, segments=1)
        merge_bmesh_with_material(bm, bar, mat_idx=1)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def get_curtain_glass_dims(size: Sequence[float]) -> Tuple[float, float, float, float]:
    """Returns (pane_w, pane_h, pane_d, z_start) covering ~85% of the 2x2m Manhattan curtain bay."""
    w, h, _d = size
    pane_w = max(0.20, w - 2.0 * CURTAIN_MULLION_W * 0.85)
    z_start = CURTAIN_SPANDREL_H + 0.022
    pane_h = max(0.20, h - z_start - 0.028)
    return pane_w, pane_h, GLASS_THICKNESS, z_start


def build_curtain_wall_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x2.00x0.22m Manhattan floor-to-ceiling skyscraper curtain wall:
      - Slot 0 (`OuterFacade`): sleek 0.26m floor-edge concrete spandrel band aligning flush
        with interior `floor_slab`s!
      - Slot 1 (`FrameMetal`): razor-slim 0.044m dark-anodized vertical & transom aluminum mullions!
      - Separate named child `GlassPane`: continuous 85% skyscraper glazing!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    mw = CURTAIN_MULLION_W
    sp_h = min(CURTAIN_SPANDREL_H, h * 0.20)

    # 1. Clean floor-edge spandrel band (Slot 0 = OuterFacade, flush at X = ±hw)
    bm = make_box_bmesh(-hw, hw, -hd, hd, 0.0, sp_h, mat_idx=0)
    apply_architectural_bevel(bm, min(bevel, 0.006), segments=1, keep_x_ends_flush=hw)

    # Subtle shadow reveal cap bar on top of spandrel (Slot 1 = FrameMetal)
    # Distinct Y depths (0.104, 0.095, 0.086, 0.076) guarantee zero coincident edges!
    m_hy_outer = min(hd * 0.94, 0.104)
    m_hy_rail = m_hy_outer * 0.88
    m_hy_mid = m_hy_outer * 0.80
    m_hy_transom = m_hy_outer * 0.70

    mullions = [
        # Left perimeter vertical structural mullion fin
        make_box_bmesh(-hw + 0.001, -hw + mw, -m_hy_outer, m_hy_outer, sp_h - 0.008, h, mat_idx=1),
        # Right perimeter vertical structural mullion fin
        make_box_bmesh(hw - mw, hw - 0.001, -m_hy_outer, m_hy_outer, sp_h - 0.008, h, mat_idx=1),
        # Bottom glazing sill rail seated onto concrete spandrel
        make_box_bmesh(-hw + mw - 0.006, hw - mw + 0.006, -m_hy_rail, m_hy_rail, sp_h - 0.006, sp_h + 0.036, mat_idx=1),
        # Top curtain-wall head rail flush at Z = h
        make_box_bmesh(-hw + mw - 0.006, hw - mw + 0.006, -m_hy_rail, m_hy_rail, h - 0.038, h - 0.001, mat_idx=1),
        # Razor-slim center vertical mullion fin (divides 2m bay into sleek 1m glass panels)
        make_box_bmesh(-mw * 0.50, mw * 0.50, -m_hy_mid, m_hy_mid, sp_h + 0.028, h - 0.030, mat_idx=1),
        # Slim upper architectural transom rail
        make_box_bmesh(-hw + mw - 0.006, hw - mw + 0.006, -m_hy_transom, m_hy_transom, h * 0.77 - 0.018, h * 0.77 + 0.018, mat_idx=1),
        # Wave 7: Dark recessed interior slab spandrel shadow-box backing strips (interior +Y behind GlassPane at Y=0)
        make_box_bmesh(-hw + mw - 0.004, hw - mw + 0.004, 0.026, m_hy_transom * 0.94, sp_h + 0.028, sp_h + 0.145, mat_idx=1),
        make_box_bmesh(-hw + mw - 0.004, hw - mw + 0.004, 0.026, m_hy_transom * 0.94, h - 0.145, h - 0.030, mat_idx=1),
    ]
    for bar in mullions:
        apply_architectural_bevel(bar, 0.003, segments=1, keep_x_ends_flush=hw - 0.001)
        merge_bmesh_with_material(bm, bar, mat_idx=1)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def get_door_transom_glass_dims(size: Sequence[float]) -> Tuple[float, float, float, float]:
    """Returns (pane_w, pane_h, pane_d, z_start) for the glazed upper doorway transom."""
    w, h, _d = size
    open_hw = min(DOOR_OPEN_HALF_W, w * 0.34)
    ft = 0.044
    pane_w = max(0.16, (open_hw - ft * 0.85) * 2.0)
    z0 = DOOR_TRANSOM_Z + 0.022
    z1 = min(DOOR_OPEN_H, h - 0.14) - ft * 0.85
    pane_h = max(0.12, z1 - z0)
    return pane_w, pane_h, GLASS_THICKNESS * 0.90, z0


def build_door_wall_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x2.00x0.28m recessed architectural doorway / industrial bay wall:
      - Slot 0 (`OuterFacade`): slender flush masonry wall around doorway opening,
        matching plinth/crown, threshold step, and lintel header.
      - Slot 1 (`FrameMetal`): projecting steel awning canopy with side bracket fins,
        recessed door jambs & transom bar, and detailed corrugated/paneled steel door
        leaf with push-bar handle!
      - Separate named child `GlassPane`: glazed upper transom above door leaf!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    open_hw = min(DOOR_OPEN_HALF_W, w * 0.34)
    open_h = min(DOOR_OPEN_H, h - 0.14)

    # 1. Clean 5-quad-strip inverted-U wall frame around doorway opening (zero booleans!)
    xs = [-hw, -open_hw, open_hw, hw]
    zs = [0.0, open_h, h]
    bm = bmesh.new()
    front = [[bm.verts.new((xs[ix], -hd, zs[iz])) for ix in range(4)] for iz in range(3)]
    back = [[bm.verts.new((xs[ix], hd, zs[iz])) for ix in range(4)] for iz in range(3)]

    for iz in range(2):
        for ix in range(3):
            if iz == 0 and ix == 1:
                continue  # Open doorway bay!
            bm.faces.new((front[iz][ix], front[iz][ix + 1], front[iz + 1][ix + 1], front[iz + 1][ix])).material_index = 0
            bm.faces.new((back[iz][ix + 1], back[iz][ix], back[iz + 1][ix], back[iz + 1][ix + 1])).material_index = 0

    # Top edge (iz=2) & bottom left/right bases (iz=0, ix=0 & ix=2)
    for ix in range(3):
        bm.faces.new((front[2][ix], front[2][ix + 1], back[2][ix + 1], back[2][ix])).material_index = 0
    for ix in (0, 2):
        bm.faces.new((back[0][ix], back[0][ix + 1], front[0][ix + 1], front[0][ix])).material_index = 0

    # Left & right outer wall ends
    for iz in range(2):
        bm.faces.new((back[iz][0], front[iz][0], front[iz + 1][0], back[iz + 1][0])).material_index = 0
        bm.faces.new((front[iz][3], back[iz][3], back[iz + 1][3], front[iz + 1][3])).material_index = 0

    # Doorway inner reveals (left jamb, right jamb, head soffit)
    bm.faces.new((front[0][1], back[0][1], back[1][1], front[1][1])).material_index = 0
    bm.faces.new((back[0][2], front[0][2], front[1][2], back[1][2])).material_index = 0
    bm.faces.new((back[1][1], back[1][2], front[1][2], front[1][1])).material_index = 0

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    apply_architectural_bevel(bm, min(bevel, 0.008), segments=1, keep_x_ends_flush=hw)

    # Matching plinth on left/right jambs + continuous top crown trim + stone threshold step (Slot 0)
    for x0, x1 in ((-hw + 0.002, -open_hw - 0.006), (open_hw + 0.006, hw - 0.002)):
        pl = make_box_bmesh(x0, x1, -(hd + 0.014), hd + 0.014, 0.002, min(0.098, h * 0.055), mat_idx=0)
        apply_architectural_bevel(pl, 0.004, segments=1)
        merge_bmesh_with_material(bm, pl, mat_idx=0)

    crown = make_box_bmesh(-hw + 0.002, hw - 0.002, -(hd + 0.012), hd + 0.012, h - min(0.082, h * 0.048), h - 0.002, mat_idx=0)
    apply_architectural_bevel(crown, 0.005, segments=1, keep_x_ends_flush=hw - 0.002)
    merge_bmesh_with_material(bm, crown, mat_idx=0)

    threshold = make_box_bmesh(-open_hw - 0.04, open_hw + 0.04, -(hd + 0.032), hd + 0.032, 0.0, 0.052, mat_idx=0)
    apply_architectural_bevel(threshold, 0.006, segments=1)
    merge_bmesh_with_material(bm, threshold, mat_idx=0)

    # 2. Dark-anodized FrameMetal doorway casing, transom bar, awning hood & corrugated door leaf (Slot 1)
    ft = 0.044
    frame_hy = min(hd * 0.72, 0.100)
    jamb_hy = frame_hy * 0.92
    embed = 0.010

    door_metal_parts = [
        # Head rail
        make_box_bmesh(-open_hw - embed, open_hw + embed, -frame_hy, frame_hy, open_h - ft, open_h + embed, mat_idx=1),
        # Left & right vertical door jamb casings
        make_box_bmesh(-open_hw - embed, -open_hw + ft, -jamb_hy, jamb_hy, 0.045, open_h - ft + 0.006, mat_idx=1),
        make_box_bmesh(open_hw - ft, open_hw + embed, -jamb_hy, jamb_hy, 0.045, open_h - ft + 0.006, mat_idx=1),
        # Horizontal transom bar separating door leaf from upper glazed transom
        make_box_bmesh(-open_hw + ft - 0.008, open_hw - ft + 0.008, -(frame_hy * 0.80), frame_hy * 0.80, DOOR_TRANSOM_Z - 0.022, DOOR_TRANSOM_Z + 0.022, mat_idx=1),
        # Recessed architectural door leaf core
        make_box_bmesh(-open_hw + ft - 0.006, open_hw - ft + 0.006, -0.026, 0.026, 0.048, DOOR_TRANSOM_Z - 0.016, mat_idx=1),
    ]

    # 5 horizontal corrugated roll-up / architectural steel door slats on BOTH faces
    slat_z0 = 0.14
    slat_z1 = DOOR_TRANSOM_Z - 0.08
    for i in range(5):
        t0 = slat_z0 + (slat_z1 - slat_z0) * (i / 5.0) + 0.018
        t1 = slat_z0 + (slat_z1 - slat_z0) * ((i + 1) / 5.0) - 0.018
        door_metal_parts.append(
            make_box_bmesh(-open_hw + ft + 0.025, open_hw - ft - 0.025, -0.036, 0.036, t0, t1, mat_idx=1)
        )

    # Sleek steel push-bar handle on front exterior (-Y) face
    door_metal_parts.append(
        make_box_bmesh(open_hw - ft - 0.16, open_hw - ft - 0.125, -0.072, -0.030, 0.72, 1.06, mat_idx=1)
    )

    for part in door_metal_parts:
        apply_architectural_bevel(part, 0.003, segments=1)
        merge_bmesh_with_material(bm, part, mat_idx=1)

    # Projecting sloped architectural steel awning canopy over front doorway (-Y = Godot +Z!)
    awning_poly_yz = [
        (-hd - 0.24, open_h - 0.02),
        (-hd + 0.02, open_h - 0.02),
        (-hd + 0.02, open_h + 0.095),
        (-hd - 0.24, open_h + 0.035),
    ]
    awning = make_extruded_polygon_x(awning_poly_yz, -(open_hw + 0.12), open_hw + 0.12, mat_idx=1)
    apply_architectural_bevel(awning, 0.005, segments=1)
    merge_bmesh_with_material(bm, awning, mat_idx=1)

    # Two slim triangular canopy side support brackets
    bracket_poly_yz = [
        (-hd - 0.20, open_h - 0.01),
        (-hd + 0.01, open_h - 0.01),
        (-hd + 0.01, open_h - 0.18),
    ]
    for sx in (-1.0, 1.0):
        bx = sx * (open_hw + 0.065)
        br = make_extruded_polygon_x(bracket_poly_yz, bx - 0.014, bx + 0.014, mat_idx=1)
        merge_bmesh_with_material(bm, br, mat_idx=1)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_pillar_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    0.38x2.00x0.38m slender authentic architectural column with crisp chamfered fluting
    and sleek base/capital bearing collars (NO bloated Minecraft post!).
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    shaft_hw, shaft_hd = hw * 0.80, hd * 0.80
    mid_hw, mid_hd = hw * 0.90, hd * 0.90

    z_p1 = min(0.085, h * 0.05)
    z_p2 = min(0.145, h * 0.08)
    z_neck = min(0.190, h * 0.105)
    z_cap_flare = h - z_neck
    z_cap_mid = h - z_p2
    z_cap_top = h - z_p1

    bm = bmesh.new()
    flute_depth = min(0.016, shaft_hw * 0.11)
    flute_span = shaft_hw * 0.50

    spec_rings = [
        (0.0, hw, hd, 0.016, 0.0),
        (z_p1, hw, hd, 0.016, 0.0),
        (z_p1 + 0.012, mid_hw, mid_hd, 0.020, 0.0),
        (z_p2, mid_hw, mid_hd, 0.020, 0.0),
        (z_neck, shaft_hw, shaft_hd, 0.028, flute_depth),
        (z_cap_flare, shaft_hw, shaft_hd, 0.028, flute_depth),
        (z_cap_mid, mid_hw, mid_hd, 0.020, 0.0),
        (z_cap_top - 0.012, mid_hw, mid_hd, 0.020, 0.0),
        (z_cap_top, hw, hd, 0.016, 0.0),
        (h, hw, hd, 0.016, 0.0),
    ]
    rings = [
        make_fluted_column_ring(bm, z, rx, ry, ch, fd, flute_span)
        for (z, rx, ry, ch, fd) in spec_rings
    ]
    loft_rings_bmesh(rings, bm, mat_idx=0)
    apply_architectural_bevel(bm, min(bevel, 0.005), segments=1, angle_threshold_deg=35.0)
    return bm


def build_floor_slab_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x0.26x2.00m flush architectural concrete floor/roof deck (no mushroom overhang!):
      - Slot 0 (`OuterFacade`): flush 2.00m concrete perimeter cornice/coping & underside
        recessed structural waffle joist coffers.
      - Slot 1 (`RoofMembrane`): inset commercial weathered dark gravel/EPDM flat-roof deck
        panel (1.82x1.82m) framed cleanly by a 9cm concrete coping perimeter!
    """
    raw_w, h, raw_d = size
    # Flush 2.00m alignment even if catalog.json still has nominal 2.02m
    w = 2.00 if abs(raw_w - 2.02) < 0.03 else raw_w
    d = 2.00 if abs(raw_d - 2.02) < 0.03 else raw_d
    hw, hd = w * 0.5, d * 0.5
    top_plate_z0 = h * 0.36
    soffit_inset = 0.022

    # 1. Flush upper architectural concrete slab (Slot 0 = OuterFacade)
    bm = bmesh.new()
    spec_rings = [
        (top_plate_z0, hw - soffit_inset, hd - soffit_inset, 0.012),
        (top_plate_z0 + h * 0.16, hw, hd, 0.008),
        (h * 0.92, hw, hd, 0.008),
        (h - 0.004, hw - 0.006, hd - 0.006, 0.008),
    ]
    rings = [make_chamfered_square_ring(bm, z, rx, ry, ch) for (z, rx, ry, ch) in spec_rings]
    loft_rings_bmesh(rings, bm, mat_idx=0)

    # 2. Underside structural perimeter & cross-joist coffer ribs (Slot 0 = OuterFacade)
    rib_top = top_plate_z0 + 0.014
    rib_w = 0.12
    for cy in (-(hd - soffit_inset - rib_w * 0.5), 0.0, hd - soffit_inset - rib_w * 0.5):
        j = make_box_bmesh(-(hw - soffit_inset), hw - soffit_inset, cy - rib_w * 0.5, cy + rib_w * 0.5, 0.0, rib_top, mat_idx=0)
        apply_architectural_bevel(j, 0.005, segments=1)
        merge_bmesh_with_material(bm, j, mat_idx=0)

    for cx in (-(hw - soffit_inset - rib_w * 0.5), 0.0, hw - soffit_inset - rib_w * 0.5):
        j = make_box_bmesh(cx - rib_w * 0.48, cx + rib_w * 0.48, -(hd - soffit_inset - 0.004), hd - soffit_inset - 0.004, 0.002, rib_top - 0.002, mat_idx=0)
        apply_architectural_bevel(j, 0.005, segments=1)
        merge_bmesh_with_material(bm, j, mat_idx=0)

    # 3. Edge-to-edge weathered commercial dark gravel/EPDM flat-roof deck (Slot 1 = RoofMembrane)
    # 1.988x1.988m (hairline 6mm seam) so adjacent commercial roof slabs weld seamlessly without checkerboard borders!
    seam_inset = 0.006
    membrane = make_box_bmesh(
        -(hw - seam_inset), hw - seam_inset,
        -(hd - seam_inset), hd - seam_inset,
        h - 0.016, h,
        mat_idx=1,
    )
    apply_architectural_bevel(membrane, 0.002, segments=1)
    merge_bmesh_with_material(bm, membrane, mat_idx=1)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_road_deck_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.02x0.34x2.04m highway bridge roadway deck:
      - Slot 0 (`OuterFacade`): structural concrete box deck with chamfered soffit haunch
        & raised concrete sidewalk curbs along outer edges.
      - Slot 1 (`AsphaltRoad`): dark weathered asphalt driving surface spanning between curbs.
      - Slot 2 (`FrameMetal`): sleek tubular galvanized steel highway crash-guardrails
        with steel stanchion posts along both outer bridge edges!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    deck_z = h * 0.72         # 0.245m concrete structural deck
    asphalt_top = h * 0.84    # 0.286m weathered asphalt driving top
    curb_in_y = hd - 0.21     # 0.21m wide raised concrete curbs on both sides

    # 1. Structural concrete deck box with chamfered bridge haunch soffit (Slot 0 = OuterFacade)
    bm = bmesh.new()
    spec_rings = [
        (0.0, hw - 0.012, hd - 0.065, 0.014),
        (deck_z * 0.45, hw, hd, 0.010),
        (deck_z, hw, hd, 0.010),
    ]
    rings = [make_chamfered_square_ring(bm, z, rx, ry, ch) for (z, rx, ry, ch) in spec_rings]
    loft_rings_bmesh(rings, bm, mat_idx=0)

    # Raised concrete sidewalk curbs along outer edges (Slot 0 = OuterFacade)
    for sy in (-1.0, 1.0):
        y0 = curb_in_y if sy > 0 else -(hd - 0.004)
        y1 = (hd - 0.004) if sy > 0 else -curb_in_y
        curb = make_box_bmesh(-hw + 0.002, hw - 0.002, y0, y1, deck_z - 0.010, h, mat_idx=0)
        apply_architectural_bevel(curb, 0.008, segments=1, keep_x_ends_flush=hw - 0.002)
        merge_bmesh_with_material(bm, curb, mat_idx=0)

    # 2. Weathered dark asphalt highway surface (Slot 1 = AsphaltRoad)
    asphalt = make_box_bmesh(
        -hw + 0.001, hw - 0.001,
        -(curb_in_y + 0.008), curb_in_y + 0.008,
        deck_z - 0.012, asphalt_top,
        mat_idx=1,
    )
    merge_bmesh_with_material(bm, asphalt, mat_idx=1)

    # 3. Galvanized tubular steel highway crash-guardrails & stanchion posts (Slot 2 = FrameMetal)
    post_z0 = h - 0.012
    post_z1 = h + 0.24   # Sleek low-profile 0.58m highway bridge barrier rail
    rail_y = hd - 0.068
    for sy in (-1.0, 1.0):
        py = sy * rail_y
        # 3 steel I/box guardrail stanchion posts per 2m span
        for px in (-hw * 0.74, 0.0, hw * 0.74):
            post = make_box_bmesh(px - 0.022, px + 0.022, py - 0.024, py + 0.024, post_z0, post_z1, mat_idx=2)
            apply_architectural_bevel(post, 0.003, segments=1)
            merge_bmesh_with_material(bm, post, mat_idx=2)

        # Twin sleek horizontal tubular crash guardrails flush to X = ±hw (connect seamlessly!)
        inward_y = py - sy * 0.032
        for rz, rh in ((h + 0.11, 0.044), (h + 0.21, 0.032)):
            rail = make_box_bmesh(
                -hw, hw,
                inward_y - 0.018, inward_y + 0.018,
                rz - rh * 0.5, rz + rh * 0.5,
                mat_idx=2,
            )
            apply_architectural_bevel(rail, 0.004, segments=1, keep_x_ends_flush=hw)
            merge_bmesh_with_material(bm, rail, mat_idx=2)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_beam_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x0.34x0.32m slender bolted structural steel I-beam girder with flanges, recessed
    central web, 3 pairs of vertical stiffener ribs, flush end-connection plates, and bolts!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    plate_t = 0.022
    flange_h = h * 0.165
    fillet_h = h * 0.055
    web_hd = hd * 0.22

    poly_yz = [
        (-hd, 0.0), (hd, 0.0), (hd, flange_h),
        (web_hd, flange_h + fillet_h), (web_hd, h - flange_h - fillet_h),
        (hd, h - flange_h), (hd, h), (-hd, h),
        (-hd, h - flange_h), (-web_hd, h - flange_h - fillet_h),
        (-web_hd, flange_h + fillet_h), (-hd, flange_h),
    ]
    bm = make_extruded_polygon_x(poly_yz, -(hw - plate_t + 0.005), hw - plate_t + 0.005, mat_idx=0)
    apply_architectural_bevel(bm, min(bevel, 0.006), segments=1, angle_threshold_deg=32.0)

    for sx in (-1.0, 1.0):
        x0 = -hw if sx < 0 else (hw - plate_t)
        x1 = (-hw + plate_t) if sx < 0 else hw
        end_plate = make_box_bmesh(x0, x1, -hd + 0.002, hd - 0.002, 0.002, h - 0.002, mat_idx=0)
        apply_architectural_bevel(end_plate, 0.004, segments=1, keep_x_ends_flush=hw)
        merge_bmesh_with_material(bm, end_plate, mat_idx=0)

        bx = sx * (hw - plate_t - 0.055)
        for sy in (-1.0, 1.0):
            bolt_top = make_hex_bolt_head(
                Vector((bx, sy * (hd * 0.62), h)),
                Vector((0.0, 0.0, 1.0)),
                radius=0.017,
                height=0.012,
                mat_idx=0,
            )
            merge_bmesh_with_material(bm, bolt_top, mat_idx=0)

    rib_half_t = 0.014
    for rx in (-hw * 0.50, 0.0, hw * 0.50):
        for sy in (-1.0, 1.0):
            y0 = (web_hd - 0.006) if sy > 0 else -(hd - 0.010)
            y1 = (hd - 0.010) if sy > 0 else -(web_hd - 0.006)
            rib = make_box_bmesh(
                rx - rib_half_t, rx + rib_half_t,
                y0, y1,
                flange_h - 0.006, h - flange_h + 0.006,
                mat_idx=0,
            )
            apply_architectural_bevel(rib, 0.003, segments=1)
            merge_bmesh_with_material(bm, rib, mat_idx=0)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_sloped_roof_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x1.20x2.06m TRUE THIN-PROFILE (~0.17m thick) PITCHED ARCHITECTURAL ROOF SHELL!
      - Exact flush 2.00m X width (`X in [-1.00, +1.00]`), Godot `Z in [-1.00, +1.06]`
        (Blender `Y in [-1.06, +1.00]`), `Y_godot in [0.00, 1.20]` (~27-29 deg Craftsman pitch!).
      - Slot 1 (`RoofShingle`): upper sloped roofing plane, 6 crisp standing-seam ribs,
        and flush peak ridge cap flashing (renders as dark weathered charcoal-slate shingles!).
      - Slot 0 (`OuterFacade`): underside timber rafters, eaves soffit, front eaves fascia
        board, and subtle gable bargeboard edge trim!
    """
    raw_w, raw_h, raw_d = size
    # Enforce crisp Wave 7 flush roof bounds even if catalog.json still carries Wave 6 2.04/1.35/2.16
    w = 2.00 if abs(raw_w - 2.04) < 0.05 else raw_w
    h = 1.20 if abs(raw_h - 1.35) < 0.20 else raw_h
    d = 2.06 if abs(raw_d - 2.16) < 0.15 else raw_d

    hw = w * 0.5                 # 1.00m exact flush width!
    eave_y = -(d - 1.00)         # -1.06m in Blender (Godot +1.06m overhanging eave)
    ridge_y = 1.00               # +1.00m in Blender (Godot -1.00m flush gable peak!)
    eave_top_z = 0.135
    ridge_top_z = h - 0.052      # 1.148m (leaves crisp headroom for ridge cap flush at 1.20m)
    shell_vert_t = 0.175         # ~0.155m perpendicular thickness
    ridge_bot_z = ridge_top_z - shell_vert_t
    eave_seat_y = eave_y + 0.15

    # 1. Core thin-profile convex sloped roof shell
    poly_yz = [
        (eave_y, 0.0),
        (eave_seat_y, 0.0),
        (ridge_y, ridge_bot_z),
        (ridge_y, ridge_top_z),
        (eave_y, eave_top_z),
    ]
    bm = make_extruded_polygon_x(poly_yz, -hw, hw, mat_idx=0)
    apply_architectural_bevel(bm, min(bevel, 0.006), segments=1, keep_x_ends_flush=hw)

    # Compute exact top slope normal and assign Slot 1 (`RoofShingle`) cleanly across upper plane & top bevels!
    slope_dy = ridge_y - eave_y
    slope_dz = ridge_top_z - eave_top_z
    slope_n = Vector((0.0, -slope_dz, slope_dy)).normalized()
    for f in bm.faces:
        if f.normal.dot(slope_n) > 0.60:
            f.material_index = 1

    # 2. 6 crisp extruded standing-seam ribs in Slot 1 (`RoofShingle`)
    rib_half_w = 0.017
    rib_proud = 0.032
    rib_embed = 0.016
    p_eave = Vector((0.0, eave_y + 0.016, eave_top_z + (0.016 / slope_dy) * slope_dz))
    p_ridge = Vector((0.0, ridge_y - 0.022, ridge_top_z - (0.022 / slope_dy) * slope_dz))

    n_ribs = 6
    for i in range(n_ribs):
        tx = -hw + (w * (i + 0.5)) / n_ribs
        b0 = p_eave - slope_n * rib_embed
        t0 = p_eave + slope_n * rib_proud
        b1 = p_ridge - slope_n * rib_embed
        t1 = p_ridge + slope_n * rib_proud

        rib_bm = bmesh.new()
        v_e_bl = rib_bm.verts.new((tx - rib_half_w, b0.y, b0.z))
        v_e_br = rib_bm.verts.new((tx + rib_half_w, b0.y, b0.z))
        v_e_tr = rib_bm.verts.new((tx + rib_half_w * 0.58, t0.y, t0.z))
        v_e_tl = rib_bm.verts.new((tx - rib_half_w * 0.58, t0.y, t0.z))
        v_r_bl = rib_bm.verts.new((tx - rib_half_w, b1.y, b1.z))
        v_r_br = rib_bm.verts.new((tx + rib_half_w, b1.y, b1.z))
        v_r_tr = rib_bm.verts.new((tx + rib_half_w * 0.58, t1.y, t1.z))
        v_r_tl = rib_bm.verts.new((tx - rib_half_w * 0.58, t1.y, t1.z))

        for verts in (
            (v_e_bl, v_e_br, v_e_tr, v_e_tl), (v_r_bl, v_r_tl, v_r_tr, v_r_br),
            (v_e_bl, v_e_tl, v_r_tl, v_r_bl), (v_e_br, v_r_br, v_r_tr, v_e_tr),
            (v_e_tl, v_e_tr, v_r_tr, v_r_tl), (v_e_bl, v_r_bl, v_r_br, v_e_br),
        ):
            rib_bm.faces.new(verts).material_index = 1
        bmesh.ops.recalc_face_normals(rib_bm, faces=rib_bm.faces)
        merge_bmesh_with_material(bm, rib_bm, mat_idx=1)

    # 3. 5 Exposed underside architectural timber rafter tails in Slot 0 (`OuterFacade`)
    soffit_p0 = Vector((0.0, eave_seat_y + 0.04, 0.015))
    soffit_p1 = Vector((0.0, ridge_y - 0.04, ridge_bot_z - 0.015))
    soffit_dir = (soffit_p1 - soffit_p0).normalized()
    soffit_down = Vector((0.0, soffit_dir.z, -soffit_dir.y)).normalized()
    rafter_h = 0.078
    rafter_w = 0.056

    for rx in (-0.78, -0.39, 0.0, 0.39, 0.78):
        rp0 = Vector((rx, eave_y + 0.14, 0.068)) + soffit_down * (rafter_h * 0.25)
        rp1 = Vector((rx, ridge_y - 0.05, ridge_bot_z + 0.015)) + soffit_down * (rafter_h * 0.25)
        rafter = make_oriented_box_yz(rp0, rp1, width_x=rafter_w, thickness_perp=rafter_h, mat_idx=0)
        apply_architectural_bevel(rafter, 0.004, segments=1)
        merge_bmesh_with_material(bm, rafter, mat_idx=0)

    # 4. Flush edge-to-edge peak ridge cap flashing in Slot 1 (`RoofShingle`, flush x in [-1, +1] & ridge_y = +1.00m!)
    ridge_poly_yz = [
        (ridge_y - 0.12, ridge_top_z - 0.065),
        (ridge_y, ridge_top_z - 0.015),
        (ridge_y, h),
        (ridge_y - 0.052, h),
        (ridge_y - 0.12, ridge_top_z - 0.008),
    ]
    ridge_cap = make_extruded_polygon_x(ridge_poly_yz, -hw, hw, mat_idx=1)
    apply_architectural_bevel(ridge_cap, 0.004, segments=1, keep_x_ends_flush=hw)
    merge_bmesh_with_material(bm, ridge_cap, mat_idx=1)

    # 5. Front eaves fascia trim tucked strictly beneath the dark shingle drip lip (Slot 0 = OuterFacade)
    fascia = make_box_bmesh(
        -hw + 0.002, hw - 0.002,
        eave_y + 0.004, eave_y + 0.042,
        0.004, eave_top_z - 0.012,
        mat_idx=0,
    )
    apply_architectural_bevel(fascia, 0.004, segments=1, keep_x_ends_flush=hw - 0.002)
    merge_bmesh_with_material(bm, fascia, mat_idx=0)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_stairs_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x2.00x2.00m 8-step OPEN-STRINGER architectural staircase with:
      - Slot 0 (`OuterFacade`): twin sloped side structural stringer beams (open underneath!),
        8 individual crisp beveled treads + thin risers, and flush top/bottom landings.
      - Slot 1 (`FrameMetal`): slim dark-anodized tubular steel handrails & balusters on both sides!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    steps = 8
    step_run = d / steps
    step_rise = h / steps
    stringer_w = 0.088
    flight_hw = hw - stringer_w + 0.012  # Embed 1.2cm cleanly into side stringers

    bm = bmesh.new()

    # 1. Twin open-stringer sloped structural beams (Slot 0 = OuterFacade, open soffit underneath!)
    stringer_poly_yz = [
        (-hd, 0.0),
        (-hd + 0.34, 0.0),
        (hd, h - 0.24),
        (hd, h),
        (hd - 0.24, h),
        (-hd, step_rise + 0.08),
    ]
    for sx in (-1.0, 1.0):
        x0 = -hw if sx < 0 else (hw - stringer_w)
        x1 = (-hw + stringer_w) if sx < 0 else hw
        st = make_extruded_polygon_x(stringer_poly_yz, x0, x1, mat_idx=0)
        apply_architectural_bevel(st, 0.006, segments=1, keep_x_ends_flush=hw)
        merge_bmesh_with_material(bm, st, mat_idx=0)

    # 2. 8 Individual thick architectural treads with beveled nosings + recessed structural risers
    tread_t = 0.068
    riser_t = 0.042
    for i in range(steps):
        y0 = -hd + i * step_run
        y1 = y0 + step_run + (0.016 if i < steps - 1 else 0.0)  # Slight overhang nosing
        z_top = (i + 1) * step_rise
        z_bot = i * step_rise

        # Horizontal tread slab
        tread = make_box_bmesh(-flight_hw, flight_hw, y0 - 0.014, min(hd, y1), z_top - tread_t, z_top, mat_idx=0)
        apply_architectural_bevel(tread, 0.007, segments=1)
        merge_bmesh_with_material(bm, tread, mat_idx=0)

        # Vertical riser backing plate (distinct X width by 4mm -> zero coincident edges with tread)
        riser = make_box_bmesh(
            -(flight_hw - 0.004), flight_hw - 0.004,
            y0, y0 + riser_t,
            max(0.0, z_bot - 0.010), z_top - tread_t + 0.010,
            mat_idx=0,
        )
        merge_bmesh_with_material(bm, riser, mat_idx=0)

    # 3. Slim dark-anodized tubular steel handrails + vertical balusters on both stringers (Slot 1 = FrameMetal)
    rail_offset_z = 0.72  # Crisp architectural balustrade height while staying cleanly below top Z=2.0 at landing
    for sx in (-1.0, 1.0):
        rx = sx * (hw - stringer_w * 0.50)
        p_bot = Vector((rx, -hd + 0.06, min(h - 0.04, step_rise + rail_offset_z)))
        p_mid = Vector((rx, hd - 0.56, h - 0.04))
        p_top = Vector((rx, hd - 0.04, h - 0.04))

        # Top handrail sloped + horizontal landing return
        hr1 = make_cylinder_segment(p_bot, p_mid, radius=0.020, segments=10, mat_idx=1)
        merge_bmesh_with_material(bm, hr1, mat_idx=1)
        hr2 = make_cylinder_segment(p_mid, p_top, radius=0.019, segments=10, mat_idx=1)
        merge_bmesh_with_material(bm, hr2, mat_idx=1)

        # Mid horizontal guard bar
        mr = make_cylinder_segment(
            p_bot - Vector((0.0, 0.0, 0.30)),
            p_mid - Vector((0.0, 0.0, 0.30)),
            radius=0.012,
            segments=8,
            mat_idx=1,
        )
        merge_bmesh_with_material(bm, mr, mat_idx=1)

        # 4 slim vertical steel stanchion posts seated into stringer top
        for k in range(4):
            t = k / 3.0
            py = (-hd + 0.09) * (1.0 - t) + (hd - 0.12) * t
            z_stringer = min(h - 0.05, step_rise + 0.06 + (h - step_rise - 0.06) * t)
            z_rail_top = min(h - 0.04, step_rise + rail_offset_z + (h - step_rise - rail_offset_z) * min(1.0, t * 1.25))
            if z_rail_top - z_stringer > 0.08:
                post = make_cylinder_segment(
                    Vector((rx, py, z_stringer - 0.02)),
                    Vector((rx, py, z_rail_top)),
                    radius=0.014,
                    segments=8,
                    mat_idx=1,
                )
                merge_bmesh_with_material(bm, post, mat_idx=1)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_support_brace_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x2.00x0.28m slender flanged diagonal structural brace with riveted gusset plates!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    chord_h = h * 0.11       # Sleek 0.22m top chord
    post_w = w * 0.105       # Sleek 0.21m vertical end posts
    flange_y = hd * 0.88
    web_y = hd * 0.32
    plate_t = 0.022

    bm = bmesh.new()

    # 1. Slender flanged top chord I-beam
    tf = chord_h * 0.22
    top_poly_yz = [
        (-flange_y, h - chord_h), (flange_y, h - chord_h), (flange_y, h - chord_h + tf),
        (web_y, h - chord_h + tf + 0.014), (web_y, h - tf - 0.014), (flange_y, h - tf),
        (flange_y, h), (-flange_y, h), (-flange_y, h - tf),
        (-web_y, h - tf - 0.014), (-web_y, h - chord_h + tf + 0.014), (-flange_y, h - chord_h + tf),
    ]
    top_chord = make_extruded_polygon_x(top_poly_yz, -(hw - plate_t + 0.006), hw - plate_t + 0.006, mat_idx=0)
    apply_architectural_bevel(top_chord, 0.005, segments=1)
    merge_bmesh_with_material(bm, top_chord, mat_idx=0)

    # 2. Slender vertical end-post columns + riveted end plates
    for sx in (-1.0, 1.0):
        px0 = -hw if sx < 0 else (hw - plate_t)
        px1 = (-hw + plate_t) if sx < 0 else hw
        end_plate = make_box_bmesh(px0, px1, -hd + 0.003, hd - 0.003, 0.003, h - 0.003, mat_idx=0)
        apply_architectural_bevel(end_plate, 0.004, segments=1, keep_x_ends_flush=hw)
        merge_bmesh_with_material(bm, end_plate, mat_idx=0)

        bx0 = (-hw + plate_t - 0.005) if sx < 0 else (hw - post_w - 0.02)
        bx1 = (-hw + post_w + 0.02) if sx < 0 else (hw - plate_t + 0.005)
        base_shoe = make_box_bmesh(bx0, bx1, -hd + 0.003, hd - 0.003, 0.0, 0.036, mat_idx=0)
        apply_architectural_bevel(base_shoe, 0.004, segments=1)
        merge_bmesh_with_material(bm, base_shoe, mat_idx=0)

        pw_x0 = (-hw + plate_t - 0.005) if sx < 0 else (hw - post_w + 0.028)
        pw_x1 = (-hw + post_w - 0.028) if sx < 0 else (hw - plate_t + 0.005)
        merge_bmesh_with_material(bm, make_box_bmesh(pw_x0, pw_x1, -web_y, web_y, 0.030, h - chord_h + 0.012, mat_idx=0), mat_idx=0)

        if_x0 = (-hw + post_w - 0.036) if sx < 0 else (hw - post_w)
        if_x1 = (-hw + post_w) if sx < 0 else (hw - post_w + 0.036)
        inner_fl = make_box_bmesh(if_x0, if_x1, -flange_y, flange_y, 0.030, h - chord_h + 0.012, mat_idx=0)
        apply_architectural_bevel(inner_fl, 0.004, segments=1)
        merge_bmesh_with_material(bm, inner_fl, mat_idx=0)

    # 3. Slender 45° diagonal flanged I-struts
    strut_z0 = h * 0.36
    strut_z1 = h - chord_h + 0.035
    crown_x = w * 0.05
    for sx in (-1.0, 1.0):
        p_knee = Vector((sx * (hw - post_w + 0.03), 0.0, strut_z0))
        p_crown = Vector((sx * crown_x, 0.0, strut_z1))
        axis = (p_crown - p_knee).normalized()
        perp = Vector((-axis.z, 0.0, axis.x))

        merge_bmesh_with_material(bm, make_oriented_box(p_knee, p_crown, width_y=web_y * 2.0, thickness_perp=0.115, mat_idx=0), mat_idx=0)
        for side_sign in (-1.0, 1.0):
            off = perp * (side_sign * 0.068)
            d_fl = make_oriented_box(p_knee + off, p_crown + off, width_y=flange_y * 1.90, thickness_perp=0.032, mat_idx=0)
            apply_architectural_bevel(d_fl, 0.003, segments=1)
            merge_bmesh_with_material(bm, d_fl, mat_idx=0)

    # 4. Riveted steel gusset plates at crown & lower knees
    gusset_y = hd
    gusset_t = 0.018
    crown_xz = [(-0.28, h - chord_h + 0.04), (0.28, h - chord_h + 0.04), (0.18, h - chord_h - 0.19), (-0.18, h - chord_h - 0.19)]
    for sy in (-1.0, 1.0):
        y0 = (gusset_y - gusset_t) if sy > 0 else -gusset_y
        y1 = gusset_y if sy > 0 else -(gusset_y - gusset_t)
        gp = make_extruded_polygon_y(crown_xz, y0, y1, mat_idx=0)
        apply_architectural_bevel(gp, 0.003, segments=1)
        merge_bmesh_with_material(bm, gp, mat_idx=0)
        for rx in (-0.14, 0.0, 0.14):
            riv = make_hex_bolt_head(Vector((rx, sy * gusset_y, h - chord_h - 0.08)), Vector((0.0, sy, 0.0)), 0.015, 0.010, mat_idx=0)
            merge_bmesh_with_material(bm, riv, mat_idx=0)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_truss_span_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    2.00x2.00x0.34m authentic slender multi-member Steel Warren Lattice Bridge Truss!
      - Crisp top & bottom flanged/box steel chords (0.18m deep)
      - Slender vertical end-posts + center vertical strut
      - Thin diagonal X-laced Warren lattice web members (airy open silhouette!)
      - Riveted steel gusset plates at all 6 truss nodes + raised hex rivets!
    """
    w, h, d = size
    hw, hd = w * 0.5, d * 0.5
    chord_h = 0.175
    flange_y = hd * 0.86   # 0.146m
    web_y = hd * 0.34      # 0.058m
    plate_t = 0.022

    bm = bmesh.new()

    # 1. Bottom & Top Steel Flanged Box Chords (Z = 0..chord_h and Z = h-chord_h..h)
    def add_chord(z0: float, z1: float) -> None:
        tf = (z1 - z0) * 0.24
        poly_yz = [
            (-flange_y, z0), (flange_y, z0), (flange_y, z0 + tf),
            (web_y, z0 + tf + 0.012), (web_y, z1 - tf - 0.012), (flange_y, z1 - tf),
            (flange_y, z1), (-flange_y, z1), (-flange_y, z1 - tf),
            (-web_y, z1 - tf - 0.012), (-web_y, z0 + tf + 0.012), (-flange_y, z0 + tf),
        ]
        ch = make_extruded_polygon_x(poly_yz, -hw, hw, mat_idx=0)
        apply_architectural_bevel(ch, 0.005, segments=1, keep_x_ends_flush=hw)
        merge_bmesh_with_material(bm, ch, mat_idx=0)

    add_chord(0.0, chord_h)
    add_chord(h - chord_h, h)

    # 2. Slender Vertical End Posts (flush at X = ±hw) & Center Vertical Web Post
    for sx in (-1.0, 1.0):
        px0 = -hw if sx < 0 else (hw - 0.115)
        px1 = (-hw + 0.115) if sx < 0 else hw
        # Recessed post core
        post = make_box_bmesh(px0, px1, -(flange_y * 0.82), flange_y * 0.82, chord_h - 0.010, h - chord_h + 0.010, mat_idx=0)
        apply_architectural_bevel(post, 0.004, segments=1, keep_x_ends_flush=hw)
        merge_bmesh_with_material(bm, post, mat_idx=0)

    # Slim center vertical strut (X in [-0.048, +0.048])
    mid_post = make_box_bmesh(-0.048, 0.048, -(flange_y * 0.72), flange_y * 0.72, chord_h - 0.010, h - chord_h + 0.010, mat_idx=0)
    apply_architectural_bevel(mid_post, 0.004, segments=1)
    merge_bmesh_with_material(bm, mid_post, mat_idx=0)

    # 3. Thin Diagonal X-Laced Warren Web Members (distinct Y widths so X crossings have ZERO coincident edges!)
    z_lo = chord_h * 0.72
    z_hi = h - chord_h * 0.72
    x_l = -(hw - 0.06)
    x_r = hw - 0.06

    # Primary Warren inverted-V diagonals (left-bot -> top-mid -> right-bot)
    primary_diags = [
        (Vector((x_l, 0.0, z_lo)), Vector((0.0, 0.0, z_hi))),
        (Vector((0.0, 0.0, z_hi)), Vector((x_r, 0.0, z_lo))),
    ]
    for p0, p1 in primary_diags:
        bar = make_oriented_box(p0, p1, width_y=flange_y * 1.38, thickness_perp=0.088, mat_idx=0)
        apply_architectural_bevel(bar, 0.004, segments=1)
        merge_bmesh_with_material(bm, bar, mat_idx=0)

    # Secondary counter-diagonal X-lacing (left-top -> bot-mid -> right-top, thinner Y depth!)
    counter_diags = [
        (Vector((x_l, 0.0, z_hi)), Vector((0.0, 0.0, z_lo))),
        (Vector((0.0, 0.0, z_lo)), Vector((x_r, 0.0, z_hi))),
    ]
    for p0, p1 in counter_diags:
        bar = make_oriented_box(p0, p1, width_y=flange_y * 0.92, thickness_perp=0.064, mat_idx=0)
        apply_architectural_bevel(bar, 0.003, segments=1)
        merge_bmesh_with_material(bm, bar, mat_idx=0)

    # 4. Riveted Steel Gusset Plates at all 6 truss nodes (front & back, proud at Y = ±hd)
    gusset_t = 0.018
    node_gussets = [
        (-hw + 0.012, -hw + 0.25, 0.02, chord_h + 0.16),          # Bottom-left
        (hw - 0.25, hw - 0.012, 0.02, chord_h + 0.16),            # Bottom-right
        (-hw + 0.012, -hw + 0.25, h - chord_h - 0.16, h - 0.02),  # Top-left
        (hw - 0.25, hw - 0.012, h - chord_h - 0.16, h - 0.02),    # Top-right
        (-0.22, 0.22, 0.02, chord_h + 0.18),                      # Bottom-center
        (-0.22, 0.22, h - chord_h - 0.18, h - 0.02),              # Top-center
    ]
    for gx0, gx1, gz0, gz1 in node_gussets:
        cx = (gx0 + gx1) * 0.5
        cz = (gz0 + gz1) * 0.5
        for sy in (-1.0, 1.0):
            y0 = (hd - gusset_t) if sy > 0 else -hd
            y1 = hd if sy > 0 else -(hd - gusset_t)
            gp = make_box_bmesh(gx0, gx1, y0, y1, gz0, gz1, mat_idx=0)
            apply_architectural_bevel(gp, 0.003, segments=1)
            merge_bmesh_with_material(bm, gp, mat_idx=0)
            for dx in (-0.055, 0.055):
                riv = make_hex_bolt_head(Vector((cx + dx, sy * hd, cz)), Vector((0.0, sy, 0.0)), 0.014, 0.010, mat_idx=0)
                merge_bmesh_with_material(bm, riv, mat_idx=0)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_rooftop_hvac_intact(size: Sequence[float], bevel: float) -> bmesh.types.BMesh:
    """
    1.85x1.35x1.85m detailed rooftop industrial mechanical assembly:
      - Slot 0 (`OuterFacade`): steel skid rails, twin louvered sheet-metal HVAC chiller
        cabinets, galvanized air duct trunk + 90-degree roof plenum elbow.
      - Slot 1 (`FrameMetal`): twin circular recessed exhaust fan shrouds with central hubs
        & 4 pitched fan blades, cylindrical exhaust vent stack with rain hood, and slim
        communications antenna mast with dipole crossbars!
    """
    w, h, d = size
    sx = w / 1.85
    sy = d / 1.85
    sz = h / 1.35

    bm = bmesh.new()

    # 1. Steel curb skid rails supporting HVAC units off the concrete roof deck (Slot 0)
    for ry in (-0.58 * sy, 0.28 * sy):
        skid = make_box_bmesh(-0.88 * sx, 0.88 * sx, ry - 0.055 * sy, ry + 0.055 * sy, 0.0, 0.095 * sz, mat_idx=0)
        apply_architectural_bevel(skid, 0.005, segments=1)
        merge_bmesh_with_material(bm, skid, mat_idx=0)

    # 2. Main Sheet-Metal HVAC Chiller Cabinet (left) + recessed intake louvers (Slot 0)
    c1_x0, c1_x1 = -0.84 * sx, 0.14 * sx
    c1_y0, c1_y1 = -0.72 * sy, 0.42 * sy
    c1_z0, c1_z1 = 0.090 * sz, 0.86 * sz
    cab1 = make_box_bmesh(c1_x0, c1_x1, c1_y0, c1_y1, c1_z0, c1_z1, mat_idx=0)
    apply_architectural_bevel(cab1, 0.012, segments=1)
    merge_bmesh_with_material(bm, cab1, mat_idx=0)

    # Top sheet-metal overhang weather cap lid on main chiller
    lid1 = make_box_bmesh(c1_x0 - 0.025, c1_x1 + 0.025, c1_y0 - 0.025, c1_y1 + 0.025, c1_z1 - 0.015, c1_z1 + 0.032, mat_idx=0)
    apply_architectural_bevel(lid1, 0.006, segments=1)
    merge_bmesh_with_material(bm, lid1, mat_idx=0)

    # 4 crisp horizontal louver fin slats protruding slightly from front (-Y) face of main chiller
    for i in range(4):
        lz = (0.24 + i * 0.135) * sz
        louver = make_box_bmesh(c1_x0 + 0.10, c1_x1 - 0.10, c1_y0 - 0.032, c1_y0 + 0.012, lz, lz + 0.042 * sz, mat_idx=1)
        apply_architectural_bevel(louver, 0.003, segments=1)
        merge_bmesh_with_material(bm, louver, mat_idx=1)

    # 3. Secondary Air-Handler Cabinet (right) (Slot 0)
    c2_x0, c2_x1 = 0.28 * sx, 0.86 * sx
    c2_y0, c2_y1 = -0.62 * sy, 0.26 * sy
    c2_z0, c2_z1 = 0.090 * sz, 0.68 * sz
    cab2 = make_box_bmesh(c2_x0, c2_x1, c2_y0, c2_y1, c2_z0, c2_z1, mat_idx=0)
    apply_architectural_bevel(cab2, 0.010, segments=1)
    merge_bmesh_with_material(bm, cab2, mat_idx=0)

    # Front service louver grille on secondary unit
    for i in range(3):
        lz = (0.20 + i * 0.13) * sz
        l2 = make_box_bmesh(c2_x0 + 0.08, c2_x1 - 0.08, c2_y0 - 0.026, c2_y0 + 0.010, lz, lz + 0.036 * sz, mat_idx=1)
        merge_bmesh_with_material(bm, l2, mat_idx=1)

    # 4. Galvanized Rectangular Air Duct Bridge + 90-Degree Elbow into Roof Plenum (Slot 0)
    duct_h = make_box_bmesh(c1_x1 - 0.03, c2_x0 + 0.03, -0.32 * sy, 0.06 * sy, 0.30 * sz, 0.56 * sz, mat_idx=0)
    apply_architectural_bevel(duct_h, 0.008, segments=1)
    merge_bmesh_with_material(bm, duct_h, mat_idx=0)

    # Rear galvanized supply duct elbow turning down into roof deck (+Y rear side)
    duct_back = make_box_bmesh(-0.48 * sx, -0.08 * sx, c1_y1 - 0.03, 0.78 * sy, 0.34 * sz, 0.64 * sz, mat_idx=0)
    apply_architectural_bevel(duct_back, 0.008, segments=1)
    merge_bmesh_with_material(bm, duct_back, mat_idx=0)

    duct_drop = make_box_bmesh(-0.46 * sx, -0.10 * sx, 0.52 * sy, 0.76 * sy, 0.0, 0.36 * sz, mat_idx=0)
    apply_architectural_bevel(duct_drop, 0.007, segments=1)
    merge_bmesh_with_material(bm, duct_drop, mat_idx=0)

    # 5. Twin Circular Recessed Exhaust Fan Shrouds + Hubs + Pitched Blades on Main Chiller (Slot 1 = FrameMetal)
    fan_z = c1_z1 + 0.024
    fan_r = 0.21 * min(sx, sy)
    for fx in (-0.58 * sx, -0.12 * sx):
        fy = -0.15 * sy
        shroud = make_hollow_cylinder_ring(Vector((fx, fy, fan_z)), fan_r, fan_r * 0.80, 0.14 * sz, segments=16, mat_idx=1)
        merge_bmesh_with_material(bm, shroud, mat_idx=1)
        # Central dark motor hub
        hub = make_cylinder_segment(Vector((fx, fy, fan_z - 0.01)), Vector((fx, fy, fan_z + 0.11 * sz)), fan_r * 0.26, segments=12, mat_idx=1)
        merge_bmesh_with_material(bm, hub, mat_idx=1)
        # 4 radial fan blades inside shroud
        for b_idx in range(4):
            ang = b_idx * (math.pi * 0.5) + 0.35
            bp0 = Vector((fx, fy, fan_z + 0.065 * sz))
            bp1 = Vector((fx + math.cos(ang) * fan_r * 0.76, fy + math.sin(ang) * fan_r * 0.76, fan_z + 0.078 * sz))
            blade = make_cylinder_segment(bp0, bp1, radius=0.016, segments=6, mat_idx=1)
            merge_bmesh_with_material(bm, blade, mat_idx=1)

    # 6. Cylindrical Exhaust Vent Stack Pipe + Rain Hood Cap (rear-right, Slot 1 = FrameMetal)
    vx, vy = 0.54 * sx, 0.56 * sy
    vent_flange = make_cylinder_segment(Vector((vx, vy, 0.0)), Vector((vx, vy, 0.08 * sz)), 0.155 * sx, segments=14, mat_idx=1)
    merge_bmesh_with_material(bm, vent_flange, mat_idx=1)
    vent_pipe = make_cylinder_segment(Vector((vx, vy, 0.07 * sz)), Vector((vx, vy, 1.12 * sz)), 0.098 * sx, segments=14, mat_idx=1)
    merge_bmesh_with_material(bm, vent_pipe, mat_idx=1)
    # Conical rain hood cap supported above vent pipe
    hood = make_lathed_bmesh(
        [(0.165 * sx, 1.15 * sz), (0.165 * sx, 1.175 * sz), (0.04 * sx, 1.24 * sz)],
        segments=14,
        cap_bottom=True,
        cap_top=True,
        mat_idx=1,
    )
    bmesh.ops.translate(hood, verts=hood.verts, vec=Vector((vx, vy, 0.0)))
    merge_bmesh_with_material(bm, hood, mat_idx=1)
    for k in range(3):
        ang = (2.0 * math.pi * k) / 3.0
        sp = Vector((vx + math.cos(ang) * 0.082 * sx, vy + math.sin(ang) * 0.082 * sy, 1.09 * sz))
        st = make_cylinder_segment(sp, sp + Vector((0.0, 0.0, 0.08 * sz)), 0.010, segments=6, mat_idx=1)
        merge_bmesh_with_material(bm, st, mat_idx=1)

    # 7. Slim Communications / Radio Antenna Mast with Twin Dipole Crossbars (rear-left, Slot 1)
    ax, ay = -0.68 * sx, 0.64 * sy
    mast_base = make_cylinder_segment(Vector((ax, ay, 0.0)), Vector((ax, ay, 0.12 * sz)), 0.075, segments=10, mat_idx=1)
    merge_bmesh_with_material(bm, mast_base, mat_idx=1)
    mast_pole = make_cylinder_segment(Vector((ax, ay, 0.10 * sz)), Vector((ax, ay, h)), 0.022, segments=10, mat_idx=1)
    merge_bmesh_with_material(bm, mast_pole, mat_idx=1)
    for cz, span in ((h * 0.80, 0.24), (h * 0.91, 0.16)):
        crossbar = make_cylinder_segment(Vector((ax - span, ay, cz)), Vector((ax + span, ay, cz)), 0.011, segments=8, mat_idx=1)
        merge_bmesh_with_material(bm, crossbar, mat_idx=1)

    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


def build_glass_pane_bmesh(pane_w: float, pane_h: float, pane_d: float) -> bmesh.types.BMesh:
    bm = make_box_bmesh(-pane_w * 0.5, pane_w * 0.5, -pane_d * 0.5, pane_d * 0.5, 0.0, pane_h, mat_idx=0)
    apply_architectural_bevel(bm, 0.0025, segments=1)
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
        (r_body * 0.94, 0.0), (r_chime, 0.008), (r_chime, h * 0.042),
        (r_body, h * 0.062), (r_body, h * 0.300),
        (r_rib, h * 0.320), (r_rib, h * 0.362), (r_body, h * 0.382),
        (r_body, h * 0.618), (r_rib, h * 0.638), (r_rib, h * 0.680),
        (r_body, h * 0.700), (r_body, h * 0.938),
        (r_chime, h * 0.958), (r_chime, h * 0.992),
        (r_body * 0.96, h), (r_body * 0.90, h), (r_body * 0.88, h * 0.968),
    ]
    bm = make_lathed_bmesh(profile, segments=24, cap_bottom=True, cap_top=True, mat_idx=0)
    bung = make_lathed_bmesh(
        [(r * 0.14, h * 0.960), (r * 0.14, h * 0.992), (r * 0.11, h * 1.000)],
        segments=12, cap_bottom=True, cap_top=True, mat_idx=0,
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

    profile: List[Tuple[float, float]] = [(r_shell * 0.80, 0.0), (r_shell * 0.84, 0.012), (r_shell * 0.76, z_foot_top)]
    for i in range(1, 6):
        ang = (i / 5.0) * (math.pi * 0.5)
        profile.append((r_shell * (0.74 + 0.26 * math.sin(ang)), z_bot_dome0 + (z_cyl0 - z_bot_dome0) * (1.0 - math.cos(ang))))

    z_mid = (z_cyl0 + z_cyl1) * 0.5
    profile.extend([
        (r, z_cyl0 + 0.015), (r_shell, z_cyl0 + 0.045),
        (r_shell, z_mid - 0.025), (r, z_mid), (r_shell, z_mid + 0.025),
        (r_shell, z_cyl1 - 0.045), (r, z_cyl1 - 0.015), (r_shell, z_cyl1),
    ])

    for i in range(1, 6):
        ang = (i / 5.0) * (math.pi * 0.5)
        profile.append((r_shell * (0.24 + 0.76 * math.cos(ang)), z_cyl1 + (z_top_dome1 - z_cyl1) * math.sin(ang)))

    profile.extend([
        (r_shell * 0.24, z_top_dome1 + h * 0.03), (r_shell * 0.14, z_top_dome1 + h * 0.04),
        (r_shell * 0.14, z_valve_top), (r_shell * 0.26, z_valve_top + h * 0.008),
        (r_shell * 0.26, h), (r_shell * 0.21, h),
    ])

    bm = make_lathed_bmesh(profile, segments=24, cap_bottom=True, cap_top=True, mat_idx=0)
    add_torus_loop_to_bmesh(
        bm,
        center=Vector((0.0, 0.0, z_top_dome1 + h * 0.022)),
        major_rx=r_shell * 0.42, major_rz=h * 0.065, minor_r=r_shell * 0.048,
        major_segs=16, minor_segs=8, mat_idx=0,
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
    add_torus_loop_to_bmesh(
        bm,
        center=Vector((0.0, 0.0, ring_center_z)),
        major_rx=half_w * 0.22, major_rz=ring_rz, minor_r=minor_r,
        major_segs=18, minor_segs=8, mat_idx=0,
    )
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return bm


# ==============================================================================
# Convex Sub-Part Decomposition for All 13 Pieces (Internal Seams Pre-Tagged!)
# ==============================================================================

def _tag_faces_matching_normal(bm: bmesh.types.BMesh, normal: Vector, plane_val: float, mat_idx: int, tol: float = 0.014) -> None:
    n = normal.normalized()
    for f in bm.faces:
        if f.normal.dot(n) > 0.94:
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
    b = min(bevel, 0.010)

    if piece_id == "wall":
        bm = make_box_bmesh(-hw, hw, -hd, hd, 0.0, h, mat_idx=0)
        apply_architectural_bevel(bm, b, segments=1)
        return [bm]

    if piece_id == "floor_slab":
        # Strictly convex flush 2.00x0.26x2.00m slab with TOP face tagged RoofMembrane (slot 3)!
        fw = 2.00 if abs(w - 2.02) < 0.03 else w
        fd = 2.00 if abs(d - 2.02) < 0.03 else d
        fhw, fhd = fw * 0.5, fd * 0.5
        bm = bmesh.new()
        spec_rings = [
            (0.0, fhw - 0.022, fhd - 0.022, 0.012),
            (h * 0.32, fhw, fhd, 0.008),
            (h * 0.90, fhw, fhd, 0.008),
            (h, fhw - 0.006, fhd - 0.006, 0.008),
        ]
        rings = [make_chamfered_square_ring(bm, z, rx, ry, ch) for (z, rx, ry, ch) in spec_rings]
        loft_rings_bmesh(rings, bm, mat_idx=0)
        for f in bm.faces:
            if f.normal.z > 0.90:
                f.material_index = 3
        return [bm]

    if piece_id == "road_deck":
        # Strictly convex highway deck slab with TOP face tagged as AsphaltRoad (slot 3)!
        bm = bmesh.new()
        spec_rings = [
            (0.0, hw - 0.014, hd - 0.055, 0.014),
            (h * 0.36, hw, hd, 0.010),
            (h * 0.88, hw, hd, 0.010),
            (h, hw - 0.010, hd - 0.010, 0.010),
        ]
        rings = [make_chamfered_square_ring(bm, z, rx, ry, ch) for (z, rx, ry, ch) in spec_rings]
        loft_rings_bmesh(rings, bm, mat_idx=0)
        for f in bm.faces:
            if f.normal.z > 0.90:
                f.material_index = 3
        return [bm]

    if piece_id == "sloped_roof":
        # Strictly convex flush 2.00x1.20x2.06m THIN-PROFILE pitched roof shell with RoofShingle (slot 2) on top!
        rw = 2.00 if abs(w - 2.04) < 0.05 else w
        rh = 1.20 if abs(h - 1.35) < 0.20 else h
        rd = 2.06 if abs(d - 2.16) < 0.15 else d
        rhw = rw * 0.5
        eave_y = -(rd - 1.00)
        ridge_y = 1.00
        eave_top_z = 0.135
        ridge_top_z = rh - 0.052
        ridge_bot_z = ridge_top_z - 0.175
        eave_seat_y = eave_y + 0.15
        poly_yz = [
            (eave_y, 0.0), (eave_seat_y, 0.0),
            (ridge_y, ridge_bot_z), (ridge_y, ridge_top_z), (eave_y, eave_top_z),
        ]
        bm = make_extruded_polygon_x(poly_yz, -rhw, rhw, mat_idx=0)
        apply_architectural_bevel(bm, min(b, 0.006), segments=1)
        slope_n = Vector((0.0, -(ridge_top_z - eave_top_z), ridge_y - eave_y)).normalized()
        for f in bm.faces:
            if f.normal.dot(slope_n) > 0.60:
                f.material_index = 2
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
            apply_architectural_bevel(p, min(b, 0.008), segments=1)

        _tag_faces_matching_normal(p_sill, Vector((0, 0, 1)), sill - gap, 1)
        _tag_faces_matching_normal(p_lintel, Vector((0, 0, -1)), -(lintel_y + gap), 1)
        _tag_faces_matching_normal(p_left, Vector((0, 0, -1)), -(sill + gap), 1)
        _tag_faces_matching_normal(p_left, Vector((0, 0, 1)), lintel_y - gap, 1)
        _tag_faces_matching_normal(p_right, Vector((0, 0, -1)), -(sill + gap), 1)
        _tag_faces_matching_normal(p_right, Vector((0, 0, 1)), lintel_y - gap, 1)
        return [p_sill, p_lintel, p_left, p_right]

    if piece_id == "curtain_wall":
        sp_h = min(CURTAIN_SPANDREL_H, h * 0.20)
        mw = max(CURTAIN_MULLION_W, 0.052)
        p_spandrel = make_box_bmesh(-hw, hw, -hd, hd, 0.0, sp_h - gap, mat_idx=0)
        p_top = make_box_bmesh(-hw, hw, -hd * 0.85, hd * 0.85, h - 0.065 + gap, h, mat_idx=0)
        p_left = make_box_bmesh(-hw, -hw + mw, -hd * 0.85, hd * 0.85, sp_h + gap, h - 0.065 - gap, mat_idx=0)
        p_right = make_box_bmesh(hw - mw, hw, -hd * 0.85, hd * 0.85, sp_h + gap, h - 0.065 - gap, mat_idx=0)
        for p in (p_spandrel, p_top, p_left, p_right):
            apply_architectural_bevel(p, 0.004, segments=1)
        _tag_faces_matching_normal(p_spandrel, Vector((0, 0, 1)), sp_h - gap, 1)
        _tag_faces_matching_normal(p_top, Vector((0, 0, -1)), -(h - 0.065 + gap), 1)
        _tag_faces_matching_normal(p_left, Vector((0, 0, -1)), -(sp_h + gap), 1)
        _tag_faces_matching_normal(p_right, Vector((0, 0, -1)), -(sp_h + gap), 1)
        return [p_spandrel, p_top, p_left, p_right]

    if piece_id == "door_wall":
        open_hw = min(DOOR_OPEN_HALF_W, w * 0.34)
        open_h = min(DOOR_OPEN_H, h - 0.14)
        p_left = make_box_bmesh(-hw, -open_hw, -hd, hd, 0.0, open_h - gap, mat_idx=0)
        p_right = make_box_bmesh(open_hw, hw, -hd, hd, 0.0, open_h - gap, mat_idx=0)
        p_head = make_box_bmesh(-hw, hw, -hd, hd, open_h + gap, h, mat_idx=0)
        for p in (p_left, p_right, p_head):
            apply_architectural_bevel(p, min(b, 0.008), segments=1)
        _tag_faces_matching_normal(p_left, Vector((0, 0, 1)), open_h - gap, 1)
        _tag_faces_matching_normal(p_right, Vector((0, 0, 1)), open_h - gap, 1)
        _tag_faces_matching_normal(p_head, Vector((0, 0, -1)), -(open_h + gap), 1)
        return [p_left, p_right, p_head]

    if piece_id == "pillar":
        shaft_scale = 0.80
        plinth_h = min(0.09, h * 0.06)
        neck_h = min(0.18, h * 0.10)
        cap_flare_z = h - neck_h
        cap_top_z = h - plinth_h

        p_base = bmesh.new()
        loft_rings_bmesh([
            make_chamfered_square_ring(p_base, 0.0, hw, hd, 0.016),
            make_chamfered_square_ring(p_base, plinth_h, hw, hd, 0.016),
            make_chamfered_square_ring(p_base, neck_h - gap, hw * shaft_scale, hd * shaft_scale, 0.026),
        ], p_base, mat_idx=0)
        _tag_faces_matching_normal(p_base, Vector((0, 0, 1)), neck_h - gap, 1)

        p_shaft = bmesh.new()
        loft_rings_bmesh([
            make_chamfered_square_ring(p_shaft, neck_h + gap, hw * shaft_scale, hd * shaft_scale, 0.026),
            make_chamfered_square_ring(p_shaft, cap_flare_z - gap, hw * shaft_scale, hd * shaft_scale, 0.026),
        ], p_shaft, mat_idx=0)
        _tag_faces_matching_normal(p_shaft, Vector((0, 0, -1)), -(neck_h + gap), 1)
        _tag_faces_matching_normal(p_shaft, Vector((0, 0, 1)), cap_flare_z - gap, 1)

        p_cap = bmesh.new()
        loft_rings_bmesh([
            make_chamfered_square_ring(p_cap, cap_flare_z + gap, hw * shaft_scale, hd * shaft_scale, 0.026),
            make_chamfered_square_ring(p_cap, cap_top_z, hw, hd, 0.016),
            make_chamfered_square_ring(p_cap, h, hw, hd, 0.016),
        ], p_cap, mat_idx=0)
        _tag_faces_matching_normal(p_cap, Vector((0, 0, -1)), -(cap_flare_z + gap), 1)
        return [p_base, p_shaft, p_cap]

    if piece_id == "beam":
        flange_h = h * 0.19
        web_hd = hd * 0.26
        p_bot = make_box_bmesh(-hw, hw, -hd, hd, 0.0, flange_h - gap, mat_idx=0)
        p_web = make_box_bmesh(-hw, hw, -web_hd, web_hd, flange_h + gap, h - flange_h - gap, mat_idx=0)
        p_top = make_box_bmesh(-hw, hw, -hd, hd, h - flange_h + gap, h, mat_idx=0)
        for p in (p_bot, p_web, p_top):
            apply_architectural_bevel(p, min(b, 0.005), segments=1)
        _tag_faces_matching_normal(p_bot, Vector((0, 0, 1)), flange_h - gap, 1)
        _tag_faces_matching_normal(p_web, Vector((0, 0, -1)), -(flange_h + gap), 1)
        _tag_faces_matching_normal(p_web, Vector((0, 0, 1)), h - flange_h - gap, 1)
        _tag_faces_matching_normal(p_top, Vector((0, 0, -1)), -(h - flange_h + gap), 1)
        return [p_bot, p_web, p_top]

    if piece_id == "stairs":
        # Open-stringer fracture decomposition: 4 diagonal stair flight slabs!
        blocks = 4
        block_run = d / blocks
        block_rise = h / blocks
        parts = []
        for i in range(blocks):
            y0 = -hd + i * block_run + (gap if i > 0 else 0.0)
            y1 = -hd + (i + 1) * block_run - (gap if i < blocks - 1 else 0.0)
            z0 = max(0.0, i * block_rise - 0.18)
            z1 = (i + 1) * block_rise
            box = make_box_bmesh(-hw, hw, y0, y1, z0, z1, mat_idx=0)
            apply_architectural_bevel(box, min(b, 0.008), segments=1)
            if i > 0:
                _tag_faces_matching_normal(box, Vector((0, -1, 0)), -y0, 1)
            if i < blocks - 1:
                _tag_faces_matching_normal(box, Vector((0, 1, 0)), y1, 1)
            parts.append(box)
        return parts

    if piece_id == "support_brace":
        chord_h = h * 0.115
        post_w = w * 0.11
        haunch_z0 = h * 0.36
        crown_hw = w * 0.06

        p_top = make_box_bmesh(-hw, hw, -hd, hd, h - chord_h + gap, h, mat_idx=0)
        p_left = make_box_bmesh(-hw, -hw + post_w - gap, -hd, hd, 0.0, h - chord_h - gap, mat_idx=0)
        p_right = make_box_bmesh(hw - post_w + gap, hw, -hd, hd, 0.0, h - chord_h - gap, mat_idx=0)
        p_lh = make_extruded_polygon_y(
            [(-hw + post_w + gap, haunch_z0 + gap), (-crown_hw - gap, h - chord_h - gap), (-hw + post_w + gap, h - chord_h - gap)],
            -hd * 0.88, hd * 0.88, mat_idx=0,
        )
        p_rh = make_extruded_polygon_y(
            [(hw - post_w - gap, haunch_z0 + gap), (hw - post_w - gap, h - chord_h - gap), (crown_hw + gap, h - chord_h - gap)],
            -hd * 0.88, hd * 0.88, mat_idx=0,
        )
        parts = [p_top, p_left, p_right, p_lh, p_rh]
        for p in parts:
            apply_architectural_bevel(p, 0.005, segments=1)
        _tag_faces_matching_normal(p_top, Vector((0, 0, -1)), -(h - chord_h + gap), 1)
        _tag_faces_matching_normal(p_left, Vector((0, 0, 1)), h - chord_h - gap, 1)
        _tag_faces_matching_normal(p_right, Vector((0, 0, 1)), h - chord_h - gap, 1)
        _tag_faces_matching_normal(p_lh, Vector((0, 0, 1)), h - chord_h - gap, 1)
        _tag_faces_matching_normal(p_rh, Vector((0, 0, 1)), h - chord_h - gap, 1)
        return parts

    if piece_id == "truss_span":
        chord_h = 0.175
        post_w = 0.12
        hy = hd * 0.86
        p_bot = make_box_bmesh(-hw, hw, -hy, hy, 0.0, chord_h - gap, mat_idx=0)
        p_top = make_box_bmesh(-hw, hw, -hy, hy, h - chord_h + gap, h, mat_idx=0)
        p_left = make_box_bmesh(-hw, -hw + post_w, -hy * 0.85, hy * 0.85, chord_h + gap, h - chord_h - gap, mat_idx=0)
        p_right = make_box_bmesh(hw - post_w, hw, -hy * 0.85, hy * 0.85, chord_h + gap, h - chord_h - gap, mat_idx=0)
        # Two disjoint diagonal Warren steel bars cleanly separated from chords, posts & each other!
        p_d1 = make_oriented_box(
            Vector((-hw + post_w + 0.10, 0.0, chord_h + 0.10)),
            Vector((-0.095, 0.0, h - chord_h - 0.10)),
            width_y=hy * 1.35, thickness_perp=0.095, mat_idx=0,
        )
        p_d2 = make_oriented_box(
            Vector((0.095, 0.0, h - chord_h - 0.10)),
            Vector((hw - post_w - 0.10, 0.0, chord_h + 0.10)),
            width_y=hy * 1.35, thickness_perp=0.095, mat_idx=0,
        )
        parts = [p_bot, p_top, p_left, p_right, p_d1, p_d2]
        for p in parts:
            apply_architectural_bevel(p, 0.004, segments=1)
        _tag_faces_matching_normal(p_bot, Vector((0, 0, 1)), chord_h - gap, 1)
        _tag_faces_matching_normal(p_top, Vector((0, 0, -1)), -(h - chord_h + gap), 1)
        _tag_faces_matching_normal(p_left, Vector((0, 0, -1)), -(chord_h + gap), 1)
        _tag_faces_matching_normal(p_right, Vector((0, 0, -1)), -(chord_h + gap), 1)
        for pd in (p_d1, p_d2):
            for f in pd.faces:
                if f.calc_area() < 0.025:
                    f.material_index = 1
        return parts

    if piece_id == "rooftop_hvac":
        sx, sy, sz = w / 1.85, d / 1.85, h / 1.35
        p_cab1 = make_box_bmesh(-0.84 * sx, 0.14 * sx, -0.72 * sy, 0.40 * sy, 0.08 * sz, 0.88 * sz, mat_idx=0)
        p_cab2 = make_box_bmesh(0.28 * sx, 0.86 * sx, -0.62 * sy, 0.26 * sy, 0.08 * sz, 0.68 * sz, mat_idx=0)
        p_duct = make_box_bmesh(-0.48 * sx, -0.06 * sx, 0.44 * sy, 0.78 * sy, 0.02 * sz, 0.64 * sz, mat_idx=0)
        parts = [p_cab1, p_cab2, p_duct]
        for p in parts:
            apply_architectural_bevel(p, 0.008, segments=1)
        _tag_faces_matching_normal(p_cab1, Vector((0, 0, -1)), -(0.08 * sz), 1)
        _tag_faces_matching_normal(p_cab2, Vector((0, 0, -1)), -(0.08 * sz), 1)
        _tag_faces_matching_normal(p_duct, Vector((0, -1, 0)), -(0.44 * sy), 1)
        return parts

    bm = make_box_bmesh(-hw, hw, -hd, hd, 0.0, h, mat_idx=0)
    apply_architectural_bevel(bm, b, segments=1)
    return [bm]


# ==============================================================================
# Sharp Triangular / Diagonal-Wedge BSP Half-Space Fracture Engine
# ==============================================================================

def _bmesh_bounds(bm: bmesh.types.BMesh) -> Tuple[Vector, Vector]:
    xs = [v.co.x for v in bm.verts]
    ys = [v.co.y for v in bm.verts]
    zs = [v.co.z for v in bm.verts]
    return Vector((min(xs), min(ys), min(zs))), Vector((max(xs), max(ys), max(zs)))


def _convex_hull_2d(pts: Sequence[Tuple[float, float]]) -> List[Tuple[float, float]]:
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
    broken_bm: bmesh.types.BMesh, fallback_interior_mat: int = 1
) -> bmesh.types.BMesh:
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
        hull_bm, angle_limit=math.radians(0.4), use_dissolve_boundaries=False,
        verts=list(hull_bm.verts), edges=list(hull_bm.edges),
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
    src_bm: bmesh.types.BMesh, plane_co: Vector, plane_no: Vector, interior_mat_idx: int = 1
) -> Optional[bmesh.types.BMesh]:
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
        bm, geom=geom, dist=1e-5, plane_co=plane_co, plane_no=plane_no,
        use_snap_center=False, clear_outer=True, clear_inner=False,
    )
    _cap_open_cut_loop_with_mat(bm, interior_mat_idx)
    bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=2e-4)
    bmesh.ops.dissolve_degenerate(bm, dist=2e-4, edges=bm.edges)
    bmesh.ops.dissolve_limit(
        bm, angle_limit=math.radians(0.4), use_dissolve_boundaries=False,
        verts=list(bm.verts), edges=list(bm.edges),
    )
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)

    if not is_triangulated_strictly_manifold(bm) and len(bm.verts) >= 4:
        rebuilt = _reconstruct_convex_preserving_materials(bm, fallback_interior_mat=interior_mat_idx)
        bm.free()
        bm = rebuilt

    ok, _ = check_bmesh_watertight(bm)
    if not ok or not is_triangulated_strictly_manifold(bm) or bm.calc_volume(signed=True) < 1.2e-5:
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
    n = plane_no.normalized()
    parent_vol = max(1e-6, abs(bm.calc_volume(signed=True)))
    min_vol = max(1.5e-5, parent_vol * min_child_vol_frac)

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


def _pick_elongated_split_plane(
    bm: bmesh.types.BMesh,
    grain_blender: Vector,
    rng: random.Random,
    split_step: int,
    variant_sign: float,
) -> Tuple[Vector, Vector]:
    bmin, bmax = _bmesh_bounds(bm)
    ext = bmax - bmin
    _, centroid = compute_bmesh_volume_and_centroid(bm)
    g_vals = [grain_blender.x, grain_blender.y, grain_blender.z]
    long_axis_idx = max(range(3), key=lambda i: g_vals[i])
    other_axes = [i for i in range(3) if i != long_axis_idx]

    def e_vec(i: int) -> Vector:
        return Vector((1.0 if i == 0 else 0.0, 1.0 if i == 1 else 0.0, 1.0 if i == 2 else 0.0))

    e_long, e_o1, e_o2 = e_vec(long_axis_idx), e_vec(other_axes[0]), e_vec(other_axes[1])
    az = rng.uniform(0.0, 2.0 * math.pi)
    trans = (e_o1 * math.cos(az) + e_o2 * math.sin(az)).normalized()

    if ext[long_axis_idx] > max(ext[other_axes[0]], ext[other_axes[1]]) * 1.35:
        tilt = rng.uniform(math.radians(34.0), math.radians(58.0)) * (1.0 if (split_step % 2 == 0) else -1.0) * variant_sign
        normal = (e_long * math.cos(tilt) + trans * math.sin(tilt)).normalized()
    else:
        tilt = rng.uniform(math.radians(14.0), math.radians(32.0)) * variant_sign
        normal = (trans * math.cos(tilt) + e_long * math.sin(tilt)).normalized()

    jitter = Vector((
        rng.uniform(-ext.x * 0.08, ext.x * 0.08),
        rng.uniform(-ext.y * 0.08, ext.y * 0.08),
        rng.uniform(-ext.z * 0.08, ext.z * 0.08),
    ))
    return centroid + jitter, normal


def _generate_glass_dagger_shards(
    base_bm: bmesh.types.BMesh, target_chunks: int, shrink_margin: float, rng: random.Random
) -> List[bmesh.types.BMesh]:
    """Generate 16 razor-sharp radiating triangular glass daggers from an off-center impact epicenter!"""
    bmin, bmax = _bmesh_bounds(base_bm)
    ext = bmax - bmin
    half_gap = shrink_margin * 0.5

    epicenter = Vector((
        bmin.x + ext.x * rng.uniform(0.36, 0.64),
        (bmin.y + bmax.y) * 0.5,
        bmin.z + ext.z * rng.uniform(0.38, 0.64),
    ))

    n_radial = min(max(6, target_chunks // 2 + 2), target_chunks)
    base_angles = sorted((2.0 * math.pi * i) / n_radial + rng.uniform(-0.18, 0.18) for i in range(n_radial))

    chunks: List[bmesh.types.BMesh] = []
    for i in range(n_radial):
        a0, a1 = base_angles[i], base_angles[(i + 1) % n_radial]
        span = (a1 - a0) % (2.0 * math.pi)
        if span <= 0.08 or span >= math.pi - 0.05:
            continue
        n0 = Vector((math.sin(a0), 0.0, -math.cos(a0))).normalized()
        n1 = Vector((-math.sin(a1), 0.0, math.cos(a1))).normalized()
        w1 = _clip_half_space(base_bm, epicenter - n0 * half_gap, n0, interior_mat_idx=0)
        if w1 is None:
            continue
        w2 = _clip_half_space(w1, epicenter - n1 * half_gap, n1, interior_mat_idx=0)
        w1.free()
        if w2 is not None:
            chunks.append(w2)

    attempts = 0
    while len(chunks) < target_chunks and attempts < target_chunks * 12:
        attempts += 1
        vols = [max(1e-7, abs(c.calc_volume(signed=True))) * rng.uniform(0.85, 1.20) for c in chunks]
        idx = max(range(len(chunks)), key=lambda i: vols[i])
        target_bm = chunks[idx]
        hull = _convex_hull_2d([(v.co.x, v.co.z) for v in target_bm.verts])
        if len(hull) < 3:
            continue
        nh = len(hull)
        best_i = max(range(nh), key=lambda k: (hull[(k + 1) % nh][0] - hull[k][0]) ** 2 + (hull[(k + 1) % nh][1] - hull[k][1]) ** 2)
        a, b = hull[best_i], hull[(best_i + 1) % nh]
        abx, abz = b[0] - a[0], b[1] - a[1]
        ab_len = math.hypot(abx, abz) + 1e-8
        c_idx = max(range(nh), key=lambda k: abs((hull[k][0] - a[0]) * abz - (hull[k][1] - a[1]) * abx) / ab_len)
        apex = hull[c_idx]
        frac = rng.uniform(0.32, 0.68)
        m_pt = (a[0] + abx * frac, a[1] + abz * frac)
        du, dv = m_pt[0] - apex[0], m_pt[1] - apex[1]
        sl = math.hypot(du, dv)
        if sl < 1e-4:
            continue
        plane_no = Vector((-dv / sl, rng.uniform(-0.04, 0.04), du / sl)).normalized()
        plane_co = Vector(((apex[0] + m_pt[0]) * 0.5, epicenter.y, (apex[1] + m_pt[1]) * 0.5))
        res = _split_chunk_bsp(target_bm, plane_co, plane_no, half_gap, interior_mat_idx=0, min_child_vol_frac=0.16)
        if res is not None:
            neg_bm, pos_bm = res
            target_bm.free()
            chunks[idx] = neg_bm
            chunks.append(pos_bm)

    return chunks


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
    Recursively split a convex part into `target_count` sharp 3-corner triangular wedges
    (or steep oblique diagonal splinters for grain-stretched pillars & beams).
    """
    if target_count <= 1:
        return [part_bm]

    half_gap = shrink_margin * 0.5
    g_vals = [grain_blender.x, grain_blender.y, grain_blender.z]
    g_ratio = max(g_vals) / max(0.05, min(g_vals))

    if g_ratio >= 1.8 and piece_id in ("pillar", "beam"):
        chunks: List[bmesh.types.BMesh] = [part_bm]
        split_step = 0
        for _ in range(target_count * 14):
            if len(chunks) >= target_count:
                break
            vols = [max(1e-7, abs(c.calc_volume(signed=True))) * rng.uniform(0.78, 1.26) for c in chunks]
            idx = max(range(len(chunks)), key=lambda i: vols[i])
            parent = chunks[idx]
            plane_co, plane_no = _pick_elongated_split_plane(parent, grain_blender, rng, split_step, variant_sign)
            res = _split_chunk_bsp(parent, plane_co, plane_no, half_gap, interior_mat_idx=1, min_child_vol_frac=0.14)
            if res is not None:
                neg_bm, pos_bm = res
                parent.free()
                chunks[idx] = neg_bm
                chunks.append(pos_bm)
                split_step += 1
        return chunks

    # Exact 2D-Triangle-Guided 3D Oblique Wedge BSP!
    bmin, bmax = _bmesh_bounds(part_bm)
    ext = bmax - bmin
    mid = (bmin + bmax) * 0.5

    dims = [(ext.x, 0), (ext.y, 1), (ext.z, 2)]
    dims.sort(key=lambda pair: pair[0], reverse=True)
    u_idx, v_idx, t_idx = dims[0][1], dims[1][1], dims[2][1]

    def axis_vec(idx: int) -> Vector:
        return Vector((1.0 if idx == 0 else 0.0, 1.0 if idx == 1 else 0.0, 1.0 if idx == 2 else 0.0))

    eu, ev, et = axis_vec(u_idx), axis_vec(v_idx), axis_vec(t_idx)
    u0, u1 = bmin[u_idx], bmax[u_idx]
    v0, v1 = bmin[v_idx], bmax[v_idx]
    c00, c10, c11, c01 = (u0, v0), (u1, v0), (u1, v1), (u0, v1)

    def make_3d_cut_plane(
        p_a: Tuple[float, float], p_b: Tuple[float, float], max_tilt_deg: float = 11.5
    ) -> Tuple[Vector, Vector]:
        du = p_b[0] - p_a[0]
        dv = p_b[1] - p_a[1]
        seg_len = math.hypot(du, dv) + 1e-9
        nu, nv = -dv / seg_len, du / seg_len
        n_inplane = (eu * nu + ev * nv).normalized()
        tilt_deg = rng.uniform(4.5, max_tilt_deg) * (1.0 if rng.random() < 0.5 else -1.0)
        tilt_rad = math.radians(tilt_deg)
        normal = (n_inplane * math.cos(tilt_rad) + et * math.sin(tilt_rad)).normalized()
        plane_co = eu * ((p_a[0] + p_b[0]) * 0.5) + ev * ((p_a[1] + p_b[1]) * 0.5) + et * mid[t_idx]
        return plane_co, normal

    if variant_sign > 0:
        diag_a, diag_b = c00, c11
        tri_pos_init, tri_neg_init = (c00, c11, c01), (c00, c10, c11)
    else:
        diag_a, diag_b = c10, c01
        tri_pos_init, tri_neg_init = (c10, c01, c00), (c10, c11, c01)

    first_co, first_no = make_3d_cut_plane(diag_a, diag_b, max_tilt_deg=11.0)
    first_split = _split_chunk_bsp(part_bm, first_co, first_no, half_gap, interior_mat_idx=1, min_child_vol_frac=0.10)

    tri_chunks: List[Tuple[bmesh.types.BMesh, Tuple[Tuple[float, float], Tuple[float, float], Tuple[float, float]]]] = []
    if first_split is not None:
        neg_bm, pos_bm = first_split
        part_bm.free()
        t_neg_3d = eu * (sum(p[0] for p in tri_neg_init) / 3.0) + ev * (sum(p[1] for p in tri_neg_init) / 3.0) + et * mid[t_idx]
        if (t_neg_3d - first_co).dot(first_no) <= 0.0:
            tri_chunks.append((neg_bm, tri_neg_init))
            tri_chunks.append((pos_bm, tri_pos_init))
        else:
            tri_chunks.append((neg_bm, tri_pos_init))
            tri_chunks.append((pos_bm, tri_neg_init))
    else:
        hull = _convex_hull_2d([(v.co[u_idx], v.co[v_idx]) for v in part_bm.verts])
        if len(hull) >= 3:
            tri_chunks.append((part_bm, (hull[0], hull[len(hull) // 3], hull[(2 * len(hull)) // 3])))
        else:
            tri_chunks.append((part_bm, (c00, c10, c11)))

    for _ in range(target_count * 12):
        if len(tri_chunks) >= target_count:
            break
        scores = [max(1e-7, abs(cbm.calc_volume(signed=True))) * rng.uniform(0.80, 1.25) for (cbm, _tri) in tri_chunks]
        idx = max(range(len(tri_chunks)), key=lambda i: scores[i])
        parent_bm, (pa, pb, pc) = tri_chunks[idx]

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
    chunk_bm: bmesh.types.BMesh, rng: random.Random, min_rods: int = 3, max_rods: int = 5
) -> int:
    chunk_bm.faces.ensure_lookup_table()
    cut_faces = [
        f for f in chunk_bm.faces
        if f.material_index == 1 and f.calc_area() >= 0.006 and f.normal.length_squared > 1e-8
    ]
    if not cut_faces:
        return 0

    cut_faces.sort(key=lambda f: f.calc_area(), reverse=True)
    target_rods = rng.randint(min_rods, max_rods)
    anchors: List[Tuple[Vector, Vector]] = []
    min_spacing = 0.050

    candidate_faces = cut_faces[: min(4, len(cut_faces))]
    attempts = 0
    while len(anchors) < target_rods and attempts < target_rods * 16:
        attempts += 1
        face = candidate_faces[(attempts - 1) % len(candidate_faces)]
        fc = face.calc_center_median()
        fn = face.normal.normalized()
        rv = face.verts[rng.randrange(len(face.verts))].co
        blend = rng.uniform(0.10, 0.40) if attempts > len(candidate_faces) else rng.uniform(0.05, 0.24)
        pt = fc.lerp(rv, blend)
        if all((pt - a_pt).length >= min_spacing for a_pt, _ in anchors):
            anchors.append((pt, fn))

    if len(anchors) < min_rods and candidate_faces:
        face = candidate_faces[0]
        fc = face.calc_center_median()
        fn = face.normal.normalized()
        for v in face.verts:
            if len(anchors) >= min_rods:
                break
            pt = fc.lerp(v.co, 0.28)
            if all((pt - a_pt).length >= 0.025 for a_pt, _ in anchors):
                anchors.append((pt, fn))

    rods_added = 0
    for exit_pt, fn in anchors:
        radius = rng.uniform(0.010, 0.014)
        protrude_len = rng.uniform(0.16, 0.40)

        ref = Vector((0.0, 0.0, 1.0)) if abs(fn.z) < 0.88 else Vector((1.0, 0.0, 0.0))
        t1 = fn.cross(ref).normalized()
        t2 = fn.cross(t1).normalized()

        skew_ang = rng.uniform(0.0, 2.0 * math.pi)
        dir0 = (fn + (t1 * math.cos(skew_ang) + t2 * math.sin(skew_ang)) * rng.uniform(0.05, 0.20)).normalized()

        bend_az = rng.uniform(0.0, 2.0 * math.pi)
        bend_dir = (t1 * math.cos(bend_az) + t2 * math.sin(bend_az)).normalized()
        bend_ang = math.radians(rng.uniform(18.0, 45.0))
        dir1 = (dir0 * math.cos(bend_ang) + bend_dir * math.sin(bend_ang)).normalized()

        tip_ang = math.radians(rng.uniform(8.0, 22.0))
        bend_dir2 = (t1 * math.cos(bend_az + 1.1) + t2 * math.sin(bend_az + 1.1)).normalized()
        dir2 = (dir1 * math.cos(tip_ang) + bend_dir2 * math.sin(tip_ang)).normalized()

        seg1 = protrude_len * rng.uniform(0.32, 0.46)
        seg2 = protrude_len * rng.uniform(0.30, 0.42)
        seg3 = max(0.04, protrude_len - seg1 - seg2)

        p0 = exit_pt - dir0 * 0.040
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
                print(f"[FractureForge] WARN: {label} chunks {i} & {j} clearance={best_sep:.5f}m < {min_gap:.5f}m")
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
        chunks.extend(
            _bsp_fracture_convex_part(
                part_bm=part_bm,
                target_count=part_count,
                grain_blender=grain_blender,
                shrink_margin=shrink_margin,
                rng=rng,
                piece_id=piece_id,
                variant_sign=variant_sign,
            )
        )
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
    size = [float(x) for x in piece.get("size_meters", [2.0, 2.0, 0.28])]
    bevel = float(bevel_override if bevel_override is not None else piece.get("bevel_width", 0.014))
    mats = get_canonical_materials()

    builders = {
        "wall": build_wall_intact,
        "window_wall": build_window_wall_frame_intact,
        "curtain_wall": build_curtain_wall_intact,
        "door_wall": build_door_wall_intact,
        "pillar": build_pillar_intact,
        "floor_slab": build_floor_slab_intact,
        "road_deck": build_road_deck_intact,
        "beam": build_beam_intact,
        "sloped_roof": build_sloped_roof_intact,
        "stairs": build_stairs_intact,
        "support_brace": build_support_brace_intact,
        "truss_span": build_truss_span_intact,
        "rooftop_hvac": build_rooftop_hvac_intact,
    }
    builder = builders.get(pid, build_wall_intact)
    bm = builder(size, bevel)

    ok, status = check_bmesh_watertight(bm, f"intact/{pid}")
    if not ok:
        raise RuntimeError(f"Watertight check failed: {status}")

    apply_box_projected_uvs(bm)

    # Material slot lists aligned exactly with face.material_index in each builder
    if pid in ("window_wall", "curtain_wall", "door_wall", "stairs", "rooftop_hvac"):
        main_mats = [mats[MAT_OUTER_FACADE], mats[MAT_FRAME_METAL]]
    elif pid == "road_deck":
        main_mats = [mats[MAT_OUTER_FACADE], mats[MAT_ASPHALT_ROAD], mats[MAT_FRAME_METAL]]
    elif pid == "sloped_roof":
        main_mats = [mats[MAT_OUTER_FACADE], mats[MAT_ROOF_SHINGLE]]
    elif pid == "floor_slab":
        main_mats = [mats[MAT_OUTER_FACADE], mats[MAT_ROOF_MEMBRANE]]
    else:
        main_mats = [mats[MAT_OUTER_FACADE]]

    main_obj = finalize_bmesh_to_object(
        name=f"{pid}_mesh",
        bm=bm,
        materials=main_mats,
        smooth_angle_deg=36.0,
        use_weighted_normals=True,
        extras={"piece_id": pid, "bevel_width": bevel},
    )
    export_list = [main_obj]

    # Attach dedicated named child `GlassPane` on window_wall, curtain_wall, and door_wall upper transom
    glass_dim_fn = {
        "window_wall": get_window_glass_dims,
        "curtain_wall": get_curtain_glass_dims,
        "door_wall": get_door_transom_glass_dims,
    }.get(pid)

    if glass_dim_fn is not None:
        pane_w, pane_h, pane_d, z_start = glass_dim_fn(size)
        glass_bm = build_glass_pane_bmesh(pane_w, pane_h, pane_d)
        ok_g, status_g = check_bmesh_watertight(glass_bm, f"intact/{pid}:GlassPane")
        if not ok_g:
            raise RuntimeError(f"Watertight check failed: {status_g}")
        apply_box_projected_uvs(glass_bm, world_offset=Vector((0.0, 0.0, z_start)))
        glass_obj = finalize_bmesh_to_object(
            name="GlassPane",
            bm=glass_bm,
            materials=[mats[MAT_GLASS_PANE]],
            location=Vector((0.0, 0.0, z_start)),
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
        chunks, min_gap=max(0.001, shrink_margin * 0.4), label=f"{piece_id}_{variant_suffix}",
    )
    if not sep_ok:
        raise RuntimeError(f"Fracture non-overlap check failed for {piece_id}_{variant_suffix} (min_gap={min_gap:.5f}m)")

    want_rebar = (not is_glass) and (piece_id in REBAR_PIECE_IDS)
    is_road = (piece_id == "road_deck")
    is_floor = (piece_id == "floor_slab")
    is_roof = (piece_id == "sloped_roof")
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

        apply_box_projected_uvs(cbm)
        bmesh.ops.translate(cbm, verts=cbm.verts, vec=-centroid)
        mass_ratio = vol / max(1e-8, total_vol)

        if is_glass:
            chunk_mats = [mats[MAT_GLASS_PANE]]
        elif is_road:
            # Slot 0=OuterFacade, 1=FractureInterior, 2=Rebar, 3=AsphaltRoad
            chunk_mats = [mats[MAT_OUTER_FACADE], mats[MAT_FRACTURE_INTERIOR], mats[MAT_REBAR], mats[MAT_ASPHALT_ROAD]]
        elif is_floor:
            # Slot 0=OuterFacade, 1=FractureInterior, 2=Rebar, 3=RoofMembrane
            chunk_mats = [mats[MAT_OUTER_FACADE], mats[MAT_FRACTURE_INTERIOR], mats[MAT_REBAR], mats[MAT_ROOF_MEMBRANE]]
        elif is_roof:
            # Slot 0=OuterFacade, 1=FractureInterior, 2=RoofShingle
            chunk_mats = [mats[MAT_OUTER_FACADE], mats[MAT_FRACTURE_INTERIOR], mats[MAT_ROOF_SHINGLE]]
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
        description="Headless Blender Wave 6 Zero-Roblox Architectural Piece & Triangular Fracture Forge"
    )
    parser.add_argument("--piece", type=str, default="all", help="Single piece/prop ID to rebuild or 'all'")
    parser.add_argument("--chunks", type=int, default=None, help="Override fracture chunk count N")
    parser.add_argument("--bevel", type=float, default=None, help="Override architectural bevel width (meters)")
    parser.add_argument("--shrink", type=float, default=0.006, help="Inter-chunk clearance margin (default: 0.006m)")
    parser.add_argument("--seed", type=int, default=20261226, help="Base deterministic RNG seed")
    parser.add_argument("--catalog", type=str, default=None, help="Optional path to data/pieces/catalog.json")
    parser.add_argument("--props", type=str, default=None, help="Optional path to data/pieces/props.json")
    parser.add_argument("--out-dir", type=str, default=None, help="Output meshes dir (default: <repo>/assets/meshes)")
    return parser.parse_args(script_args)


def main() -> int:
    args = parse_cli_args()
    repo_root = Path(__file__).resolve().parent.parent
    catalog_path = Path(args.catalog) if args.catalog else (repo_root / "data" / "pieces" / "catalog.json")
    props_path = Path(args.props) if args.props else (repo_root / "data" / "pieces" / "props.json")
    out_dir = Path(args.out_dir) if args.out_dir else (repo_root / "assets" / "meshes")

    pieces, props = load_catalogs(catalog_path, props_path, explicit_catalog=(args.catalog is not None))
    target = args.piece.strip().lower()

    print(
        f"[FractureForge] Wave 6 Zero-Roblox Forge | Blender {bpy.app.version_string} "
        f"| target='{target}' | shrink={args.shrink:.4f}m | out='{out_dir}'"
    )

    built_intact: List[dict] = []
    built_fractured: List[dict] = []

    # 1. All 13 Architectural Pieces (intact + frac_a + frac_b)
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

        size = [float(x) for x in spec.get("size_meters", [2.0, 2.0, 0.28])]
        bevel = float(args.bevel if args.bevel is not None else spec.get("bevel_width", 0.014))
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

    # 2. Shattered Window / Curtain Glass Pane (`glass_pane_frac_a.glb`: 16 triangular daggers!)
    if target in ("all", "window_wall", "curtain_wall", "glass_pane"):
        ww_spec = pieces.get("window_wall", DEFAULT_PIECES[1])
        ww_size = [float(x) for x in ww_spec.get("size_meters", [2.0, 2.0, 0.28])]
        pane_w, pane_h, pane_d, _z0 = get_window_glass_dims(ww_size)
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
        f"{len(built_fractured)} triangular/rebar fractured GLBs ({len(built_intact) + len(built_fractured)} total, 100% watertight & convex-verified)."
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
