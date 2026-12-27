#!/usr/bin/env python3
"""
Wave 8 ArchViz Studio Turntable & Texture-Fracture Proof Renderer
=================================================================
Renders crisp, Cycles-CPU studio turntable contact sheets of all 16 intact GLB models
(and the 5-material texture-driven fracture proof sheet) using the project's actual 2K
PBR texture suite (`assets/textures/pbr/`) for self-checking and `@model-critic-eng` review.

Usage:
  # Render Phase A 4 turntable contact sheets:
  blender --background --python-exit-code 1 --python tools/render_model_turntables.py -- --mode intact

  # Render Phase B 5-material texture-driven fracture proof sheet:
  blender --background --python-exit-code 1 --python tools/render_model_turntables.py -- --mode fracture
"""

from __future__ import annotations

import argparse
import math
import subprocess
import sys
from pathlib import Path
from typing import Dict, List, Optional, Sequence, Tuple

import bpy
from mathutils import Euler, Vector

REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_AUDIT_DIR = Path(
    "/home/antigravity/.gemini/jetski/brain/v1/default/jetski_remote_agents_3p_devbox/"
    "30113e10-8a36-487c-845e-85a2d4003eb9/model_audit"
)
PBR_DIR = REPO_ROOT / "assets" / "textures" / "pbr"
MESH_INTACT_DIR = REPO_ROOT / "assets" / "meshes" / "intact"
MESH_FRAC_DIR = REPO_ROOT / "assets" / "meshes" / "fractured"


# Hero material assignment per architectural piece for studio turntables
PIECE_HERO_MATERIAL: Dict[str, str] = {
    "wall": "brick",
    "window_wall": "wood",
    "curtain_wall": "concrete",
    "door_wall": "brick",
    "pillar": "concrete",
    "floor_slab": "concrete",
    "sloped_roof": "wood",
    "beam": "steel",
    "stairs": "concrete",
    "road_deck": "concrete",
    "truss_span": "steel",
    "support_brace": "steel",
    "rooftop_hvac": "steel",
}

# 4 Contact sheets: each entry = (piece_id, title, [(az_deg, el_deg, view_label), ...])
TURNTABLE_SHEETS: Dict[str, List[Tuple[str, str, List[Tuple[float, float, str]]]]] = {
    "turntable_walls_openings.png": [
        ("wall", "WALL (2.00x2.00x0.28m)", [(-34, 20, "Front 3/4"), (142, 24, "Rear 3/4")]),
        ("window_wall", "WINDOW WALL (6-over-1 + Shutters)", [(-30, 18, "Front 3/4"), (28, 22, "Right Oblique")]),
        ("curtain_wall", "CURTAIN WALL (Fluted Pilasters + 3-Pane)", [(-32, 18, "Front 3/4"), (34, 24, "Glazing Depth")]),
        ("door_wall", "DOOR / BAY WALL (Roll-Up + Tie-Rod Canopy)", [(-32, 20, "Front 3/4"), (35, 16, "Canopy & Bollards")]),
    ],
    "turntable_structural_roof.png": [
        ("pillar", "PILLAR (0.42m Pedestal + Fluted Shaft)", [(-36, 18, "Hero 3/4"), (42, 32, "Capital & Fluting")]),
        ("floor_slab", "FLOOR SLAB (2.00m Waffle Coffers + EPDM)", [(-36, 36, "Top RoofMembrane"), (-38, -24, "Underside 3x3 Coffers")]),
        ("sloped_roof", "SLOPED ROOF (7-Course Shingle + Gutter)", [(-34, 26, "Shingle Courses & Ridge"), (34, -14, "Rafter Tails & Gutter")]),
        ("beam", "BEAM (0.38x0.36m Splice + Stiffeners)", [(-32, 20, "Hero 3/4"), (32, 28, "End Brackets & Rivets")]),
        ("stairs", "STAIRS (Open-Stringer + Steel Balustrade)", [(-42, 24, "Front 3/4"), (135, 22, "Side Profile")]),
    ],
    "turntable_industrial_bridge.png": [
        ("road_deck", "ROAD DECK (Asphalt + W-Beam + I-Stringers)", [(-34, 28, "Asphalt & W-Beam"), (38, -16, "Underside I-Stringers")]),
        ("truss_span", "TRUSS SPAN (Riveted Warren + Portal)", [(-30, 20, "Front 3/4"), (36, 34, "Top Laced Portal")]),
        ("support_brace", "SUPPORT BRACE (Gussets + 24+ Rivets)", [(-32, 20, "Front 3/4"), (32, 24, "Knee Gussets")]),
        ("rooftop_hvac", "ROOFTOP HVAC (Twin Chillers + Fans + Ducts)", [(-34, 30, "Front Louvers & Fans"), (140, 28, "Flanged Ducts & Rail")]),
    ],
    "turntable_props.png": [
        ("explosive_barrel", "EXPLOSIVE BARREL (55-Gal + Dual Bungs)", [(-34, 26, "Hero 3/4"), (40, 44, "Top Dual Bungs")]),
        ("fuel_tank", "PRESSURIZED FUEL TANK (Manifold + Wheel)", [(-34, 22, "Hero 3/4"), (45, 34, "Valve Wheel & Pipes")]),
        ("drop_weight", "DROP-WEIGHT (Load Ribs + Clevis Shackle)", [(-36, 26, "Hero 3/4"), (38, 38, "Forged Clevis Pin")]),
    ],
}


def setup_studio_scene(samples: int = 24, res_x: int = 512, res_y: int = 440) -> None:
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.cycles.samples = samples
    scene.cycles.use_adaptive_sampling = True
    scene.cycles.adaptive_threshold = 0.03
    scene.cycles.max_bounces = 4
    scene.cycles.diffuse_bounces = 2
    scene.cycles.glossy_bounces = 2
    scene.cycles.transmission_bounces = 3
    scene.cycles.transparent_max_bounces = 4
    scene.cycles.use_denoising = False

    scene.render.resolution_x = res_x
    scene.render.resolution_y = res_y
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.render.image_settings.color_mode = "RGB"

    try:
        scene.view_settings.view_transform = "AgX"
        scene.view_settings.look = "AgX - Medium High Contrast"
    except Exception:
        scene.view_settings.view_transform = "Filmic"
    scene.view_settings.exposure = 0.15

    # Clean neutral ArchViz studio world backdrop (matches ref sheets!)
    world = bpy.data.worlds.new("StudioWorld")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.76, 0.75, 0.73, 1.0)
        bg.inputs["Strength"].default_value = 0.92

    # 3-Point ArchViz Softbox Studio Lighting
    def add_area_light(name: str, loc: Tuple[float, float, float], energy: float, size: float, color: Tuple[float, float, float]):
        ld = bpy.data.lights.new(name, type="AREA")
        ld.energy = energy
        ld.size = size
        ld.color = color
        lo = bpy.data.objects.new(name, ld)
        lo.location = Vector(loc)
        direction = Vector((0.0, 0.0, 0.9)) - lo.location
        lo.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
        scene.collection.objects.link(lo)

    add_area_light("KeyLight", (4.8, -5.2, 6.4), energy=950.0, size=3.2, color=(1.0, 0.96, 0.90))
    add_area_light("FillLight", (-5.5, -3.2, 3.8), energy=360.0, size=4.6, color=(0.86, 0.92, 1.0))
    add_area_light("RimLight", (-1.8, 5.6, 4.6), energy=480.0, size=3.4, color=(0.95, 0.97, 1.0))

    # Matte light-stone studio cyclorama pedestal floor (Z = -0.002)
    bpy.ops.mesh.primitive_plane_add(size=36.0, location=(0.0, 0.0, -0.002))
    floor = bpy.context.active_object
    floor.name = "StudioFloor"
    fmat = bpy.data.materials.new("StudioFloorMat")
    fmat.use_nodes = True
    bsdf = fmat.node_tree.nodes.get("Principled BSDF")
    if bsdf:
        bsdf.inputs["Base Color"].default_value = (0.78, 0.77, 0.74, 1.0)
        bsdf.inputs["Roughness"].default_value = 0.88
    floor.data.materials.append(fmat)

    cam_data = bpy.data.cameras.new("StudioCam")
    cam_data.lens = 68.0  # Clean ArchViz architectural telephoto lens (zero wide-angle distortion!)
    cam_obj = bpy.data.objects.new("StudioCam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj


def build_pbr_blender_material(
    mat_name: str,
    pbr_prefix: Optional[str],
    fallback_rgba: Tuple[float, float, float, float],
    roughness: float = 0.78,
    metallic: float = 0.04,
    uv_scale: float = 0.50,
    transmission: float = 0.0,
    alpha: float = 1.0,
    normal_strength: float = 0.85,
    use_uv_coords: bool = False,
) -> bpy.types.Material:
    mat = bpy.data.materials.new(mat_name)
    mat.use_nodes = True
    nt = mat.node_tree
    bsdf = nt.nodes.get("Principled BSDF")
    if bsdf is None:
        return mat

    bsdf.inputs["Base Color"].default_value = fallback_rgba
    bsdf.inputs["Roughness"].default_value = roughness
    bsdf.inputs["Metallic"].default_value = metallic
    if "Transmission Weight" in bsdf.inputs:
        bsdf.inputs["Transmission Weight"].default_value = transmission
    if "Alpha" in bsdf.inputs:
        bsdf.inputs["Alpha"].default_value = alpha

    if pbr_prefix:
        albedo_p = PBR_DIR / f"{pbr_prefix}_albedo.png"
        normal_p = PBR_DIR / f"{pbr_prefix}_normal.png"
        rough_p = PBR_DIR / f"{pbr_prefix}_roughness.png"
        ao_p = PBR_DIR / f"{pbr_prefix}_ao.png"

        tex_coord = nt.nodes.new("ShaderNodeTexCoord")
        mapping = nt.nodes.new("ShaderNodeMapping")
        if use_uv_coords:
            mapping.inputs["Scale"].default_value = (1.0, 1.0, 1.0)
            nt.links.new(tex_coord.outputs["UV"], mapping.inputs["Vector"])
        else:
            mapping.inputs["Scale"].default_value = (uv_scale, uv_scale, uv_scale)
            nt.links.new(tex_coord.outputs["Object"], mapping.inputs["Vector"])

        def add_img(path: Path, is_color: bool):
            node = nt.nodes.new("ShaderNodeTexImage")
            node.image = bpy.data.images.load(str(path), check_existing=True)
            node.image.colorspace_settings.name = "sRGB" if is_color else "Non-Color"
            node.projection = "FLAT" if use_uv_coords else "BOX"
            if not use_uv_coords:
                node.projection_blend = 0.12
            nt.links.new(mapping.outputs["Vector"], node.inputs["Vector"])
            return node

        if albedo_p.is_file():
            alb_node = add_img(albedo_p, True)
            if ao_p.is_file():
                ao_node = add_img(ao_p, False)
                mix = nt.nodes.new("ShaderNodeMix")
                mix.data_type = "RGBA"
                mix.blend_type = "MULTIPLY"
                mix.inputs["Factor"].default_value = 0.55
                nt.links.new(alb_node.outputs["Color"], mix.inputs["A"])
                nt.links.new(ao_node.outputs["Color"], mix.inputs["B"])
                nt.links.new(mix.outputs["Result"], bsdf.inputs["Base Color"])
            else:
                nt.links.new(alb_node.outputs["Color"], bsdf.inputs["Base Color"])

        if rough_p.is_file():
            r_node = add_img(rough_p, False)
            nt.links.new(r_node.outputs["Color"], bsdf.inputs["Roughness"])

        if normal_p.is_file():
            n_node = add_img(normal_p, False)
            n_map = nt.nodes.new("ShaderNodeNormalMap")
            n_map.inputs["Strength"].default_value = normal_strength
            nt.links.new(n_node.outputs["Color"], n_map.inputs["Color"])
            nt.links.new(n_map.outputs["Normal"], bsdf.inputs["Normal"])

    return mat


def assign_studio_materials(
    imported_objs: Sequence[bpy.types.Object], hero_mat_id: str, piece_id: str, use_uv_coords: bool = False
) -> None:
    """Replace placeholder glTF materials with rich 2K PBR studio materials matching Godot runtime."""
    mat_cache: Dict[str, bpy.types.Material] = {}

    def get_slot_mat(slot_name: str) -> bpy.types.Material:
        if slot_name in mat_cache:
            return mat_cache[slot_name]
        sn = slot_name.lower()
        if "glass" in sn:
            m = build_pbr_blender_material(
                "Studio_Glass", None, (0.09, 0.27, 0.36, 1.0),
                roughness=0.03, metallic=0.18, transmission=0.62, alpha=0.92,
            )
        elif "framemetal" in sn:
            m = build_pbr_blender_material(
                "Studio_FrameMetal", "steel", (0.12, 0.14, 0.16, 1.0),
                roughness=0.34, metallic=0.84, uv_scale=0.65, normal_strength=0.45,
            )
        elif "asphalt" in sn:
            m = build_pbr_blender_material(
                "Studio_Asphalt", "asphalt", (0.16, 0.17, 0.18, 1.0),
                roughness=0.88, metallic=0.02, uv_scale=0.50, normal_strength=0.90, use_uv_coords=use_uv_coords,
            )
        elif "roofshingle" in sn:
            m = build_pbr_blender_material(
                "Studio_RoofShingle", "roof_shingle", (0.19, 0.21, 0.24, 1.0),
                roughness=0.84, metallic=0.04, uv_scale=0.55, normal_strength=1.05, use_uv_coords=use_uv_coords,
            )
        elif "roofmembrane" in sn:
            m = build_pbr_blender_material(
                "Studio_RoofMembrane", "roof_membrane", (0.24, 0.26, 0.29, 1.0),
                roughness=0.90, metallic=0.02, uv_scale=0.50, normal_strength=0.75, use_uv_coords=use_uv_coords,
            )
        elif "rebar" in sn:
            m = build_pbr_blender_material(
                "Studio_Rebar", "rebar", (0.20, 0.14, 0.11, 1.0),
                roughness=0.55, metallic=0.86, uv_scale=1.5, normal_strength=0.85,
            )
        elif "interior" in sn:
            int_pref = {
                "brick": "brick_interior",
                "wood": "wood_interior",
                "concrete": "concrete_interior",
                "steel": "steel",
            }.get(hero_mat_id, "concrete_interior")
            m = build_pbr_blender_material(
                f"Studio_Interior_{hero_mat_id}", int_pref, (0.36, 0.35, 0.34, 1.0),
                roughness=0.92, metallic=0.04 if hero_mat_id != "steel" else 0.78, uv_scale=0.65, normal_strength=1.1,
            )
        elif "explosivebarrel" in sn:
            m = build_pbr_blender_material(
                "Studio_Barrel", None, (0.38, 0.022, 0.016, 1.0), roughness=0.34, metallic=0.42
            )
        elif "fueltank" in sn:
            m = build_pbr_blender_material(
                "Studio_FuelTank", None, (0.58, 0.14, 0.012, 1.0), roughness=0.32, metallic=0.38
            )
        elif "dropweight" in sn:
            m = build_pbr_blender_material(
                "Studio_DropWeight", "steel", (0.14, 0.16, 0.19, 1.0), roughness=0.44, metallic=0.82, uv_scale=0.7
            )
        elif piece_id == "rooftop_hvac":
            m = build_pbr_blender_material(
                "Studio_GalvSheet", None, (0.28, 0.30, 0.33, 1.0), roughness=0.40, metallic=0.72
            )
            r_p = PBR_DIR / "steel_roughness.png"
            n_p = PBR_DIR / "steel_normal.png"
            nt = m.node_tree
            bsdf = nt.nodes.get("Principled BSDF")
            if bsdf and r_p.is_file() and n_p.is_file():
                tc = nt.nodes.new("ShaderNodeTexCoord")
                mp = nt.nodes.new("ShaderNodeMapping")
                mp.inputs["Scale"].default_value = (0.75, 0.75, 0.75)
                nt.links.new(tc.outputs["Object"], mp.inputs["Vector"])
                rn = nt.nodes.new("ShaderNodeTexImage")
                rn.image = bpy.data.images.load(str(r_p), check_existing=True)
                rn.image.colorspace_settings.name = "Non-Color"
                rn.projection = "BOX"
                nt.links.new(mp.outputs["Vector"], rn.inputs["Vector"])
                nt.links.new(rn.outputs["Color"], bsdf.inputs["Roughness"])
                nn = nt.nodes.new("ShaderNodeTexImage")
                nn.image = bpy.data.images.load(str(n_p), check_existing=True)
                nn.image.colorspace_settings.name = "Non-Color"
                nn.projection = "BOX"
                nt.links.new(mp.outputs["Vector"], nn.inputs["Vector"])
                nmap = nt.nodes.new("ShaderNodeNormalMap")
                nmap.inputs["Strength"].default_value = 0.28
                nt.links.new(nn.outputs["Color"], nmap.inputs["Color"])
                nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
        else:
            met = 0.76 if hero_mat_id == "steel" else 0.04
            rgh = 0.42 if hero_mat_id == "steel" else 0.80
            m = build_pbr_blender_material(
                f"Studio_Facade_{hero_mat_id}", hero_mat_id, (0.55, 0.55, 0.55, 1.0),
                roughness=rgh, metallic=met, uv_scale=0.50, normal_strength=0.95, use_uv_coords=use_uv_coords,
            )
        mat_cache[slot_name] = m
        return m

    for obj in imported_objs:
        if obj.type != "MESH" or not obj.data:
            continue
        mesh = obj.data
        for idx, mat in enumerate(mesh.materials):
            mname = mat.name if mat else "OuterFacade"
            mesh.materials[idx] = get_slot_mat(mname)


def compute_objects_bounds(objs: Sequence[bpy.types.Object]) -> Tuple[Vector, Vector]:
    bpy.context.view_layer.update()
    pts: List[Vector] = []
    for o in objs:
        if o.type != "MESH":
            continue
        for corner in o.bound_box:
            pts.append(o.matrix_world @ Vector(corner))
    if not pts:
        return Vector((-1, -1, 0)), Vector((1, 1, 2))
    mn = Vector((min(p.x for p in pts), min(p.y for p in pts), min(p.z for p in pts)))
    mx = Vector((max(p.x for p in pts), max(p.y for p in pts), max(p.z for p in pts)))
    return mn, mx


def frame_camera(cam_obj: bpy.types.Object, mn: Vector, mx: Vector, az_deg: float, el_deg: float, pad: float = 1.28) -> None:
    center = (mn + mx) * 0.5
    ext = mx - mn
    radius = max(0.35, ext.length * 0.5)
    fov = cam_obj.data.angle
    dist = (radius * pad) / max(0.12, math.sin(fov * 0.5))

    az = math.radians(az_deg)
    el = math.radians(el_deg)
    dx = math.sin(az) * math.cos(el)
    dy = -math.cos(az) * math.cos(el)
    dz = math.sin(el)

    cam_obj.location = center + Vector((dx, dy, dz)) * dist
    direction = center - cam_obj.location
    cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()


def render_glb_views(
    glb_path: Path,
    piece_id: str,
    views: Sequence[Tuple[float, float, str]],
    out_prefix: Path,
    samples: int = 24,
    res_x: int = 520,
    res_y: int = 440,
    explode_factor: float = 0.0,
    hero_mat_override: Optional[str] = None,
) -> List[Tuple[Path, str]]:
    setup_studio_scene(samples=samples, res_x=res_x, res_y=res_y)
    before = set(bpy.data.objects)
    bpy.ops.import_scene.gltf(filepath=str(glb_path))
    imported = [o for o in bpy.data.objects if o not in before]

    hero_mat = hero_mat_override or PIECE_HERO_MATERIAL.get(piece_id, "concrete")
    # Use pixel-locked canonical 2.0m UVs for fractured pieces so exploded chunks NEVER shift textures!
    assign_studio_materials(imported, hero_mat, piece_id, use_uv_coords=(explode_factor > 0.001))

    if explode_factor > 0.001:
        mn0, mx0 = compute_objects_bounds(imported)
        c0 = (mn0 + mx0) * 0.5
        for o in imported:
            if o.type == "MESH":
                # Move each chunk radially outward from whole-piece center so stepped seams & rebar shine!
                delta = o.location - c0
                o.location = o.location + delta * explode_factor

    mn, mx = compute_objects_bounds(imported)
    floor = bpy.data.objects.get("StudioFloor")
    cam = bpy.context.scene.camera

    results: List[Tuple[Path, str]] = []
    for vi, (az, el, vlabel) in enumerate(views):
        if floor:
            floor.hide_render = (el < -2.0)  # Hide floor for underside coffer/rafter/stringer shots!
        frame_camera(cam, mn, mx, az, el, pad=1.24)
        out_img = out_prefix.parent / f"{out_prefix.name}_v{vi}.png"
        bpy.context.scene.render.filepath = str(out_img)
        bpy.ops.render.render(write_still=True)
        results.append((out_img, vlabel))

    return results


def stitch_contact_sheet_via_pil(
    sheet_path: Path,
    sheet_title: str,
    rows: List[Tuple[str, List[Tuple[Path, str]]]],
) -> None:
    """Use system/pyenv Python PIL to compose a crisp, annotated ArchViz studio contact sheet."""
    payload = [
        {"title": row_title, "views": [{"path": str(p), "label": lbl} for (p, lbl) in rviews]}
        for (row_title, rviews) in rows
    ]
    import json
    spec_file = sheet_path.with_suffix(".spec.json")
    spec_file.write_text(json.dumps({"sheet_path": str(sheet_path), "sheet_title": sheet_title, "rows": payload}), encoding="utf-8")

    stitch_code = r"""
import json, sys
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

spec = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
rows = spec["rows"]
max_cols = max(len(r["views"]) for r in rows)
first_im = Image.open(rows[0]["views"][0]["path"])
tw, th = first_im.size

# Arrange as 2-piece-per-row grid when 4 pieces, or 1-piece-per-row for clean inspection
pad = 16
header_h = 54
label_h = 34

if len(rows) == 4 and max_cols == 2:
    # 2x2 meta-grid (each cell has 2 side-by-side views!) -> 2160 x 1060 ultra-readable!
    pair_w = tw * 2 + 8
    pair_h = th + label_h
    W = pad * 3 + pair_w * 2
    H = header_h + pad * 3 + pair_h * 2
    canvas = Image.new("RGB", (W, H), (24, 26, 30))
    draw = ImageDraw.Draw(canvas)
    draw.rectangle([0, 0, W, header_h], fill=(16, 18, 22))
    draw.text((22, 16), spec["sheet_title"], fill=(242, 244, 248))
    for idx, row in enumerate(rows):
        gx = idx % 2
        gy = idx // 2
        x0 = pad + gx * (pair_w + pad)
        y0 = header_h + pad + gy * (pair_h + pad)
        draw.rectangle([x0, y0, x0 + pair_w, y0 + label_h], fill=(38, 42, 48))
        draw.text((x0 + 12, y0 + 10), row["title"], fill=(255, 220, 140))
        for vi, vw in enumerate(row["views"]):
            im = Image.open(vw["path"]).convert("RGB")
            vx = x0 + vi * (tw + 8)
            vy = y0 + label_h
            canvas.paste(im, (vx, vy))
            draw.rectangle([vx + 8, vy + th - 26, vx + 185, vy + th - 6], fill=(18, 20, 24))
            draw.text((vx + 14, vy + th - 22), vw["label"], fill=(225, 232, 240))
elif len(rows) == 5 and max_cols == 2:
    # 3 top + 2 bottom meta-grid or 2-col x 3-row
    pair_w = tw * 2 + 8
    pair_h = th + label_h
    W = pad * 3 + pair_w * 2
    H = header_h + pad * 4 + pair_h * 3
    canvas = Image.new("RGB", (W, H), (24, 26, 30))
    draw = ImageDraw.Draw(canvas)
    draw.rectangle([0, 0, W, header_h], fill=(16, 18, 22))
    draw.text((22, 16), spec["sheet_title"], fill=(242, 244, 248))
    for idx, row in enumerate(rows):
        gx = idx % 2
        gy = idx // 2
        x0 = pad + gx * (pair_w + pad)
        y0 = header_h + pad + gy * (pair_h + pad)
        draw.rectangle([x0, y0, x0 + pair_w, y0 + label_h], fill=(38, 42, 48))
        draw.text((x0 + 12, y0 + 10), row["title"], fill=(255, 220, 140))
        for vi, vw in enumerate(row["views"]):
            im = Image.open(vw["path"]).convert("RGB")
            vx = x0 + vi * (tw + 8)
            vy = y0 + label_h
            canvas.paste(im, (vx, vy))
            draw.rectangle([vx + 8, vy + th - 26, vx + 195, vy + th - 6], fill=(18, 20, 24))
            draw.text((vx + 14, vy + th - 22), vw["label"], fill=(225, 232, 240))
else:
    # Horizontal / vertical strip (props = 3 rows x 2 cols, or fracture = 5 columns!)
    if len(rows) in (5, 10) and max_cols == 1:
        n_cols = 5
        n_rows_g = len(rows) // 5
        W = pad * (n_cols + 1) + tw * n_cols
        H = header_h + pad * (n_rows_g + 1) + (th + label_h) * n_rows_g
        canvas = Image.new("RGB", (W, H), (24, 26, 30))
        draw = ImageDraw.Draw(canvas)
        draw.rectangle([0, 0, W, header_h], fill=(16, 18, 22))
        draw.text((22, 16), spec["sheet_title"], fill=(242, 244, 248))
        for idx, row in enumerate(rows):
            gx = idx % n_cols
            gy = idx // n_cols
            x0 = pad + gx * (tw + pad)
            y0 = header_h + pad + gy * (th + label_h + pad)
            draw.rectangle([x0, y0, x0 + tw, y0 + label_h], fill=(38, 42, 48))
            draw.text((x0 + 10, y0 + 10), row["title"], fill=(255, 220, 140))
            im = Image.open(row["views"][0]["path"]).convert("RGB")
            canvas.paste(im, (x0, y0 + label_h))
    else:
        W = pad * (max_cols + 1) + tw * max_cols
        H = header_h + pad * (len(rows) + 1) + (th + label_h) * len(rows)
        canvas = Image.new("RGB", (W, H), (24, 26, 30))
        draw = ImageDraw.Draw(canvas)
        draw.rectangle([0, 0, W, header_h], fill=(16, 18, 22))
        draw.text((22, 16), spec["sheet_title"], fill=(242, 244, 248))
        for ry, row in enumerate(rows):
            y0 = header_h + pad + ry * (th + label_h + pad)
            draw.rectangle([pad, y0, W - pad, y0 + label_h], fill=(38, 42, 48))
            draw.text((pad + 12, y0 + 10), row["title"], fill=(255, 220, 140))
            for vi, vw in enumerate(row["views"]):
                vx = pad + vi * (tw + pad)
                vy = y0 + label_h
                im = Image.open(vw["path"]).convert("RGB")
                canvas.paste(im, (vx, vy))
                draw.rectangle([vx + 8, vy + th - 26, vx + 195, vy + th - 6], fill=(18, 20, 24))
                draw.text((vx + 14, vy + th - 22), vw["label"], fill=(225, 232, 240))

out = Path(spec["sheet_path"])
out.parent.mkdir(parents=True, exist_ok=True)
canvas.save(out)
print(f"[Turntable] Saved contact sheet {out} ({canvas.size[0]}x{canvas.size[1]})")
"""
    subprocess.run(["python3", "-c", stitch_code, str(spec_file)], check=True)
    spec_file.unlink(missing_ok=True)


def run_intact_turntables(out_dir: Path, samples: int, only_sheet: Optional[str]) -> None:
    tmp_dir = out_dir / "_tmp_views"
    tmp_dir.mkdir(parents=True, exist_ok=True)

    for sheet_name, entries in TURNTABLE_SHEETS.items():
        if only_sheet and only_sheet not in sheet_name:
            continue
        rows = []
        for pid, title, views in entries:
            glb = MESH_INTACT_DIR / f"{pid}.glb"
            if not glb.is_file():
                raise FileNotFoundError(f"Missing intact GLB: {glb}")
            rviews = render_glb_views(glb, pid, views, tmp_dir / pid, samples=samples, res_x=480, res_y=400)
            rows.append((title, rviews))

        stitch_contact_sheet_via_pil(
            out_dir / sheet_name,
            f"WAVE 8 KITBASH3D / ARCHVIZ TURNTABLE AUDIT — {sheet_name}",
            rows,
        )


def run_fracture_proof(out_dir: Path, samples: int) -> None:
    tmp_dir = out_dir / "_tmp_frac"
    tmp_dir.mkdir(parents=True, exist_ok=True)
    # 2x5 Audit Proof Grid: Row 1 = 5 Hero Material Fractures; Row 2 = 5 Multi-Piece Proofs (#119!)
    panels = [
        # Row 1: Hero 5 Materials
        ("wall_brick_frac_a.glb", "brick", "1. BRICK WALL: Stepped Mortar + Loose Bricks", [(-16, 12, "Front")], 0.22),
        ("wall_wood_frac_a.glb", "wood", "2. WOOD WALL: Staggered Planks + 8:1 Splinters", [(-16, 12, "Front")], 0.22),
        ("wall_concrete_frac_a.glb", "concrete", "3. CONCRETE WALL: Formwork + Rubble + Rebar Cage", [(-24, 16, "3/4")], 0.25),
        ("beam_steel_frac_a.glb", "steel", "4. STEEL BEAM: Torn Rivet Splice + Curled Flanges", [(-24, 18, "3/4")], 0.28),
        ("glass_pane_frac_a.glb", "glass", "5. GLASS PANE: Asymmetric Spiderweb Daggers", [(-14, 10, "Front")], 0.11),
        # Row 2: Multi-Piece Coverage Proof
        ("wall_steel_frac_a.glb", "steel", "6. STEEL WALL: Warped Riveted Armor Panels", [(-26, 16, "3/4")], 0.24),
        ("window_wall_brick_frac_a.glb", "brick", "7. BRICK WINDOW WALL: Stepped Mortar Around Bay", [(-18, 12, "Front")], 0.22),
        ("window_wall_wood_frac_a.glb", "wood", "8. WOOD WINDOW WALL: Staggered Clapboards", [(-18, 12, "Front")], 0.22),
        ("floor_slab_concrete_frac_a.glb", "concrete", "9. CONCRETE FLOOR SLAB: Spalled + Rebar Cage", [(-32, 32, "3/4")], 0.26),
        ("truss_span_steel_frac_a.glb", "steel", "10. STEEL TRUSS SPAN: Sheared Riveted Members", [(-26, 16, "3/4")], 0.24),
    ]
    rows = []
    for idx_p, (fname, mat_id, title, views, exp_f) in enumerate(panels):
        glb = MESH_FRAC_DIR / fname
        if not glb.is_file():
            raise FileNotFoundError(f"Missing fractured GLB for proof: {glb}")
        rviews = render_glb_views(
            glb, mat_id, views, tmp_dir / f"proof_{idx_p:02d}_{mat_id}",
            samples=samples, res_x=420, res_y=460, explode_factor=exp_f, hero_mat_override=mat_id,
        )
        rows.append((title, rviews))

    stitch_contact_sheet_via_pil(
        out_dir / "proof_texture_fracture_5mats.png",
        "WAVE 8 TEXTURE-DRIVEN PER-MATERIAL FRACTURE PROOF — HERO 5 MATERIALS + MULTI-PIECE COVERAGE",
        rows,
    )


def main() -> int:
    argv = sys.argv
    script_args = argv[argv.index("--") + 1 :] if "--" in argv else []
    parser = argparse.ArgumentParser()
    parser.add_argument("--mode", choices=("intact", "fracture"), default="intact")
    parser.add_argument("--samples", type=int, default=20)
    parser.add_argument("--sheet", type=str, default=None, help="Optional substring filter for a single intact sheet")
    parser.add_argument("--out-dir", type=str, default=str(DEFAULT_AUDIT_DIR))
    args = parser.parse_args(script_args)

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    if args.mode == "intact":
        run_intact_turntables(out_dir, samples=args.samples, only_sheet=args.sheet)
    else:
        run_fracture_proof(out_dir, samples=args.samples)
    return 0


if __name__ == "__main__":
    sys.exit(main())
