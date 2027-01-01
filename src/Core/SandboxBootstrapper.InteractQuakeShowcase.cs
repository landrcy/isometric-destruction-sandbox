using System;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Core;

/// <summary>
/// Dedicated 24.0s (576 frames @ 24 fps, 2 parallel chapters of 288f = 12.0s each) showcase verifying:
///   - Chapter 1 (288f = 12.0s): PLACE MODE &amp; RIGID VOXEL WELDING —
///     Opens the new Place tab in the HUD, places 100% voxel Ramp, Mini-House, Red Sport Sedan,
///     Dynamic Structural Steel Battering-Ram Beam, and Explosive Barrels -> switches to Weld ->
///     welds the Steel Ram + Barrels rigidly onto the Red Sedan (with voxel steel brackets, cooling molten seam &amp; sparks)
///     + welds a static StructuralSteel voxel bridge between two walls -> hops into the welded War-Sedan with Interact
///     and rams straight through the Brick Wall &amp; Mini-House!
///   - Chapter 2 (288f = 12.0s): 100% PURE VOXEL CLASSIC BALLOONS —
///     Classic teardrop/pear voxel balloons (single solid color per balloon with crisp flat voxel shading)
///     lifting the Red Sedan, Blue Pickup, Brick Mini-House chunk, and Fuel Tanker Semi!
/// Triggered via <c>--record-video-interact-quake=&lt;dir&gt;</c> with optional <c>--iq-chapter=&lt;1..2&gt;</c>.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int IqChapter1Frames = 288; // 12.0s: Place Mode + Rigid Voxel Welding + War-Sedan Drive Ram
    private const int IqChapter2Frames = 288; // 12.0s: 100% Pure Voxel Classic Solid-Color Balloons
    private const int VideoIqTotalFrames = IqChapter1Frames + IqChapter2Frames;

    private bool _videoInteractQuakeMode;
    private int _videoIqChapter;

    private RigidBody3D? _scWarSedan;
    private RigidBody3D? _scRamBeam;
    private RigidBody3D? _scHoodBarrel;
    private RigidBody3D? _scRoofBarrel;

    private static int GetIqChapterFrameCount(int chapter) => chapter switch
    {
        1 => IqChapter1Frames,
        2 => IqChapter2Frames,
        _ => VideoIqTotalFrames
    };

    private (int Chapter, int LocalFrame) ResolveIqChapterFrame(int f)
    {
        if (_videoIqChapter is >= 1 and <= 2)
            return (_videoIqChapter, f);

        if (f < IqChapter1Frames) return (1, f);
        return (2, f - IqChapter1Frames);
    }

    private void InitializeInteractQuakeShowcase(SandboxServices services)
    {
        _scWarSedan = null;
        _scRamBeam = null;
        _scHoodBarrel = null;
        _scRoofBarrel = null;

        ToolKind initialTool = _videoIqChapter == 2 ? ToolKind.Balloon : ToolKind.Weld;
        InitializeSingleWeaponShowcaseArena(services, initialTool);

        if (services.Structural is IVoxelSandboxEngine voxel && _singleWeaponLayout != null)
        {
            float laneZ = _singleWeaponLayout.GlassWallCenter.Z + 7.2f;
            if (_videoIqChapter == 2)
            {
                // Space Sedan, Pickup & Fuel Tanker cleanly in front of the arena for pure-voxel Balloon lifting!
                voxel.StampVoxelVehicle("sedan", new Vector3(_singleWeaponLayout.GlassWallCenter.X, 0f, laneZ), yawDeg: 270f, spawnEmbeddedFuelCores: false);
                voxel.StampVoxelVehicle("pickup", new Vector3(_singleWeaponLayout.WoodWallCenter.X, 0f, laneZ + 0.4f), yawDeg: 270f, spawnEmbeddedFuelCores: false);
                voxel.StampVoxelVehicle("tanker", new Vector3(_singleWeaponLayout.BrickWallCenter.X + 2.2f, 0f, laneZ + 4.4f), yawDeg: 270f, spawnEmbeddedFuelCores: true);
            }
        }
    }

    private void StepInteractQuakeVideoTimeline(SandboxServices services, int f)
    {
        SingleWeaponShowcaseLayout? layout = _singleWeaponLayout;
        ToolController? tc = ToolController.Instance;
        if (layout == null || tc == null)
            return;

        var (chapter, lf) = ResolveIqChapterFrame(f);
        if (chapter == 1)
            StepIqChapter1PlaceAndWeld(services, tc, layout, lf);
        else
            StepIqChapter2MultiColorBalloons(services, tc, layout, lf);
    }

    // =========================================================================
    // Chapter 1: Place Mode (100% Voxel Items) + Rigid Welding + War-Sedan Ram!
    // =========================================================================
    private void StepIqChapter1PlaceAndWeld(
        SandboxServices services,
        ToolController tc,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        WeldTool weld = tc.Weld;
        InteractTool interact = tc.Interact;
        if (voxel == null) return;

        float laneZ = layout.BrickWallCenter.Z + 8.6f;
        Vector3 sedanBase = new(layout.BrickWallCenter.X, 0f, laneZ);
        Vector3 rampBase = new(layout.WoodWallCenter.X, 0f, laneZ - 1.2f);
        Vector3 bridgeA = ToGdVec(layout.MiniWoodCenter) + new Vector3(1.35f, 2.0f, 0f);
        Vector3 bridgeB = ToGdVec(layout.MiniBrickCenter) + new Vector3(-1.35f, 2.0f, 0f);

        if (lf == 0)
        {
            services.SetMode(SandboxMode.Build);
            services.SetPlaceAsDynamic(false);
            services.SetPlaceItem(PlaceableItemKind.Ramp, enterPlaceMode: true);
            services.SelectedMaterialId = "wood";
            services.SetStressOverlay(false, showToast: false);
            weld.ClearAllWelds();
            interact.ExitVehicle(showToast: false);
            SetShowcaseBanner(
                "NEW PLACE MODE · PLACE 100% VOXEL STUFF & WELD!",
                "Place Blocks, Walls, Ramps, Houses, Cars & Props — Static or Dynamic!");
        }

        // 12: Place a Static Wood Voxel Ramp
        if (lf == 12)
        {
            voxel.StampPlaceableVoxelItem(PlaceableItemKind.Ramp, VoxelMaterial.WoodPlank, rampBase, rotY: 2, asDynamic: false, out _);
            SetShowcaseBanner(
                "PLACED VOXEL RAMP & RED SPORT SEDAN!",
                "Every Placed Object Is 100% Breakable Micro-Voxels!");
        }

        // 24: Place a 100% Voxel Red Sport Sedan right in front of the Brick Wall (facing -Z, rotY=3 -> yaw=270°)
        if (lf == 24)
        {
            services.SetPlaceItem(PlaceableItemKind.Sedan, enterPlaceMode: true);
            voxel.StampPlaceableVoxelItem(PlaceableItemKind.Sedan, VoxelMaterial.StructuralSteel, sedanBase, rotY: 3, asDynamic: true, out _scWarSedan);
        }

        // 42: Switch to Dynamic Steel Beam & place a chunky 3.5m Steel Battering Ram right in front of the Sedan!
        if (lf == 42)
        {
            services.SetPlaceAsDynamic(true);
            services.SelectedMaterialId = "steel";
            services.SetPlaceItem(PlaceableItemKind.Beam, enterPlaceMode: true);
            Vector3 ramPos = sedanBase + new Vector3(0f, 0.45f, -2.55f);
            voxel.StampPlaceableVoxelItem(PlaceableItemKind.Beam, VoxelMaterial.StructuralSteel, ramPos, rotY: 0, asDynamic: true, out _scRamBeam);
            SetShowcaseBanner(
                "PLACED DYNAMIC STEEL RAM BEAM & EXPLOSIVE BARRELS!",
                "Next: Click WELD to Fuse the Ram & Barrels Rigidly Onto the Car!");
        }

        // 56: Place 2 Voxel Explosive Barrels right on top of the Sedan hood & roof!
        if (lf == 56)
        {
            services.SetPlaceItem(PlaceableItemKind.ExplosiveBarrel, enterPlaceMode: true);
            voxel.StampPlaceableVoxelItem(PlaceableItemKind.ExplosiveBarrel, VoxelMaterial.StructuralSteel, sedanBase + new Vector3(-0.42f, 1.38f, -0.35f), rotY: 0, asDynamic: true, out _scHoodBarrel);
            voxel.StampPlaceableVoxelItem(PlaceableItemKind.ExplosiveBarrel, VoxelMaterial.StructuralSteel, sedanBase + new Vector3( 0.42f, 1.38f, -0.35f), rotY: 0, asDynamic: true, out _scRoofBarrel);
        }

        // 70..84: Preview Weld between Sedan & Steel Battering Ram
        if (lf == 70)
        {
            services.SetPlaceWeldSubMode(true, enterPlaceMode: true);
            SetShowcaseBanner(
                "WELD MODE · WELDING STEEL RAM & BARRELS ONTO CAR!",
                "Click Object A -> Object B: Real Rigid Jolt 6DOF Weld With Voxel Brackets & Sparks!");
        }
        if (lf is >= 70 and <= 82)
            weld.SetScriptedPreview(sedanBase + new Vector3(0f, 0.65f, -1.95f), sedanBase + new Vector3(0f, 0.65f, -2.50f));

        // 83: WELD Steel Ram Beam rigidly to Red Sedan!
        if (lf == 83)
        {
            weld.ClearScriptedPreview();
            weld.ScriptedCreateWeld(
                sedanBase + new Vector3(0f, 0.65f, -1.95f),
                sedanBase + new Vector3(0f, 0.65f, -2.50f),
                _scWarSedan,
                _scRamBeam);
        }

        // 94: WELD both Explosive Barrels rigidly onto the Sedan roof!
        if (lf == 94)
        {
            if (_scWarSedan != null && _scHoodBarrel != null)
            {
                Vector3 pA = _scWarSedan.GlobalPosition + new Vector3(-0.42f, 0.52f, -0.35f);
                Vector3 pB = _scHoodBarrel.GlobalPosition;
                weld.ScriptedCreateWeld(pA, pB, _scWarSedan, _scHoodBarrel);
            }
            if (_scWarSedan != null && _scRoofBarrel != null)
            {
                Vector3 pA = _scWarSedan.GlobalPosition + new Vector3(0.42f, 0.52f, -0.35f);
                Vector3 pB = _scRoofBarrel.GlobalPosition;
                weld.ScriptedCreateWeld(pA, pB, _scWarSedan, _scRoofBarrel);
            }
        }

        // 108: ALSO demonstrate Static <-> Static Voxel Weld Bridge fusing Wood & Brick Mini-Houses with StructuralSteel voxels!
        if (lf == 108)
        {
            weld.ScriptedCreateWeld(bridgeA, bridgeB);
            SetShowcaseBanner(
                "STATIC VOXEL WELD STRUT + CUSTOM WELDED WAR-SEDAN!",
                "Now Hopping Into Our Welded Car With Interact — Watch Everything Stay Welded!");
        }

        // 128: Hop into the custom welded War-Sedan and drive straight into the Brick Wall & Brick Mini-House!
        if (lf == 128 && _scWarSedan != null && GodotObject.IsInstanceValid(_scWarSedan))
        {
            services.SetTool(ToolKind.Interact);
            interact.ScriptedEnterVehicleAt(_scWarSedan.GlobalPosition, showToast: false);
            SetShowcaseBanner(
                "DRIVING CUSTOM WELDED WAR-SEDAN INTO BRICK WALL!",
                "Steel Battering Ram & Barrels Ride Rigidly Welded to the Car Until Impact!");
        }
        if (lf is >= 132 and <= 248)
        {
            interact.SetScriptedDriveInput(throttle: 1.0f, steer: 0f, handbrake: false, boost: true);
        }
        if (lf >= 249)
        {
            interact.SetScriptedDriveInput(throttle: 0f, steer: 0f, handbrake: true, boost: false);
            if (lf == 252)
            {
                SetShowcaseBanner(
                    "100% VOXEL PLACE + WELD SANDBOX!",
                    "Build Contraptions, Weld Beams & Barrels Onto Cars, and Smash Through Walls!");
            }
        }

        // Smooth camera tracking the build-up and the ramming charge!
        if (lf <= 125)
        {
            float t = SmoothStep01(lf / 125.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(sedanBase.X - 0.8f, sedanBase.X - 0.5f, t), 1.35f, Mathf.Lerp(sedanBase.Z - 0.8f, layout.BrickWallCenter.Z + 3.2f, t)),
                Mathf.Lerp(21.5f, 25.0f, t));
        }
        else
        {
            float t = SmoothStep01((lf - 125) / 140.0f);
            Vector3 trackTarget = (_scWarSedan != null && GodotObject.IsInstanceValid(_scWarSedan))
                ? _scWarSedan.GlobalPosition
                : ToGdVec(layout.MiniBrickCenter);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(sedanBase.X, trackTarget.X, t), 1.4f, Mathf.Lerp(layout.BrickWallCenter.Z + 3.2f, trackTarget.Z - 1.5f, t)),
                Mathf.Lerp(25.0f, 27.5f, t));
        }
    }

    // =========================================================================
    // Chapter 2: 100% Pure Voxel Classic Solid-Color Balloons!
    // =========================================================================
    private void StepIqChapter2MultiColorBalloons(
        SandboxServices services,
        ToolController tc,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        BalloonTool balloon = tc.Balloon;
        float laneZ = layout.GlassWallCenter.Z + 7.2f;
        Vector3 sedanPos = new(layout.GlassWallCenter.X, 0.95f, laneZ);
        Vector3 pickupPos = new(layout.WoodWallCenter.X, 1.05f, laneZ + 0.4f);
        Vector3 tankerPos = new(layout.BrickWallCenter.X + 2.2f, 1.65f, laneZ + 4.4f);
        Vector3 brickMiniTop = ToGdVec(layout.MiniBrickCenter) + new Vector3(0f, 1.35f, 0f);

        if (lf == 0)
        {
            services.SetTool(ToolKind.Balloon);
            services.SetStressOverlay(false, showToast: false);
            balloon.ClearAllBalloons();
            tc.Rope.ClearAllRopes();
            tc.Weld.ClearAllWelds();
            tc.Interact.ExitVehicle(showToast: false);
            SetShowcaseBanner(
                "100% VOXEL CLASSIC BALLOONS · ONE SOLID COLOR EACH!",
                "Every Balloon Is Built From Pure Crisp Voxels With Natural Voxel-Face Shading!");
        }

        if (lf == 14)
        {
            balloon.ScriptedAttachBalloons(sedanPos, count: 5);
            SetShowcaseBanner(
                "5-BALLOON VOXEL BOUQUET LIFTING THE RED SEDAN!",
                "Classic Teardrop Silhouette Made 100% of Voxels With Pinched Voxel Tie-Knots!");
        }
        if (lf == 38)
        {
            balloon.ScriptedAttachBalloons(pickupPos, count: 6);
            SetShowcaseBanner(
                "100% VOXEL BALLOONS HOISTING BOTH CARS SKYWARD!",
                "Pure Solid Colors With Crisp Sunlight Shading — Everything Stays 100% Voxel!");
        }
        if (lf == 68)
        {
            balloon.ScriptedAttachBalloons(brickMiniTop, count: 5);
            SetShowcaseBanner(
                "VOXEL BALLOONS RIPPING A BRICK CHUNK OFF THE HOUSE!",
                "3+ Balloons on a Static Structure Pull a Voxel Chunk Loose & Float It Up!");
        }
        if (lf == 98)
        {
            balloon.ScriptedAttachBalloons(tankerPos + new Vector3(0f, 0.35f, -1.5f), count: 5);
            balloon.ScriptedAttachBalloons(tankerPos + new Vector3(0f, 0.35f,  1.8f), count: 5);
            SetShowcaseBanner(
                "10 VOXEL BALLOONS LIFTING THE FUEL TANKER SEMI!",
                "Real Mass-Aware Buoyancy Pulling Cars, Brick Chunks & Heavy Trucks Into the Sky!");
        }
        if (lf == 216)
        {
            balloon.PopAllBalloons();
            SetShowcaseBanner(
                "PRESSED [R] · POPPED ALL VOXEL BALLOONS!",
                "Floating Cars, Truck & Brick Chunks Crash Straight Back Down!");
        }

        // Frame slightly closer so every crisp voxel step on the classic balloons is clearly visible!
        float t = SmoothStep01(lf / 260.0f);
        services.Camera?.FocusOn(
            new Vector3(Mathf.Lerp(layout.WoodWallCenter.X - 0.5f, layout.BrickWallCenter.X + 0.5f, t), Mathf.Lerp(2.4f, 4.4f, MathF.Sin(t * MathF.PI)), Mathf.Lerp(laneZ - 0.5f, layout.MiniBrickCenter.Z + 2.5f, t)),
            Mathf.Lerp(22.5f, 27.5f, t));
    }
}
