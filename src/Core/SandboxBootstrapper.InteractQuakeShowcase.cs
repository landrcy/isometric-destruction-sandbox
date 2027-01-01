using System;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Core;

/// <summary>
/// Dedicated 24.0s (576 frames @ 24 fps, 2 parallel chapters of 288f = 12.0s each) showcase verifying:
///   - Chapter 1 (288f = 12.0s): UNIFIED-COLOR EARTHQUAKE RAVINE &amp; REAL STRUCTURAL OPENING —
///     Single cohesive ground-matched cubic chasm walls (zero multi-color patches, zero neon);
///     parts above NEVER disappear: unsupported mini-structures detach 100% intact and fall straight down into
///     the open -5.25m chasm while structures supported on solid flanks hold &amp; bridge across the opening!
///   - Chapter 2 (288f = 12.0s): NEW INTERACT TOOL &amp; DRIVABLE VOXEL VEHICLES —
///     Click Red Sport Sedan with Interact -> Driving Tooltips banner immediately appears -> drive with WASD in
///     Sandbox View smashing through Glass Wall -> press R to swap into Minecraft-F5-style 3rd-Person Follow Cam
///     steering &amp; plowing through Wood &amp; Brick Walls -> hop into Fuel Tanker Semi in F5 Follow Cam &amp; smash Concrete!
/// Triggered via <c>--record-video-interact-quake=&lt;dir&gt;</c> with optional <c>--iq-chapter=&lt;1..2&gt;</c>.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int IqChapter1Frames = 288; // 12.0s: Unified-Color Ravine & Real Structural Opening (No Disappearing Parts)
    private const int IqChapter2Frames = 288; // 12.0s: Interact Tool, WASD Driving, R -> Minecraft F5 Follow Cam & Tooltips
    private const int VideoIqTotalFrames = IqChapter1Frames + IqChapter2Frames;

    private bool _videoInteractQuakeMode;
    private int _videoIqChapter;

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
        ToolKind initialTool = _videoIqChapter == 2 ? ToolKind.Balloon : ToolKind.Rope;
        InitializeSingleWeaponShowcaseArena(services, initialTool);

        // Stamp vehicles cleanly in both chapters so Ch1 shows Rope + Ground-Only Towing and Ch2 shows Balloons lifting cars & structures!
        if (services.Structural is IVoxelSandboxEngine voxel && _singleWeaponLayout != null)
        {
            float laneZ = _singleWeaponLayout.GlassWallCenter.Z + 7.2f;
            if (_videoIqChapter == 1)
            {
                // Line Sedan ahead of Pickup on the left runway for live Voxel Rope towing!
                voxel.StampVoxelVehicle("sedan", new Vector3(_singleWeaponLayout.GlassWallCenter.X, 0f, laneZ - 1.2f), yawDeg: 270f, spawnEmbeddedFuelCores: false);
                voxel.StampVoxelVehicle("pickup", new Vector3(_singleWeaponLayout.GlassWallCenter.X, 0f, laneZ + 6.4f), yawDeg: 270f, spawnEmbeddedFuelCores: false);
            }
            else
            {
                // Space Sedan, Pickup & Fuel Tanker cleanly in front of the arena for multi-colored Balloon lifting!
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
            StepIqChapter1VoxelRopeAndGroundTow(services, tc, layout, lf);
        else
            StepIqChapter2MultiColorBalloons(services, tc, layout, lf);
    }

    // =========================================================================
    // Chapter 1: Multi-Limb Voxel Rope Tool (Length-Scaled Limbs + Car Towing, Ground-Only!)
    // =========================================================================
    private void StepIqChapter1VoxelRopeAndGroundTow(
        SandboxServices services,
        ToolController tc,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        RopeTool rope = tc.Rope;
        InteractTool interact = tc.Interact;

        float laneZ = layout.GlassWallCenter.Z + 7.2f;
        Vector3 sedanPos = new(layout.GlassWallCenter.X, 0.55f, laneZ - 1.2f);
        Vector3 pickupPos = new(layout.GlassWallCenter.X, 0.65f, laneZ + 6.4f);

        Vector3 woodRoof = ToGdVec(layout.MiniWoodCenter) + new Vector3(0f, 1.45f, 0f);
        Vector3 brickRoof = ToGdVec(layout.MiniBrickCenter) + new Vector3(0f, 1.45f, 0f);
        Vector3 heroTop = ToGdVec(layout.HeroBuildingCenter) + new Vector3(-2.6f, 2.2f, 2.5f);
        Vector3 concreteTop = ToGdVec(layout.ConcreteWallCenter) + new Vector3(0f, 1.35f, 0f);

        // 0..95: Tie a short voxel rope (between Wood & Brick mini-houses) and a long voxel rope (Hero Building -> Concrete Wall)
        // to clearly show discrete braided voxel limbs scaling automatically with distance!
        if (lf == 0)
        {
            services.SetTool(ToolKind.Rope);
            services.SetStressOverlay(false, showToast: false);
            rope.ClearAllRopes();
            interact.ExitVehicle(showToast: false);
            SetShowcaseBanner(
                "THICK SOLID-COLOR VOXEL ROPE · FULL 3D COLLISION!",
                "Uniform Hemp Color · Thick 0.26m Voxel Limbs · Live Collision Against Walls & Falling Props!");
        }
        if (lf is >= 8 and <= 24)
            rope.SetScriptedPreview(woodRoof, brickRoof);
        if (lf == 25)
        {
            rope.ClearScriptedPreview();
            int limbs1 = rope.ScriptedCreateRope(woodRoof, brickRoof);
            SetShowcaseBanner(
                $"THICK SOLID ROPE ({limbs1} LIMBS) · DROPPING ANVIL ONTO ROPE!",
                "Live Per-Limb Jolt Colliders Physically Catch & Deflect Falling Objects!");
        }
        if (lf == 34)
        {
            Vector3 dropPos = (woodRoof + brickRoof) * 0.5f + new Vector3(0f, 3.0f, 0f);
            services.Props?.SpawnProp("drop_weight", dropPos, rotDeg: 18f);
        }
        if (lf is >= 48 and <= 62)
            rope.SetScriptedPreview(heroTop, concreteTop);
        if (lf == 63)
        {
            rope.ClearScriptedPreview();
            int limbs2 = rope.ScriptedCreateRope(heroTop, concreteTop);
            SetShowcaseBanner(
                $"LONG SPAN ({limbs2} LIMBS) · DRAPES OVER SOLID WALLS!",
                "Voxel Collision Keeps Rope Resting Cleanly Over Solid Roofs & Walls Without Clipping!");
        }

        if (lf <= 95)
        {
            float t = SmoothStep01(lf / 95.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(-1.5f, 0.8f, t), 1.6f, Mathf.Lerp(layout.MiniBrickCenter.Z, layout.ConcreteWallCenter.Z - 1.0f, t)),
                Mathf.Lerp(25.0f, 29.0f, t));
            return;
        }

        // 96..287: Tie a voxel rope between the Red Sport Sedan (rear bumper) & Blue Pickup Truck (front bumper),
        // then drive the Red Sedan with Interact (GROUND-ONLY — NO FLYING!) towing the Pickup straight through the Glass Wall!
        if (lf is >= 96 and <= 116)
        {
            rope.SetScriptedPreview(sedanPos + new Vector3(0f, 0.15f, 2.0f), pickupPos + new Vector3(0f, 0.15f, -2.2f));
            if (lf == 96)
            {
                SetShowcaseBanner(
                    "TYING THICK SOLID ROPE BETWEEN TWO VEHICLES",
                    "Click Rear Bumper of Red Sedan -> Front Bumper of Blue Pickup Truck!");
            }
        }
        if (lf == 117)
        {
            rope.ClearScriptedPreview();
            int towLimbs = rope.ScriptedCreateRope(sedanPos + new Vector3(0f, 0.15f, 2.0f), pickupPos + new Vector3(0f, 0.15f, -2.2f));
            SetShowcaseBanner(
                $"TOW ROPE TIED ({towLimbs} THICK LIMBS) · GROUND-ONLY DRIVING!",
                "Driving Red Sedan With WASD + SHIFT Boost — Physically Tows the Blue Pickup Behind It!");
        }
        if (lf == 124)
        {
            services.SetTool(ToolKind.Interact);
            interact.ScriptedEnterVehicleAt(sedanPos, showToast: false);
        }
        if (lf is >= 126 and <= 246)
        {
            // Drive straight forward & gentle right turn (GROUND-ONLY, zero flying!) pulling the roped Pickup behind!
            float steer = lf >= 198 ? -0.45f : 0.0f;
            interact.SetScriptedDriveInput(throttle: 1.0f, steer: steer, handbrake: false, boost: true);
        }
        if (lf >= 247)
        {
            interact.SetScriptedDriveInput(throttle: 0f, steer: 0f, handbrake: true, boost: false);
            if (lf == 250)
            {
                SetShowcaseBanner(
                    "SPACE HANDBRAKE · SOLID ROPE WITH FULL COLLISION!",
                    "Zero Flying Cars — Clean Ground Driving, Thick Solid Rope & Live Collision!");
            }
        }

        float towT = SmoothStep01((lf - 96) / 185.0f);
        services.Camera?.FocusOn(
            new Vector3(Mathf.Lerp(sedanPos.X + 1.5f, sedanPos.X + 4.0f, towT), 1.4f, Mathf.Lerp(laneZ + 2.0f, layout.MiniWoodCenter.Z - 2.0f, towT)),
            Mathf.Lerp(26.5f, 31.0f, towT));
    }

    // =========================================================================
    // Chapter 2: Multi-Colored Classic Balloons (10 Solid Colors With Smooth Shading!)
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
        Vector3 woodMiniTop = ToGdVec(layout.MiniWoodCenter) + new Vector3(0f, 1.35f, 0f);

        if (lf == 0)
        {
            services.SetTool(ToolKind.Balloon);
            services.SetStressOverlay(false, showToast: false);
            balloon.ClearAllBalloons();
            tc.Rope.ClearAllRopes();
            tc.Interact.ExitVehicle(showToast: false);
            SetShowcaseBanner(
                "CLASSIC SOLID-COLOR BALLOONS · SMOOTH 3D SHADING!",
                "Plump Teardrop Silhouette · 10 Rich Solid Colors With Soft Natural Shading!");
        }

        // Phase A (10..80): Attach colorful 5-balloon bouquet to Red Sport Sedan AND single balloons onto Wood Mini-Cabin!
        if (lf == 14)
        {
            balloon.ScriptedAttachBalloons(sedanPos, count: 5);
            SetShowcaseBanner(
                "5-BALLOON BOUQUET LIFTING THE RED SPORT SEDAN!",
                "Classic Solid-Color Balloons With Smooth Shading Pull Upward With Real Buoyancy!");
        }
        if (lf == 36)
        {
            balloon.ScriptedAttachBalloons(pickupPos, count: 6);
            SetShowcaseBanner(
                "LIFTING BOTH CARS STRAIGHT INTO THE SKY!",
                "6 Classic Solid-Color Balloons Hoist the Blue Pickup Truck Right Off the Ground!");
        }
        if (lf == 64)
        {
            // Right-click 5-balloon cluster on the Brick Mini-House roof -> rips a brick chunk right off & carries it skyward!
            balloon.ScriptedAttachBalloons(brickMiniTop, count: 5);
            SetShowcaseBanner(
                "BALLOONS RIPPING A BRICK CHUNK OFF THE HOUSE!",
                "3+ Balloons on a Static Structure Pull a Voxel Chunk Loose & Float It Skyward!");
        }
        if (lf == 92)
        {
            // Tie 10 colorful balloons (two 5-packs!) onto the massive 5.8-ton Fuel Tanker Semi!
            balloon.ScriptedAttachBalloons(tankerPos + new Vector3(0f, 0f, -1.8f), count: 5);
            balloon.ScriptedAttachBalloons(tankerPos + new Vector3(0f, 0f, +2.0f), count: 5);
            SetShowcaseBanner(
                "10 COLORFUL BALLOONS LIFTING THE FUEL TANKER SEMI!",
                "Every Object Responds to Real Mass-Aware Upward Buoyancy Pull!");
        }
        if (lf == 124)
        {
            // Tie a festive bouquet to the Wood Mini-Cabin too!
            balloon.ScriptedAttachBalloons(woodMiniTop, count: 4);
        }

        // Phase C (205..287): Press R to POP ALL BALLOONS -> colorful confetti bursts & everything crashes back down!
        if (lf == 205)
        {
            balloon.PopAllBalloons();
            SetShowcaseBanner(
                "PRESSED [R] · POPPED ALL BALLOONS!",
                "Colorful Confetti Bursts Mid-Air — Floating Cars, Truck & Brick Chunks Crash Back Down!");
        }

        float camT = SmoothStep01(lf / 220.0f);
        float lookY = lf < 205 ? Mathf.Lerp(1.6f, 6.2f, camT) : Mathf.Lerp(6.2f, 2.2f, SmoothStep01((lf - 205) / 55.0f));
        services.Camera?.FocusOn(
            new Vector3(Mathf.Lerp(-1.2f, 0.8f, camT), lookY, Mathf.Lerp(laneZ - 1.5f, layout.MiniWoodCenter.Z + 2.5f, camT)),
            Mathf.Lerp(30.0f, 38.0f, camT));
    }
}
