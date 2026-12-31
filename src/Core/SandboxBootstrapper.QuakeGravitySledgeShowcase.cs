using System;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Core;

/// <summary>
/// Unhurried 36.0s (864 frames @ 24 fps, 3 parallel chapters of 288f = 12.0s each, 1.0x real-time)
/// standardized showcase for the 3 new demolition tools across ALL 5 Material Walls, ALL 5 Mini-Structures,
/// and the 2-Story Hero Building:
///   - Chapter 1 (288f = 12.0s): EARTHQUAKE VOXEL RAVINE — rips jagged 0.125m voxel chasms through the 5 Walls/Minis
///     AND the 2-Story Hero Building, holds open as walls &amp; debris tumble down into the trench, then closes back &amp; restores the ground!
///   - Chapter 2 (288f = 12.0s): GRAVITY WELL (LIFT vs CRUSH) — Cyan LIFT vortex levitates walls &amp; mini-cabins into a
///     spinning mid-air halo then drops them crashing down; Crimson CRUSH hyper-gravity pancakes the 2-Story Hero Building flat!
///   - Chapter 3 (288f = 12.0s): 3D SLEDGEHAMMER — crisp close-up forged-steel swings smashing Glass, Wood, Brick,
///     Concrete &amp; Steel walls, Mini-Structures, and the 2-Story Hero Building!
/// Triggered via <c>--record-video-qgs=&lt;dir&gt;</c> with optional <c>--qgs-chapter=&lt;1..3&gt;</c>.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int QgsChapter1Frames = 288; // 12.0s: Earthquake Voxel Ravine (Open -> Collapse -> Close & Restore)
    private const int QgsChapter2Frames = 288; // 12.0s: Gravity Well (Cyan LIFT -> Drop, then Crimson CRUSH Hero House)
    private const int QgsChapter3Frames = 288; // 12.0s: 3D Sledgehammer across 5 Walls, Minis & Hero Building
    private const int VideoQgsTotalFrames = QgsChapter1Frames + QgsChapter2Frames + QgsChapter3Frames;

    private bool _videoQgsMode;
    private int _videoQgsChapter;

    private static int GetQgsChapterFrameCount(int chapter) => chapter switch
    {
        1 => QgsChapter1Frames,
        2 => QgsChapter2Frames,
        3 => QgsChapter3Frames,
        _ => VideoQgsTotalFrames
    };

    private (int Chapter, int LocalFrame) ResolveQgsChapterFrame(int f)
    {
        if (_videoQgsChapter is >= 1 and <= 3)
            return (_videoQgsChapter, f);

        if (f < QgsChapter1Frames) return (1, f);
        if (f < QgsChapter1Frames + QgsChapter2Frames) return (2, f - QgsChapter1Frames);
        return (3, f - QgsChapter1Frames - QgsChapter2Frames);
    }

    private void StepQgsVideoTimeline(SandboxServices services, int f)
    {
        SingleWeaponShowcaseLayout? layout = _singleWeaponLayout;
        ToolController? tc = ToolController.Instance;
        if (layout == null || tc == null)
            return;

        var (chapter, lf) = ResolveQgsChapterFrame(f);
        if (chapter == 1)
            StepQgsChapter1Earthquake(services, tc.Earthquake, layout, lf);
        else if (chapter == 2)
            StepQgsChapter2GravityWell(services, tc.GravityWell, layout, lf);
        else
            StepQgsChapter3Sledgehammer(services, tc.Sledgehammer, layout, lf);
    }

    // =========================================================================
    // Chapter 1: Earthquake Voxel Ravine (Open -> Collapse In -> Close & Restore)
    // =========================================================================
    private void StepQgsChapter1Earthquake(
        SandboxServices services,
        EarthquakeTool quake,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 miniCenter = ToGdVec(layout.MiniBrickCenter);
        Vector3 heroCenter = ToGdVec(layout.HeroBuildingCenter);

        // 0..140: Quake #1 tears a 19m jagged voxel ravine straight across all 5 Mini-Structures!
        if (lf <= 140)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.Earthquake);
                quake.ClearAllQuakes();
                SetShowcaseBanner(
                    "NEW TOOL: EARTHQUAKE VOXEL RAVINE",
                    "Jagged 0.125m Voxel Chasm Tears Open Under All 5 Mini-Structures — Watch Debris Fall In & Ground Close Back!");
            }
            if (lf is >= 6 and <= 15)
                quake.SetScriptedAimPreview(miniCenter, yawDeg: 0f);
            if (lf == 16)
            {
                quake.ClearScriptedAimPreview();
                quake.TriggerEarthquake(miniCenter, faultYawDeg: 0f, customHalfLen: 14.5f, customMaxHalfWidth: 1.85f);
            }
            if (lf == 56)
            {
                SetShowcaseBanner(
                    "SEISMIC VOXEL RAVINE WIDE OPEN (-5.25m DEEP)",
                    "Stepped Voxel Bedrock Walls Exposed · Shattered Cabins & Bunkers Tumbling Into the Chasm");
            }
            if (lf == 96)
            {
                SetShowcaseBanner(
                    "TECTONIC CLOSURE & GROUND RESTORATION",
                    "Voxel Chasm Walls Slide Back Together — Crushing Trapped Rubble & Restoring Solid Ground!");
            }

            float camT = SmoothStep01(lf / 135.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(-1.5f, 1.5f, camT), 1.4f, miniCenter.Z + 1.2f),
                Mathf.Lerp(31.0f, 34.0f, camT));
            return;
        }

        // 141..287: Quake #2 tears straight through the 2-Story Hero Building, holds open, then closes & restores the floor!
        int hLf = lf - 141;
        if (hLf == 0)
        {
            SetShowcaseBanner(
                "EARTHQUAKE STRIKE · 2-STORY HERO BUILDING",
                "Fault Line Aimed Straight Through the Center of the 2-Story Building");
        }
        if (hLf is >= 6 and <= 17)
            quake.SetScriptedAimPreview(heroCenter, yawDeg: 18f);
        if (hLf == 18)
        {
            quake.ClearScriptedAimPreview();
            quake.TriggerEarthquake(heroCenter, faultYawDeg: 18f, customHalfLen: 10.5f, customMaxHalfWidth: 1.90f);
            SetShowcaseBanner(
                "VOXEL RAVINE SPLITTING HERO BUILDING IN HALF",
                "Floors & Brick Walls Crashing Down Into the Deep Voxel Chasm");
        }
        if (hLf == 96)
        {
            SetShowcaseBanner(
                "RAVINE CLOSING BACK SHUT · FLOOR RESTORED",
                "Tectonic Jaws Seal the Chasm Seamlessly — Wrecked Hero Building Left Standing Above Restored Ground");
        }

        float camH = SmoothStep01(hLf / 135.0f);
        services.Camera?.FocusOn(
            new Vector3(heroCenter.X + Mathf.Lerp(-1.2f, 1.0f, camH), 2.2f, heroCenter.Z + 1.2f),
            Mathf.Lerp(29.0f, 33.0f, camH));
    }

    // =========================================================================
    // Chapter 2: Dual-Mode Gravity Well (Cyan LIFT vs Crimson CRUSH)
    // =========================================================================
    private void StepQgsChapter2GravityWell(
        SandboxServices services,
        GravityWellTool gw,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 liftTarget = new(
            (layout.MiniWoodCenter.X + layout.MiniBrickCenter.X) * 0.5f,
            0.25f,
            layout.MiniBrickCenter.Z);
        Vector3 heroCenter = ToGdVec(layout.HeroBuildingCenter);

        // 0..143: LIFT Mode (Cyan Anti-Gravity Vortex) over Mini Wood Cabin + Mini Brick Bunker + Walls -> Drop Crash!
        if (lf <= 143)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.GravityWell);
                gw.ClearAllWells();
                SetShowcaseBanner(
                    "NEW TOOL: GRAVITY WELL · MODE 1: LIFT (ANTI-GRAVITY)",
                    "Right-Click Toggles LIFT vs CRUSH · Cyan Vortex Rips Roofs & Walls Skyward Into a Spinning Halo!");
            }
            if (lf is >= 6 and <= 15)
                gw.SetScriptedAimPreview(liftTarget, GravityWellMode.Lift);
            if (lf == 16)
            {
                gw.ClearScriptedAimPreview();
                gw.SpawnGravityWell(liftTarget, GravityWellMode.Lift, customDurationSec: 4.1f, customRadius: 8.6f);
            }
            if (lf == 72)
            {
                SetShowcaseBanner(
                    "ZERO-G LEVITATION VORTEX IN ACTION",
                    "Detached Roof Slabs, Bricks & Timber Orbiting Weightlessly 6m High in Mid-Air");
            }
            if (lf == 116)
            {
                SetShowcaseBanner(
                    "ANTI-GRAVITY FIELD RELEASED — FREE-FALL CRASH!",
                    "Normal Gravity Returns Instantly — Levitating Rubble Slams Back Onto the Concrete Plaza");
            }

            float camT = SmoothStep01(lf / 138.0f);
            services.Camera?.FocusOn(
                new Vector3(liftTarget.X, Mathf.Lerp(2.4f, 4.8f, MathF.Sin(camT * MathF.PI)), liftTarget.Z + 1.5f),
                Mathf.Lerp(31.0f, 36.0f, camT));
            return;
        }

        // 144..287: CRUSH Mode (Crimson Hyper-Gravity) over the 2-Story Hero Building!
        int cLf = lf - 144;
        if (cLf == 0)
        {
            gw.ClearAllWells();
            SetShowcaseBanner(
                "GRAVITY WELL · MODE 2: CRUSH (HYPER-GRAVITY)",
                "Crimson Singularity Slams Downward at -54 m/s² — Pancaking the Entire 2-Story Hero Building!");
        }
        if (cLf is >= 6 and <= 15)
            gw.SetScriptedAimPreview(heroCenter, GravityWellMode.Crush);
        if (cLf == 16)
        {
            gw.ClearScriptedAimPreview();
            gw.SpawnGravityWell(heroCenter, GravityWellMode.Crush, customDurationSec: 4.4f, customRadius: 7.8f);
        }
        if (cLf == 78)
        {
            SetShowcaseBanner(
                "HYPER-GRAVITY TOP-DOWN STRUCTURAL PANCAKE",
                "Roof, 2nd Story & Brick Walls Compressed Straight Downward Into Flattened Rubble");
        }

        float camC = SmoothStep01(cLf / 135.0f);
        services.Camera?.FocusOn(
            new Vector3(heroCenter.X, Mathf.Lerp(3.2f, 2.0f, camC), heroCenter.Z + 1.2f),
            Mathf.Lerp(30.0f, 33.0f, camC));
    }

    // =========================================================================
    // Chapter 3: 3D Sledgehammer across All 5 Material Walls, Minis & Hero House
    // =========================================================================
    private void StepQgsChapter3Sledgehammer(
        SandboxServices services,
        SledgehammerTool sledge,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 wallGlass = ToGdVec(layout.GlassWallCenter) + new Vector3(0f, 0.1f, 0.25f);
        Vector3 wallWood = ToGdVec(layout.WoodWallCenter) + new Vector3(0f, 0.1f, 0.25f);
        Vector3 wallBrick = ToGdVec(layout.BrickWallCenter) + new Vector3(0f, 0.1f, 0.25f);
        Vector3 wallConcrete = ToGdVec(layout.ConcreteWallCenter) + new Vector3(0f, 0.1f, 0.25f);
        Vector3 wallSteel = ToGdVec(layout.SteelWallCenter) + new Vector3(0f, 0.1f, 0.25f);
        Vector3 miniBrick = ToGdVec(layout.MiniBrickCenter) + new Vector3(0f, 0.2f, 1.25f);
        Vector3 heroFront = ToGdVec(layout.HeroBuildingCenter) + new Vector3(-2.6f, -1.1f, 3.35f);
        Vector3 swingInto = new(0f, 0f, -1f);

        if (lf == 0)
        {
            services.SetTool(ToolKind.Sledgehammer);
            sledge.ClearActiveState();
            SetShowcaseBanner(
                "NEW TOOL: 3D HEAVY DEMOLITION SLEDGEHAMMER",
                "Left-Click Fast Swings · Right-Click Heavy Overhead Smash — Testing All 5 Material Walls!");
        }

        // Timed crisp sledgehammer hits across all 5 walls, mini bunker, and Hero Building!
        if (lf == 10) sledge.SetScriptedHover(wallGlass, swingInto);
        if (lf == 18) sledge.StartSwingAt(wallGlass, swingInto, isHeavy: false);

        if (lf == 46) sledge.StartSwingAt(wallWood, swingInto, isHeavy: false);
        if (lf == 62) sledge.StartSwingAt(wallWood + new Vector3(0.55f, 0.35f, 0f), swingInto, isHeavy: true);

        if (lf == 86)
        {
            SetShowcaseBanner(
                "SLEDGEHAMMER vs BRICK, CONCRETE & STEEL",
                "Pops Mortar-Bound Bricks · Heavy Overhead Smash Caves Concrete · Sparks Off Structural Steel!");
            sledge.StartSwingAt(wallBrick, swingInto, isHeavy: false);
        }
        if (lf == 102) sledge.StartSwingAt(wallBrick + new Vector3(-0.35f, 0.25f, 0f), swingInto, isHeavy: true);

        if (lf == 128) sledge.StartSwingAt(wallConcrete, swingInto, isHeavy: true);
        if (lf == 156) sledge.StartSwingAt(wallSteel, swingInto, isHeavy: true);

        if (lf == 184)
        {
            SetShowcaseBanner(
                "SLEDGEHAMMER BREACHING MINI BUNKER & HERO HOUSE",
                "Heavy Overhead Smashes Knocking Bricks & Glass Flying Backward With Metallic Sparks");
            sledge.StartSwingAt(miniBrick, swingInto, isHeavy: true);
        }
        if (lf == 216) sledge.StartSwingAt(heroFront, swingInto, isHeavy: true);
        if (lf == 238) sledge.StartSwingAt(heroFront + new Vector3(1.4f, 0.35f, 0f), swingInto, isHeavy: true);
        if (lf == 260) sledge.StartSwingAt(heroFront + new Vector3(2.8f, 0.10f, 0f), swingInto, isHeavy: true);

        // Smooth camera tracking right onto each sledgehammer impact so the 3D hammer swing reads crystal-clear!
        Vector3 focus;
        float dist;
        if (lf < 42) { focus = wallGlass; dist = 14.5f; }
        else if (lf < 80) { focus = wallWood; dist = 14.5f; }
        else if (lf < 120) { focus = wallBrick; dist = 14.5f; }
        else if (lf < 148) { focus = wallConcrete; dist = 14.5f; }
        else if (lf < 176) { focus = wallSteel; dist = 14.5f; }
        else if (lf < 208) { focus = miniBrick; dist = 16.0f; }
        else { focus = heroFront + new Vector3(1.4f, 0.5f, -0.8f); dist = 19.5f; }

        services.Camera?.FocusOn(focus, dist);
    }
}
