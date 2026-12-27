using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using DestructionSandbox.Data;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Core;

/// <summary>
/// Deterministic root scene bootstrapper for SandboxMain.tscn.
/// Wires AgX filmic studio lighting (key sun, cool rim fill, WorldEnvironment), instantiates all 12 runtime
/// engines &amp; UI layers deterministically in code (zero fragile .tscn script UID mismatches), applies startup
/// DaylightPhotoStudio + TelephotoIsometric (16°) defaults, stamps the 4-building Architectural Showcase
/// onto the infinite concrete-to-hologram baseplate, saves the F9 quick snapshot, and drives both:
///   - --verify-shots=&lt;output_dir&gt; : 11-shot cinema &amp; recursive-pulverization verification + 4-tier telemetry
///   - --record-video=&lt;output_dir&gt; : 240-frame (10.0s @ 24 fps) live cinema video capture (frame_0000.jpg..frame_0239.jpg)
/// </summary>
public partial class SandboxBootstrapper : Node3D
{
    private readonly record struct ShowcasePlacement(string BlueprintName, GridPos OriginOffset, int RotY);

    // Balanced architectural diorama across the 64m solid concrete core (grid [-16..+15]) framed cleanly at Yaw=45°:
    // - Office Tower: center-left hero skyscraper (5x7x5)
    // - Truss Bridge: clean single-deck riveted steel Warren through-truss highway bridge (9x3x3)
    // - Timber Cottage: 100% flush 4-corner honey-cedar Craftsman cabin (4x3x3)
    // - Brick Warehouse + Barrel/Fuel Depot: weathered red-brick factory with twin roll-up bays (6x3x5)
    private static readonly ShowcasePlacement[] DefaultShowcaseLayout =
    [
        new("office_tower", new GridPos(-11, 0, -5), 0),
        new("truss_bridge", new GridPos(0, 0, -9), 0),
        new("timber_cottage", new GridPos(-7, 0, 5), 0),
        new("brick_warehouse", new GridPos(6, 0, 1), 0)
    ];

    private static readonly (string FullTypeName, string NodeName)[] EngineManifest =
    [
        // Order matters: baseplate, camera, audio, and rewind initialize before structures/props/UI.
        ("DestructionSandbox.Render.TestbedPlate", "TestbedPlate"),
        ("DestructionSandbox.Camera.IsoCameraRig", "IsoCameraRig"),
        ("DestructionSandbox.Audio.DynamicAudioEngine", "DynamicAudioEngine"),
        ("DestructionSandbox.Rewind.TimeRewindEngine", "TimeRewindEngine"),
        ("DestructionSandbox.Structural.StructuralEngine", "StructuralEngine"),
        ("DestructionSandbox.Fluid.GpuWaterEngine", "GpuWaterEngine"),
        ("DestructionSandbox.Elemental.ElementalFireEngine", "ElementalFireEngine"),
        ("DestructionSandbox.Props.PropManager", "PropManager"),
        ("DestructionSandbox.Building.LiveBuildController", "LiveBuildController"),
        ("DestructionSandbox.Tools.ToolController", "ToolController"),
        ("DestructionSandbox.UI.MinimalSandboxHud", "MinimalSandboxHud"),
        ("DestructionSandbox.UI.CustomizerDrawerF1", "CustomizerDrawerF1")
    ];

    private sealed class ShotRecord
    {
        public string File { get; set; } = string.Empty;
        public bool Saved { get; set; }
        public float Fps { get; set; }
        public float FrameTimeMs { get; set; }
        public int StaticPieces { get; set; }
        public int ActiveShards { get; set; }
        public int StaticRubble { get; set; }
        public int ActivePulverizedCount { get; set; }
        public int ActiveWaterParticles { get; set; }
        public int BurningNodes { get; set; }
        public int RewindFramesBuffered { get; set; }
        public string ActiveTier { get; set; } = string.Empty;
        public string LightingPreset { get; set; } = string.Empty;
        public string LensMode { get; set; } = string.Empty;
        public bool GovernorThrottling { get; set; }
    }

    private sealed class QualityTierCheckRecord
    {
        public string Tier { get; set; } = string.Empty;
        public int MaxWaterParticles { get; set; }
        public int WaterSolverIterations { get; set; }
        public int MaxActiveShards { get; set; }
        public int MaxStaticRubble { get; set; }
        public int MaxFireSmokeParticles { get; set; }
        public int ShadowMapSize { get; set; }
        public int ShadowCascades { get; set; }
        public bool EnableSsao { get; set; }
        public bool EnableSsil { get; set; }
        public bool EnableTaa { get; set; }
        public bool EnableGlow { get; set; }
        public float Fps { get; set; }
        public float FrameTimeMs { get; set; }
        public int StaticPieces { get; set; }
    }

    private sealed class VerifyReport
    {
        public string OutputDir { get; set; } = string.Empty;
        public string Renderer { get; set; } = string.Empty;
        public string VideoAdapter { get; set; } = string.Empty;
        public int InitialShowcasePieces { get; set; }
        public int InitialShowcaseProps { get; set; }
        public int RewindRestoredPieceDelta { get; set; }
        public int PeakPulverizedCount { get; set; }
        public List<string> WiredEngines { get; set; } = new();
        public List<string> MissingEngines { get; set; } = new();
        public List<ShotRecord> Shots { get; set; } = new();
        public List<QualityTierCheckRecord> QualityTierChecks { get; set; } = new();
        public TelemetrySnapshot FinalTelemetry { get; set; }
    }

    private enum VerifyPhase
    {
        None = 0,
        Shot01DaylightShowcase,
        Shot02GoldenHourShowcase,
        Shot03DarkHolodeckShowcase,
        Shot04PreIgniteCottage,
        Shot04BlastVolumetricFireball,
        Shot05CloseupFractureRebarFire,
        Shot06SsfrWaterFloodSteam,
        Shot07HologramEdgeDigitize,
        Shot08RewindAndCustomizer,
        Shot09CloseupArchitectureSeams,
        Shot10TextureFractureCloseup,
        Shot11RecursivePulverizeSetup,
        Shot11RecursivePulverizeStep2,
        Shot11RecursivePulverizeToDust,
        AuditQualityTiers,
        Done
    }

    private const int VideoFps = 24;
    private const int VideoTotalFrames = 240; // 10.0s @ 24 fps
    private const int VideoLongTotalFrames = 600; // 25.0s @ 24 fps

    private readonly List<string> _wiredEngines = new();
    private readonly List<string> _missingEngines = new();

    private string? _verifyShotsDir;
    private VerifyPhase _verifyPhase = VerifyPhase.None;
    private int _phaseFrames;
    private float _phaseElapsedSec;
    private int _initialPieces;
    private int _initialProps;
    private float _preBlastBufferedSec;
    private int _preRewindStaticPieces;
    private int _rewindRestoredDelta;
    private int _peakPulverizedCount;
    private float _rewindElapsedSec;
    private readonly List<ShotRecord> _shotRecords = new();
    private readonly List<QualityTierCheckRecord> _qualityTierChecks = new();

    // --record-video=<dir> (240f = 10.0s @ 24fps) / --record-video-long=<dir> (600f = 25.0s @ 24fps)
    private string? _recordVideoDir;
    private bool _recordingVideo;
    private bool _videoLongMode;
    private int _videoTargetFrames = VideoTotalFrames;
    private int _videoFrame;
    private int _videoSavedFrames;

    public override void _Ready()
    {
        var services = SandboxServices.Instance;
        if (services == null)
        {
            GD.PushError("[SandboxBootstrapper] SandboxServices autoload is missing!");
            return;
        }

        // 1. Bind & verify AgX Cinema Studio WorldEnvironment + Key Sun + Rim Fill Light
        EnsureStudioLighting(services);

        // 2. Deterministically instantiate and add all 12 runtime engines & UI layers
        InstantiateAllEngines();

        // 3. Apply Wave 4/9 startup defaults: DaylightPhotoStudio + TelephotoIsometric (16°) + Quality Budgets
        services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
        services.SetCameraLensMode(CameraLensMode.TelephotoIsometric);
        services.NotifyCatalogEdited();
        services.BroadcastQualityBudget();

        // 4. Stamp the iconic 4-building Architectural Showcase onto the solid concrete core
        StampArchitecturalShowcase(services);

        // 5. Frame the 16° telephoto isometric overview cleanly & save the F9 quick-restore snapshot
        services.Camera?.ResetView();
        services.Camera?.SetLensMode(CameraLensMode.TelephotoIsometric);
        services.Camera?.FocusOn(new Vector3(0f, 2.0f, 0f), 46.0f);
        services.QuickSaveSnapshot();

        // 6. Check for CLI cinema video capture (--record-video=<dir> / --record-video-long=<dir>) or 11-shot verification
        string? longDir = ParseCliDirArg("--record-video-long");
        _recordVideoDir = !string.IsNullOrWhiteSpace(longDir) ? longDir : ParseCliDirArg("--record-video");
        if (!string.IsNullOrWhiteSpace(_recordVideoDir))
        {
            Directory.CreateDirectory(_recordVideoDir);
            _recordingVideo = true;
            _videoLongMode = !string.IsNullOrWhiteSpace(longDir);
            _videoTargetFrames = _videoLongMode ? VideoLongTotalFrames : VideoTotalFrames;
            _videoFrame = 0;
            _videoSavedFrames = 0;
            // Clean cinema presentation without HUD clutter during video capture
            if (services.HudVisible)
                services.ToggleHudVisible();
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            GD.Print($"[SandboxBootstrapper] Cinema video capture armed ({_videoTargetFrames} frames @ {VideoFps}fps, long={_videoLongMode}) -> {_recordVideoDir}");
            return;
        }

        _verifyShotsDir = ParseCliDirArg("--verify-shots");
        if (!string.IsNullOrWhiteSpace(_verifyShotsDir))
        {
            Directory.CreateDirectory(_verifyShotsDir);
            _verifyPhase = VerifyPhase.Shot01DaylightShowcase;
            _phaseFrames = 0;
            GD.Print($"[SandboxBootstrapper] Automated 11-shot cinema verification armed -> {_verifyShotsDir}");
        }
    }

    public override void _Process(double delta)
    {
        if (_recordingVideo)
        {
            StepCinemaVideoCapture();
            return;
        }

        if (_verifyPhase == VerifyPhase.None || _verifyPhase == VerifyPhase.Done)
            return;

        StepAutomatedVerification((float)delta);
    }

    private void EnsureStudioLighting(SandboxServices services)
    {
        var worldEnv = GetNodeOrNull<WorldEnvironment>("StudioEnvironment");
        if (worldEnv == null)
        {
            var skyMat = new ProceduralSkyMaterial
            {
                SkyTopColor = new Color(0.36f, 0.58f, 0.86f),
                SkyHorizonColor = new Color(0.82f, 0.88f, 0.94f),
                SkyCurve = 0.22f,
                GroundBottomColor = new Color(0.24f, 0.27f, 0.31f),
                GroundHorizonColor = new Color(0.76f, 0.81f, 0.86f),
                GroundCurve = 0.16f,
                SunAngleMax = 14.0f,
                SunCurve = 0.09f
            };
            var env = new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Sky,
                Sky = new Sky { SkyMaterial = skyMat },
                AmbientLightSource = Godot.Environment.AmbientSource.Sky,
                AmbientLightColor = new Color(0.78f, 0.84f, 0.92f),
                AmbientLightEnergy = 0.42f,
                ReflectedLightSource = Godot.Environment.ReflectionSource.Sky,
                TonemapMode = Godot.Environment.ToneMapper.Agx,
                TonemapExposure = 1.06f,
                TonemapWhite = 6.0f,
                SsaoEnabled = true,
                SsaoRadius = 1.8f,
                SsaoIntensity = 1.65f,
                SsaoPower = 1.65f,
                GlowEnabled = true,
                GlowIntensity = 0.34f,
                GlowStrength = 0.78f,
                GlowBloom = 0.08f,
                GlowBlendMode = Godot.Environment.GlowBlendModeEnum.Screen,
                FogEnabled = true,
                FogMode = Godot.Environment.FogModeEnum.Depth,
                FogLightColor = new Color(0.80f, 0.86f, 0.92f),
                FogDepthBegin = 212.0f,
                FogDepthEnd = 390.0f,
                FogDepthCurve = 1.4f
            };
            worldEnv = new WorldEnvironment
            {
                Name = "StudioEnvironment",
                Environment = env
            };
            AddChild(worldEnv);
        }

        var sun = GetNodeOrNull<DirectionalLight3D>("StudioSun");
        if (sun == null)
        {
            sun = new DirectionalLight3D
            {
                Name = "StudioSun",
                Position = new Vector3(0f, 42f, 0f),
                LightColor = new Color(1.0f, 0.97f, 0.92f),
                LightEnergy = 1.65f,
                ShadowEnabled = true,
                ShadowOpacity = 0.94f,
                ShadowBias = 0.035f,
                ShadowNormalBias = 1.25f,
                ShadowBlur = 0.9f,
                DirectionalShadowMode = DirectionalLight3D.ShadowMode.Parallel4Splits,
                DirectionalShadowMaxDistance = 280.0f
            };
            AddChild(sun);
        }

        var rim = GetNodeOrNull<DirectionalLight3D>("StudioRimLight");
        if (rim == null)
        {
            rim = new DirectionalLight3D
            {
                Name = "StudioRimLight",
                Position = new Vector3(0f, 28f, 0f),
                RotationDegrees = new Vector3(-25f, -140f, 0f),
                LightColor = new Color(0.76f, 0.86f, 1.0f),
                LightEnergy = 0.38f,
                ShadowEnabled = false
            };
            AddChild(rim);
        }

        services.StudioEnvironment = worldEnv;
        services.StudioSun = sun;
        services.StudioRimLight = rim;
    }

    private void InstantiateAllEngines()
    {
        var assembly = typeof(SandboxBootstrapper).Assembly;

        foreach (var (fullTypeName, nodeName) in EngineManifest)
        {
            if (GetNodeOrNull(nodeName) != null)
            {
                _wiredEngines.Add(fullTypeName);
                continue;
            }

            Type? type = ResolveEngineType(assembly, fullTypeName);
            if (type == null)
            {
                _missingEngines.Add(fullTypeName);
                GD.PushWarning($"[SandboxBootstrapper] Engine class not found: {fullTypeName}");
                continue;
            }

            try
            {
                if (Activator.CreateInstance(type) is Node instance)
                {
                    instance.Name = nodeName;
                    AddChild(instance);
                    _wiredEngines.Add(fullTypeName);
                }
                else
                {
                    _missingEngines.Add(fullTypeName);
                    GD.PushWarning($"[SandboxBootstrapper] Type {fullTypeName} is not a Godot.Node");
                }
            }
            catch (Exception ex)
            {
                _missingEngines.Add(fullTypeName);
                GD.PushError($"[SandboxBootstrapper] Failed to instantiate {fullTypeName}: {ex.Message}");
            }
        }

        GD.Print($"[SandboxBootstrapper] Wired {_wiredEngines.Count}/{EngineManifest.Length} engines.");
    }

    private static Type? ResolveEngineType(Assembly primaryAssembly, string fullTypeName)
    {
        Type? t = primaryAssembly.GetType(fullTypeName, throwOnError: false);
        if (t != null) return t;

        t = Type.GetType(fullTypeName, throwOnError: false);
        if (t != null) return t;

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            t = asm.GetType(fullTypeName, throwOnError: false);
            if (t != null) return t;
        }

        return null;
    }

    private void StampArchitecturalShowcase(SandboxServices services)
    {
        var structural = services.Structural;
        if (structural == null)
        {
            GD.PushWarning("[SandboxBootstrapper] StructuralEngine unavailable; skipping showcase stamp.");
            return;
        }

        structural.ClearAll(clearRubble: true);
        services.Props?.ClearProps();
        services.ElementalFire?.ExtinguishAll();
        services.FluidWater?.ClearAllWater();
        services.TimeRewind?.ClearHistory();

        string starterDir = services.StarterBlueprintsDir;
        int totalPieces = 0;
        int totalProps = 0;

        foreach (var placement in DefaultShowcaseLayout)
        {
            string path = Path.Combine(starterDir, $"{placement.BlueprintName}.json");
            BlueprintDocument? doc = BlueprintIO.LoadFile(path);
            if (doc == null)
            {
                GD.PushWarning($"[SandboxBootstrapper] Starter blueprint missing or unreadable: {path}");
                continue;
            }

            structural.StampBlueprint(doc, placement.OriginOffset, placement.RotY, clearFirst: false);
            totalPieces += doc.Pieces.Count;

            if (services.Props != null && doc.Props.Count > 0)
            {
                float grid = doc.GridSizeMeters > 0.01f ? doc.GridSizeMeters : 2.0f;
                float ox = placement.OriginOffset.X * grid;
                float oy = placement.OriginOffset.Y * grid;
                float oz = placement.OriginOffset.Z * grid;

                foreach (var prop in doc.Props)
                {
                    Vector3 localPos = RotatePropLocal(prop.Pos, placement.RotY);
                    var worldPos = new Vector3(ox + localPos.X, oy + localPos.Y, oz + localPos.Z);
                    float worldRot = prop.RotDeg - placement.RotY * 90.0f;
                    services.Props.SpawnProp(prop.Prop, worldPos, worldRot);
                    totalProps++;
                }
            }
        }

        _initialPieces = structural.StaticPieceCount > 0 ? structural.StaticPieceCount : totalPieces;
        _initialProps = totalProps;

        var towerDoc = BlueprintIO.LoadFile(Path.Combine(starterDir, "office_tower.json"));
        if (towerDoc != null)
            services.Builder?.SetPreviewBlueprint(towerDoc);

        GD.Print($"[SandboxBootstrapper] Stamped Houdini Architectural Showcase: {_initialPieces} pieces, {_initialProps} props.");
    }

    private static Vector3 RotatePropLocal(float[] pos, int rotYSteps)
    {
        float x = pos.Length > 0 ? pos[0] : 0f;
        float y = pos.Length > 1 ? pos[1] : 0f;
        float z = pos.Length > 2 ? pos[2] : 0f;
        int r = ((rotYSteps % 4) + 4) % 4;
        return r switch
        {
            1 => new Vector3(-z, y, x),
            2 => new Vector3(-x, y, -z),
            3 => new Vector3(z, y, -x),
            _ => new Vector3(x, y, z)
        };
    }

    // -------------------------------------------------------------------------
    // CLI Argument Parsing
    // -------------------------------------------------------------------------

    private static string? ParseCliDirArg(string flagName)
    {
        string? fromUser = ExtractCliArg(OS.GetCmdlineUserArgs(), flagName);
        if (!string.IsNullOrWhiteSpace(fromUser)) return fromUser;
        return ExtractCliArg(OS.GetCmdlineArgs(), flagName);
    }

    private static string? ExtractCliArg(string[] args, string flagName)
    {
        string prefix = flagName + "=";
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return a[prefix.Length..].Trim().Trim('"');
            }
            if (string.Equals(a, flagName, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1].Trim().Trim('"');
            }
        }
        return null;
    }

    // -------------------------------------------------------------------------
    // Live Cinema Video Capture Mode (--record-video=<dir>, 240 frames @ 24fps)
    // -------------------------------------------------------------------------

    private void StepCinemaVideoCapture()
    {
        var services = SandboxServices.Instance;
        if (services == null || string.IsNullOrWhiteSpace(_recordVideoDir))
        {
            _recordingVideo = false;
            return;
        }

        int f = _videoFrame;

        if (_videoLongMode)
        {
            StepLongPreviewTimeline(services, f);
        }
        // Act 1 (0..36, 1.5s): Smooth orbital reveal across the flush Craftsman Cabin, clean Steel Truss Bridge, Office Tower & Brick Factory
        else if (f <= 36)
        {
            float t = f / 36.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(-8.5f, 4.5f, smooth),
                Mathf.Lerp(3.2f, 2.2f, smooth),
                Mathf.Lerp(5.5f, -1.5f, smooth));
            float size = Mathf.Lerp(34.0f, 44.0f, Mathf.Sin(smooth * Mathf.Pi));
            services.Camera?.FocusOn(target, size);
        }
        // Act 2 (37..102, 2.75s): Dramatic Warehouse BOOM + burning flush Craftsman Cabin flames & smoke at true 1x speed
        else if (f <= 102)
        {
            if (f == 37)
            {
                PreIgniteTimberHouseAndBridge(services);
            }
            else if (f == 45)
            {
                services.ElementalFire?.IgniteAt(new Vector3(-11.0f, 1.8f, 13.0f), 4.6f, 2.3f);
            }
            else if (f == 48)
            {
                TriggerWarehouseHollywoodBoom(services);
            }

            float t = (f - 37) / 65.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(4.5f, 2.0f, smooth),
                Mathf.Lerp(2.2f, 2.6f, smooth),
                Mathf.Lerp(-1.5f, 4.5f, smooth));
            float size = Mathf.Lerp(42.0f, 38.0f, smooth);
            services.Camera?.FocusOn(target, size);
        }
        // Act 3 (103..164, 2.58s): Recursive Shatter-To-Pure-Dust + Glossy SSFR Water Flood across the Clean Steel Truss Bridge
        else if (f <= 164)
        {
            if (f == 103)
            {
                services.Structural?.PlacePiece(new GridPos(0, 0, 0), 0, "wall", "brick", runStressCheck: false);
                services.Structural?.PlacePiece(new GridPos(1, 0, 0), 0, "wall", "wood", runStressCheck: false);
                services.Structural?.PlacePiece(new GridPos(2, 0, 0), 0, "wall", "concrete", runStressCheck: false);
            }
            else if (f == 106)
            {
                services.Structural?.ApplyBlast(new BlastEvent(new NumVec3(2.0f, 1.0f, 0.0f), 4.2f, 220f, 460f, 0f));
            }
            else if (f == 124)
            {
                services.Structural?.ApplyDamageToDebrisAt(new Vector3(2.0f, 0.6f, 0.5f), 5.5f, 110f, 75f, allowInstantPulverize: false);
                int bridgeBurst = IsHeadlessDummy() ? 240 : (IsSoftwareVulkan() ? 950 : 2800);
                services.FluidWater?.EmitFloodBurst(new Vector3(8.0f, 5.8f, -16.0f), bridgeBurst, 2.1f);
            }
            else if (f == 142)
            {
                services.Structural?.ApplyDamageToDebrisAt(new Vector3(2.0f, 0.6f, 0.5f), 6.5f, 440f, 110f, allowInstantPulverize: true);
                services.ElementalFire?.InjectPulverizeDust(new Vector3(0.4f, 0.5f, 0.5f), 2.2f, "brick", 1.45f);
                services.ElementalFire?.InjectPulverizeDust(new Vector3(2.0f, 0.5f, 0.5f), 2.0f, "wood", 1.35f);
                services.ElementalFire?.InjectPulverizeDust(new Vector3(3.8f, 0.5f, 0.5f), 2.2f, "concrete", 1.45f);

                int bridgeBurst2 = IsHeadlessDummy() ? 180 : (IsSoftwareVulkan() ? 700 : 2000);
                services.FluidWater?.EmitFloodBurst(new Vector3(11.0f, 5.4f, -16.0f), bridgeBurst2, 1.9f);
            }

            float t = (f - 103) / 61.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(2.0f, 3.2f, smooth),
                Mathf.Lerp(2.0f, 1.4f, smooth),
                Mathf.Lerp(2.0f, -4.5f, smooth));
            float size = Mathf.Lerp(26.0f, 34.0f, smooth);
            services.Camera?.FocusOn(target, size);
        }
        // Act 4 (165..239, 3.12s @ 1.8x rewind = 5.62s rewound): Continuous Time Rewind rebuilding dust -> crumbs -> shards -> intact buildings!
        else
        {
            if (f == 165)
            {
                services.TimeRewind?.SetRewindHeld(true);
            }

            float t = (f - 165) / 74.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(3.2f, 0.0f, smooth),
                Mathf.Lerp(1.4f, 2.0f, smooth),
                Mathf.Lerp(-4.5f, 0.0f, smooth));
            float size = Mathf.Lerp(34.0f, 46.0f, smooth);
            services.Camera?.FocusOn(target, size);
        }

        // Capture frame_0000.jpg .. frame_{N-1}.jpg at JPG quality 0.92
        Image? img = CaptureRawViewportImage();
        if (img != null)
        {
            string framePath = Path.Combine(_recordVideoDir, $"frame_{f:D4}.jpg");
            if (img.SaveJpg(framePath, 0.92f) == Error.Ok)
                _videoSavedFrames++;
        }

        int currentPulv = services.Structural?.ActivePulverizedCount ?? 0;
        if (currentPulv > _peakPulverizedCount)
            _peakPulverizedCount = currentPulv;

        _videoFrame++;
        if (_videoFrame >= _videoTargetFrames)
        {
            if (services.TimeRewind != null)
            {
                services.TimeRewind.SetRewindHeld(false);
                if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                    rw.RewindSpeedMultiplier = 1.8f;
            }
            _recordingVideo = false;
            GD.Print($"[VIDEO_CAPTURE_DONE] frames={_videoFrame}, saved={_videoSavedFrames}, fps={VideoFps}, long={_videoLongMode}, peak_pulverized={_peakPulverizedCount}, static={services.Structural?.StaticPieceCount ?? 0}, water={services.FluidWater?.ActiveParticleCount ?? 0}");
            GetTree().Quit(0);
        }
    }

    /// <summary>
    /// 6-Act 25.0s (600 frames @ 24fps, true 1.0x real-time) feature showcase:
    ///   Act 1 (0..78,   0.00-3.25s): Hero architectural overview glide across all 4 buildings
    ///   Act 2 (79..168, 3.29-7.00s): Craftsman Cabin fire, slow rising/spreading/fading smoke & gravity collapse
    ///   Act 3 (169..264,7.04-11.00s): Brick Warehouse Hollywood chain-reaction explosion & clearing smoke
    ///   Act 4 (265..336,11.04-14.00s): 4-Story Office Tower corner pillar demolition & structural collapse wave
    ///   Act 5 (337..415,14.04-17.29s): 3-stage Recursive Shatter-to-Pure-Dust + Bridge SSFR Water Flood & Steam
    ///   Act 6 (416..599,17.33-25.00s): Continuous 2.0x Time Rewind restoring all 307 pieces cleanly back to pristine!
    /// All destruction spans [3.33s..17.29s] = 13.96s (safely inside the 15.0s rewind buffer!).
    /// </summary>
    private void StepLongPreviewTimeline(SandboxServices services, int f)
    {
        // Act 1 (0..78, 3.25s): Stately establishing sweep across Craftsman Cabin, Office Tower, Steel Truss Bridge & Brick Warehouse
        if (f <= 78)
        {
            float t = f / 78.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(-7.5f, -5.5f, smooth),
                Mathf.Lerp(3.0f, 3.2f, smooth),
                Mathf.Lerp(-2.5f, 8.5f, smooth));
            float size = Mathf.Lerp(46.0f, 31.0f, smooth);
            services.Camera?.FocusOn(target, size);
        }
        // Act 2 (79..168, 3.75s): Craftsman Cabin blaze, smooth rising/meandering/spreading/fading smoke & gravity collapse
        else if (f <= 168)
        {
            if (f == 80)
            {
                services.ElementalFire?.IgniteAt(new Vector3(-10.8f, 1.5f, 13.6f), 4.8f, 2.3f);
                services.ElementalFire?.IgniteAt(new Vector3(-11.2f, 3.0f, 12.2f), 4.0f, 2.1f);
            }
            else if (f == 116)
            {
                // Mid-burn collapse so timber & roof/metal crash down under true gravity while smoke rises & spreads
                services.TriggerBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-10.5f, 1.6f, 12.8f),
                    Radius: 4.4f,
                    Impulse: 280f,
                    StructuralDamage: 245f,
                    FireSplashRadius: 3.4f
                ));
            }

            float t = (f - 79) / 89.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(-5.5f, 7.5f, smooth),
                Mathf.Lerp(3.2f, 3.4f, smooth),
                Mathf.Lerp(8.5f, 7.5f, smooth));
            float size = Mathf.Lerp(31.0f, 36.0f, smooth);
            services.Camera?.FocusOn(target, size);
        }
        // Act 3 (169..264, 4.00s): Brick Warehouse Hollywood chain-reaction BOOM + watching smoke rise, spread & thin out
        else if (f <= 264)
        {
            if (f == 172)
            {
                TriggerWarehouseHollywoodBoom(services);
            }

            float t = (f - 169) / 95.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(7.5f, 3.5f, smooth),
                Mathf.Lerp(3.4f, 4.0f, smooth),
                Mathf.Lerp(7.5f, 3.0f, smooth));
            float size = Mathf.Lerp(36.0f, 41.0f, smooth);
            services.Camera?.FocusOn(target, size);
        }
        // Act 4 (265..336, 3.00s): 4-Story Glass & Concrete Office Tower corner pillar demolition & collapse cascade
        else if (f <= 336)
        {
            if (f == 268)
            {
                // Cut the front-right corner support columns of the Office Tower (GridPos -11,0,-5 -> world X=-22..-12, Z=-10..0)
                services.Structural?.ApplyBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-13.6f, 1.4f, -1.6f),
                    Radius: 4.8f,
                    Impulse: 390f,
                    StructuralDamage: 380f,
                    FireSplashRadius: 0f
                ));
                services.ElementalFire?.SpawnDustPlume(new Vector3(-13.6f, 1.6f, -1.6f), 3.4f, 1.15f, new Color(0.78f, 0.76f, 0.72f));
            }
            else if (f == 280)
            {
                services.Structural?.ApplyBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-13.6f, 1.4f, -7.8f),
                    Radius: 4.4f,
                    Impulse: 350f,
                    StructuralDamage: 350f,
                    FireSplashRadius: 0f
                ));
                services.ElementalFire?.SpawnDustPlume(new Vector3(-13.6f, 1.6f, -7.8f), 3.2f, 1.05f, new Color(0.78f, 0.76f, 0.72f));
            }

            float t = (f - 265) / 71.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(3.5f, -9.5f, smooth),
                Mathf.Lerp(4.0f, 4.4f, smooth),
                Mathf.Lerp(3.0f, -4.5f, smooth));
            float size = Mathf.Lerp(41.0f, 34.0f, smooth);
            services.Camera?.FocusOn(target, size);
        }
        // Act 5 (337..415, 3.29s): 3-Stage Recursive Shatter-to-Pure-Dust + Bridge Pier Cut + Glossy SSFR Water Flood & Steam
        else if (f <= 415)
        {
            if (f == 338)
            {
                services.Structural?.PlacePiece(new GridPos(0, 0, 0), 0, "wall", "brick", runStressCheck: false);
                services.Structural?.PlacePiece(new GridPos(1, 0, 0), 0, "wall", "wood", runStressCheck: false);
                services.Structural?.PlacePiece(new GridPos(2, 0, 0), 0, "wall", "concrete", runStressCheck: false);

                // Clean structural cut on the Steel Truss Bridge left pier + small ember bed for rising steam
                var bridgeOrigin = new NumVec3(0.4f, 1.8f, -16.0f);
                services.Structural?.ApplyBlast(new BlastEvent(bridgeOrigin, Radius: 4.0f, Impulse: 340f, StructuralDamage: 270f, FireSplashRadius: 0f));
                services.ElementalFire?.IgniteAt(new Vector3(7.5f, 3.8f, -15.5f), 2.8f, 1.4f);
            }
            else if (f == 344)
            {
                // Stage 1: texture-aligned fracture chunks
                services.Structural?.ApplyBlast(new BlastEvent(new NumVec3(2.0f, 1.0f, 0.0f), 4.2f, 220f, 460f, 0f));
            }
            else if (f == 368)
            {
                // Stage 2: crush chunks into crumbs + SSFR water flood #1 across the bridge
                services.Structural?.ApplyDamageToDebrisAt(new Vector3(2.0f, 0.6f, 0.5f), 5.5f, 110f, 75f, allowInstantPulverize: false);
                int bridgeBurst = IsHeadlessDummy() ? 240 : (IsSoftwareVulkan() ? 950 : 2800);
                services.FluidWater?.EmitFloodBurst(new Vector3(8.0f, 5.8f, -16.0f), bridgeBurst, 2.1f);
            }
            else if (f == 392)
            {
                // Stage 3: pulverize crumbs to 100% pure colored mineral/sawdust clouds + water flood #2
                services.Structural?.ApplyDamageToDebrisAt(new Vector3(2.0f, 0.6f, 0.5f), 6.5f, 440f, 110f, allowInstantPulverize: true);
                services.ElementalFire?.InjectPulverizeDust(new Vector3(0.4f, 0.5f, 0.5f), 2.2f, "brick", 1.45f);
                services.ElementalFire?.InjectPulverizeDust(new Vector3(2.0f, 0.5f, 0.5f), 2.0f, "wood", 1.35f);
                services.ElementalFire?.InjectPulverizeDust(new Vector3(3.8f, 0.5f, 0.5f), 2.2f, "concrete", 1.45f);

                int bridgeBurst2 = IsHeadlessDummy() ? 180 : (IsSoftwareVulkan() ? 700 : 2000);
                services.FluidWater?.EmitFloodBurst(new Vector3(11.0f, 5.4f, -16.0f), bridgeBurst2, 1.9f);
            }

            float t = (f - 337) / 78.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(-9.5f, 3.5f, smooth),
                Mathf.Lerp(4.4f, 1.8f, smooth),
                Mathf.Lerp(-4.5f, -5.5f, smooth));
            float size = Mathf.Lerp(34.0f, 31.0f, smooth);
            services.Camera?.FocusOn(target, size);
        }
        // Act 6 (416..599, 7.67s @ 2.0x rewind = 15.33s rewound): Full continuous Time Rewind restoring EVERY structure cleanly!
        else
        {
            if (f == 416 && services.TimeRewind != null)
            {
                if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                    rw.RewindSpeedMultiplier = 2.0f;
                services.TimeRewind.SetRewindHeld(true);
            }

            float t = (f - 416) / 183.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(3.5f, 0.0f, smooth),
                Mathf.Lerp(1.8f, 2.2f, smooth),
                Mathf.Lerp(-5.5f, 0.0f, smooth));
            float size = Mathf.Lerp(31.0f, 47.0f, smooth);
            services.Camera?.FocusOn(target, size);
        }
    }

    // -------------------------------------------------------------------------
    // Automated 11-Shot Cinema Verification Mode (--verify-shots=<output_dir>)
    // -------------------------------------------------------------------------

    private void StepAutomatedVerification(float deltaSec)
    {
        var services = SandboxServices.Instance;
        if (services == null || string.IsNullOrWhiteSpace(_verifyShotsDir))
        {
            _verifyPhase = VerifyPhase.Done;
            return;
        }

        _phaseFrames++;
        _phaseElapsedSec += Mathf.Clamp(deltaSec, 0.001f, 0.25f);

        bool constrained = IsConstrainedRuntime();
        bool softwareVulkan = IsSoftwareVulkan();
        int daylightFrames = constrained ? 4 : 16;
        int moodFrames = constrained ? 3 : 8;
        int preIgniteFrames = constrained ? 6 : 26;
        int minBoomFrames = softwareVulkan ? 2 : 10;
        int maxBoomFrames = softwareVulkan ? 4 : 18;
        int closeupFrames = constrained ? 6 : 20;
        int waterFrames = constrained ? 9 : 28;
        int edgeFrames = constrained ? 6 : 20;
        int minRewindFrames = softwareVulkan ? 8 : 20;
        int maxRewindFrames = softwareVulkan ? 28 : 220;

        switch (_verifyPhase)
        {
            case VerifyPhase.Shot01DaylightShowcase:
                if (_phaseFrames == daylightFrames)
                {
                    CaptureShot("01_daylight_showcase.png", services);

                    // Transition to Golden Hour Cinematic lighting preset
                    services.ApplyLightingPreset(LightingPresetKind.GoldenHourCinematic);
                    _verifyPhase = VerifyPhase.Shot02GoldenHourShowcase;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;

            case VerifyPhase.Shot02GoldenHourShowcase:
                if (_phaseFrames == moodFrames)
                {
                    CaptureShot("02_golden_hour_showcase.png", services);

                    // Transition to Dark Holodeck preset (vivid glowing cyan hologram frontier & infinite grid!)
                    services.ApplyLightingPreset(LightingPresetKind.DarkHolodeck);
                    _verifyPhase = VerifyPhase.Shot03DarkHolodeckShowcase;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;

            case VerifyPhase.Shot03DarkHolodeckShowcase:
                if (_phaseFrames == moodFrames)
                {
                    CaptureShot("03_dark_holodeck_showcase.png", services);

                    // Return to crisp Daylight Photo Studio & record pre-blast rewind watermark
                    services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
                    _preBlastBufferedSec = services.TimeRewind?.BufferedSeconds ?? 0f;

                    // Pre-ignite flush Craftsman Cabin + cut left bridge pier first so matte-black charring +
                    // fiery orange-amber flames & dark rising smoke are active when the Warehouse BOOM hits!
                    PreIgniteTimberHouseAndBridge(services);

                    _verifyPhase = VerifyPhase.Shot04PreIgniteCottage;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;

            case VerifyPhase.Shot04PreIgniteCottage:
                if (_phaseFrames == Math.Max(2, preIgniteFrames / 2))
                {
                    services.ElementalFire?.IgniteAt(new Vector3(-11.0f, 1.6f, 12.6f), 4.6f, 2.2f);
                }
                if (_phaseFrames >= preIgniteFrames || _phaseElapsedSec >= 0.85f)
                {
                    // Now fire the Hollywood BOOM right at the Brick Factory explosive yard so Shot 04 captures
                    // the exact ~0.20s MID-BOOM moment (blinding HDR plasma core, refractive air shockwave dome,
                    // 70+ glowing ballistic spark streaks, radial dust collar, and dynamic orange blast light!)
                    TriggerWarehouseHollywoodBoom(services);

                    _verifyPhase = VerifyPhase.Shot04BlastVolumetricFireball;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;

            case VerifyPhase.Shot04BlastVolumetricFireball:
                if ((_phaseFrames >= minBoomFrames && _phaseElapsedSec >= 0.17f) || _phaseFrames >= maxBoomFrames)
                {
                    CaptureShot("04_blast_volumetric_fireball.png", services);

                    // Stage an UNOBSCURED 11.5m telephoto hero close-up on the open sunlit concrete plaza in front of
                    // the Office Tower (4m clear so the glass curtain-wall skyscraper stays standing!).
                    StageHeroFractureRebarCloseup(services);
                    services.Camera?.FocusOn(new Vector3(-9.4f, 1.6f, -1.8f), 11.5f);

                    _verifyPhase = VerifyPhase.Shot05CloseupFractureRebarFire;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;

            case VerifyPhase.Shot05CloseupFractureRebarFire:
                if (_phaseFrames == Math.Max(2, closeupFrames / 2))
                {
                    services.ElementalFire?.IgniteAt(new Vector3(-9.8f, 1.2f, -4.0f), 2.8f, 2.4f);
                }
                if (_phaseFrames == closeupFrames)
                {
                    CaptureShot("05_closeup_fracture_rebar_fire.png", services);

                    // Frame cleanly on Steel Warren-Truss Asphalt Bridge + Blazing Craftsman Cabin
                    services.Camera?.FocusOn(new Vector3(-1.5f, 2.0f, -3.0f), 40.0f);
                    bool cpuHeadless = IsHeadlessDummy();
                    int cottageFlood = cpuHeadless ? 320 : (softwareVulkan ? 1050 : 3400);
                    int bridgeMainFlood = cpuHeadless ? 380 : (softwareVulkan ? 1400 : 4200);
                    int bridgeSideFlood = cpuHeadless ? 220 : (softwareVulkan ? 850 : 2400);

                    services.FluidWater?.EmitFloodBurst(new Vector3(-11.0f, 6.2f, 12.2f), cottageFlood, 2.4f);
                    services.FluidWater?.EmitFloodBurst(new Vector3(8.0f, 5.8f, -16.0f), bridgeMainFlood, 2.2f);
                    services.FluidWater?.EmitFloodBurst(new Vector3(11.2f, 5.4f, -16.0f), bridgeSideFlood, 2.0f);

                    _verifyPhase = VerifyPhase.Shot06SsfrWaterFloodSteam;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;

            case VerifyPhase.Shot06SsfrWaterFloodSteam:
                if (_phaseFrames <= Math.Max(4, waterFrames / 2))
                {
                    int hoseBatch = IsHeadlessDummy() ? 35 : (softwareVulkan ? 95 : 250);
                    Vector3 hoseOrigin = new Vector3(-3.0f, 4.8f, 17.5f);
                    Vector3 hoseDir = (new Vector3(-11.0f, 1.8f, 12.2f) - hoseOrigin).Normalized();
                    services.FluidWater?.EmitHoseStream(hoseOrigin, hoseDir * 24.0f, hoseBatch);
                }
                if (_phaseFrames == Math.Max(3, waterFrames / 3))
                {
                    int surge = IsHeadlessDummy() ? 180 : (softwareVulkan ? 700 : 1800);
                    services.FluidWater?.EmitFloodBurst(new Vector3(6.5f, 4.8f, -15.4f), surge, 1.9f);
                }
                if (_phaseFrames == waterFrames)
                {
                    CaptureShot("06_ssfr_water_flood_steam.png", services);

                    // Frame cleanly on the 100% SMOKE-FREE NE concrete-to-hologram frontier (X=30.6, Z=-15.0)
                    services.Camera?.FocusOn(new Vector3(30.6f, 1.6f, -15.0f), 19.5f);
                    SpawnHologramEdgeShowcase(services, constrained);

                    _verifyPhase = VerifyPhase.Shot07HologramEdgeDigitize;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;

            case VerifyPhase.Shot07HologramEdgeDigitize:
                if (_phaseFrames == 2 || _phaseFrames == Math.Max(3, edgeFrames - 2))
                {
                    services.TestbedPlate?.SpawnDigitizeEffect(new Vector3(32.1f, 1.0f, -16.0f), 1.25f);
                    services.TestbedPlate?.SpawnDigitizeEffect(new Vector3(32.8f, 0.7f, -14.6f), 1.40f);
                    services.TestbedPlate?.SpawnDigitizeEffect(new Vector3(32.0f, 1.2f, -13.4f), 1.15f);
                }
                if (_phaseFrames == edgeFrames)
                {
                    CaptureShot("07_hologram_edge_digitize.png", services);

                    // Return camera to showcase overview, begin continuous Time Rewind + open F1 Customizer Drawer!
                    services.Camera?.FocusOn(new Vector3(0f, 2.0f, 0f), 46.0f);
                    _preRewindStaticPieces = services.Structural?.StaticPieceCount ?? 0;
                    _rewindElapsedSec = 0f;

                    services.TimeRewind?.SetRewindHeld(true);
                    if (!services.CustomizerOpen)
                        services.ToggleCustomizer();

                    _verifyPhase = VerifyPhase.Shot08RewindAndCustomizer;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;

            case VerifyPhase.Shot08RewindAndCustomizer:
            {
                _rewindElapsedSec += Mathf.Clamp(deltaSec, 0.001f, 0.25f);
                int currentStatic = services.Structural?.StaticPieceCount ?? 0;
                int currentWater = services.FluidWater?.ActiveParticleCount ?? 0;
                float bufferedSec = services.TimeRewind?.BufferedSeconds ?? 0f;

                bool evapComplete = _rewindElapsedSec >= 0.65f && currentWater == 0;
                bool reconstructedEnough = (currentStatic - _preRewindStaticPieces) >= 80
                    || currentStatic >= _initialPieces - 25
                    || bufferedSec <= _preBlastBufferedSec + 0.15f;

                bool readyToCapture = (_phaseFrames >= minRewindFrames && evapComplete && reconstructedEnough)
                    || _rewindElapsedSec >= 4.2f
                    || _phaseFrames >= maxRewindFrames;

                if (readyToCapture)
                {
                    _rewindRestoredDelta = currentStatic - _preRewindStaticPieces;
                    CaptureShot("08_rewind_and_customizer.png", services);

                    // Release rewind cleanly, close drawer, restore F9 snapshot, and frame Shot 09 architectural seams close-up!
                    services.TimeRewind?.SetRewindHeld(false);
                    if (services.CustomizerOpen)
                        services.ToggleCustomizer();
                    services.QuickLoadSnapshot();
                    services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);

                    // Zoom tight onto the flush 4-corner Craftsman Cabin & Office Tower (proving zero wall/pillar gaps,
                    // solid gable ends, flush ridge roof, fluted concrete pilasters, canopies & parapet coping!)
                    services.Camera?.FocusOn(new Vector3(-12.5f, 4.2f, 2.4f), 23.0f);

                    _verifyPhase = VerifyPhase.Shot09CloseupArchitectureSeams;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;
            }

            case VerifyPhase.Shot09CloseupArchitectureSeams:
                if (_phaseFrames == moodFrames)
                {
                    CaptureShot("09_closeup_architecture_seams.png", services);

                    // Stage the 5-Material Texture-Driven Fracture Showcase on open central sunlit concrete
                    // (shifted +2m clear of the Timber Cottage corner per #124/#125!)
                    StageFiveMaterialTextureFractureShowcase(services);
                    services.Camera?.FocusOn(new Vector3(3.0f, 1.1f, 0.2f), 16.5f);

                    _verifyPhase = VerifyPhase.Shot10TextureFractureCloseup;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;

            case VerifyPhase.Shot10TextureFractureCloseup:
            {
                int shatterSettleFrames = softwareVulkan ? 3 : 10;
                if (_phaseFrames >= shatterSettleFrames)
                {
                    CaptureShot("10_texture_fracture_closeup.png", services);

                    // Restore clean showcase before staging Shot 11 4-Stage Recursive Shatter-To-Pure-Dust Showcase!
                    services.QuickLoadSnapshot();
                    StageRecursivePulverizePhase1(services);
                    services.Camera?.FocusOn(new Vector3(1.2f, 1.0f, 0.2f), 17.5f);

                    _verifyPhase = VerifyPhase.Shot11RecursivePulverizeSetup;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;
            }

            case VerifyPhase.Shot11RecursivePulverizeSetup:
                // After 2 frames of Stage 1 shards separating, hit Panel 3 -> Stage 2/3 crumbs AND Panel 4 -> Stage 2/3
                if (_phaseFrames >= 2)
                {
                    // Panel 3 (world +(2..4, 0, -2)): break Primary Stage 1 chunks down into small Stage 2/3 half-bricks & concrete crumbs!
                    services.Structural?.ApplyDamageToDebrisAt(new Vector3(3.0f, 0.6f, -1.6f), 3.6f, 95f, 65f, allowInstantPulverize: false);
                    // Panel 4 (world +(6..8, 0, -6)): first crush on the way to pure dust
                    services.Structural?.ApplyDamageToDebrisAt(new Vector3(7.0f, 0.6f, -5.6f), 3.8f, 120f, 70f, allowInstantPulverize: false);

                    _verifyPhase = VerifyPhase.Shot11RecursivePulverizeStep2;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;

            case VerifyPhase.Shot11RecursivePulverizeStep2:
                // 2 frames later: finish crushing Panel 3 into fine micro-crumbs AND completely pulverize Panel 4 -> NOTHING + PURE DUST!
                if (_phaseFrames >= 2)
                {
                    // Panel 3: nudge Stage 2 shards into tiny Stage 3 micro-crumbs
                    services.Structural?.ApplyDamageToDebrisAt(new Vector3(3.0f, 0.6f, -1.6f), 3.6f, 75f, 55f, allowInstantPulverize: false);

                    // Panel 4: COMPLETELY PULVERIZE all remaining brick & concrete chunks to NOTHING LEFT + rich billowing tinted dust!
                    services.Structural?.ApplyDamageToDebrisAt(new Vector3(6.2f, 0.6f, -5.6f), 4.2f, 480f, 105f, allowInstantPulverize: true);
                    services.Structural?.ApplyDamageToDebrisAt(new Vector3(8.0f, 0.6f, -5.6f), 4.2f, 480f, 105f, allowInstantPulverize: true);
                    services.ElementalFire?.InjectPulverizeDust(new Vector3(6.0f, 0.55f, -5.8f), 2.3f, "brick", 1.55f);
                    services.ElementalFire?.InjectPulverizeDust(new Vector3(8.0f, 0.55f, -5.8f), 2.3f, "concrete", 1.55f);

                    _verifyPhase = VerifyPhase.Shot11RecursivePulverizeToDust;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;

            case VerifyPhase.Shot11RecursivePulverizeToDust:
            {
                int dustSettleFrames = softwareVulkan ? 2 : 5;
                if (_phaseFrames >= dustSettleFrames)
                {
                    CaptureShot("11_recursive_pulverize_to_dust.png", services);

                    // Restore clean showcase snapshot before final 4-tier quality audit
                    services.QuickLoadSnapshot();
                    services.Camera?.FocusOn(new Vector3(0f, 2.0f, 0f), 46.0f);

                    _verifyPhase = VerifyPhase.AuditQualityTiers;
                    _phaseFrames = 0;
                    _phaseElapsedSec = 0f;
                }
                break;
            }

            case VerifyPhase.AuditQualityTiers:
                if (_phaseFrames == 1)
                {
                    bool prevGov = services.Governor.AutoGovernorEnabled;
                    services.Governor.AutoGovernorEnabled = false;
                    foreach (QualityTier tier in new[] { QualityTier.Low, QualityTier.Medium, QualityTier.High, QualityTier.Ultra })
                    {
                        services.ApplyQualityTier(tier);
                        RecordQualityTierCheck(tier, services);
                    }
                    services.Governor.AutoGovernorEnabled = prevGov;
                    services.ApplyQualityTier(QualityTier.High);

                    FinishAutomatedVerification(services);
                    _verifyPhase = VerifyPhase.Done;
                }
                break;
        }
    }

    private static void StageFiveMaterialTextureFractureShowcase(SandboxServices services)
    {
        var structural = services.Structural;
        if (structural == null) return;

        // 5 side-by-side 2-piece material stations along the central sunlit concrete plaza diagonal (x + z = 1,
        // perpendicular to the +45° camera sightline and >= 4m clear of all 4 showcase buildings!):
        //   - Left piece: intact wall damaged to ~62% HP loss -> displays texture-guided pre-break seam cracks (u_damage_ratio)!
        //   - Right piece: freshly fractured with focused kinetic impact -> spills material-specific texture-driven fracture geometry!
        var stations = new (GridPos CrackedPos, GridPos ShatterPos, string PieceId, string MatId, float PreDamage, float BreakDamage)[]
        {
            // 1. Brick: mortar-joint seam cracks + stair-stepped zigzag mortar chunks & loose bricks
            (new GridPos(-3, 0, 4), new GridPos(-2, 0, 4), "wall", "brick", 75f, 320f),
            // 2. Wood: horizontal clapboard lap cracks + 5:1 elongated horizontal fibrous wood splinters
            (new GridPos(-1, 0, 2), new GridPos(0, 0, 2), "wall", "wood", 47f, 220f),
            // 3. Concrete: formwork-joint cracks + angular triangular spalling wedges & protruding bent ribbed rebar
            (new GridPos(1, 0, 0), new GridPos(2, 0, 0), "wall", "concrete", 122f, 480f),
            // 4. Steel: bolted-seam plate cracks + sheared & bent metallic structural plates
            (new GridPos(3, 0, -2), new GridPos(4, 0, -2), "wall", "steel", 180f, 680f),
            // 5. Glass: radial spiderweb cracks + sparkling radial triangular glass daggers
            (new GridPos(5, 0, -4), new GridPos(6, 0, -4), "wall", "glass", 10f, 90f)
        };

        foreach (var st in stations)
        {
            int crackedId = structural.PlacePiece(st.CrackedPos, 0, st.PieceId, st.MatId, runStressCheck: false);
            int shatterId = structural.PlacePiece(st.ShatterPos, 0, st.PieceId, st.MatId, runStressCheck: false);

            if (crackedId >= 0)
            {
                Vector3 cWorld = new Vector3(st.CrackedPos.X * 2f, 1.0f, st.CrackedPos.Z * 2f);
                structural.ApplyDamage(crackedId, st.PreDamage, cWorld, Vector3.Zero);
            }

            if (shatterId >= 0)
            {
                Vector3 sWorld = new Vector3(st.ShatterPos.X * 2f, 1.05f, st.ShatterPos.Z * 2f);
                structural.ApplyDamage(shatterId, st.BreakDamage, sWorld + new Vector3(0f, 0f, -0.25f), new Vector3(1.8f, 1.4f, 4.2f));
            }
        }
    }

    private static void StageRecursivePulverizePhase1(SandboxServices services)
    {
        var structural = services.Structural;
        if (structural == null) return;

        // 4 side-by-side progressive pulverization panels along central diagonal (matches ref_recursive_pulverize_dust.jpg!):
        //   Panel 1 (-3, 0, 3) & (-2, 0, 3): Stage 0 — Intact + light pre-cracks (brick + concrete)
        //   Panel 2 (-1, 0, 1) & ( 0, 0, 1): Stage 1 — Primary texture-fractured chunks (brick + wood)
        //   Panel 3 ( 1, 0,-1) & ( 2, 0,-1): Stage 2/3 — Small secondary sub-shards & crumbs (brick + concrete)
        //   Panel 4 ( 3, 0,-3) & ( 4, 0,-3): Stage 4 — PULVERIZED TO NOTHING + billowing terracotta & concrete dust!
        int p1Brick = structural.PlacePiece(new GridPos(-3, 0, 3), 0, "wall", "brick", runStressCheck: false);
        int p1Conc = structural.PlacePiece(new GridPos(-2, 0, 3), 0, "wall", "concrete", runStressCheck: false);
        if (p1Brick >= 0) structural.ApplyDamage(p1Brick, 42f, new Vector3(-6f, 1.0f, 6f), Vector3.Zero);
        if (p1Conc >= 0) structural.ApplyDamage(p1Conc, 68f, new Vector3(-4f, 1.0f, 6f), Vector3.Zero);

        var breakPairs = new (GridPos Pos, string Mat, float Dmg)[]
        {
            // Panel 2: Stage 1 primary chunks
            (new GridPos(-1, 0, 1), "brick", 320f),
            (new GridPos( 0, 0, 1), "wood",  220f),
            // Panel 3: will be recursively crushed to Stage 2/3 crumbs
            (new GridPos( 1, 0, -1), "brick",    320f),
            (new GridPos( 2, 0, -1), "concrete", 480f),
            // Panel 4: will be pulverized completely to NOTHING + billowing tinted dust!
            (new GridPos( 3, 0, -3), "brick",    320f),
            (new GridPos( 4, 0, -3), "concrete", 480f),
        };

        foreach (var bp in breakPairs)
        {
            int id = structural.PlacePiece(bp.Pos, 0, "wall", bp.Mat, runStressCheck: false);
            if (id >= 0)
            {
                Vector3 w = new Vector3(bp.Pos.X * 2f, 1.0f, bp.Pos.Z * 2f);
                structural.ApplyDamage(id, bp.Dmg, w + new Vector3(0f, 0f, -0.2f), new Vector3(0.9f, 1.2f, 2.2f));
            }
        }
    }

    private static void StageHeroFractureRebarCloseup(SandboxServices services)
    {
        // Dedicated close-up structural vignette on the sunlit central-left concrete deck (X=-10..-8, Z=-4..0),
        // 4m clear of the Modern Glass Curtain-Wall Skyscraper so the skyscraper stays standing tall!
        if (services.Structural != null)
        {
            services.Structural.PlacePiece(new GridPos(-5, 0, -2), 0, "pillar", "concrete", runStressCheck: false);
            services.Structural.PlacePiece(new GridPos(-5, 1, -2), 0, "pillar", "concrete", runStressCheck: false);
            services.Structural.PlacePiece(new GridPos(-5, 0, -3), 1, "wall", "wood", runStressCheck: false);
            services.Structural.PlacePiece(new GridPos(-4, 0, -2), 0, "wall", "wood", runStressCheck: false);
            services.Structural.PlacePiece(new GridPos(-4, 1, -2), 0, "wall", "wood", runStressCheck: false);

            services.Structural.PlacePiece(new GridPos(-5, 0, -1), 0, "wall", "concrete", runStressCheck: false);
            services.Structural.PlacePiece(new GridPos(-4, 0, -1), 0, "curtain_wall", "concrete", runStressCheck: false);
            services.Structural.PlacePiece(new GridPos(-4, 0, 0), 1, "wall", "brick", runStressCheck: false);
            services.Structural.PlacePiece(new GridPos(-5, 1, -1), 0, "floor_slab", "concrete", runStressCheck: false);
            services.Structural.PlacePiece(new GridPos(-4, 1, -1), 0, "floor_slab", "concrete", runStressCheck: true);
        }

        var origin = new NumVec3(-8.4f, 1.2f, -1.2f);
        services.Structural?.ApplyBlast(new BlastEvent(origin, Radius: 3.3f, Impulse: 230f, StructuralDamage: 340f, FireSplashRadius: 0f));
        services.ElementalFire?.SpawnGroundScorch(new Vector3(-8.6f, 0.02f, -1.2f), 2.8f);
        services.ElementalFire?.SpawnDustPlume(new Vector3(-8.4f, 0.9f, -1.2f), 1.9f, 0.45f, new Color(0.76f, 0.73f, 0.68f));

        services.ElementalFire?.IgniteAt(new Vector3(-9.6f, 1.2f, -4.0f), 3.2f, 2.6f);
        services.ElementalFire?.IgniteAt(new Vector3(-8.2f, 2.2f, -4.0f), 2.4f, 2.4f);
    }

    private static void SpawnHologramEdgeShowcase(SandboxServices services, bool constrained)
    {
        if (services.Structural != null)
        {
            services.Structural.PlacePiece(new GridPos(14, 0, -8), 0, "wall", "concrete", runStressCheck: false);
            services.Structural.PlacePiece(new GridPos(14, 0, -7), 0, "pillar", "brick", runStressCheck: false);
            services.Structural.PlacePiece(new GridPos(15, 0, -8), 0, "wall", "brick", runStressCheck: false);
            services.Structural.PlacePiece(new GridPos(15, 1, -8), 0, "floor_slab", "concrete", runStressCheck: false);
            services.Structural.PlacePiece(new GridPos(15, 0, -7), 0, "window_wall", "concrete", runStressCheck: true);
        }

        var blastOrigin = new NumVec3(27.8f, 1.0f, -15.2f);
        services.Structural?.ApplyBlast(new BlastEvent(blastOrigin, Radius: 6.0f, Impulse: 560f, StructuralDamage: 340f, FireSplashRadius: 0f));
        services.ElementalFire?.SpawnDustPlume(new Vector3(29.8f, 1.0f, -15.2f), 2.2f, 0.45f, new Color(0.74f, 0.72f, 0.68f));

        int edgeWater = IsHeadlessDummy() ? 220 : (constrained ? 650 : 2000);
        services.FluidWater?.EmitFloodBurst(new Vector3(30.4f, 4.4f, -14.2f), edgeWater, 1.85f);
        services.TestbedPlate?.SpawnDigitizeEffect(new Vector3(32.3f, 0.9f, -15.4f), 1.40f);
    }

    private static bool IsHeadlessDummy()
    {
        string display = DisplayServer.GetName() ?? string.Empty;
        string driver = RenderingServer.GetCurrentRenderingDriverName() ?? string.Empty;
        return display.Equals("headless", StringComparison.OrdinalIgnoreCase)
            || driver.Equals("dummy", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSoftwareVulkan()
    {
        string adapter = RenderingServer.GetVideoAdapterName() ?? string.Empty;
        return adapter.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
            || adapter.Contains("lavapipe", StringComparison.OrdinalIgnoreCase)
            || adapter.Contains("swiftshader", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsConstrainedRuntime()
    {
        return IsHeadlessDummy() || IsSoftwareVulkan();
    }

    private static bool CanCaptureFramebuffer()
    {
        return !IsHeadlessDummy();
    }

    private Image? CaptureRawViewportImage()
    {
        if (!CanCaptureFramebuffer()) return null;
        try
        {
            var img = GetViewport()?.GetTexture()?.GetImage();
            return (img != null && !img.IsEmpty()) ? img : null;
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[SandboxBootstrapper] Viewport image read failed: {ex.Message}");
            return null;
        }
    }

    private void RecordQualityTierCheck(QualityTier tier, SandboxServices services)
    {
        var eff = services.GetCurrentEffectiveQuality();
        var snap = services.GetTelemetry();
        _qualityTierChecks.Add(new QualityTierCheckRecord
        {
            Tier = tier.ToString(),
            MaxWaterParticles = eff.MaxWaterParticles,
            WaterSolverIterations = eff.WaterSolverIterations,
            MaxActiveShards = eff.MaxActiveShards,
            MaxStaticRubble = eff.MaxStaticRubble,
            MaxFireSmokeParticles = eff.MaxFireSmokeParticles,
            ShadowMapSize = eff.ShadowMapSize,
            ShadowCascades = eff.ShadowCascades,
            EnableSsao = eff.EnableSsao,
            EnableSsil = eff.EnableSsil,
            EnableTaa = eff.EnableTaa,
            EnableGlow = eff.EnableGlow,
            Fps = MathF.Round(snap.Fps, 2),
            FrameTimeMs = MathF.Round(snap.FrameTimeMs, 2),
            StaticPieces = snap.StaticPieces
        });
        GD.Print($"[SandboxBootstrapper] Verified QualityTier={tier}: waterCap={eff.MaxWaterParticles}, shardsCap={eff.MaxActiveShards}, fireCap={eff.MaxFireSmokeParticles}, shadows={eff.ShadowMapSize}x{eff.ShadowCascades}c, SSAO={eff.EnableSsao}, SSIL={eff.EnableSsil}, TAA={eff.EnableTaa}");
    }

    private static void PreIgniteTimberHouseAndBridge(SandboxServices services)
    {
        // 1. Pre-ignite the flush 4x3 Craftsman Cabin front & upper walls (world X in [-14..-8], Z in [10..14])
        services.ElementalFire?.IgniteAt(new Vector3(-10.8f, 1.5f, 13.6f), 4.8f, 2.2f);
        services.ElementalFire?.IgniteAt(new Vector3(-11.2f, 3.0f, 12.2f), 3.8f, 2.0f);

        // 2. Clean structural demolition cut on the clean Steel Truss Bridge left pier (X=0, Z=-16, FireSplashRadius=0)
        var bridgeOrigin = new NumVec3(0.4f, 1.8f, -16.0f);
        services.Structural?.ApplyBlast(new BlastEvent(bridgeOrigin, Radius: 4.2f, Impulse: 380f, StructuralDamage: 290f, FireSplashRadius: 0f));
        services.ElementalFire?.SpawnDustPlume(new Vector3(0.4f, 1.8f, -16.0f), 2.8f, 0.85f, new Color(0.75f, 0.72f, 0.67f));
        services.ElementalFire?.SpawnGroundScorch(new Vector3(0.4f, 0.02f, -16.0f), 2.8f);
    }

    private static void TriggerWarehouseHollywoodBoom(SandboxServices services)
    {
        // Fire the Hollywood BOOM directly into the Brick Factory loading bay explosive yard (triggers SpawnExplosionBoom!)
        services.TriggerBlast(new BlastEvent(
            WorldOrigin: new NumVec3(16.2f, 1.1f, 10.0f),
            Radius: 6.2f,
            Impulse: 560f,
            StructuralDamage: 290f,
            FireSplashRadius: 4.5f
        ));
        services.ElementalFire?.SpawnBurningFuelPuddle(new Vector3(16.5f, 0.05f, 7.6f), 3.4f, 14.0f);
    }

    private void CaptureShot(string fileName, SandboxServices services)
    {
        string fullPath = Path.Combine(_verifyShotsDir!, fileName);
        bool saved = false;

        Image? img = CaptureRawViewportImage();
        if (img != null)
        {
            Error err = img.SavePng(fullPath);
            saved = err == Error.Ok;
            if (!saved)
                GD.PushWarning($"[SandboxBootstrapper] Failed to save {fullPath}: {err}");
        }

        TelemetrySnapshot snap = services.GetTelemetry();
        var atm = services.Catalog.Atmosphere;
        int pulvCount = services.Structural?.ActivePulverizedCount ?? 0;
        if (pulvCount > _peakPulverizedCount)
            _peakPulverizedCount = pulvCount;

        _shotRecords.Add(new ShotRecord
        {
            File = fileName,
            Saved = saved,
            Fps = MathF.Round(snap.Fps, 2),
            FrameTimeMs = MathF.Round(snap.FrameTimeMs, 2),
            StaticPieces = snap.StaticPieces,
            ActiveShards = snap.ActiveShards,
            StaticRubble = snap.StaticRubble,
            ActivePulverizedCount = pulvCount,
            ActiveWaterParticles = snap.ActiveWaterParticles,
            BurningNodes = snap.BurningNodes,
            RewindFramesBuffered = snap.RewindFramesBuffered,
            ActiveTier = snap.ActiveTier.ToString(),
            LightingPreset = atm.LightingPreset.ToString(),
            LensMode = (services.Camera?.LensMode ?? atm.LensMode).ToString(),
            GovernorThrottling = snap.GovernorThrottling
        });
        GD.Print($"[SandboxBootstrapper] Captured {fileName} (saved={saved}, mood={atm.LightingPreset}, lens={services.Camera?.LensMode ?? atm.LensMode}, static={snap.StaticPieces}, shards={snap.ActiveShards}, pulv={pulvCount}, water={snap.ActiveWaterParticles}, fire={snap.BurningNodes}, rewind={snap.RewindFramesBuffered})");
    }

    private void FinishAutomatedVerification(SandboxServices services)
    {
        var report = new VerifyReport
        {
            OutputDir = _verifyShotsDir ?? string.Empty,
            Renderer = RenderingServer.GetCurrentRenderingDriverName(),
            VideoAdapter = RenderingServer.GetVideoAdapterName(),
            InitialShowcasePieces = _initialPieces,
            InitialShowcaseProps = _initialProps,
            RewindRestoredPieceDelta = _rewindRestoredDelta,
            PeakPulverizedCount = _peakPulverizedCount,
            WiredEngines = new List<string>(_wiredEngines),
            MissingEngines = new List<string>(_missingEngines),
            Shots = _shotRecords,
            QualityTierChecks = _qualityTierChecks,
            FinalTelemetry = services.GetTelemetry()
        };

        string json = JsonSerializer.Serialize(report, SandboxDataCatalog.JsonOptions);
        try
        {
            if (!string.IsNullOrWhiteSpace(_verifyShotsDir))
                File.WriteAllText(Path.Combine(_verifyShotsDir, "telemetry.json"), json);
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[SandboxBootstrapper] Could not write telemetry.json: {ex.Message}");
        }

        GD.Print($"[VERIFY_TELEMETRY] {json.Replace("\r", "").Replace("\n", " ")}");
        GetTree().Quit(0);
    }
}
