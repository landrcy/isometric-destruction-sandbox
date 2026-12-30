using System;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Core;

/// <summary>
/// Unhurried, cinema-paced All-Weapons Wall Test Range &amp; Hero Building Showcase
/// (<c>--record-video-weapons=&lt;dir&gt;</c> with optional <c>--weapons-chapter=&lt;1..7&gt;</c>
/// for clean per-chapter rendering + ffmpeg crossfade stitching, plus
/// <c>--verify-weapons-shots=&lt;dir&gt;</c> fast keyframe QA).
///
/// Demonstrates ALL 7 demolition tools against all 5 architectural wall types (Glass Curtain,
/// Cedar Timber, Running-Bond Red Brick, Reinforced Concrete + Rebar, Riveted Structural Steel)
/// with generous 2.7s–5.1s calm aftermath lingers at every station, followed by a full
/// multi-weapon demolition of the Brick Industrial Warehouse with an unhurried final orbit.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int Chapter1Frames = 240; // 10.0s: Overview + [5] God Hand (Glass & Brick)
    private const int Chapter2Frames = 216; //  9.0s: [6] Dynamite (Brick vs. Concrete + Rebar)
    private const int Chapter3Frames = 216; //  9.0s: [1] Explosive Barrel (Wood vs. Brick vs. Steel)
    private const int Chapter4Frames = 240; // 10.0s: [2] Spawn Fire & [4] Water (Cedar Timber Cabin Wall)
    private const int Chapter5Frames = 204; //  8.5s: [3] Metal Anvil (3.5t & 8.0t on 3 Structural Bays)
    private const int Chapter6Frames = 204; //  8.5s: [7] Antimatter Bomb (11m Multi-Material Composite Wall)
    private const int Chapter7Frames = 384; // 16.0s: GRAND FINALE — All 7 Weapons vs. Brick Warehouse

    private const int VideoWeaponsTotalFrames =
        Chapter1Frames + Chapter2Frames + Chapter3Frames + Chapter4Frames +
        Chapter5Frames + Chapter6Frames + Chapter7Frames; // 1,704 frames = 71.0s @ 24 fps

    private bool _videoWeaponsMode;
    private bool _videoWeaponsKeyframesOnly;
    private int _videoWeaponsChapter; // 0 = full continuous 7-chapter run, 1..7 = standalone chapter
    private WeaponShowcaseLayout? _weaponLayout;

    private ExplosiveBarrelBody?[] _station4Barrels = new ExplosiveBarrelBody?[3];
    private ExplosiveBarrelBody?[] _station6Barrels = new ExplosiveBarrelBody?[2];
    private ExplosiveBarrelBody?[] _warehouseShowcaseBarrels = new ExplosiveBarrelBody?[3];

    private CanvasLayer? _showcaseBannerLayer;
    private Label? _showcaseBannerTitle;
    private Label? _showcaseBannerSubtitle;

    private static int ParseCliIntArg(string flagName, int defaultValue)
    {
        string? raw = ParseCliDirArg(flagName);
        return int.TryParse(raw, out int parsed) ? parsed : defaultValue;
    }

    private static int GetWeaponsChapterFrameCount(int chapter) => chapter switch
    {
        1 => Chapter1Frames,
        2 => Chapter2Frames,
        3 => Chapter3Frames,
        4 => Chapter4Frames,
        5 => Chapter5Frames,
        6 => Chapter6Frames,
        7 => Chapter7Frames,
        _ => VideoWeaponsTotalFrames
    };

    private void InitializeWeaponsShowcaseArena(SandboxServices services)
    {
        if (services.Structural is not IVoxelSandboxEngine voxel)
            return;

        services.Props?.ClearProps();
        services.ElementalFire?.ExtinguishAll();
        services.FluidWater?.ClearAllWater();
        services.TimeRewind?.ClearHistory();

        _weaponLayout = voxel.StampVoxelWeaponShowcaseArena();
        _initialPieces = voxel.TotalSolidVoxels;

        // Spawn exact showcase Explosive Barrels and keep direct references for crisp cook-off choreography
        IPropManager? props = services.Props;
        if (props != null && _weaponLayout != null)
        {
            if (_videoWeaponsChapter != 7)
            {
                for (int i = 0; i < _weaponLayout.StationBarrelPositions.Length && i < _station4Barrels.Length; i++)
                {
                    NumVec3 p = _weaponLayout.StationBarrelPositions[i];
                    _station4Barrels[i] = props.SpawnProp("explosive_barrel", new Vector3(p.X, p.Y, p.Z), rotDeg: 18f * i) as ExplosiveBarrelBody;
                }

                for (int i = 0; i < _weaponLayout.AntimatterBarrelPositions.Length && i < _station6Barrels.Length; i++)
                {
                    NumVec3 p = _weaponLayout.AntimatterBarrelPositions[i];
                    _station6Barrels[i] = props.SpawnProp("explosive_barrel", new Vector3(p.X, p.Y, p.Z), rotDeg: 25f * i) as ExplosiveBarrelBody;
                }
            }

            // In standalone Chapter 7, place 1 crisp loading-bay barrel (no multi-barrel smoke blanket obscuring Antimatter!)
            int warehouseBarrelLimit = _videoWeaponsChapter == 7 ? 1 : _warehouseShowcaseBarrels.Length;
            for (int i = 0; i < _weaponLayout.WarehouseBarrelPositions.Length && i < warehouseBarrelLimit; i++)
            {
                NumVec3 p = _weaponLayout.WarehouseBarrelPositions[i];
                float y = i == 2 ? 0.25f : 0.0f; // Inside loading bay sits on concrete floor slab
                _warehouseShowcaseBarrels[i] = props.SpawnProp("explosive_barrel", new Vector3(p.X, y, p.Z), rotDeg: 37f * i) as ExplosiveBarrelBody;
            }
        }

        // Keep the sleek minimalist bottom Tools dock visible so active weapons [1]..[7] highlight live,
        // while ToolController suppresses idle mouse-hover placement reticles via SuppressToolHoverPreviews.
        if (!services.HudVisible)
            services.ToggleHudVisible();

        BuildWeaponsShowcaseBanner();
        GD.Print($"[SandboxBootstrapper] Stamped All-Weapons Test Range + Brick Warehouse: {_weaponLayout?.TotalVoxelsStamped:N0} voxels (walls={_weaponLayout?.RangeWallVoxels:N0}, warehouse={_weaponLayout?.WarehouseVoxels:N0}).");
    }

    /// <summary>
    /// On CPU software Vulkan (<c>llvmpipe</c>) during headless showcase capture, dial back
    /// redundant GPU-heavy full-screen passes (4x MSAA, TAA, 4096px 16-tap PCF shadows, full-screen SSAO)
    /// while preserving native 1280x720 HUD, FSR-sharpened 3D, baked voxel corner AO, glow, and
    /// 2048px soft shadows. Real hardware GPUs remain 100% untouched at full project defaults.
    /// </summary>
    private void ApplySoftwareCaptureRenderBoost()
    {
        string adapter = RenderingServer.GetVideoAdapterName() ?? string.Empty;
        if (!adapter.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase))
            return;

        Viewport? vp = GetViewport();
        if (vp != null)
        {
            // Bilinear 0.65 cuts software fragment work by ~58% without FSR's heavy CPU EASU/RCAS passes,
            // while keeping all HUD text/panels razor-sharp at native 1280x720!
            vp.Msaa3D = Viewport.Msaa.Disabled;
            vp.UseTaa = false;
            vp.Scaling3DMode = Viewport.Scaling3DModeEnum.Bilinear;
            vp.Scaling3DScale = 0.65f;
        }

        RenderingServer.DirectionalShadowAtlasSetSize(1024, true);
        RenderingServer.DirectionalSoftShadowFilterSetQuality(RenderingServer.ShadowQuality.SoftVeryLow);

        WorldEnvironment? worldEnv = GetTree().Root.FindChild("WorldEnvironment", true, false) as WorldEnvironment;
        if (worldEnv?.Environment != null)
        {
            worldEnv.Environment.SsaoEnabled = false;
            worldEnv.Environment.SsilEnabled = false;
        }

        GD.Print("[SandboxBootstrapper] Applied software-Vulkan (llvmpipe) capture boost: MSAA=off, TAA=off, Shadows=1024/SoftVeryLow, Bilinear=0.65, SSAO=off.");
    }

    private void BuildWeaponsShowcaseBanner()
    {
        if (_showcaseBannerLayer != null)
            return;

        _showcaseBannerLayer = new CanvasLayer { Name = "WeaponsShowcaseBanner", Layer = 60 };
        AddChild(_showcaseBannerLayer);

        var topCenter = new CenterContainer
        {
            AnchorLeft = 0f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            OffsetTop = 14f,
            OffsetBottom = 64f,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _showcaseBannerLayer.AddChild(topCenter);

        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.06f, 0.075f, 0.10f, 0.84f),
            BorderColor = new Color(1f, 1f, 1f, 0.18f),
            BorderWidthLeft = 1,
            BorderWidthRight = 1,
            BorderWidthTop = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 10,
            CornerRadiusTopRight = 10,
            CornerRadiusBottomLeft = 10,
            CornerRadiusBottomRight = 10,
            ContentMarginLeft = 18f,
            ContentMarginRight = 18f,
            ContentMarginTop = 7f,
            ContentMarginBottom = 7f
        };

        var panel = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        panel.AddThemeStyleboxOverride("panel", style);
        topCenter.AddChild(panel);

        var vbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        vbox.AddThemeConstantOverride("separation", 1);
        panel.AddChild(vbox);

        _showcaseBannerTitle = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _showcaseBannerTitle.AddThemeFontSizeOverride("font_size", 14);
        _showcaseBannerTitle.AddThemeColorOverride("font_color", new Color(0.96f, 0.97f, 0.99f));
        vbox.AddChild(_showcaseBannerTitle);

        _showcaseBannerSubtitle = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _showcaseBannerSubtitle.AddThemeFontSizeOverride("font_size", 11);
        _showcaseBannerSubtitle.AddThemeColorOverride("font_color", new Color(0.68f, 0.74f, 0.84f));
        vbox.AddChild(_showcaseBannerSubtitle);
    }

    private void SetShowcaseBanner(string title, string subtitle)
    {
        if (_showcaseBannerTitle != null)
            _showcaseBannerTitle.Text = title;
        if (_showcaseBannerSubtitle != null)
            _showcaseBannerSubtitle.Text = subtitle;
    }

    private (int Chapter, int LocalFrame) ResolveWeaponsChapterFrame(int f)
    {
        if (_videoWeaponsChapter is >= 1 and <= 7)
            return (_videoWeaponsChapter, f);

        int rem = f;
        int[] counts = [Chapter1Frames, Chapter2Frames, Chapter3Frames, Chapter4Frames, Chapter5Frames, Chapter6Frames, Chapter7Frames];
        for (int i = 0; i < counts.Length; i++)
        {
            if (rem < counts[i])
                return (i + 1, rem);
            rem -= counts[i];
        }
        return (7, Chapter7Frames - 1);
    }

    private bool IsWeaponsShowcaseKeyframe(int f)
    {
        var (ch, lf) = ResolveWeaponsChapterFrame(f);
        return ch switch
        {
            1 => lf == 20 || lf == 92 || lf == 215,
            2 => lf == 18 || lf == 74 || lf == 138 || lf == 195,
            3 => lf == 66 || lf == 195,
            4 => lf == 104 || lf == 150 || lf == 222,
            5 => lf == 76 || lf == 106 || lf == 188,
            6 => lf == 48 || lf == 58 || lf == 76 || lf == 188,
            7 => lf == 16 || lf == 100 || lf == 166 || lf == 224 || lf == 284 || lf == 372,
            _ => false
        };
    }

    private void StepWeaponsShowcaseTimeline(SandboxServices services, int f)
    {
        var (ch, lf) = ResolveWeaponsChapterFrame(f);
        switch (ch)
        {
            case 1: StepWeaponsChapter1GodHand(services, lf); break;
            case 2: StepWeaponsChapter2Dynamite(services, lf); break;
            case 3: StepWeaponsChapter3Barrel(services, lf); break;
            case 4: StepWeaponsChapter4FireWater(services, lf); break;
            case 5: StepWeaponsChapter5Anvil(services, lf); break;
            case 6: StepWeaponsChapter6Antimatter(services, lf); break;
            default: StepWeaponsChapter7WarehouseFinale(services, lf); break;
        }
    }

    // =========================================================================
    // CHAPTER 1 (240f = 10.0s): Studio Overview + [5] GOD HAND (Glass & Brick)
    // =========================================================================
    private void StepWeaponsChapter1GodHand(SandboxServices services, int lf)
    {
        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        GodHandTool? godHand = ToolController.Instance?.GodHand;

        if (lf <= 47)
        {
            if (lf == 0)
            {
                services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
                services.SetTool(ToolKind.GodHand);
                SetShowcaseBanner("ALL WEAPONS SHOWCASE", "5 Architectural Wall Materials  ·  7 Demolition Tools  ·  Building Finale");
            }

            float s = SmoothStep(lf / 47.0f);
            Vector3 target = new Vector3(-3.0f, 2.0f, 4.0f).Lerp(new Vector3(-7.0f, 1.8f, 10.0f), s);
            SetCinemaCamera(services, target, Mathf.Lerp(45.0f, 36.0f, s), Mathf.Lerp(32.0f, 22.0f, s), Mathf.Lerp(-33.0f, -27.0f, s));
            return;
        }

        if (lf == 48)
        {
            services.SetTool(ToolKind.GodHand);
            SetShowcaseBanner("1 / 7  ·  GOD HAND", "Glass Curtain Ripple Cascade  vs.  Red Brick Wall Rip & Shockwave Punch");
        }
        else if (lf == 72)
        {
            // Poke far-left glass pane -> triggers 6-pane left-to-right connected domino shatter!
            voxel?.RipVoxelClusterAt(
                new Vector3(-20.8f, 1.85f, 15.05f),
                Vector3.Back,
                new Vector3(0.4f, 1.2f, 5.8f),
                radiusMeters: 0.42f);
        }
        else if (lf == 120)
        {
            // Grab & tension-rip a cohesive running-bond Brick cluster off the Brick Wall
            voxel?.RipVoxelClusterAt(
                new Vector3(-15.2f, 1.85f, 15.10f),
                Vector3.Back,
                new Vector3(-2.6f, 2.8f, 7.2f),
                radiusMeters: 0.98f);
        }
        else if (lf == 144)
        {
            // Empty-handed telekinetic Shockwave Punch through the right side of the Brick Wall
            godHand?.DeliverTelekineticShockwavePunchAtWorld(
                new Vector3(-13.8f, 1.55f, 15.10f),
                Vector3.Back,
                new Vector3(0.0f, -0.05f, -1.0f));
        }

        if (lf <= 66)
        {
            float s = SmoothStep((lf - 48) / 18.0f);
            Vector3 target = new Vector3(-7.0f, 1.8f, 10.0f).Lerp(new Vector3(-17.0f, 1.55f, 15.0f), s);
            SetCinemaCamera(services, target, Mathf.Lerp(36.0f, 11.4f, s), Mathf.Lerp(22.0f, 16.0f, s), Mathf.Lerp(-27.0f, -20.5f, s));
        }
        else
        {
            float s = SmoothStep((lf - 66) / 173.0f);
            Vector3 target = new Vector3(-17.0f, 1.55f, 15.0f).Lerp(new Vector3(-16.6f, 1.45f, 15.2f), s);
            SetCinemaCamera(services, target, Mathf.Lerp(11.4f, 12.6f, s), Mathf.Lerp(16.0f, 28.0f, s), Mathf.Lerp(-20.5f, -22.5f, s));
        }
    }

    // =========================================================================
    // CHAPTER 2 (216f = 9.0s): [6] DYNAMITE (Red Brick vs. Concrete + Rebar)
    // =========================================================================
    private void StepWeaponsChapter2Dynamite(SandboxServices services, int lf)
    {
        DynamiteTool? dynamite = ToolController.Instance?.Dynamite;

        if (lf == 0)
        {
            services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
            services.SetTool(ToolKind.Dynamite);
            SetShowcaseBanner("2 / 7  ·  THROWABLE DYNAMITE", "Red Brick Masonry  vs.  Reinforced Concrete with Embedded Steel Rebar");
        }
        else if (lf == 14)
        {
            // Gentle short lob onto the Red Brick wall plinth so it settles ~0.25m dead-center!
            dynamite?.SetScriptedAimPreview(
                origin: new Vector3(-6.50f, 2.15f, 16.35f),
                target: new Vector3(-6.50f, 0.20f, 15.38f),
                surfaceNormal: Vector3.Up,
                shortLob: true);
        }
        else if (lf == 24)
        {
            dynamite?.ClearScriptedAimPreview();
            dynamite?.ThrowDynamite(
                origin: new Vector3(-6.50f, 2.15f, 16.35f),
                target: new Vector3(-6.50f, 0.20f, 15.38f),
                shortLob: true);
        }
        else if (lf == 78)
        {
            // Staggered AFTER Brick detonation (lf ~72) so blast #1 never punts stick #2!
            dynamite?.SetScriptedAimPreview(
                origin: new Vector3(-1.50f, 2.15f, 16.35f),
                target: new Vector3(-1.50f, 0.20f, 15.40f),
                surfaceNormal: Vector3.Up,
                shortLob: true);
        }
        else if (lf == 88)
        {
            dynamite?.ClearScriptedAimPreview();
            dynamite?.ThrowDynamite(
                origin: new Vector3(-1.50f, 2.15f, 16.35f),
                target: new Vector3(-1.50f, 0.20f, 15.40f),
                shortLob: true);
        }

        float s = SmoothStep(lf / 215.0f);
        Vector3 target = new Vector3(-4.0f, 1.55f, 15.0f).Lerp(new Vector3(-3.8f, 1.45f, 15.2f), s);
        SetCinemaCamera(services, target, Mathf.Lerp(11.2f, 12.6f, s), Mathf.Lerp(16.0f, 27.0f, s), Mathf.Lerp(-21.0f, -23.0f, s));
    }

    // =========================================================================
    // CHAPTER 3 (216f = 9.0s): [1] EXPLOSIVE BARREL (Wood / Brick / Steel)
    // =========================================================================
    private void StepWeaponsChapter3Barrel(SandboxServices services, int lf)
    {
        if (lf == 0)
        {
            ToolController.Instance?.Dynamite?.ClearScriptedAimPreview();
            services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
            services.SetTool(ToolKind.ExplosiveBarrel);
            SetShowcaseBanner("3 / 7  ·  EXPLOSIVE BARREL", "Cedar Wood Wall  vs.  Red Brick Wall  vs.  Riveted Structural Steel Wall");
        }
        else if (lf == 24)
        {
            TriggerBarrelSafely(_station4Barrels[0], 0.45f); // Cedar Wood wall
        }
        else if (lf == 52)
        {
            TriggerBarrelSafely(_station4Barrels[1], 0.45f); // Red Brick wall
        }
        else if (lf == 80)
        {
            TriggerBarrelSafely(_station4Barrels[2], 0.45f); // Structural Steel wall
        }

        float s = SmoothStep(lf / 215.0f);
        Vector3 target = new Vector3(-14.5f, 1.6f, 2.7f).Lerp(new Vector3(-14.2f, 1.5f, 2.8f), s);
        SetCinemaCamera(services, target, Mathf.Lerp(15.8f, 17.4f, s), Mathf.Lerp(16.0f, 28.0f, s), Mathf.Lerp(-22.5f, -24.5f, s));
    }

    // =========================================================================
    // CHAPTER 4 (240f = 10.0s): [2] SPAWN FIRE & [4] WATER (Cedar Cabin Wall)
    // =========================================================================
    private void StepWeaponsChapter4FireWater(SandboxServices services, int lf)
    {
        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        bool softwareVulkan = IsSoftwareVulkan();
        bool cpuHeadless = IsHeadlessDummy();

        if (lf == 0)
        {
            services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
            services.SetTool(ToolKind.SpawnFire);
            SetShowcaseBanner("4 / 7  ·  SPAWN FIRE & WATER", "Volumetric Voxel Burn on Cedar Timber  ->  SSFR Water Hose & Steam Quench");
        }
        else if (lf == 24)
        {
            // Ignite left-center cedar plank wall + porch edge for rich sustained burn
            voxel?.IgniteVoxelsAt(new Vector3(5.15f, 1.15f, 15.05f), 1.45f, 3.0f);
            services.ElementalFire?.IgniteAt(new Vector3(5.15f, 1.25f, 15.05f), 2.4f, 2.1f);
            services.ElementalFire?.SpawnBurningFuelPuddle(new Vector3(5.15f, 0.28f, 15.45f), 1.25f, 10.0f);
        }
        else if (lf == 54)
        {
            // Second roaring flame tongue climbing up toward shingle eaves
            voxel?.IgniteVoxelsAt(new Vector3(5.55f, 2.35f, 15.05f), 1.35f, 2.8f);
            services.ElementalFire?.IgniteAt(new Vector3(5.55f, 2.40f, 15.05f), 2.1f, 2.0f);
        }
        else if (lf == 126)
        {
            // Switch visibly to [4] Water on the HUD dock!
            services.SetTool(ToolKind.WaterTool);
            // Hydraulic burst shatters the right-side glass window on contact
            voxel?.RipVoxelClusterAt(new Vector3(6.95f, 1.60f, 15.02f), Vector3.Back, new Vector3(0.2f, 0.5f, -3.5f), radiusMeters: 0.45f);
        }

        // Sustained glossy blue SSFR Water hose + balanced quench bursts across lf = 126..174 (2.0s)
        if (lf >= 126 && lf <= 174)
        {
            float wt = (lf - 126) / 48.0f;
            Vector3 nozzle = new(7.8f, 2.75f, 18.2f);
            Vector3 aim = new(Mathf.Lerp(7.15f, 4.95f, wt), Mathf.Lerp(1.65f, 2.35f, MathF.Sin(wt * MathF.PI)), 15.0f);
            Vector3 vel = (aim - nozzle).Normalized() * 14.5f;
            int streamCount = cpuHeadless ? 14 : (softwareVulkan ? 32 : 90);
            services.FluidWater?.EmitHoseStream(nozzle, vel, streamCount);

            if (lf == 132 || lf == 148 || lf == 164)
            {
                int floodCount = cpuHeadless ? 150 : (softwareVulkan ? 420 : 1250);
                services.FluidWater?.EmitFloodBurst(new Vector3(5.35f, 3.6f, 15.15f), floodCount, 1.50f);
                services.ElementalFire?.ApplyWaterCooling(new Vector3(5.35f, 1.6f, 15.15f), 2.8f, 1.25f);
                services.ElementalFire?.SpawnSteamBurst(new Vector3(5.35f, 2.1f, 15.15f), 1.35f);
            }
        }

        float s = SmoothStep(lf / 239.0f);
        Vector3 target = new Vector3(6.0f, 1.65f, 15.2f).Lerp(new Vector3(5.9f, 1.55f, 15.3f), s);
        SetCinemaCamera(services, target, Mathf.Lerp(10.6f, 12.0f, s), Mathf.Lerp(22.0f, 34.0f, s), Mathf.Lerp(-21.5f, -23.5f, s));
    }

    // =========================================================================
    // CHAPTER 5 (204f = 8.5s): [3] METAL ANVIL (Wood/Brick, Concrete & Steel)
    // =========================================================================
    private void StepWeaponsChapter5Anvil(SandboxServices services, int lf)
    {
        if (lf == 0)
        {
            services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
            services.SetTool(ToolKind.MetalAnvil);
            SetShowcaseBanner("5 / 7  ·  METAL ANVIL (3.5t & 8.0t)", "Wood/Brick Roof Crush  vs.  2-Tier Concrete Smash  vs.  Structural Steel Arrest");
        }
        else if (lf == 22)
        {
            // 3.5t Anvil straight onto Wood/Brick Roof Deck -> crushes clean to floor!
            DropShowcaseAnvil(services, new Vector3(-18.0f, 3.0f, -11.5f), dropHeightMeters: 11.5f, massKg: 3500f, rotDeg: 8f);
        }
        else if (lf == 50)
        {
            // 8.0t Mega-Anvil straight onto 2-Tier Reinforced Concrete Frame -> punches through BOTH floors!
            DropShowcaseAnvil(services, new Vector3(-13.0f, 3.2f, -11.5f), dropHeightMeters: 13.0f, massKg: 8000f, rotDeg: 0f);
        }
        else if (lf == 78)
        {
            // 3.5t Anvil onto Heavy Structural Steel Truss Frame -> arrests solidly on steel girders!
            DropShowcaseAnvil(services, new Vector3(-8.0f, 3.0f, -11.5f), dropHeightMeters: 11.5f, massKg: 3500f, rotDeg: -10f);
        }

        float s = SmoothStep(lf / 203.0f);
        Vector3 target = new Vector3(-13.0f, 2.0f, -11.5f).Lerp(new Vector3(-12.8f, 1.8f, -11.5f), s);
        SetCinemaCamera(services, target, Mathf.Lerp(15.8f, 17.2f, s), Mathf.Lerp(22.0f, 33.0f, s), Mathf.Lerp(-25.0f, -26.5f, s));
    }

    // =========================================================================
    // CHAPTER 6 (204f = 8.5s): [7] ANTIMATTER BOMB vs. 11m Composite Wall
    // =========================================================================
    private void StepWeaponsChapter6Antimatter(SandboxServices services, int lf)
    {
        AntimatterTool? antimatter = ToolController.Instance?.Antimatter;

        if (lf == 0)
        {
            services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
            services.SetTool(ToolKind.AntimatterBomb);
            antimatter?.SetRadiusTier(0); // Compact 2.6m preview ring
            SetShowcaseBanner("6 / 7  ·  ANTIMATTER BOMB", "Small-Start 1:1 Contact Break  ·  Random Clump Suction  ·  Strong Steel Hold");
        }
        else if (lf == 20)
        {
            antimatter?.SetScriptedAimPreview(new Vector3(8.5f, 1.9f, -11.5f), Vector3.Up);
        }
        else if (lf == 32)
        {
            antimatter?.ClearScriptedAimPreview();
            // 3.10m sphere: cuts cleanly through Brick & half of Steel+Concrete; collapse pulls outer Wood/Glass/Brick clumps & both red barrels while outer Steel+Concrete resists!
            antimatter?.DropAntimatterBombAt(new Vector3(8.5f, 1.9f, -11.5f), 3.10f);
        }

        float s = SmoothStep(lf / 203.0f);
        Vector3 target = new Vector3(8.5f, 1.8f, -11.2f).Lerp(new Vector3(8.5f, 1.7f, -11.3f), s);
        SetCinemaCamera(services, target, Mathf.Lerp(15.8f, 17.0f, s), Mathf.Lerp(18.0f, 30.0f, s), Mathf.Lerp(-23.0f, -25.0f, s));
    }

    // =========================================================================
    // CHAPTER 7 (360f = 15.0s): GRAND FINALE — ALL 7 WEAPONS vs. BRICK WAREHOUSE
    // =========================================================================
    private void StepWeaponsChapter7WarehouseFinale(SandboxServices services, int lf)
    {
        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        DynamiteTool? dynamite = ToolController.Instance?.Dynamite;
        AntimatterTool? antimatter = ToolController.Instance?.Antimatter;
        bool softwareVulkan = IsSoftwareVulkan();
        bool cpuHeadless = IsHeadlessDummy();

        if (lf == 0)
        {
            antimatter?.ClearScriptedAimPreview();
            services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
            services.SetTool(ToolKind.GodHand);
            SetShowcaseBanner("FINALE  ·  BRICK INDUSTRIAL WAREHOUSE", "Every Weapon Combined  —  Unhurried Full Destruction & Aftermath");
        }
        else if (lf == 18)
        {
            // [5] God Hand: shatter East multi-pane glass window bay (domino ripple!)
            voxel?.RipVoxelClusterAt(new Vector3(14.32f, 2.05f, 6.75f), Vector3.Right, new Vector3(5.5f, 1.0f, 0.2f), radiusMeters: 0.42f);
        }
        else if (lf == 34)
        {
            // [5] God Hand: rip cohesive brick pilaster off sunlit East facade
            voxel?.RipVoxelClusterAt(new Vector3(14.32f, 2.15f, 5.95f), Vector3.Right, new Vector3(7.5f, 2.6f, 1.0f), radiusMeters: 0.98f);
        }
        else if (lf == 46)
        {
            // [6] Dynamite: steep low-rebound short lob squarely against sunlit East brick wall base -> crisp breach at lf ~94!
            services.SetTool(ToolKind.Dynamite);
            dynamite?.ThrowDynamite(
                origin: new Vector3(15.45f, 2.85f, 4.10f),
                target: new Vector3(14.72f, 0.22f, 4.10f),
                shortLob: true);
        }
        else if (lf == 102)
        {
            // [2] Spawn Fire: ignite exposed interior wooden shelving & roof trusses through East breach
            services.SetTool(ToolKind.SpawnFire);
            voxel?.IgniteVoxelsAt(new Vector3(13.1f, 1.85f, 4.35f), 1.65f, 3.0f);
            services.ElementalFire?.IgniteAt(new Vector3(13.1f, 2.0f, 4.35f), 2.8f, 2.1f);
            services.ElementalFire?.SpawnBurningFuelPuddle(new Vector3(12.8f, 0.30f, 4.40f), 1.35f, 9.0f);
        }
        else if (lf == 150)
        {
            // [4] Water: switch tool & douse the burning interior breach with blue water + white steam!
            services.SetTool(ToolKind.WaterTool);
        }
        else if (lf == 186)
        {
            // [3] Metal Anvil: drop 3.5t Forged Steel Anvil straight through the glass skylight & roof trusses!
            services.SetTool(ToolKind.MetalAnvil);
            DropShowcaseAnvil(services, new Vector3(10.0f, 5.0f, 5.0f), dropHeightMeters: 12.8f, massKg: 3500f, rotDeg: 14f);
        }
        else if (lf == 212)
        {
            // [1] Explosive Barrel: single front loading-bay barrel cook-off -> clean fireball & brick blowout!
            services.SetTool(ToolKind.ExplosiveBarrel);
            TriggerBarrelSafely(_warehouseShowcaseBarrels[0], 0.35f);
        }
        else if (lf == 266)
        {
            // [7] Antimatter Bomb: drop Standard 4.25m sphere onto front-right corner after single-barrel smoke clears!
            services.SetTool(ToolKind.AntimatterBomb);
            antimatter?.SetRadiusTier(AntimatterMath.DefaultTierIndex);
            antimatter?.DropAntimatterBombAt(new Vector3(13.3f, 3.5f, 6.2f), AntimatterMath.DefaultRadiusMeters);
        }

        // Warehouse Water cascade across lf = 150..176
        if (lf >= 150 && lf <= 176)
        {
            Vector3 nozzle = new(17.5f, 3.4f, 5.8f);
            Vector3 aim = new(13.2f, 2.0f, 4.3f);
            int streamCount = cpuHeadless ? 12 : (softwareVulkan ? 26 : 80);
            services.FluidWater?.EmitHoseStream(nozzle, (aim - nozzle).Normalized() * 14.0f, streamCount);

            if (lf == 154 || lf == 168)
            {
                int burst = cpuHeadless ? 140 : (softwareVulkan ? 340 : 1100);
                services.FluidWater?.EmitFloodBurst(new Vector3(13.3f, 4.6f, 4.4f), burst, 1.45f);
                services.ElementalFire?.ApplyWaterCooling(new Vector3(13.1f, 1.9f, 4.4f), 2.8f, 1.2f);
                services.ElementalFire?.SpawnSteamBurst(new Vector3(13.2f, 2.3f, 4.4f), 1.3f);
            }
        }

        if (lf <= 190)
        {
            // Frame East glass ripple, brick rip, Dynamite breach, Fire blaze & Water steam cleanly
            float s = SmoothStep(lf / 190.0f);
            Vector3 target = new Vector3(11.4f, 2.5f, 5.2f).Lerp(new Vector3(10.6f, 2.5f, 5.4f), s);
            SetCinemaCamera(services, target, Mathf.Lerp(16.0f, 17.6f, s), Mathf.Lerp(54.0f, 38.0f, s), Mathf.Lerp(-24.5f, -26.5f, s));
        }
        else if (lf <= 284)
        {
            // Frame skylight Anvil smash, single loading-bay fireball & Antimatter sphere expansion + collapse pull!
            float s = SmoothStep((lf - 190) / 94.0f);
            Vector3 target = new Vector3(10.6f, 2.5f, 5.4f).Lerp(new Vector3(10.8f, 2.35f, 5.6f), s);
            SetCinemaCamera(services, target, Mathf.Lerp(17.6f, 18.4f, s), Mathf.Lerp(38.0f, 44.0f, s), Mathf.Lerp(-26.5f, -26.0f, s));
        }
        else
        {
            // Full 4.1s calm, unhurried aftermath orbit around the settled multi-weapon ruin (NO rewind!)
            float s = SmoothStep((lf - 284) / 99.0f);
            Vector3 target = new Vector3(10.8f, 2.35f, 5.6f).Lerp(new Vector3(10.0f, 2.1f, 5.2f), s);
            SetCinemaCamera(services, target, Mathf.Lerp(18.4f, 21.4f, s), Mathf.Lerp(44.0f, 26.0f, s), Mathf.Lerp(-26.0f, -28.0f, s));
        }
    }

    private static void TriggerBarrelSafely(ExplosiveBarrelBody? barrel, float cookSec)
    {
        if (barrel != null && GodotObject.IsInstanceValid(barrel) && !barrel.IsDetonated && !barrel.IsParkedInVoid)
            barrel.TriggerCookOff(cookSec);
    }

    private static float SmoothStep(float t)
    {
        float c = Math.Clamp(t, 0f, 1f);
        return c * c * (3f - 2f * c);
    }
}
