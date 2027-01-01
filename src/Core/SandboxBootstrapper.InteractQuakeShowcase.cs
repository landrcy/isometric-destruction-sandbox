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
        ToolKind initialTool = _videoIqChapter == 2 ? ToolKind.Interact : ToolKind.Earthquake;
        InitializeSingleWeaponShowcaseArena(services, initialTool);

        // Stamp all 3 drivable micro-voxel vehicles cleanly spaced with open runways facing the 5 material test walls!
        if (_videoIqChapter != 1 && services.Structural is IVoxelSandboxEngine voxel && _singleWeaponLayout != null)
        {
            float laneZ = _singleWeaponLayout.GlassWallCenter.Z + 7.2f;
            // Facing -Z (yawDeg = 270 -> rotSteps=3 -> forward = (0, 0, -1)) aimed right at the 5 walls & mini-houses!
            voxel.StampVoxelVehicle("sedan", new Vector3(_singleWeaponLayout.GlassWallCenter.X, 0f, laneZ), yawDeg: 270f, spawnEmbeddedFuelCores: false);
            voxel.StampVoxelVehicle("pickup", new Vector3(_singleWeaponLayout.WoodWallCenter.X, 0f, laneZ + 0.4f), yawDeg: 270f, spawnEmbeddedFuelCores: false);
            voxel.StampVoxelVehicle("tanker", new Vector3(_singleWeaponLayout.BrickWallCenter.X, 0f, laneZ + 4.4f), yawDeg: 270f, spawnEmbeddedFuelCores: true);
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
            StepIqChapter1RealRavineOpening(services, tc.Earthquake, layout, lf);
        else
            StepIqChapter2InteractVehicles(services, tc.Interact, layout, lf);
    }

    // =========================================================================
    // Chapter 1: Earthquake Seismic Stress Wave (Stress X-Ray) & Real Ravine Opening
    // =========================================================================
    private void StepIqChapter1RealRavineOpening(
        SandboxServices services,
        EarthquakeTool quake,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 miniCenter = ToGdVec(layout.MiniBrickCenter);
        Vector3 heroCenter = ToGdVec(layout.HeroBuildingCenter);

        // 0..145: Open clean single-color ravine under 5 mini-structures with live Stress X-Ray showing
        // seismic shear stress lighting up neighboring walls while unsupported mini-houses fall intact into the chasm!
        if (lf <= 145)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.Earthquake);
                services.SetStressOverlay(false, showToast: false);
                quake.ClearAllQuakes();
                SetShowcaseBanner(
                    "EARTHQUAKE · LIVE SEISMIC STRUCTURAL STRESS & RAVINE",
                    "Placing a Quake Surges Real Seismic Load Through Nearby & Spanning Structures!");
            }
            if (lf is >= 5 and <= 13)
                quake.SetScriptedAimPreview(miniCenter, yawDeg: 0f);
            if (lf == 14)
            {
                quake.ClearScriptedAimPreview();
                services.SetStressOverlay(true, showToast: false);
                quake.TriggerEarthquake(miniCenter, faultYawDeg: 0f, customHalfLen: 14.5f, customMaxHalfWidth: 2.05f);
                SetShowcaseBanner(
                    "STRESS X-RAY [V] · SEISMIC SHEAR & FATIGUE WAVE",
                    "Yellow/Orange/Crimson Stress Spikes Across Flanking Walls · Unsupported Mini-Houses Drop Into the Chasm!");
            }
            if (lf == 74)
            {
                services.SetStressOverlay(false, showToast: false);
                SetShowcaseBanner(
                    "NATURAL PBR VIEW · REAL CHASM & ZERO VANISHING VOXELS",
                    "Clean Single-Color Opening Closes Back Shut & Restores the Ground!");
            }

            float camT = SmoothStep01(lf / 140.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(-1.2f, 1.4f, camT), 1.3f, miniCenter.Z + 1.0f),
                Mathf.Lerp(30.0f, 33.5f, camT));
            return;
        }

        // 146..287: Open seismic fault directly beneath the 2-Story Hero Building!
        // Stress X-Ray reveals vivid yellow/orange/crimson seismic stress surging up both stories,
        // shattering glass windows & cracking overloaded masonry spans right into the real chasm!
        int hLf = lf - 146;
        if (hLf == 0)
        {
            services.SetStressOverlay(false, showToast: false);
            SetShowcaseBanner(
                "SEISMIC STRESS ON 2-STORY HERO BUILDING",
                "Watch Real Structural Stress Surge Through the Building as the Fault Opens Underneath!");
        }
        if (hLf is >= 5 and <= 13)
            quake.SetScriptedAimPreview(heroCenter, yawDeg: 0f);
        if (hLf == 14)
        {
            quake.ClearScriptedAimPreview();
            services.SetStressOverlay(true, showToast: false);
            quake.TriggerEarthquake(heroCenter, faultYawDeg: 0f, customHalfLen: 10.5f, customMaxHalfWidth: 1.85f);
            SetShowcaseBanner(
                "HERO BUILDING UNDER PEAK SEISMIC LOAD (STRESS X-RAY ON)",
                "Amplified Gravity + Lateral Shear Shatter Glass & Overload Bridging Masonry Spans!");
        }
        if (hLf == 84)
        {
            services.SetStressOverlay(false, showToast: false);
            SetShowcaseBanner(
                "SEISMIC AFTERMATH & RAVINE CLOSURE",
                "Stress Relaxes Smoothly as the Fault Seals · Damaged Masonry Remains Physical!");
        }

        float hCamT = SmoothStep01(hLf / 138.0f);
        services.Camera?.FocusOn(
            new Vector3(heroCenter.X, 2.2f, heroCenter.Z + 0.8f),
            Mathf.Lerp(26.0f, 29.5f, hCamT));
    }

    // =========================================================================
    // Chapter 2: Interact Vehicles — Climb Over Rubble, SPACE Rocket Flight & Sky-Slam!
    // =========================================================================
    private void StepIqChapter2InteractVehicles(
        SandboxServices services,
        InteractTool interact,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        float laneZ = layout.GlassWallCenter.Z + 7.2f;
        Vector3 sedanStart = new(layout.GlassWallCenter.X, 0.55f, laneZ);
        Vector3 pickupStart = new(layout.WoodWallCenter.X, 0.65f, laneZ + 0.4f);
        Vector3 tankerStart = new(layout.BrickWallCenter.X, 0.95f, laneZ + 4.4f);

        // Phase A (0..82, 3.4s): Red Sport Sedan in Sandbox View — SHIFT Boost + Climb Cleanly Over Rubble & Glass Wall!
        if (lf == 0)
        {
            services.SetTool(ToolKind.Interact);
            services.SetStressOverlay(false, showToast: false);
            interact.ExitVehicle(showToast: false);
            services.Camera?.FocusOn(new Vector3(layout.WoodWallCenter.X, 1.4f, layout.GlassWallCenter.Z + 1.0f), 30.0f);
            SetShowcaseBanner(
                "INTERACT VEHICLES · CLIMB RUBBLE, JUMP & ROCKET FLIGHT!",
                "WASD Drive/Air-Steer · SPACE Jump / Hold to Fly · SHIFT Boost · R F5 Follow Cam!");
        }
        if (lf == 8)
        {
            interact.ScriptedEnterVehicleAt(sedanStart, showToast: false);
            SetShowcaseBanner(
                "RED SPORT SEDAN · SHIFT TURBO BOOST + RUBBLE CLIMBING",
                "Smashes Glass Wall & Climbs Smoothly Right Over Fallen Rubble Without Snagging!");
        }
        if (lf is >= 10 and <= 64)
        {
            interact.SetScriptedDriveInput(throttle: 1.0f, steer: 0.0f, flyOrJump: false, boost: true);
        }
        if (lf is >= 65 and <= 81)
        {
            interact.SetScriptedDriveInput(throttle: 0.45f, steer: 0.0f, flyOrJump: false, boost: false);
        }

        // Phase B (82..182, 4.2s): Blue Pickup Truck in Minecraft F5 3rd-Person Follow Cam [R] —
        // Holds SPACE to fly cleanly OVER the Wood Wall & Wood Mini-Cabin with the arena visible below!
        if (lf == 82)
        {
            interact.ExitVehicle(showToast: false);
            interact.ScriptedEnterVehicleAt(pickupStart, showToast: false);
            interact.SetCameraMode(VehicleCameraMode.ThirdPersonFollow, showToast: false);
            SetShowcaseBanner(
                "HOLD [SPACE] TO FLY · BLUE PICKUP IN F5 FOLLOW CAM [R]!",
                "Glowing Underbody Rocket Thrusters Lift You Cleanly Over Walls & Houses With Full Air-Steering!");
        }
        if (lf is >= 84 and <= 104)
        {
            // Crisp rocket climb right up & over the Wood Wall & Wood Mini-Cabin (~7-9m altitude)!
            interact.SetScriptedDriveInput(throttle: 0.90f, steer: -0.15f, flyOrJump: true, boost: true);
        }
        if (lf is >= 105 and <= 140)
        {
            // Glide & bank gracefully across the arena right above the rooftops!
            interact.SetScriptedDriveInput(throttle: 0.65f, steer: -0.45f, flyOrJump: false, boost: false);
        }
        if (lf is >= 141 and <= 181)
        {
            // Touch down & steer smoothly back into the arena!
            interact.SetScriptedDriveInput(throttle: 0.70f, steer: -0.55f, flyOrJump: false, boost: false);
        }

        // Phase C (182..287, 4.4s): Massive 10-Wheel Fuel Tanker Semi in F5 Follow Cam [R] —
        // Rocket-launches over the Brick Wall & Brick House and SKY-SLAMS directly into the 2-Story Hero Building roof!
        if (lf == 182)
        {
            interact.ExitVehicle(showToast: false);
            interact.ScriptedEnterVehicleAt(tankerStart, showToast: false);
            interact.SetCameraMode(VehicleCameraMode.ThirdPersonFollow, showToast: false);
            SetShowcaseBanner(
                "FLYING FUEL TANKER SEMI · ROCKET LAUNCH & SKY-SLAM!",
                "Hold [SPACE] + [SHIFT] to Launch Over the Brick House & Slam Straight Through the Hero Building Roof!");
        }
        if (lf is >= 184 and <= 200)
        {
            // Controlled rocket climb (~7-9m) straight over Brick Wall & Mini-House toward Hero Building!
            interact.SetScriptedDriveInput(throttle: 0.92f, steer: 0.0f, flyOrJump: true, boost: true);
        }
        if (lf is >= 201 and <= 268)
        {
            // Cut thrusters right above the 2-Story Hero Building -> massive kinetic SKY-SLAM into the roof!
            interact.SetScriptedDriveInput(throttle: 0.25f, steer: 0.0f, flyOrJump: false, boost: false);
            if (lf == 216)
            {
                SetShowcaseBanner(
                    "SKY-SLAM IMPACT · CRUSHING RIGHT THROUGH THE ROOF!",
                    "High-Altitude Vehicle Drops Deliver Kinetic Impact Smashes Through Multi-Story Roofs!");
            }
        }
        if (lf >= 269)
        {
            interact.SetScriptedDriveInput(throttle: 0f, steer: 0f, flyOrJump: false, boost: false);
        }
    }
}
