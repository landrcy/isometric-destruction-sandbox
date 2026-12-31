using System;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Core;

/// <summary>
/// Unhurried 28.0s (672 frames @ 24 fps, 2 parallel chapters of 336f = 14.0s each, 1.0x real-time,
/// zero forced rewind) standardized showcase for Tool [N] Tactical Nuke:
///   - Chapter 1 (336f = 14.0s): Tactical Nuke dropped across ALL 5 Material Walls &amp; ALL 5 Single-Material Mini-Structures
///     — watch the warhead streak in, double thermal flash, supersonic Mach shockwave, towering 6-layer boiling
///       mushroom cloud with Wilson condensation skirts, and debris progressively decaying/fading into drifting dust!
///   - Chapter 2 (336f = 14.0s): Direct Tactical Nuke Strike on the 2-Story Hero Building + Full Mushroom Cloud Evolution
///     &amp; Calm Scorched Fallout Dust Aftermath!
/// Triggered via <c>--record-video-nuke=&lt;dir&gt;</c> with optional <c>--nuke-chapter=&lt;1..2&gt;</c>.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int NukeChapter1Frames = 336; // 14.0s: 5 Walls + 5 Mini-Structures Strike & Full Mushroom Cloud
    private const int NukeChapter2Frames = 336; // 14.0s: Direct 2-Story Hero Building Strike & Decay-to-Dust Aftermath
    private const int VideoNukeTotalFrames = NukeChapter1Frames + NukeChapter2Frames;

    private bool _videoNukeMode;
    private int _videoNukeChapter;

    private static int GetNukeChapterFrameCount(int chapter) => chapter switch
    {
        1 => NukeChapter1Frames,
        2 => NukeChapter2Frames,
        _ => VideoNukeTotalFrames
    };

    private (int Chapter, int LocalFrame) ResolveNukeChapterFrame(int f)
    {
        if (_videoNukeChapter is >= 1 and <= 2)
            return (_videoNukeChapter, f);

        if (f < NukeChapter1Frames)
            return (1, f);
        return (2, f - NukeChapter1Frames);
    }

    private void StepNukeVideoTimeline(SandboxServices services, int f)
    {
        NukeTool? nuke = ToolController.Instance?.Nuke;
        SingleWeaponShowcaseLayout? layout = _singleWeaponLayout;
        if (layout == null || nuke == null)
            return;

        var (chapter, lf) = ResolveNukeChapterFrame(f);
        if (chapter == 1)
            StepNukeChapter1WallsAndMinis(services, nuke, layout, lf);
        else
            StepNukeChapter2HeroBuilding(services, nuke, layout, lf);
    }

    private void StepNukeChapter1WallsAndMinis(
        SandboxServices services,
        NukeTool nuke,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 brickWall = ToGdVec(layout.BrickWallCenter);
        Vector3 brickMini = ToGdVec(layout.MiniBrickCenter);
        Vector3 groundZero = new((brickWall.X + brickMini.X) * 0.5f, 0.25f, (brickWall.Z + brickMini.Z) * 0.5f + 0.5f);

        // 0..27: Arena overview showing all 5 Material Walls + all 5 Mini-Structures + Hero Building with [N] Nuke reticle
        if (lf <= 27)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.Nuke);
                nuke.ClearActiveState();
                SetShowcaseBanner(
                    "NEW TOOL: TACTICAL NUKE",
                    "All 5 Material Walls & All 5 Mini-Structures · Boiling Mushroom Cloud & Thermal Decay to Dust");
            }
            if (lf >= 10)
                nuke.SetScriptedAimPreview(groundZero);

            float t = SmoothStep01(lf / 27.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(0.0f, groundZero.X, t), Mathf.Lerp(2.0f, 3.2f, t), Mathf.Lerp(4.0f, groundZero.Z + 1.0f, t)),
                Mathf.Lerp(40.0f, 44.0f, t));
            return;
        }

        // 28: Drop the Tactical Nuclear Warhead!
        if (lf == 28)
        {
            nuke.ClearScriptedAimPreview();
            nuke.DropNukeAt(groundZero, airburst: false, customDescentSec: 0.78f);
            SetShowcaseBanner(
                "INCOMING TACTICAL NUCLEAR WARHEAD",
                "Terminal Descent -> Thermal Vaporization Core -> Mach Shockwave & Mushroom Cloud");
        }

        if (lf == 86)
        {
            SetShowcaseBanner(
                "MACH BLAST WIND BLOWS ROOFS OFF NEARBY HOUSES",
                "Hero Building Roof Sheared Off · 7 Nuclear Particle Layers · Chunks Decay-Fading Into Drifting Dust");
        }

        if (lf == 220)
        {
            SetShowcaseBanner(
                "ROOFLESS RUINS & NUCLEAR FALLOUT AFTERMATH",
                "2-Story Hero House Top Blown Clean Off · Decayed Cabins · Sparks, Ash Plumes & Fallout Snow");
        }

        // Smooth cinematic pull-back and elevation focus so the ENTIRE towering mushroom cloud AND ground decay stay framed!
        float camT = SmoothStep01((lf - 28) / 140.0f);
        float targetY = Mathf.Lerp(3.2f, 9.2f, camT);
        float targetDist = Mathf.Lerp(44.0f, 58.0f, camT);
        services.Camera?.FocusOn(new Vector3(groundZero.X, targetY, groundZero.Z + 1.0f), targetDist);
    }

    private void StepNukeChapter2HeroBuilding(
        SandboxServices services,
        NukeTool nuke,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        Vector3 heroCenter = ToGdVec(layout.HeroBuildingCenter);
        Vector3 groundZero = new(heroCenter.X, 0.25f, heroCenter.Z + 1.2f);

        // 0..25: Frame intact 2-Story Hero Building + nuclear targeting reticle
        if (lf <= 25)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.Nuke);
                nuke.ClearActiveState();
                SetShowcaseBanner(
                    "ROW 3 · 2-STORY HERO BUILDING · DIRECT NUCLEAR STRIKE",
                    "Target Locked on Hero Building — Watch Vaporization, Mushroom Cloud & Debris Decaying Into Dust");
            }
            if (lf >= 8)
                nuke.SetScriptedAimPreview(groundZero);

            float t = SmoothStep01(lf / 25.0f);
            services.Camera?.FocusOn(
                new Vector3(heroCenter.X, Mathf.Lerp(2.5f, 3.6f, t), heroCenter.Z + 2.0f),
                Mathf.Lerp(34.0f, 44.0f, t));
            return;
        }

        // 26: Drop the Tactical Nuke directly onto the 2-Story Hero Building!
        if (lf == 26)
        {
            nuke.ClearScriptedAimPreview();
            nuke.DropNukeAt(groundZero, airburst: false, customDescentSec: 0.78f);
            SetShowcaseBanner(
                "GROUND ZERO DETONATION · HERO BUILDING",
                "Blinding Flash · Core Vaporization · Supersonic Shockwave Sweeping Out Across the Arena");
        }

        if (lf == 92)
        {
            SetShowcaseBanner(
                "MUSHROOM CLOUD EVOLUTION & DEBRIS DECAY-FADE",
                "Incandescent Magma Crevices Cooling to Sunlit Volcanic Ash · Chunks Eroding Into Swirling Dust");
        }

        if (lf == 228)
        {
            SetShowcaseBanner(
                "SCORCHED CRATER & FALLOUT AFTERMATH",
                "Hero Building Vaporized & Decayed to Ash · Towering Mushroom Cloud Drifting Skyward");
        }

        // Smooth pull-back to frame both the towering mushroom cap (Y~16m) and the scorched decaying ruins below!
        float camT = SmoothStep01((lf - 26) / 145.0f);
        float targetY = Mathf.Lerp(3.6f, 9.5f, camT);
        float targetDist = Mathf.Lerp(44.0f, 60.0f, camT);
        services.Camera?.FocusOn(new Vector3(heroCenter.X, targetY, heroCenter.Z + 2.5f), targetDist);
    }
}
