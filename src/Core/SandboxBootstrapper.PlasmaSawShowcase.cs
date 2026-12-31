using System;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Core;

/// <summary>
/// Unhurried, one-at-a-time Standardized Single-Weapon Showcase for Tool [0] Plasma Saw
/// (<c>--record-video-plasmasaw=&lt;dir&gt;</c> with optional <c>--plasmasaw-chapter=&lt;1..3&gt;</c>):
///   - Chapter 1 (288f = 12.0s): Arena Overview + Row 1 All 5 Architectural Walls (Glass, Wood, Brick, Concrete, Steel)
///   - Chapter 2 (312f = 13.0s): Row 2 All 5 Pure Single-Material Mini Structures (Glass, Wood, Brick, Concrete, Steel)
///   - Chapter 3 (264f = 11.0s): Row 3 Full 2-Story Multi-Material Hero Building (Laser Plane Slice + Freehand Cut + calm aftermath)
/// Total: 864 frames = 36.0s @ 24 fps, true 1.0x real-time, zero forced rewind.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int PlasmaSawChapter1Frames = 288; // 12.0s: Overview + 5 Architectural Walls
    private const int PlasmaSawChapter2Frames = 312; // 13.0s: 5 Pure Single-Material Mini Structures
    private const int PlasmaSawChapter3Frames = 264; // 11.0s: 2-Story Hero Building + calm aftermath
    private const int VideoPlasmaSawTotalFrames =
        PlasmaSawChapter1Frames + PlasmaSawChapter2Frames + PlasmaSawChapter3Frames;

    private bool _videoPlasmaSawMode;
    private int _videoPlasmaSawChapter; // 0 = full 3-chapter run, 1..3 = single chapter

    private static int GetPlasmaSawChapterFrameCount(int chapter) => chapter switch
    {
        1 => PlasmaSawChapter1Frames,
        2 => PlasmaSawChapter2Frames,
        3 => PlasmaSawChapter3Frames,
        _ => VideoPlasmaSawTotalFrames
    };

    private (int Chapter, int LocalFrame) ResolvePlasmaSawChapterFrame(int f)
    {
        if (_videoPlasmaSawChapter is >= 1 and <= 3)
            return (_videoPlasmaSawChapter, f);

        if (f < PlasmaSawChapter1Frames)
            return (1, f);
        f -= PlasmaSawChapter1Frames;
        if (f < PlasmaSawChapter2Frames)
            return (2, f);
        f -= PlasmaSawChapter2Frames;
        return (3, f);
    }

    private void StepPlasmaSawVideoTimeline(SandboxServices services, int f)
    {
        PlasmaSawTool? saw = ToolController.Instance?.PlasmaSaw;
        SingleWeaponShowcaseLayout? layout = _singleWeaponLayout;
        if (layout == null || saw == null)
            return;

        var (chapter, lf) = ResolvePlasmaSawChapterFrame(f);
        if (chapter == 1)
            StepPlasmaSawChapter1Walls(services, saw, layout, lf);
        else if (chapter == 2)
            StepPlasmaSawChapter2MiniStructures(services, saw, layout, lf);
        else
            StepPlasmaSawChapter3HeroBuilding(services, saw, layout, lf);
    }

    // -------------------------------------------------------------------------
    // Chapter 1 (288f = 12.0s): Overview + All 5 Wall Types (ONE AT A TIME!)
    // -------------------------------------------------------------------------
    private void StepPlasmaSawChapter1Walls(
        SandboxServices services,
        PlasmaSawTool saw,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 glassCenter = ToGdVec(layout.GlassWallCenter) + new Vector3(0.0f, 0.15f, 0.25f);
        Vector3 woodCenter = ToGdVec(layout.WoodWallCenter) + new Vector3(0.0f, 0.15f, 0.28f);
        Vector3 brickCenter = ToGdVec(layout.BrickWallCenter) + new Vector3(0.0f, 0.10f, 0.28f);
        Vector3 concreteCenter = ToGdVec(layout.ConcreteWallCenter) + new Vector3(0.0f, 0.10f, 0.28f);
        Vector3 steelCenter = ToGdVec(layout.SteelWallCenter) + new Vector3(0.0f, 0.10f, 0.28f);

        // 0..31 (1.33s): Wide arena overview with [0] Plasma active in HUD
        if (lf <= 31)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.PlasmaSaw);
                saw.ClearActiveState();
                saw.SetHeavyKerf(false, showToast: false);
                SetShowcaseBanner(
                    "WEAPON SHOWCASE: [0] PLASMA SAW",
                    "Superheated Freehand Beam & Straight Laser Plane Slice  ·  5 Walls · 5 Mini Structures · Hero Building");
            }

            float t = SmoothStep01(lf / 31.0f);
            Vector3 target = new Vector3(Mathf.Lerp(0.0f, -14.0f, t * 0.50f), 2.0f, Mathf.Lerp(2.0f, 11.5f, t * 0.70f));
            services.Camera?.FocusOn(target, Mathf.Lerp(43.0f, 22.0f, t));
            return;
        }

        // 32..79 (2.0s): Wall 1 — Glass Curtain (touch triggers instant connected glass ripple cascade!)
        if (lf <= 79)
        {
            if (lf == 32)
            {
                SetShowcaseBanner(
                    "ROW 1 · WALL 1 OF 5 · GLASS CURTAIN",
                    "Plasma Blade Vaporizes Contact Point -> Ripples & Shatters Every Connected Pane");
            }

            float t = SmoothStep01((lf - 32) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-7.0f, -14.0f, t), 1.6f, Mathf.Lerp(8.8f, 15.0f, t)), Mathf.Lerp(22.0f, 14.5f, t));

            if (lf >= 44 && lf <= 54)
            {
                float u = (lf - 44) / 10.0f;
                Vector3 pt = glassCenter + new Vector3(Mathf.Lerp(-0.75f, 0.75f, u), 0.10f, 0.0f);
                saw.SetScriptedFreehandCut(pt, Vector3.Back, Vector3.Forward, heavyKerf: false);
            }
            else if (lf == 55)
            {
                saw.StopScriptedFreehandCut();
            }
            return;
        }

        // 80..127 (2.0s): Wall 2 — Cedar Timber (fast diagonal freehand plasma slice -> scorches, ignites & splits!)
        if (lf <= 127)
        {
            if (lf == 80)
            {
                SetShowcaseBanner(
                    "ROW 1 · WALL 2 OF 5 · CEDAR TIMBER",
                    "Freehand Plasma Beam Slices Clean Diagonal Kerf -> Ignites Cut Timber & Topples Upper Half");
            }

            float t = SmoothStep01((lf - 80) / 11.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-14.0f, -7.0f, t), 1.7f, 15.0f), 14.5f);

            if (lf >= 90 && lf <= 108)
            {
                float u = (lf - 90) / 18.0f;
                Vector3 pt = woodCenter + new Vector3(Mathf.Lerp(-1.65f, 1.65f, u), Mathf.Lerp(-0.35f, 0.55f, u), 0.0f);
                saw.SetScriptedFreehandCut(pt, Vector3.Back, Vector3.Forward, heavyKerf: false);
            }
            else if (lf == 109)
            {
                saw.StopScriptedFreehandCut();
            }
            return;
        }

        // 128..175 (2.0s): Wall 3 — Red Brick Masonry (RMB Laser Plane Slice guide -> sweeps horizontally across!)
        if (lf <= 175)
        {
            if (lf == 128)
            {
                SetShowcaseBanner(
                    "ROW 1 · WALL 3 OF 5 · RED BRICK MASONRY",
                    "Right-Click Laser Plane Slice Cuts Straight Across Brick Wall -> Clean Top-Half Detachment");
            }

            float t = SmoothStep01((lf - 128) / 11.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-7.0f, 0.0f, t), 1.7f, 15.0f), 14.5f);

            Vector3 a = brickCenter + new Vector3(-1.75f, 0.05f, 0.0f);
            Vector3 b = brickCenter + new Vector3(1.75f, 0.05f, 0.0f);
            if (lf >= 136 && lf <= 145)
            {
                saw.SetScriptedLaserPreview(a, b);
            }
            else if (lf == 146)
            {
                saw.ClearScriptedLaserPreview();
                saw.StartLaserPlaneSlice(a, b, Vector3.Forward, PlasmaSawMath.PrecisionKerfRadiusMeters);
            }
            return;
        }

        // 176..223 (2.0s): Wall 4 — Reinforced Concrete + Rebar (Heavy Kerf slice sparking through rebar!)
        if (lf <= 223)
        {
            if (lf == 176)
            {
                saw.SetHeavyKerf(true, showToast: false);
                SetShowcaseBanner(
                    "ROW 1 · WALL 4 OF 5 · REINFORCED CONCRETE",
                    "Heavy-Kerf Plasma Blade Chews Through Poured Concrete & Embedded Steel Rebar With Sparks");
            }

            float t = SmoothStep01((lf - 176) / 11.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(0.0f, 7.0f, t), 1.7f, 15.0f), 14.5f);

            if (lf >= 186 && lf <= 208)
            {
                float u = (lf - 186) / 22.0f;
                Vector3 pt = concreteCenter + new Vector3(Mathf.Lerp(-1.70f, 1.70f, u), Mathf.Lerp(0.35f, -0.25f, u), 0.0f);
                saw.SetScriptedFreehandCut(pt, Vector3.Back, Vector3.Forward, heavyKerf: true);
            }
            else if (lf == 209)
            {
                saw.StopScriptedFreehandCut();
            }
            return;
        }

        // 224..287 (2.67s): Wall 5 — Riveted Structural Steel + Pullback Comparing All 5 Sliced Walls!
        if (lf == 224)
        {
            SetShowcaseBanner(
                "ROW 1 · WALL 5 OF 5 · STRUCTURAL STEEL",
                "Sustained Heavy Plasma Cuts Right Through Solid Structural Steel With White-Hot Sparks");
        }

        if (lf <= 262)
        {
            float t = SmoothStep01((lf - 224) / 10.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(7.0f, 14.0f, t), 1.7f, 15.0f), 14.5f);

            // Sustained slow sweep so Structural Steel (high thermal resistance) visibly sparks white-hot & severs cleanly!
            if (lf >= 232 && lf <= 258)
            {
                float u = (lf - 232) / 26.0f;
                Vector3 pt = steelCenter + new Vector3(Mathf.Lerp(-1.70f, 1.70f, u), 0.15f, 0.0f);
                saw.SetScriptedFreehandCut(pt, Vector3.Back, Vector3.Forward, heavyKerf: true);
            }
            else if (lf == 259)
            {
                saw.StopScriptedFreehandCut();
            }
        }
        else
        {
            saw.StopScriptedFreehandCut();
            float t = SmoothStep01((lf - 262) / 25.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(14.0f, 0.0f, t), 1.7f, 15.0f), Mathf.Lerp(14.5f, 33.0f, t));
        }
    }

    // -------------------------------------------------------------------------
    // Chapter 2 (312f = 13.0s): All 5 Single-Material Mini Structures (ONE BY ONE!)
    // -------------------------------------------------------------------------
    private void StepPlasmaSawChapter2MiniStructures(
        SandboxServices services,
        PlasmaSawTool saw,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 mGlass = ToGdVec(layout.MiniGlassCenter) + new Vector3(0.0f, 0.15f, 1.05f);
        Vector3 mWood = ToGdVec(layout.MiniWoodCenter) + new Vector3(0.0f, 0.25f, 1.15f);
        Vector3 mBrick = ToGdVec(layout.MiniBrickCenter) + new Vector3(0.0f, 0.20f, 1.15f);
        Vector3 mConcrete = ToGdVec(layout.MiniConcreteCenter) + new Vector3(0.0f, 0.10f, 1.15f);
        Vector3 mSteel = ToGdVec(layout.MiniSteelCenter) + new Vector3(0.0f, 0.15f, 1.15f);

        // 0..57 (2.4s): Mini 1 — Pure Glass Pavilion
        if (lf <= 57)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.PlasmaSaw);
                saw.ClearActiveState();
                saw.SetHeavyKerf(false, showToast: false);
                SetShowcaseBanner(
                    "ROW 2 · MINI STRUCTURE 1 OF 5 · PURE GLASS PAVILION",
                    "Plasma Touch Shatters All 4 Glass Walls & Skylight In Instant Ripple Cascade");
            }

            services.Camera?.FocusOn(new Vector3(-14.0f, 1.6f, 3.5f), 14.5f);
            if (lf >= 14 && lf <= 24)
            {
                float u = (lf - 14) / 10.0f;
                saw.SetScriptedFreehandCut(mGlass + new Vector3(Mathf.Lerp(-0.6f, 0.6f, u), 0.1f, 0f), Vector3.Back, Vector3.Forward, heavyKerf: false);
            }
            else if (lf == 25)
            {
                saw.StopScriptedFreehandCut();
            }
            return;
        }

        // 58..119 (2.58s): Mini 2 — Pure Cedar Cabin (Laser Plane Slice cuts roof & upper walls -> ignites & collapses!)
        if (lf <= 119)
        {
            if (lf == 58)
            {
                SetShowcaseBanner(
                    "ROW 2 · MINI STRUCTURE 2 OF 5 · PURE CEDAR CABIN",
                    "Laser Plane Slice Severs Cedar Cabin Diagonally -> Flames Catch Freshly Cut Timber");
            }

            float t = SmoothStep01((lf - 58) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-14.0f, -7.0f, t), 1.8f, 3.5f), 14.5f);

            Vector3 a = mWood + new Vector3(-1.45f, -0.25f, 0.0f);
            Vector3 b = mWood + new Vector3(1.45f, 0.95f, 0.0f);
            if (lf >= 68 && lf <= 77)
                saw.SetScriptedLaserPreview(a, b);
            else if (lf == 78)
            {
                saw.ClearScriptedLaserPreview();
                saw.StartLaserPlaneSlice(a, b, Vector3.Forward, PlasmaSawMath.HeavyKerfRadiusMeters);
            }
            return;
        }

        // 120..181 (2.58s): Mini 3 — Pure Red Brick Bunker (Horizontal Laser Plane Slice shears upper masonry & roof!)
        if (lf <= 181)
        {
            if (lf == 120)
            {
                SetShowcaseBanner(
                    "ROW 2 · MINI STRUCTURE 3 OF 5 · PURE RED BRICK BUNKER",
                    "Horizontal Laser Plane Slice Severs Brick Walls Clean Through -> Roof Topples In");
            }

            float t = SmoothStep01((lf - 120) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-7.0f, 0.0f, t), 1.7f, 3.5f), 14.5f);

            Vector3 a = mBrick + new Vector3(-1.55f, 0.15f, 0.0f);
            Vector3 b = mBrick + new Vector3(1.55f, 0.15f, 0.0f);
            if (lf >= 130 && lf <= 139)
                saw.SetScriptedLaserPreview(a, b);
            else if (lf == 140)
            {
                saw.ClearScriptedLaserPreview();
                saw.StartLaserPlaneSlice(a, b, Vector3.Forward, PlasmaSawMath.HeavyKerfRadiusMeters);
            }
            return;
        }

        // 182..243 (2.58s): Mini 4 — Pure Concrete Monolith (Heavy-kerf plasma cuts both front concrete piers!)
        if (lf <= 243)
        {
            if (lf == 182)
            {
                saw.SetHeavyKerf(true, showToast: false);
                SetShowcaseBanner(
                    "ROW 2 · MINI STRUCTURE 4 OF 5 · PURE CONCRETE MONOLITH",
                    "Heavy Plasma Saw Slices Straight Across Reinforced Concrete Piers");
            }

            float t = SmoothStep01((lf - 182) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(0.0f, 7.0f, t), 1.7f, 3.5f), 14.5f);

            if (lf >= 194 && lf <= 220)
            {
                float u = (lf - 194) / 26.0f;
                Vector3 pt = mConcrete + new Vector3(Mathf.Lerp(-1.55f, 1.55f, u), 0.10f, 0.0f);
                saw.SetScriptedFreehandCut(pt, Vector3.Back, Vector3.Forward, heavyKerf: true);
            }
            else if (lf == 221)
            {
                saw.StopScriptedFreehandCut();
            }
            return;
        }

        // 244..311 (2.83s): Mini 5 — Pure Structural Steel Shelter + Pullback Across All 5 Mini Structures!
        if (lf == 244)
        {
            SetShowcaseBanner(
                "ROW 2 · MINI STRUCTURE 5 OF 5 · PURE STRUCTURAL STEEL",
                "Heavy Plasma Blade Severs Steel Columns In Molten Sparks -> Comparing All 5 Mini Structures");
        }

        if (lf <= 284)
        {
            float t = SmoothStep01((lf - 244) / 11.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(7.0f, 14.0f, t), 1.7f, 3.5f), 14.5f);

            if (lf >= 254 && lf <= 281)
            {
                float u = (lf - 254) / 27.0f;
                Vector3 pt = mSteel + new Vector3(Mathf.Lerp(-1.55f, 1.55f, u), 0.25f, 0.0f);
                saw.SetScriptedFreehandCut(pt, Vector3.Back, Vector3.Forward, heavyKerf: true);
            }
            else if (lf == 282)
            {
                saw.StopScriptedFreehandCut();
            }
        }
        else
        {
            saw.StopScriptedFreehandCut();
            float t = SmoothStep01((lf - 284) / 27.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(14.0f, 0.0f, t), 1.7f, 3.5f), Mathf.Lerp(14.5f, 33.5f, t));
        }
    }

    // -------------------------------------------------------------------------
    // Chapter 3 (264f = 11.0s): Full 2-Story Multi-Material Hero Building!
    // -------------------------------------------------------------------------
    private void StepPlasmaSawChapter3HeroBuilding(
        SandboxServices services,
        PlasmaSawTool saw,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 heroCenter = ToGdVec(layout.HeroBuildingCenter);

        // 0..75 (3.17s): Massive Laser Plane Slice Straight Across 2nd-Story Timber & Glass Facade!
        if (lf <= 75)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.PlasmaSaw);
                saw.ClearActiveState();
                saw.SetHeavyKerf(true, showToast: false);
                SetShowcaseBanner(
                    "ROW 3 · 2-STORY HERO BUILDING · LASER PLANE SLICE",
                    "Right-Click Laser Slice Cuts Straight Across the Entire 2nd-Story Timber & Glass Facade");
            }

            float t = SmoothStep01(lf / 20.0f);
            services.Camera?.FocusOn(heroCenter + new Vector3(0.2f, 0.2f, 1.2f), Mathf.Lerp(23.0f, 19.5f, t));

            Vector3 a = heroCenter + new Vector3(-4.1f, 0.85f, 3.25f);
            Vector3 b = heroCenter + new Vector3(4.1f, 1.35f, 3.25f);
            if (lf >= 18 && lf <= 31)
                saw.SetScriptedLaserPreview(a, b);
            else if (lf == 32)
            {
                saw.ClearScriptedLaserPreview();
                saw.StartLaserPlaneSlice(a, b, Vector3.Forward, PlasmaSawMath.HeavyKerfRadiusMeters);
            }
            return;
        }

        // 76..155 (3.33s): Freehand Heavy Plasma Saw Slicing Ground-Floor Load Piers -> Cooks Off Barrel & Topples Upper Floors!
        if (lf <= 155)
        {
            if (lf == 76)
            {
                SetShowcaseBanner(
                    "ROW 3 · HERO BUILDING · FREEHAND PIER DEMOLITION",
                    "Slicing Ground-Floor Brick & Concrete Load Piers Superheats Barrels & Triggers Collapse");
            }

            float t = SmoothStep01((lf - 76) / 18.0f);
            services.Camera?.FocusOn(heroCenter + new Vector3(Mathf.Lerp(0.2f, -0.4f, t), -0.3f, 1.4f), Mathf.Lerp(19.5f, 21.0f, t));

            // Sweep freehand across the entire ground-floor front facade from West Brick Pier to East Pier + Barrel!
            if (lf >= 86 && lf <= 136)
            {
                float u = (lf - 86) / 50.0f;
                Vector3 pt = heroCenter + new Vector3(Mathf.Lerp(-3.9f, 3.8f, u), -1.25f + MathF.Sin(u * Mathf.Pi) * 0.25f, 3.25f);
                saw.SetScriptedFreehandCut(pt, Vector3.Back, Vector3.Forward, heavyKerf: true);
            }
            else if (lf == 137)
            {
                saw.StopScriptedFreehandCut();
            }
            return;
        }

        // 156..263 (4.5s): Unhurried Calm Aftermath Orbit — Zero Forced Rewind!
        if (lf == 156)
        {
            saw.StopScriptedFreehandCut();
            SetShowcaseBanner(
                "PLASMA SAW SHOWCASE · CALM AFTERMATH",
                "Scorched Surgical Kerfs, Burning Cut Timber, Severed Steel & Collapsed 2-Story Ruin");
        }

        float ot = SmoothStep01((lf - 156) / 107.0f);
        float yaw = Mathf.Lerp(38.0f, 20.0f, ot);
        SetCinemaCamera(services, heroCenter + new Vector3(0.0f, -0.2f, 0.5f), Mathf.Lerp(21.0f, 25.5f, ot), yaw, -26.5f);
    }
}
