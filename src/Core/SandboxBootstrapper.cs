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
        ("DestructionSandbox.Voxel.VoxelSandboxEngine", "VoxelSandboxEngine"),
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

    // --record-video=<dir> (240f = 10.0s @ 24fps) / --record-video-long=<dir> (600f = 25.0s @ 24fps) / --record-video-godhand=<dir> (288f = 12.0s @ 24fps) / --record-video-dynamite=<dir> (240f = 10.0s @ 24fps) / --record-video-antimatter=<dir> (240f = 10.0s @ 24fps)
    private const int VideoGodHandTotalFrames = 288;
    private const int VideoDynamiteTotalFrames = 240;
    private const int VideoAntimatterTotalFrames = 240;
    private string? _recordVideoDir;
    private bool _recordingVideo;
    private bool _videoLongMode;
    private bool _videoGodHandMode;
    private bool _videoDynamiteMode;
    private bool _videoAntimatterMode;
    private bool _videoC4Mode;
    private bool _videoKeyframesOnly;
    private const int VideoC4TotalFrames = 304; // 12.67s @ 24 fps
    private int _videoTargetFrames = VideoTotalFrames;
    private int _videoFrame;
    private int _videoSavedFrames;
    private RigidBody3D? _godHandDemoBody;
    private string? _galleryDir;
    private int _galleryFrame;
    private string? _godHandVerifyDir;
    private int _godHandVerifyFrame;
    private int _godHandInitialVoxels;
    private string? _dynamiteVerifyDir;
    private int _dynamiteVerifyFrame;
    private int _dynamiteInitialVoxels;
    private string? _antimatterVerifyDir;
    private int _antimatterVerifyFrame;
    private int _antimatterInitialVoxels;
    private string? _c4VerifyDir;
    private int _c4VerifyFrame;
    private int _c4InitialVoxels;

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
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

        // 4. Stamp the All-Weapons Range, Standardized Single-Weapon Arena, Maps/Features Showcase, OR default Showcase
        string? weaponsVideoDir = ParseCliDirArg("--record-video-weapons");
        string? weaponsVerifyDir = ParseCliDirArg("--verify-weapons-shots");
        string? molotovVideoDir = ParseCliDirArg("--record-video-molotov");
        string? godHandArenaVideoDir = ParseCliDirArg("--record-video-godhand-arena");
        string? plasmaSawVideoDir = ParseCliDirArg("--record-video-plasmasaw");
        string? mapsFeaturesVideoDir = ParseCliDirArg("--record-video-maps-features");
        string? superWeaponsVideoDir = ParseCliDirArg("--record-video-superweapons");
        string? laserBombVideoDir = ParseCliDirArg("--record-video-laserbomb");
        string? shockwaveVideoDir = ParseCliDirArg("--record-video-shockwave");
        string? nukeVideoDir = ParseCliDirArg("--record-video-nuke");
        string? qgsVideoDir = ParseCliDirArg("--record-video-qgs");
        string? interactQuakeVideoDir = ParseCliDirArg("--record-video-interact-quake");
        bool isWeaponsShowcaseLaunch = !string.IsNullOrWhiteSpace(weaponsVideoDir) || !string.IsNullOrWhiteSpace(weaponsVerifyDir);
        bool isMolotovShowcaseLaunch = !isWeaponsShowcaseLaunch && !string.IsNullOrWhiteSpace(molotovVideoDir);
        bool isGodHandArenaLaunch = !isWeaponsShowcaseLaunch && !isMolotovShowcaseLaunch && !string.IsNullOrWhiteSpace(godHandArenaVideoDir);
        bool isPlasmaSawLaunch = !isWeaponsShowcaseLaunch && !isMolotovShowcaseLaunch && !isGodHandArenaLaunch && !string.IsNullOrWhiteSpace(plasmaSawVideoDir);
        bool isMapsFeaturesLaunch = !isWeaponsShowcaseLaunch && !isMolotovShowcaseLaunch && !isGodHandArenaLaunch && !isPlasmaSawLaunch && !string.IsNullOrWhiteSpace(mapsFeaturesVideoDir);
        bool isSuperWeaponsLaunch = !isWeaponsShowcaseLaunch && !isMolotovShowcaseLaunch && !isGodHandArenaLaunch && !isPlasmaSawLaunch && !isMapsFeaturesLaunch && !string.IsNullOrWhiteSpace(superWeaponsVideoDir);
        bool isLaserBombLaunch = !isWeaponsShowcaseLaunch && !isMolotovShowcaseLaunch && !isGodHandArenaLaunch && !isPlasmaSawLaunch && !isMapsFeaturesLaunch && !isSuperWeaponsLaunch && !string.IsNullOrWhiteSpace(laserBombVideoDir);
        bool isShockwaveLaunch = !isWeaponsShowcaseLaunch && !isMolotovShowcaseLaunch && !isGodHandArenaLaunch && !isPlasmaSawLaunch && !isMapsFeaturesLaunch && !isSuperWeaponsLaunch && !isLaserBombLaunch && !string.IsNullOrWhiteSpace(shockwaveVideoDir);
        bool isNukeLaunch = !isWeaponsShowcaseLaunch && !isMolotovShowcaseLaunch && !isGodHandArenaLaunch && !isPlasmaSawLaunch && !isMapsFeaturesLaunch && !isSuperWeaponsLaunch && !isLaserBombLaunch && !isShockwaveLaunch && !string.IsNullOrWhiteSpace(nukeVideoDir);
        bool isQgsLaunch = !isWeaponsShowcaseLaunch && !isMolotovShowcaseLaunch && !isGodHandArenaLaunch && !isPlasmaSawLaunch && !isMapsFeaturesLaunch && !isSuperWeaponsLaunch && !isLaserBombLaunch && !isShockwaveLaunch && !isNukeLaunch && !string.IsNullOrWhiteSpace(qgsVideoDir);
        bool isInteractQuakeLaunch = !isWeaponsShowcaseLaunch && !isMolotovShowcaseLaunch && !isGodHandArenaLaunch && !isPlasmaSawLaunch && !isMapsFeaturesLaunch && !isSuperWeaponsLaunch && !isLaserBombLaunch && !isShockwaveLaunch && !isNukeLaunch && !isQgsLaunch && !string.IsNullOrWhiteSpace(interactQuakeVideoDir);
        if (isWeaponsShowcaseLaunch)
        {
            _videoWeaponsChapter = ParseCliIntArg("--weapons-chapter", 0);
            InitializeWeaponsShowcaseArena(services);
        }
        else if (isMolotovShowcaseLaunch)
        {
            _videoMolotovChapter = ParseCliIntArg("--molotov-chapter", 0);
            InitializeSingleWeaponShowcaseArena(services, ToolKind.Molotov);
        }
        else if (isGodHandArenaLaunch)
        {
            _videoGodHandChapter = ParseCliIntArg("--godhand-chapter", 0);
            InitializeSingleWeaponShowcaseArena(services, ToolKind.GodHand);
        }
        else if (isPlasmaSawLaunch)
        {
            _videoPlasmaSawChapter = ParseCliIntArg("--plasmasaw-chapter", 0);
            InitializeSingleWeaponShowcaseArena(services, ToolKind.PlasmaSaw);
        }
        else if (isMapsFeaturesLaunch)
        {
            _videoMapsChapter = ParseCliIntArg("--maps-chapter", 0);
            InitializeMapsFeaturesShowcase(services);
        }
        else if (isSuperWeaponsLaunch)
        {
            _videoSuperWeaponsChapter = ParseCliIntArg("--superweapons-chapter", 0);
            InitializeSuperWeaponsVehiclesShowcase(services);
        }
        else if (isLaserBombLaunch)
        {
            _videoLaserBombChapter = ParseCliIntArg("--laserbomb-chapter", 0);
            InitializeSingleWeaponShowcaseArena(services, ToolKind.LaserBomb);
        }
        else if (isShockwaveLaunch)
        {
            _videoShockwaveChapter = ParseCliIntArg("--shockwave-chapter", 0);
            InitializeSingleWeaponShowcaseArena(services, ToolKind.ShockwaveGrenade);
        }
        else if (isNukeLaunch)
        {
            _videoNukeChapter = ParseCliIntArg("--nuke-chapter", 0);
            InitializeSingleWeaponShowcaseArena(services, ToolKind.Nuke);
        }
        else if (isQgsLaunch)
        {
            _videoQgsChapter = ParseCliIntArg("--qgs-chapter", 0);
            ToolKind initialTool = _videoQgsChapter switch
            {
                2 => ToolKind.GravityWell,
                3 => ToolKind.Sledgehammer,
                _ => ToolKind.Earthquake
            };
            InitializeSingleWeaponShowcaseArena(services, initialTool);
        }
        else if (isInteractQuakeLaunch)
        {
            _videoIqChapter = ParseCliIntArg("--iq-chapter", 0);
            InitializeInteractQuakeShowcase(services);
        }
        else
        {
            string? cliMap = ParseCliDirArg("--map");
            if (!string.IsNullOrWhiteSpace(cliMap) && services.Structural is IVoxelSandboxEngine)
            {
                var targetMap = cliMap.Trim().ToLowerInvariant() switch
                {
                    "forest" or "forestvalley" or "valley" => DestructionSandbox.Voxel.SandboxMapKind.ForestValley,
                    "tower" or "skyscraper" or "glass" => DestructionSandbox.Voxel.SandboxMapKind.GlassSkyscraper,
                    "castle" or "fortress" or "stone" => DestructionSandbox.Voxel.SandboxMapKind.StoneCastle,
                    _ => DestructionSandbox.Voxel.SandboxMapKind.StudioCity
                };
                services.LoadPresetMap(targetMap, showToast: false);
            }
            else
            {
                StampArchitecturalShowcase(services);
            }
        }

        // 5. Frame the 16° telephoto isometric overview cleanly & save the F9 quick-restore snapshot
        if (string.IsNullOrWhiteSpace(ParseCliDirArg("--map")) && !isMapsFeaturesLaunch)
        {
            services.Camera?.ResetView();
            services.Camera?.SetLensMode(CameraLensMode.TelephotoIsometric);
            services.Camera?.FocusOn(new Vector3(0f, 2.0f, 0f), 46.0f);
        }
        services.QuickSaveSnapshot();

        if (isWeaponsShowcaseLaunch)
        {
            _recordVideoDir = !string.IsNullOrWhiteSpace(weaponsVideoDir) ? weaponsVideoDir : weaponsVerifyDir;
            Directory.CreateDirectory(_recordVideoDir!);
            _recordingVideo = true;
            _videoWeaponsMode = true;
            _videoWeaponsKeyframesOnly = string.IsNullOrWhiteSpace(weaponsVideoDir);
            _videoTargetFrames = GetWeaponsChapterFrameCount(_videoWeaponsChapter);
            _videoFrame = 0;
            _videoSavedFrames = 0;
            services.SuppressToolHoverPreviews = true;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            ApplySoftwareCaptureRenderBoost();
            GD.Print($"[SandboxBootstrapper] All-Weapons Showcase capture armed (chapter={_videoWeaponsChapter}, {_videoTargetFrames} frames @ {VideoFps}fps, keyframesOnly={_videoWeaponsKeyframesOnly}) -> {_recordVideoDir}");
            return;
        }

        if (isMolotovShowcaseLaunch)
        {
            _recordVideoDir = molotovVideoDir;
            Directory.CreateDirectory(_recordVideoDir!);
            _recordingVideo = true;
            _videoMolotovMode = true;
            _videoTargetFrames = GetMolotovChapterFrameCount(_videoMolotovChapter);
            _videoFrame = 0;
            _videoSavedFrames = 0;
            services.SuppressToolHoverPreviews = true;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            ApplySoftwareCaptureRenderBoost();
            GD.Print($"[SandboxBootstrapper] Molotov Single-Weapon Showcase capture armed (chapter={_videoMolotovChapter}, {_videoTargetFrames} frames @ {VideoFps}fps) -> {_recordVideoDir}");
            return;
        }

        if (isGodHandArenaLaunch)
        {
            _recordVideoDir = godHandArenaVideoDir;
            Directory.CreateDirectory(_recordVideoDir!);
            _recordingVideo = true;
            _videoGodHandArenaMode = true;
            _videoTargetFrames = GetGodHandArenaChapterFrameCount(_videoGodHandChapter);
            _videoFrame = 0;
            _videoSavedFrames = 0;
            services.SuppressToolHoverPreviews = true;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            ApplySoftwareCaptureRenderBoost();
            GD.Print($"[SandboxBootstrapper] God Hand Standardized Arena Showcase capture armed (chapter={_videoGodHandChapter}, {_videoTargetFrames} frames @ {VideoFps}fps) -> {_recordVideoDir}");
            return;
        }

        if (isPlasmaSawLaunch)
        {
            _recordVideoDir = plasmaSawVideoDir;
            Directory.CreateDirectory(_recordVideoDir!);
            _recordingVideo = true;
            _videoPlasmaSawMode = true;
            _videoTargetFrames = GetPlasmaSawChapterFrameCount(_videoPlasmaSawChapter);
            _videoFrame = 0;
            _videoSavedFrames = 0;
            services.SuppressToolHoverPreviews = true;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            ApplySoftwareCaptureRenderBoost();
            GD.Print($"[SandboxBootstrapper] Plasma Saw Standardized Arena Showcase capture armed (chapter={_videoPlasmaSawChapter}, {_videoTargetFrames} frames @ {VideoFps}fps) -> {_recordVideoDir}");
            return;
        }

        if (isMapsFeaturesLaunch)
        {
            _recordVideoDir = mapsFeaturesVideoDir;
            Directory.CreateDirectory(_recordVideoDir!);
            _recordingVideo = true;
            _videoMapsFeaturesMode = true;
            _videoTargetFrames = GetMapsFeaturesChapterFrameCount(_videoMapsChapter);
            _videoFrame = 0;
            _videoSavedFrames = 0;
            services.SuppressToolHoverPreviews = true;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            ApplySoftwareCaptureRenderBoost();
            GD.Print($"[SandboxBootstrapper] Maps/Slow-Mo/Stress Showcase capture armed (chapter={_videoMapsChapter}, {_videoTargetFrames} frames @ {VideoFps}fps) -> {_recordVideoDir}");
            return;
        }

        if (isSuperWeaponsLaunch)
        {
            _recordVideoDir = superWeaponsVideoDir;
            Directory.CreateDirectory(_recordVideoDir!);
            _recordingVideo = true;
            _videoSuperWeaponsMode = true;
            _videoTargetFrames = GetSuperWeaponsChapterFrameCount(_videoSuperWeaponsChapter);
            _videoFrame = 0;
            _videoSavedFrames = 0;
            services.SuppressToolHoverPreviews = true;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            ApplySoftwareCaptureRenderBoost();
            GD.Print($"[SandboxBootstrapper] SuperWeapons & Voxel Vehicles Showcase capture armed (chapter={_videoSuperWeaponsChapter}, {_videoTargetFrames} frames @ {VideoFps}fps) -> {_recordVideoDir}");
            return;
        }

        if (isLaserBombLaunch)
        {
            _recordVideoDir = laserBombVideoDir;
            Directory.CreateDirectory(_recordVideoDir!);
            _recordingVideo = true;
            _videoLaserBombMode = true;
            _videoTargetFrames = GetLaserBombChapterFrameCount(_videoLaserBombChapter);
            _videoFrame = 0;
            _videoSavedFrames = 0;
            services.SuppressToolHoverPreviews = true;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            ApplySoftwareCaptureRenderBoost();
            GD.Print($"[SandboxBootstrapper] Laser Bomb (Red Plasma + Freeze Variants) Showcase capture armed (chapter={_videoLaserBombChapter}, {_videoTargetFrames} frames @ {VideoFps}fps) -> {_recordVideoDir}");
            return;
        }

        if (isShockwaveLaunch)
        {
            _recordVideoDir = shockwaveVideoDir;
            Directory.CreateDirectory(_recordVideoDir!);
            _recordingVideo = true;
            _videoShockwaveMode = true;
            _videoTargetFrames = GetShockwaveChapterFrameCount(_videoShockwaveChapter);
            _videoFrame = 0;
            _videoSavedFrames = 0;
            services.SuppressToolHoverPreviews = true;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            ApplySoftwareCaptureRenderBoost();
            GD.Print($"[SandboxBootstrapper] Shockwave Grenade Showcase capture armed (chapter={_videoShockwaveChapter}, {_videoTargetFrames} frames @ {VideoFps}fps) -> {_recordVideoDir}");
            return;
        }

        if (isNukeLaunch)
        {
            _recordVideoDir = nukeVideoDir;
            Directory.CreateDirectory(_recordVideoDir!);
            _recordingVideo = true;
            _videoNukeMode = true;
            _videoTargetFrames = GetNukeChapterFrameCount(_videoNukeChapter);
            _videoFrame = 0;
            _videoSavedFrames = 0;
            services.SuppressToolHoverPreviews = true;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            ApplySoftwareCaptureRenderBoost();
            GD.Print($"[SandboxBootstrapper] Tactical Nuke Showcase capture armed (chapter={_videoNukeChapter}, {_videoTargetFrames} frames @ {VideoFps}fps) -> {_recordVideoDir}");
            return;
        }

        if (isQgsLaunch)
        {
            _recordVideoDir = qgsVideoDir;
            Directory.CreateDirectory(_recordVideoDir!);
            _recordingVideo = true;
            _videoQgsMode = true;
            _videoTargetFrames = GetQgsChapterFrameCount(_videoQgsChapter);
            _videoFrame = 0;
            _videoSavedFrames = 0;
            services.SuppressToolHoverPreviews = true;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            ApplySoftwareCaptureRenderBoost();
            GD.Print($"[SandboxBootstrapper] Quake/Gravity/Sledge Showcase capture armed (chapter={_videoQgsChapter}, {_videoTargetFrames} frames @ {VideoFps}fps) -> {_recordVideoDir}");
            return;
        }

        if (isInteractQuakeLaunch)
        {
            _recordVideoDir = interactQuakeVideoDir;
            Directory.CreateDirectory(_recordVideoDir!);
            _recordingVideo = true;
            _videoInteractQuakeMode = true;
            _videoTargetFrames = GetIqChapterFrameCount(_videoIqChapter);
            _videoFrame = 0;
            _videoSavedFrames = 0;
            services.SuppressToolHoverPreviews = true;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            ApplySoftwareCaptureRenderBoost();
            GD.Print($"[SandboxBootstrapper] Interact & Ravine Showcase capture armed (chapter={_videoIqChapter}, {_videoTargetFrames} frames @ {VideoFps}fps) -> {_recordVideoDir}");
            return;
        }

        // 5a. Check for fast 5-shot WorldBox-style Antimatter Bomb visual QA (--verify-antimatter=<dir>)
        _antimatterVerifyDir = ParseCliDirArg("--verify-antimatter");
        if (!string.IsNullOrWhiteSpace(_antimatterVerifyDir))
        {
            Directory.CreateDirectory(_antimatterVerifyDir);
            _antimatterVerifyFrame = 0;
            _antimatterInitialVoxels = (services.Structural as IVoxelSandboxEngine)?.TotalSolidVoxels ?? 0;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            services.SetTool(ToolKind.AntimatterBomb);
            if (!services.HudVisible)
                services.ToggleHudVisible();
            GD.Print($"[SandboxBootstrapper] Antimatter verify armed (initial_voxels={_antimatterInitialVoxels}) -> {_antimatterVerifyDir}");
            return;
        }

        // 5a-2. Check for fast 4-shot Remote C4 visual QA (--verify-c4=<dir>)
        _c4VerifyDir = ParseCliDirArg("--verify-c4");
        if (!string.IsNullOrWhiteSpace(_c4VerifyDir))
        {
            Directory.CreateDirectory(_c4VerifyDir);
            _c4VerifyFrame = 0;
            _c4InitialVoxels = (services.Structural as IVoxelSandboxEngine)?.TotalSolidVoxels ?? 0;
            services.SuppressToolHoverPreviews = true;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            ApplySoftwareCaptureRenderBoost();
            services.SetTool(ToolKind.RemoteC4);
            if (!services.HudVisible)
                services.ToggleHudVisible();
            GD.Print($"[SandboxBootstrapper] C4 verify armed (initial_voxels={_c4InitialVoxels}) -> {_c4VerifyDir}");
            return;
        }

        // 5b. Check for fast 4-shot Throwable Dynamite visual QA (--verify-dynamite=<dir>)
        _dynamiteVerifyDir = ParseCliDirArg("--verify-dynamite");
        if (!string.IsNullOrWhiteSpace(_dynamiteVerifyDir))
        {
            Directory.CreateDirectory(_dynamiteVerifyDir);
            _dynamiteVerifyFrame = 0;
            _dynamiteInitialVoxels = (services.Structural as IVoxelSandboxEngine)?.TotalSolidVoxels ?? 0;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            services.SetTool(ToolKind.Dynamite);
            if (!services.HudVisible)
                services.ToggleHudVisible();
            GD.Print($"[SandboxBootstrapper] Dynamite verify armed (initial_voxels={_dynamiteInitialVoxels}) -> {_dynamiteVerifyDir}");
            return;
        }

        // 6. Check for fast 5-shot God Hand + Connected Glass Cascade verification (--verify-godhand-glass=<dir>)
        _godHandVerifyDir = ParseCliDirArg("--verify-godhand-glass");
        if (!string.IsNullOrWhiteSpace(_godHandVerifyDir))
        {
            Directory.CreateDirectory(_godHandVerifyDir);
            _godHandVerifyFrame = 0;
            _godHandInitialVoxels = (services.Structural as IVoxelSandboxEngine)?.TotalSolidVoxels ?? 0;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            services.SetTool(ToolKind.GodHand);
            if (!services.HudVisible)
                services.ToggleHudVisible();
            GD.Print($"[SandboxBootstrapper] God Hand + Connected Glass verify armed (initial_voxels={_godHandInitialVoxels}) -> {_godHandVerifyDir}");
            return;
        }

        // 7. Check for fast 4-shot visual report gallery capture (--capture-gallery=<dir>)
        _galleryDir = ParseCliDirArg("--capture-gallery");
        if (!string.IsNullOrWhiteSpace(_galleryDir))
        {
            Directory.CreateDirectory(_galleryDir);
            _galleryFrame = 0;
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            services.SetTool(ToolKind.WaterTool);
            if (!services.HudVisible)
                services.ToggleHudVisible();
            GD.Print($"[SandboxBootstrapper] Report gallery capture armed -> {_galleryDir}");
            return;
        }

        // 8. Check for CLI cinema video capture (--record-video-c4=<dir> / --record-video-antimatter=<dir> / --record-video-dynamite=<dir> / --record-video-godhand=<dir> / --record-video-long=<dir> / --verify-voxel-shots=<dir> / --record-video=<dir>)
        string? c4VideoDir = ParseCliDirArg("--record-video-c4");
        string? antimatterVideoDir = ParseCliDirArg("--record-video-antimatter");
        string? dynamiteVideoDir = ParseCliDirArg("--record-video-dynamite");
        string? godHandVideoDir = ParseCliDirArg("--record-video-godhand");
        string? longDir = ParseCliDirArg("--record-video-long");
        string? voxelShotsDir = ParseCliDirArg("--verify-voxel-shots");
        _recordVideoDir = !string.IsNullOrWhiteSpace(c4VideoDir)
            ? c4VideoDir
            : (!string.IsNullOrWhiteSpace(antimatterVideoDir)
                ? antimatterVideoDir
                : (!string.IsNullOrWhiteSpace(dynamiteVideoDir)
                    ? dynamiteVideoDir
                    : (!string.IsNullOrWhiteSpace(godHandVideoDir)
                        ? godHandVideoDir
                        : (!string.IsNullOrWhiteSpace(longDir)
                            ? longDir
                            : (!string.IsNullOrWhiteSpace(voxelShotsDir) ? voxelShotsDir : ParseCliDirArg("--record-video"))))));
        if (!string.IsNullOrWhiteSpace(_recordVideoDir))
        {
            Directory.CreateDirectory(_recordVideoDir);
            _recordingVideo = true;
            _videoC4Mode = !string.IsNullOrWhiteSpace(c4VideoDir);
            _videoAntimatterMode = !_videoC4Mode && !string.IsNullOrWhiteSpace(antimatterVideoDir);
            _videoDynamiteMode = !_videoC4Mode && !_videoAntimatterMode && !string.IsNullOrWhiteSpace(dynamiteVideoDir);
            _videoGodHandMode = !_videoC4Mode && !_videoAntimatterMode && !_videoDynamiteMode && !string.IsNullOrWhiteSpace(godHandVideoDir);
            _videoKeyframesOnly = !_videoC4Mode && !_videoAntimatterMode && !_videoDynamiteMode && !_videoGodHandMode && !string.IsNullOrWhiteSpace(voxelShotsDir) && string.IsNullOrWhiteSpace(longDir);
            _videoLongMode = !_videoC4Mode && !_videoAntimatterMode && !_videoDynamiteMode && !_videoGodHandMode && (!string.IsNullOrWhiteSpace(longDir) || _videoKeyframesOnly);
            _videoTargetFrames = _videoC4Mode
                ? VideoC4TotalFrames
                : (_videoAntimatterMode
                    ? VideoAntimatterTotalFrames
                    : (_videoDynamiteMode
                        ? VideoDynamiteTotalFrames
                        : (_videoGodHandMode
                            ? VideoGodHandTotalFrames
                            : (_videoLongMode ? VideoLongTotalFrames : VideoTotalFrames))));
            _videoFrame = 0;
            _videoSavedFrames = 0;
            _godHandDemoBody = null;
            if (_videoC4Mode)
            {
                services.SetTool(ToolKind.RemoteC4);
                services.SuppressToolHoverPreviews = true;
                if (!services.HudVisible)
                    services.ToggleHudVisible();
                BuildWeaponsShowcaseBanner();
            }
            else if (_videoAntimatterMode)
                services.SetTool(ToolKind.AntimatterBomb);
            else if (_videoDynamiteMode)
                services.SetTool(ToolKind.Dynamite);
            else if (_videoGodHandMode)
                services.SetTool(ToolKind.GodHand);
            // Clean cinema presentation without HUD clutter during legacy video captures
            if (!_videoC4Mode && services.HudVisible)
                services.ToggleHudVisible();
            services.Governor.AutoGovernorEnabled = false;
            services.ApplyQualityTier(QualityTier.High);
            if (_videoC4Mode)
                ApplySoftwareCaptureRenderBoost();
            GD.Print($"[SandboxBootstrapper] Cinema video capture armed ({_videoTargetFrames} frames @ {VideoFps}fps, c4={_videoC4Mode}, antimatter={_videoAntimatterMode}, dynamite={_videoDynamiteMode}, godhand={_videoGodHandMode}, long={_videoLongMode}, keyframesOnly={_videoKeyframesOnly}) -> {_recordVideoDir}");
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
        if (!string.IsNullOrWhiteSpace(_antimatterVerifyDir))
        {
            StepAntimatterVerify();
            return;
        }

        if (!string.IsNullOrWhiteSpace(_c4VerifyDir))
        {
            StepC4Verify();
            return;
        }

        if (!string.IsNullOrWhiteSpace(_dynamiteVerifyDir))
        {
            StepDynamiteVerify();
            return;
        }

        if (!string.IsNullOrWhiteSpace(_godHandVerifyDir))
        {
            StepGodHandGlassVerify();
            return;
        }

        if (!string.IsNullOrWhiteSpace(_galleryDir))
        {
            StepGalleryCapture();
            return;
        }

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
                SsaoEnabled = false,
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
                DirectionalShadowMode = DirectionalLight3D.ShadowMode.Parallel2Splits,
                DirectionalShadowMaxDistance = 240.0f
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
                    // SandboxBootstrapper runs ProcessMode=Always (for camera/HUD/capture); mark simulation
                    // engines explicitly Pausable so Freeze Time halts 100% of physics, fire, smoke, water & props!
                    if (nodeName is "VoxelSandboxEngine" or "ElementalFireEngine" or "GpuWaterEngine" or "PropManager" or "TimeRewindEngine")
                        instance.ProcessMode = ProcessModeEnum.Pausable;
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

        if (structural is IVoxelSandboxEngine voxelEngine)
        {
            voxelEngine.StampVoxelShowcaseCity();
            _initialPieces = voxelEngine.TotalSolidVoxels;
            _initialProps = services.Props?.ExportProps().Count ?? 0;
            GD.Print($"[SandboxBootstrapper] Stamped Teardown-Style Micro-Voxel City: {_initialPieces:N0} voxels across 4 buildings, {_initialProps} starter barrels.");
            return;
        }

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

        if (_videoWeaponsMode)
        {
            StepWeaponsShowcaseTimeline(services, f);
        }
        else if (_videoMolotovMode)
        {
            StepMolotovVideoTimeline(services, f);
        }
        else if (_videoGodHandArenaMode)
        {
            StepGodHandArenaVideoTimeline(services, f);
        }
        else if (_videoPlasmaSawMode)
        {
            StepPlasmaSawVideoTimeline(services, f);
        }
        else if (_videoMapsFeaturesMode)
        {
            StepMapsFeaturesVideoTimeline(services, f);
        }
        else if (_videoSuperWeaponsMode)
        {
            StepSuperWeaponsVideoTimeline(services, f);
        }
        else if (_videoLaserBombMode)
        {
            StepLaserBombVideoTimeline(services, f);
        }
        else if (_videoShockwaveMode)
        {
            StepShockwaveVideoTimeline(services, f);
        }
        else if (_videoNukeMode)
        {
            StepNukeVideoTimeline(services, f);
        }
        else if (_videoQgsMode)
        {
            StepQgsVideoTimeline(services, f);
        }
        else if (_videoInteractQuakeMode)
        {
            StepInteractQuakeVideoTimeline(services, f);
        }
        else if (_videoC4Mode)
        {
            StepC4VideoTimeline(services, f);
        }
        else if (_videoAntimatterMode)
        {
            StepAntimatterVideoTimeline(services, f);
        }
        else if (_videoDynamiteMode)
        {
            StepDynamiteVideoTimeline(services, f);
        }
        else if (_videoGodHandMode)
        {
            StepGodHandGlassVideoTimeline(services, f);
        }
        else if (_videoLongMode)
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
                services.Structural?.ApplyDamageToDebrisAt(new Vector3(2.0f, 0.6f, 0.5f), 5.8f, 160f, 95f, allowInstantPulverize: false);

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

        if (_videoKeyframesOnly)
        {
            if (f == 0)
            {
                services.SetTool(ToolKind.MetalAnvil);
                if (!services.HudVisible)
                    services.ToggleHudVisible();
            }
            else if (f == 3 && services.HudVisible)
            {
                services.ToggleHudVisible();
            }
        }

        // Capture frame_0000.jpg .. frame_{N-1}.jpg at JPG quality 0.92 (or key beats in --verify-*-shots mode)
        bool shouldCaptureFrame = _videoWeaponsMode
            ? (!_videoWeaponsKeyframesOnly || IsWeaponsShowcaseKeyframe(f))
            : (!_videoKeyframesOnly
                || f == 2 || f == 74 || f == 106 || f == 118 || f == 172 || f == 206 || f == 224 || f == 282 || f == 320 || f == 356 || f == 394 || f == 598);
        if (shouldCaptureFrame)
        {
            Image? img = CaptureRawViewportImage();
            if (img != null)
            {
                string framePath = Path.Combine(_recordVideoDir, $"frame_{f:D4}.jpg");
                if (img.SaveJpg(framePath, 0.92f) == Error.Ok)
                    _videoSavedFrames++;
            }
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
            string voxelExtra = services.Structural is IVoxelSandboxEngine vx
                ? $", voxels={vx.TotalSolidVoxels}, islands={vx.ActiveVoxelIslandCount}, whole_bricks={vx.WholeBricksPoppedCount}, brick_fractures={vx.InternalBrickFracturesCount}, anvil_punches={vx.AnvilPenetrationsCount}, burning={vx.BurningVoxelCount}"
                : string.Empty;
            GD.Print($"[VIDEO_CAPTURE_DONE] frames={_videoFrame}, saved={_videoSavedFrames}, fps={VideoFps}, long={_videoLongMode}, peak_pulverized={_peakPulverizedCount}, static={services.Structural?.StaticPieceCount ?? 0}, water={services.FluidWater?.ActiveParticleCount ?? 0}{voxelExtra}");
            GetTree().Quit(0);
        }
    }

    private void StepGalleryCapture()
    {
        var services = SandboxServices.Instance;
        if (services == null || string.IsNullOrWhiteSpace(_galleryDir))
        {
            _galleryDir = null;
            return;
        }

        int f = _galleryFrame;
        if (f == 0)
        {
            SetCinemaCamera(services, new Vector3(-0.8f, 2.8f, -1.2f), 43.0f, 44.0f, -34.0f);
            services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
            services.SetTool(ToolKind.WaterTool);
            if (!services.HudVisible)
                services.ToggleHudVisible();
        }
        else if (f == 4)
        {
            SaveGalleryFrame("gallery_01_daylight_hud.jpg");
            if (services.HudVisible)
                services.ToggleHudVisible();
            services.ApplyLightingPreset(LightingPresetKind.GoldenHourCinematic);
            SetCinemaCamera(services, new Vector3(-2.0f, 3.2f, -1.5f), 41.0f, 36.0f, -30.5f);
        }
        else if (f == 9)
        {
            SaveGalleryFrame("gallery_02_golden_hour.jpg");
            services.ApplyLightingPreset(LightingPresetKind.DarkHolodeck);
            SetCinemaCamera(services, new Vector3(-1.2f, 2.6f, -1.0f), 45.0f, 52.0f, -34.5f);
        }
        else if (f == 14)
        {
            SaveGalleryFrame("gallery_03_dark_holodeck.jpg");
            services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
            SetCinemaCamera(services, new Vector3(-3.5f, 3.5f, -3.0f), 39.0f, 42.0f, -33.0f);
            services.Structural?.UpdateStressOverlay(true);
        }
        else if (f == 19)
        {
            SaveGalleryFrame("gallery_04_stress_overlay.jpg");
            services.Structural?.UpdateStressOverlay(false);
            GD.Print($"[GALLERY_CAPTURE_DONE] dir={_galleryDir}");
            _galleryDir = null;
            GetTree().Quit(0);
            return;
        }

        _galleryFrame++;
    }

    private void SaveGalleryFrame(string fileName)
    {
        if (string.IsNullOrWhiteSpace(_galleryDir)) return;
        Image? img = CaptureRawViewportImage();
        if (img != null)
            img.SaveJpg(Path.Combine(_galleryDir, fileName), 0.94f);
    }

    private void StepAntimatterVerify()
    {
        var services = SandboxServices.Instance;
        if (services == null || string.IsNullOrWhiteSpace(_antimatterVerifyDir))
        {
            _antimatterVerifyDir = null;
            return;
        }

        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        DestructionSandbox.Tools.AntimatterTool? antimatter = DestructionSandbox.Tools.ToolController.Instance?.Antimatter;
        int f = _antimatterVerifyFrame;

        if (f == 0)
        {
            SetCinemaCamera(services, new Vector3(-0.8f, 2.8f, -1.2f), 43.0f, 44.0f, -34.0f);
            services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
            services.SetTool(ToolKind.AntimatterBomb);
            if (!services.HudVisible)
                services.ToggleHudVisible();
        }
        else if (f == 4)
        {
            // Shot 1: Overview HUD with [7] Antimatter active on single-row Tools dock
            SaveVerifyShot(_antimatterVerifyDir, "01_hud_antimatter_active.jpg");
            if (services.HudVisible)
                services.ToggleHudVisible();
            // Frame Brick Warehouse corner + red explosive barrels cleanly so we verify silent barrel + brick erasure!
            SetCinemaCamera(services, new Vector3(13.8f, 2.8f, 5.8f), 14.5f, 46.0f, -26.0f);
            antimatter?.SetScriptedAimPreview(new Vector3(13.6f, 3.6f, 6.4f), Vector3.Up);
        }
        else if (f == 8)
        {
            // Drop WorldBox-style Antimatter Bomb straight onto Brick Warehouse corner + barrels
            antimatter?.ClearScriptedAimPreview();
            antimatter?.DropAntimatterBombAt(new Vector3(13.6f, 3.6f, 6.4f), DestructionSandbox.Tools.AntimatterMath.DefaultRadiusMeters);
        }
        else if (f == 22)
        {
            // Shot 2: Falling obsidian-violet warhead right above warehouse roof
            SaveVerifyShot(_antimatterVerifyDir, "02_antimatter_bomb_dropping.jpg");
        }
        else if (f == 28)
        {
            // Shot 2b: Smallish starting black orb immediately breaking only the roof/skylight it touches!
            SaveVerifyShot(_antimatterVerifyDir, "02b_small_start_contact.jpg");
            GD.Print($"[ANTIMATTER_VERIFY] small_start voxels={voxel?.TotalSolidVoxels ?? 0}, erased={_antimatterInitialVoxels - (voxel?.TotalSolidVoxels ?? 0)}, islands={voxel?.ActiveVoxelIslandCount ?? 0}");
        }
        else if (f == 34)
        {
            // Shot 3: Peak full-coverage 3D black sphere + branched purple-white lightning covering the entire void!
            SaveVerifyShot(_antimatterVerifyDir, "03_full_coverage_peak.jpg");
            GD.Print($"[ANTIMATTER_VERIFY] peak_vortex voxels={voxel?.TotalSolidVoxels ?? 0}, erased={_antimatterInitialVoxels - (voxel?.TotalSolidVoxels ?? 0)}, burning={voxel?.BurningVoxelCount ?? 0}, islands={voxel?.ActiveVoxelIslandCount ?? 0}");
        }
        else if (f == 46)
        {
            // Shot 3b: Half-shrunk collapsing black sphere visibly pulling rim bricks & outer red barrel inward!
            SaveVerifyShot(_antimatterVerifyDir, "03b_collapse_pull_inward.jpg");
            GD.Print($"[ANTIMATTER_VERIFY] collapse_pull voxels={voxel?.TotalSolidVoxels ?? 0}, erased={_antimatterInitialVoxels - (voxel?.TotalSolidVoxels ?? 0)}, islands={voxel?.ActiveVoxelIslandCount ?? 0}");
        }
        else if (f == 58)
        {
            // Shot 4: Vortex collapsed — clean void with pulled rim chunks & barrels tumbled inward (0 fire, 0 smoke!)
            SaveVerifyShot(_antimatterVerifyDir, "04_post_collapse_void.jpg");
            GD.Print($"[ANTIMATTER_VERIFY] post_void voxels={voxel?.TotalSolidVoxels ?? 0}, erased={_antimatterInitialVoxels - (voxel?.TotalSolidVoxels ?? 0)}, burning={voxel?.BurningVoxelCount ?? 0}, islands={voxel?.ActiveVoxelIslandCount ?? 0}");

            // Rewind completely back to t=0 to verify 100% lossless restoration (voxels + barrels + islands!)
            if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                rw.RewindSpeedMultiplier = 4.4f;
            services.TimeRewind?.SetRewindHeld(true);
            SetCinemaCamera(services, new Vector3(-0.8f, 2.8f, -1.2f), 43.0f, 44.0f, -34.0f);
            if (!services.HudVisible)
                services.ToggleHudVisible();
        }
        else if (f == 82)
        {
            services.TimeRewind?.SetRewindHeld(false);
            if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                rw.RewindSpeedMultiplier = 1.8f;
        }
        else if (f == 85)
        {
            SaveVerifyShot(_antimatterVerifyDir, "05_antimatter_rewind_restored.jpg");
            int finalVoxels = voxel?.TotalSolidVoxels ?? 0;
            GD.Print($"[ANTIMATTER_VERIFY_DONE] initial_voxels={_antimatterInitialVoxels}, final_voxels={finalVoxels}, delta={finalVoxels - _antimatterInitialVoxels}, burning={voxel?.BurningVoxelCount ?? 0}, islands={voxel?.ActiveVoxelIslandCount ?? 0}");
            _antimatterVerifyDir = null;
            GetTree().Quit(0);
            return;
        }

        _antimatterVerifyFrame++;
    }

    private void StepC4Verify()
    {
        var services = SandboxServices.Instance;
        if (services == null || string.IsNullOrWhiteSpace(_c4VerifyDir))
        {
            _c4VerifyDir = null;
            return;
        }

        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        DestructionSandbox.Tools.C4Tool? c4 = DestructionSandbox.Tools.ToolController.Instance?.C4;
        DestructionSandbox.Tools.AnvilTool? anvil = DestructionSandbox.Tools.ToolController.Instance?.Anvil;
        int f = _c4VerifyFrame;

        if (f == 0)
        {
            SetCinemaCamera(services, new Vector3(11.8f, 2.3f, 5.4f), 14.5f, 44.0f, -26.0f);
            services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
            services.SetTool(ToolKind.RemoteC4);
            if (!services.HudVisible)
                services.ToggleHudVisible();

            if (c4 != null)
            {
                // Verify hard 15-charge simultaneous placement cap in live C4Tool
                int placed = 0;
                for (int i = 0; i < 15; i++)
                {
                    if (c4.TryPlaceC4AtWorld(new Vector3(-16f + i * 0.6f, 0.02f, 16f), Vector3.Up) != null)
                        placed++;
                }
                bool blocked16th = c4.TryPlaceC4AtWorld(new Vector3(-6f, 0.02f, 16f), Vector3.Up) == null;
                int capArmed = c4.ArmedCount;
                GD.Print($"[C4_VERIFY] cap_check placed={placed}, armed={capArmed}, blocked_16th={blocked16th}");

                c4.ClearAllCharges();

                // Plant 3 clean demo charges: East brick wall, South brick wall, and Warehouse roof (for Anvil force hit!)
                c4.TryPlaceC4AtWorld(new Vector3(14.62f, 1.85f, 5.55f), Vector3.Right);
                c4.TryPlaceC4AtWorld(new Vector3(11.80f, 1.85f, 8.62f), Vector3.Back);
                c4.TryPlaceC4AtWorld(new Vector3(10.80f, 4.88f, 5.20f), Vector3.Up);
            }
        }
        else if (f == 8)
        {
            // Shot 1: [8] C4 active in HUD with live 3/15 · RMB badge & 3 blinking C4 charges stuck to Warehouse
            SaveVerifyShot(_c4VerifyDir, "01_hud_c4_placed_3of15.jpg");
            GD.Print($"[C4_VERIFY] placed_shot armed={c4?.ArmedCount ?? 0}, voxels={voxel?.TotalSolidVoxels ?? 0}");

            // Drop a 3.5t Metal Anvil directly onto the rooftop C4 to verify physical force detonation!
            anvil?.DropAnvilAt(new Vector3(10.80f, 4.88f, 5.20f), 3500f);
        }
        else if (f == 64)
        {
            // Shot 2: After 3.5t Anvil falls 17m and physically slams rooftop C4 -> force-detonates automatically!
            SaveVerifyShot(_c4VerifyDir, "02_c4_anvil_force_detonation.jpg");
            GD.Print($"[C4_VERIFY] after_anvil_force armed_remaining={c4?.ArmedCount ?? 0}, voxels={voxel?.TotalSolidVoxels ?? 0}, delta={_c4InitialVoxels - (voxel?.TotalSolidVoxels ?? 0)}");

            // Now detonate all remaining planted wall C4 charges (equivalent to Right-Click)!
            int rmbDet = c4?.DetonateAll() ?? 0;
            GD.Print($"[C4_VERIFY] rmb_detonate triggered={rmbDet}");
        }
        else if (f == 96)
        {
            // Shot 3: Crisp aftermath of massive 2x-TNT C4 breach tearing open the Brick Warehouse walls!
            SaveVerifyShot(_c4VerifyDir, "03_c4_rmb_2x_tnt_breach.jpg");
            GD.Print($"[C4_VERIFY] post_rmb_boom armed={c4?.ArmedCount ?? 0}, voxels={voxel?.TotalSolidVoxels ?? 0}, delta={_c4InitialVoxels - (voxel?.TotalSolidVoxels ?? 0)}, islands={voxel?.ActiveVoxelIslandCount ?? 0}");

            // Engage continuous Time Rewind back to t=0
            if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                rw.RewindSpeedMultiplier = 4.6f;
            services.TimeRewind?.SetRewindHeld(true);
        }
        else if (f == 128)
        {
            services.TimeRewind?.SetRewindHeld(false);
            if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                rw.RewindSpeedMultiplier = 1.8f;
        }
        else if (f == 131)
        {
            // Shot 4: Lossless 15s Time Rewind restored 100% of voxels
            SaveVerifyShot(_c4VerifyDir, "04_c4_rewind_restored.jpg");
            int finalVoxels = voxel?.TotalSolidVoxels ?? 0;
            GD.Print($"[C4_VERIFY_DONE] initial_voxels={_c4InitialVoxels}, final_voxels={finalVoxels}, delta={finalVoxels - _c4InitialVoxels}, armed={c4?.ArmedCount ?? 0}, islands={voxel?.ActiveVoxelIslandCount ?? 0}");
            _c4VerifyDir = null;
            GetTree().Quit(0);
            return;
        }

        _c4VerifyFrame++;
    }

    private void StepDynamiteVerify()
    {
        var services = SandboxServices.Instance;
        if (services == null || string.IsNullOrWhiteSpace(_dynamiteVerifyDir))
        {
            _dynamiteVerifyDir = null;
            return;
        }

        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        DestructionSandbox.Tools.DynamiteTool? dynamite = DestructionSandbox.Tools.ToolController.Instance?.Dynamite;
        int f = _dynamiteVerifyFrame;

        if (f == 0)
        {
            SetCinemaCamera(services, new Vector3(-0.8f, 2.8f, -1.2f), 43.0f, 44.0f, -34.0f);
            services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
            services.SetTool(ToolKind.Dynamite);
            if (!services.HudVisible)
                services.ToggleHudVisible();
        }
        else if (f == 4)
        {
            // Shot 1: Overview HUD with [6] Dynamite active
            SaveVerifyShot(_dynamiteVerifyDir, "01_hud_dynamite_active.jpg");
            if (services.HudVisible)
                services.ToggleHudVisible();
            SetCinemaCamera(services, new Vector3(14.9f, 1.9f, 5.4f), 8.2f, 48.0f, -22.0f);
        }
        else if (f == 6)
        {
            // Throw #1: close lob right to the East brick wall base -> bounces & sizzles with 2.0s fuse!
            dynamite?.ThrowDynamite(
                origin: new Vector3(17.8f, 3.0f, 7.6f),
                target: new Vector3(14.75f, 0.45f, 5.95f),
                shortLob: true);
        }
        else if (f == 12)
        {
            // Throw #2: dynamic mid-air throw arcing toward East brick wall & window!
            dynamite?.ThrowDynamite(
                origin: new Vector3(19.2f, 3.9f, 7.2f),
                target: new Vector3(14.55f, 1.95f, 4.85f),
                shortLob: false);
        }
        else if (f == 18)
        {
            // Shot 2: Close-up showing tumbling red 3-stick dynamite bundles with burning sparking fuses & smoke wisps
            SaveVerifyShot(_dynamiteVerifyDir, "02_dynamite_arc_and_fuse.jpg");
            GD.Print($"[DYNAMITE_VERIFY] mid_fuse active_sticks={dynamite?.ActiveDynamiteCount ?? 0}, voxels={voxel?.TotalSolidVoxels ?? 0}");
        }
        else if (f == 58)
        {
            // Shot 3: ~2.17s post-throw — right after 2.0s fuse detonates in a crisp compact breach + glass cascade!
            SaveVerifyShot(_dynamiteVerifyDir, "03_dynamite_boom_breach.jpg");
            GD.Print($"[DYNAMITE_VERIFY] post_boom voxels={voxel?.TotalSolidVoxels ?? 0}, delta={_dynamiteInitialVoxels - (voxel?.TotalSolidVoxels ?? 0)}, glass_cascade={voxel?.GlassCascadeShattersCount ?? 0}, islands={voxel?.ActiveVoxelIslandCount ?? 0}, active_sticks={dynamite?.ActiveDynamiteCount ?? 0}");

            // Engage continuous Time Rewind back to t=0
            if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                rw.RewindSpeedMultiplier = 3.8f;
            services.TimeRewind?.SetRewindHeld(true);
            SetCinemaCamera(services, new Vector3(-0.8f, 2.8f, -1.2f), 43.0f, 44.0f, -34.0f);
            if (!services.HudVisible)
                services.ToggleHudVisible();
        }
        else if (f == 82)
        {
            services.TimeRewind?.SetRewindHeld(false);
            if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                rw.RewindSpeedMultiplier = 1.8f;
        }
        else if (f == 85)
        {
            // Shot 4: Lossless Time Rewind fully restored (exact voxel match, 0 active sticks, 0 islands)
            SaveVerifyShot(_dynamiteVerifyDir, "04_dynamite_rewind_restored.jpg");
            int finalVoxels = voxel?.TotalSolidVoxels ?? 0;
            GD.Print($"[DYNAMITE_VERIFY_DONE] initial_voxels={_dynamiteInitialVoxels}, final_voxels={finalVoxels}, delta={finalVoxels - _dynamiteInitialVoxels}, active_sticks={dynamite?.ActiveDynamiteCount ?? 0}, islands={voxel?.ActiveVoxelIslandCount ?? 0}");
            _dynamiteVerifyDir = null;
            GetTree().Quit(0);
            return;
        }

        _dynamiteVerifyFrame++;
    }

    private void StepGodHandGlassVerify()
    {
        var services = SandboxServices.Instance;
        if (services == null || string.IsNullOrWhiteSpace(_godHandVerifyDir))
        {
            _godHandVerifyDir = null;
            return;
        }

        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        int f = _godHandVerifyFrame;

        if (f == 0)
        {
            SetCinemaCamera(services, new Vector3(-0.8f, 2.8f, -1.2f), 43.0f, 44.0f, -34.0f);
            services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
            services.SetTool(ToolKind.GodHand);
            if (!services.HudVisible)
                services.ToggleHudVisible();
        }
        else if (f == 4)
        {
            // Shot 1: Overview HUD with [5] God Hand active
            SaveVerifyShot(_godHandVerifyDir, "01_hud_godhand_active.jpg");
            if (services.HudVisible)
                services.ToggleHudVisible();
            // Frame Office Tower front (+Z) curtain-wall facade showing both Floor 2 bays + Floor 3/4 above
            SetCinemaCamera(services, new Vector3(-14.6f, 4.8f, -2.8f), 11.8f, 16.0f, -16.0f);
        }
        else if (f == 6)
        {
            // Poke/rip the far-left glass pane of Floor 2 front-left bay -> triggers 6-pane left-to-right domino ripple!
            voxel?.RipVoxelClusterAt(
                new Vector3(-17.45f, 4.05f, -2.69f),
                Vector3.Back,
                new Vector3(0.5f, 1.4f, 6.8f),
                radiusMeters: 0.42f);
        }
        else if (f == 8)
        {
            // Shot 2a: ~0.083s mid-ripple (shards bursting outward while downstream panes telegraph stress)
            SaveVerifyShot(_godHandVerifyDir, "02a_glass_cascade_mid_ripple.jpg");
            GD.Print($"[GODHAND_VERIFY] mid_ripple voxels={voxel?.TotalSolidVoxels ?? 0}, glass_cascade={voxel?.GlassCascadeShattersCount ?? 0}, islands={voxel?.ActiveVoxelIslandCount ?? 0}");
        }
        else if (f == 20)
        {
            // Shot 2b: ~0.58s post-ripple (entire 6-pane bay cleanly cleared & shards falling, adjacent concrete-separated bay & Floors 3-4 intact!)
            SaveVerifyShot(_godHandVerifyDir, "02b_glass_bay_cleared.jpg");
            GD.Print($"[GODHAND_VERIFY] post_ripple voxels={voxel?.TotalSolidVoxels ?? 0}, glass_cascade={voxel?.GlassCascadeShattersCount ?? 0}, islands={voxel?.ActiveVoxelIslandCount ?? 0}");

            // Pivot to sunlit East brick wall of Brick Warehouse (clear of barrels -> zero fire!)
            SetCinemaCamera(services, new Vector3(13.2f, 2.2f, 4.6f), 12.2f, 58.0f, -22.0f);
        }
        else if (f == 22)
        {
            // Tension-rip a cohesive brick chunk from the sunlit East brick pilaster/wall (between left & middle windows)
            RigidBody3D? ripped = voxel?.RipVoxelClusterAt(
                new Vector3(14.32f, 2.15f, 5.95f),
                Vector3.Right,
                new Vector3(8.5f, 3.2f, 1.2f),
                radiusMeters: 1.05f);
            GD.Print($"[GODHAND_VERIFY] wall_rip_body={(ripped != null ? ripped.Name : "null")}, mass={(ripped?.Mass ?? 0f):F0}kg");

            // Deliver Right-Click empty-handed Telekinetic Shockwave Punch into East brick wall & north window (zero fire!)
            DestructionSandbox.Tools.ToolController.Instance?.GodHand.DeliverTelekineticShockwavePunchAtWorld(
                new Vector3(14.32f, 2.05f, 3.15f),
                Vector3.Right,
                new Vector3(-1.0f, -0.08f, 0.0f));
        }
        else if (f == 30)
        {
            // Shot 3: ~0.33s post-rip/punch — ripped brick chunk airborne in sunlit yard + gaping brick punch crater (zero fire!)
            SaveVerifyShot(_godHandVerifyDir, "03_godhand_rip_and_punch.jpg");
            GD.Print($"[GODHAND_VERIFY] after_rip_and_punch voxels={voxel?.TotalSolidVoxels ?? 0}, islands={voxel?.ActiveVoxelIslandCount ?? 0}, burning={voxel?.BurningVoxelCount ?? 0}");

            // Engage continuous Time Rewind back to t=0
            if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                rw.RewindSpeedMultiplier = 2.8f;
            services.TimeRewind?.SetRewindHeld(true);
            SetCinemaCamera(services, new Vector3(-0.8f, 2.8f, -1.2f), 43.0f, 44.0f, -34.0f);
            if (!services.HudVisible)
                services.ToggleHudVisible();
        }
        else if (f == 50)
        {
            services.TimeRewind?.SetRewindHeld(false);
            if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                rw.RewindSpeedMultiplier = 1.8f;
        }
        else if (f == 53)
        {
            // Shot 4: Lossless Time Rewind fully restored (exact voxel match!)
            SaveVerifyShot(_godHandVerifyDir, "04_rewind_restored.jpg");
            int finalVoxels = voxel?.TotalSolidVoxels ?? 0;
            GD.Print($"[GODHAND_GLASS_VERIFY_DONE] initial_voxels={_godHandInitialVoxels}, final_voxels={finalVoxels}, delta={finalVoxels - _godHandInitialVoxels}, glass_cascade_total={voxel?.GlassCascadeShattersCount ?? 0}, islands={voxel?.ActiveVoxelIslandCount ?? 0}, burning={voxel?.BurningVoxelCount ?? 0}");
            _godHandVerifyDir = null;
            GetTree().Quit(0);
            return;
        }

        _godHandVerifyFrame++;
    }

    private void SaveVerifyShot(string dir, string fileName)
    {
        Image? img = CaptureRawViewportImage();
        if (img != null)
            img.SaveJpg(Path.Combine(dir, fileName), 0.94f);
    }

    /// <summary>
    /// Focused 12.0s (288 frames @ 24fps, 1.0x real-time) dedicated showcase for God Hand &amp; Connected Glass Ripple Cascade:
    ///   Beat 1 (0..67,   0.00-2.79s): Office Tower curtain wall — left-to-right &amp; right-to-left 6-pane glass ripples stopping strictly at concrete columns/slabs
    ///   Beat 2 (68..159, 2.83-6.63s): Brick Warehouse — live Cyan-&gt;Amber-&gt;Red Tension Tether rip, telekinetic carry &amp; ground guide, then wall/window slam
    ///   Beat 3 (160..227,6.67-9.46s): Zero-fire Right-Click Telekinetic Shockwave Punch crater + Office Tower 3x3 rooftop skylight 9-pane cascade
    ///   Beat 4 (228..287,9.50-12.00s): Fast lossless Time Rewind back to intact 113,596/113,596 voxels with [5] God Hand HUD
    /// </summary>
    private void StepGodHandGlassVideoTimeline(SandboxServices services, int f)
    {
        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        DestructionSandbox.Tools.GodHandTool? godHand = DestructionSandbox.Tools.ToolController.Instance?.GodHand;

        // Beat 1 (0..67, 2.8s): Office Tower curtain wall — dual opposite 6-pane connected glass ripple cascades!
        if (f <= 67)
        {
            if (f == 10)
            {
                Vector3 hitPos = new(-17.45f, 4.05f, -2.69f);
                godHand?.SpawnGlassStrikeFlash(hitPos);
                voxel?.RipVoxelClusterAt(hitPos, Vector3.Back, new Vector3(0.6f, 1.5f, 7.2f), radiusMeters: 0.42f);
                services.Camera?.AddTrauma(0.10f);
            }
            else if (f == 38)
            {
                Vector3 hitPos = new(-11.45f, 6.80f, -2.69f);
                godHand?.SpawnGlassStrikeFlash(hitPos);
                voxel?.RipVoxelClusterAt(hitPos, Vector3.Back, new Vector3(-0.6f, 1.5f, 7.2f), radiusMeters: 0.42f);
                services.Camera?.AddTrauma(0.10f);
            }

            float t = f / 67.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new(Mathf.Lerp(-14.6f, -14.3f, smooth), Mathf.Lerp(5.2f, 5.4f, smooth), -2.8f);
            SetCinemaCamera(services, target, Mathf.Lerp(13.8f, 13.1f, smooth), Mathf.Lerp(14.0f, 26.0f, smooth), Mathf.Lerp(-17.0f, -19.0f, smooth));
        }
        // Beat 2 (68..159, 3.8s): Brick Warehouse — live Cyan->Amber->Red Tension Tether rip -> telekinetic carry -> wall slam!
        else if (f <= 159)
        {
            if (f <= 76)
            {
                float t = (f - 68) / 8.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(-14.3f, 5.4f, -2.8f).Lerp(new Vector3(14.6f, 2.5f, 5.0f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(13.1f, 14.2f, smooth), Mathf.Lerp(26.0f, 54.0f, smooth), Mathf.Lerp(-19.0f, -22.0f, smooth));
            }
            else
            {
                float t = (f - 76) / 83.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(14.6f, 2.5f, 5.0f).Lerp(new Vector3(13.8f, 2.4f, 4.6f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(14.2f, 14.8f, smooth), Mathf.Lerp(54.0f, 42.0f, smooth), Mathf.Lerp(-22.0f, -24.0f, smooth));
            }

            if (f >= 74 && f <= 96)
            {
                // Charge live Tension Tether: Cyan -> Amber -> Red with crackling energy arc!
                float chargeT = (f - 74) / 22.0f;
                Vector3 anchor = new(14.44f, 2.15f, 5.95f);
                Vector3 handle = anchor.Lerp(new Vector3(17.95f, 3.25f, 6.75f), 0.25f + chargeT * 0.75f);
                godHand?.SetScriptedTensionTether(anchor, handle, chargeT, (f - 74) / 24.0f);
            }
            else if (f == 97)
            {
                // SNAP! Rip cohesive terracotta brick slab straight out of the wall & immediately grab to carry!
                Vector3 ripPos = new(14.32f, 2.15f, 5.95f);
                godHand?.SpawnRipSnapFlash(ripPos + new Vector3(0.12f, 0f, 0f));
                _godHandDemoBody = voxel?.RipVoxelClusterAt(ripPos, Vector3.Right, new Vector3(8.5f, 2.0f, 1.0f), radiusMeters: 1.05f);
                services.Camera?.AddTrauma(0.24f);
                if (_godHandDemoBody != null && GodotObject.IsInstanceValid(_godHandDemoBody))
                {
                    godHand?.BeginScriptedCarry(_godHandDemoBody, new Vector3(16.5f, 3.1f, 6.5f));
                }
                else
                {
                    godHand?.ClearScriptedVisuals();
                }
            }
            else if (f >= 98 && f <= 135)
            {
                // Telekinetic lift, sweep across sunlit yard, then pull back to wind up wall slam!
                Vector3 carryPos;
                if (f <= 122)
                {
                    float t = (f - 98) / 24.0f;
                    float smooth = t * t * (3f - 2f * t);
                    carryPos = new Vector3(16.5f, 3.1f, 6.5f).Lerp(new Vector3(18.1f, 4.3f, 4.4f), smooth);
                }
                else
                {
                    float t = (f - 122) / 13.0f;
                    float smooth = t * t * (3f - 2f * t);
                    carryPos = new Vector3(18.1f, 4.3f, 4.4f).Lerp(new Vector3(15.3f, 2.6f, 4.6f), smooth);
                }
                godHand?.UpdateScriptedCarryTarget(carryPos);
            }
            else if (f == 136)
            {
                // HURL / SLAM the 1.1-ton terracotta brick slab straight back into the East wall & middle window!
                godHand?.ReleaseScriptedCarry(new Vector3(-22.0f, -2.4f, -0.4f));
                services.Camera?.AddTrauma(0.16f);
            }
        }
        // Beat 3 (160..227, 2.8s): Right-Click Telekinetic Shockwave Punch (zero fire!) + Office Tower 3x3 Skylight Cascade!
        else if (f <= 227)
        {
            if (f == 162)
            {
                godHand?.DeliverTelekineticShockwavePunchAtWorld(
                    new Vector3(14.32f, 2.05f, 3.15f),
                    Vector3.Right,
                    new Vector3(-1.0f, -0.08f, 0.0f));
            }
            else if (f == 196)
            {
                // Strike 1 corner pane of the 3x3 Office Tower rooftop skylight -> all 9 panes cascade diagonally!
                Vector3 skyHit = new(-17.65f, 11.69f, -9.65f);
                godHand?.SpawnGlassStrikeFlash(skyHit + Vector3.Up * 0.06f);
                voxel?.RipVoxelClusterAt(skyHit, Vector3.Up, new Vector3(2.2f, 7.6f, 2.2f), radiusMeters: 0.45f);
                services.Camera?.AddTrauma(0.12f);
            }

            if (f <= 183)
            {
                float t = (f - 160) / 23.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(13.8f, 2.4f, 4.6f).Lerp(new Vector3(13.4f, 2.3f, 4.3f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(14.8f, 15.2f, smooth), Mathf.Lerp(42.0f, 38.0f, smooth), -24.0f);
            }
            else if (f <= 193)
            {
                float t = (f - 183) / 10.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(13.4f, 2.3f, 4.3f).Lerp(new Vector3(-16.6f, 11.4f, -8.5f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(15.2f, 10.2f, smooth), 38.0f, Mathf.Lerp(-24.0f, -38.0f, smooth));
            }
            else
            {
                float t = (f - 193) / 34.0f;
                float smooth = t * t * (3f - 2f * t);
                SetCinemaCamera(services, new Vector3(-16.6f, 11.4f, -8.5f), Mathf.Lerp(10.2f, 11.0f, smooth), Mathf.Lerp(38.0f, 50.0f, smooth), Mathf.Lerp(-38.0f, -35.0f, smooth));
            }
        }
        // Beat 4 (228..287, 2.5s): Crisp lossless Time Rewind back to intact 113,596/113,596 city with [5] God Hand HUD!
        else
        {
            if (f == 230)
            {
                godHand?.ClearScriptedVisuals();
                if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                    rw.RewindSpeedMultiplier = 5.2f;
                services.TimeRewind?.SetRewindHeld(true);
            }
            else if (f == 234)
            {
                if (!services.HudVisible)
                    services.ToggleHudVisible();
            }
            else if (f == 276)
            {
                services.TimeRewind?.SetRewindHeld(false);
                if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                    rw.RewindSpeedMultiplier = 1.8f;
            }

            if (f <= 246)
            {
                float t = (f - 228) / 18.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(-16.6f, 11.4f, -8.5f).Lerp(new Vector3(-0.8f, 2.8f, -1.2f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(11.0f, 42.5f, smooth), Mathf.Lerp(50.0f, 44.0f, smooth), Mathf.Lerp(-35.0f, -34.0f, smooth));
            }
            else
            {
                float t = (f - 246) / 41.0f;
                float smooth = t * t * (3f - 2f * t);
                SetCinemaCamera(services, new Vector3(-0.8f, 2.8f, -1.2f), 42.5f, Mathf.Lerp(44.0f, 38.0f, smooth), -34.0f);
            }
        }
    }

    /// <summary>
    /// Focused 10.0s (240 frames @ 24fps, 1.0x real-time) dedicated showcase exclusively for Tool 7: Antimatter Bomb:
    ///   Beat 1 (0..69,    0.00-2.88s): Brick Warehouse — Standard (4.25m) Left-Click sky-drop, falling obsidian-violet warhead,
    ///                                  super-black violet swirling vortex + rapidly shrinking jet-black void particles, clean empty cavity
    ///                                  (Brick + Steel roof + skylight + interior explosive barrel silently deleted, exterior barrels untouched)
    ///   Beat 2 (70..135,  2.92-5.63s): Steel Truss Bridge — Compact (2.6m) Left-Click sky-drop slicing cleanly through Structural Steel
    ///                                  trusses &amp; concrete road deck with zero rubble, sparks, or fire
    ///   Beat 3 (136..199, 5.67-8.29s): 4-Story Office Tower — Singularity (6.2m) Right-Click instant erasure swallowing concrete columns &amp;
    ///                                  glass curtain walls in a giant black-violet swirl, letting unsupported upper stories collapse
    ///   Beat 4 (200..239, 8.33-10.00s): Studio overview with [7] Antimatter HUD active + fast 100% lossless Time Rewind (113,596/113,596)
    /// </summary>
    /// <summary>
    /// Dedicated 12.67s (304 frames @ 24 fps, true 1.0x real-time) showcase for Tool 8: Remote C4:
    ///   Beat 1 (  0.. 87, 3.67s): Brick Warehouse — LMB attach 3 charges -> RMB simultaneous 2x-TNT breach + aftermath
    ///   Beat 2 ( 88..183, 4.00s): Steel Truss Bridge — 3.5t Metal Anvil impact force-detonates C4 -> chain-breaches Steel
    ///   Beat 3 (184..303, 5.00s): 4-Story Office Tower — plant all 15/15 MAX C4 charges -> RMB total skyscraper collapse + calm aftermath
    /// </summary>
    private void StepC4VideoTimeline(SandboxServices services, int f)
    {
        DestructionSandbox.Tools.C4Tool? c4 = DestructionSandbox.Tools.ToolController.Instance?.C4;
        DestructionSandbox.Tools.AnvilTool? anvil = DestructionSandbox.Tools.ToolController.Instance?.Anvil;

        // Beat 1 (0..87, 3.67s): Brick Industrial Warehouse — Attach 3 C4 -> Right-Click 2x-TNT Detonate
        if (f <= 87)
        {
            if (f == 0)
            {
                services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
                services.SetTool(ToolKind.RemoteC4);
                SetShowcaseBanner("REMOTE C4  ·  2x TNT POWER", "Left-Click Attach  ·  Right-Click Detonate  ·  Up to 15 Active");
            }
            else if (f == 8)
            {
                c4?.TryPlaceC4AtWorld(new Vector3(14.62f, 1.85f, 5.55f), Vector3.Right);
            }
            else if (f == 14)
            {
                c4?.TryPlaceC4AtWorld(new Vector3(14.62f, 3.20f, 3.30f), Vector3.Right);
            }
            else if (f == 20)
            {
                c4?.TryPlaceC4AtWorld(new Vector3(9.35f, 2.25f, 8.62f), Vector3.Back);
            }
            else if (f == 32)
            {
                c4?.DetonateAll();
            }

            float t = f / 87.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(11.4f, 2.3f, 5.5f).Lerp(new Vector3(10.8f, 2.1f, 5.4f), smooth);
            SetCinemaCamera(services, target, Mathf.Lerp(17.5f, 21.0f, smooth), Mathf.Lerp(44.0f, 36.0f, smooth), Mathf.Lerp(-26.5f, -27.5f, smooth));
            return;
        }

        // Beat 2 (88..183, 4.00s): Steel Truss Bridge — 3.5t Anvil Impact Force-Detonates C4 & Breaches Structural Steel
        if (f <= 183)
        {
            if (f == 88)
            {
                SetShowcaseBanner("FORCE & CHAIN DETONATION", "3.5t Metal Anvil Impact Detonates C4  ->  Breaches Structural Steel");
            }
            else if (f == 94)
            {
                c4?.TryPlaceC4AtWorld(new Vector3(7.00f, 3.88f, -15.75f), Vector3.Up);
            }
            else if (f == 100)
            {
                c4?.TryPlaceC4AtWorld(new Vector3(9.15f, 3.55f, -13.50f), Vector3.Back);
            }
            else if (f == 104)
            {
                anvil?.DropAnvilAt(new Vector3(7.00f, 3.88f, -15.75f), 3500f);
            }

            if (f <= 94)
            {
                float t = (f - 88) / 6.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(10.8f, 2.1f, 5.4f).Lerp(new Vector3(7.2f, 4.2f, -15.5f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(21.0f, 19.0f, smooth), Mathf.Lerp(36.0f, 40.0f, smooth), Mathf.Lerp(-27.5f, -25.0f, smooth));
            }
            else
            {
                float t = (f - 94) / 89.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(7.2f, 4.2f, -15.5f).Lerp(new Vector3(7.4f, 3.6f, -15.6f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(19.0f, 21.5f, smooth), Mathf.Lerp(40.0f, 31.0f, smooth), Mathf.Lerp(-25.0f, -26.5f, smooth));
            }
            return;
        }

        // Beat 3 (184..303, 5.00s): 4-Story Office Tower — 15/15 MAX Simultaneous C4 Demolition + Calm Aftermath
        if (f == 184)
        {
            SetShowcaseBanner("15 / 15 MAX C4 DEMOLITION", "15 Charges Attached Simultaneously  ->  Right-Click Total Collapse");
        }

        // Rapid-fire attach all 15 C4 charges across the sunlit East (x=-10.50) & South (z=-2.50) columns & curtain walls!
        (Vector3 Pos, Vector3 Normal)[] towerCharges =
        [
            (new Vector3(-10.50f, 1.45f, -2.80f), Vector3.Right),
            (new Vector3(-10.50f, 1.45f, -6.45f), Vector3.Right),
            (new Vector3(-10.50f, 1.45f, -9.85f), Vector3.Right),
            (new Vector3(-14.45f, 1.45f, -2.50f), Vector3.Back),
            (new Vector3(-18.10f, 1.45f, -2.50f), Vector3.Back),

            (new Vector3(-10.50f, 4.15f, -2.80f), Vector3.Right),
            (new Vector3(-10.50f, 4.15f, -6.45f), Vector3.Right),
            (new Vector3(-14.45f, 4.15f, -2.50f), Vector3.Back),
            (new Vector3(-18.10f, 4.15f, -2.50f), Vector3.Back),

            (new Vector3(-10.50f, 6.90f, -2.80f), Vector3.Right),
            (new Vector3(-10.50f, 6.90f, -6.45f), Vector3.Right),
            (new Vector3(-14.45f, 6.90f, -2.50f), Vector3.Back),
            (new Vector3(-18.10f, 6.90f, -2.50f), Vector3.Back),

            (new Vector3(-10.50f, 9.65f, -4.60f), Vector3.Right),
            (new Vector3(-14.45f, 9.65f, -2.50f), Vector3.Back)
        ];

        if (f >= 194 && f <= 222 && (f - 194) % 2 == 0)
        {
            int idx = (f - 194) / 2;
            if (idx >= 0 && idx < towerCharges.Length)
            {
                c4?.TryPlaceC4AtWorld(towerCharges[idx].Pos, towerCharges[idx].Normal);
            }
        }
        else if (f == 234)
        {
            // Right-Click Detonate ALL 15 charges at once!
            c4?.DetonateAll();
        }

        if (f <= 192)
        {
            float t = (f - 184) / 8.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(7.4f, 3.6f, -15.6f).Lerp(new Vector3(-13.8f, 5.4f, -6.0f), smooth);
            SetCinemaCamera(services, target, Mathf.Lerp(21.5f, 24.5f, smooth), Mathf.Lerp(31.0f, 36.0f, smooth), Mathf.Lerp(-26.5f, -25.0f, smooth));
        }
        else
        {
            float t = (f - 192) / 111.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(-13.8f, 5.4f, -6.0f).Lerp(new Vector3(-14.2f, 4.2f, -6.2f), smooth);
            SetCinemaCamera(services, target, Mathf.Lerp(24.5f, 29.5f, smooth), Mathf.Lerp(36.0f, 46.0f, smooth), Mathf.Lerp(-25.0f, -27.0f, smooth));
        }
    }

    private void StepAntimatterVideoTimeline(SandboxServices services, int f)
    {
        DestructionSandbox.Tools.AntimatterTool? antimatter = DestructionSandbox.Tools.ToolController.Instance?.Antimatter;

        // Beat 1 (0..69, 2.88s): Brick Warehouse — Standard 4.25m WorldBox sky-drop + silent barrel & brick erasure
        if (f <= 69)
        {
            if (f == 0)
            {
                services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
                services.SetTool(ToolKind.AntimatterBomb);
                antimatter?.SetRadiusTier(DestructionSandbox.Tools.AntimatterMath.DefaultTierIndex);
                antimatter?.SetScriptedAimPreview(new Vector3(13.6f, 3.6f, 6.4f), Vector3.Up);
            }
            else if (f == 10)
            {
                antimatter?.ClearScriptedAimPreview();
                antimatter?.DropAntimatterBombAt(new Vector3(13.6f, 3.6f, 6.4f), DestructionSandbox.Tools.AntimatterMath.DefaultRadiusMeters);
            }

            float t = f / 69.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(13.8f, 3.6f, 5.8f).Lerp(new Vector3(13.5f, 2.65f, 5.9f), smooth);
            SetCinemaCamera(services, target, Mathf.Lerp(16.4f, 14.3f, smooth), Mathf.Lerp(48.0f, 39.0f, smooth), Mathf.Lerp(-26.0f, -26.5f, smooth));
        }
        // Beat 2 (70..135, 2.75s): Steel Truss Bridge — Compact 2.6m Left-Click sky-drop erasing Structural Steel cleanly
        else if (f <= 135)
        {
            if (f == 74)
            {
                antimatter?.SetRadiusTier(0); // Compact (2.6m)
                antimatter?.SetScriptedAimPreview(new Vector3(7.4f, 3.4f, -15.75f), Vector3.Up);
            }
            else if (f == 82)
            {
                antimatter?.ClearScriptedAimPreview();
                antimatter?.DropAntimatterBombAt(new Vector3(7.4f, 3.4f, -15.75f), DestructionSandbox.Tools.AntimatterMath.SmallRadiusMeters);
            }

            if (f <= 78)
            {
                float t = (f - 70) / 8.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(13.5f, 2.65f, 5.9f).Lerp(new Vector3(6.8f, 4.1f, -15.75f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(14.3f, 16.4f, smooth), Mathf.Lerp(39.0f, 41.0f, smooth), Mathf.Lerp(-26.5f, -25.0f, smooth));
            }
            else
            {
                float t = (f - 78) / 57.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(6.8f, 4.1f, -15.75f).Lerp(new Vector3(7.1f, 3.4f, -15.75f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(16.4f, 14.8f, smooth), Mathf.Lerp(41.0f, 33.0f, smooth), Mathf.Lerp(-25.0f, -25.5f, smooth));
            }
        }
        // Beat 3 (136..199, 2.67s): 4-Story Office Tower — Singularity 6.2m Right-Click instant erasure + upper-story drop
        else if (f <= 199)
        {
            if (f == 143)
            {
                antimatter?.SetRadiusTier(2); // Singularity (6.2m)
                antimatter?.SetScriptedAimPreview(new Vector3(-11.4f, 4.4f, -4.0f), Vector3.Up);
            }
            else if (f == 152)
            {
                // Right-Click instant singularity directly on the sunlit SE corner of the 4-story concrete & glass tower
                antimatter?.ClearScriptedAimPreview();
                antimatter?.TriggerInstantSingularityAt(new Vector3(-11.4f, 4.4f, -4.0f), DestructionSandbox.Tools.AntimatterMath.LargeRadiusMeters);
            }

            if (f <= 144)
            {
                float t = (f - 136) / 8.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(7.1f, 3.4f, -15.75f).Lerp(new Vector3(-13.0f, 5.5f, -5.6f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(14.8f, 23.6f, smooth), Mathf.Lerp(33.0f, 34.0f, smooth), Mathf.Lerp(-25.5f, -24.5f, smooth));
            }
            else
            {
                float t = (f - 144) / 55.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(-13.0f, 5.5f, -5.6f).Lerp(new Vector3(-13.4f, 5.1f, -5.8f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(23.6f, 25.0f, smooth), Mathf.Lerp(34.0f, 42.0f, smooth), Mathf.Lerp(-24.5f, -26.0f, smooth));
            }
        }
        // Beat 4 (200..239, 1.67s): Studio overview with [7] Antimatter HUD + fast lossless Time Rewind back to intact city
        else
        {
            if (f == 201)
            {
                antimatter?.ClearScriptedAimPreview();
                antimatter?.SetRadiusTier(DestructionSandbox.Tools.AntimatterMath.DefaultTierIndex);
                if (!services.HudVisible)
                    services.ToggleHudVisible();
            }
            else if (f == 206)
            {
                if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                    rw.RewindSpeedMultiplier = 7.6f;
                services.TimeRewind?.SetRewindHeld(true);
            }
            else if (f == 234)
            {
                services.TimeRewind?.SetRewindHeld(false);
                if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                    rw.RewindSpeedMultiplier = 1.8f;
            }

            if (f <= 210)
            {
                float t = (f - 200) / 10.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(-13.4f, 5.1f, -5.8f).Lerp(new Vector3(-0.8f, 2.8f, -1.2f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(25.0f, 42.5f, smooth), Mathf.Lerp(42.0f, 44.0f, smooth), Mathf.Lerp(-26.0f, -34.0f, smooth));
            }
            else
            {
                float t = (f - 210) / 29.0f;
                float smooth = t * t * (3f - 2f * t);
                SetCinemaCamera(services, new Vector3(-0.8f, 2.8f, -1.2f), 42.5f, Mathf.Lerp(44.0f, 39.0f, smooth), -34.0f);
            }
        }
    }

    /// <summary>
    /// Focused 10.0s (240 frames @ 24fps, 1.0x real-time) dedicated showcase exclusively for Tool 6: Throwable Dynamite:
    ///   Beat 1 (0..107,   0.00-4.46s): Brick Warehouse East wall — live parabolic throw arc preview, dynamic wall-bounce throw + close-range lob, visibly burning 2.0s sparking cord fuse, compact 1-2 surgical brick breach
    ///   Beat 2 (108..195, 4.50-8.13s): Office Tower Floor 2 glass curtain wall — fast throw smashes through glass, triggers 6-pane ripple cascade, tumbles sizzling inside Floor 2, and pops compact interior blast
    ///   Beat 3 (196..239, 8.17-10.00s): Studio overview with [6] Dynamite HUD active + fast lossless Time Rewind back to intact 113,596/113,596 voxels
    /// </summary>
    private void StepDynamiteVideoTimeline(SandboxServices services, int f)
    {
        DestructionSandbox.Tools.DynamiteTool? dynamite = DestructionSandbox.Tools.ToolController.Instance?.Dynamite;

        // Beat 1 (0..107, 4.46s): Sunlit Brick Warehouse East wall — aim arc, bounce throw, close lob, 2.0s fuse & compact 1-2 breach!
        if (f <= 107)
        {
            if (f == 0)
            {
                services.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
                services.SetTool(ToolKind.Dynamite);
                dynamite?.SetScriptedAimPreview(
                    origin: new Vector3(18.2f, 3.2f, 7.2f),
                    target: new Vector3(14.48f, 1.35f, 5.55f),
                    surfaceNormal: Vector3.Right,
                    shortLob: false);
            }
            else if (f == 14)
            {
                // Throw #1: dynamic click-throw arcing into the sunlit East brick pilaster -> bounces & tumbles right at wall base with sizzling 2.0s fuse!
                dynamite?.ClearScriptedAimPreview();
                dynamite?.ThrowDynamite(
                    origin: new Vector3(18.2f, 3.2f, 7.2f),
                    target: new Vector3(14.48f, 1.35f, 5.55f),
                    shortLob: false);
            }
            else if (f == 28)
            {
                // Aim close-range right-click lob snugly against the brick wall base
                dynamite?.SetScriptedAimPreview(
                    origin: new Vector3(17.4f, 2.75f, 7.45f),
                    target: new Vector3(14.55f, 0.40f, 6.25f),
                    surfaceNormal: Vector3.Up,
                    shortLob: true);
            }
            else if (f == 36)
            {
                // Throw #2: gentle right-click lob right beside the brick pilaster -> bounces & chain-pops cleanly right after Stick #1!
                dynamite?.ClearScriptedAimPreview();
                dynamite?.ThrowDynamite(
                    origin: new Vector3(17.4f, 2.75f, 7.45f),
                    target: new Vector3(14.55f, 0.40f, 6.25f),
                    shortLob: true);
            }

            float t = f / 107.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(15.0f, 2.05f, 5.65f).Lerp(new Vector3(14.4f, 1.95f, 5.45f), smooth);
            SetCinemaCamera(services, target, Mathf.Lerp(9.2f, 10.6f, smooth), Mathf.Lerp(48.0f, 41.0f, smooth), Mathf.Lerp(-22.0f, -24.0f, smooth));
        }
        // Beat 2 (108..195, 3.63s): Office Tower Floor 2 glass facade — fast glass-crash throw -> 6-pane ripple -> interior 2.0s pop!
        else if (f <= 195)
        {
            if (f <= 116)
            {
                float t = (f - 108) / 8.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(14.4f, 1.95f, 5.45f).Lerp(new Vector3(-15.1f, 4.6f, -2.8f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(10.6f, 11.4f, smooth), Mathf.Lerp(41.0f, 18.0f, smooth), Mathf.Lerp(-24.0f, -18.0f, smooth));
            }
            else
            {
                float t = (f - 116) / 79.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(-15.1f, 4.6f, -2.8f).Lerp(new Vector3(-14.8f, 4.65f, -2.8f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(11.4f, 12.2f, smooth), Mathf.Lerp(18.0f, 27.0f, smooth), Mathf.Lerp(-18.0f, -20.0f, smooth));
            }

            if (f == 116)
            {
                dynamite?.SetScriptedAimPreview(
                    origin: new Vector3(-16.05f, 5.35f, 3.6f),
                    target: new Vector3(-16.65f, 4.35f, -2.69f),
                    surfaceNormal: Vector3.Back,
                    shortLob: false);
            }
            else if (f == 126)
            {
                // Throw #3: high-speed dynamic throw crashing right through Floor 2 glass & tumbling INSIDE the sunlit office!
                dynamite?.ClearScriptedAimPreview();
                dynamite?.ThrowDynamite(
                    origin: new Vector3(-16.05f, 5.35f, 3.6f),
                    target: new Vector3(-16.65f, 4.35f, -3.95f),
                    shortLob: false);
            }
        }
        // Beat 3 (196..239, 1.83s): Studio overview with [6] Dynamite HUD + fast lossless Time Rewind back to intact city!
        else
        {
            if (f == 198)
            {
                dynamite?.ClearScriptedAimPreview();
                if (!services.HudVisible)
                    services.ToggleHudVisible();
            }
            else if (f == 200)
            {
                if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                    rw.RewindSpeedMultiplier = 6.8f;
                services.TimeRewind?.SetRewindHeld(true);
            }
            else if (f == 232)
            {
                services.TimeRewind?.SetRewindHeld(false);
                if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                    rw.RewindSpeedMultiplier = 1.8f;
            }

            if (f <= 210)
            {
                float t = (f - 196) / 14.0f;
                float smooth = t * t * (3f - 2f * t);
                Vector3 target = new Vector3(-14.8f, 4.65f, -2.8f).Lerp(new Vector3(-0.8f, 2.8f, -1.2f), smooth);
                SetCinemaCamera(services, target, Mathf.Lerp(12.2f, 42.5f, smooth), Mathf.Lerp(27.0f, 44.0f, smooth), Mathf.Lerp(-20.0f, -34.0f, smooth));
            }
            else
            {
                float t = (f - 210) / 29.0f;
                float smooth = t * t * (3f - 2f * t);
                SetCinemaCamera(services, new Vector3(-0.8f, 2.8f, -1.2f), 42.5f, Mathf.Lerp(44.0f, 39.0f, smooth), -34.0f);
            }
        }
    }

    private static void SetCinemaCamera(SandboxServices services, Vector3 target, float orthoSize, float yawDeg, float pitchDeg = DestructionSandbox.Camera.IsoCameraRig.TrueIsoPitchDeg)
    {
        if (services.Camera is DestructionSandbox.Camera.IsoCameraRig rig)
            rig.SetCinemaPose(target, orthoSize, yawDeg, pitchDeg);
        else
            services.Camera?.FocusOn(target, orthoSize);
    }

    private static void DropShowcaseAnvil(SandboxServices services, Vector3 targetWorldPos, float dropHeightMeters, float massKg, float rotDeg = 0f)
    {
        if (services.Props == null) return;
        Vector3 spawnPos = new(targetWorldPos.X, MathF.Max(targetWorldPos.Y + 7.5f, dropHeightMeters), targetWorldPos.Z);
        Node3D node = services.Props.SpawnProp("drop_weight", spawnPos, rotDeg: rotDeg);
        if (node is DestructionSandbox.Props.VoxelAnvilBody anvil)
        {
            anvil.ConfigureAnvilMass(massKg);
        }
    }

    /// <summary>
    /// 6-Act 25.0s (600 frames @ 24fps, true 1.0x real-time) Teardown-style Micro-Voxel Cinema Showcase:
    ///   Act 1 (0..59,   0.00-2.46s): Smooth orbiting telephoto sweep across the 4 micro-voxel buildings into Brick Warehouse
    ///   Act 2 (60..140, 2.50-5.83s): Brick Warehouse — sunlit East wall mortar breach (popping whole bricks &amp; bonded slabs
    ///                                clear of barrels), 3.5t Forged Metal Anvil skylight smash, and front-bay Wave-9 fireball!
    ///   Act 3 (141..244,5.88-10.17s): Timber Cabin — pure roaring Wave-9 volumetric flames charring cedar timber (zero premature barrel
    ///                                blast!) + 3.5t Anvil roof collapse + glossy blue SSFR Water cascade quenching fire into bright white steam!
    ///   Act 4 (245..336,10.21-14.00s): 4-Story Office Tower — 8.0t Mega-Anvil punching floor-by-floor through reinforced concrete +
    ///                                full 4-quadrant ground demolition toppling the entire tower in massive cohesive slabs!
    ///   Act 5 (337..418,14.04-17.42s): Steel Truss Bridge — glossy refractive blue SSFR Water waterfall cascading through steel
    ///                                trusses with subtle foam crests, then stone pier blast + 8.0t Anvil snapping the bridge into the water pool!
    ///   Act 6 (419..599,17.46-25.00s): Continuous 2.15x Time Rewind orbiting smoothly back to hero overview (113,596/113,596 restored)!
    /// All destruction spans [64..418] = 354 frames = 14.75s (safely inside the 15.0s rewind buffer!).
    /// </summary>
    private void StepLongPreviewTimeline(SandboxServices services, int f)
    {
        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        bool softwareVulkan = IsSoftwareVulkan();
        bool cpuHeadless = IsHeadlessDummy();

        // Act 1 (0..59, 2.46s): Sweeping hero orbit across all 4 buildings gliding into a tight Warehouse close-up
        if (f <= 59)
        {
            float t = f / 59.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(-1.8f, 10.6f, smooth),
                Mathf.Lerp(3.0f, 2.5f, smooth),
                Mathf.Lerp(-1.6f, 5.2f, smooth));
            float size = Mathf.Lerp(44.0f, 17.8f, smooth);
            float yaw = Mathf.Lerp(32.0f, 48.0f, smooth);
            float pitch = Mathf.Lerp(-35.0f, -28.5f, smooth);
            SetCinemaCamera(services, target, size, yaw, pitch);
        }
        // Act 2 (60..140, 3.33s): Brick Warehouse — sunlit East mortar-seam breach + 3.5t Anvil skylight smash + front-bay fireball!
        else if (f <= 140)
        {
            if (f == 64)
            {
                // Precision East-wall mortar breach (brick dust + crisp shockwave flash, zero heavy soot cloud) positioned north of the
                // front-bay barrels so individual popped red bricks, stair-stepped running-bond wall, and cohesive slabs shine in daylight!
                var breach = new BlastEvent(
                    WorldOrigin: new NumVec3(14.35f, 2.00f, 3.15f),
                    Radius: 2.95f,
                    Impulse: 175f,
                    StructuralDamage: 148f,
                    FireSplashRadius: 0f
                );
                services.Structural?.ApplyBlast(breach);
                services.ElementalFire?.SpawnExplosionBoom(new Vector3(14.35f, 2.00f, 3.15f), 2.2f, 140f);
                services.Camera?.AddTrauma(0.28f);
            }
            else if (f == 78)
            {
                // Heavy 3,500 kg Forged Metal Anvil dropped cleanly onto the pitched glass skylight & interior trusses in clear daylight!
                DropShowcaseAnvil(services, new Vector3(10.0f, 5.0f, 5.0f), dropHeightMeters: 12.0f, massKg: 3500f, rotDeg: 15f);
            }
            else if (f == 112)
            {
                // Front loading-bay detonation -> crisp Wave-9 volumetric fireball + ballistic sparks + cohesive fractured brick/shutter slabs!
                services.TriggerBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(11.45f, 1.10f, 8.75f),
                    Radius: 3.95f,
                    Impulse: 275f,
                    StructuralDamage: 265f,
                    FireSplashRadius: 1.5f
                ));
            }

            float t = (f - 60) / 80.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(10.6f, 10.2f, smooth),
                Mathf.Lerp(2.5f, 2.3f, smooth),
                Mathf.Lerp(5.2f, 5.7f, smooth));
            float size = Mathf.Lerp(17.8f, 19.2f, smooth);
            float yaw = Mathf.Lerp(48.0f, 26.0f, smooth);
            float pitch = Mathf.Lerp(-28.5f, -27.0f, smooth);
            SetCinemaCamera(services, target, size, yaw, pitch);
        }
        // Act 3 (141..244, 4.33s): Timber Cabin — pure roaring Wave-9 volumetric fire + 3.5t Anvil + glossy blue SSFR Water white-steam quench!
        else if (f <= 244)
        {
            if (f == 143)
            {
                // Ignite west/center cedar porch & gable safely clear of the front-right barrel (-10.1, 12.25) so pure fire & clean white steam shine!
                voxel?.IgniteVoxelsAt(new Vector3(-11.9f, 1.6f, 9.7f), 1.85f, 2.9f);
                services.ElementalFire?.IgniteAt(new Vector3(-11.9f, 1.7f, 9.6f), 2.9f, 2.0f);
                services.ElementalFire?.SpawnBurningFuelPuddle(new Vector3(-12.5f, 0.04f, 10.0f), 1.45f, 12.0f);
            }
            else if (f == 158)
            {
                // Second roaring flame tongue racing up the front gable rafters & roof eaves
                voxel?.IgniteVoxelsAt(new Vector3(-11.4f, 2.7f, 8.4f), 1.70f, 2.7f);
                services.ElementalFire?.IgniteAt(new Vector3(-11.4f, 2.8f, 8.4f), 2.5f, 1.95f);
            }
            else if (f == 174)
            {
                // Drop 3,500 kg Forged Metal Anvil onto the burning roof peak -> punches & drops cohesive charred cedar sections!
                DropShowcaseAnvil(services, new Vector3(-11.5f, 4.6f, 8.0f), dropHeightMeters: 12.4f, massKg: 3500f, rotDeg: 10f);
            }
            else if (f == 192)
            {
                // Staggered glossy translucent blue SSFR water cascade pouring right across the burning cedar roof -> billows bright white steam!
                int cabinFlood1 = cpuHeadless ? 280 : (softwareVulkan ? 850 : 2500);
                services.FluidWater?.EmitFloodBurst(new Vector3(-12.1f, 5.0f, 9.4f), cabinFlood1, 1.85f);
            }
            else if (f == 202)
            {
                int cabinFlood2 = cpuHeadless ? 240 : (softwareVulkan ? 720 : 2100);
                services.FluidWater?.EmitFloodBurst(new Vector3(-11.2f, 5.1f, 8.7f), cabinFlood2, 1.80f);
            }
            else if (f == 212)
            {
                int cabinFlood3 = cpuHeadless ? 180 : (softwareVulkan ? 550 : 1600);
                services.FluidWater?.EmitFloodBurst(new Vector3(-10.8f, 4.9f, 9.5f), cabinFlood3, 1.70f);
            }

            float t = (f - 141) / 103.0f;
            float smooth = t * t * (3f - 2f * t);
            float moveT = Mathf.Min(1f, smooth * 2.6f);
            Vector3 target = new Vector3(
                Mathf.Lerp(10.2f, -11.3f, moveT),
                Mathf.Lerp(2.3f, 2.2f, smooth),
                Mathf.Lerp(5.7f, 9.0f, moveT));
            float size = Mathf.Lerp(19.2f, 17.6f, moveT) + Mathf.Lerp(0f, 1.6f, smooth);
            float yaw = Mathf.Lerp(26.0f, 52.0f, smooth);
            float pitch = Mathf.Lerp(-27.0f, -26.5f, smooth);
            SetCinemaCamera(services, target, size, yaw, pitch);
        }
        // Act 4 (245..336, 3.83s): 4-Story Concrete & Glass Office Tower — 8.0t Mega-Anvil multi-floor smash + full 4-story cohesive collapse!
        else if (f <= 336)
        {
            if (f == 246)
            {
                // Drop an 8,000 kg Mega Forged Metal Anvil squarely aligned over the front-right concrete bay -> punches through ALL stories!
                DropShowcaseAnvil(services, new Vector3(-12.75f, 12.25f, -4.75f), dropHeightMeters: 21.5f, massKg: 8000f, rotDeg: 0f);
            }
            else if (f == 280)
            {
                // Controlled demolition wave 1: sever front-right (-10.75, -2.75), front-mid (-14.5, -2.75), and front-left (-18.25, -2.75) columns
                services.TriggerBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-10.8f, 1.35f, -2.8f),
                    Radius: 5.2f,
                    Impulse: 310f,
                    StructuralDamage: 520f,
                    FireSplashRadius: 1.0f
                ));
                services.Structural?.ApplyBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-14.5f, 1.35f, -2.8f),
                    Radius: 4.8f,
                    Impulse: 280f,
                    StructuralDamage: 520f,
                    FireSplashRadius: 0f
                ));
                services.Structural?.ApplyBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-18.2f, 1.35f, -2.8f),
                    Radius: 5.2f,
                    Impulse: 300f,
                    StructuralDamage: 520f,
                    FireSplashRadius: 0f
                ));
                services.ElementalFire?.SpawnExplosionBoom(new Vector3(-18.0f, 1.4f, -2.8f), 2.5f, 210f);
            }
            else if (f == 288)
            {
                // Controlled demolition wave 2: blow central elevator core (-14.5, -6.5) + East (-10.8, -6.5) & West (-18.2, -6.5) mid columns
                services.TriggerBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-14.5f, 1.45f, -6.5f),
                    Radius: 5.4f,
                    Impulse: 280f,
                    StructuralDamage: 540f,
                    FireSplashRadius: 0f
                ));
                services.Structural?.ApplyBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-10.8f, 1.35f, -6.5f),
                    Radius: 4.8f,
                    Impulse: 270f,
                    StructuralDamage: 520f,
                    FireSplashRadius: 0f
                ));
                services.Structural?.ApplyBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-18.2f, 1.35f, -6.5f),
                    Radius: 4.8f,
                    Impulse: 270f,
                    StructuralDamage: 520f,
                    FireSplashRadius: 0f
                ));
            }
            else if (f == 294)
            {
                // Controlled demolition wave 3: sever back-left, back-mid & back-right columns + mid-story core buckle -> full 4-story collapse to ground!
                services.Structural?.ApplyBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-18.2f, 1.35f, -10.2f),
                    Radius: 5.2f,
                    Impulse: 250f,
                    StructuralDamage: 520f,
                    FireSplashRadius: 0f
                ));
                services.Structural?.ApplyBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-14.5f, 1.35f, -10.2f),
                    Radius: 4.8f,
                    Impulse: 250f,
                    StructuralDamage: 520f,
                    FireSplashRadius: 0f
                ));
                services.Structural?.ApplyBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-10.8f, 1.35f, -10.2f),
                    Radius: 5.2f,
                    Impulse: 250f,
                    StructuralDamage: 520f,
                    FireSplashRadius: 0f
                ));
                // Floor-2 core shear charge breaks the upper stories apart cleanly as the tower falls
                services.Structural?.ApplyBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(-14.5f, 5.2f, -6.5f),
                    Radius: 4.9f,
                    Impulse: 210f,
                    StructuralDamage: 460f,
                    FireSplashRadius: 0f
                ));
                services.ElementalFire?.SpawnExplosionBoom(new Vector3(-14.5f, 1.6f, -10.0f), 2.8f, 220f);
            }

            float t = (f - 245) / 91.0f;
            float smooth = t * t * (3f - 2f * t);
            float moveT = Mathf.Min(1f, smooth * 2.4f);
            Vector3 target = new Vector3(
                Mathf.Lerp(-11.3f, -14.2f, moveT),
                Mathf.Lerp(2.2f, 5.2f, moveT),
                Mathf.Lerp(9.0f, -6.2f, moveT));
            float size = Mathf.Lerp(19.2f, 26.0f, moveT) - Mathf.Lerp(0f, 0.8f, smooth);
            float yaw = Mathf.Lerp(52.0f, 32.0f, smooth);
            float pitch = Mathf.Lerp(-26.5f, -28.0f, smooth);
            SetCinemaCamera(services, target, size, yaw, pitch);
        }
        // Act 5 (337..418, 3.42s): Steel Truss Bridge — glossy refractive blue SSFR Water waterfall through trusses, then Pier Blast & 8t Anvil hinge snap!
        else if (f <= 418)
        {
            if (f == 339)
            {
                // Sweeping staggered glossy blue SSFR waterfall cascades across the Bridge span into a wide refractive river pool below
                int bridgeCascade1 = cpuHeadless ? 320 : (softwareVulkan ? 1050 : 3000);
                services.FluidWater?.EmitFloodBurst(new Vector3(6.0f, 5.1f, -15.75f), bridgeCascade1, 2.0f);
            }
            else if (f == 348)
            {
                int bridgeCascade2 = cpuHeadless ? 280 : (softwareVulkan ? 900 : 2600);
                services.FluidWater?.EmitFloodBurst(new Vector3(8.6f, 5.0f, -15.75f), bridgeCascade2, 1.95f);
            }
            else if (f == 357)
            {
                int bridgeCascade3 = cpuHeadless ? 220 : (softwareVulkan ? 700 : 2000);
                services.FluidWater?.EmitFloodBurst(new Vector3(11.0f, 4.9f, -15.75f), bridgeCascade3, 1.85f);
            }
            else if (f == 366)
            {
                // Blow both left stone pier legs + drop 8,000 kg Mega-Anvil onto midspan -> bridge snaps at root hinge straight into glossy water pool!
                services.TriggerBlast(new BlastEvent(
                    WorldOrigin: new NumVec3(0.35f, 1.35f, -15.75f),
                    Radius: 4.9f,
                    Impulse: 370f,
                    StructuralDamage: 380f,
                    FireSplashRadius: 1.4f
                ));
                DropShowcaseAnvil(services, new Vector3(5.8f, 6.625f, -15.75f), dropHeightMeters: 13.8f, massKg: 8000f, rotDeg: 0f);
            }

            float t = (f - 337) / 81.0f;
            float smooth = t * t * (3f - 2f * t);
            float moveT = Mathf.Min(1f, smooth * 2.4f);
            Vector3 target = new Vector3(
                Mathf.Lerp(-14.2f, 5.8f, moveT),
                Mathf.Lerp(5.2f, 3.2f, moveT),
                Mathf.Lerp(-6.2f, -15.5f, moveT));
            float size = Mathf.Lerp(25.2f, 21.8f, smooth);
            float yaw = Mathf.Lerp(32.0f, 50.0f, smooth);
            float pitch = Mathf.Lerp(-28.0f, -29.5f, smooth);
            SetCinemaCamera(services, target, size, yaw, pitch);
        }
        // Act 6 (419..599, 7.54s @ 2.15x rewind = 16.2s rewound): Continuous Time Rewind orbiting smoothly back to pristine city!
        else
        {
            if (f == 419 && services.TimeRewind != null)
            {
                if (services.TimeRewind is DestructionSandbox.Rewind.TimeRewindEngine rw)
                    rw.RewindSpeedMultiplier = 2.15f;
                services.TimeRewind.SetRewindHeld(true);
            }

            float t = (f - 419) / 180.0f;
            float smooth = t * t * (3f - 2f * t);
            Vector3 target = new Vector3(
                Mathf.Lerp(5.8f, -1.0f, smooth),
                Mathf.Lerp(3.2f, 2.8f, smooth),
                Mathf.Lerp(-15.5f, -1.5f, smooth));
            float size = Mathf.Lerp(21.5f, 46.0f, smooth);
            float yaw = Mathf.Lerp(50.0f, 45.0f, smooth);
            float pitch = Mathf.Lerp(-29.5f, DestructionSandbox.Camera.IsoCameraRig.TrueIsoPitchDeg, smooth);
            SetCinemaCamera(services, target, size, yaw, pitch);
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
