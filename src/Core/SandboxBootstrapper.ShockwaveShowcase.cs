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

        // 0..23: Arena overview with [K] Shock active, zooming smoothly onto the 5 Material Walls
        if (lf <= 23)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.ShockwaveGrenade);
                shock.ClearActiveState();
                SetShowcaseBanner(
                    "TOOL [K] SHOCKWAVE GRENADE · TIMED CONCUSSION FLASH",
                    "Timed Fuse Bounce & Strobe · Blinding Zero-Smoke Flash · Controlled Outward Push");
            }
            float t = SmoothStep01(lf / 23.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(0.0f, brickWall.X, t), 1.6f, Mathf.Lerp(4.0f, brickWall.Z + 1.5f, t)),
                Mathf.Lerp(40.0f, 19.5f, t));
            return;
        }

        // 24..143: Throw timed bouncing Shockwave Grenades into Row 1 (5 Material Walls)
        if (lf <= 143)
        {
            Vector3 targetA = new Vector3((woodWall.X + brickWall.X) * 0.5f, 0.35f, brickWall.Z + 1.35f);
            Vector3 targetB = new Vector3((brickWall.X + concreteWall.X) * 0.5f, 0.35f, brickWall.Z + 1.35f);

            if (lf == 24)
            {
                SetShowcaseBanner(
                    "ROW 1 · ALL 5 MATERIAL WALLS · TIMED FUSE & FLASH",
                    "Grenade Bounces, Ticks & Strobes on the Floor — Then Unleashes a Bright Zero-Smoke Flash");
            }

            if (lf >= 26 && lf <= 33)
                shock.SetScriptedAimPreview(targetA + new Vector3(-2.6f, 3.6f, 4.4f), targetA, Vector3.Up);
            else if (lf == 34)
            {
                shock.ClearScriptedAimPreview();
                // 1.35s timed fuse (~32 frames -> flashes around lf=66 after bouncing & strobing on the ground!)
                shock.ThrowShockwaveGrenade(targetA + new Vector3(-2.6f, 3.6f, 4.4f), targetA, impactDetonate: false, shortLob: true, fuseDurationSec: 2.10f);
            }
            else if (lf == 76)
            {
                // Second timed grenade between Brick & Concrete walls (flashes around lf=108!)
                shock.ThrowShockwaveGrenade(targetB + new Vector3(2.4f, 3.6f, 4.4f), targetB, impactDetonate: false, shortLob: true, fuseDurationSec: 2.10f);
            }

            services.Camera?.FocusOn(new Vector3(brickWall.X, 1.6f, brickWall.Z + 1.1f), 20.5f);
            return;
        }

        // 144..287: Row 2 — All 5 Pure Single-Material Mini-Structures (Glass, Wood, Brick, Concrete, Steel)
        if (lf == 144)
        {
            SetShowcaseBanner(
                "ROW 2 · ALL 5 SINGLE-MATERIAL MINI-STRUCTURES",
                "Timed Concussion Flash Cracks Cabins & Shoves Debris Outward Without Launching It Off the Map");
        }

        float panT = SmoothStep01((lf - 144) / 20.0f);
        services.Camera?.FocusOn(
            new Vector3(Mathf.Lerp(brickWall.X, brickMini.X, panT), 1.8f, Mathf.Lerp(brickWall.Z + 1.1f, brickMini.Z + 1.0f, panT)),
            Mathf.Lerp(20.5f, 23.5f, panT));

        if (lf == 160)
        {
            Vector3 p = new Vector3((woodMini.X + brickMini.X) * 0.5f, 0.40f, brickMini.Z + 1.25f);
            // Timed fuse -> lands, strobes visibly, flashes around lf=192!
            shock.ThrowShockwaveGrenade(p + new Vector3(-2.4f, 3.8f, 4.5f), p, impactDetonate: false, shortLob: true, fuseDurationSec: 2.10f);
        }
        else if (lf == 210)
        {
            Vector3 p = new Vector3((brickMini.X + concreteMini.X) * 0.5f, 0.40f, brickMini.Z + 1.25f);
            // Flashes around lf=242!
            shock.ThrowShockwaveGrenade(p + new Vector3(2.2f, 3.8f, 4.5f), p, impactDetonate: false, shortLob: true, fuseDurationSec: 2.10f);
        }
    }

    private void StepShockwaveChapter2HeroAndFling(
        SandboxServices services,
        ShockwaveGrenadeTool shock,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 heroCenter = ToGdVec(layout.HeroBuildingCenter);

        // 0..123: Throw timed bouncing Shockwave Grenades onto the 2-Story Hero Building porch
        if (lf <= 123)
        {
            Vector3 porchTarget = heroCenter + new Vector3(0.0f, 0.45f, 3.1f);
            if (lf == 0)
            {
                services.SetTool(ToolKind.ShockwaveGrenade);
                shock.ClearActiveState();
                SetShowcaseBanner(
                    "ROW 3 · 2-STORY HERO BUILDING · TIMED FLASH CONCUSSION",
                    "Watch the Grenade Land & Strobe — Then Flash Brightly with Zero Smoke & Clean Knockback");
            }

            float t = SmoothStep01(lf / 16.0f);
            services.Camera?.FocusOn(heroCenter + new Vector3(0.0f, 1.8f, 1.8f), Mathf.Lerp(24.0f, 20.0f, t));

            if (lf >= 10 && lf <= 17)
                shock.SetScriptedAimPreview(porchTarget + new Vector3(-2.2f, 3.6f, 4.4f), porchTarget, Vector3.Up);
            else if (lf == 18)
            {
                shock.ClearScriptedAimPreview();
                // 1.35s timed fuse -> flashes around lf=50!
                shock.ThrowShockwaveGrenade(porchTarget + new Vector3(-2.2f, 3.6f, 4.4f), porchTarget, impactDetonate: false, shortLob: true, fuseDurationSec: 2.10f);
            }
            else if (lf == 68)
            {
                Vector3 upperTarget = heroCenter + new Vector3(0.4f, 1.9f, 2.3f);
                // 1.35s timed fuse -> flashes around lf=100!
                shock.ThrowShockwaveGrenade(upperTarget + new Vector3(2.4f, 3.6f, 4.4f), upperTarget, impactDetonate: false, shortLob: true, fuseDurationSec: 2.10f);
            }
            return;
        }

        // 124..215: Timed Shockwave Grenade lands inside the Hero Building rubble -> strobes -> flashes & pushes rubble cleanly away!
        if (lf <= 215)
        {
            if (lf == 124)
            {
                SetShowcaseBanner(
                    "CONTROLLED ZERO-SMOKE RUBBLE PUSH",
                    "Timed Grenade Bounces Into the Rubble, Strobes & Flashes — Pushing Debris Away Without Over-Launching");
            }

            float t = SmoothStep01((lf - 124) / 18.0f);
            services.Camera?.FocusOn(heroCenter + new Vector3(0.0f, 1.9f, 2.2f), Mathf.Lerp(20.0f, 25.0f, t));

            if (lf == 132)
            {
                Vector3 rubbleCenter = heroCenter + new Vector3(0.0f, 0.50f, 2.4f);
                // 1.35s timed fuse -> flashes around lf=164!
                shock.ThrowShockwaveGrenade(rubbleCenter + new Vector3(0.0f, 3.8f, 4.6f), rubbleCenter, impactDetonate: false, shortLob: true, fuseDurationSec: 2.10f);
            }
            return;
        }

        // 216..287: Calm crystal-clear aftermath overview
        if (lf == 216)
        {
            SetShowcaseBanner(
                "SHOCKWAVE GRENADE AFTERMATH · CRYSTAL CLEAR",
                "Zero Smoke · Zero Soot · Natural Controlled Debris Push Around the Hero Building");
        }
        float outT = SmoothStep01((lf - 216) / 71.0f);
        services.Camera?.FocusOn(
            new Vector3(Mathf.Lerp(heroCenter.X, 0.0f, outT), 2.0f, Mathf.Lerp(heroCenter.Z + 2.2f, 3.0f, outT)),
            Mathf.Lerp(25.0f, 36.0f, outT));
    }
}
