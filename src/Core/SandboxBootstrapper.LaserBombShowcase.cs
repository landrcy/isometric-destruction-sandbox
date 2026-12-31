using System;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Core;

/// <summary>
/// Unhurried 30.0s (720 frames @ 24 fps, 1.0x real-time, zero forced rewind) standardized
/// showcase for Tool [L] Laser Bomb — both Red Plasma-Saw and Cryo Freeze variants — tested
/// across all 5 architectural material walls, all 5 single-material mini-structures, and the
/// 2-story Hero Building!
///   - Chapter 1 (360f = 15.0s): Red Laser Bomb (12-spigot sphere, 2s charge -> 2s red Plasma-Saw lasers)
///   - Chapter 2 (360f = 15.0s): Freeze Laser Bomb (12-spigot sphere, 2s charge -> 2s Cryo Freeze lasers + shatter)
/// Triggered via <c>--record-video-laserbomb=&lt;dir&gt;</c> with optional <c>--laserbomb-chapter=&lt;1..2&gt;</c>.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int LaserBombChapter1Frames = 360; // 15.0s: Red Laser Bomb (5 walls, 5 minis, Hero Building)
    private const int LaserBombChapter2Frames = 360; // 15.0s: Freeze Laser Bomb (5 walls, 5 minis, Hero Building + Shatter)
    private const int VideoLaserBombTotalFrames = LaserBombChapter1Frames + LaserBombChapter2Frames;

    private bool _videoLaserBombMode;
    private int _videoLaserBombChapter; // 0 = full 2-chapter run, 1..2 = single chapter

    private static int GetLaserBombChapterFrameCount(int chapter) => chapter switch
    {
        1 => LaserBombChapter1Frames,
        2 => LaserBombChapter2Frames,
        _ => VideoLaserBombTotalFrames
    };

    private (int Chapter, int LocalFrame) ResolveLaserBombChapterFrame(int f)
    {
        if (_videoLaserBombChapter is >= 1 and <= 2)
            return (_videoLaserBombChapter, f);

        if (f < LaserBombChapter1Frames)
            return (1, f);
        return (2, f - LaserBombChapter1Frames);
    }

    private void StepLaserBombVideoTimeline(SandboxServices services, int f)
    {
        LaserBombTool? laser = ToolController.Instance?.LaserBomb;
        SingleWeaponShowcaseLayout? layout = _singleWeaponLayout;
        if (layout == null || laser == null)
            return;

        var (chapter, lf) = ResolveLaserBombChapterFrame(f);
        if (chapter == 1)
            StepLaserBombChapter1RedPlasma(services, laser, layout, lf);
        else
            StepLaserBombChapter2CryoFreeze(services, laser, layout, lf);
    }

    // -------------------------------------------------------------------------
    // Chapter 1 (360f = 15.0s): Red Laser Bomb (Plasma-Saw Variant) across 5 Walls, 5 Minis & Hero Building
    // -------------------------------------------------------------------------
    private void StepLaserBombChapter1RedPlasma(
        SandboxServices services,
        LaserBombTool laser,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 wallRowCenter = ToGdVec(layout.BrickWallCenter);
        Vector3 woodWall = ToGdVec(layout.WoodWallCenter);
        Vector3 concreteWall = ToGdVec(layout.ConcreteWallCenter);
        Vector3 steelMini = ToGdVec(layout.MiniSteelCenter);
        Vector3 brickMini = ToGdVec(layout.MiniBrickCenter);
        Vector3 heroCenter = ToGdVec(layout.HeroBuildingCenter);

        // 0..31 (1.33s): Arena Overview + 14-Weapon HUD with [L] Laser active, gliding toward Row 1 (5 Material Walls)
        if (lf <= 31)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.LaserBomb);
                laser.ClearActiveState();
                SetShowcaseBanner(
                    "NEW TOOL: [L] LASER BOMB (RED PLASMA + FREEZE VARIANTS)",
                    "12-Spigot Sphere · 2.0s Charge -> 2.0s Spinning Plasma-Saw Lasers · 5 Walls · 5 Minis · Hero Building");
            }
            float t = SmoothStep01(lf / 31.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(0.0f, wallRowCenter.X - 1.5f, t), 1.6f, Mathf.Lerp(4.0f, wallRowCenter.Z + 1.8f, t)),
                Mathf.Lerp(42.0f, 16.5f, t));
            return;
        }

        // 32..159 (5.33s): Throw Red Laser Bomb #1 right in front of the 5 Material Walls (Glass, Wood, Brick, Concrete, Steel)
        // Shows close-up of the 12-spigot orb during 2.0s arming + targeting sightlines -> 2.0s full red Plasma-Saw laser slice!
        if (lf <= 159)
        {
            Vector3 dropA = new Vector3((woodWall.X + wallRowCenter.X) * 0.5f, 0.36f, wallRowCenter.Z + 2.15f);
            Vector3 dropB = new Vector3((wallRowCenter.X + concreteWall.X) * 0.5f, 0.36f, wallRowCenter.Z + 2.15f);

            if (lf == 32)
            {
                SetShowcaseBanner(
                    "RED LASER BOMB (LEFT-CLICK) · 2.0s ARMING -> 2.0s PLASMA LASERS",
                    "12 Protruding Radial Spigots Lock Targets Across Glass, Wood, Brick, Concrete & Steel Walls");
            }
            if (lf >= 34 && lf <= 43)
                laser.SetScriptedAimPreview(dropA + new Vector3(-3.5f, 4.2f, 5.2f), dropA, Vector3.Up, LaserBombVariant.RedPlasma);
            else if (lf == 44)
            {
                laser.ClearScriptedAimPreview();
                laser.ThrowLaserBomb(dropA + new Vector3(-3.5f, 4.2f, 5.2f), dropA, LaserBombVariant.RedPlasma, shortLob: false);
                laser.ThrowLaserBomb(dropB + new Vector3(3.5f, 4.2f, 5.2f), dropB, LaserBombVariant.RedPlasma, shortLob: false);
            }

            // Zoom in tight during arming (frames 60..92) so the 12-spigot orb silhouette reads crystal-clear, then pull out for the 2.0s red laser sweep!
            if (lf < 92)
            {
                float z = SmoothStep01((lf - 44) / 36.0f);
                services.Camera?.FocusOn(
                    new Vector3(Mathf.Lerp(wallRowCenter.X - 1.5f, dropA.X + 1.6f, z), 1.3f, wallRowCenter.Z + 1.8f),
                    Mathf.Lerp(16.5f, 11.8f, z));
            }
            else
            {
                float z = SmoothStep01((lf - 92) / 18.0f);
                services.Camera?.FocusOn(
                    new Vector3(Mathf.Lerp(dropA.X + 1.6f, wallRowCenter.X, z), 1.7f, Mathf.Lerp(wallRowCenter.Z + 1.8f, wallRowCenter.Z + 0.4f, z)),
                    Mathf.Lerp(11.8f, 22.5f, z));
            }
            return;
        }

        // 160..287 (5.33s): Throw Red Laser Bombs into Row 2 (5 Mini-Structures) & Row 3 (2-Story Hero Building)!
        if (lf <= 287)
        {
            Vector3 miniDrop = new Vector3((brickMini.X + steelMini.X) * 0.42f, 0.36f, brickMini.Z + 1.95f);
            Vector3 heroDrop = new Vector3(heroCenter.X, 0.36f, heroCenter.Z + 3.85f);

            if (lf == 160)
            {
                SetShowcaseBanner(
                    "RED LASER BOMB × 5 MINI-STRUCTURES & 2-STORY HERO BUILDING",
                    "Spinning Red Plasma Lasers Slice Straight Through Brick, Concrete, Pure Steel & Hero Building Piers");
            }

            float panT = SmoothStep01((lf - 160) / 22.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(wallRowCenter.X, heroCenter.X + 0.8f, panT), 2.1f, Mathf.Lerp(wallRowCenter.Z, heroCenter.Z + 5.2f, panT)),
                Mathf.Lerp(22.5f, 24.5f, panT));

            if (lf >= 164 && lf <= 171)
                laser.SetScriptedAimPreview(heroDrop + new Vector3(0.0f, 5.0f, 6.2f), heroDrop, Vector3.Up, LaserBombVariant.RedPlasma);
            else if (lf == 172)
            {
                laser.ClearScriptedAimPreview();
                laser.ThrowLaserBomb(miniDrop + new Vector3(-3.0f, 4.6f, 5.2f), miniDrop, LaserBombVariant.RedPlasma, shortLob: false);
                laser.ThrowLaserBomb(heroDrop + new Vector3(0.0f, 5.0f, 6.2f), heroDrop, LaserBombVariant.RedPlasma, shortLob: false);
            }
            return;
        }

        // 288..359 (3.0s): Unhurried Calm Aftermath Pan Across Sliced Walls, Minis & Hero Building
        if (lf == 288)
        {
            SetShowcaseBanner(
                "RED LASER BOMB AFTERMATH",
                "Clean Plasma-Saw Kerfs Through Glass, Ignited Wood, Brick, Concrete, Steel & Hero Building");
        }
        float outT = SmoothStep01((lf - 288) / 71.0f);
        services.Camera?.FocusOn(
            new Vector3(Mathf.Lerp(heroCenter.X + 0.8f, 0.0f, outT), 2.2f, Mathf.Lerp(heroCenter.Z + 5.2f, 3.0f, outT)),
            Mathf.Lerp(24.5f, 37.5f, outT));
    }

    // -------------------------------------------------------------------------
    // Chapter 2 (360f = 15.0s): Freeze Laser Bomb Variant across 5 Walls, 5 Minis & Hero Building + Shatter
    // -------------------------------------------------------------------------
    private void StepLaserBombChapter2CryoFreeze(
        SandboxServices services,
        LaserBombTool laser,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 wallRowCenter = ToGdVec(layout.BrickWallCenter);
        Vector3 woodWall = ToGdVec(layout.WoodWallCenter);
        Vector3 concreteWall = ToGdVec(layout.ConcreteWallCenter);
        Vector3 brickMini = ToGdVec(layout.MiniBrickCenter);
        Vector3 concreteMini = ToGdVec(layout.MiniConcreteCenter);
        Vector3 heroCenter = ToGdVec(layout.HeroBuildingCenter);

        // 0..135 (5.67s): Freeze Laser Bomb Variant on Row 1 (All 5 Material Walls)
        if (lf <= 135)
        {
            Vector3 dropA = new Vector3((woodWall.X + wallRowCenter.X) * 0.5f, 0.36f, wallRowCenter.Z + 2.15f);
            Vector3 dropB = new Vector3((wallRowCenter.X + concreteWall.X) * 0.5f, 0.36f, wallRowCenter.Z + 2.15f);

            if (lf == 0)
            {
                services.SetTool(ToolKind.LaserBomb);
                laser.ClearActiveState();
                SetShowcaseBanner(
                    "FREEZE LASER BOMB VARIANT (RIGHT-CLICK)",
                    "Frosted 12-Spigot Sphere · 2.0s Charge -> 2.0s Spinning Cryo Lasers Turn Walls Into Brittle CryoIce");
            }
            if (lf >= 10 && lf <= 19)
                laser.SetScriptedAimPreview(dropA + new Vector3(-3.5f, 4.2f, 5.2f), dropA, Vector3.Up, LaserBombVariant.CryoFreeze);
            else if (lf == 20)
            {
                laser.ClearScriptedAimPreview();
                laser.ThrowLaserBomb(dropA + new Vector3(-3.5f, 4.2f, 5.2f), dropA, LaserBombVariant.CryoFreeze, shortLob: false);
                laser.ThrowLaserBomb(dropB + new Vector3(3.5f, 4.2f, 5.2f), dropB, LaserBombVariant.CryoFreeze, shortLob: false);
            }

            if (lf < 68)
            {
                float z = SmoothStep01(lf / 48.0f);
                services.Camera?.FocusOn(
                    new Vector3(Mathf.Lerp(wallRowCenter.X, dropA.X + 1.6f, z), 1.3f, wallRowCenter.Z + 1.8f),
                    Mathf.Lerp(21.0f, 11.8f, z));
            }
            else
            {
                float z = SmoothStep01((lf - 68) / 18.0f);
                services.Camera?.FocusOn(
                    new Vector3(Mathf.Lerp(dropA.X + 1.6f, wallRowCenter.X, z), 1.7f, Mathf.Lerp(wallRowCenter.Z + 1.8f, wallRowCenter.Z + 0.5f, z)),
                    Mathf.Lerp(11.8f, 22.5f, z));
            }
            return;
        }

        // 136..263 (5.33s): Freeze Laser Bombs on Row 2 (5 Mini-Structures) & Row 3 (2-Story Hero Building)!
        if (lf <= 263)
        {
            Vector3 miniDrop = new Vector3((brickMini.X + concreteMini.X) * 0.5f, 0.36f, brickMini.Z + 1.95f);
            Vector3 heroDrop = new Vector3(heroCenter.X, 0.36f, heroCenter.Z + 3.85f);

            if (lf == 136)
            {
                SetShowcaseBanner(
                    "FREEZE LASER BOMB × 5 MINI-STRUCTURES & HERO BUILDING",
                    "12 Glacial Lasers Paint Sweeping Bands of Sparkling CryoIce Across Brick, Concrete, Steel & Hero Facade");
            }

            float panT = SmoothStep01((lf - 136) / 20.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(wallRowCenter.X, heroCenter.X + 0.5f, panT), 2.1f, Mathf.Lerp(wallRowCenter.Z, heroCenter.Z + 5.2f, panT)),
                Mathf.Lerp(22.5f, 24.5f, panT));

            if (lf >= 140 && lf <= 147)
                laser.SetScriptedAimPreview(heroDrop + new Vector3(0.0f, 5.0f, 6.2f), heroDrop, Vector3.Up, LaserBombVariant.CryoFreeze);
            else if (lf == 148)
            {
                laser.ClearScriptedAimPreview();
                laser.ThrowLaserBomb(miniDrop + new Vector3(-2.8f, 4.6f, 5.2f), miniDrop, LaserBombVariant.CryoFreeze, shortLob: false);
                laser.ThrowLaserBomb(heroDrop + new Vector3(0.0f, 5.0f, 6.2f), heroDrop, LaserBombVariant.CryoFreeze, shortLob: false);
            }
            return;
        }

        // 264..359 (4.0s): Light Shatter Impact on Frozen CryoIce Hero Building + Calm Aftermath Overview!
        if (lf == 264)
        {
            SetShowcaseBanner(
                "CRYO-ICE GLASS CASCADE SHATTER & AFTERMATH",
                "Frozen Brick, Wood & Steel Shatter Like Glass Into Sparkling Ice Shards");
        }
        if (lf == 272 && services.Structural is IVoxelSandboxEngine voxel)
        {
            // Light telekinetic tap shatters the newly laser-frozen CryoIce porch & brick mini in connected waves!
            voxel.ApplyGodHandShockwavePunch(heroCenter + new Vector3(0.0f, 1.4f, 3.2f), Vector3.Back, Vector3.Forward, radiusMeters: 2.8f, punchForce: 95f);
            voxel.ApplyGodHandShockwavePunch(brickMini + new Vector3(0.0f, 1.0f, 1.1f), Vector3.Back, Vector3.Forward, radiusMeters: 2.2f, punchForce: 85f);
            services.Camera?.AddTrauma(0.22f);
        }

        float outT = SmoothStep01((lf - 264) / 95.0f);
        services.Camera?.FocusOn(
            new Vector3(Mathf.Lerp(heroCenter.X + 0.5f, 0.0f, outT), 2.2f, Mathf.Lerp(heroCenter.Z + 5.2f, 3.5f, outT)),
            Mathf.Lerp(24.5f, 37.5f, outT));
    }
}
