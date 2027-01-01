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
    // Chapter 1: Unified-Color Ravine & Real Structural Opening (No Deletion!)
    // =========================================================================
    private void StepIqChapter1RealRavineOpening(
        SandboxServices services,
        EarthquakeTool quake,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 miniCenter = ToGdVec(layout.MiniBrickCenter);
        Vector3 heroCenter = ToGdVec(layout.HeroBuildingCenter);

        // 0..145: Open clean single-color ravine directly beneath the row of 5 mini-structures!
        // Mini-structures sit completely inside the 3.9m opening -> detach 100% INTACT (zero disappearing voxels!)
        // and physically plunge straight down into the open -5.25m chasm!
        if (lf <= 145)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.Earthquake);
                quake.ClearAllQuakes();
                SetShowcaseBanner(
                    "EARTHQUAKE RAVINE · SINGLE-COLOR WALLS & REAL OPENING",
                    "Zero Multi-Color Patches · Zero Deleted Building Parts — Structures Actually Fall Into the Open Chasm!");
            }
            if (lf is >= 5 and <= 13)
                quake.SetScriptedAimPreview(miniCenter, yawDeg: 0f);
            if (lf == 14)
            {
                quake.ClearScriptedAimPreview();
                quake.TriggerEarthquake(miniCenter, faultYawDeg: 0f, customHalfLen: 14.5f, customMaxHalfWidth: 2.05f);
            }
            if (lf == 42)
            {
                SetShowcaseBanner(
                    "REAL PHYSICAL OPENING (-5.25m DEEP)",
                    "Unsupported Mini-Houses Detach 100% Intact & Fall Straight Into the Clean Ground-Colored Chasm!");
            }
            if (lf == 98)
            {
                SetShowcaseBanner(
                    "TECTONIC CLOSURE — NOTHING DISAPPEARS",
                    "Chasm Slides Back Shut · Fallen Structures Heave Upward Onto Restored Solid Ground!");
            }

            float camT = SmoothStep01(lf / 140.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(-1.2f, 1.4f, camT), 1.3f, miniCenter.Z + 1.0f),
                Mathf.Lerp(30.0f, 33.5f, camT));
            return;
        }

        // 146..287: Open a clean ravine right beneath the 2-Story Hero Building!
        // Outer walls resting on solid ground flanking the chasm STAY SUPPORTED & bridge over the actual opening!
        int hLf = lf - 146;
        if (hLf == 0)
        {
            SetShowcaseBanner(
                "REAL STRUCTURAL SUPPORT OVER OPEN RAVINE",
                "Opening a Chasm Under the 2-Story Hero Building — Grounded Flanks Support the Span Without Deleting Anything!");
        }
        if (hLf is >= 5 and <= 13)
            quake.SetScriptedAimPreview(heroCenter, yawDeg: 0f);
        if (hLf == 14)
        {
            quake.ClearScriptedAimPreview();
            quake.TriggerEarthquake(heroCenter, faultYawDeg: 0f, customHalfLen: 10.5f, customMaxHalfWidth: 1.75f);
            SetShowcaseBanner(
                "BUILDING BRIDGING ACROSS THE ACTUAL RAVINE OPENING",
                "Zero Vanishing Voxels — Supported Outer Pillars Hold Up the Upper Floors Over the Chasm!");
        }
        if (hLf == 94)
        {
            SetShowcaseBanner(
                "RAVINE CLOSED · GROUND 100% RESTORED",
                "Seamless Single-Color Voxel Ravine Complete");
        }

        float hCamT = SmoothStep01(hLf / 138.0f);
        services.Camera?.FocusOn(
            new Vector3(heroCenter.X, 2.2f, heroCenter.Z + 0.8f),
            Mathf.Lerp(26.0f, 29.5f, hCamT));
    }

    // =========================================================================
    // Chapter 2: Interact Tool -> WASD in Sandbox View -> R (F5 Follow Cam) + Tooltips!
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

        // Phase A (0..92, 3.8s): Click Red Sport Sedan with Interact -> Live Tooltips Pop Up ->
        // Drive with WASD in Sandbox View ("Your View") smashing straight through Glass Wall & Mini Glass Pavilion!
        if (lf == 0)
        {
            services.SetTool(ToolKind.Interact);
            interact.ExitVehicle(showToast: false);
            services.Camera?.FocusOn(new Vector3(layout.WoodWallCenter.X, 1.0f, layout.GlassWallCenter.Z + 1.5f), 29.5f);
            SetShowcaseBanner(
                "NEW TOOL: INTERACT · DRIVABLE VOXEL CARS & TRUCKS",
                "Click Any Sedan, Pickup, or Fuel Tanker with Interact to Hop In & Drive With WASD!");
        }
        if (lf == 14)
        {
            interact.ScriptedEnterVehicleAt(sedanStart, showToast: false);
            SetShowcaseBanner(
                "DRIVING IN YOUR SANDBOX VIEW (WASD) · LIVE TOOLTIPS",
                "Drive Right From Your Normal View — Live Keybind Tooltips Appear Automatically Above the Dock!");
        }
        if (lf is >= 16 and <= 91)
        {
            // Accelerate straight forward (-Z) blasting through Glass Wall & Glass Pavilion!
            interact.SetScriptedDriveInput(throttle: 1.0f, steer: 0.0f);
        }

        // Phase B (92..188, 4.0s): Hop into Blue Pickup Truck & press R -> Minecraft F5-style 3rd-Person Follow Cam!
        // Plows straight through Wood Wall AND Wood Mini-Cabin in F5 3rd-person follow cam!
        if (lf == 92)
        {
            interact.ExitVehicle(showToast: false);
            interact.ScriptedEnterVehicleAt(pickupStart, showToast: false);
            interact.SetCameraMode(VehicleCameraMode.ThirdPersonFollow, showToast: false);
            SetShowcaseBanner(
                "PRESSED [R] · MINECRAFT-F5 3RD-PERSON FOLLOW CAMERA!",
                "Smooth Trailing Camera Follows Your Truck Through the Wood Wall & Cabin — Press [R] Anytime to Swap Back!");
        }
        if (lf is >= 94 and <= 165)
        {
            interact.SetScriptedDriveInput(throttle: 1.0f, steer: 0.0f);
        }
        if (lf is >= 166 and <= 187)
        {
            // Smooth right turn toward the Hero Building in 3rd-person follow view!
            interact.SetScriptedDriveInput(throttle: 0.85f, steer: -0.75f);
        }

        // Phase C (188..287, 4.1s): Hop into the massive 10-Wheel Fuel Tanker Semi in F5 Follow Cam [R] & plow Brick Wall & Brick House!
        if (lf == 188)
        {
            interact.ExitVehicle(showToast: false);
            interact.ScriptedEnterVehicleAt(tankerStart, showToast: false);
            interact.SetCameraMode(VehicleCameraMode.ThirdPersonFollow, showToast: false);
            SetShowcaseBanner(
                "INTERACT · FUEL TANKER SEMI IN 3RD-PERSON FOLLOW CAM [R]",
                "10-Wheel Heavy Semi Plows Straight Through Brick Wall & Brick Mini-House With Full Voxel Destruction!");
        }
        if (lf is >= 190 and <= 275)
        {
            interact.SetScriptedDriveInput(throttle: 1.0f, steer: 0.0f);
        }
        if (lf >= 276)
        {
            interact.SetScriptedDriveInput(throttle: 0f, steer: 0f, handbrake: true);
        }
    }
}
