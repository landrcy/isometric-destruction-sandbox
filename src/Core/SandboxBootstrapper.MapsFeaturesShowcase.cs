using System;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Core;

/// <summary>
/// Unhurried 3-chapter showcase for the Maps, Multi-Speed Slow Motion, and Continuous Structural Stress update
/// (<c>--record-video-maps-features=&lt;dir&gt;</c> with optional <c>--maps-chapter=&lt;1..3&gt;</c>):
///   - Chapter 1 (360f = 15.0s): Forest Valley — 100% breakable grass &amp; dirt floor, texture close-up glide,
///     clean Dynamite meadow cratering + Oak tree toppling, Molotov pine &amp; Red Barn inferno, and Watchtower collapse.
///   - Chapter 2 (288f = 12.0s): Glass Skyscraper — Continuous 5-stop Structural Stress X-Ray heatmap,
///     clean C4 column blast stress redistribution, 0.25x &amp; 0.1x Slow Motion with real-time camera orbit, and full collapse.
///   - Chapter 3 (216f = 9.0s): Stone Castle — Medieval mossy-stone fortress on breakable grass plateau,
///     clean C4 Gatehouse/Tower breach, 8.0t Anvil Keep smash, and clear aftermath orbit.
/// Total: 864 frames = 36.0s @ 24 fps, zero forced rewind.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int MapsShowcaseChapter1Frames = 360; // 15.0s: Forest Valley (star map + textures + crater + trees + barn + watchtower)
    private const int MapsShowcaseChapter2Frames = 288; // 12.0s: Glass Skyscraper (Stress X-Ray + 0.25x/0.1x Slow-Mo + collapse)
    private const int MapsShowcaseChapter3Frames = 216; // 9.0s:  Stone Castle (Fortress breach + Anvil keep siege + aftermath)
    private const int VideoMapsFeaturesTotalFrames =
        MapsShowcaseChapter1Frames + MapsShowcaseChapter2Frames + MapsShowcaseChapter3Frames;

    private bool _videoMapsFeaturesMode;
    private int _videoMapsChapter; // 0 = all 3 chapters sequentially, 1..3 = single chapter

    private static int GetMapsFeaturesChapterFrameCount(int chapter) => chapter switch
    {
        1 => MapsShowcaseChapter1Frames,
        2 => MapsShowcaseChapter2Frames,
        3 => MapsShowcaseChapter3Frames,
        _ => VideoMapsFeaturesTotalFrames
    };

    private (int Chapter, int LocalFrame) ResolveMapsFeaturesChapterFrame(int f)
    {
        if (_videoMapsChapter is >= 1 and <= 3)
            return (_videoMapsChapter, f);

        if (f < MapsShowcaseChapter1Frames)
            return (1, f);
        f -= MapsShowcaseChapter1Frames;
        if (f < MapsShowcaseChapter2Frames)
            return (2, f);
        f -= MapsShowcaseChapter2Frames;
        return (3, f);
    }

    private void InitializeMapsFeaturesShowcase(SandboxServices services)
    {
        SandboxMapKind initialMap = _videoMapsChapter switch
        {
            2 => SandboxMapKind.GlassSkyscraper,
            3 => SandboxMapKind.StoneCastle,
            _ => SandboxMapKind.ForestValley
        };

        services.LoadPresetMap(initialMap, showToast: false);
        services.SetTimeScale(1.0f, showToast: false);
        services.SetPaused(false, showToast: false);
        services.SetStressOverlay(false, showToast: false);
        if (!services.HudVisible)
            services.ToggleHudVisible();
    }

    private void StepMapsFeaturesVideoTimeline(SandboxServices services, int f)
    {
        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        if (voxel == null)
            return;

        var (chapter, lf) = ResolveMapsFeaturesChapterFrame(f);
        if (chapter == 1)
            StepMapsChapter1ForestValley(services, lf);
        else if (chapter == 2)
            StepMapsChapter2StressAndSlowMo(services, lf);
        else
            StepMapsChapter3StoneCastle(services, lf);
    }

    private static void FireShowcaseBlast(
        SandboxServices services,
        Vector3 worldPos,
        float radiusMeters,
        float impulse,
        float damage,
        float fireSplashRadius = 0f)
    {
        services.TriggerBlast(new BlastEvent(
            new NumVec3(worldPos.X, worldPos.Y, worldPos.Z),
            radiusMeters,
            impulse,
            damage,
            fireSplashRadius));
    }

    // -------------------------------------------------------------------------
    // Chapter 1 (360f = 15.0s): FOREST VALLEY — Grass & Dirt, Textures & Trees
    // -------------------------------------------------------------------------
    private void StepMapsChapter1ForestValley(SandboxServices services, int lf)
    {
        var molotov = ToolController.Instance?.Molotov;
        var dynamite = ToolController.Instance?.Dynamite;

        // 0..55 (2.3s): Wide establishing overview of Forest Valley (HUD visible showing 4-Map Switcher + Slow-Mo dock!)
        if (lf <= 55)
        {
            if (lf == 0)
            {
                if (services.ActiveMap != SandboxMapKind.ForestValley)
                    services.LoadPresetMap(SandboxMapKind.ForestValley, showToast: false);
                services.SetTimeScale(1.0f, showToast: false);
                services.SetStressOverlay(false, showToast: false);
                services.SetTool(ToolKind.Dynamite);
                SetShowcaseBanner(
                    "NEW MAP  ·  FOREST VALLEY",
                    "100% Breakable Grass & Dirt Terrain  ·  14 Flammable Trees  ·  Barn, Cabin, Bridge & Watchtower");
            }

            float t = SmoothStep01(lf / 55.0f);
            Vector3 target = new Vector3(Mathf.Lerp(-1.5f, 1.5f, t), Mathf.Lerp(2.6f, 2.0f, t), Mathf.Lerp(-1.0f, 1.5f, t));
            SetCinemaCamera(services, target, Mathf.Lerp(40.0f, 34.0f, t), Mathf.Lerp(45.0f, 37.0f, t), Mathf.Lerp(-34.0f, -31.0f, t));
            return;
        }

        // 56..115 (2.5s): Low close-up texture glide over Grass Turf, Dirt Lane, Mossy Well, Creek Bridge & Oak Tree!
        if (lf <= 115)
        {
            if (lf == 56)
            {
                SetShowcaseBanner(
                    "PROCEDURAL PBR NATURAL TEXTURES",
                    "Overhanging Grass Blades  ·  Stratified Pebbled Soil  ·  Furrowed Bark  ·  Sunlit Leaf Canopies  ·  Mossy Stone");
            }

            float t = SmoothStep01((lf - 56) / 59.0f);
            Vector3 target = new Vector3(
                Mathf.Lerp(-2.0f, 7.2f, t),
                Mathf.Lerp(1.1f, 1.5f, t),
                Mathf.Lerp(4.8f, 6.2f, t));
            SetCinemaCamera(services, target, Mathf.Lerp(13.5f, 15.5f, t), Mathf.Lerp(37.0f, 48.0f, t), Mathf.Lerp(-25.0f, -27.5f, t));
            return;
        }

        // 116..209 (3.9s): Clean Dynamite blasts cratering the Grass & Dirt Meadow AND snapping/toppling the Oak Tree!
        // Uses compact Dynamite (no giant black C4 smoke blanket) so the exposed dirt strata crater & fallen tree stay 100% clear!
        if (lf <= 209)
        {
            if (lf == 116)
            {
                services.SetTool(ToolKind.Dynamite);
                SetShowcaseBanner(
                    "100% BREAKABLE GRASS, DIRT & TREES",
                    "Dynamite Craters Through Green Turf Into Subsoil Strata & Topples the Spreading Oak");
            }

            float panT = SmoothStep01((lf - 116) / 24.0f);
            Vector3 focus = new Vector3(
                Mathf.Lerp(7.2f, 7.6f, panT),
                Mathf.Lerp(1.5f, 1.6f, panT),
                Mathf.Lerp(6.2f, 6.6f, panT));
            float ortho = Mathf.Lerp(15.5f, 20.0f, SmoothStep01((lf - 140) / 55.0f));
            SetCinemaCamera(services, focus, ortho, Mathf.Lerp(48.0f, 38.0f, SmoothStep01((lf - 116) / 93.0f)), -29.0f);

            // Throw 1 Dynamite onto open grass meadow + 1 Dynamite at Oak trunk base (vx=76, vz=56 -> world 9.5, 0.9, 7.0)
            if (lf == 120)
            {
                dynamite?.ThrowDynamite(new Vector3(2.8f, 4.4f, 9.8f), new Vector3(5.6f, 0.65f, 6.2f), shortLob: true, fuseDurationSec: 0.55f);
            }
            else if (lf == 126)
            {
                dynamite?.ThrowDynamite(new Vector3(6.2f, 4.4f, 10.6f), new Vector3(9.4f, 1.0f, 7.0f), shortLob: true, fuseDurationSec: 0.55f);
            }
            return;
        }

        // 210..289 (3.3s): Molotov Cocktail Into the Red Gambrel Barn & Flanking Evergreen Pines!
        if (lf <= 289)
        {
            if (lf == 210)
            {
                services.SetTool(ToolKind.Molotov);
                SetShowcaseBanner(
                    "FLAMMABLE FOREST & RED BARN",
                    "Molotov Splash Ignites Pine Boughs & Barn Timber With Spreading Flames");
            }

            float panT = SmoothStep01((lf - 210) / 22.0f);
            Vector3 focus = new Vector3(
                Mathf.Lerp(7.6f, 9.5f, panT),
                Mathf.Lerp(1.6f, 2.7f, panT),
                Mathf.Lerp(6.6f, -4.4f, panT));
            SetCinemaCamera(services, focus, Mathf.Lerp(20.0f, 24.5f, panT), Mathf.Lerp(38.0f, 46.0f, panT), -31.0f);

            if (lf == 220)
            {
                molotov?.ThrowMolotov(new Vector3(13.5f, 5.2f, -5.5f), new Vector3(10.5f, 2.2f, -11.4f), shortLob: false);
            }
            else if (lf == 230)
            {
                molotov?.ThrowMolotov(new Vector3(12.8f, 4.6f, 4.5f), new Vector3(9.5f, 1.5f, -0.4f), shortLob: false);
            }
            else if (lf == 246)
            {
                // Ignite pine crown & barn rafters directly so bright volumetric flames visibly leap out of the barn & trees!
                services.ElementalFire?.IgniteAt(new Vector3(9.5f, 2.2f, -2.5f), 3.6f, 2.4f);
                services.ElementalFire?.IgniteAt(new Vector3(10.5f, 2.5f, -11.4f), 3.0f, 2.2f);
            }
            return;
        }

        // 290..359 (2.9s): Snap Lookout Watchtower Base on the Grassy Knoll + Calm Unobstructed Aftermath!
        if (lf == 290)
        {
            services.SetTool(ToolKind.Dynamite);
            SetShowcaseBanner(
                "HILLSIDE WATCHTOWER COLLAPSE",
                "Dynamite Shears the Timber Tower Legs on the Grassy Ridge -> Full Unhurried Aftermath");
        }

        float wt = SmoothStep01((lf - 290) / 20.0f);
        Vector3 wFocus = new Vector3(
            Mathf.Lerp(9.5f, -1.5f, wt),
            Mathf.Lerp(2.7f, 3.4f, wt),
            Mathf.Lerp(-4.4f, -9.8f, wt));
        float wOrtho = lf < 328 ? Mathf.Lerp(24.5f, 22.0f, wt) : Mathf.Lerp(22.0f, 38.0f, SmoothStep01((lf - 328) / 31.0f));
        SetCinemaCamera(services, wFocus, wOrtho, Mathf.Lerp(46.0f, 35.0f, SmoothStep01((lf - 290) / 69.0f)), -32.0f);

        if (lf == 298)
        {
            dynamite?.ThrowDynamite(new Vector3(3.2f, 5.2f, -4.5f), new Vector3(-1.5f, 1.2f, -9.4f), shortLob: false, fuseDurationSec: 0.55f);
        }
    }

    // -------------------------------------------------------------------------
    // Chapter 2 (288f = 12.0s): GLASS SKYSCRAPER — Stress X-Ray + Slow-Mo!
    // -------------------------------------------------------------------------
    private void StepMapsChapter2StressAndSlowMo(SandboxServices services, int lf)
    {
        var c4 = ToolController.Instance?.C4;

        // 0..47 (2.0s): Intact 6-Story Glass Skyscraper reveal
        if (lf <= 47)
        {
            if (lf == 0)
            {
                services.SetTimeScale(1.0f, showToast: false);
                services.SetPaused(false, showToast: false);
                services.SetStressOverlay(false, showToast: false);
                services.LoadPresetMap(SandboxMapKind.GlassSkyscraper, showToast: false);
                services.SetTool(ToolKind.RemoteC4);
                SetShowcaseBanner(
                    "NEW MAP  ·  GLASS SKYSCRAPER",
                    "6-Story Concrete/Steel Frame  ·  Wrap-Around Connected Glass Curtain Walls  ·  Cantilevered Balconies");
            }

            float t = SmoothStep01(lf / 47.0f);
            SetCinemaCamera(services, new Vector3(-0.6f, Mathf.Lerp(8.8f, 6.4f, t), 0.2f), Mathf.Lerp(43.0f, 35.0f, t), Mathf.Lerp(44.0f, 38.0f, t), -31.0f);
            return;
        }

        // 48..105 (2.4s): Toggle Continuous 5-Stop Structural Stress X-Ray ON (V)!
        if (lf <= 105)
        {
            if (lf == 48)
            {
                services.SetStressOverlay(true, showToast: false);
                SetShowcaseBanner(
                    "STRUCTURAL STRESS X-RAY  (V)",
                    "Live Engineering Heatmap: Blue = Safe · Emerald/Gold = Load Columns & Balconies · Crimson = Critical");
            }

            float t = SmoothStep01((lf - 48) / 57.0f);
            SetCinemaCamera(services,
                new Vector3(Mathf.Lerp(-0.6f, 2.2f, t), Mathf.Lerp(6.4f, 4.8f, t), Mathf.Lerp(0.2f, 2.6f, t)),
                Mathf.Lerp(35.0f, 24.5f, t),
                Mathf.Lerp(38.0f, 52.0f, t),
                Mathf.Lerp(-31.0f, -26.5f, t));
            return;
        }

        // 106..199 (3.9s): Clean 2x C4 Column Blast Under Stress X-Ray -> 0.25x & 0.1x Slow Motion + Real-Time Camera Orbit!
        if (lf <= 199)
        {
            if (lf == 106)
            {
                SetShowcaseBanner(
                    "LIVE LOAD REDISTRIBUTION  +  SLOW MOTION",
                    "Blasting 2 Front Columns Spikes Neighboring Piers to Pulsing Crimson -> 0.25x & 0.1x Slow-Mo");
                c4?.TryPlaceC4AtWorld(new Vector3(4.95f, 1.35f, 4.95f), Vector3.Back, null);
                c4?.TryPlaceC4AtWorld(new Vector3(1.85f, 1.35f, 4.95f), Vector3.Back, null);
            }
            else if (lf == 116)
            {
                // Let the 2 planted C4 charges alone detonate (zero extra stacked smoke blasts!)
                c4?.DetonateAll();
                services.Camera?.AddTrauma(0.30f);
            }
            else if (lf == 126)
            {
                services.SetTimeScale(0.25f, showToast: false);
                SetShowcaseBanner(
                    "0.25x SLOW MOTION  ·  STRESS X-RAY ACTIVE",
                    "Watch Glass Shards & Crimson Load Spikes in Crisp Slow Motion While Camera Orbits at Full Speed");
            }
            else if (lf == 156)
            {
                services.SetTimeScale(0.10f, showToast: false);
                SetShowcaseBanner(
                    "0.1x ULTRA SLOW MOTION  ·  REAL-TIME CAMERA ORBIT",
                    "10x Slower Physics & Fractures · 100% Full-Speed Responsive Camera Pan, Zoom & Orbit");
            }

            float ot = SmoothStep01((lf - 106) / 93.0f);
            SetCinemaCamera(services,
                new Vector3(Mathf.Lerp(2.2f, 1.0f, ot), Mathf.Lerp(4.8f, 6.4f, ot), Mathf.Lerp(2.6f, 1.2f, ot)),
                Mathf.Lerp(24.5f, 33.0f, ot),
                Mathf.Lerp(52.0f, 18.0f, ot),
                Mathf.Lerp(-26.5f, -29.0f, ot));
            return;
        }

        // 200..287 (3.67s): Toggle Stress X-Ray OFF in 0.25x Slow-Mo, then Return to 1.0x Normal Speed for Clear Aftermath!
        if (lf == 200)
        {
            services.SetStressOverlay(false, showToast: false);
            services.SetTimeScale(0.25f, showToast: false);
            SetShowcaseBanner(
                "0.25x SLOW-MO  ->  1.0x REAL-TIME RESUME",
                "Toggle Stress X-Ray Off Seamlessly Mid-Collapse, Then Resume Full Speed for Clear Rubble Aftermath");
        }
        else if (lf == 224)
        {
            services.SetTimeScale(1.0f, showToast: false);
        }

        float ft = SmoothStep01((lf - 200) / 87.0f);
        SetCinemaCamera(services,
            new Vector3(Mathf.Lerp(1.0f, 0.2f, ft), Mathf.Lerp(6.4f, 5.4f, ft), Mathf.Lerp(1.2f, 0.6f, ft)),
            Mathf.Lerp(33.0f, 41.0f, ft),
            Mathf.Lerp(18.0f, 46.0f, ft),
            Mathf.Lerp(-29.0f, -33.0f, ft));
    }

    // -------------------------------------------------------------------------
    // Chapter 3 (216f = 9.0s): STONE CASTLE — Medieval Fortress Siege!
    // -------------------------------------------------------------------------
    private void StepMapsChapter3StoneCastle(SandboxServices services, int lf)
    {
        var c4 = ToolController.Instance?.C4;
        var anvil = ToolController.Instance?.Anvil;

        // 0..55 (2.3s): Majestic Stone Castle overview
        if (lf <= 55)
        {
            if (lf == 0)
            {
                services.SetTimeScale(1.0f, showToast: false);
                services.SetPaused(false, showToast: false);
                services.SetStressOverlay(false, showToast: false);
                services.LoadPresetMap(SandboxMapKind.StoneCastle, showToast: false);
                services.SetTool(ToolKind.RemoteC4);
                SetShowcaseBanner(
                    "NEW MAP  ·  STONE CASTLE",
                    "Breakable Grassy Plateau  ·  4 Crenelated Mossy-Stone Towers  ·  Gatehouse, Keep & Stables");
            }

            float t = SmoothStep01(lf / 55.0f);
            SetCinemaCamera(services,
                new Vector3(0.0f, Mathf.Lerp(4.4f, 3.8f, t), Mathf.Lerp(0.0f, 3.0f, t)),
                Mathf.Lerp(45.0f, 34.0f, t),
                Mathf.Lerp(44.0f, 36.0f, t),
                -33.0f);
            return;
        }

        // 56..145 (3.75s): Clean C4 Gatehouse & SE Tower Breach + 8.0t Metal Anvil Keep Smash!
        if (lf <= 145)
        {
            if (lf == 56)
            {
                SetShowcaseBanner(
                    "FORTRESS SIEGE  ·  GATEHOUSE BREACH & 8t ANVIL",
                    "C4 Shatters the Mossy-Stone Gatehouse & Craters the Grassy Earthworks -> 8t Anvil Smashes the Keep");
                c4?.TryPlaceC4AtWorld(new Vector3(0.0f, 1.4f, 9.25f), Vector3.Back, null);
                c4?.TryPlaceC4AtWorld(new Vector3(8.9f, 1.6f, 9.45f), Vector3.Back, null);
            }
            else if (lf == 68)
            {
                // Single clean C4 detonation (no stacked extra blasts!) so smoke clears fast!
                c4?.DetonateAll();
                services.Camera?.AddTrauma(0.32f);
            }
            else if (lf == 94)
            {
                services.SetTool(ToolKind.MetalAnvil);
                anvil?.DropAnvilAt(new Vector3(0.0f, 10.6f, -1.25f), massKgOverride: 8000f);
            }
            else if (lf == 104)
            {
                anvil?.DropAnvilAt(new Vector3(1.5f, 10.6f, -0.5f), massKgOverride: 8000f);
            }

            float t = SmoothStep01((lf - 56) / 89.0f);
            SetCinemaCamera(services,
                new Vector3(Mathf.Lerp(0.0f, 1.5f, t), Mathf.Lerp(3.8f, 4.2f, t), Mathf.Lerp(3.0f, 1.5f, t)),
                Mathf.Lerp(34.0f, 36.0f, t),
                Mathf.Lerp(36.0f, 52.0f, t),
                -31.5f);
            return;
        }

        // 146..215 (2.9s): Unhurried Final Aftermath Orbit
        if (lf == 146)
        {
            SetShowcaseBanner(
                "STONE CASTLE  ·  SIEGE AFTERMATH",
                "4 Selectable Maps  ·  Continuous Stress X-Ray  ·  Multi-Speed Slow Motion  ·  100% Breakable");
        }

        float ot = SmoothStep01((lf - 146) / 69.0f);
        SetCinemaCamera(services,
            new Vector3(Mathf.Lerp(1.5f, 0.0f, ot), Mathf.Lerp(4.2f, 3.6f, ot), Mathf.Lerp(1.5f, 1.0f, ot)),
            Mathf.Lerp(36.0f, 44.0f, ot),
            Mathf.Lerp(52.0f, 30.0f, ot),
            -33.0f);
    }
}
