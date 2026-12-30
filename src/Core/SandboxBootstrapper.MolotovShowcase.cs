using System;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Core;

/// <summary>
/// Standardized Single-Weapon Showcase for Tool [9] Molotov Cocktail
/// (<c>--record-video-molotov=&lt;dir&gt;</c>):
///   - Row 1 (Z = +15.0m): All 5 architectural wall types (Glass, Cedar Wood, Red Brick, Concrete+Rebar, Steel)
///   - Row 2 (Z =  +3.5m): All 5 pure single-material mini structures
///   - Row 3 (Z = -10.5m): Full 2-story multi-material Hero Building + twin loading-bay barrels
/// Paced at true 1.0x real-time (384 frames = 16.0s @ 24 fps) with generous calm aftermath holds
/// and zero forced rewind.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int VideoMolotovTotalFrames = 384; // 16.0s @ 24 fps

    private bool _videoMolotovMode;
    private SingleWeaponShowcaseLayout? _singleWeaponLayout;
    private ExplosiveBarrelBody?[] _heroBarrels = new ExplosiveBarrelBody?[2];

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
            for (int i = 0; i < _singleWeaponLayout.HeroBarrelPositions.Length && i < _heroBarrels.Length; i++)
            {
                NumVec3 p = _singleWeaponLayout.HeroBarrelPositions[i];
                _heroBarrels[i] = props.SpawnProp("explosive_barrel", new Vector3(p.X, p.Y, p.Z), rotDeg: 22f * i) as ExplosiveBarrelBody;
            }
        }

        services.SetTool(activeTool);
        services.SuppressToolHoverPreviews = true;
        if (!services.HudVisible)
            services.ToggleHudVisible();

        BuildWeaponsShowcaseBanner();
        GD.Print($"[SandboxBootstrapper] Stamped Single-Weapon Showcase Arena ({activeTool}): {_singleWeaponLayout?.TotalVoxelsStamped:N0} voxels (walls={_singleWeaponLayout?.WallVoxels:N0}, minis={_singleWeaponLayout?.MiniStructureVoxels:N0}, hero={_singleWeaponLayout?.HeroBuildingVoxels:N0}).");
    }

    private static Vector3 ToGdVec(NumVec3 v) => new(v.X, v.Y, v.Z);

    private static float SmoothStep01(float x)
    {
        float t = Mathf.Clamp(x, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private void StepMolotovVideoTimeline(SandboxServices services, int f)
    {
        MolotovTool? molotov = ToolController.Instance?.Molotov;
        SingleWeaponShowcaseLayout? layout = _singleWeaponLayout;
        if (layout == null)
            return;

        // ---------------------------------------------------------------------
        // Beat 1 (0..107, 4.5s): Wide Arena Overview + All 5 Wall Types (Z=+15m)
        // ---------------------------------------------------------------------
        if (f <= 107)
        {
            if (f == 0)
            {
                services.SetTool(ToolKind.Molotov);
                SetShowcaseBanner(
                    "NEW WEAPON: [9] MOLOTOV COCKTAIL",
                    "5 Architectural Walls · 5 Single-Material Mini Structures · 2-Story Hero Building");
            }

            if (f <= 18)
            {
                float t = SmoothStep01(f / 18.0f);
                Vector3 camTarget = new Vector3(
                    Mathf.Lerp(0.0f, -8.5f, t * 0.35f),
                    Mathf.Lerp(2.2f, 1.8f, t),
                    Mathf.Lerp(2.5f, 10.0f, t * 0.65f));
                float camSize = Mathf.Lerp(43.0f, 33.0f, t);
                services.Camera?.FocusOn(camTarget, camSize);
            }
            else if (f <= 64)
            {
                if (f == 19)
                {
                    SetShowcaseBanner(
                        "ROW 1 · ALL 5 WALL MATERIALS",
                        "Glass Shatters · Cedar Timber Ignites · Brick, Concrete & Steel Splash & Drip Fire");
                }

                float t = SmoothStep01((f - 18) / 46.0f);
                Vector3 camTarget = new Vector3(
                    Mathf.Lerp(-10.5f, 10.5f, t),
                    1.7f,
                    15.0f);
                float camSize = Mathf.Lerp(22.5f, 25.0f, t);
                services.Camera?.FocusOn(camTarget, camSize);

                // Aim preview + throw onto ALL 5 walls in sequence
                Vector3 glassTarget = ToGdVec(layout.GlassWallCenter) + new Vector3(0.0f, 0.05f, 0.12f);
                Vector3 woodTarget = ToGdVec(layout.WoodWallCenter) + new Vector3(-0.3f, 0.05f, 0.18f);
                Vector3 brickTarget = ToGdVec(layout.BrickWallCenter) + new Vector3(0.0f, 0.25f, 0.18f);
                Vector3 concreteTarget = ToGdVec(layout.ConcreteWallCenter) + new Vector3(0.0f, 0.25f, 0.22f);
                Vector3 steelTarget = ToGdVec(layout.SteelWallCenter) + new Vector3(0.0f, 0.25f, 0.18f);

                if (f >= 19 && f <= 23)
                    molotov?.SetScriptedAimPreview(glassTarget + new Vector3(2.2f, 3.6f, 5.2f), glassTarget, Vector3.Back);
                if (f == 24)
                {
                    molotov?.ClearScriptedAimPreview();
                    molotov?.ThrowMolotov(glassTarget + new Vector3(2.2f, 3.6f, 5.2f), glassTarget);
                }

                if (f >= 27 && f <= 31)
                    molotov?.SetScriptedAimPreview(woodTarget + new Vector3(2.2f, 3.6f, 5.2f), woodTarget, Vector3.Back);
                if (f == 32)
                {
                    molotov?.ClearScriptedAimPreview();
                    molotov?.ThrowMolotov(woodTarget + new Vector3(2.2f, 3.6f, 5.2f), woodTarget);
                }

                if (f == 38)
                    molotov?.ThrowMolotov(brickTarget + new Vector3(2.0f, 3.8f, 5.2f), brickTarget);
                if (f == 45)
                    molotov?.ThrowMolotov(concreteTarget + new Vector3(2.0f, 3.8f, 5.2f), concreteTarget);
                if (f == 52)
                    molotov?.ThrowMolotov(steelTarget + new Vector3(2.0f, 3.8f, 5.2f), steelTarget);
            }
            else
            {
                // Generous calm aftermath framing all 5 walls side-by-side
                float t = SmoothStep01((f - 64) / 43.0f);
                Vector3 camTarget = new Vector3(Mathf.Lerp(9.5f, 0.0f, t), 1.7f, 15.0f);
                float camSize = Mathf.Lerp(25.0f, 32.0f, t);
                services.Camera?.FocusOn(camTarget, camSize);
            }
            return;
        }

        // ---------------------------------------------------------------------
        // Beat 2 (108..235, 5.33s): All 5 Single-Material Mini Structures (Z=+3.5m)
        // ---------------------------------------------------------------------
        if (f <= 235)
        {
            if (f == 108)
            {
                SetShowcaseBanner(
                    "ROW 2 · 5 SINGLE-MATERIAL MINI STRUCTURES",
                    "Pure Glass Pavilion · Pure Cedar Cabin · Pure Brick · Pure Concrete · Pure Steel");
            }

            if (f <= 156)
            {
                float t = SmoothStep01((f - 108) / 48.0f);
                Vector3 camTarget = new Vector3(
                    Mathf.Lerp(-10.5f, 10.5f, t),
                    1.6f,
                    3.5f);
                float camSize = Mathf.Lerp(23.0f, 25.5f, t);
                services.Camera?.FocusOn(camTarget, camSize);

                Vector3 mGlass = ToGdVec(layout.MiniGlassCenter) + new Vector3(0.0f, 0.15f, 0.70f);
                Vector3 mWoodFront = ToGdVec(layout.MiniWoodCenter) + new Vector3(-0.35f, 0.15f, 1.05f);
                Vector3 mWoodRoof = ToGdVec(layout.MiniWoodCenter) + new Vector3(0.25f, 1.05f, 0.0f);
                Vector3 mBrick = ToGdVec(layout.MiniBrickCenter) + new Vector3(0.0f, 0.35f, 1.15f);
                Vector3 mConcrete = ToGdVec(layout.MiniConcreteCenter) + new Vector3(0.0f, 0.35f, 1.15f);
                Vector3 mSteel = ToGdVec(layout.MiniSteelCenter) + new Vector3(0.0f, 0.35f, 1.15f);

                if (f >= 111 && f <= 115)
                    molotov?.SetScriptedAimPreview(mGlass + new Vector3(2.2f, 3.6f, 5.0f), mGlass, Vector3.Back);
                if (f == 116)
                {
                    molotov?.ClearScriptedAimPreview();
                    molotov?.ThrowMolotov(mGlass + new Vector3(2.2f, 3.6f, 5.0f), mGlass);
                }

                if (f >= 121 && f <= 125)
                    molotov?.SetScriptedAimPreview(mWoodFront + new Vector3(2.2f, 3.5f, 5.0f), mWoodFront, Vector3.Back);
                if (f == 126)
                {
                    molotov?.ClearScriptedAimPreview();
                    molotov?.ThrowMolotov(mWoodFront + new Vector3(2.2f, 3.5f, 5.0f), mWoodFront);
                }
                if (f == 131)
                    molotov?.ThrowMolotov(mWoodRoof + new Vector3(2.2f, 3.8f, 4.8f), mWoodRoof);

                if (f == 136)
                    molotov?.ThrowMolotov(mBrick + new Vector3(2.0f, 3.6f, 5.0f), mBrick);
                if (f == 142)
                    molotov?.ThrowMolotov(mConcrete + new Vector3(2.0f, 3.6f, 5.0f), mConcrete);
                if (f == 148)
                    molotov?.ThrowMolotov(mSteel + new Vector3(2.0f, 3.6f, 5.0f), mSteel);
            }
            else
            {
                // Generous 3.3s aftermath hold watching Glass shards settle & Cedar Cabin blaze
                if (f == 172)
                {
                    SetShowcaseBanner(
                        "ROW 2 AFTERMATH · MATERIAL CONTRAST",
                        "Glass Shattered · Pure Cedar Cabin Engulfed · Brick, Concrete & Steel Stand Firm");
                }

                float t = SmoothStep01((f - 156) / 79.0f);
                Vector3 camTarget = new Vector3(Mathf.Lerp(9.0f, -1.5f, t), 1.6f, 3.5f);
                float camSize = Mathf.Lerp(26.0f, 32.0f, Mathf.Min(1f, t * 1.4f));
                services.Camera?.FocusOn(camTarget, camSize);
            }
            return;
        }

        // ---------------------------------------------------------------------
        // Beat 3 (236..383, 6.17s): Full 2-Story Multi-Material Hero Building (Z=-10.5m)
        // ---------------------------------------------------------------------
        if (f == 236)
        {
            SetShowcaseBanner(
                "ROW 3 · 2-STORY MULTI-MATERIAL HERO BUILDING",
                "Brick/Steel/Concrete Ground · Cedar Timber 2nd Floor · Glass Windows · Shingle Roof");
        }

        if (f <= 280)
        {
            float t = SmoothStep01((f - 236) / 44.0f);
            Vector3 camTarget = new Vector3(
                Mathf.Lerp(-1.2f, 0.4f, t),
                Mathf.Lerp(2.8f, 3.3f, t),
                Mathf.Lerp(-7.8f, -9.8f, t));
            float camSize = Mathf.Lerp(25.0f, 22.0f, t);
            services.Camera?.FocusOn(camTarget, camSize);

            Vector3 eastPorchBarrel = new Vector3(2.95f, 0.70f, -6.15f);
            Vector3 westPorchBarrel = new Vector3(-2.95f, 0.70f, -6.15f);
            Vector3 upperWestWindow = new Vector3(-2.10f, 4.00f, -7.20f);
            Vector3 upperEastWindow = new Vector3(2.10f, 4.00f, -7.20f);
            Vector3 rooftopSkylight = new Vector3(0.0f, 5.85f, -10.30f);

            if (f >= 239 && f <= 243)
                molotov?.SetScriptedAimPreview(eastPorchBarrel + new Vector3(2.6f, 3.8f, 5.4f), eastPorchBarrel, Vector3.Up);
            if (f == 244)
            {
                molotov?.ClearScriptedAimPreview();
                molotov?.ThrowMolotov(eastPorchBarrel + new Vector3(2.6f, 3.8f, 5.4f), eastPorchBarrel);
            }

            if (f == 250)
                molotov?.ThrowMolotov(westPorchBarrel + new Vector3(2.0f, 3.8f, 5.4f), westPorchBarrel);
            if (f == 258)
                molotov?.ThrowMolotov(upperWestWindow + new Vector3(2.4f, 3.5f, 5.6f), upperWestWindow);
            if (f == 265)
                molotov?.ThrowMolotov(upperEastWindow + new Vector3(2.4f, 3.5f, 5.6f), upperEastWindow);
            if (f == 272)
                molotov?.ThrowMolotov(rooftopSkylight + new Vector3(2.8f, 4.4f, 5.6f), rooftopSkylight);
        }
        else
        {
            if (f == 310)
            {
                SetShowcaseBanner(
                    "MOLOTOV AFTERMATH · TRUE 1× REAL-TIME",
                    "Barrels Cooked Off · Upper Glass Shattered · Cedar Story & Shingle Roof Burning");
            }

            // Unhurried 4.3s calm aftermath orbit showing the Hero Building burning & barrels cooking off!
            float t = SmoothStep01((f - 280) / 103.0f);
            Vector3 camTarget = new Vector3(
                Mathf.Lerp(0.4f, 0.0f, t),
                Mathf.Lerp(3.3f, 2.7f, t),
                Mathf.Lerp(-9.8f, -8.8f, t));
            float camSize = Mathf.Lerp(22.0f, 27.5f, t);
            services.Camera?.FocusOn(camTarget, camSize);
        }
    }
}
