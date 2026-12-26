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
/// Wires studio lighting, instantiates all runtime engines &amp; UI layers cleanly in code
/// (avoiding fragile .tscn script UID mismatches), stamps the Houdini Studio Architectural Showcase
/// across the 64m floating baseplate, takes the initial F9 quick snapshot, and supports automated
/// CLI visual/telemetry verification via --verify-shots=&lt;output_dir&gt;.
/// </summary>
public partial class SandboxBootstrapper : Node3D
{
    private readonly record struct ShowcasePlacement(string BlueprintName, GridPos OriginOffset, int RotY);

    // Balanced diorama across the 64m baseplate (grid [-16..+15]) framed cleanly by IsoCameraRig (Yaw=45°, Pitch=-35.264°):
    // - Office Tower: center-left hero anchor
    // - Truss Bridge: spanning across center-right with open 10m central gap
    // - Timber Cottage: foreground-left with porch & barrel facing viewer
    // - Brick Warehouse + Barrel/Fuel Depot: foreground-right with open loading dock facing viewer
    private static readonly ShowcasePlacement[] DefaultShowcaseLayout =
    [
        new("office_tower", new GridPos(-11, 0, -5), 0),
        new("truss_bridge", new GridPos(0, 0, -9), 0),
        new("timber_cottage", new GridPos(-6, 0, 5), 0),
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
        public int ActiveWaterParticles { get; set; }
        public int BurningNodes { get; set; }
        public int RewindFramesBuffered { get; set; }
        public string ActiveTier { get; set; } = string.Empty;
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
        public List<string> WiredEngines { get; set; } = new();
        public List<string> MissingEngines { get; set; } = new();
        public List<ShotRecord> Shots { get; set; } = new();
        public List<QualityTierCheckRecord> QualityTierChecks { get; set; } = new();
        public TelemetrySnapshot FinalTelemetry { get; set; }
    }

    private enum VerifyPhase
    {
        None = 0,
        WarmupIntact,
        WaitStressOverlay,
        StepBlastAndFire,
        StepWaterFloodAndSteam,
        StepRewindAndCustomizer,
        StepQualityLow,
        StepQualityMedium,
        StepQualityHigh,
        StepQualityUltra,
        Done
    }

    private readonly List<string> _wiredEngines = new();
    private readonly List<string> _missingEngines = new();

    private string? _verifyShotsDir;
    private VerifyPhase _verifyPhase = VerifyPhase.None;
    private int _phaseFrames;
    private int _initialPieces;
    private int _initialProps;
    private float _preBlastBufferedSec;
    private int _preRewindStaticPieces;
    private int _rewindRestoredDelta;
    private float _rewindElapsedSec;
    private Image? _qualityLowImage;
    private readonly List<ShotRecord> _shotRecords = new();
    private readonly List<QualityTierCheckRecord> _qualityTierChecks = new();

    public override void _Ready()
    {
        var services = SandboxServices.Instance;
        if (services == null)
        {
            GD.PushError("[SandboxBootstrapper] SandboxServices autoload is missing!");
            return;
        }

        // 1. Bind & verify Houdini Studio WorldEnvironment + Key Sun + Rim Fill Light
        EnsureStudioLighting(services);

        // 2. Deterministically instantiate and add all 12 runtime engines & UI layers
        InstantiateAllEngines();

        // 3. Apply initial studio lighting, atmosphere, and quality budgets across all engines
        services.ApplyStudioLighting();
        services.NotifyCatalogEdited();
        services.BroadcastQualityBudget();

        // 4. Stamp the iconic 4-building Houdini Studio Architectural Showcase on the 64m baseplate
        StampArchitecturalShowcase(services);

        // 5. Frame the isometric studio overview cleanly & save the F9 quick-restore snapshot
        services.Camera?.ResetView();
        services.Camera?.FocusOn(new Vector3(0f, 2.0f, 0f), 48.0f);
        services.QuickSaveSnapshot();

        // 6. Check for automated CLI visual/telemetry verification flag (--verify-shots=<output_dir>)
        _verifyShotsDir = ParseVerifyShotsArg();
        if (!string.IsNullOrWhiteSpace(_verifyShotsDir))
        {
            Directory.CreateDirectory(_verifyShotsDir);
            _verifyPhase = VerifyPhase.WarmupIntact;
            _phaseFrames = 0;
            GD.Print($"[SandboxBootstrapper] Automated verification armed -> {_verifyShotsDir}");
        }
    }

    public override void _Process(double delta)
    {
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
                SkyTopColor = new Color(0.824f, 0.858f, 0.906f),
                SkyHorizonColor = new Color(0.894f, 0.910f, 0.933f), // #E4E8EE
                SkyCurve = 0.25f,
                GroundBottomColor = new Color(0.715f, 0.748f, 0.795f),
                GroundHorizonColor = new Color(0.845f, 0.868f, 0.900f),
                GroundCurve = 0.18f
            };
            var env = new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Sky,
                Sky = new Sky { SkyMaterial = skyMat },
                AmbientLightSource = Godot.Environment.AmbientSource.Sky,
                AmbientLightEnergy = 0.36f,
                ReflectedLightSource = Godot.Environment.ReflectionSource.Sky,
                TonemapMode = Godot.Environment.ToneMapper.Aces,
                TonemapExposure = 1.0f,
                TonemapWhite = 6.0f,
                SsaoEnabled = true,
                SsaoRadius = 1.8f,
                SsaoIntensity = 1.65f,
                SsaoPower = 1.65f,
                GlowEnabled = true,
                GlowIntensity = 0.28f,
                GlowStrength = 0.72f,
                GlowBloom = 0.06f,
                GlowBlendMode = Godot.Environment.GlowBlendModeEnum.Screen,
                FogEnabled = false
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
                Position = new Vector3(0f, 40f, 0f),
                LightColor = new Color(1.0f, 0.982f, 0.952f),
                LightEnergy = 1.35f,
                ShadowEnabled = true,
                ShadowOpacity = 0.94f,
                ShadowBias = 0.035f,
                ShadowNormalBias = 1.25f,
                ShadowBlur = 0.9f,
                DirectionalShadowMode = DirectionalLight3D.ShadowMode.Parallel4Splits,
                DirectionalShadowMaxDistance = 150.0f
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
                LightColor = new Color(0.72f, 0.84f, 1.0f),
                LightEnergy = 0.32f,
                ShadowEnabled = false
            };
            AddChild(rim);
        }

        services.StudioEnvironment = worldEnv;
        services.StudioSun = sun;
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

        // Pre-select Office Tower in Build/Prebuilt stamp mode so users can immediately stamp more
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
    // Automated CLI Showcase & Verification Mode (--verify-shots=<output_dir>)
    // -------------------------------------------------------------------------

    private static string? ParseVerifyShotsArg()
    {
        string? fromUser = ExtractVerifyShots(OS.GetCmdlineUserArgs());
        if (!string.IsNullOrWhiteSpace(fromUser)) return fromUser;
        return ExtractVerifyShots(OS.GetCmdlineArgs());
    }

    private static string? ExtractVerifyShots(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            const string prefix = "--verify-shots=";
            if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return a[prefix.Length..].Trim().Trim('"');
            }
            if (string.Equals(a, "--verify-shots", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1].Trim().Trim('"');
            }
        }
        return null;
    }

    private void StepAutomatedVerification(float deltaSec)
    {
        var services = SandboxServices.Instance;
        if (services == null || string.IsNullOrWhiteSpace(_verifyShotsDir))
        {
            _verifyPhase = VerifyPhase.Done;
            return;
        }

        _phaseFrames++;

        bool constrained = IsConstrainedRuntime();
        bool softwareVulkan = IsSoftwareVulkan();
        int warmupFrames = constrained ? 5 : 18;
        int stressFrames = constrained ? 4 : 10;
        int blastFrames = constrained ? 12 : 42;
        int waterFrames = constrained ? 10 : 30;
        int minRewindFrames = softwareVulkan ? 8 : 20;
        int maxRewindFrames = softwareVulkan ? 32 : 240;
        int tierSettleFrames = constrained ? 3 : 6;

        switch (_verifyPhase)
        {
            case VerifyPhase.WarmupIntact:
                if (_phaseFrames == warmupFrames)
                {
                    CaptureShot("01_showcase_intact.png", services);
                    if (!services.StressOverlayEnabled)
                        services.ToggleStressOverlay();
                    _verifyPhase = VerifyPhase.WaitStressOverlay;
                    _phaseFrames = 0;
                }
                break;

            case VerifyPhase.WaitStressOverlay:
                if (_phaseFrames == stressFrames)
                {
                    CaptureShot("02_stress_overlay.png", services);
                    if (services.StressOverlayEnabled)
                        services.ToggleStressOverlay();

                    // Record pre-blast rewind watermark so Shot 05 rewinds cleanly across the blast wave!
                    _preBlastBufferedSec = services.TimeRewind?.BufferedSeconds ?? 0f;

                    // Launch dramatic multi-structure demolition + fire + domino barrel depot blast
                    TriggerVerificationDemolition(services);

                    _verifyPhase = VerifyPhase.StepBlastAndFire;
                    _phaseFrames = 0;
                }
                break;

            case VerifyPhase.StepBlastAndFire:
                // Keep feeding fire around the Timber Cottage so tall wind-bent smoke & flames bloom cleanly
                if (_phaseFrames == Math.Max(3, blastFrames / 3))
                {
                    services.ElementalFire?.IgniteAt(new Vector3(-9.0f, 1.8f, 13.0f), 4.8f, 1.8f);
                }
                if (_phaseFrames == blastFrames)
                {
                    CaptureShot("03_blast_and_fire.png", services);

                    // Cohesive dense Flood Dumps directly onto BOTH the Truss Bridge span AND the burning Timber Cottage!
                    int cottageFlood = constrained ? 1050 : 3600;
                    int bridgeMainFlood = constrained ? 1150 : 3600;
                    int bridgeSideFlood = constrained ? 550 : 1800;

                    services.FluidWater?.EmitFloodBurst(new Vector3(-9.0f, 7.2f, 13.0f), cottageFlood, 2.5f);
                    services.FluidWater?.EmitFloodBurst(new Vector3(8.0f, 7.2f, -16.0f), bridgeMainFlood, 2.3f);
                    services.FluidWater?.EmitFloodBurst(new Vector3(11.5f, 6.8f, -16.0f), bridgeSideFlood, 2.1f);

                    _verifyPhase = VerifyPhase.StepWaterFloodAndSteam;
                    _phaseFrames = 0;
                }
                break;

            case VerifyPhase.StepWaterFloodAndSteam:
                if (_phaseFrames <= Math.Max(4, waterFrames / 2))
                {
                    int hoseBatch = constrained ? 80 : 240;
                    // High-pressure Fire Hose arc onto the burning Timber Cottage & Warehouse ruins for dramatic white steam towers
                    Vector3 hoseOrigin = new Vector3(-2.5f, 4.8f, 17.5f);
                    Vector3 hoseDir = (new Vector3(-9.0f, 1.8f, 13.0f) - hoseOrigin).Normalized();
                    services.FluidWater?.EmitHoseStream(hoseOrigin, hoseDir * 24.0f, hoseBatch);
                }
                if (_phaseFrames == waterFrames)
                {
                    CaptureShot("04_water_flood_and_steam.png", services);

                    _preRewindStaticPieces = services.Structural?.StaticPieceCount ?? 0;
                    _rewindElapsedSec = 0f;

                    // Hold continuous Time Rewind + open live F1 Customizer Drawer!
                    services.TimeRewind?.SetRewindHeld(true);
                    if (!services.CustomizerOpen)
                        services.ToggleCustomizer();

                    _verifyPhase = VerifyPhase.StepRewindAndCustomizer;
                    _phaseFrames = 0;
                }
                break;

            case VerifyPhase.StepRewindAndCustomizer:
            {
                _rewindElapsedSec += Mathf.Clamp(deltaSec, 0.001f, 0.25f);
                int currentStatic = services.Structural?.StaticPieceCount ?? 0;
                int currentWater = services.FluidWater?.ActiveParticleCount ?? 0;
                float bufferedSec = services.TimeRewind?.BufferedSeconds ?? 0f;

                // Hold rewind long enough for full 0.5s GPU water evaporation (0 particles) AND visible
                // structural reconstruction across the blast wave (whether at 7 FPS llvmpipe or 144 FPS GPU)!
                bool evapComplete = _rewindElapsedSec >= 0.65f && currentWater == 0;
                bool reconstructedEnough = (currentStatic - _preRewindStaticPieces) >= 80
                    || currentStatic >= _initialPieces - 25
                    || bufferedSec <= _preBlastBufferedSec + 0.15f;

                bool readyToCapture = (_phaseFrames >= minRewindFrames && evapComplete && reconstructedEnough)
                    || _rewindElapsedSec >= 4.0f
                    || _phaseFrames >= maxRewindFrames;

                if (readyToCapture)
                {
                    _rewindRestoredDelta = currentStatic - _preRewindStaticPieces;
                    CaptureShot("05_rewind_and_customizer.png", services);

                    // Release rewind cleanly, close drawer, and run F9 QuickLoad + Low/Medium/High/Ultra quality verification
                    services.TimeRewind?.SetRewindHeld(false);
                    if (services.CustomizerOpen)
                        services.ToggleCustomizer();
                    if (services.HudVisible)
                        services.ToggleHudVisible();

                    services.QuickLoadSnapshot();
                    services.Governor.AutoGovernorEnabled = false;
                    services.ApplyQualityTier(QualityTier.Low);

                    _verifyPhase = VerifyPhase.StepQualityLow;
                    _phaseFrames = 0;
                }
                break;
            }

            case VerifyPhase.StepQualityLow:
                if (_phaseFrames == tierSettleFrames)
                {
                    RecordQualityTierCheck(QualityTier.Low, services);
                    _qualityLowImage = CaptureRawViewportImage();
                    services.ApplyQualityTier(QualityTier.Medium);
                    _verifyPhase = VerifyPhase.StepQualityMedium;
                    _phaseFrames = 0;
                }
                break;

            case VerifyPhase.StepQualityMedium:
                if (_phaseFrames == Math.Max(2, tierSettleFrames - 1))
                {
                    RecordQualityTierCheck(QualityTier.Medium, services);
                    services.ApplyQualityTier(QualityTier.High);
                    _verifyPhase = VerifyPhase.StepQualityHigh;
                    _phaseFrames = 0;
                }
                break;

            case VerifyPhase.StepQualityHigh:
                if (_phaseFrames == tierSettleFrames)
                {
                    RecordQualityTierCheck(QualityTier.High, services);
                    Image? highImg = CaptureRawViewportImage();
                    SaveQualityComparisonShot("06_quality_low_vs_high.png", _qualityLowImage, highImg, services);
                    _qualityLowImage = null;

                    services.ApplyQualityTier(QualityTier.Ultra);
                    _verifyPhase = VerifyPhase.StepQualityUltra;
                    _phaseFrames = 0;
                }
                break;

            case VerifyPhase.StepQualityUltra:
                if (_phaseFrames == Math.Max(2, tierSettleFrames - 1))
                {
                    RecordQualityTierCheck(QualityTier.Ultra, services);
                    // Restore High + AutoGovernor + HUD cleanly before finishing
                    services.Governor.AutoGovernorEnabled = true;
                    services.ApplyQualityTier(QualityTier.High);
                    if (!services.HudVisible)
                        services.ToggleHudVisible();
                    FinishAutomatedVerification(services);
                    _verifyPhase = VerifyPhase.Done;
                }
                break;
        }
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
        string display = DisplayServer.GetName() ?? string.Empty;
        string driver = RenderingServer.GetCurrentRenderingDriverName() ?? string.Empty;

        return display.Equals("headless", StringComparison.OrdinalIgnoreCase)
            || driver.Equals("dummy", StringComparison.OrdinalIgnoreCase)
            || IsSoftwareVulkan();
    }

    private static bool CanCaptureFramebuffer()
    {
        string display = DisplayServer.GetName() ?? string.Empty;
        string driver = RenderingServer.GetCurrentRenderingDriverName() ?? string.Empty;
        return !display.Equals("headless", StringComparison.OrdinalIgnoreCase)
            && !driver.Equals("dummy", StringComparison.OrdinalIgnoreCase);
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

    private void SaveQualityComparisonShot(string fileName, Image? lowImg, Image? highImg, SandboxServices services)
    {
        string fullPath = Path.Combine(_verifyShotsDir!, fileName);
        bool saved = false;

        if (lowImg != null && highImg != null)
        {
            try
            {
                int w = Math.Min(lowImg.GetWidth(), highImg.GetWidth());
                int h = Math.Min(lowImg.GetHeight(), highImg.GetHeight());
                int splitX = w / 2;

                var composite = Image.CreateEmpty(w, h, false, highImg.GetFormat());
                // Left half: QualityTier.Low
                composite.BlitRect(lowImg, new Rect2I(0, 0, splitX, h), Vector2I.Zero);
                // Right half: QualityTier.High
                composite.BlitRect(highImg, new Rect2I(splitX, 0, w - splitX, h), new Vector2I(splitX, 0));

                // Crisp 4px studio vertical split divider down center
                var dividerDark = new Color(0.14f, 0.17f, 0.21f, 1.0f);
                var dividerLight = new Color(0.95f, 0.97f, 1.0f, 1.0f);
                int x0 = Math.Max(0, splitX - 2);
                int x1 = Math.Min(w - 1, splitX + 1);
                for (int y = 0; y < h; y++)
                {
                    composite.SetPixel(x0, y, dividerDark);
                    if (x0 + 1 < w) composite.SetPixel(x0 + 1, y, dividerLight);
                    if (x0 + 2 < w) composite.SetPixel(x0 + 2, y, dividerLight);
                    composite.SetPixel(x1, y, dividerDark);
                }

                Error err = composite.SavePng(fullPath);
                saved = err == Error.Ok;
            }
            catch (Exception ex)
            {
                GD.PushWarning($"[SandboxBootstrapper] Failed to composite {fileName}: {ex.Message}");
            }
        }

        TelemetrySnapshot snap = services.GetTelemetry();
        _shotRecords.Add(new ShotRecord
        {
            File = fileName,
            Saved = saved,
            Fps = MathF.Round(snap.Fps, 2),
            FrameTimeMs = MathF.Round(snap.FrameTimeMs, 2),
            StaticPieces = snap.StaticPieces,
            ActiveShards = snap.ActiveShards,
            StaticRubble = snap.StaticRubble,
            ActiveWaterParticles = snap.ActiveWaterParticles,
            BurningNodes = snap.BurningNodes,
            RewindFramesBuffered = snap.RewindFramesBuffered,
            ActiveTier = "LowVsHigh",
            GovernorThrottling = snap.GovernorThrottling
        });
        GD.Print($"[SandboxBootstrapper] Captured {fileName} (saved={saved}, static={snap.StaticPieces}, tiers=Low|High)");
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

    private static void TriggerVerificationDemolition(SandboxServices services)
    {
        // 1. Blast right inside the Brick Warehouse barrel & fuel tank depot (triggers full domino chain reaction!)
        services.TriggerBlast(new BlastEvent(
            WorldOrigin: new NumVec3(16.2f, 1.1f, 9.5f),
            Radius: 7.2f,
            Impulse: 520f,
            StructuralDamage: 260f,
            FireSplashRadius: 5.5f
        ));

        // 2. Blast the Truss Bridge left pier to fracture & tilt steel trusses while keeping the main span dramatic for Shot 04 water cascade!
        services.TriggerBlast(new BlastEvent(
            WorldOrigin: new NumVec3(3.0f, 3.0f, -16.0f),
            Radius: 5.8f,
            Impulse: 440f,
            StructuralDamage: 300f,
            FireSplashRadius: 2.2f
        ));

        // 3. Ignite the Timber Cottage front porch & timber walls for roaring fire + wind-driven smoke
        services.ElementalFire?.IgniteAt(new Vector3(-8.5f, 1.5f, 14.5f), 5.4f, 1.9f);
        services.ElementalFire?.SpawnBurningFuelPuddle(new Vector3(16.5f, 0.05f, 6.2f), 4.2f, 16.0f);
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
        _shotRecords.Add(new ShotRecord
        {
            File = fileName,
            Saved = saved,
            Fps = MathF.Round(snap.Fps, 2),
            FrameTimeMs = MathF.Round(snap.FrameTimeMs, 2),
            StaticPieces = snap.StaticPieces,
            ActiveShards = snap.ActiveShards,
            StaticRubble = snap.StaticRubble,
            ActiveWaterParticles = snap.ActiveWaterParticles,
            BurningNodes = snap.BurningNodes,
            RewindFramesBuffered = snap.RewindFramesBuffered,
            ActiveTier = snap.ActiveTier.ToString(),
            GovernorThrottling = snap.GovernorThrottling
        });
        GD.Print($"[SandboxBootstrapper] Captured {fileName} (saved={saved}, static={snap.StaticPieces}, shards={snap.ActiveShards}, water={snap.ActiveWaterParticles}, fire={snap.BurningNodes}, rewind={snap.RewindFramesBuffered})");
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
