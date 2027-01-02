using System;
using System.IO;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Core;

/// <summary>
/// Central Godot Autoload coordinating the 6 custom engines, live data presets,
/// graphics/simulation quality levels, and silent power hotkeys.
/// </summary>
public partial class SandboxServices : Node
{
    public static SandboxServices Instance { get; private set; } = null!;

    public SandboxDataCatalog Catalog { get; private set; } = null!;
    public QualityGovernorCore Governor { get; } = new();

    public IStructuralEngine? Structural { get; set; }
    public IFluidWaterEngine? FluidWater { get; set; }
    public IElementalFireEngine? ElementalFire { get; set; }
    public ITimeRewindEngine? TimeRewind { get; set; }
    public IAudioEngine? Audio { get; set; }
    public IPropManager? Props { get; set; }
    public ICameraController? Camera { get; set; }
    public IBuildController? Builder { get; set; }
    public ITestbedPlate? TestbedPlate { get; set; }
    public WorldEnvironment? StudioEnvironment { get; set; }
    public DirectionalLight3D? StudioSun { get; set; }

    public SandboxMode ActiveMode { get; private set; } = SandboxMode.Tool;
    public ToolKind ActiveTool { get; private set; } = ToolKind.ExplosiveBarrel;
    public string SelectedPieceId { get; set; } = "wall";
    public string SelectedMaterialId { get; set; } = "concrete";
    public string SelectedPropId { get; set; } = "explosive_barrel";
    public string SelectedBlueprintName { get; set; } = "office_tower";
    public int BuildRotY { get; set; } = 0;
    public PlaceableItemKind SelectedPlaceItem { get; private set; } = PlaceableItemKind.Cube;
    public bool PlaceAsDynamic { get; private set; }
    public bool PlaceWeldSubMode { get; private set; }

    public static readonly float[] SlowMoPresets = [0.1f, 0.25f, 0.5f, 1.0f];

    public bool StressOverlayEnabled { get; private set; }
    public float TimeScale { get; private set; } = 1.0f;
    public bool IsPaused { get; private set; }
    public bool SlowMoEnabled => TimeScale < 0.99f;
    public bool HudVisible { get; private set; } = true;
    public bool SuppressToolHoverPreviews { get; set; }
    public bool CustomizerOpen { get; private set; }
    public float SimTime { get; private set; }
    public bool IsDrivingVehicle { get; private set; }
    public VoxelVehicleKind DrivingVehicleKind { get; private set; } = VoxelVehicleKind.None;
    public VehicleCameraMode DrivingCameraMode { get; private set; } = VehicleCameraMode.SandboxView;
    public float DrivingSpeedKmh { get; private set; }

    private BlueprintDocument? _quickSnapshot;
    private float _hitstopRemaining;
    private float _lastSlowMoScale = 0.25f;
    private int _singleStepTicksRemaining;
    private ulong _lastWallUsec;

    public event Action? CatalogChanged;
    public event Action<QualityPreset, bool>? QualityApplied;
    public event Action<SandboxMode>? ModeChanged;
    public event Action<ToolKind>? ToolChanged;
    public event Action? PlaceStateChanged;
    public event Action<bool>? StressOverlayChanged;
    public event Action<bool>? SlowMoChanged;
    public event Action<float, bool>? TimeScaleChanged;
    public event Action<bool>? HudVisibilityChanged;
    public event Action<bool>? CustomizerVisibilityChanged;
    public event Action<string>? StatusToastRequested;
    public event Action<bool, VoxelVehicleKind, VehicleCameraMode, float>? VehicleDriveStateChanged;
    public void NotifyStatusToast(string message) => StatusToastRequested?.Invoke(message);

    public void SetPlaceItem(PlaceableItemKind item, bool enterPlaceMode = true)
    {
        SelectedPlaceItem = item;
        PlaceWeldSubMode = false;
        if (enterPlaceMode && ActiveMode != SandboxMode.Build)
            SetMode(SandboxMode.Build);
        PlaceStateChanged?.Invoke();
    }

    public void SetPlaceAsDynamic(bool dynamic)
    {
        if (PlaceAsDynamic == dynamic) return;
        PlaceAsDynamic = dynamic;
        PlaceStateChanged?.Invoke();
    }

    public void SetPlaceWeldSubMode(bool weldActive, bool enterPlaceMode = true)
    {
        PlaceWeldSubMode = weldActive;
        if (enterPlaceMode && ActiveMode != SandboxMode.Build)
            SetMode(SandboxMode.Build);
        PlaceStateChanged?.Invoke();
    }

    public void UpdateVehicleDriveState(bool driving, VoxelVehicleKind kind, VehicleCameraMode camMode, float speedKmh)
    {
        IsDrivingVehicle = driving;
        DrivingVehicleKind = driving ? kind : VoxelVehicleKind.None;
        DrivingCameraMode = driving ? camMode : VehicleCameraMode.SandboxView;
        DrivingSpeedKmh = driving ? speedKmh : 0f;
        VehicleDriveStateChanged?.Invoke(IsDrivingVehicle, DrivingVehicleKind, DrivingCameraMode, DrivingSpeedKmh);
    }

    public string ProjectDataDir => ProjectSettings.GlobalizePath("res://data");
    public string UserCustomDir => ProjectSettings.GlobalizePath("user://custom");
    public string UserBlueprintsDir => ProjectSettings.GlobalizePath("user://blueprints");
    public string UserArenasDir => ProjectSettings.GlobalizePath("user://arenas");
    public string StarterBlueprintsDir => ProjectSettings.GlobalizePath("res://data/starter_blueprints");

    public override void _EnterTree()
    {
        Instance = this;
        ProcessMode = ProcessModeEnum.Always;
        _lastWallUsec = Time.GetTicksUsec();
        Catalog = SandboxDataCatalog.CreateDefaults();
        try
        {
            Catalog.LoadOverridesFromDirectory(ProjectDataDir);
            Catalog.LoadOverridesFromDirectory(UserCustomDir);
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[SandboxServices] Non-fatal catalog load issue: {ex.Message}");
        }

        Governor.ThrottlingChanged += OnGovernorThrottlingChanged;
    }

    public override void _ExitTree()
    {
        Governor.ThrottlingChanged -= OnGovernorThrottlingChanged;
    }

    public override void _PhysicsProcess(double delta)
    {
        if (_singleStepTicksRemaining > 0)
        {
            _singleStepTicksRemaining--;
            if (_singleStepTicksRemaining == 0 && IsPaused)
            {
                SceneTree? tree = GetTree();
                if (tree != null) tree.Paused = true;
                ApplyTimeScale();
            }
        }
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        ulong nowUsec = Time.GetTicksUsec();
        float wallDt = _lastWallUsec > 0 ? MathF.Min((nowUsec - _lastWallUsec) * 1e-6f, 0.1f) : MathF.Min(dt, 0.05f);
        _lastWallUsec = nowUsec;

        // Micro-hitstop handling (uses real unscaled wall time)
        if (_hitstopRemaining > 0f && !IsPaused)
        {
            _hitstopRemaining -= wallDt;
            if (_hitstopRemaining <= 0f)
            {
                _hitstopRemaining = 0f;
                ApplyTimeScale();
            }
        }

        bool simRunning = !IsPaused || _singleStepTicksRemaining > 0;
        if (simRunning)
        {
            float simDt = MathF.Min(dt, 0.05f);
            if (TimeRewind is { IsRewinding: true })
            {
                float rwSpeed = TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw
                    ? MathF.Max(0.25f, rw.RewindSpeedMultiplier)
                    : 1.8f;
                SimTime = MathF.Max(0f, SimTime - simDt * rwSpeed);
            }
            else
            {
                SimTime += simDt;
            }

            RenderingServer.GlobalShaderParameterSet("u_sim_time", SimTime);
        }

        // Update 33ms Emergency Frame Governor
        float unscaledDt = wallDt > 0.0001f ? wallDt : (Engine.TimeScale > 0.01 ? dt / (float)Engine.TimeScale : dt);
        Governor.RecordFrame(unscaledDt);

        // Update continuous audio mix
        Audio?.UpdateContinuousMix(
            ElementalFire?.BurningNodeCount ?? 0,
            FluidWater?.ActiveParticleCount ?? 0,
            0f,
            TimeRewind?.IsRewinding ?? false,
            IsPaused ? 0f : (float)Engine.TimeScale
        );
    }

    public void SetMode(SandboxMode mode)
    {
        ActiveMode = mode;
        ModeChanged?.Invoke(mode);
        Audio?.PlayUiClick(1.05f);
    }

    public void SetTool(ToolKind tool)
    {
        ActiveTool = tool;
        ActiveMode = SandboxMode.Tool;
        ModeChanged?.Invoke(ActiveMode);
        ToolChanged?.Invoke(tool);
        Audio?.PlayUiClick(1.12f);
    }

    public void SetStressOverlay(bool enabled, bool showToast = true)
    {
        StressOverlayEnabled = enabled;
        RenderingServer.GlobalShaderParameterSet("u_stress_view", StressOverlayEnabled ? 1.0f : 0.0f);
        Structural?.UpdateStressOverlay(StressOverlayEnabled);
        StressOverlayChanged?.Invoke(StressOverlayEnabled);
        if (showToast)
            StatusToastRequested?.Invoke(StressOverlayEnabled ? "Structural Stress X-Ray ON (V)" : "Structural Stress X-Ray OFF");
    }

    public void ToggleStressOverlay() => SetStressOverlay(!StressOverlayEnabled, showToast: true);

    public void SetTimeScale(float scale, bool showToast = true)
    {
        float clamped = Math.Clamp(scale, 0.1f, 1.0f);
        if (clamped < 0.99f)
            _lastSlowMoScale = clamped;

        TimeScale = clamped;
        _singleStepTicksRemaining = 0;
        if (IsPaused)
        {
            IsPaused = false;
            SceneTree? tree = GetTree();
            if (tree != null) tree.Paused = false;
        }

        _hitstopRemaining = 0f;
        ApplyTimeScale();
        SlowMoChanged?.Invoke(SlowMoEnabled);
        TimeScaleChanged?.Invoke(TimeScale, IsPaused);

        if (showToast)
        {
            string label = TimeScale >= 0.99f ? "Real-Time 1.0x" : $"Slow-Mo {TimeScale:0.##}x";
            StatusToastRequested?.Invoke(label);
        }
    }

    public void ToggleSlowMo()
    {
        if (IsPaused)
        {
            SetPaused(false, showToast: true);
            return;
        }

        if (SlowMoEnabled)
            SetTimeScale(1.0f);
        else
            SetTimeScale(_lastSlowMoScale);
    }

    public void CycleSlowMoSpeed(int direction)
    {
        if (direction == 0) return;

        int closestIdx = SlowMoPresets.Length - 1;
        float bestDiff = float.MaxValue;
        for (int i = 0; i < SlowMoPresets.Length; i++)
        {
            float d = MathF.Abs(SlowMoPresets[i] - TimeScale);
            if (d < bestDiff)
            {
                bestDiff = d;
                closestIdx = i;
            }
        }

        int nextIdx = Math.Clamp(closestIdx + Math.Sign(direction), 0, SlowMoPresets.Length - 1);
        SetTimeScale(SlowMoPresets[nextIdx]);
    }

    public void SetPaused(bool paused, bool showToast = true)
    {
        bool changed = IsPaused != paused;
        IsPaused = paused;
        _singleStepTicksRemaining = 0;
        _hitstopRemaining = 0f;

        SceneTree? tree = GetTree();
        if (tree != null)
            tree.Paused = paused;

        ApplyTimeScale();
        TimeScaleChanged?.Invoke(TimeScale, IsPaused);
        if (changed)
            Audio?.PlayFreezeToggle(paused);
        if (showToast && !paused)
            StatusToastRequested?.Invoke($"Time Resumed ({TimeScale:0.##}x)");
    }

    public void TogglePause() => SetPaused(!IsPaused, showToast: true);

    public void StepSingleFrame()
    {
        if (!IsPaused)
        {
            SetPaused(true, showToast: true);
            return;
        }

        _singleStepTicksRemaining = 1;
        _hitstopRemaining = 0f;
        Engine.TimeScale = 1.0;
        SceneTree? tree = GetTree();
        if (tree != null)
            tree.Paused = false;
        StatusToastRequested?.Invoke("Stepped +1 Physics Frame");
    }

    public void ToggleHudVisible()
    {
        HudVisible = !HudVisible;
        HudVisibilityChanged?.Invoke(HudVisible);
    }

    public void ToggleCustomizer()
    {
        CustomizerOpen = !CustomizerOpen;
        CustomizerVisibilityChanged?.Invoke(CustomizerOpen);
    }

    public void TriggerMicroHitstop(float realSeconds = 0.04f)
    {
        if (IsPaused || (TimeRewind is { IsRewinding: true })) return;
        _hitstopRemaining = MathF.Max(_hitstopRemaining, realSeconds);
        Engine.TimeScale = Math.Min(0.06, TimeScale * 0.45);
    }

    private void ApplyTimeScale()
    {
        if (_hitstopRemaining > 0f && !IsPaused) return;
        Engine.TimeScale = TimeScale;
    }

    public void ApplyQualityTier(QualityTier tier)
    {
        Governor.SetTier(tier);
        BroadcastQualityBudget();
        StatusToastRequested?.Invoke($"Quality Tier: {tier}");
    }

    private void OnGovernorThrottlingChanged(bool throttling)
    {
        BroadcastQualityBudget();
        if (throttling)
            StatusToastRequested?.Invoke("33ms Frame Governor Active (preserving 30+ FPS)");
    }

    public QualityPreset GetCurrentEffectiveQuality()
    {
        var basePreset = Catalog.QualityPresets[Governor.ActiveTier];
        return QualityGovernorCore.ComputeEffectiveBudget(basePreset, Governor.IsThrottling);
    }

    public void BroadcastQualityBudget()
    {
        var eff = GetCurrentEffectiveQuality();
        Structural?.ApplyQualityPreset(eff, Governor.IsThrottling);
        FluidWater?.ApplyQualityPreset(eff, Governor.IsThrottling);
        ElementalFire?.ApplyQualityPreset(eff, Governor.IsThrottling);

        // Apply Godot Forward+ studio environment & shadow quality settings
        if (StudioEnvironment?.Environment != null)
        {
            var env = StudioEnvironment.Environment;
            env.SsaoEnabled = eff.EnableSsao;
            env.SsilEnabled = eff.EnableSsil;
            env.GlowEnabled = eff.EnableGlow;
            env.TonemapExposure = Catalog.Atmosphere.StudioExposure;
            env.AmbientLightEnergy = Catalog.Atmosphere.AmbientEnergy;
        }

        if (StudioSun != null)
        {
            StudioSun.DirectionalShadowMode = eff.ShadowCascades >= 4
                ? DirectionalLight3D.ShadowMode.Parallel4Splits
                : DirectionalLight3D.ShadowMode.Parallel2Splits;
        }

        var vp = GetViewport();
        if (vp != null)
        {
            vp.UseTaa = eff.EnableTaa;
            // Never stack MSAA on top of TAA; use fast 2x MSAA on Medium/High and Disabled on Low/Ultra(TAA)
            vp.Msaa3D = eff.EnableTaa || eff.Tier == QualityTier.Low
                ? Viewport.Msaa.Disabled
                : Viewport.Msaa.Msaa2X;
        }

        QualityApplied?.Invoke(eff, Governor.IsThrottling);
    }

    public void NotifyCatalogEdited()
    {
        ElementalFire?.ApplyElementalConfig(Catalog.Atmosphere);
        FluidWater?.ApplyElementalConfig(Catalog.Atmosphere, Catalog.Tools.Water);
        Structural?.RefreshMaterialVisuals();
        Builder?.RefreshMaterials();
        TestbedPlate?.SetPlateSize(Catalog.Atmosphere.BaseplateSizeMeters);
        ApplyStudioLighting();
        CatalogChanged?.Invoke();
    }

    public DirectionalLight3D? StudioRimLight { get; set; }
    public event Action<LightingPresetKind>? LightingPresetChanged;
    public event Action<CameraLensMode>? LensModeChanged;

    public void ApplyLightingPreset(LightingPresetKind preset)
    {
        var atm = Catalog.Atmosphere;
        atm.LightingPreset = preset;
        switch (preset)
        {
            case LightingPresetKind.DaylightPhotoStudio:
                atm.Name = "Daylight Photo Studio";
                atm.SunAzimuthDeg = 38f;
                atm.SunElevationDeg = 46f;
                atm.StudioExposure = 1.06f;
                atm.AmbientEnergy = 0.42f;
                break;
            case LightingPresetKind.GoldenHourCinematic:
                atm.Name = "Golden Hour Cinematic";
                atm.SunAzimuthDeg = 64f;
                atm.SunElevationDeg = 19f;
                atm.StudioExposure = 1.12f;
                atm.AmbientEnergy = 0.30f;
                break;
            case LightingPresetKind.DarkHolodeck:
                atm.Name = "Dark Holodeck";
                atm.SunAzimuthDeg = 32f;
                atm.SunElevationDeg = 38f;
                atm.StudioExposure = 1.15f;
                atm.AmbientEnergy = 0.22f;
                break;
        }
        ApplyStudioLighting();
        TestbedPlate?.SetLightingMood(preset);
        LightingPresetChanged?.Invoke(preset);
        CatalogChanged?.Invoke();
        StatusToastRequested?.Invoke($"Lighting: {atm.Name}");
    }

    public void SetCameraLensMode(CameraLensMode mode)
    {
        Catalog.Atmosphere.LensMode = mode;
        Camera?.SetLensMode(mode);
        LensModeChanged?.Invoke(mode);
        StatusToastRequested?.Invoke(mode == CameraLensMode.TelephotoIsometric ? "Lens: Telephoto Isometric (16°)" : "Lens: True Orthographic");
    }

    public void ApplyStudioLighting()
    {
        var atm = Catalog.Atmosphere;
        var preset = atm.LightingPreset;
        if (StudioSun != null)
        {
            float az = Mathf.DegToRad(atm.SunAzimuthDeg);
            float el = Mathf.DegToRad(atm.SunElevationDeg);
            StudioSun.Rotation = new Vector3(-el, az, 0f);
            StudioSun.LightColor = preset switch
            {
                LightingPresetKind.GoldenHourCinematic => new Color(1.0f, 0.78f, 0.52f),
                LightingPresetKind.DarkHolodeck => new Color(0.76f, 0.88f, 1.0f),
                _ => new Color(1.0f, 0.97f, 0.92f)
            };
            StudioSun.LightEnergy = preset switch
            {
                LightingPresetKind.GoldenHourCinematic => 2.15f,
                LightingPresetKind.DarkHolodeck => 1.05f,
                _ => 1.65f
            };
        }

        if (StudioRimLight != null)
        {
            StudioRimLight.LightColor = preset switch
            {
                LightingPresetKind.GoldenHourCinematic => new Color(0.45f, 0.62f, 0.95f),
                LightingPresetKind.DarkHolodeck => new Color(0.18f, 0.82f, 1.0f),
                _ => new Color(0.76f, 0.86f, 1.0f)
            };
            StudioRimLight.LightEnergy = preset switch
            {
                LightingPresetKind.GoldenHourCinematic => 0.48f,
                LightingPresetKind.DarkHolodeck => 0.65f,
                _ => 0.38f
            };
        }

        if (StudioEnvironment?.Environment != null)
        {
            var env = StudioEnvironment.Environment;
            env.TonemapMode = Godot.Environment.ToneMapper.Agx;
            env.TonemapExposure = atm.StudioExposure;
            env.AmbientLightEnergy = atm.AmbientEnergy;
            env.FogEnabled = true;
            env.FogMode = Godot.Environment.FogModeEnum.Depth;
            env.FogDepthBegin = 210f;
            env.FogDepthEnd = 420f;
            env.FogDepthCurve = 1.35f;

            if (env.Sky?.SkyMaterial is ProceduralSkyMaterial sky)
            {
                switch (preset)
                {
                    case LightingPresetKind.GoldenHourCinematic:
                        sky.SkyTopColor = new Color(0.11f, 0.17f, 0.30f);
                        sky.SkyHorizonColor = new Color(0.68f, 0.44f, 0.30f);
                        sky.GroundBottomColor = new Color(0.06f, 0.08f, 0.12f);
                        sky.GroundHorizonColor = new Color(0.18f, 0.16f, 0.20f);
                        env.FogLightColor = new Color(0.28f, 0.22f, 0.23f);
                        env.AmbientLightColor = new Color(0.84f, 0.68f, 0.56f);
                        break;
                    case LightingPresetKind.DarkHolodeck:
                        sky.SkyTopColor = new Color(0.015f, 0.025f, 0.045f);
                        sky.SkyHorizonColor = new Color(0.03f, 0.06f, 0.10f);
                        sky.GroundBottomColor = new Color(0.01f, 0.015f, 0.025f);
                        sky.GroundHorizonColor = new Color(0.025f, 0.05f, 0.085f);
                        env.FogLightColor = new Color(0.025f, 0.055f, 0.095f);
                        env.AmbientLightColor = new Color(0.28f, 0.52f, 0.72f);
                        break;
                    default: // DaylightPhotoStudio
                        sky.SkyTopColor = new Color(0.32f, 0.54f, 0.84f);
                        sky.SkyHorizonColor = new Color(0.76f, 0.84f, 0.92f);
                        sky.GroundBottomColor = new Color(0.16f, 0.19f, 0.23f);
                        sky.GroundHorizonColor = new Color(0.58f, 0.66f, 0.75f);
                        env.FogLightColor = new Color(0.68f, 0.76f, 0.84f);
                        env.AmbientLightColor = new Color(0.76f, 0.83f, 0.92f);
                        break;
                }
            }
        }
    }

    public void SaveCustomPresetsToDisk()
    {
        try
        {
            Directory.CreateDirectory(UserCustomDir);
            Catalog.SaveToDirectory(UserCustomDir);
            StatusToastRequested?.Invoke("Saved Custom Presets");
        }
        catch (Exception ex)
        {
            GD.PushError($"[SandboxServices] Failed to save presets: {ex.Message}");
        }
    }

    public event Action<BlastEvent>? BlastTriggered;

    /// <summary>
    /// Unified cross-engine blast dispatch: damages structures, injects real 3D volumetric
    /// fireball + smoke shockwave + dust + ground scorch, splashes fire, chain-detonates
    /// nearby props, splashes GPU fluid, shakes camera, and plays blast foley.
    /// </summary>
    public void TriggerBlast(BlastEvent blast)
    {
        var gOrigin = new Vector3(blast.WorldOrigin.X, blast.WorldOrigin.Y, blast.WorldOrigin.Z);
        Structural?.ApplyBlast(blast);
        Props?.ApplyBlastToProps(blast);
        BlastTriggered?.Invoke(blast);
        FluidWater?.ApplyBlastImpulse(blast);

        // Inject crisp punchy fireball + shockwave + light translucent dust (compact & airy for small dynamite blasts!)
        bool isSmallBlast = blast.Radius <= 2.4f;
        float fireballRadius = isSmallBlast
            ? Mathf.Clamp(blast.Radius * 0.42f, 0.85f, 1.15f)
            : Mathf.Clamp(blast.Radius * 0.54f, 1.45f, 4.2f);
        float boomScale = isSmallBlast ? 0.56f : 0.85f;
        float blastTemp = isSmallBlast ? 2.65f : 4.0f;
        float blastFuel = isSmallBlast ? 0.30f : 1.55f;
        float radialVel = isSmallBlast
            ? Mathf.Clamp(blast.Impulse * 0.032f, 5.5f, 10.5f)
            : Mathf.Clamp(blast.Impulse * 0.045f, 10f, 26f);
        ElementalFire?.InjectExplosionVolume(gOrigin, fireballRadius, blastTemp, blastFuel, radialVel);
        ElementalFire?.SpawnExplosionBoom(gOrigin, blast.Radius * boomScale, blast.Impulse);
        ElementalFire?.SpawnDustPlume(gOrigin, blast.Radius * (isSmallBlast ? 0.65f : 0.82f), isSmallBlast ? 0.36f : 0.72f, new Color(0.72f, 0.66f, 0.60f));
        ElementalFire?.SpawnGroundScorch(new Vector3(gOrigin.X, 0.02f, gOrigin.Z), blast.Radius * (isSmallBlast ? 0.62f : 0.78f));

        if (blast.FireSplashRadius > 0.25f)
        {
            ElementalFire?.IgniteAt(gOrigin, blast.FireSplashRadius * 0.72f, 1.05f);
            if (Structural is IVoxelSandboxEngine voxel)
                voxel.IgniteVoxelsAt(gOrigin, blast.FireSplashRadius * 0.85f, 2.0f);
        }

        float trauma = Mathf.Clamp(blast.Radius / 10.5f, 0.16f, 1.0f);
        Camera?.AddTrauma(trauma);
        if (blast.Radius >= 5.0f)
            TriggerMicroHitstop(0.055f);

        Audio?.PlayBlast(gOrigin, blast.Radius);
    }

    public event Action<Vector3, float>? AntimatterTriggered;
    public event Action<Vector3, float, float, float, float>? AntimatterPullTicked;

    /// <summary>
    /// Plays one-shot camera trauma, crisp micro-hitstop, and deep blast audio when an Antimatter singularity ignites.
    /// </summary>
    public void PlayAntimatterImpactFeedback(Vector3 worldOrigin, float radiusMeters)
    {
        if (TimeRewind?.IsRewinding ?? false)
            return;

        Camera?.AddTrauma(Mathf.Clamp(radiusMeters * 0.056f, 0.16f, 0.34f));
        TriggerMicroHitstop(0.026f);
        Audio?.PlayBlast(worldOrigin, MathF.Max(2.8f, radiusMeters * 0.85f));
    }

    /// <summary>
    /// Progressive contact erasure driven live by the growing true-3D pitch-black Antimatter sphere:
    /// anything the expanding black surface touches (voxels, dynamic islands, props, dynamite, fire)
    /// is broken/erased immediately on contact with 100% lossless Time Rewind recording.
    /// </summary>
    public int StepAntimatterContactErasure(Vector3 worldOrigin, float touchRadiusMeters, bool solveConnectivity)
    {
        if ((TimeRewind?.IsRewinding ?? false) || touchRadiusMeters <= 0.05f)
            return 0;

        int totalErased = 0;
        if (Structural is IVoxelSandboxEngine voxel)
            totalErased += voxel.ApplyAntimatterAnnihilation(worldOrigin, touchRadiusMeters, solveConnectivity);

        if (Props != null)
            totalErased += Props.AnnihilatePropsInRadius(worldOrigin, touchRadiusMeters);

        ElementalFire?.ClearSphere(worldOrigin, touchRadiusMeters);
        AntimatterTriggered?.Invoke(worldOrigin, touchRadiusMeters);
        return totalErased;
    }

    /// <summary>
    /// Gravitational collapse pull driven live as the Antimatter sphere collapses inward:
    /// rips random weak/medium outer clumps and pulls non-strong voxel islands, light props, and dynamite
    /// forcefully toward the collapsing singularity while erasing anything pulled into contact with the black orb.
    /// Strong materials (Concrete, Stone, StructuralSteel, RebarSteel, Asphalt, heavy Anvils) resist suction.
    /// </summary>
    public int StepAntimatterCollapsePull(
        Vector3 worldOrigin,
        float eatRadiusMeters,
        float pullRadiusMeters,
        float pullStrength,
        float dt,
        bool detachRimNow,
        float rimInnerRadiusMeters,
        float rimOuterRadiusMeters = 0f,
        int maxRimClusters = 7,
        int randomSeed = 0)
    {
        if (TimeRewind?.IsRewinding ?? false)
            return 0;

        int affected = 0;
        if (Structural is IVoxelSandboxEngine voxel)
        {
            affected += voxel.ApplyAntimatterGravityPull(
                worldOrigin,
                eatRadiusMeters,
                pullRadiusMeters,
                pullStrength,
                dt,
                detachRimNow,
                rimInnerRadiusMeters,
                rimOuterRadiusMeters,
                maxRimClusters,
                randomSeed);
        }

        if (Props != null)
            affected += Props.ApplyAntimatterGravityPullToProps(worldOrigin, eatRadiusMeters, pullRadiusMeters, pullStrength, dt);

        AntimatterPullTicked?.Invoke(worldOrigin, eatRadiusMeters, pullRadiusMeters, pullStrength, dt);
        return affected;
    }

    /// <summary>
    /// Unified single-shot Antimatter total annihilation dispatch (instant full-radius erasure).
    /// </summary>
    public int TriggerAntimatterAnnihilation(Vector3 worldOrigin, float radiusMeters)
    {
        if (TimeRewind?.IsRewinding ?? false)
            return 0;

        int totalErased = StepAntimatterContactErasure(worldOrigin, radiusMeters, solveConnectivity: true);
        PlayAntimatterImpactFeedback(worldOrigin, radiusMeters);
        return totalErased;
    }

    public DestructionSandbox.Voxel.SandboxMapKind ActiveMap { get; private set; } = DestructionSandbox.Voxel.SandboxMapKind.StudioCity;
    public event Action<DestructionSandbox.Voxel.SandboxMapKind>? MapChanged;

    public void LoadPresetMap(DestructionSandbox.Voxel.SandboxMapKind map, bool showToast = true)
    {
        if (Structural is not IVoxelSandboxEngine voxel)
            return;

        if (IsPaused)
            SetPaused(false, showToast: false);

        ElementalFire?.ExtinguishAll();
        FluidWater?.ClearAllWater();
        Props?.ClearProps();
        TimeRewind?.ClearHistory();
        DestructionSandbox.Tools.ToolController.Instance?.ClearAllToolState();

        var layout = voxel.StampPresetMap(map);
        ActiveMap = map;

        Camera?.ResetView();
        Camera?.SetLensMode(Catalog.Atmosphere.LensMode);
        Camera?.FocusOn(
            new Vector3(layout.DefaultCameraTarget.X, layout.DefaultCameraTarget.Y, layout.DefaultCameraTarget.Z),
            layout.DefaultOrthoSize);

        MapChanged?.Invoke(map);
        Audio?.PlayUiClick(1.04f);
        if (showToast)
            StatusToastRequested?.Invoke($"Map: {layout.DisplayName} ({voxel.TotalSolidVoxels:N0} breakable voxels)");
    }

    public void QuickSaveSnapshot()
    {
        if (Structural == null) return;
        if (Structural is IVoxelSandboxEngine voxel)
        {
            Audio?.PlayUiClick(1.25f);
            string mapName = DestructionSandbox.Voxel.PresetMapBuilder.GetDisplayName(ActiveMap);
            StatusToastRequested?.Invoke($"{mapName} Ready ({voxel.TotalSolidVoxels:N0} voxels) [F9 Reset]");
            return;
        }
        _quickSnapshot = Structural.ExportToBlueprint("quick_snapshot", "arena");
        if (Props != null) _quickSnapshot.Props = Props.ExportProps();
        try
        {
            Directory.CreateDirectory(UserArenasDir);
            BlueprintIO.SaveFile(Path.Combine(UserArenasDir, "_quicksave.json"), _quickSnapshot);
        }
        catch (Exception ex)
        {
            GD.PushWarning($"QuickSave disk write skipped: {ex.Message}");
        }
        Audio?.PlayUiClick(1.25f);
        StatusToastRequested?.Invoke($"Quick Snapshot Saved ({_quickSnapshot.Pieces.Count} pieces) [F5]");
    }

    public void QuickLoadSnapshot()
    {
        if (Structural is IVoxelSandboxEngine voxel)
        {
            if (IsPaused)
                SetPaused(false, showToast: false);
            ElementalFire?.ExtinguishAll();
            FluidWater?.ClearAllWater();
            Props?.ClearProps();
            TimeRewind?.ClearHistory();
            DestructionSandbox.Tools.ToolController.Instance?.ClearAllToolState();
            var layout = voxel.StampPresetMap(ActiveMap);
            Audio?.PlayUiClick(0.88f);
            StatusToastRequested?.Invoke($"{layout.DisplayName} Restored ({voxel.TotalSolidVoxels:N0} voxels) [F9]");
            return;
        }

        if (_quickSnapshot == null)
        {
            var path = Path.Combine(UserArenasDir, "_quicksave.json");
            _quickSnapshot = BlueprintIO.LoadFile(path);
        }
        if (_quickSnapshot == null || Structural == null)
        {
            StatusToastRequested?.Invoke("No Quick Snapshot Yet (Press F5 first)");
            return;
        }

        ElementalFire?.ExtinguishAll();
        FluidWater?.ClearAllWater();
        Props?.ClearProps();
        TimeRewind?.ClearHistory();
        Structural.StampBlueprint(_quickSnapshot, new GridPos(0, 0, 0), 0, clearFirst: true);
        if (Props != null)
        {
            foreach (var p in _quickSnapshot.Props)
                Props.SpawnProp(p.Prop, new Vector3(p.Pos[0], p.Pos[1], p.Pos[2]), p.RotDeg);
        }
        Audio?.PlayUiClick(0.88f);
        StatusToastRequested?.Invoke("Quick Snapshot Restored [F9]");
    }

    public TelemetrySnapshot GetTelemetry() => new(
        Governor.RollingFps,
        Governor.RollingAvgFrameMs,
        Structural?.StaticPieceCount ?? 0,
        Structural?.ActiveShardCount ?? 0,
        Structural?.StaticRubbleCount ?? 0,
        FluidWater?.ActiveParticleCount ?? 0,
        ElementalFire?.BurningNodeCount ?? 0,
        TimeRewind?.BufferedFrameCount ?? 0,
        Governor.ActiveTier,
        Governor.IsThrottling
    );
}
