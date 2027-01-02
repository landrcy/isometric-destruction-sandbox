using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;
using SysVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Elemental;

/// <summary>
/// Engine 3 — True Unified 3D Eulerian Volumetric Fire, Smoke, Steam, Dust &amp; Explosion Engine.
/// Replaces billboard fire/smoke/steam circles with a live 64x44x64 3D Navier-Stokes pyro grid
/// (<see cref="PyroVolumeCore"/>) packed into an RGBAHalf <see cref="ImageTexture3D"/> and rendered
/// via front-to-back 3D volumetric raymarching (<c>volumetric_pyro_raymarch.gdshader</c>) with
/// exact perspective+orthographic scene depth occlusion, blackbody emission, sun self-shadowing,
/// and fire-in-smoke scattering. Keeps ultra-fine 2-4cm micro-embers, pooled ground scorches,
/// iridescent fuel puddles, and spatially clustered flickering dynamic firelights.
/// </summary>
public partial class ElementalFireEngine : Node3D, IElementalFireEngine
{
    private const string RaymarchShaderPath = "res://assets/shaders/volumetric_pyro_raymarch.gdshader";
    private const string EmberShaderPath = "res://assets/shaders/fire_curl_vfx.gdshader";
    private const string FuelPuddleShaderPath = "res://assets/shaders/fuel_puddle.gdshader";
    private const string GroundScorchShaderPath = "res://assets/shaders/ground_scorch.gdshader";

    private const int MaxPuddlePoolSize = 64;
    private const int MaxScorchPoolSize = 32;
    private const int MaxFireLightPoolSize = 8;
    private const float GridSizeMeters = 2.0f;

    // Micro-ember mode matching assets/shaders/fire_curl_vfx.gdshader
    private const float ModeEmber = 0.33f;

    // Occupancy grid synced from IStructuralEngine covering [-28..+28, 0..35, -28..+28]
    private const int OccNx = 64;
    private const int OccNy = 40;
    private const int OccNz = 64;
    private const float OccCellSize = 0.875f;

    private ThermalHeatCore _core = null!;
    private PyroVolumeCore _pyro = null!;
    private readonly ThermalStepOutput _stepOutput = new();
    private readonly ThermalStepOutput _immediateOutput = new();
    private readonly List<FireLightCluster> _lightClusters = new(MaxFireLightPoolSize);
    private readonly List<BurningLiquidSystem.SurfaceSlickDeposit> _liquidDepositsScratch = new(8);
    private readonly List<Vector3> _liquidIgniteScratch = new(16);

    // 3D Volumetric Raymarch resources (zero per-frame allocations)
    private MeshInstance3D _volumeMesh = null!;
    private ShaderMaterial? _raymarchMaterial;
    private ImageTexture3D? _volumeTex;
    // Half-resolution per-voxel material dust tint (RGB8) so brick/wood/concrete pulverize clouds keep their own colour
    private ImageTexture3D? _tintTex;
    private byte[][] _tintSliceBytes = Array.Empty<byte[]>();
    private Godot.Collections.Array<Image> _tintSliceImages = new();
    private const float DebrisBurnIntervalSec = 0.35f;
    private float _lastDebrisBurnSimTime = -1000f;
    private Godot.Collections.Array<Image> _sliceImages = new();
    private byte[][] _sliceBytes = Array.Empty<byte[]>();
    private readonly byte[] _occupancyScratch = new byte[OccNx * OccNy * OccNz];
    private int _lastSyncedPieceCount = -1;
    private float _occSyncTimer;
    private bool _volumeDirty;

    // Hollywood BOOM explosion VFX engine (plasma core, refractive shockwave dome, bouncing sparks, flaming cinders, blast flash lights)
    private ExplosionBoomSystem _boomSystem = null!;

    // Ultra-fine 2-4cm incandescent micro-ember spark pool ONLY (zero flame/smoke/steam circles!)
    private ParticleRingPool _emberPool = null!;
    private float _emberSpawnAccum;

    // Pooled iridescent burning fuel puddles (multi-surface: ground, roofs, 2nd floors, vertical walls!)
    private readonly List<MeshInstance3D> _puddleMeshes = new(MaxPuddlePoolSize);
    private ShaderMaterial? _puddleMaterial;

    // Pooled radial charred blast ground scorch decals
    private readonly List<MeshInstance3D> _scorchMeshes = new(MaxScorchPoolSize);
    private readonly float[] _scorchSpawnTimes = new float[MaxScorchPoolSize];
    private ShaderMaterial? _scorchMaterial;
    private int _scorchCursor;

    // Spatially clustered flickering OmniLight3D pool + transient blast flashes
    private readonly List<OmniLight3D> _fireLights = new(MaxFireLightPoolSize);
    private readonly Vector3[] _lightSmoothPos = new Vector3[MaxFireLightPoolSize];
    private readonly bool[] _lightWasActive = new bool[MaxFireLightPoolSize];
    private readonly List<ExplosionFlash> _blastFlashes = new(8);

    private QualityPreset _effectiveQuality = new();
    private ElementalConfig _atmosphere = new();
    private Color _currentDustTint = new(0.76f, 0.71f, 0.64f);
    private bool _governorThrottled;
    private bool _clustersDirty;
    private float _steamActivityDecay;
    private float _puddleVoxelIgniteTimer;
    private float _pyroUploadAccum;
    private uint _rngState = 0x9E3779B9u;
    private FractureDustSystem _fractureDust = null!;
    private BurningLiquidSystem _burningLiquid = null!;
    private VoxelPyroParticleSystem _voxelPyro = null!;
    private float _fireEmitAccum;

    private struct ExplosionFlash
    {
        public Vector3 WorldPos { get; set; }
        public float Intensity { get; set; }
        public float Range { get; set; }
        public float RemainingSec { get; set; }
        public float TotalSec { get; set; }
        public float Phase { get; set; }
    }

    public ThermalHeatCore Core => _core;
    public PyroVolumeCore Pyro => _pyro;
    public VoxelPyroParticleSystem VoxelPyro => _voxelPyro;
    public float RecentSteamActivity => _steamActivityDecay;

    public Vector3 CurrentWind => ToGd(_core?.CurrentWind ?? SysVec3.Zero);
    public int BurningNodeCount => (_core?.BurningNodeCount ?? 0) + (_core?.ActivePuddleCount ?? 0);

    public override void _Ready()
    {
        // Pure-voxel fire, smoke, steam, dust, and booms render via single-draw-call GPU MultiMesh (zero 3D raymarching!).
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;

        var services = SandboxServices.Instance;
        var catalog = services?.Catalog ?? SandboxDataCatalog.CreateDefaults();
        _atmosphere = catalog.Atmosphere ?? new ElementalConfig();
        _effectiveQuality = services?.GetCurrentEffectiveQuality() ?? catalog.QualityPresets[QualityTier.High];

        _core = new ThermalHeatCore(catalog, new StructuralThermalWorldView(), ThermalHeatCore.DefaultSolverHz);
        _core.ApplyConfig(_atmosphere);

        _pyro = new PyroVolumeCore(
            PyroVolumeCore.DefaultNx,
            PyroVolumeCore.DefaultNy,
            PyroVolumeCore.DefaultNz,
            new SysVec3(-28.0f, 0.0f, -28.0f),
            new SysVec3(28.0f, 34.0f, 28.0f)
        );

        BuildVolumetricRaymarchPipeline();
        if (_volumeMesh != null)
            _volumeMesh.Visible = false;
        BuildMicroEmberPool();
        BuildFuelPuddlePool();
        BuildGroundScorchPool();
        BuildFireLightPool();

        _voxelPyro = new VoxelPyroParticleSystem
        {
            Name = "VoxelPyroParticleSystem",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_voxelPyro);

        _boomSystem = new ExplosionBoomSystem
        {
            Name = "ExplosionBoomSystem",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_boomSystem);

        _fractureDust = new FractureDustSystem
        {
            Name = "FractureDustSystem",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_fractureDust);

        _burningLiquid = new BurningLiquidSystem
        {
            Name = "BurningLiquidSystem",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_burningLiquid);

        ApplyQualityPreset(_effectiveQuality, services?.Governor.IsThrottling ?? false);
        ApplyElementalConfig(_atmosphere);
        SyncLightingMoodUniforms(_atmosphere.LightingPreset);

        if (services != null)
        {
            services.ElementalFire = this;
            services.LightingPresetChanged += OnLightingPresetChanged;
        }

        SyncWindToWorld();
    }

    public override void _ExitTree()
    {
        var services = SandboxServices.Instance;
        if (services != null)
        {
            services.LightingPresetChanged -= OnLightingPresetChanged;
            if (services.ElementalFire == this)
                services.ElementalFire = null;
        }
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        if (dt <= 0f) return;

        var services = SandboxServices.Instance;
        float simTime = services?.SimTime ?? (float)(Time.GetTicksMsec() * 0.001);
        bool isRewinding = services?.TimeRewind is { IsRewinding: true };

        _steamActivityDecay = MathF.Max(0f, _steamActivityDecay - dt * 1.4f);
        UpdateBlastFlashes(dt);

        var voxelForLiquid = services?.Structural as IVoxelSandboxEngine;

        if (!isRewinding)
        {
            // 1. Advance wind & smooth 60 FPS puddle radii every frame + run sparse 6 Hz thermal solver
            int steps = _core.Advance(dt, _stepOutput);
            SyncWindToWorld();

            if (steps > 0)
            {
                ApplyStepOutput(_stepOutput, simTime);
                _clustersDirty = true;
            }

            // 1b. Tick physical 60 FPS multi-surface burning liquid droplets, wall drips & ledge pouring!
            if (_burningLiquid != null)
            {
                _burningLiquid.Tick(
                    dt,
                    simTime,
                    voxelForLiquid,
                    _pyro,
                    _core.CurrentWind,
                    isRewinding: false,
                    _liquidDepositsScratch,
                    _liquidIgniteScratch);

                if (_liquidDepositsScratch.Count > 0)
                {
                    for (int i = 0; i < _liquidDepositsScratch.Count; i++)
                    {
                        var dep = _liquidDepositsScratch[i];
                        _core.SpawnSpreadingFuelPuddle(
                            ToSys(dep.WorldPos),
                            dep.InitialRadius,
                            dep.TargetRadius,
                            dep.SpreadDurationSec,
                            dep.DurationSec,
                            simTime,
                            ToSys(dep.SurfaceNormal));
                    }
                    _clustersDirty = true;
                    _volumeDirty = true;
                }

                if (voxelForLiquid != null && _liquidIgniteScratch.Count > 0)
                {
                    for (int i = 0; i < _liquidIgniteScratch.Count; i++)
                        voxelForLiquid.IgniteVoxelsAt(_liquidIgniteScratch[i], 0.72f, 2.0f);
                }

                if (_burningLiquid.ActiveCount > 0)
                    _volumeDirty = true;
            }

            // 1c. Smoothly ignite flammable voxels reached by expanding burning oil puddles on walls, roofs & floors
            if (_core.Puddles.Count > 0 && voxelForLiquid != null)
            {
                _puddleVoxelIgniteTimer += dt;
                if (_puddleVoxelIgniteTimer >= 0.24f)
                {
                    _puddleVoxelIgniteTimer = 0f;
                    var puddles = _core.Puddles;
                    for (int i = 0; i < puddles.Count; i++)
                    {
                        var p = puddles[i];
                        if (p.HeatIntensity <= 0.10f) continue;
                        Vector3 pNormal = p.SurfaceNormal.LengthSquared() > 1e-4f ? ToGd(p.SurfaceNormal).Normalized() : Vector3.Up;
                        Vector3 pWorld = ToGd(p.WorldPos) + pNormal * 0.22f;
                        voxelForLiquid.IgniteVoxelsAt(pWorld, p.SmoothRadius + 0.45f, 2.15f * p.HeatIntensity);
                    }
                }
            }

            // 2. Feed active thermal fires, puddles & burning debris into 3D volumetric pyro solver
            FeedActiveFiresIntoPyroVolume(dt, simTime);

            // 3. Step explosion boom system (plasma flash core, bouncing sparks, arcing cinders -> pyro smoke)
            var activeCam = services?.Camera?.Camera ?? GetViewport()?.GetCamera3D();
            if (_boomSystem.Step(dt, _pyro, activeCam))
                _volumeDirty = true;

            // 4. Sync structural solid obstacles into the pyro grid when structures change (throttled to 0.45s)
            if (!_pyro.IsIdle)
            {
                _occSyncTimer -= dt;
                int pieceCount = services?.Structural?.StaticPieceCount ?? 0;
                if (_occSyncTimer <= 0f || pieceCount != _lastSyncedPieceCount)
                {
                    SyncSolidObstaclesToPyro(services?.Structural);
                    _lastSyncedPieceCount = pieceCount;
                    _occSyncTimer = 0.45f;
                }
            }

            // 5. Advance the lightweight 48x32x48 @ 16Hz volumetric solver & upload dirty slices (~16 Hz)
            bool stepped = _pyro.Advance(
                dt,
                _core.CurrentWind,
                _atmosphere.CurlNoiseTurbulence,
                _atmosphere.SmokeDensity,
                _atmosphere.SteamDensity
            );
            if (stepped || _volumeDirty)
            {
                _pyroUploadAccum += dt;
                if (_pyroUploadAccum >= 0.062f || _volumeDirty)
                {
                    UploadPyroVolumeTexture();
                    _volumeDirty = false;
                    _pyroUploadAccum = 0f;
                }
            }

            // 6. Keep lightweight voxel exhaust puffs ticking for cruising cars/trucks
            _voxelPyro?.Tick(dt, simTime, CurrentWind, isRewinding: false);

            // 7. Emit crisp micro-embers
            EmitMicroEmbers(dt, simTime);
        }
        else
        {
            SyncWindToWorld();
            if (_pyro.ApplyRewindFade(dt))
            {
                UploadPyroVolumeTexture();
            }
            _voxelPyro?.Tick(dt, simTime, CurrentWind, isRewinding: true);
            PruneScorchesAfterSimTime(simTime);
            if (_core.PrunePuddlesAfterSimTime(simTime) > 0)
                _clustersDirty = true;
            _burningLiquid?.Tick(dt, simTime, voxelForLiquid, null, _core.CurrentWind, isRewinding: true, _liquidDepositsScratch, _liquidIgniteScratch);
            _blastFlashes.Clear();
            _boomSystem.ClearAll();
        }

        _fractureDust?.Tick(dt, simTime, CurrentWind, isRewinding);

        if (_volumeMesh != null)
            _volumeMesh.Visible = !_pyro.IsIdle;
        _emberPool.UpdateIdleVisibility(simTime, isRewinding);

        UpdateFuelPuddleVisuals();
    }

    public void IgniteAt(Vector3 worldPos, float radius, float heatAmount)
    {
        _immediateOutput.Clear();
        _core.IgniteAt(ToSys(worldPos), radius, heatAmount, _immediateOutput);

        float simTime = GetSimTime();
        ApplyStepOutput(_immediateOutput, simTime);

        float colRad = Math.Clamp(radius * 0.30f, 0.70f, 1.25f);
        float strength = Math.Clamp(heatAmount, 0.7f, 2.0f);
        _pyro.InjectBurningColumn(
            ToSys(worldPos),
            baseRadius: colRad,
            columnHeight: Math.Clamp(2.4f + strength * 0.65f, 2.4f, 3.6f),
            tempPeak: Math.Clamp(2.05f + strength * 0.25f, 1.95f, 2.55f),
            fuelRate: 1.05f,
            smokeRate: 1.45f,
            upwardVel: 7.2f,
            _core.CurrentWind,
            dt: 0.08f,
            jitterPhase: simTime
        );
        UploadPyroVolumeTexture();
        _volumeDirty = false;
        _volumeMesh.Visible = true;

        int embers = Math.Clamp((int)(radius * 4.0f), 6, 24);
        float spawnRad = Math.Clamp(radius * 0.45f, 0.35f, 2.4f);
        for (int i = 0; i < embers; i++)
            SpawnMicroEmber(worldPos + RandomInSphere(spawnRad) + new Vector3(0f, 0.25f, 0f), simTime, strength);

        SandboxServices.Instance?.Props?.ApplyHeatToProps(worldPos, radius, heatAmount);
        _clustersDirty = true;
    }

    public void IgniteNode(int nodeId, float heatAmount = 1.0f)
    {
        _immediateOutput.Clear();
        bool burning = _core.IgniteNode(nodeId, heatAmount, _immediateOutput);

        float simTime = GetSimTime();
        ApplyStepOutput(_immediateOutput, simTime);

        if (burning && _core.TryGetNodeState(nodeId, out var st))
        {
            _pyro.InjectBurningColumn(
                st.LastWorldCenter,
                baseRadius: 0.78f,
                columnHeight: 2.9f,
                tempPeak: 2.35f,
                fuelRate: 1.05f,
                smokeRate: 1.45f,
                upwardVel: 7.4f,
                _core.CurrentWind,
                dt: 0.08f,
                jitterPhase: simTime + nodeId * 0.37f
            );
            UploadPyroVolumeTexture();
            _volumeDirty = false;
            _volumeMesh.Visible = true;

            Vector3 center = ToGd(st.LastWorldCenter);
            for (int i = 0; i < 6; i++)
                SpawnMicroEmber(center + RandomInSphere(0.75f) + new Vector3(0f, 0.4f, 0f), simTime, 1.25f);
            _clustersDirty = true;
        }
    }

    public void SpawnBurningFuelPuddle(Vector3 worldPos, float radius, float durationSec)
    {
        float simTime = GetSimTime();
        _core.SpawnBurningFuelPuddle(ToSys(worldPos), radius, durationSec, simTime);

        float colRad = Math.Clamp(radius * 0.44f, 0.95f, 1.75f);
        _pyro.InjectBurningColumn(
            ToSys(worldPos) + new SysVec3(0f, 0.20f, 0f),
            baseRadius: colRad,
            columnHeight: 3.4f,
            tempPeak: 2.55f,
            fuelRate: 1.25f,
            smokeRate: 1.65f,
            upwardVel: 8.6f,
            _core.CurrentWind,
            dt: 0.08f,
            jitterPhase: simTime
        );
        UploadPyroVolumeTexture();
        _volumeDirty = false;
        _volumeMesh.Visible = true;

        int embers = Math.Clamp((int)(radius * 5.0f), 8, 24);
        for (int i = 0; i < embers; i++)
            SpawnMicroEmber(worldPos + RandomOnDisc(radius * 0.85f) + new Vector3(0f, 0.25f, 0f), simTime, 1.5f);

        UpdateFuelPuddleVisuals();
        _clustersDirty = true;
    }

    public void SpawnSpreadingFuelPuddle(
        Vector3 worldPos,
        float initialRadius,
        float targetRadius,
        float spreadDurationSec,
        float durationSec,
        Vector3? surfaceNormal = null)
    {
        float simTime = GetSimTime();
        SysVec3? sysNormal = surfaceNormal.HasValue ? ToSys(surfaceNormal.Value) : null;
        _core.SpawnSpreadingFuelPuddle(ToSys(worldPos), initialRadius, targetRadius, spreadDurationSec, durationSec, simTime, sysNormal);

        float colRad = Math.Clamp(initialRadius * 0.65f, 0.36f, 0.85f);
        _pyro.InjectBurningColumn(
            ToSys(worldPos) + new SysVec3(0f, 0.12f, 0f),
            baseRadius: colRad,
            columnHeight: Math.Clamp(1.05f + initialRadius * 0.85f, 1.05f, 1.85f),
            tempPeak: 2.35f,
            fuelRate: 0.72f,
            smokeRate: 0.90f,
            upwardVel: 4.6f,
            _core.CurrentWind,
            dt: 0.06f,
            jitterPhase: simTime
        );
        UploadPyroVolumeTexture();
        _volumeDirty = false;
        _volumeMesh.Visible = true;

        int embers = Math.Clamp((int)(initialRadius * 8.0f), 5, 12);
        for (int i = 0; i < embers; i++)
            SpawnMicroEmber(worldPos + RandomOnDisc(initialRadius * 0.75f) + new Vector3(0f, 0.18f, 0f), simTime, 1.05f);

        UpdateFuelPuddleVisuals();
        _clustersDirty = true;
    }

    public void SpawnMolotovLiquidSplash(Vector3 impactPos, Vector3 impactNormal, Vector3 impactVelocity, int blobCount = 56)
    {
        if (SandboxServices.Instance?.TimeRewind is { IsRewinding: true })
            return;
        _burningLiquid?.SpawnMolotovLiquidSplash(impactPos, impactNormal, impactVelocity, GetSimTime(), blobCount);
    }

    public void InjectVoxelFlamePuff(Vector3 worldPos, float dt, float phase, bool emitSmoke = true)
    {
        float clampedDt = Math.Clamp(dt, 0.016f, 0.15f);
        float smokeMult = Math.Clamp(_atmosphere.SmokeDensity, 0.25f, 2.0f);
        SysVec3 pos = ToSys(worldPos) + new SysVec3(0f, 0.12f, 0f);
        SysVec3 wind = _core.CurrentWind;

        if (emitSmoke)
        {
            _pyro.InjectBurningColumn(
                pos,
                baseRadius: 0.84f,
                columnHeight: 3.2f,
                tempPeak: 2.48f,
                fuelRate: 1.00f,
                smokeRate: Math.Clamp(1.32f * smokeMult, 0.90f, 1.55f),
                upwardVel: 7.4f,
                wind,
                dt: clampedDt,
                jitterPhase: phase,
                injectFlames: false,
                injectSmoke: true);
        }

        _pyro.InjectBurningColumn(
            pos,
            baseRadius: 0.82f,
            columnHeight: 3.1f,
            tempPeak: 2.52f,
            fuelRate: 1.08f,
            smokeRate: 0f,
            upwardVel: 7.8f,
            wind,
            dt: clampedDt,
            jitterPhase: phase + 0.37f,
            injectFlames: true,
            injectSmoke: false);

        float simTime = GetSimTime();
        SpawnMicroEmber(worldPos + RandomInSphere(0.45f) + new Vector3(0f, 0.35f, 0f), simTime, 1.25f);
        _volumeDirty = true;
        _volumeMesh.Visible = true;
    }

    public void ApplyWaterCooling(Vector3 worldPos, float radius, float coolingStrength)
    {
        _immediateOutput.Clear();
        _core.ApplyWaterCooling(ToSys(worldPos), radius, coolingStrength, _immediateOutput);
        _burningLiquid?.CoolInSphere(worldPos, radius, coolingStrength);

        float simTime = GetSimTime();
        ApplyStepOutput(_immediateOutput, simTime);
        _clustersDirty = true;
    }

    public void SpawnSteamBurst(Vector3 worldPos, float intensity)
    {
        if (intensity <= 0.02f) return;

        float clamped = Math.Clamp(intensity, 0.15f, 2.4f);
        _steamActivityDecay = MathF.Min(4.0f, _steamActivityDecay + clamped * 0.45f);
        float steamRadius = Math.Clamp(1.05f + clamped * 0.60f, 1.1f, 2.6f);
        _pyro.InjectSteamBurst(
            ToSys(worldPos) + new SysVec3(0f, 0.55f, 0f),
            steamRadius,
            clamped * 0.95f,
            upwardVel: 8.4f + clamped * 1.6f
        );
        _volumeDirty = true;
    }

    public void InjectExplosionVolume(Vector3 worldPos, float radius, float temperature, float fuel, float radialVelocity)
    {
        float simTime = GetSimTime();
        float clampedRadius = Math.Clamp(radius, 0.85f, 4.8f);

        SyncSolidObstaclesToPyro(SandboxServices.Instance?.Structural);
        _pyro.InjectExplosionVolume(
            ToSys(worldPos),
            clampedRadius,
            Math.Clamp(temperature, 1.4f, 4.8f),
            Math.Clamp(fuel, 0.22f, 2.6f),
            Math.Clamp(radialVelocity, 5.0f, 30.0f)
        );
        UploadPyroVolumeTexture();
        _volumeDirty = false;
        _volumeMesh.Visible = true;

        int sparkCount = Math.Clamp((int)(clampedRadius * 6.0f), 8, 36);
        for (int i = 0; i < sparkCount; i++)
            SpawnMicroEmber(worldPos + RandomInSphere(clampedRadius * 0.55f) + new Vector3(0f, 0.45f, 0f), simTime, clampedRadius < 1.35f ? 1.15f : 1.75f);

        _clustersDirty = true;
    }

    public void SpawnExplosionBoom(Vector3 worldPos, float radius, float impulse)
    {
        _boomSystem?.SpawnBoom(worldPos, radius, impulse, _pyro);
        UploadPyroVolumeTexture();
        _volumeDirty = false;
        _volumeMesh.Visible = true;
    }

    public void SpawnDustPlume(Vector3 worldPos, float radius, float intensity, Color dustTint)
    {
        if (intensity <= 0.02f) return;

        float clampedInt = Math.Clamp(intensity, 0.15f, 2.0f);
        float clampedRad = Math.Clamp(radius, 1.0f, 5.2f);
        _currentDustTint = _currentDustTint.Lerp(dustTint, Math.Clamp(0.22f * clampedInt, 0.10f, 0.48f));
        _raymarchMaterial?.SetShaderParameter("u_dust_tint", new Vector3(_currentDustTint.R, _currentDustTint.G, _currentDustTint.B));

        _pyro.InjectDustPlume(
            ToSys(worldPos) + new SysVec3(0f, 0.35f, 0f),
            clampedRad,
            clampedInt,
            outwardVel: 3.8f + clampedInt * 2.2f,
            dustTintRgb: new SysVec3(dustTint.R, dustTint.G, dustTint.B)
        );
        _volumeDirty = true;
    }

    public void SpawnFractureDustParticles(
        Vector3 worldPos,
        Vector3 normal,
        Color dustTint,
        int count,
        float spreadRadius = 0.24f,
        float speedScale = 1.0f)
    {
        if (SandboxServices.Instance?.TimeRewind is { IsRewinding: true })
            return;
        _fractureDust?.SpawnBreakDust(worldPos, normal, dustTint, count, GetSimTime(), spreadRadius, speedScale);
    }

    public void InjectPulverizeDust(Vector3 worldPos, float radius, string materialId, float intensity = 1.0f)
    {
        if (intensity <= 0.02f || _pyro == null) return;

        Color tint = PulverizeTintFor(materialId);
        float clampedInt = Math.Clamp(intensity, 0.14f, 2.4f);
        float clampedRad = Math.Clamp(radius, 0.55f, 4.8f);
        _currentDustTint = _currentDustTint.Lerp(tint, Math.Clamp(0.18f * clampedInt, 0.08f, 0.40f));
        _raymarchMaterial?.SetShaderParameter("u_dust_tint", new Vector3(_currentDustTint.R, _currentDustTint.G, _currentDustTint.B));

        _pyro.InjectPulverizeDust(ToSys(worldPos), clampedRad, clampedInt, new SysVec3(tint.R, tint.G, tint.B));
        _volumeDirty = true;
        _volumeMesh.Visible = true;
    }

    private static Color PulverizeTintFor(string? materialId)
    {
        string m = (materialId ?? string.Empty).ToLowerInvariant();
        if (m.Contains("brick")) return Color.FromHtml("#C77A57");
        if (m.Contains("wood") || m.Contains("timber")) return Color.FromHtml("#C9A474");
        if (m.Contains("steel") || m.Contains("metal") || m.Contains("iron")) return Color.FromHtml("#6C737C");
        if (m.Contains("glass")) return Color.FromHtml("#C8DCE6");
        return Color.FromHtml("#B8B4AC"); // concrete / default masonry powder
    }

    public void SpawnGroundScorch(Vector3 worldPos, float radius)
    {
        if (_scorchMeshes.Count == 0) return;

        int slot = _scorchCursor;
        _scorchCursor = (slot + 1) % _scorchMeshes.Count;

        float simTime = GetSimTime();
        float clampedRad = Math.Clamp(radius, 1.2f, 11.0f);
        var mesh = _scorchMeshes[slot];

        float yOffset = 0.022f + (slot % 8) * 0.0014f;
        mesh.GlobalPosition = new Vector3(worldPos.X, MathF.Max(0f, worldPos.Y) + yOffset, worldPos.Z);
        mesh.Rotation = new Vector3(0f, NextRand01() * Mathf.Tau, 0f);
        mesh.Scale = new Vector3(clampedRad, 1.0f, clampedRad);
        mesh.SetInstanceShaderParameter("u_seed", NextRand01());
        mesh.SetInstanceShaderParameter("u_spawn_time", simTime);
        mesh.SetInstanceShaderParameter("u_intensity", 1.05f);
        mesh.Visible = true;
        _scorchSpawnTimes[slot] = simTime;
    }

    public void ClearSphere(Vector3 worldPos, float radius)
    {
        if (radius <= 0.05f) return;

        _pyro.EraseSphere(ToSys(worldPos), radius * 1.15f);
        UploadPyroVolumeTexture();
        _volumeDirty = false;
        _voxelPyro?.ClearSphere(worldPos, radius * 1.15f);
        _immediateOutput.Clear();
        _core.ApplyWaterCooling(ToSys(worldPos), radius * 1.15f, 80.0f, _immediateOutput);
        _burningLiquid?.ClearSphere(worldPos, radius * 1.15f);

        float rSq = radius * radius;
        for (int i = 0; i < _scorchMeshes.Count; i++)
        {
            if (_scorchMeshes[i].Visible && _scorchMeshes[i].GlobalPosition.DistanceSquaredTo(worldPos) <= rSq)
            {
                _scorchMeshes[i].Visible = false;
                _scorchSpawnTimes[i] = -999f;
            }
        }

        for (int i = 0; i < _puddleMeshes.Count; i++)
        {
            if (_puddleMeshes[i].Visible && _puddleMeshes[i].GlobalPosition.DistanceSquaredTo(worldPos) <= rSq)
                _puddleMeshes[i].Visible = false;
        }
    }

    public void ExtinguishAll()
    {
        _immediateOutput.Clear();
        _core.ExtinguishAll(_immediateOutput);
        _pyro.ClearAll();
        UploadPyroVolumeTexture();
        _voxelPyro?.ClearAll();
        if (_volumeMesh != null)
            _volumeMesh.Visible = false;
        _volumeDirty = false;

        var structural = SandboxServices.Instance?.Structural;
        if (structural != null)
        {
            foreach (var d in _immediateOutput.VisualDeltas)
                structural.SetNodeThermalVisuals(d.NodeId, 0f, 0f, 0f);
        }

        _emberPool.Clear();
        _boomSystem?.ClearAll();
        _fractureDust?.ClearAll();
        _burningLiquid?.ClearAll();
        _lightClusters.Clear();
        _blastFlashes.Clear();
        _steamActivityDecay = 0f;

        for (int i = 0; i < _puddleMeshes.Count; i++)
            _puddleMeshes[i].Visible = false;

        for (int i = 0; i < _scorchMeshes.Count; i++)
        {
            _scorchMeshes[i].Visible = false;
            _scorchSpawnTimes[i] = -999f;
        }

        for (int i = 0; i < _fireLights.Count; i++)
        {
            _fireLights[i].Visible = false;
            _fireLights[i].ShadowEnabled = false;
            _lightWasActive[i] = false;
        }
    }

    public void ApplyQualityPreset(QualityPreset preset, bool governorThrottled)
    {
        _effectiveQuality = preset ?? new QualityPreset();
        _governorThrottled = governorThrottled;

        // Micro-ember pool cap scaled cleanly from quality tier
        int emberCap = Math.Clamp(_effectiveQuality.MaxFireSmokeParticles / 10, 200, 2500);
        _emberPool?.Resize(emberCap);
        _boomSystem?.ApplyQualityPreset(_effectiveQuality, _governorThrottled);

        int voxelPyroCap = _effectiveQuality.Tier switch
        {
            QualityTier.Low => 900,
            QualityTier.Medium => 1500,
            QualityTier.High => 2200,
            QualityTier.Ultra => 2600,
            _ => 1800
        };
        if (_governorThrottled)
            voxelPyroCap = Math.Max(600, (int)(voxelPyroCap * 0.72f));
        _voxelPyro?.SetBudgetCap(voxelPyroCap);

        // Lightweight volumetric raymarch step count & Jacobi iterations per quality tier
        int raySteps = _effectiveQuality.Tier switch
        {
            QualityTier.Low => 20,
            QualityTier.Medium => 26,
            QualityTier.High => 32,
            QualityTier.Ultra => 40,
            _ => 30
        };
        if (_governorThrottled)
            raySteps = Math.Max(18, (int)(raySteps * 0.78f));

        string adapterName = RenderingServer.GetVideoAdapterName() ?? string.Empty;
        if (adapterName.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase) ||
            adapterName.Contains("lavapipe", StringComparison.OrdinalIgnoreCase) ||
            adapterName.Contains("swiftshader", StringComparison.OrdinalIgnoreCase))
        {
            raySteps = Math.Min(raySteps, 28);
        }

        _raymarchMaterial?.SetShaderParameter("u_step_count", raySteps);

        if (_pyro != null)
        {
            _pyro.JacobiIterations = _effectiveQuality.Tier switch
            {
                QualityTier.Low => 2,
                QualityTier.Medium => 2,
                QualityTier.High => 3,
                QualityTier.Ultra => 4,
                _ => 3
            };
        }

        _clustersDirty = true;
    }

    public void ApplyElementalConfig(ElementalConfig cfg)
    {
        _atmosphere = cfg ?? new ElementalConfig();
        _core.ApplyConfig(_atmosphere);

        SyncLightingMoodUniforms(_atmosphere.LightingPreset);

        if (_raymarchMaterial != null)
        {
            _raymarchMaterial.SetShaderParameter("u_turbulence", Math.Clamp(_atmosphere.CurlNoiseTurbulence, 0.1f, 3.0f));
            _raymarchMaterial.SetShaderParameter("u_smoke_density", Math.Clamp(_atmosphere.SmokeDensity * 0.92f, 0.1f, 3.0f));
            _raymarchMaterial.SetShaderParameter("u_steam_density", Math.Clamp(_atmosphere.SteamDensity * 1.30f, 0.1f, 3.0f));
        }

        if (_emberPool?.Material != null)
        {
            _emberPool.Material.SetShaderParameter("u_turbulence", Math.Clamp(_atmosphere.CurlNoiseTurbulence, 0f, 4f));
        }

        SyncWindToWorld();
    }

    private void OnLightingPresetChanged(LightingPresetKind preset)
    {
        SyncLightingMoodUniforms(preset);
    }

    private void SyncLightingMoodUniforms(LightingPresetKind preset)
    {
        float az = Mathf.DegToRad(_atmosphere.SunAzimuthDeg);
        float el = Mathf.DegToRad(_atmosphere.SunElevationDeg);
        Vector3 sunDir = Basis.FromEuler(new Vector3(-el, az, 0f)).Z.Normalized();

        Vector3 sunCol;
        Vector3 ambCol;
        switch (preset)
        {
            case LightingPresetKind.GoldenHourCinematic:
                sunCol = new Vector3(1.45f, 0.94f, 0.54f);
                ambCol = new Vector3(0.56f, 0.50f, 0.52f);
                break;
            case LightingPresetKind.DarkHolodeck:
                sunCol = new Vector3(0.72f, 0.90f, 1.15f);
                ambCol = new Vector3(0.18f, 0.36f, 0.52f);
                break;
            default: // DaylightPhotoStudio
                sunCol = new Vector3(1.22f, 1.18f, 1.10f);
                ambCol = new Vector3(0.62f, 0.68f, 0.78f);
                break;
        }

        if (_raymarchMaterial != null)
        {
            _raymarchMaterial.SetShaderParameter("u_sun_dir", sunDir);
            _raymarchMaterial.SetShaderParameter("u_sun_color", sunCol);
            _raymarchMaterial.SetShaderParameter("u_ambient_color", ambCol);
        }

        _emberPool?.Material?.SetShaderParameter("u_sun_dir", sunDir);
    }

    private void SyncWindToWorld()
    {
        Vector3 wind = CurrentWind;
        RenderingServer.GlobalShaderParameterSet("u_wind_vec", wind);
        SandboxServices.Instance?.TestbedPlate?.SetWindIndicator(wind);
    }

    private void SyncSolidObstaclesToPyro(IStructuralEngine? structural)
    {
        if (structural == null) return;
        structural.GetOccupancyGrid(
            _occupancyScratch,
            OccNx,
            OccNy,
            OccNz,
            ToGd(_pyro.WorldMin),
            OccCellSize
        );
        _pyro.UpdateSolidObstaclesFromOccupancy(
            _occupancyScratch,
            OccNx,
            OccNy,
            OccNz,
            _pyro.WorldMin,
            OccCellSize
        );
    }

    private void FeedActiveFiresIntoPyroVolume(float dt, float simTime)
    {
        var emitters = _core.LastActiveEmitters;
        if (emitters.Count == 0)
        {
            _fireEmitAccum = 0f;
            return;
        }

        // Inject at ~18 Hz cadence (matching 16Hz fluid solver) with accumulated dt so CPU stays minimal
        _fireEmitAccum += dt;
        if (_fireEmitAccum < 0.055f) return;
        float stepDt = MathF.Min(_fireEmitAccum, 0.14f);
        _fireEmitAccum = 0f;

        float smokeMult = Math.Clamp(_atmosphere.SmokeDensity, 0.25f, 2.0f);
        var wind = _core.CurrentWind;
        int stride = Math.Max(1, emitters.Count / 28);

        // Pass 1: Inject upper downwind-drifting dark charcoal smoke plumes
        for (int i = 0; i < emitters.Count; i += stride)
        {
            var e = emitters[i];
            if (e.IsPuddle)
            {
                float rad = Math.Clamp(e.Radius * 0.48f, 0.40f, 1.65f);
                float colH = Math.Clamp(1.15f + e.Radius * 0.92f + e.Intensity * 0.35f, 1.15f, 4.05f);
                _pyro.InjectBurningColumn(
                    e.WorldPos + new SysVec3(0f, 0.14f, 0f),
                    baseRadius: rad,
                    columnHeight: colH,
                    tempPeak: 2.55f,
                    fuelRate: 1.10f * e.Intensity,
                    smokeRate: Math.Clamp((0.85f + 0.85f * Math.Clamp(e.Radius / 2.2f, 0f, 1f)) * smokeMult, 0.75f, 1.75f),
                    upwardVel: 5.0f + 3.4f * Math.Clamp(e.Radius / 2.2f, 0f, 1f),
                    wind,
                    stepDt,
                    jitterPhase: simTime + i * 1.37f,
                    injectFlames: false,
                    injectSmoke: true
                );
            }
            else if (!e.IsDebris)
            {
                _pyro.InjectBurningColumn(
                    e.WorldPos,
                    baseRadius: 0.88f + 0.18f * Math.Clamp(e.Intensity, 0f, 1.2f),
                    columnHeight: Math.Clamp(3.1f + e.Intensity * 0.90f, 3.0f, 4.2f),
                    tempPeak: 2.55f,
                    fuelRate: 1.0f * e.Intensity,
                    smokeRate: Math.Clamp(1.55f * smokeMult, 1.30f, 1.80f),
                    upwardVel: 6.8f + e.Intensity * 2.2f,
                    wind,
                    stepDt,
                    jitterPhase: simTime + i * 0.79f,
                    injectFlames: false,
                    injectSmoke: true
                );
            }
        }

        // Pass 2: Inject vivid fiery orange-amber licking flames AFTER smoke
        for (int i = 0; i < emitters.Count; i += stride)
        {
            var e = emitters[i];
            if (e.IsPuddle)
            {
                float rad = Math.Clamp(e.Radius * 0.48f, 0.40f, 1.65f);
                float colH = Math.Clamp(1.15f + e.Radius * 0.92f + e.Intensity * 0.35f, 1.15f, 4.05f);
                _pyro.InjectBurningColumn(
                    e.WorldPos + new SysVec3(0f, 0.14f, 0f),
                    baseRadius: rad,
                    columnHeight: colH,
                    tempPeak: Math.Clamp(2.35f + e.Intensity * 0.32f, 2.35f, 2.75f),
                    fuelRate: 1.10f * e.Intensity,
                    smokeRate: 0f,
                    upwardVel: 5.0f + 3.4f * Math.Clamp(e.Radius / 2.2f, 0f, 1f),
                    wind,
                    stepDt,
                    jitterPhase: simTime + i * 1.37f,
                    injectFlames: true,
                    injectSmoke: false
                );
            }
            else if (e.IsDebris)
            {
                _pyro.InjectFireSource(
                    e.WorldPos + new SysVec3(0f, 0.25f, 0f),
                    radius: Math.Clamp(e.Radius * 0.78f, 0.65f, 1.15f),
                    tempRate: Math.Clamp(2.05f + e.Intensity * 0.45f, 2.0f, 2.60f),
                    fuelRate: 0.65f * e.Intensity,
                    smokeRate: 1.10f * e.Intensity * smokeMult,
                    upwardVel: 5.4f,
                    dt: stepDt,
                    jitterPhase: simTime + i * 2.11f
                );
            }
            else
            {
                _pyro.InjectBurningColumn(
                    e.WorldPos,
                    baseRadius: 0.88f + 0.18f * Math.Clamp(e.Intensity, 0f, 1.2f),
                    columnHeight: Math.Clamp(3.1f + e.Intensity * 0.90f, 3.0f, 4.2f),
                    tempPeak: Math.Clamp(2.35f + e.Intensity * 0.35f, 2.35f, 2.75f),
                    fuelRate: 1.0f * e.Intensity,
                    smokeRate: 0f,
                    upwardVel: 6.8f + e.Intensity * 2.2f,
                    wind,
                    stepDt,
                    jitterPhase: simTime + i * 0.79f,
                    injectFlames: true,
                    injectSmoke: false
                );
            }
        }
    }

    private void UploadPyroVolumeTexture()
    {
        if (_volumeTex == null || _sliceBytes.Length != _pyro.Nz)
            return;

        // Tight-fit the raymarch bounding box & shader active AABB so empty screen pixels never run the raymarcher!
        _pyro.GetActiveWorldBounds(out SysVec3 activeMinSys, out SysVec3 activeMaxSys);
        Vector3 activeMin = ToGd(activeMinSys);
        Vector3 activeMax = ToGd(activeMaxSys);
        Vector3 activeSize = activeMax - activeMin;
        if (_raymarchMaterial != null && activeSize.X > 0.05f && activeSize.Y > 0.05f && activeSize.Z > 0.05f)
        {
            _raymarchMaterial.SetShaderParameter("u_active_min", activeMin);
            _raymarchMaterial.SetShaderParameter("u_active_max", activeMax);
            if (_volumeMesh != null)
            {
                Vector3 fullSize = ToGd(_pyro.WorldSize);
                _volumeMesh.Position = (activeMin + activeMax) * 0.5f;
                _volumeMesh.Scale = new Vector3(
                    MathF.Max(0.01f, activeSize.X / MathF.Max(0.1f, fullSize.X)),
                    MathF.Max(0.01f, activeSize.Y / MathF.Max(0.1f, fullSize.Y)),
                    MathF.Max(0.01f, activeSize.Z / MathF.Max(0.1f, fullSize.Z)));
            }
        }

        _pyro.PackToRgbaHalfSlices(_sliceBytes);

        int minZ = _pyro.LastPackedMinZ;
        int maxZ = _pyro.LastPackedMaxZ;
        if (minZ > maxZ) return;

        int nx = _pyro.Nx;
        int ny = _pyro.Ny;
        for (int z = minZ; z <= maxZ; z++)
        {
            _sliceImages[z].SetData(nx, ny, false, Image.Format.Rgbah, _sliceBytes[z]);
        }

        _volumeTex.Update(_sliceImages);

        UploadDustTintTexture();
    }

    private void UploadDustTintTexture()
    {
        if (_tintTex == null || _tintSliceBytes.Length != _pyro.TintNz)
            return;

        _pyro.PackDustTintToRgb8Slices(_tintSliceBytes);
        int minZ = _pyro.LastPackedTintMinZ;
        int maxZ = _pyro.LastPackedTintMaxZ;
        if (minZ > maxZ) return;

        int tnx = _pyro.TintNx;
        int tny = _pyro.TintNy;
        for (int z = minZ; z <= maxZ; z++)
            _tintSliceImages[z].SetData(tnx, tny, false, Image.Format.Rgb8, _tintSliceBytes[z]);

        _tintTex.Update(_tintSliceImages);
    }

    private void ApplyStepOutput(ThermalStepOutput output, float simTime)
    {
        var services = SandboxServices.Instance;
        var structural = services?.Structural;
        var props = services?.Props;
        var rewind = services?.TimeRewind;

        if (structural != null)
        {
            for (int i = 0; i < output.VisualDeltas.Count; i++)
            {
                var d = output.VisualDeltas[i];
                structural.SetNodeThermalVisuals(d.NodeId, d.CharAmount, d.SootAmount, d.Wetness);
            }

            for (int i = 0; i < output.DamageCommands.Count; i++)
            {
                var dmg = output.DamageCommands[i];
                structural.ApplyDamage(dmg.NodeId, dmg.Damage, ToGd(dmg.WorldPos), Vector3.Zero);
            }
        }

        if (props != null)
        {
            for (int i = 0; i < output.PropHeatZones.Count; i++)
            {
                var hz = output.PropHeatZones[i];
                props.ApplyHeatToProps(ToGd(hz.WorldPos), hz.Radius, hz.HeatAmount);
            }
        }

        // Fire keeps eating loose wood splinters & rubble: Stage 1 → 2 → 3 → ash dust (thermal tick: impulse 0)
        if (structural != null && output.PropHeatZones.Count > 0
            && (simTime - _lastDebrisBurnSimTime >= DebrisBurnIntervalSec || simTime < _lastDebrisBurnSimTime))
        {
            _lastDebrisBurnSimTime = simTime;
            int zones = Math.Min(output.PropHeatZones.Count, 16);
            for (int i = 0; i < zones; i++)
            {
                var hz = output.PropHeatZones[i];
                structural.ApplyDamageToDebrisAt(ToGd(hz.WorldPos), MathF.Min(hz.Radius, 3.2f), 6.0f, 0f, false);
            }
        }

        for (int i = 0; i < output.SteamBursts.Count; i++)
        {
            var sb = output.SteamBursts[i];
            SpawnSteamBurst(ToGd(sb.WorldPos), sb.Intensity);
        }

        if (rewind != null)
        {
            for (int i = 0; i < output.NewlyIgnitedNodes.Count; i++)
            {
                int id = output.NewlyIgnitedNodes[i];
                rewind.RecordDiscreteEvent(RewindEventKind.FireIgnited, id, "{}");
            }
            for (int i = 0; i < output.NewlyExtinguishedNodes.Count; i++)
            {
                int id = output.NewlyExtinguishedNodes[i];
                rewind.RecordDiscreteEvent(RewindEventKind.FireExtinguished, id, "{}");
            }
        }
    }

    private void EmitMicroEmbers(float dt, float simTime)
    {
        var emitters = _core.LastActiveEmitters;
        if (emitters.Count == 0)
        {
            _emberSpawnAccum = 0f;
            return;
        }

        float maxRate = _emberPool.Capacity / 1.95f;
        if (_governorThrottled) maxRate *= 0.65f;

        float desiredRate = 0f;
        for (int i = 0; i < emitters.Count; i++)
        {
            var e = emitters[i];
            float mult = e.IsPuddle ? (2.2f + e.Radius * 0.6f) : (e.IsDebris ? 0.5f : 1.0f);
            desiredRate += 12.0f * e.Intensity * mult;
        }

        _emberSpawnAccum += MathF.Min(desiredRate, maxRate) * dt;
        int toSpawn = Math.Min((int)_emberSpawnAccum, 48);
        _emberSpawnAccum -= toSpawn;

        int emitterCount = emitters.Count;
        for (int i = 0; i < toSpawn; i++)
        {
            int idx = (int)(NextRandU32() % (uint)emitterCount);
            var e = emitters[idx];
            Vector3 basePos = ToGd(e.WorldPos);
            Vector3 offset = e.IsPuddle
                ? RandomOnDisc(e.Radius * 0.85f) + new Vector3(0f, 0.35f, 0f)
                : RandomInBox(e.Radius * 0.78f, 0.75f, e.Radius * 0.78f) + new Vector3(0f, 0.25f, 0f);

            SpawnMicroEmber(basePos + offset, simTime, e.Intensity);
        }
    }

    /// <summary>
    /// Spawns a razor-sharp 2-4cm incandescent hot ember spark drifting out of volumetric flames.
    /// </summary>
    private void SpawnMicroEmber(Vector3 worldPos, float simTime, float intensity)
    {
        float life = 1.15f + NextRand01() * 1.45f;
        float buoyancy = 3.8f + NextRand01() * 3.8f;
        // Strict 2-4.5cm micro-ember size — NEVER large sprite circles!
        float baseSize = 0.025f + NextRand01() * 0.022f;
        float intensityNorm = Math.Clamp(0.60f + intensity * 0.32f, 0.50f, 1.0f);
        float seed = NextRand01();
        float windDrag = 0.90f + NextRand01() * 0.50f;

        _emberPool.SpawnParticle(worldPos, simTime, life, buoyancy, baseSize, ModeEmber, intensityNorm, seed, windDrag);
    }

    private void UpdateBlastFlashes(float dt)
    {
        for (int i = _blastFlashes.Count - 1; i >= 0; i--)
        {
            var f = _blastFlashes[i];
            f.RemainingSec -= dt;
            if (f.RemainingSec <= 0f)
                _blastFlashes.RemoveAt(i);
            else
                _blastFlashes[i] = f;
        }
    }

    private void PruneScorchesAfterSimTime(float simTime)
    {
        for (int i = 0; i < _scorchMeshes.Count; i++)
        {
            if (_scorchMeshes[i].Visible && _scorchSpawnTimes[i] > simTime + 0.05f)
            {
                _scorchMeshes[i].Visible = false;
                _scorchSpawnTimes[i] = -999f;
            }
        }
    }

    private void UpdateFuelPuddleVisuals()
    {
        var puddles = _core.Puddles;
        int activeCount = Math.Min(puddles.Count, _puddleMeshes.Count);

        for (int i = 0; i < activeCount; i++)
        {
            var p = puddles[i];
            var mesh = _puddleMeshes[i];
            mesh.Visible = true;

            Vector3 n = p.SurfaceNormal.LengthSquared() > 1e-4f
                ? ToGd(p.SurfaceNormal).Normalized()
                : Vector3.Up;
            bool isWall = MathF.Abs(n.Y) < 0.55f;

            // Slight per-slot normal offset eliminates Z-fighting on overlapping floor/wall/roof slicks
            float offset = 0.028f + (i % 8) * 0.0022f;
            Vector3 pos = ToGd(p.WorldPos) + n * offset;
            if (!isWall && pos.Y < 0.028f)
                pos.Y = 0.028f + (i % 8) * 0.0018f;

            Basis orient = BuildSurfacePuddleBasis(n, isWall);
            float quadRadius = MathF.Max(p.TargetRadius, p.Radius) * 1.18f;
            float fillNorm = Math.Clamp(p.SmoothRadius / MathF.Max(0.10f, MathF.Max(p.TargetRadius, p.Radius)), 0.14f, 1.0f);

            mesh.GlobalTransform = new Transform3D(orient.Scaled(new Vector3(quadRadius, 1.0f, quadRadius)), pos);
            mesh.SetInstanceShaderParameter("u_life_norm", p.SmoothNormalizedLife);
            mesh.SetInstanceShaderParameter("u_seed", p.Seed);
            mesh.SetInstanceShaderParameter("u_wet_suppress", p.WetSuppression);
            mesh.SetInstanceShaderParameter("u_fill_norm", fillNorm);
            mesh.SetInstanceShaderParameter("u_wall_drip", isWall ? 1.0f : 0.0f);
        }

        for (int i = activeCount; i < _puddleMeshes.Count; i++)
            _puddleMeshes[i].Visible = false;
    }

    private static Basis BuildSurfacePuddleBasis(Vector3 normal, bool isWall)
    {
        Vector3 up = normal.LengthSquared() > 1e-6f ? normal.Normalized() : Vector3.Up;
        if (isWall)
        {
            // Local +Z points straight DOWN along the wall so fuel_puddle.gdshader drips downward!
            Vector3 down = Vector3.Down - up * Vector3.Down.Dot(up);
            down = down.LengthSquared() > 1e-4f ? down.Normalized() : Vector3.Down;
            Vector3 side = down.Cross(up).Normalized();
            return new Basis(side, up, down);
        }

        Vector3 refAxis = MathF.Abs(up.Y) < 0.95f ? Vector3.Up : Vector3.Right;
        Vector3 x = refAxis.Cross(up).Normalized();
        Vector3 z = x.Cross(up).Normalized();
        return new Basis(x, up, z);
    }

    private void UpdateDynamicFireLights(float dt, float simTime)
    {
        int maxLights = Math.Clamp(_effectiveQuality.MaxDynamicFireLights, 0, MaxFireLightPoolSize);
        int shadowLights = Math.Clamp(_effectiveQuality.ShadowCastingFireLights, 0, maxLights);

        if (_clustersDirty)
        {
            _core.ComputeFirelightClusters(maxLights, shadowLights, _lightClusters);
            _clustersDirty = false;
        }

        float smoothAlpha = 1.0f - MathF.Exp(-10.0f * dt);
        int slotIdx = 0;

        // Priority 1: Bright transient explosion fireball flash lights
        for (int b = 0; b < _blastFlashes.Count && slotIdx < maxLights; b++, slotIdx++)
        {
            var bf = _blastFlashes[b];
            var light = _fireLights[slotIdx];
            float life = Math.Clamp(bf.RemainingSec / MathF.Max(0.05f, bf.TotalSec), 0f, 1f);
            float decay = life * life;
            float flicker = 0.88f + 0.14f * MathF.Sin(simTime * 23.0f + bf.Phase);

            light.Visible = true;
            light.GlobalPosition = bf.WorldPos;
            light.OmniRange = bf.Range * (0.55f + 0.45f * life);
            light.LightEnergy = bf.Intensity * 3.4f * decay * flicker;
            light.LightColor = new Color(1.0f, 0.58f + 0.20f * life, 0.18f + 0.18f * life);
            light.ShadowEnabled = slotIdx < shadowLights;
            _lightSmoothPos[slotIdx] = bf.WorldPos;
            _lightWasActive[slotIdx] = true;
        }

        // Priority 2: Spatially clustered persistent fire & fuel puddle lights
        for (int c = 0; c < _lightClusters.Count && slotIdx < maxLights; c++, slotIdx++)
        {
            var cl = _lightClusters[c];
            var light = _fireLights[slotIdx];
            Vector3 targetPos = ToGd(cl.WorldPos);

            if (!_lightWasActive[slotIdx])
            {
                _lightSmoothPos[slotIdx] = targetPos;
                _lightWasActive[slotIdx] = true;
            }
            else
            {
                _lightSmoothPos[slotIdx] = _lightSmoothPos[slotIdx].Lerp(targetPos, smoothAlpha);
            }

            float phase = cl.FlickerPhase;
            float flicker = 0.86f
                          + 0.09f * MathF.Sin(simTime * 11.7f + phase)
                          + 0.06f * MathF.Sin(simTime * 19.3f + phase * 1.9f)
                          + 0.04f * MathF.Cos(simTime * 29.1f + phase * 3.1f);

            light.Visible = true;
            light.GlobalPosition = _lightSmoothPos[slotIdx] + new Vector3(0f, (flicker - 0.86f) * 0.45f, 0f);
            light.OmniRange = cl.Range * (0.94f + 0.08f * flicker);
            light.LightEnergy = cl.Intensity * 2.55f * flicker;
            light.LightColor = new Color(
                1.0f,
                Math.Clamp(0.46f + (flicker - 0.78f) * 0.45f, 0.38f, 0.62f),
                Math.Clamp(0.14f + (flicker - 0.78f) * 0.25f, 0.08f, 0.24f)
            );
            light.ShadowEnabled = slotIdx < shadowLights;
        }

        for (int i = slotIdx; i < _fireLights.Count; i++)
        {
            _fireLights[i].Visible = false;
            _fireLights[i].ShadowEnabled = false;
            _lightWasActive[i] = false;
        }
    }

    private void BuildVolumetricRaymarchPipeline()
    {
        int nx = _pyro.Nx;
        int ny = _pyro.Ny;
        int nz = _pyro.Nz;

        _sliceBytes = new byte[nz][];
        _sliceImages = new Godot.Collections.Array<Image>();
        int bytesPerSlice = nx * ny * 8; // RGBA16F (4 x uint16)

        for (int z = 0; z < nz; z++)
        {
            _sliceBytes[z] = new byte[bytesPerSlice];
            var img = Image.CreateFromData(nx, ny, false, Image.Format.Rgbah, _sliceBytes[z]);
            _sliceImages.Add(img);
        }

        _volumeTex = new ImageTexture3D();
        var err = _volumeTex.Create(Image.Format.Rgbah, nx, ny, nz, false, _sliceImages);
        if (err != Error.Ok)
            GD.PushWarning($"[ElementalFireEngine] ImageTexture3D.Create returned {err}");

        int tnx = _pyro.TintNx;
        int tny = _pyro.TintNy;
        int tnz = _pyro.TintNz;
        _tintSliceBytes = new byte[tnz][];
        _tintSliceImages = new Godot.Collections.Array<Image>();
        for (int z = 0; z < tnz; z++)
        {
            _tintSliceBytes[z] = new byte[tnx * tny * 3];
            _tintSliceImages.Add(Image.CreateFromData(tnx, tny, false, Image.Format.Rgb8, _tintSliceBytes[z]));
        }
        _tintTex = new ImageTexture3D();
        var tintErr = _tintTex.Create(Image.Format.Rgb8, tnx, tny, tnz, false, _tintSliceImages);
        if (tintErr != Error.Ok)
            GD.PushWarning($"[ElementalFireEngine] Dust tint ImageTexture3D.Create returned {tintErr}");

        var boxSize = ToGd(_pyro.WorldSize);
        var boxCenter = ToGd((_pyro.WorldMin + _pyro.WorldMax) * 0.5f);

        var boxMesh = new BoxMesh
        {
            Size = boxSize
        };

        Material mat;
        if (ResourceLoader.Exists(RaymarchShaderPath))
        {
            var shader = GD.Load<Shader>(RaymarchShaderPath);
            _raymarchMaterial = new ShaderMaterial
            {
                Shader = shader,
                RenderPriority = 6 // Composite cleanly after opaque & SSFR water, behind micro-embers
            };
            _raymarchMaterial.SetShaderParameter("u_volume_tex", _volumeTex);
            _raymarchMaterial.SetShaderParameter("u_dust_tint_tex", _tintTex);
            _raymarchMaterial.SetShaderParameter("u_vol_min", ToGd(_pyro.WorldMin));
            _raymarchMaterial.SetShaderParameter("u_vol_max", ToGd(_pyro.WorldMax));
            _raymarchMaterial.SetShaderParameter("u_dust_tint", new Vector3(_currentDustTint.R, _currentDustTint.G, _currentDustTint.B));
            mat = _raymarchMaterial;
        }
        else
        {
            mat = new StandardMaterial3D
            {
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                AlbedoColor = new Color(1f, 0.5f, 0.1f, 0.15f)
            };
        }

        _volumeMesh = new MeshInstance3D
        {
            Name = "VolumetricPyroRaymarchBox",
            Mesh = boxMesh,
            MaterialOverride = mat,
            Position = boxCenter,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            ExtraCullMargin = 500.0f,
            Visible = false
        };
        AddChild(_volumeMesh);
    }

    private void BuildMicroEmberPool()
    {
        var quadMesh = new QuadMesh
        {
            Size = new Vector2(1.0f, 1.0f)
        };

        var shader = ResourceLoader.Exists(EmberShaderPath)
            ? GD.Load<Shader>(EmberShaderPath)
            : null;

        ShaderMaterial? shaderMat = null;
        Material overrideMat;

        if (shader != null)
        {
            shaderMat = new ShaderMaterial
            {
                Shader = shader,
                RenderPriority = 7 // Render crisp tiny sparks cleanly over volumetric smoke
            };
            overrideMat = shaderMat;
        }
        else
        {
            overrideMat = new StandardMaterial3D
            {
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles,
                VertexColorUseAsAlbedo = true,
                RenderPriority = 7
            };
        }

        const int initialCap = 1024;
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = true,
            Mesh = quadMesh,
            InstanceCount = initialCap,
            VisibleInstanceCount = 0
        };

        var mmi = new MultiMeshInstance3D
        {
            Name = "MicroEmberVfxPool",
            Multimesh = mm,
            MaterialOverride = overrideMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            CustomAabb = new Aabb(new Vector3(-160f, -32f, -160f), new Vector3(320f, 180f, 320f)),
            Visible = false
        };
        AddChild(mmi);

        _emberPool = new ParticleRingPool(mmi, mm, shaderMat, initialCap);
    }

    private void BuildFuelPuddlePool()
    {
        var planeMesh = new PlaneMesh
        {
            Size = new Vector2(2.0f, 2.0f),
            SubdivideWidth = 1,
            SubdivideDepth = 1
        };

        Material mat;
        if (ResourceLoader.Exists(FuelPuddleShaderPath))
        {
            var shader = GD.Load<Shader>(FuelPuddleShaderPath);
            _puddleMaterial = new ShaderMaterial
            {
                Shader = shader,
                RenderPriority = -1
            };
            mat = _puddleMaterial;
        }
        else
        {
            mat = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.06f, 0.05f, 0.05f, 0.9f),
                EmissionEnabled = true,
                Emission = new Color(1.0f, 0.35f, 0.05f),
                EmissionEnergyMultiplier = 2.0f,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha
            };
        }

        var root = new Node3D
        {
            Name = "FuelPuddlePool",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(root);

        for (int i = 0; i < MaxPuddlePoolSize; i++)
        {
            var mi = new MeshInstance3D
            {
                Name = $"FuelPuddle_{i}",
                Mesh = planeMesh,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                Visible = false
            };
            root.AddChild(mi);
            _puddleMeshes.Add(mi);
        }
    }

    private void BuildGroundScorchPool()
    {
        var planeMesh = new PlaneMesh
        {
            Size = new Vector2(2.0f, 2.0f),
            SubdivideWidth = 1,
            SubdivideDepth = 1
        };

        Material mat;
        if (ResourceLoader.Exists(GroundScorchShaderPath))
        {
            var shader = GD.Load<Shader>(GroundScorchShaderPath);
            _scorchMaterial = new ShaderMaterial
            {
                Shader = shader,
                RenderPriority = -2 // Sit cleanly beneath fuel puddles & volumetric smoke
            };
            mat = _scorchMaterial;
        }
        else
        {
            mat = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.04f, 0.04f, 0.045f, 0.85f),
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha
            };
        }

        var root = new Node3D
        {
            Name = "GroundScorchPool",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(root);

        for (int i = 0; i < MaxScorchPoolSize; i++)
        {
            var mi = new MeshInstance3D
            {
                Name = $"GroundScorch_{i}",
                Mesh = planeMesh,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                Visible = false
            };
            root.AddChild(mi);
            _scorchMeshes.Add(mi);
            _scorchSpawnTimes[i] = -999f;
        }
    }

    private void BuildFireLightPool()
    {
        var root = new Node3D
        {
            Name = "DynamicFireLightPool",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(root);

        for (int i = 0; i < MaxFireLightPoolSize; i++)
        {
            var light = new OmniLight3D
            {
                Name = $"FireLight_{i}",
                LightColor = new Color(1.0f, 0.50f, 0.16f),
                LightEnergy = 2.0f,
                OmniRange = 10.0f,
                OmniAttenuation = 1.65f,
                ShadowEnabled = false,
                ShadowBias = 0.08f,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                Visible = false
            };
            root.AddChild(light);
            _fireLights.Add(light);
        }
    }

    private float GetSimTime() =>
        SandboxServices.Instance?.SimTime ?? (float)(Time.GetTicksMsec() * 0.001);

    private uint NextRandU32()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return x;
    }

    private float NextRand01() => (NextRandU32() & 0x00FFFFFFu) / 16777216.0f;

    private Vector3 RandomInSphere(float radius)
    {
        float u = NextRand01() * 2.0f - 1.0f;
        float theta = NextRand01() * Mathf.Tau;
        float r = MathF.Cbrt(NextRand01()) * radius;
        float s = MathF.Sqrt(MathF.Max(0f, 1.0f - u * u));
        return new Vector3(r * s * MathF.Cos(theta), r * u, r * s * MathF.Sin(theta));
    }

    private Vector3 RandomOnDisc(float radius)
    {
        float theta = NextRand01() * Mathf.Tau;
        float r = MathF.Sqrt(NextRand01()) * radius;
        return new Vector3(r * MathF.Cos(theta), 0f, r * MathF.Sin(theta));
    }

    private Vector3 RandomInBox(float halfX, float halfY, float halfZ) =>
        new(
            (NextRand01() * 2f - 1f) * halfX,
            (NextRand01() * 2f - 1f) * halfY,
            (NextRand01() * 2f - 1f) * halfZ
        );

    private static SysVec3 ToSys(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToGd(SysVec3 v) => new(v.X, v.Y, v.Z);

    /// <summary>
    /// Zero-GC ring-buffer GPU MultiMesh micro-ember spark emitter driven by <c>u_sim_time</c>.
    /// </summary>
    private sealed class ParticleRingPool
    {
        private readonly MultiMeshInstance3D _instanceNode;
        private readonly MultiMesh _multiMesh;
        private int _capacity;
        private int _writeCursor;
        private int _highWaterMark;
        private float _maxExpireSimTime;

        public ShaderMaterial? Material { get; }
        public int Capacity => _capacity;

        public ParticleRingPool(MultiMeshInstance3D node, MultiMesh multiMesh, ShaderMaterial? material, int capacity)
        {
            _instanceNode = node;
            _multiMesh = multiMesh;
            Material = material;
            _capacity = Math.Max(64, capacity);
        }

        public void SpawnParticle(
            Vector3 worldPos,
            float simTime,
            float lifetime,
            float buoyancy,
            float baseSize,
            float typeCode,
            float intensityNorm,
            float seed,
            float windDrag)
        {
            int slot = _writeCursor;
            _writeCursor = (slot + 1) % _capacity;

            _multiMesh.SetInstanceTransform(slot, new Transform3D(Basis.Identity, worldPos));
            _multiMesh.SetInstanceColor(slot, new Color(typeCode, intensityNorm, seed, windDrag));
            _multiMesh.SetInstanceCustomData(slot, new Color(simTime, lifetime, buoyancy, baseSize));

            if (_highWaterMark < _capacity)
            {
                _highWaterMark = Math.Max(_highWaterMark, slot + 1);
                _multiMesh.VisibleInstanceCount = _highWaterMark;
            }

            if (!_instanceNode.Visible)
                _instanceNode.Visible = true;

            float expire = simTime + lifetime + 0.15f;
            if (expire > _maxExpireSimTime)
                _maxExpireSimTime = expire;
        }

        public void UpdateIdleVisibility(float simTime, bool isRewinding)
        {
            if (!_instanceNode.Visible || isRewinding)
                return;

            if (simTime > _maxExpireSimTime)
            {
                Clear();
            }
        }

        public void Resize(int newCapacity)
        {
            int clamped = Math.Max(64, newCapacity);
            if (clamped == _capacity) return;

            _capacity = clamped;
            _multiMesh.InstanceCount = _capacity;
            _writeCursor = 0;
            _highWaterMark = 0;
            _maxExpireSimTime = 0f;
            _multiMesh.VisibleInstanceCount = 0;
            _instanceNode.Visible = false;
        }

        public void Clear()
        {
            _writeCursor = 0;
            _highWaterMark = 0;
            _maxExpireSimTime = 0f;
            _multiMesh.VisibleInstanceCount = 0;
            _instanceNode.Visible = false;
        }
    }

    /// <summary>
    /// Live adapter mapping <see cref="IStructuralEngine"/> onto <see cref="IThermalWorldView"/>
    /// using fast O(1) 2m grid AABB lookups with zero heap allocations.
    /// </summary>
    private sealed class StructuralThermalWorldView : IThermalWorldView
    {
        public bool TryGetNodeInfo(int nodeId, out ThermalNodeInfo info)
        {
            var services = SandboxServices.Instance;
            var structural = services?.Structural;
            var catalog = services?.Catalog;

            if (structural != null && catalog != null
                && structural.TryGetNodeInfo(nodeId, out GridPos pos, out _, out _, out string matId, out _))
            {
                var mat = catalog.GetMaterial(matId);
                info = new ThermalNodeInfo(
                    nodeId,
                    pos,
                    pos.ToWorldCenter(GridSizeMeters),
                    mat.Id,
                    mat,
                    mat.BaseHp
                );
                return true;
            }

            info = default;
            return false;
        }

        public bool TryGetNodeAt(GridPos gridPos, out int nodeId)
        {
            var structural = SandboxServices.Instance?.Structural;
            if (structural != null)
                return structural.TryGetNodeAt(gridPos, out nodeId);

            nodeId = -1;
            return false;
        }

        public void QueryNodesInSphere(SysVec3 center, float radius, List<ThermalNodeInfo> results)
        {
            results.Clear();
            var services = SandboxServices.Instance;
            var structural = services?.Structural;
            var catalog = services?.Catalog;
            if (structural == null || catalog == null || structural.StaticPieceCount == 0)
                return;

            float paddedRadius = radius + GridSizeMeters * 0.55f;
            int minX = (int)MathF.Floor((center.X - paddedRadius) / GridSizeMeters);
            int maxX = (int)MathF.Ceiling((center.X + paddedRadius) / GridSizeMeters);
            int minY = Math.Max(0, (int)MathF.Floor((center.Y - paddedRadius) / GridSizeMeters));
            int maxY = Math.Max(minY, (int)MathF.Ceiling((center.Y + paddedRadius) / GridSizeMeters));
            int minZ = (int)MathF.Floor((center.Z - paddedRadius) / GridSizeMeters);
            int maxZ = (int)MathF.Ceiling((center.Z + paddedRadius) / GridSizeMeters);

            float maxDistSq = paddedRadius * paddedRadius;

            for (int y = minY; y <= maxY; y++)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        var gp = new GridPos(x, y, z);
                        if (!structural.TryGetNodeAt(gp, out int nodeId))
                            continue;

                        SysVec3 worldCenter = gp.ToWorldCenter(GridSizeMeters);
                        if (SysVec3.DistanceSquared(center, worldCenter) > maxDistSq)
                            continue;

                        if (structural.TryGetNodeInfo(nodeId, out _, out _, out _, out string matId, out _))
                        {
                            var mat = catalog.GetMaterial(matId);
                            results.Add(new ThermalNodeInfo(
                                nodeId,
                                gp,
                                worldCenter,
                                mat.Id,
                                mat,
                                mat.BaseHp
                            ));
                        }
                    }
                }
            }
        }
    }
}
