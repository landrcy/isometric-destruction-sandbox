using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;
using SysVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Elemental;

/// <summary>
/// Engine 3 — Realistic Fire, Smoke, Wind, Steam, Embers, Charring &amp; Fuel Puddles.
/// Wraps pure-C# <see cref="ThermalHeatCore"/> (6 Hz sparse thermal solver), syncs global
/// <c>u_wind_vec</c> and the baseplate wind vane, pushes char/soot/wetness and progressive
/// burn damage to <see cref="IStructuralEngine"/>, heats props, and renders pooled GPU
/// curl-noise VFX (flames, ember sparks, tall wind-bent dark smoke plumes, dense bright-white
/// steam towers), iridescent fuel puddles, and spatially clustered flickering firelights.
/// </summary>
public partial class ElementalFireEngine : Node3D, IElementalFireEngine
{
    private const string FireCurlShaderPath = "res://assets/shaders/fire_curl_vfx.gdshader";
    private const string FuelPuddleShaderPath = "res://assets/shaders/fuel_puddle.gdshader";
    private const int MaxPuddlePoolSize = 24;
    private const int MaxFireLightPoolSize = 8;
    private const float GridSizeMeters = 2.0f;

    // Mode codes matching assets/shaders/fire_curl_vfx.gdshader
    private const float ModeFlame = 0.00f;
    private const float ModeEmber = 0.33f;
    private const float ModeSmoke = 0.66f;
    private const float ModeSteam = 1.00f;

    private ThermalHeatCore _core = null!;
    private readonly ThermalStepOutput _stepOutput = new();
    private readonly ThermalStepOutput _immediateOutput = new();
    private readonly List<FireLightCluster> _lightClusters = new(MaxFireLightPoolSize);

    private ParticleRingPool _smokePool = null!;
    private ParticleRingPool _flamePool = null!;
    private ParticleRingPool _steamPool = null!;
    private ParticleRingPool _emberPool = null!;

    private readonly List<MeshInstance3D> _puddleMeshes = new(MaxPuddlePoolSize);
    private ShaderMaterial? _puddleMaterial;

    private readonly List<OmniLight3D> _fireLights = new(MaxFireLightPoolSize);
    private readonly Vector3[] _lightSmoothPos = new Vector3[MaxFireLightPoolSize];
    private readonly bool[] _lightWasActive = new bool[MaxFireLightPoolSize];

    private QualityPreset _effectiveQuality = new();
    private ElementalConfig _atmosphere = new();
    private bool _governorThrottled;
    private bool _clustersDirty;

    private float _flameSpawnAccum;
    private float _smokeSpawnAccum;
    private float _emberSpawnAccum;
    private float _steamActivityDecay;
    private uint _rngState = 0x9E3779B9u;

    public ThermalHeatCore Core => _core;
    public float RecentSteamActivity => _steamActivityDecay;

    public Vector3 CurrentWind => ToGd(_core?.CurrentWind ?? SysVec3.Zero);
    public int BurningNodeCount => (_core?.BurningNodeCount ?? 0) + (_core?.ActivePuddleCount ?? 0);

    public override void _Ready()
    {
        // GPU VFX MultiMeshes, puddles, and flickering firelights update per render frame via u_sim_time.
        // Disable physics interpolation on this subtree to guarantee zero Godot MultiMesh interpolation warnings.
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;

        var services = SandboxServices.Instance;
        var catalog = services?.Catalog ?? SandboxDataCatalog.CreateDefaults();
        _atmosphere = catalog.Atmosphere ?? new ElementalConfig();
        _effectiveQuality = services?.GetCurrentEffectiveQuality() ?? catalog.QualityPresets[QualityTier.High];

        _core = new ThermalHeatCore(catalog, new StructuralThermalWorldView(), ThermalHeatCore.DefaultSolverHz);
        _core.ApplyConfig(_atmosphere);

        BuildParticlePools();
        BuildFuelPuddlePool();
        BuildFireLightPool();

        ApplyQualityPreset(_effectiveQuality, services?.Governor.IsThrottling ?? false);
        ApplyElementalConfig(_atmosphere);

        if (services != null)
            services.ElementalFire = this;

        SyncWindToWorld();
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance?.ElementalFire == this)
            SandboxServices.Instance.ElementalFire = null;
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        if (dt <= 0f) return;

        var services = SandboxServices.Instance;
        float simTime = services?.SimTime ?? (float)(Time.GetTicksMsec() * 0.001);
        bool isRewinding = services?.TimeRewind is { IsRewinding: true };

        _steamActivityDecay = MathF.Max(0f, _steamActivityDecay - dt * 1.4f);

        if (!isRewinding)
        {
            // Advance wind smoothly every frame + run sparse 6 Hz thermal solver
            int steps = _core.Advance(dt, _stepOutput);
            SyncWindToWorld();

            if (steps > 0)
            {
                ApplyStepOutput(_stepOutput, simTime);
                _clustersDirty = true;
            }

            EmitContinuousFireSmokeAndEmbers(dt, simTime);
        }
        else
        {
            // During Time Rewind, u_sim_time runs backwards so GPU VFX particles rewind naturally.
            SyncWindToWorld();
        }

        // Sleep idle particle pools once all emitted particles expire
        _smokePool.UpdateIdleVisibility(simTime, isRewinding);
        _flamePool.UpdateIdleVisibility(simTime, isRewinding);
        _steamPool.UpdateIdleVisibility(simTime, isRewinding);
        _emberPool.UpdateIdleVisibility(simTime, isRewinding);

        UpdateFuelPuddleVisuals();
        UpdateDynamicFireLights(dt, simTime);
    }

    public void IgniteAt(Vector3 worldPos, float radius, float heatAmount)
    {
        _immediateOutput.Clear();
        _core.IgniteAt(ToSys(worldPos), radius, heatAmount, _immediateOutput);

        float simTime = GetSimTime();
        ApplyStepOutput(_immediateOutput, simTime);

        // Immediate ignition eruption: wispy flames + tall rising dark smoke + hot ember shower
        int flashFlames = Math.Clamp((int)(radius * 5.0f * MathF.Min(2f, heatAmount)), 8, 40);
        int flashSmoke = Math.Clamp((int)(radius * 4.0f), 6, 30);
        int flashEmbers = Math.Clamp((int)(radius * 6.0f), 10, 44);
        float spawnRad = Math.Clamp(radius * 0.45f, 0.35f, 3.0f);

        for (int i = 0; i < flashFlames; i++)
        {
            Vector3 p = worldPos + RandomInSphere(spawnRad);
            SpawnFlameParticle(p, simTime, Math.Clamp(heatAmount, 0.65f, 1.85f), 1.10f);
        }
        for (int i = 0; i < flashSmoke; i++)
        {
            Vector3 p = worldPos + RandomInSphere(spawnRad * 1.1f) + new Vector3(0f, 0.85f, 0f);
            SpawnSmokeParticle(p, simTime, Math.Clamp(heatAmount, 0.7f, 1.6f), 1.20f);
        }
        for (int i = 0; i < flashEmbers; i++)
        {
            Vector3 p = worldPos + RandomInSphere(spawnRad * 0.9f) + new Vector3(0f, 0.35f, 0f);
            SpawnEmberParticle(p, simTime, Math.Clamp(heatAmount, 0.8f, 1.8f));
        }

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
            Vector3 center = ToGd(st.LastWorldCenter);
            for (int i = 0; i < 8; i++)
                SpawnFlameParticle(center + RandomInSphere(0.7f), simTime, 1.05f, 0.95f);
            for (int i = 0; i < 5; i++)
                SpawnSmokeParticle(center + RandomInSphere(0.8f) + new Vector3(0f, 0.85f, 0f), simTime, 0.95f, 1.05f);
            for (int i = 0; i < 6; i++)
                SpawnEmberParticle(center + RandomInSphere(0.7f), simTime, 1.1f);
            _clustersDirty = true;
        }
    }

    public void SpawnBurningFuelPuddle(Vector3 worldPos, float radius, float durationSec)
    {
        _core.SpawnBurningFuelPuddle(ToSys(worldPos), radius, durationSec);
        float simTime = GetSimTime();

        // Immediate splash ignition eruption with leaping flames, dark petroleum plume, and sparks
        int flames = Math.Clamp((int)(radius * 7.5f), 14, 44);
        int smoke = Math.Clamp((int)(radius * 5.5f), 10, 34);
        int embers = Math.Clamp((int)(radius * 6.5f), 12, 38);

        for (int i = 0; i < flames; i++)
        {
            Vector3 p = worldPos + RandomOnDisc(radius * 0.82f) + new Vector3(0f, 0.15f, 0f);
            SpawnFlameParticle(p, simTime, 1.55f, 1.25f);
        }
        for (int i = 0; i < smoke; i++)
        {
            Vector3 p = worldPos + RandomOnDisc(radius * 0.85f) + new Vector3(0f, 0.95f, 0f);
            SpawnSmokeParticle(p, simTime, 1.45f, 1.35f);
        }
        for (int i = 0; i < embers; i++)
        {
            Vector3 p = worldPos + RandomOnDisc(radius * 0.85f) + new Vector3(0f, 0.30f, 0f);
            SpawnEmberParticle(p, simTime, 1.50f);
        }

        UpdateFuelPuddleVisuals();
        _clustersDirty = true;
    }

    public void ApplyWaterCooling(Vector3 worldPos, float radius, float coolingStrength)
    {
        _immediateOutput.Clear();
        _core.ApplyWaterCooling(ToSys(worldPos), radius, coolingStrength, _immediateOutput);

        float simTime = GetSimTime();
        ApplyStepOutput(_immediateOutput, simTime);
        _clustersDirty = true;
    }

    public void SpawnSteamBurst(Vector3 worldPos, float intensity)
    {
        if (intensity <= 0.02f) return;

        float simTime = GetSimTime();
        float clamped = Math.Clamp(intensity, 0.15f, 3.0f);
        _steamActivityDecay = MathF.Min(4.0f, _steamActivityDecay + clamped * 0.45f);

        float budgetScale = Math.Clamp(_effectiveQuality.MaxFireSmokeParticles / 14000.0f, 0.30f, 1.75f);
        if (_governorThrottled) budgetScale *= 0.65f;

        // Dense bright-white billowing steam towers rising rapidly above quenched flames
        int count = Math.Clamp((int)MathF.Ceiling(clamped * 11.5f * budgetScale), 4, 34);
        float spread = 0.40f + clamped * 0.42f;

        for (int i = 0; i < count; i++)
        {
            float lift = NextRand01() * 1.15f;
            Vector3 p = worldPos + RandomInSphere(spread) + new Vector3(0f, lift, 0f);
            SpawnSteamParticle(p, simTime, clamped);
        }
    }

    public void ExtinguishAll()
    {
        _immediateOutput.Clear();
        _core.ExtinguishAll(_immediateOutput);

        var structural = SandboxServices.Instance?.Structural;
        if (structural != null)
        {
            foreach (var d in _immediateOutput.VisualDeltas)
                structural.SetNodeThermalVisuals(d.NodeId, 0f, 0f, 0f);
        }

        _smokePool.Clear();
        _flamePool.Clear();
        _steamPool.Clear();
        _emberPool.Clear();
        _lightClusters.Clear();
        _steamActivityDecay = 0f;

        for (int i = 0; i < _puddleMeshes.Count; i++)
            _puddleMeshes[i].Visible = false;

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

        int totalCap = Math.Clamp(_effectiveQuality.MaxFireSmokeParticles, 500, 30000);
        int smokeCap = (int)(totalCap * 0.40f);
        int flameCap = (int)(totalCap * 0.28f);
        int steamCap = (int)(totalCap * 0.22f);
        int emberCap = Math.Max(64, totalCap - smokeCap - flameCap - steamCap);

        _smokePool?.Resize(smokeCap);
        _flamePool?.Resize(flameCap);
        _steamPool?.Resize(steamCap);
        _emberPool?.Resize(emberCap);

        _clustersDirty = true;
    }

    public void ApplyElementalConfig(ElementalConfig cfg)
    {
        _atmosphere = cfg ?? new ElementalConfig();
        _core.ApplyConfig(_atmosphere);

        // Compute studio sun direction matching SandboxServices.ApplyStudioLighting()
        float az = Mathf.DegToRad(_atmosphere.SunAzimuthDeg);
        float el = Mathf.DegToRad(_atmosphere.SunElevationDeg);
        Vector3 sunDir = Basis.FromEuler(new Vector3(-el, az, 0f)).Z.Normalized();

        ApplyMaterialUniforms(_smokePool?.Material, sunDir);
        ApplyMaterialUniforms(_flamePool?.Material, sunDir);
        ApplyMaterialUniforms(_steamPool?.Material, sunDir);
        ApplyMaterialUniforms(_emberPool?.Material, sunDir);

        SyncWindToWorld();
    }

    private void ApplyMaterialUniforms(ShaderMaterial? mat, Vector3 sunDir)
    {
        if (mat == null) return;
        mat.SetShaderParameter("u_turbulence", Math.Clamp(_atmosphere.CurlNoiseTurbulence, 0f, 4f));
        mat.SetShaderParameter("u_smoke_density", Math.Clamp(_atmosphere.SmokeDensity, 0f, 2.5f));
        mat.SetShaderParameter("u_steam_density", Math.Clamp(_atmosphere.SteamDensity, 0f, 2.5f));
        mat.SetShaderParameter("u_sun_dir", sunDir);
    }

    private void SyncWindToWorld()
    {
        Vector3 wind = CurrentWind;
        RenderingServer.GlobalShaderParameterSet("u_wind_vec", wind);
        SandboxServices.Instance?.TestbedPlate?.SetWindIndicator(wind);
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

    private void EmitContinuousFireSmokeAndEmbers(float dt, float simTime)
    {
        var emitters = _core.LastActiveEmitters;
        if (emitters.Count == 0)
        {
            _flameSpawnAccum = 0f;
            _smokeSpawnAccum = 0f;
            _emberSpawnAccum = 0f;
            return;
        }

        // Sustain lush continuous plumes without overrunning ring buffers on any quality tier
        float flameMaxRate = _flamePool.Capacity / 0.85f;
        float smokeMaxRate = _smokePool.Capacity / 3.45f;
        float emberMaxRate = _emberPool.Capacity / 1.85f;
        if (_governorThrottled)
        {
            flameMaxRate *= 0.65f;
            smokeMaxRate *= 0.65f;
            emberMaxRate *= 0.65f;
        }

        float desiredFlameRate = 0f;
        float desiredSmokeRate = 0f;
        float desiredEmberRate = 0f;
        float smokeDensity = Math.Clamp(_atmosphere.SmokeDensity, 0.1f, 2.2f);

        for (int i = 0; i < emitters.Count; i++)
        {
            var e = emitters[i];
            float mult = e.IsPuddle ? (2.4f + e.Radius * 0.75f) : (e.IsDebris ? 0.55f : 1.0f);
            desiredFlameRate += 24.0f * e.Intensity * mult;
            desiredSmokeRate += 18.5f * e.Intensity * mult * smokeDensity;
            desiredEmberRate += 14.0f * e.Intensity * mult;
        }

        float flameRate = MathF.Min(desiredFlameRate, flameMaxRate);
        float smokeRate = MathF.Min(desiredSmokeRate, smokeMaxRate);
        float emberRate = MathF.Min(desiredEmberRate, emberMaxRate);

        _flameSpawnAccum += flameRate * dt;
        _smokeSpawnAccum += smokeRate * dt;
        _emberSpawnAccum += emberRate * dt;

        // Bound per-frame writes so CPU stays under 0.3ms even in giant infernos
        int flameToSpawn = Math.Min((int)_flameSpawnAccum, 130);
        int smokeToSpawn = Math.Min((int)_smokeSpawnAccum, 100);
        int emberToSpawn = Math.Min((int)_emberSpawnAccum, 70);
        _flameSpawnAccum -= flameToSpawn;
        _smokeSpawnAccum -= smokeToSpawn;
        _emberSpawnAccum -= emberToSpawn;

        int emitterCount = emitters.Count;

        for (int i = 0; i < flameToSpawn; i++)
        {
            int idx = (int)(NextRandU32() % (uint)emitterCount);
            var e = emitters[idx];
            Vector3 basePos = ToGd(e.WorldPos);
            Vector3 offset = e.IsPuddle
                ? RandomOnDisc(e.Radius * 0.80f) + new Vector3(0f, 0.18f, 0f)
                : RandomInBox(e.Radius * 0.72f, 0.60f, e.Radius * 0.72f);

            float sizeScale = e.IsPuddle ? 1.20f : (e.IsDebris ? 0.62f : 0.96f);
            SpawnFlameParticle(basePos + offset, simTime, e.Intensity, sizeScale);
        }

        for (int i = 0; i < smokeToSpawn; i++)
        {
            int idx = (int)(NextRandU32() % (uint)emitterCount);
            var e = emitters[idx];
            Vector3 basePos = ToGd(e.WorldPos);
            Vector3 offset = e.IsPuddle
                ? RandomOnDisc(e.Radius * 0.78f) + new Vector3(0f, 0.95f + NextRand01() * 0.55f, 0f)
                : RandomInBox(e.Radius * 0.70f, 0.65f, e.Radius * 0.70f) + new Vector3(0f, 0.90f + NextRand01() * 0.50f, 0f);

            float sizeScale = e.IsPuddle ? 1.32f : (e.IsDebris ? 0.75f : 1.05f);
            SpawnSmokeParticle(basePos + offset, simTime, e.Intensity, sizeScale);
        }

        for (int i = 0; i < emberToSpawn; i++)
        {
            int idx = (int)(NextRandU32() % (uint)emitterCount);
            var e = emitters[idx];
            Vector3 basePos = ToGd(e.WorldPos);
            Vector3 offset = e.IsPuddle
                ? RandomOnDisc(e.Radius * 0.85f) + new Vector3(0f, 0.35f, 0f)
                : RandomInBox(e.Radius * 0.75f, 0.75f, e.Radius * 0.75f) + new Vector3(0f, 0.30f, 0f);

            SpawnEmberParticle(basePos + offset, simTime, e.Intensity);
        }
    }

    private void SpawnFlameParticle(Vector3 worldPos, float simTime, float intensity, float sizeScale)
    {
        float life = 0.44f + NextRand01() * 0.44f;
        float buoyancy = (2.5f + NextRand01() * 2.1f) * (0.85f + intensity * 0.25f);
        float baseSize = (0.58f + NextRand01() * 0.48f) * sizeScale;
        float intensityNorm = Math.Clamp((intensity - 0.35f) / 1.5f, 0.18f, 1.0f);
        float seed = NextRand01();
        float windDrag = 0.42f + NextRand01() * 0.28f;

        _flamePool.SpawnParticle(worldPos, simTime, life, buoyancy, baseSize, ModeFlame, intensityNorm, seed, windDrag);
    }

    private void SpawnEmberParticle(Vector3 worldPos, float simTime, float intensity)
    {
        float life = 1.15f + NextRand01() * 1.25f;
        float buoyancy = 4.0f + NextRand01() * 3.6f;
        float baseSize = 0.14f + NextRand01() * 0.14f;
        float intensityNorm = Math.Clamp(0.55f + intensity * 0.35f, 0.45f, 1.0f);
        float seed = NextRand01();
        float windDrag = 0.88f + NextRand01() * 0.48f;

        _emberPool.SpawnParticle(worldPos, simTime, life, buoyancy, baseSize, ModeEmber, intensityNorm, seed, windDrag);
    }

    private void SpawnSmokeParticle(Vector3 worldPos, float simTime, float intensity, float sizeScale)
    {
        float life = 2.55f + NextRand01() * 1.65f;
        float buoyancy = 2.55f + NextRand01() * 1.85f;
        float baseSize = (0.95f + NextRand01() * 0.70f) * sizeScale;
        float intensityNorm = Math.Clamp(0.55f + intensity * 0.32f, 0.35f, 1.0f);
        float seed = NextRand01();
        float windDrag = 0.82f + NextRand01() * 0.44f;

        _smokePool.SpawnParticle(worldPos, simTime, life, buoyancy, baseSize, ModeSmoke, intensityNorm, seed, windDrag);
    }

    private void SpawnSteamParticle(Vector3 worldPos, float simTime, float intensity)
    {
        float life = 1.55f + NextRand01() * 1.20f;
        float buoyancy = 3.25f + NextRand01() * 2.25f;
        float baseSize = (0.88f + NextRand01() * 0.68f) * Math.Clamp(0.85f + intensity * 0.24f, 0.8f, 1.55f);
        float intensityNorm = Math.Clamp(0.62f + intensity * 0.28f, 0.50f, 1.0f);
        float seed = NextRand01();
        float windDrag = 0.62f + NextRand01() * 0.34f;

        _steamPool.SpawnParticle(worldPos, simTime, life, buoyancy, baseSize, ModeSteam, intensityNorm, seed, windDrag);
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
            mesh.GlobalPosition = new Vector3(p.WorldPos.X, p.WorldPos.Y + 0.03f, p.WorldPos.Z);
            float scale = p.Radius * 1.12f;
            mesh.Scale = new Vector3(scale, 1.0f, scale);
            mesh.SetInstanceShaderParameter("u_life_norm", p.NormalizedLife);
            mesh.SetInstanceShaderParameter("u_seed", p.Seed);
            mesh.SetInstanceShaderParameter("u_wet_suppress", p.WetSuppression);
        }

        for (int i = activeCount; i < _puddleMeshes.Count; i++)
            _puddleMeshes[i].Visible = false;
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

        int activeCount = Math.Min(maxLights, _lightClusters.Count);
        float smoothAlpha = 1.0f - MathF.Exp(-10.0f * dt);

        for (int i = 0; i < activeCount; i++)
        {
            var cl = _lightClusters[i];
            var light = _fireLights[i];
            Vector3 targetPos = ToGd(cl.WorldPos);

            if (!_lightWasActive[i])
            {
                _lightSmoothPos[i] = targetPos;
                _lightWasActive[i] = true;
            }
            else
            {
                _lightSmoothPos[i] = _lightSmoothPos[i].Lerp(targetPos, smoothAlpha);
            }

            // Organic multi-frequency firelight flicker
            float phase = cl.FlickerPhase;
            float flicker = 0.86f
                          + 0.09f * MathF.Sin(simTime * 11.7f + phase)
                          + 0.06f * MathF.Sin(simTime * 19.3f + phase * 1.9f)
                          + 0.04f * MathF.Cos(simTime * 29.1f + phase * 3.1f);

            light.Visible = true;
            light.GlobalPosition = _lightSmoothPos[i] + new Vector3(0f, (flicker - 0.86f) * 0.45f, 0f);
            light.OmniRange = cl.Range * (0.94f + 0.08f * flicker);
            light.LightEnergy = cl.Intensity * 2.45f * flicker;
            light.LightColor = new Color(
                1.0f,
                Math.Clamp(0.46f + (flicker - 0.78f) * 0.45f, 0.38f, 0.62f),
                Math.Clamp(0.14f + (flicker - 0.78f) * 0.25f, 0.08f, 0.24f)
            );
            light.ShadowEnabled = cl.CastShadows;
        }

        for (int i = activeCount; i < _fireLights.Count; i++)
        {
            _fireLights[i].Visible = false;
            _fireLights[i].ShadowEnabled = false;
            _lightWasActive[i] = false;
        }
    }

    private void BuildParticlePools()
    {
        var quadMesh = new QuadMesh
        {
            Size = new Vector2(1.0f, 1.0f)
        };

        var shader = ResourceLoader.Exists(FireCurlShaderPath)
            ? GD.Load<Shader>(FireCurlShaderPath)
            : null;

        // Render order: dark smoke backdrop (0) -> wispy flames (1) -> bright white steam towers (2) -> glowing sparks (3)
        _smokePool = CreateParticlePool("SmokeVfxPool", quadMesh, shader, renderPriority: 0, initialCap: 2048);
        _flamePool = CreateParticlePool("FlameVfxPool", quadMesh, shader, renderPriority: 1, initialCap: 1536);
        _steamPool = CreateParticlePool("SteamVfxPool", quadMesh, shader, renderPriority: 2, initialCap: 1024);
        _emberPool = CreateParticlePool("EmberVfxPool", quadMesh, shader, renderPriority: 3, initialCap: 512);
    }

    private ParticleRingPool CreateParticlePool(
        string nodeName,
        QuadMesh quadMesh,
        Shader? shader,
        int renderPriority,
        int initialCap)
    {
        ShaderMaterial? shaderMat = null;
        Material overrideMat;

        if (shader != null)
        {
            shaderMat = new ShaderMaterial
            {
                Shader = shader,
                RenderPriority = renderPriority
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
                RenderPriority = renderPriority
            };
        }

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
            Name = nodeName,
            Multimesh = mm,
            MaterialOverride = overrideMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            CustomAabb = new Aabb(new Vector3(-160f, -32f, -160f), new Vector3(320f, 180f, 320f)),
            Visible = false
        };
        AddChild(mmi);

        return new ParticleRingPool(mmi, mm, shaderMat, initialCap);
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
    /// Zero-GC ring-buffer GPU MultiMesh particle emitter driven by <c>u_sim_time</c>.
    /// Only newly spawned slots incur native writes; alive particles animate &amp; rewind 100% on GPU.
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

            // Pad grid search slightly so piece volumes straddling the sphere edge are never missed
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
