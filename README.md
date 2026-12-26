# Isometric 3D Destruction Sandbox

A **Houdini Architectural Render** isometric 3D destruction & live build-and-destroy sandbox built in **Godot 4.6.3 (Forward+ / .NET 8 C# + Built-in Jolt Physics + GLSL 450 Vulkan Compute Shaders + Scripted Blender 4 Python Fracture Forge)**.

---

## Core Engines Built

1. **Hybrid Structural Stress Graph + Jolt Physics (`src/Structural/`)**
   - Zero-GC C# `StressGraphCore` (ground-anchor BFS, top-down gravity load propagation, cantilever span limits, staggered `32–56ms` collapse waves, `< 1.2ms` average solve on a 2,000-piece skyscraper).
   - Detached clusters spawn as mass-weighted compound Jolt `RigidBody3D` islands that shatter constituent pieces into pre-baked Blender Voronoi shards on secondary ground impact.
   - Pre-warmed `FracturePool` with strict visual-only shrink-culling, persistent settled rubble, shatterable `window_wall` glass panes, and `Y < -40m` void-fall parking for time rewind.
2. **GPU Compute Particle Fluid Water Engine (`src/Fluid/`, `assets/shaders/water_*.glsl`, `assets/shaders/water_ssfr.gdshader`)**
   - GLSL 450 `RenderingDevice` Position-Based Fluids (Macklin & Müller PBF) with uniform 3D spatial hashing, surface-tension cohesion, floating baseplate spillover into the void, and watertight 3D Structural Occupancy Grid collisions (pools inside rooms, cascades down stairs, drains through blast holes).
   - Automatic zero-GC C# `FluidSpatialCore` fallback when running headless/dummy without a Vulkan compute device.
   - Two-way coupling with Fire (extinguishing + billowing steam towers) and Structures (shattering glass panes + sweeping debris).
3. **Realistic Fire, Smoke, Wind, Steam & PBR Charring (`src/Elemental/`, `assets/shaders/fire_curl_vfx.gdshader`, `assets/shaders/fuel_puddle.gdshader`)**
   - Sparse 6 Hz C# `ThermalHeatCore` (15–25s tactical wood burn-through, wind-gust skewed heat cones jumping gaps downwind, soot accumulation on masonry/concrete/steel, wetness cooling & re-ignition resistance, burning fuel puddles).
   - 4-mode GPU 3D simplex curl-noise volumetric shader (wispy blackbody flames, swirling ember sparks, wind-bent dark smoke plumes, cumulus white steam) + spatially clustered flickering `OmniLight3D` pool.
4. **15-Second Continuous Time Rewind (`src/Rewind/`)**
   - `Hold Ctrl+Z` reverses Jolt shards, pulls void-parked debris back up onto the slab, un-shatters broken buildings and glass panes, reverses fire/charring, gracefully evaporates active GPU water over `0.5s`, and resumes live Jolt velocities wherever released.
5. **Custom Dynamic Velocity-Mapped Audio Engine (`src/Audio/`, `tools/generate_foley_audio.py`, `assets/audio/`)**
   - 27 synthesized 44.1 kHz 16-bit mono `.wav` foley banks with 10-voice priority voice stealing, per-material cooldowns, slow-mo pitch warping, and continuous looping fire/water/steam/creak/rewind mixes.
6. **Dual-Layer Custom Authoring Engines & 30+ FPS Quality Governor**
   - **Dev-Facing Godot Editor Plugin (`addons/sandbox_forge/`):** 4-tab `Sandbox Forge` dock + 1-click headless Blender 4 Voronoi fracture rebuilds (`tools/blender_fracture_forge.py`) + `FracturePostImporter` ConvexHull auto-importer.
   - **Live In-Game Customizer Drawer (`F1`):** 5 live tabs (`Pieces`, `Materials`, `Weapons`, `Elements`, `Perf`) with custom material cloning and JSON preset saving.
   - **4 Quality Tiers (`Low`, `Medium`, `High`, `Ultra`) + Automatic `33.3ms` Emergency Frame Governor** targeting **30+ FPS minimum (60 FPS target)** on desktop hardware.

---

## Controls & Silent Power Hotkeys

| Input | Action |
| :--- | :--- |
| `WASD` / Middle-Mouse Drag | Pan isometric ground plane |
| `Q` / `E` | Snap-rotate camera 90° |
| Mouse Wheel | Zoom orthographic view |
| `PageUp` / `PageDown` or `Shift + Wheel` | Horizontal Y-layer architectural cutaway slice |
| `R` | Rotate build piece / prebuilt blueprint 90° |
| `1` – `5` (Build Mode) | Quick-select PBR material (`Wood`, `Brick`, `Concrete`, `Steel`, `Glass`) |
| `1` – `6` (Tool Mode) | Quick-select Tool (`Cannon`, `C4`, `Wrecking Ball`, `God-Hand`, `Water`, `Drop-Weight`) |
| Left-Click / Right-Click (Build) | Live Stress-Check Snap place / Jenga pullout delete |
| Left-Click Drag (Cannon / Water / Wrecking Ball / God-Hand) | Slingshot ballistic aim / Pressurized Hose / Crane swing / Tension-Tether Rip & Fling |
| Right-Click (Water Tool) | Toggle `Fire Hose` ↔ `Flood Dump` |
| `G` | Detonate armed Remote C4 charges |
| `Space` | Toggle Slow-Mo (`0.25x` ↔ `1.0x`) |
| **`Hold Ctrl+Z`** | **15-second continuous physics & destruction rewind** |
| `V` | Toggle Structural Stress Heatmap (`Green → Gold → Crimson`) |
| `F1` | Toggle Live Engine Customizer Drawer (4 Studios + Telemetry) |
| `F5` / `F9` | Quick Arena Snapshot Save / Instant Restore |
| `H` | Hide / Show HUD (clean photo/video capture) |

---

## Quick Start (Desktop)

1. Install **Godot 4.6.3+ (.NET)** and **.NET 8 SDK**.
2. Open `project.godot` in Godot 4.6.3+ (.NET) (note: remove or update `NuGet.Config` if your Godot `.NET` SDK is installed in a different location than `/home/antigravity/tools-bin/...` — Godot auto-configures its own local NuGet source on first open!).
3. Press **F5** to launch `scenes/SandboxMain.tscn` with the 4-building **Houdini Architectural Showcase** (Office Tower, Truss Bridge, Timber Cottage, Brick Warehouse + Barrel/Fuel Tank Depot).

### Running Automated Verification & Regenerating Assets

```bash
# 1. Build C# game assembly (0 warnings, 0 errors)
dotnet build IsometricDestructionSandbox.csproj -c Release

# 2. Run standalone .NET 8 verification & benchmark suite (26 tests)
dotnet run --project tests/DestructionSandbox.Tests.csproj -c Release

# 3. Regenerate all 28 intact + Voronoi fractured PBR .glb meshes in Blender 4
blender --background --python tools/blender_fracture_forge.py

# 4. Regenerate all 18 tileable 512x512 PBR PNG maps & 27 WAV foley banks
python3 tools/generate_pbr_textures.py
python3 tools/generate_foley_audio.py

# 5. Automated 6-shot live verification + telemetry JSON capture
godot --path . --windowed --resolution 1600x900 -- --verify-shots=./verify_out
```
