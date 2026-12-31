using System;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Core;

/// <summary>
/// Unhurried, one-at-a-time Standardized Single-Weapon Showcase for Tool [9] Molotov Cocktail
/// (<c>--record-video-molotov=&lt;dir&gt;</c> with optional <c>--molotov-chapter=&lt;1..3&gt;</c>):
///   - Chapter 1 (312f = 13.0s): Arena Overview + Row 1 All 5 Architectural Walls (one at a time!)
///   - Chapter 2 (360f = 15.0s): Row 2 All 5 Pure Single-Material Mini Structures (one at a time!)
///   - Chapter 3 (336f = 14.0s): Row 3 Full 2-Story Multi-Material Hero Building + calm aftermath orbit!
/// Total: 1,008 frames = 42.0s @ 24 fps, true 1.0x real-time, zero forced rewind.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int MolotovChapter1Frames = 312; // 13.0s: Overview + 5 Walls (one by one)
    private const int MolotovChapter2Frames = 360; // 15.0s: 5 Pure Single-Material Mini Structures (one by one)
    private const int MolotovChapter3Frames = 336; // 14.0s: 2-Story Hero Building (strike by strike + calm aftermath)
    private const int MolotovChapter4Frames = 360; // 15.0s: Dedicated Liquid Molotov Multi-Surface Splash, Wall Drip & Roof Pouring Showcase
    private const int VideoMolotovTotalFrames = MolotovChapter1Frames + MolotovChapter2Frames + MolotovChapter3Frames; // 1,008f = 42.0s

    private bool _videoMolotovMode;
    private int _videoMolotovChapter; // 0 = full continuous 3-chapter run, 1..3 = standalone chapter, 4 = multi-surface liquid demo
    private SingleWeaponShowcaseLayout? _singleWeaponLayout;
    private ExplosiveBarrelBody?[] _heroBarrels = new ExplosiveBarrelBody?[2];

    private static int GetMolotovChapterFrameCount(int chapter) => chapter switch
    {
        1 => MolotovChapter1Frames,
        2 => MolotovChapter2Frames,
        3 => MolotovChapter3Frames,
        4 => MolotovChapter4Frames,
        _ => VideoMolotovTotalFrames
    };

    private void InitializeSingleWeaponShowcaseArena(SandboxServices services, ToolKind activeTool)
    {
        if (services.Structural is not IVoxelSandboxEngine voxel)
            return;

        services.Props?.ClearProps();
        services.ElementalFire?.ExtinguishAll();
        services.FluidWater?.ClearAllWater();
        services.TimeRewind?.ClearHistory();

        _singleWeaponLayout = voxel.StampVoxelSingleWeaponShowcaseArena();
        _initialPieces = voxel.TotalSolidVoxels;

        IPropManager? props = services.Props;
        if (props != null && _singleWeaponLayout != null)
        {
            string heroPropId = activeTool == ToolKind.ShockwaveGrenade ? "drop_weight" : "explosive_barrel";
            for (int i = 0; i < _singleWeaponLayout.HeroBarrelPositions.Length && i < _heroBarrels.Length; i++)
            {
                NumVec3 p = _singleWeaponLayout.HeroBarrelPositions[i];
                _heroBarrels[i] = props.SpawnProp(heroPropId, new Vector3(p.X, p.Y, p.Z), rotDeg: 22f * i) as ExplosiveBarrelBody;
            }
        }

        services.SetTool(activeTool);
        services.SuppressToolHoverPreviews = true;
        if (!services.HudVisible)
            services.ToggleHudVisible();

        BuildWeaponsShowcaseBanner();
        GD.Print($"[SandboxBootstrapper] Stamped Single-Weapon Showcase Arena ({activeTool}, chapter={_videoMolotovChapter}): {_singleWeaponLayout?.TotalVoxelsStamped:N0} voxels (walls={_singleWeaponLayout?.WallVoxels:N0}, minis={_singleWeaponLayout?.MiniStructureVoxels:N0}, hero={_singleWeaponLayout?.HeroBuildingVoxels:N0}).");
    }

    private static Vector3 ToGdVec(NumVec3 v) => new(v.X, v.Y, v.Z);

    private static float SmoothStep01(float x)
    {
        float t = Mathf.Clamp(x, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private (int Chapter, int LocalFrame) ResolveMolotovChapterFrame(int f)
    {
        if (_videoMolotovChapter is >= 1 and <= 4)
            return (_videoMolotovChapter, f);

        if (f < MolotovChapter1Frames)
            return (1, f);
        f -= MolotovChapter1Frames;
        if (f < MolotovChapter2Frames)
            return (2, f);
        f -= MolotovChapter2Frames;
        return (3, f);
    }

    private void StepMolotovVideoTimeline(SandboxServices services, int f)
    {
        MolotovTool? molotov = ToolController.Instance?.Molotov;
        SingleWeaponShowcaseLayout? layout = _singleWeaponLayout;
        if (layout == null)
            return;

        var (chapter, lf) = ResolveMolotovChapterFrame(f);
        if (chapter == 1)
            StepMolotovChapter1Walls(services, molotov, layout, lf);
        else if (chapter == 2)
            StepMolotovChapter2MiniStructures(services, molotov, layout, lf);
        else if (chapter == 3)
            StepMolotovChapter3HeroBuilding(services, molotov, layout, lf);
        else
            StepMolotovChapter4LiquidSurfaces(services, molotov, layout, lf);
    }

    // -------------------------------------------------------------------------
    // Chapter 1 (312f = 13.0s): Overview + All 5 Wall Types (ONE AT A TIME!)
    // -------------------------------------------------------------------------
    private void StepMolotovChapter1Walls(SandboxServices services, MolotovTool? molotov, SingleWeaponShowcaseLayout layout, int lf)
    {
        Vector3 glassTarget = ToGdVec(layout.GlassWallCenter) + new Vector3(0.0f, 0.05f, 0.10f);
        Vector3 woodTarget = ToGdVec(layout.WoodWallCenter) + new Vector3(-0.35f, 0.05f, 0.18f);
        Vector3 brickTarget = ToGdVec(layout.BrickWallCenter) + new Vector3(0.0f, 0.25f, 0.18f);
        Vector3 concreteTarget = ToGdVec(layout.ConcreteWallCenter) + new Vector3(0.0f, 0.25f, 0.22f);
        Vector3 steelTarget = ToGdVec(layout.SteelWallCenter) + new Vector3(0.0f, 0.25f, 0.18f);

        // 0..35 (1.5s): Wide studio overview showing all 3 tiers
        if (lf <= 35)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.Molotov);
                SetShowcaseBanner(
                    "NEW WEAPON: [9] MOLOTOV COCKTAIL",
                    "5 Architectural Walls · 5 Single-Material Mini Structures · 2-Story Hero Building");
            }

            float t = SmoothStep01(lf / 35.0f);
            Vector3 target = new Vector3(Mathf.Lerp(0.0f, -14.0f, t * 0.40f), 2.0f, Mathf.Lerp(2.0f, 11.5f, t * 0.65f));
            services.Camera?.FocusOn(target, Mathf.Lerp(43.0f, 26.0f, t));
            return;
        }

        // 36..95 (2.5s): Wall 1 — Glass Curtain (close view: shatter + glass dust + small growing oil fire!)
        if (lf <= 95)
        {
            if (lf == 36)
            {
                SetShowcaseBanner(
                    "ROW 1 · WALL 1 OF 5 · GLASS CURTAIN",
                    "Direct Hit Shatters Glass Bay With Cyan Dust · Small Flame Starts & Burning Oil Spreads");
            }

            float t = SmoothStep01((lf - 36) / 14.0f);
            Vector3 camTarget = new Vector3(Mathf.Lerp(-5.6f, -14.0f, t), 1.6f, Mathf.Lerp(8.2f, 15.0f, t));
            services.Camera?.FocusOn(camTarget, Mathf.Lerp(26.0f, 15.5f, t));

            if (lf >= 42 && lf <= 49)
                molotov?.SetScriptedAimPreview(glassTarget + new Vector3(2.2f, 3.6f, 5.2f), glassTarget, Vector3.Back);
            if (lf == 50)
            {
                molotov?.ClearScriptedAimPreview();
                molotov?.ThrowMolotov(glassTarget + new Vector3(2.2f, 3.6f, 5.2f), glassTarget);
            }
            return;
        }

        // 96..155 (2.5s): Wall 2 — Cedar Timber Cabin Wall (small start -> oil spreads -> wood catches fire!)
        if (lf <= 155)
        {
            if (lf == 96)
            {
                SetShowcaseBanner(
                    "ROW 1 · WALL 2 OF 5 · CEDAR TIMBER",
                    "Fire Starts Small · Burning Oil Spreads Along Porch & Ignites Cedar Planks");
            }

            float t = SmoothStep01((lf - 96) / 14.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-14.0f, -7.0f, t), 1.6f, 15.0f), 15.5f);

            if (lf >= 102 && lf <= 109)
                molotov?.SetScriptedAimPreview(woodTarget + new Vector3(2.2f, 3.6f, 5.2f), woodTarget, Vector3.Back);
            if (lf == 110)
            {
                molotov?.ClearScriptedAimPreview();
                molotov?.ThrowMolotov(woodTarget + new Vector3(2.2f, 3.6f, 5.2f), woodTarget);
            }
            return;
        }

        // 156..203 (2.0s): Wall 3 — Running-Bond Red Brick
        if (lf <= 203)
        {
            if (lf == 156)
            {
                SetShowcaseBanner(
                    "ROW 1 · WALL 3 OF 5 · RED BRICK MASONRY",
                    "Burning Oil Spreads Across Footing · Fireproof Brick Stands Firm & Gathers Soot");
            }

            float t = SmoothStep01((lf - 156) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-7.0f, 0.0f, t), 1.6f, 15.0f), 15.5f);

            if (lf == 168)
                molotov?.ThrowMolotov(brickTarget + new Vector3(2.0f, 3.7f, 5.2f), brickTarget);
            return;
        }

        // 204..251 (2.0s): Wall 4 — Reinforced Concrete + Rebar
        if (lf <= 251)
        {
            if (lf == 204)
            {
                SetShowcaseBanner(
                    "ROW 1 · WALL 4 OF 5 · REINFORCED CONCRETE",
                    "Oil Puddle Expands & Flames Grow · Concrete Panel Resists Heat Completely");
            }

            float t = SmoothStep01((lf - 204) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(0.0f, 7.0f, t), 1.6f, 15.0f), 15.5f);

            if (lf == 216)
                molotov?.ThrowMolotov(concreteTarget + new Vector3(2.0f, 3.7f, 5.2f), concreteTarget);
            return;
        }

        // 252..311 (2.5s): Wall 5 — Riveted Steel + calm wide pullback across all 5 walls
        if (lf == 252)
        {
            SetShowcaseBanner(
                "ROW 1 · WALL 5 OF 5 · RIVETED STRUCTURAL STEEL",
                "Steel Bulkhead Shrugs Off Blaze · Pulling Back To Compare All 5 Wall Materials");
        }
        if (lf <= 282)
        {
            float t = SmoothStep01((lf - 252) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(7.0f, 14.0f, t), 1.6f, 15.0f), 15.5f);
            if (lf == 264)
                molotov?.ThrowMolotov(steelTarget + new Vector3(2.0f, 3.7f, 5.2f), steelTarget);
        }
        else
        {
            float t = SmoothStep01((lf - 282) / 29.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(14.0f, 0.0f, t), 1.7f, 15.0f), Mathf.Lerp(15.5f, 32.5f, t));
        }
    }

    // -------------------------------------------------------------------------
    // Chapter 2 (360f = 15.0s): All 5 Single-Material Mini Structures (ONE BY ONE!)
    // -------------------------------------------------------------------------
    private void StepMolotovChapter2MiniStructures(SandboxServices services, MolotovTool? molotov, SingleWeaponShowcaseLayout layout, int lf)
    {
        Vector3 mGlass = ToGdVec(layout.MiniGlassCenter) + new Vector3(0.0f, 0.15f, 0.72f);
        Vector3 mWoodFront = ToGdVec(layout.MiniWoodCenter) + new Vector3(-0.30f, 0.15f, 1.05f);
        Vector3 mWoodRoof = ToGdVec(layout.MiniWoodCenter) + new Vector3(0.25f, 1.05f, 0.0f);
        Vector3 mBrick = ToGdVec(layout.MiniBrickCenter) + new Vector3(0.0f, 0.35f, 1.15f);
        Vector3 mConcrete = ToGdVec(layout.MiniConcreteCenter) + new Vector3(0.0f, 0.35f, 1.15f);
        Vector3 mSteel = ToGdVec(layout.MiniSteelCenter) + new Vector3(0.0f, 0.35f, 1.15f);

        // 0..77 (3.25s): Mini Structure 1 — Pure Glass Pavilion (full glass cascade + cyan glass dust + growing oil fire)
        if (lf <= 77)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.Molotov);
                SetShowcaseBanner(
                    "ROW 2 · MINI STRUCTURE 1 OF 5 · PURE GLASS PAVILION",
                    "Molotov Smashes & Cascades Through Entire Glass Structure With Frosty Glass Dust");
            }

            services.Camera?.FocusOn(new Vector3(-14.0f, 1.4f, 3.5f), 14.5f);

            if (lf >= 10 && lf <= 19)
                molotov?.SetScriptedAimPreview(mGlass + new Vector3(2.2f, 3.5f, 5.0f), mGlass, Vector3.Back);
            if (lf == 20)
            {
                molotov?.ClearScriptedAimPreview();
                molotov?.ThrowMolotov(mGlass + new Vector3(2.2f, 3.5f, 5.0f), mGlass);
            }
            return;
        }

        // 78..167 (3.75s): Mini Structure 2 — Pure Cedar Wood Cabin (small fire grows & spreads across entire cabin!)
        if (lf <= 167)
        {
            if (lf == 78)
            {
                SetShowcaseBanner(
                    "ROW 2 · MINI STRUCTURE 2 OF 5 · PURE CEDAR WOOD CABIN",
                    "Small Impact Flame Spreads Outward With Oil · Engulfing & Charring Pure Timber");
            }

            float t = SmoothStep01((lf - 78) / 14.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-14.0f, -7.0f, t), 1.5f, 3.5f), 14.5f);

            if (lf >= 86 && lf <= 93)
                molotov?.SetScriptedAimPreview(mWoodFront + new Vector3(2.2f, 3.5f, 5.0f), mWoodFront, Vector3.Back);
            if (lf == 94)
            {
                molotov?.ClearScriptedAimPreview();
                molotov?.ThrowMolotov(mWoodFront + new Vector3(2.2f, 3.5f, 5.0f), mWoodFront);
            }
            if (lf == 118)
                molotov?.ThrowMolotov(mWoodRoof + new Vector3(2.2f, 3.8f, 4.8f), mWoodRoof);
            return;
        }

        // 168..223 (2.33s): Mini Structure 3 — Pure Red Brick Bunker
        if (lf <= 223)
        {
            if (lf == 168)
            {
                SetShowcaseBanner(
                    "ROW 2 · MINI STRUCTURE 3 OF 5 · PURE RED BRICK BUNKER",
                    "Growing Oil Blaze & Soot Stain · Pure Brick Structure Remains Intact");
            }

            float t = SmoothStep01((lf - 168) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-7.0f, 0.0f, t), 1.5f, 3.5f), 14.5f);

            if (lf == 180)
                molotov?.ThrowMolotov(mBrick + new Vector3(2.0f, 3.6f, 5.0f), mBrick);
            return;
        }

        // 224..279 (2.33s): Mini Structure 4 — Pure Concrete Monolith Pavilion
        if (lf <= 279)
        {
            if (lf == 224)
            {
                SetShowcaseBanner(
                    "ROW 2 · MINI STRUCTURE 4 OF 5 · PURE CONCRETE MONOLITH",
                    "Spreading Burning Oil Slick Around Monolith Concrete · Zero Structural Loss");
            }

            float t = SmoothStep01((lf - 224) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(0.0f, 7.0f, t), 1.5f, 3.5f), 14.5f);

            if (lf == 236)
                molotov?.ThrowMolotov(mConcrete + new Vector3(2.0f, 3.6f, 5.0f), mConcrete);
            return;
        }

        // 280..359 (3.33s): Mini Structure 5 — Pure Structural Steel Shelter + calm wide comparison
        if (lf == 280)
        {
            SetShowcaseBanner(
                "ROW 2 · MINI STRUCTURE 5 OF 5 · PURE STRUCTURAL STEEL",
                "Oil Burns Around Steel Shelter · Comparing All 5 Single-Material Mini Structures");
        }
        if (lf <= 316)
        {
            float t = SmoothStep01((lf - 280) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(7.0f, 14.0f, t), 1.5f, 3.5f), 14.5f);
            if (lf == 292)
                molotov?.ThrowMolotov(mSteel + new Vector3(2.0f, 3.6f, 5.0f), mSteel);
        }
        else
        {
            if (lf == 324)
            {
                SetShowcaseBanner(
                    "ROW 2 AFTERMATH · 5 SINGLE-MATERIAL MINI STRUCTURES",
                    "Glass Shattered · Pure Cedar Cabin Blazing · Brick, Concrete & Steel Endure");
            }
            float t = SmoothStep01((lf - 316) / 43.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(14.0f, -1.0f, t), 1.6f, 3.5f), Mathf.Lerp(14.5f, 32.5f, t));
        }
    }

    // -------------------------------------------------------------------------
    // Chapter 3 (336f = 14.0s): 2-Story Multi-Material Hero Building (ONE BY ONE + AFTERMATH!)
    // -------------------------------------------------------------------------
    private void StepMolotovChapter3HeroBuilding(SandboxServices services, MolotovTool? molotov, SingleWeaponShowcaseLayout layout, int lf)
    {
        Vector3 eastPorchBarrel = new Vector3(2.95f, 0.70f, -6.15f);
        Vector3 westPorchBarrel = new Vector3(-2.95f, 0.70f, -6.15f);
        Vector3 upperWestWindow = new Vector3(-2.10f, 4.00f, -7.20f);
        Vector3 upperEastWindow = new Vector3(2.10f, 4.00f, -7.20f);
        Vector3 rooftopSkylight = new Vector3(0.0f, 5.85f, -10.30f);

        // 0..31 (1.33s): Intact Hero 2-Story Building establish
        if (lf <= 31)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.Molotov);
                SetShowcaseBanner(
                    "ROW 3 · 2-STORY MULTI-MATERIAL HERO BUILDING",
                    "Brick/Steel/Concrete Ground · Cedar Timber 2nd Floor · Glass Curtain · Shingle Roof");
            }
            services.Camera?.FocusOn(new Vector3(0.0f, 3.1f, -9.8f), 22.0f);
            return;
        }

        // 32..107 (3.17s): Strike 1 — Front Porch & Twin Barrels (oil spreads & cooks off barrel with colored brick/wood dust!)
        if (lf <= 107)
        {
            if (lf == 32)
            {
                SetShowcaseBanner(
                    "HERO BUILDING · STRIKE 1 · CEDAR PORCH & LOADING BARRELS",
                    "Growing Burning Oil Ignites Timber Porch & Cooks Off Explosive Barrels");
            }
            float t = SmoothStep01((lf - 32) / 20.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(0.0f, 0.5f, t), 2.5f, Mathf.Lerp(-9.8f, -7.8f, t)), Mathf.Lerp(22.0f, 19.5f, t));

            if (lf >= 34 && lf <= 41)
                molotov?.SetScriptedAimPreview(eastPorchBarrel + new Vector3(2.5f, 3.8f, 5.2f), eastPorchBarrel, Vector3.Up);
            if (lf == 42)
            {
                molotov?.ClearScriptedAimPreview();
                molotov?.ThrowMolotov(eastPorchBarrel + new Vector3(2.5f, 3.8f, 5.2f), eastPorchBarrel);
            }
            if (lf == 58)
                molotov?.ThrowMolotov(westPorchBarrel + new Vector3(2.0f, 3.8f, 5.2f), westPorchBarrel);
            return;
        }

        // 108..171 (2.67s): Strike 2 — 2nd-Story Glass Curtain Windows (shatter + cyan dust + interior timber fire!)
        if (lf <= 171)
        {
            if (lf == 108)
            {
                SetShowcaseBanner(
                    "HERO BUILDING · STRIKE 2 · 2ND-STORY GLASS & TIMBER",
                    "Bottles Smash Through Upper Glass Windows · Setting Cedar Upper Story Ablaze");
            }
            float t = SmoothStep01((lf - 108) / 18.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(0.5f, 0.0f, t), Mathf.Lerp(2.5f, 3.7f, t), Mathf.Lerp(-7.8f, -9.5f, t)), Mathf.Lerp(19.5f, 20.5f, t));

            if (lf >= 112 && lf <= 119)
                molotov?.SetScriptedAimPreview(upperWestWindow + new Vector3(2.4f, 3.4f, 5.5f), upperWestWindow, Vector3.Back);
            if (lf == 120)
            {
                molotov?.ClearScriptedAimPreview();
                molotov?.ThrowMolotov(upperWestWindow + new Vector3(2.4f, 3.4f, 5.5f), upperWestWindow);
            }
            if (lf == 138)
                molotov?.ThrowMolotov(upperEastWindow + new Vector3(2.4f, 3.4f, 5.5f), upperEastWindow);
            return;
        }

        // 172..223 (2.17s): Strike 3 — Rooftop Glass Skylight & Shingle Gable
        if (lf <= 223)
        {
            if (lf == 172)
            {
                SetShowcaseBanner(
                    "HERO BUILDING · STRIKE 3 · ROOFTOP SKYLIGHT & SHINGLES",
                    "High Lob Shatters Rooftop Skylight & Engulfs Pitched Shingle Roof");
            }
            float t = SmoothStep01((lf - 172) / 18.0f);
            services.Camera?.FocusOn(new Vector3(0.0f, Mathf.Lerp(3.7f, 4.4f, t), -10.2f), Mathf.Lerp(20.5f, 22.0f, t));

            if (lf >= 176 && lf <= 183)
                molotov?.SetScriptedAimPreview(rooftopSkylight + new Vector3(2.8f, 4.4f, 5.6f), rooftopSkylight, Vector3.Up);
            if (lf == 184)
            {
                molotov?.ClearScriptedAimPreview();
                molotov?.ThrowMolotov(rooftopSkylight + new Vector3(2.8f, 4.4f, 5.6f), rooftopSkylight);
            }
            return;
        }

        // 224..335 (4.67s): Unhurried calm aftermath hold & slow pullback (zero rewind!)
        if (lf == 224)
        {
            SetShowcaseBanner(
                "MOLOTOV AFTERMATH · TRUE 1× REAL-TIME",
                "Wood & Shingles Burn · Glass Shattered With Dust · Brick, Concrete & Steel Endure");
        }
        float at = SmoothStep01((lf - 224) / 111.0f);
        services.Camera?.FocusOn(
            new Vector3(Mathf.Lerp(0.0f, -0.5f, at), Mathf.Lerp(4.4f, 2.9f, at), Mathf.Lerp(-10.2f, -9.2f, at)),
            Mathf.Lerp(22.0f, 27.5f, at));
    }

    // -------------------------------------------------------------------------
    // Chapter 4 (360f = 15.0s): Upgraded Liquid Molotov — Splash at Impact,
    // Vertical Wall Drip, Elevated Roof & Canopy Pouring Over Ledges, Zero Choppiness!
    // -------------------------------------------------------------------------
    private void StepMolotovChapter4LiquidSurfaces(SandboxServices services, MolotovTool? molotov, SingleWeaponShowcaseLayout layout, int lf)
    {
        Vector3 brickWallMid = ToGdVec(layout.BrickWallCenter) + new Vector3(0.0f, 0.55f, 0.22f);
        Vector3 cedarWallMid = ToGdVec(layout.WoodWallCenter) + new Vector3(0.0f, 0.45f, 0.22f);
        Vector3 heroCanopyRoof = new Vector3(0.0f, 2.48f, -6.45f);
        Vector3 heroUpperRoof = new Vector3(-0.6f, 5.45f, -8.35f);
        Vector3 glassPavilion = ToGdVec(layout.MiniGlassCenter) + new Vector3(0.0f, 0.20f, 0.72f);

        // 0..119 (5.0s): Close-up vertical Brick & Cedar walls — splash RIGHT AT IMPACT, cling to wall, drip down onto ground!
        if (lf <= 119)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.Molotov);
                SetShowcaseBanner(
                    "MOLOTOV LIQUID UPGRADE · VERTICAL WALL SPLASH & DRIP",
                    "Splashes Right At Impact · Clings & Drips Down Brick & Cedar Walls Smoothly");
            }

            float pan = SmoothStep01((lf - 48) / 28.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(0.0f, -6.8f, pan), 1.65f, 15.0f), 12.8f);

            if (lf >= 10 && lf <= 17)
                molotov?.SetScriptedAimPreview(brickWallMid + new Vector3(1.8f, 2.6f, 4.6f), brickWallMid, Vector3.Back);
            if (lf == 18)
            {
                molotov?.ClearScriptedAimPreview();
                molotov?.ThrowMolotov(brickWallMid + new Vector3(1.8f, 2.6f, 4.6f), brickWallMid);
            }
            if (lf >= 62 && lf <= 69)
                molotov?.SetScriptedAimPreview(cedarWallMid + new Vector3(1.8f, 2.6f, 4.6f), cedarWallMid, Vector3.Back);
            if (lf == 70)
            {
                molotov?.ClearScriptedAimPreview();
                molotov?.ThrowMolotov(cedarWallMid + new Vector3(1.8f, 2.6f, 4.6f), cedarWallMid);
            }
            return;
        }

        // 120..239 (5.0s): Elevated Hero Building Canopy Roof (Y=2.5m) + Pitched 2nd-Story Roof (Y=5.5m) -> Liquid spreads ON roofs & pours over edges!
        if (lf <= 239)
        {
            if (lf == 120)
            {
                SetShowcaseBanner(
                    "MULTI-SURFACE LIQUID · ELEVATED ROOFS & OVER-EDGE POURING",
                    "Pools Smoothly On 2nd-Floor Canopy & Pitched Roof -> Pours Off Eaves Onto Porch");
            }

            float t = SmoothStep01((lf - 120) / 16.0f);
            services.Camera?.FocusOn(new Vector3(0.0f, Mathf.Lerp(2.4f, 3.3f, t), Mathf.Lerp(-6.5f, -8.2f, t)), Mathf.Lerp(15.5f, 17.5f, t));

            if (lf >= 132 && lf <= 139)
                molotov?.SetScriptedAimPreview(heroCanopyRoof + new Vector3(2.2f, 3.4f, 4.8f), heroCanopyRoof, Vector3.Up);
            if (lf == 140)
            {
                molotov?.ClearScriptedAimPreview();
                molotov?.ThrowMolotov(heroCanopyRoof + new Vector3(2.2f, 3.4f, 4.8f), heroCanopyRoof);
            }
            if (lf >= 166 && lf <= 173)
                molotov?.SetScriptedAimPreview(heroUpperRoof + new Vector3(2.4f, 3.8f, 5.0f), heroUpperRoof, Vector3.Up);
            if (lf == 174)
            {
                molotov?.ClearScriptedAimPreview();
                molotov?.ThrowMolotov(heroUpperRoof + new Vector3(2.4f, 3.8f, 5.0f), heroUpperRoof);
            }
            return;
        }

        // 240..359 (5.0s): Pure Glass Pavilion shatter + silky-smooth 60fps world-locked liquid expansion!
        if (lf == 240)
        {
            SetShowcaseBanner(
                "GLASS SHATTER + SILKY SMOOTH LIQUID SPREAD",
                "Shatters Glass Pavilion · Burning Liquid Flows Smoothly Across Ground (Zero Choppiness)");
        }

        float gt = SmoothStep01((lf - 240) / 16.0f);
        services.Camera?.FocusOn(new Vector3(-14.0f, 1.45f, 3.5f), Mathf.Lerp(15.0f, 12.6f, gt));

        if (lf >= 252 && lf <= 259)
            molotov?.SetScriptedAimPreview(glassPavilion + new Vector3(2.0f, 3.2f, 4.6f), glassPavilion, Vector3.Back);
        if (lf == 260)
        {
            molotov?.ClearScriptedAimPreview();
            molotov?.ThrowMolotov(glassPavilion + new Vector3(2.0f, 3.2f, 4.6f), glassPavilion);
        }
    }
}
