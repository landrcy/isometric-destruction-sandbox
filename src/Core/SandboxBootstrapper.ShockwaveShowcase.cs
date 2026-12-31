using System;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Core;

/// <summary>
/// Unhurried 24.0s (576 frames @ 24 fps, 2 parallel chapters of 288f = 12s each, 1.0x real-time,
/// zero forced rewind) standardized showcase for Tool [K] Shockwave Grenade:
///   - ZERO smoke, ZERO fire, ZERO soot — just a crisp blinding flash + expanding 3D pressure dome!
///   - Forces everything around it (shattered glass, fractured walls, loose rubble, barrels &amp; Hero Building)
///     swiftly outward!
///   - Chapter 1 (288f = 12.0s): Overview + All 5 Material Walls + All 5 Single-Material Mini-Structures
///   - Chapter 2 (288f = 12.0s): 2-Story Hero Building + Barrels &amp; Rubble Pile Mega-Fling + Calm Aftermath
/// Triggered via <c>--record-video-shockwave=&lt;dir&gt;</c> with optional <c>--shockwave-chapter=&lt;1..2&gt;</c>.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int ShockwaveChapter1Frames = 288; // 12.0s: 5 Walls + 5 Single-Material Mini-Structures
    private const int ShockwaveChapter2Frames = 288; // 12.0s: 2-Story Hero Building + Debris & Barrel Fling + Aftermath
    private const int VideoShockwaveTotalFrames = ShockwaveChapter1Frames + ShockwaveChapter2Frames;

    private bool _videoShockwaveMode;
    private int _videoShockwaveChapter;

    private static int GetShockwaveChapterFrameCount(int chapter) => chapter switch
    {
        1 => ShockwaveChapter1Frames,
        2 => ShockwaveChapter2Frames,
        _ => VideoShockwaveTotalFrames
    };

    private (int Chapter, int LocalFrame) ResolveShockwaveChapterFrame(int f)
    {
        if (_videoShockwaveChapter is >= 1 and <= 2)
            return (_videoShockwaveChapter, f);

        if (f < ShockwaveChapter1Frames)
            return (1, f);
        return (2, f - ShockwaveChapter1Frames);
    }

    private void StepShockwaveVideoTimeline(SandboxServices services, int f)
    {
        ShockwaveGrenadeTool? shock = ToolController.Instance?.ShockwaveGrenade;
        SingleWeaponShowcaseLayout? layout = _singleWeaponLayout;
        if (layout == null || shock == null)
            return;

        var (chapter, lf) = ResolveShockwaveChapterFrame(f);
        if (chapter == 1)
            StepShockwaveChapter1WallsAndMinis(services, shock, layout, lf);
        else
            StepShockwaveChapter2HeroAndFling(services, shock, layout, lf);
    }

    private void StepShockwaveChapter1WallsAndMinis(
        SandboxServices services,
        ShockwaveGrenadeTool shock,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 woodWall = ToGdVec(layout.WoodWallCenter);
        Vector3 brickWall = ToGdVec(layout.BrickWallCenter);
        Vector3 concreteWall = ToGdVec(layout.ConcreteWallCenter);
        Vector3 brickMini = ToGdVec(layout.MiniBrickCenter);
        Vector3 woodMini = ToGdVec(layout.MiniWoodCenter);
        Vector3 concreteMini = ToGdVec(layout.MiniConcreteCenter);

        // 0..27: Arena overview with [K] Shock active, zooming smoothly onto the 5 Material Walls
        if (lf <= 27)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.ShockwaveGrenade);
                shock.ClearActiveState();
                SetShowcaseBanner(
                    "NEW TOOL: [K] SHOCKWAVE GRENADE",
                    "Zero Smoke · Crisp Concussive Flash · Instantly Forces Everything Around It Away");
            }
            float t = SmoothStep01(lf / 27.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(0.0f, brickWall.X, t), 1.6f, Mathf.Lerp(4.0f, brickWall.Z + 1.5f, t)),
                Mathf.Lerp(41.0f, 20.5f, t));
            return;
        }

        // 28..143: Throw Shockwave Grenades into Row 1 (5 Material Walls: Glass, Wood, Brick, Concrete, Steel)
        if (lf <= 143)
        {
            Vector3 targetA = new Vector3((woodWall.X + brickWall.X) * 0.5f, 0.35f, brickWall.Z + 1.35f);
            Vector3 targetB = new Vector3((brickWall.X + concreteWall.X) * 0.5f, 0.35f, brickWall.Z + 1.35f);

            if (lf == 28)
            {
                SetShowcaseBanner(
                    "ROW 1 · ALL 5 MATERIAL WALLS · ZERO-SMOKE SHOCKWAVE FLASH",
                    "Blinding Flash & Supersonic Pressure Wave Flings Shattered Glass, Timber & Brick Cleanly Outward");
            }

            if (lf >= 30 && lf <= 37)
                shock.SetScriptedAimPreview(targetA + new Vector3(-3.0f, 4.0f, 5.0f), targetA, Vector3.Up);
            else if (lf == 38)
            {
                shock.ClearScriptedAimPreview();
                shock.ThrowShockwaveGrenade(targetA + new Vector3(-3.0f, 4.0f, 5.0f), targetA, impactDetonate: true);
            }
            else if (lf == 68)
            {
                shock.ThrowShockwaveGrenade(targetB + new Vector3(3.0f, 4.0f, 5.0f), targetB, impactDetonate: true);
            }

            // Second follow-up flash right inside the fresh rubble pile so viewer sees EVERY loose chunk flung violently away!
            if (lf == 104)
            {
                shock.ThrowShockwaveGrenade(brickWall + new Vector3(0.0f, 4.5f, 5.2f), brickWall + new Vector3(0.0f, 0.4f, 1.0f), impactDetonate: true);
            }

            services.Camera?.FocusOn(new Vector3(brickWall.X, 1.7f, brickWall.Z + 1.0f), 22.0f);
            return;
        }

        // 144..287: Row 2 — All 5 Pure Single-Material Mini-Structures (Glass, Wood, Brick, Concrete, Steel)
        if (lf == 144)
        {
            SetShowcaseBanner(
                "ROW 2 · ALL 5 SINGLE-MATERIAL MINI-STRUCTURES",
                "Zero Smoke · Pure Kinetic Flash Blows Open Wood & Brick Cabins & Launches Debris Across the Arena");
        }

        float panT = SmoothStep01((lf - 144) / 20.0f);
        services.Camera?.FocusOn(
            new Vector3(Mathf.Lerp(brickWall.X, brickMini.X, panT), 1.9f, Mathf.Lerp(brickWall.Z + 1.0f, brickMini.Z + 1.0f, panT)),
            Mathf.Lerp(22.0f, 25.0f, panT));

        if (lf == 166)
        {
            Vector3 p = new Vector3((woodMini.X + brickMini.X) * 0.5f, 0.45f, brickMini.Z + 1.25f);
            shock.ThrowShockwaveGrenade(p + new Vector3(-2.6f, 4.4f, 5.0f), p, impactDetonate: true);
        }
        else if (lf == 202)
        {
            Vector3 p = new Vector3((brickMini.X + concreteMini.X) * 0.5f, 0.45f, brickMini.Z + 1.25f);
            shock.ThrowShockwaveGrenade(p + new Vector3(2.4f, 4.4f, 5.0f), p, impactDetonate: true);
        }
    }

    private void StepShockwaveChapter2HeroAndFling(
        SandboxServices services,
        ShockwaveGrenadeTool shock,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 heroCenter = ToGdVec(layout.HeroBuildingCenter);

        // 0..115: Throw Shockwave Grenades into the 2-Story Hero Building (first bouncing 1.2s fuse, then impact!)
        if (lf <= 115)
        {
            Vector3 porchTarget = heroCenter + new Vector3(0.0f, 0.45f, 3.1f);
            if (lf == 0)
            {
                services.SetTool(ToolKind.ShockwaveGrenade);
                shock.ClearActiveState();
                SetShowcaseBanner(
                    "ROW 3 · 2-STORY HERO BUILDING · SHOCKWAVE CONCUSSION",
                    "Zero Smoke · Crisp Flash Blasts Out Windows, Porch & Heavy Anvils & Flings Debris Violently Away");
            }

            float t = SmoothStep01(lf / 18.0f);
            services.Camera?.FocusOn(heroCenter + new Vector3(0.0f, 1.8f, 1.8f), Mathf.Lerp(26.0f, 21.0f, t));

            if (lf >= 14 && lf <= 21)
                shock.SetScriptedAimPreview(porchTarget + new Vector3(-2.4f, 4.2f, 5.2f), porchTarget, Vector3.Up);
            else if (lf == 22)
            {
                shock.ClearScriptedAimPreview();
                shock.ThrowShockwaveGrenade(porchTarget + new Vector3(-2.4f, 4.2f, 5.2f), porchTarget, impactDetonate: true);
            }
            else if (lf == 68)
            {
                Vector3 upperTarget = heroCenter + new Vector3(0.6f, 2.2f, 2.4f);
                shock.ThrowShockwaveGrenade(upperTarget + new Vector3(2.8f, 4.2f, 5.2f), upperTarget, impactDetonate: true);
            }
            return;
        }

        // 116..205: Follow-up Shockwave Grenade right in the middle of the fallen Hero Building rubble -> launches ENTIRE rubble field outward!
        if (lf <= 205)
        {
            if (lf == 116)
            {
                SetShowcaseBanner(
                    "ZERO-SMOKE DEBRIS & PROP FLING",
                    "One Crisp Flash Sends Every Fallen Chunk, Beam & Heavy Anvil Flying Outward Across the Plaza");
            }

            float t = SmoothStep01((lf - 116) / 18.0f);
            services.Camera?.FocusOn(heroCenter + new Vector3(0.0f, 1.9f, 2.2f), Mathf.Lerp(21.0f, 27.5f, t));

            if (lf == 130)
            {
                Vector3 rubbleCenter = heroCenter + new Vector3(0.0f, 0.55f, 2.5f);
                shock.ThrowShockwaveGrenade(rubbleCenter + new Vector3(0.0f, 4.8f, 5.5f), rubbleCenter, impactDetonate: true);
            }
            return;
        }

        // 206..287: Calm crystal-clear aftermath overview (notice ZERO smoke haze, ZERO fire — pure kinetic debris scatter!)
        if (lf == 206)
        {
            SetShowcaseBanner(
                "SHOCKWAVE GRENADE AFTERMATH · CRYSTAL CLEAR",
                "Zero Smoke · Zero Soot · Massive Radial Debris Scatter Across the Entire Plaza");
        }
        float outT = SmoothStep01((lf - 206) / 81.0f);
        services.Camera?.FocusOn(
            new Vector3(Mathf.Lerp(heroCenter.X, 0.0f, outT), 2.1f, Mathf.Lerp(heroCenter.Z + 2.2f, 3.0f, outT)),
            Mathf.Lerp(27.5f, 38.0f, outT));
    }
}
