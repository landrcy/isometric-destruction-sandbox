using System;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Core;

/// <summary>
/// Unhurried, one-at-a-time Standardized Single-Weapon Showcase for Tool [5] God Hand
/// (<c>--record-video-godhand-arena=&lt;dir&gt;</c> with optional <c>--godhand-chapter=&lt;1..3&gt;</c>):
///   - Chapter 1 (312f = 13.0s): Arena Overview + Row 1 All 5 Architectural Walls (one at a time!)
///   - Chapter 2 (360f = 15.0s): Row 2 All 5 Pure Single-Material Mini Structures (one at a time!)
///   - Chapter 3 (336f = 14.0s): Row 3 Full 2-Story Multi-Material Hero Building + calm aftermath orbit!
/// Total: 1,008 frames = 42.0s @ 24 fps, true 1.0x real-time, zero forced rewind.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int GodHandArenaChapter1Frames = 312; // 13.0s: Overview + 5 Walls (one by one)
    private const int GodHandArenaChapter2Frames = 360; // 15.0s: 5 Pure Single-Material Mini Structures (one by one)
    private const int GodHandArenaChapter3Frames = 336; // 14.0s: 2-Story Hero Building + calm aftermath
    private const int VideoGodHandArenaTotalFrames = GodHandArenaChapter1Frames + GodHandArenaChapter2Frames + GodHandArenaChapter3Frames;

    private bool _videoGodHandArenaMode;
    private int _videoGodHandChapter; // 0 = full continuous 3-chapter run, 1..3 = standalone chapter
    private RigidBody3D? _ghArenaCarriedBody;

    private static int GetGodHandArenaChapterFrameCount(int chapter) => chapter switch
    {
        1 => GodHandArenaChapter1Frames,
        2 => GodHandArenaChapter2Frames,
        3 => GodHandArenaChapter3Frames,
        _ => VideoGodHandArenaTotalFrames
    };

    private (int Chapter, int LocalFrame) ResolveGodHandArenaChapterFrame(int f)
    {
        if (_videoGodHandChapter is >= 1 and <= 3)
            return (_videoGodHandChapter, f);

        if (f < GodHandArenaChapter1Frames)
            return (1, f);
        f -= GodHandArenaChapter1Frames;
        if (f < GodHandArenaChapter2Frames)
            return (2, f);
        f -= GodHandArenaChapter2Frames;
        return (3, f);
    }

    private void StepGodHandArenaVideoTimeline(SandboxServices services, int f)
    {
        GodHandTool? godHand = ToolController.Instance?.GodHand;
        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        SingleWeaponShowcaseLayout? layout = _singleWeaponLayout;
        if (layout == null || godHand == null || voxel == null)
            return;

        var (chapter, lf) = ResolveGodHandArenaChapterFrame(f);
        if (chapter == 1)
            StepGodHandChapter1Walls(services, godHand, voxel, layout, lf);
        else if (chapter == 2)
            StepGodHandChapter2MiniStructures(services, godHand, voxel, layout, lf);
        else
            StepGodHandChapter3HeroBuilding(services, godHand, voxel, layout, lf);
    }

    // -------------------------------------------------------------------------
    // Chapter 1 (312f = 13.0s): Overview + All 5 Wall Types (ONE AT A TIME!)
    // -------------------------------------------------------------------------
    private void StepGodHandChapter1Walls(
        SandboxServices services,
        GodHandTool godHand,
        IVoxelSandboxEngine voxel,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 glassHit = ToGdVec(layout.GlassWallCenter) + new Vector3(-0.35f, 0.20f, 0.12f);
        Vector3 woodHit = ToGdVec(layout.WoodWallCenter) + new Vector3(0.0f, 0.25f, 0.18f);
        Vector3 brickHit = ToGdVec(layout.BrickWallCenter) + new Vector3(0.0f, 0.25f, 0.18f);
        Vector3 concreteHit = ToGdVec(layout.ConcreteWallCenter) + new Vector3(0.0f, 0.20f, 0.20f);
        Vector3 steelHit = ToGdVec(layout.SteelWallCenter) + new Vector3(0.0f, 0.20f, 0.20f);

        // 0..35 (1.5s): Wide studio overview showing all 3 tiers
        if (lf <= 35)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.GodHand);
                godHand.ClearScriptedVisuals();
                _ghArenaCarriedBody = null;
                SetShowcaseBanner(
                    "WEAPON SHOWCASE: [5] TELEKINETIC GOD HAND",
                    "5 Architectural Walls · 5 Single-Material Mini Structures · 2-Story Hero Building");
            }

            float t = SmoothStep01(lf / 35.0f);
            Vector3 target = new Vector3(Mathf.Lerp(0.0f, -14.0f, t * 0.45f), 2.0f, Mathf.Lerp(2.0f, 11.5f, t * 0.65f));
            services.Camera?.FocusOn(target, Mathf.Lerp(43.0f, 25.0f, t));
            return;
        }

        // 36..95 (2.5s): Wall 1 — Glass Curtain (single God Hand tap/rip cascades every connected glass pane!)
        if (lf <= 95)
        {
            if (lf == 36)
            {
                SetShowcaseBanner(
                    "ROW 1 · WALL 1 OF 5 · GLASS CURTAIN",
                    "Single God Hand Touch Cascades Through Every Connected Glass Pane With Cyan Dust");
            }

            float t = SmoothStep01((lf - 36) / 14.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-6.3f, -14.0f, t), 1.6f, Mathf.Lerp(8.2f, 15.0f, t)), Mathf.Lerp(25.0f, 14.5f, t));

            if (lf >= 46 && lf <= 53)
            {
                float norm = (lf - 46) / 7.0f;
                godHand.SetScriptedTensionTether(glassHit, glassHit + new Vector3(0.4f, 0.5f, 1.8f + norm * 1.1f), norm * 0.65f, (lf - 46) / 24f);
            }
            else if (lf == 54)
            {
                godHand.ClearScriptedVisuals();
                godHand.SpawnGlassStrikeFlash(glassHit);
                voxel.RipVoxelClusterAt(glassHit, Vector3.Back, new Vector3(0.8f, 2.2f, 8.5f), radiusMeters: 0.65f);
                services.Camera?.AddTrauma(0.14f);
            }
            return;
        }

        // 96..155 (2.5s): Wall 2 — Cedar Timber Wall (Tension Tether rip -> lift -> hurl straight back into wall!)
        if (lf <= 155)
        {
            if (lf == 96)
            {
                SetShowcaseBanner(
                    "ROW 1 · WALL 2 OF 5 · CEDAR TIMBER",
                    "Glowing Tension Tether Rips Cedar Chunk Clean Out -> Lifts & Slams Back Into Wall");
            }

            float t = SmoothStep01((lf - 96) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-14.0f, -7.0f, t), 1.7f, 15.0f), 14.8f);

            if (lf >= 106 && lf <= 119)
            {
                float norm = (lf - 106) / 13.0f;
                godHand.SetScriptedTensionTether(woodHit, woodHit + new Vector3(0.2f, 0.7f + norm * 0.9f, 1.6f + norm * 1.9f), norm, (lf - 106) / 24f);
            }
            else if (lf == 120)
            {
                godHand.SpawnRipSnapFlash(woodHit);
                _ghArenaCarriedBody = voxel.RipVoxelClusterAt(woodHit, Vector3.Back, new Vector3(0.0f, 3.2f, 6.2f), radiusMeters: 0.95f);
                if (_ghArenaCarriedBody != null)
                    godHand.BeginScriptedCarry(_ghArenaCarriedBody, woodHit + new Vector3(0.0f, 1.6f, 2.9f));
                services.Camera?.AddTrauma(0.18f);
            }
            else if (lf > 120 && lf <= 134 && _ghArenaCarriedBody != null)
            {
                float ct = SmoothStep01((lf - 120) / 14.0f);
                Vector3 carryPt = (woodHit + new Vector3(0.0f, 1.6f, 2.9f)).Lerp(woodHit + new Vector3(-0.6f, 2.5f, 3.8f), ct);
                godHand.UpdateScriptedCarryTarget(carryPt);
            }
            else if (lf == 135)
            {
                godHand.ReleaseScriptedCarry(new Vector3(1.5f, -3.5f, -24.0f));
                _ghArenaCarriedBody = null;
                services.Camera?.AddTrauma(0.16f);
            }
            return;
        }

        // 156..211 (2.33s): Wall 3 — Red Brick Masonry (Tension Tether rips masonry slab -> slams it back!)
        if (lf <= 211)
        {
            if (lf == 156)
            {
                godHand.ClearScriptedVisuals();
                _ghArenaCarriedBody = null;
                SetShowcaseBanner(
                    "ROW 1 · WALL 3 OF 5 · RED BRICK MASONRY",
                    "Tension Tether Strains Masonry Mortar -> Rips Heavy Brick Chunk & Slams It Home");
            }

            float t = SmoothStep01((lf - 156) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-7.0f, 0.0f, t), 1.7f, 15.0f), 14.8f);

            if (lf >= 166 && lf <= 180)
            {
                float norm = (lf - 166) / 14.0f;
                godHand.SetScriptedTensionTether(brickHit, brickHit + new Vector3(-0.2f, 0.8f + norm * 0.9f, 1.8f + norm * 2.0f), norm, (lf - 166) / 24f);
            }
            else if (lf == 181)
            {
                godHand.SpawnRipSnapFlash(brickHit);
                _ghArenaCarriedBody = voxel.RipVoxelClusterAt(brickHit, Vector3.Back, new Vector3(0.0f, 3.4f, 6.8f), radiusMeters: 1.02f);
                if (_ghArenaCarriedBody != null)
                    godHand.BeginScriptedCarry(_ghArenaCarriedBody, brickHit + new Vector3(0.0f, 1.8f, 3.1f));
                services.Camera?.AddTrauma(0.20f);
            }
            else if (lf > 181 && lf <= 193 && _ghArenaCarriedBody != null)
            {
                float ct = SmoothStep01((lf - 181) / 12.0f);
                godHand.UpdateScriptedCarryTarget((brickHit + new Vector3(0.0f, 1.8f, 3.1f)).Lerp(brickHit + new Vector3(0.6f, 2.6f, 3.9f), ct));
            }
            else if (lf == 194)
            {
                godHand.ReleaseScriptedCarry(new Vector3(-1.8f, -3.2f, -26.0f));
                _ghArenaCarriedBody = null;
                services.Camera?.AddTrauma(0.18f);
            }
            return;
        }

        // 212..261 (2.08s): Wall 4 — Reinforced Concrete + Rebar (Right-Click Telekinetic Shockwave Punch!)
        if (lf <= 261)
        {
            if (lf == 212)
            {
                godHand.ClearScriptedVisuals();
                SetShowcaseBanner(
                    "ROW 1 · WALL 4 OF 5 · REINFORCED CONCRETE",
                    "Right-Click Telekinetic Shockwave Punch (Zero Fire) Punches Crater Through Concrete");
            }

            float t = SmoothStep01((lf - 212) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(0.0f, 7.0f, t), 1.7f, 15.0f), 14.8f);

            if (lf == 228)
            {
                godHand.DeliverTelekineticShockwavePunchAtWorld(concreteHit, Vector3.Back, new Vector3(0.0f, -0.05f, -1.0f));
            }
            return;
        }

        // 262..311 (2.08s): Wall 5 — Riveted Structural Steel + wide comparison pullback across all 5 walls
        if (lf == 262)
        {
            SetShowcaseBanner(
                "ROW 1 · WALL 5 OF 5 · RIVETED STRUCTURAL STEEL",
                "Shockwave Punch Tests Heavy Steel · Pulling Back To Compare All 5 Wall Materials");
        }
        if (lf <= 284)
        {
            float t = SmoothStep01((lf - 262) / 11.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(7.0f, 14.0f, t), 1.7f, 15.0f), 14.8f);
            if (lf == 274)
                godHand.DeliverTelekineticShockwavePunchAtWorld(steelHit, Vector3.Back, new Vector3(0.0f, -0.04f, -1.0f));
        }
        else
        {
            float t = SmoothStep01((lf - 284) / 27.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(14.0f, 0.0f, t), 1.7f, 15.0f), Mathf.Lerp(14.8f, 32.5f, t));
        }
    }

    // -------------------------------------------------------------------------
    // Chapter 2 (360f = 15.0s): All 5 Single-Material Mini Structures (ONE BY ONE!)
    // -------------------------------------------------------------------------
    private void StepGodHandChapter2MiniStructures(
        SandboxServices services,
        GodHandTool godHand,
        IVoxelSandboxEngine voxel,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 mGlass = ToGdVec(layout.MiniGlassCenter) + new Vector3(0.0f, 0.15f, 0.85f);
        Vector3 mWoodRoof = ToGdVec(layout.MiniWoodCenter) + new Vector3(0.0f, 1.05f, 0.35f);
        Vector3 mBrickCorner = ToGdVec(layout.MiniBrickCenter) + new Vector3(0.95f, 0.35f, 1.15f);
        Vector3 mBrickCenter = ToGdVec(layout.MiniBrickCenter) + new Vector3(0.0f, 0.45f, 1.15f);
        Vector3 mConcrete = ToGdVec(layout.MiniConcreteCenter) + new Vector3(0.0f, 0.35f, 1.15f);
        Vector3 mSteel = ToGdVec(layout.MiniSteelCenter) + new Vector3(0.0f, 0.35f, 1.15f);

        // 0..71 (3.0s): Mini 1 — Pure Glass Pavilion (single touch ripples & shatters the entire glass structure!)
        if (lf <= 71)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.GodHand);
                godHand.ClearScriptedVisuals();
                _ghArenaCarriedBody = null;
                SetShowcaseBanner(
                    "ROW 2 · MINI STRUCTURE 1 OF 5 · PURE GLASS PAVILION",
                    "Single God Hand Tap Shatters All 4 Walls & Skylight In Connected Domino Cascade");
            }

            services.Camera?.FocusOn(new Vector3(-14.0f, 1.5f, 3.5f), 14.2f);

            if (lf >= 14 && lf <= 21)
            {
                float norm = (lf - 14) / 7.0f;
                godHand.SetScriptedTensionTether(mGlass, mGlass + new Vector3(0.3f, 0.6f, 1.7f + norm), norm * 0.6f, (lf - 14) / 24f);
            }
            else if (lf == 22)
            {
                godHand.ClearScriptedVisuals();
                godHand.SpawnGlassStrikeFlash(mGlass);
                voxel.RipVoxelClusterAt(mGlass, Vector3.Back, new Vector3(0.5f, 2.5f, 7.5f), radiusMeters: 0.65f);
                services.Camera?.AddTrauma(0.15f);
            }
            return;
        }

        // 72..149 (3.25s): Mini 2 — Pure Cedar Wood Cabin (rip roof clean off, hoist high & slam down through cabin!)
        if (lf <= 149)
        {
            if (lf == 72)
            {
                SetShowcaseBanner(
                    "ROW 2 · MINI STRUCTURE 2 OF 5 · PURE CEDAR CABIN",
                    "God Hand Rips Cedar Pitched Roof Off -> Hoists High & Slams Straight Through Cabin");
            }

            float t = SmoothStep01((lf - 72) / 14.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-14.0f, -7.0f, t), 1.8f, 3.5f), 14.5f);

            if (lf >= 84 && lf <= 99)
            {
                float norm = (lf - 84) / 15.0f;
                godHand.SetScriptedTensionTether(mWoodRoof, mWoodRoof + new Vector3(0.2f, 1.4f + norm * 1.9f, 0.8f), norm, (lf - 84) / 24f);
            }
            else if (lf == 100)
            {
                godHand.SpawnRipSnapFlash(mWoodRoof);
                _ghArenaCarriedBody = voxel.RipVoxelClusterAt(mWoodRoof, Vector3.Up, new Vector3(0.0f, 8.5f, 0.8f), radiusMeters: 1.15f);
                if (_ghArenaCarriedBody != null)
                    godHand.BeginScriptedCarry(_ghArenaCarriedBody, mWoodRoof + new Vector3(0.0f, 2.8f, 0.4f));
                services.Camera?.AddTrauma(0.20f);
            }
            else if (lf > 100 && lf <= 116 && _ghArenaCarriedBody != null)
            {
                float ct = SmoothStep01((lf - 100) / 16.0f);
                godHand.UpdateScriptedCarryTarget((mWoodRoof + new Vector3(0.0f, 2.8f, 0.4f)).Lerp(mWoodRoof + new Vector3(0.0f, 4.1f, -0.2f), ct));
            }
            else if (lf == 117)
            {
                godHand.ReleaseScriptedCarry(new Vector3(0.0f, -26.0f, -1.2f));
                _ghArenaCarriedBody = null;
                services.Camera?.AddTrauma(0.22f);
            }
            return;
        }

        // 150..221 (3.0s): Mini 3 — Pure Red Brick Bunker (Rip corner + Right-Click Shockwave Punch collapses roof!)
        if (lf <= 221)
        {
            if (lf == 150)
            {
                godHand.ClearScriptedVisuals();
                _ghArenaCarriedBody = null;
                SetShowcaseBanner(
                    "ROW 2 · MINI STRUCTURE 3 OF 5 · PURE RED BRICK BUNKER",
                    "Rip Supporting Brick Corner + Telekinetic Shockwave Punch -> Caves In Bunker");
            }

            float t = SmoothStep01((lf - 150) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-7.0f, 0.0f, t), 1.7f, 3.5f), 14.5f);

            if (lf >= 162 && lf <= 174)
            {
                float norm = (lf - 162) / 12.0f;
                godHand.SetScriptedTensionTether(mBrickCorner, mBrickCorner + new Vector3(1.2f + norm, 1.0f + norm, 1.8f), norm, (lf - 162) / 24f);
            }
            else if (lf == 175)
            {
                godHand.ClearScriptedVisuals();
                godHand.SpawnRipSnapFlash(mBrickCorner);
                voxel.RipVoxelClusterAt(mBrickCorner, new Vector3(0.6f, 0.1f, 0.8f).Normalized(), new Vector3(8.5f, 5.2f, 11.0f), radiusMeters: 1.08f);
                services.Camera?.AddTrauma(0.20f);
            }
            else if (lf == 192)
            {
                godHand.DeliverTelekineticShockwavePunchAtWorld(mBrickCenter, Vector3.Back, new Vector3(0.0f, -0.06f, -1.0f));
            }
            return;
        }

        // 222..291 (2.92s): Mini 4 — Pure Concrete Monolith (Dual Shockwave Punches cracking thick poured concrete!)
        if (lf <= 291)
        {
            if (lf == 222)
            {
                SetShowcaseBanner(
                    "ROW 2 · MINI STRUCTURE 4 OF 5 · PURE CONCRETE MONOLITH",
                    "Double Telekinetic Shockwave Punch Fractures Thick Monolithic Concrete Piers");
            }

            float t = SmoothStep01((lf - 222) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(0.0f, 7.0f, t), 1.7f, 3.5f), 14.5f);

            if (lf == 238)
                godHand.DeliverTelekineticShockwavePunchAtWorld(mConcrete + new Vector3(-0.75f, 0f, 0f), Vector3.Back, new Vector3(0.15f, -0.05f, -1.0f).Normalized());
            else if (lf == 258)
                godHand.DeliverTelekineticShockwavePunchAtWorld(mConcrete + new Vector3(0.75f, 0.2f, 0f), Vector3.Back, new Vector3(-0.15f, -0.05f, -1.0f).Normalized());
            return;
        }

        // 292..359 (2.83s): Mini 5 — Pure Structural Steel Shelter + calm wide comparison pullback
        if (lf == 292)
        {
            SetShowcaseBanner(
                "ROW 2 · MINI STRUCTURE 5 OF 5 · PURE STRUCTURAL STEEL",
                "Shockwave Punch Tests Steel Frame · Pulling Back Across All 5 Mini Structures");
        }
        if (lf <= 324)
        {
            float t = SmoothStep01((lf - 292) / 12.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(7.0f, 14.0f, t), 1.7f, 3.5f), 14.5f);
            if (lf == 306)
                godHand.DeliverTelekineticShockwavePunchAtWorld(mSteel, Vector3.Back, new Vector3(0.0f, -0.05f, -1.0f));
        }
        else
        {
            float t = SmoothStep01((lf - 324) / 35.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(14.0f, 0.0f, t), 1.8f, 3.5f), Mathf.Lerp(14.5f, 33.0f, t));
        }
    }

    // -------------------------------------------------------------------------
    // Chapter 3 (336f = 14.0s): Full 2-Story Hero Building + Calm Aftermath Orbit
    // -------------------------------------------------------------------------
    private void StepGodHandChapter3HeroBuilding(
        SandboxServices services,
        GodHandTool godHand,
        IVoxelSandboxEngine voxel,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 heroCenter = ToGdVec(layout.HeroBuildingCenter);
        Vector3 secondStoryWindow = heroCenter + new Vector3(1.8f, 1.15f, 3.25f);
        Vector3 brickCorner = heroCenter + new Vector3(-3.8f, -1.35f, 3.25f);
        Vector3 skylightHit = heroCenter + new Vector3(0.0f, 3.05f, 0.0f);
        Vector3 groundPier = heroCenter + new Vector3(3.6f, -1.35f, 3.25f);

        // 0..83 (3.5s): Grab Explosive Barrel with Telekinetic Lift -> Hurl straight through 2nd-floor timber & glass!
        if (lf <= 83)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.GodHand);
                godHand.ClearScriptedVisuals();
                _ghArenaCarriedBody = null;
                SetShowcaseBanner(
                    "ROW 3 · 2-STORY HERO BUILDING · BARREL THROW",
                    "God Hand Lifts Explosive Barrel & Hurls It Straight Into 2nd-Floor Timber & Glass");
            }

            float t = SmoothStep01(lf / 20.0f);
            services.Camera?.FocusOn(heroCenter + new Vector3(Mathf.Lerp(1.5f, 0.6f, t), -0.2f, 1.2f), Mathf.Lerp(21.5f, 19.5f, t));

            ExplosiveBarrelBody? barrel = _heroBarrels[0];
            if (lf == 14 && barrel != null && GodotObject.IsInstanceValid(barrel))
            {
                _ghArenaCarriedBody = barrel;
                godHand.BeginScriptedCarry(barrel, barrel.GlobalPosition + new Vector3(0.0f, 3.6f, 0.5f));
            }
            else if (lf > 14 && lf <= 34 && _ghArenaCarriedBody != null && GodotObject.IsInstanceValid(_ghArenaCarriedBody))
            {
                float ct = SmoothStep01((lf - 14) / 20.0f);
                Vector3 startLift = new Vector3(3.15f, 3.6f, -5.6f);
                Vector3 windup = new Vector3(3.6f, 4.9f, -4.4f);
                godHand.UpdateScriptedCarryTarget(startLift.Lerp(windup, ct));
            }
            else if (lf == 35)
            {
                // Hurl barrel hard into the 2nd-story facade!
                godHand.ReleaseScriptedCarry(new Vector3(-7.2f, -1.8f, -16.5f));
                _ghArenaCarriedBody = null;
                services.Camera?.AddTrauma(0.18f);
            }
            else if (lf == 46 && barrel != null && GodotObject.IsInstanceValid(barrel) && !barrel.IsDetonated)
            {
                // Guarantee crisp kinetic impact detonation right as barrel slams the upper facade
                services.Props?.ApplyHeatToProps(barrel.GlobalPosition, 1.8f, 12.0f);
            }
            return;
        }

        // 84..159 (3.17s): Tension Tether rips huge West Brick Corner Pier -> lifts & slams into central front!
        if (lf <= 159)
        {
            if (lf == 84)
            {
                godHand.ClearScriptedVisuals();
                _ghArenaCarriedBody = null;
                SetShowcaseBanner(
                    "ROW 3 · HERO BUILDING · STRUCTURAL RIP & SLAM",
                    "Tension Tether Tears Ground Brick Corner Out -> Slams Heavy Slab Into Loading Bay");
            }

            float t = SmoothStep01((lf - 84) / 14.0f);
            services.Camera?.FocusOn(heroCenter + new Vector3(Mathf.Lerp(0.6f, -1.5f, t), -0.4f, 1.4f), 19.0f);

            if (lf >= 94 && lf <= 112)
            {
                float norm = (lf - 94) / 18.0f;
                godHand.SetScriptedTensionTether(brickCorner, brickCorner + new Vector3(-1.4f - norm, 1.2f + norm, 2.2f + norm * 1.4f), norm, (lf - 94) / 24f);
            }
            else if (lf == 113)
            {
                godHand.SpawnRipSnapFlash(brickCorner);
                _ghArenaCarriedBody = voxel.RipVoxelClusterAt(brickCorner, Vector3.Back, new Vector3(-2.0f, 4.2f, 7.2f), radiusMeters: 1.25f);
                if (_ghArenaCarriedBody != null)
                    godHand.BeginScriptedCarry(_ghArenaCarriedBody, brickCorner + new Vector3(-1.2f, 2.6f, 3.2f));
                services.Camera?.AddTrauma(0.24f);
            }
            else if (lf > 113 && lf <= 130 && _ghArenaCarriedBody != null)
            {
                float ct = SmoothStep01((lf - 113) / 17.0f);
                godHand.UpdateScriptedCarryTarget((brickCorner + new Vector3(-1.2f, 2.6f, 3.2f)).Lerp(heroCenter + new Vector3(-1.8f, 1.2f, 6.2f), ct));
            }
            else if (lf == 131)
            {
                godHand.ReleaseScriptedCarry(new Vector3(11.0f, -2.5f, -24.0f));
                _ghArenaCarriedBody = null;
                services.Camera?.AddTrauma(0.22f);
            }
            return;
        }

        // 160..235 (3.17s): Rooftop Skylight Cascade + Dual Right-Click Shockwave Punches -> Full Collapse!
        if (lf <= 235)
        {
            if (lf == 160)
            {
                godHand.ClearScriptedVisuals();
                SetShowcaseBanner(
                    "ROW 3 · HERO BUILDING · SKYLIGHT & SHOCKWAVE FINALE",
                    "Rooftop Glass Skylight Cascade + Telekinetic Shockwave Punches Trigger Collapse");
            }

            float t = SmoothStep01((lf - 160) / 18.0f);
            services.Camera?.FocusOn(heroCenter + new Vector3(Mathf.Lerp(-1.5f, 0.2f, t), 0.1f, 0.8f), Mathf.Lerp(19.0f, 22.0f, t));

            if (lf == 172)
            {
                godHand.SpawnGlassStrikeFlash(skylightHit);
                voxel.RipVoxelClusterAt(skylightHit, Vector3.Up, new Vector3(1.5f, 6.8f, 1.5f), radiusMeters: 0.55f);
                services.Camera?.AddTrauma(0.14f);
            }
            else if (lf == 188)
            {
                godHand.DeliverTelekineticShockwavePunchAtWorld(groundPier, Vector3.Back, new Vector3(-0.2f, -0.05f, -1.0f).Normalized());
            }
            else if (lf == 206)
            {
                godHand.DeliverTelekineticShockwavePunchAtWorld(secondStoryWindow, Vector3.Back, new Vector3(-0.15f, -0.10f, -1.0f).Normalized());
            }
            return;
        }

        // 236..335 (4.17s): Unhurried calm aftermath orbit — NO forced rewind!
        if (lf == 236)
        {
            godHand.ClearScriptedVisuals();
            SetShowcaseBanner(
                "GOD HAND SHOWCASE · CALM AFTERMATH",
                "Ripped Masonry, Shattered Glass & Collapsed 2-Story Ruin Settling Under Gravity");
        }

        float ot = SmoothStep01((lf - 236) / 99.0f);
        float yaw = Mathf.Lerp(38.0f, 24.0f, ot);
        SetCinemaCamera(services, heroCenter + new Vector3(0.0f, -0.2f, 0.5f), Mathf.Lerp(22.0f, 25.5f, ot), yaw, -26.0f);
    }
}
