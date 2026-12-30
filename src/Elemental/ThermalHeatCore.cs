using System;
using System.Collections.Generic;
using System.Numerics;
using DestructionSandbox.Data;

namespace DestructionSandbox.Elemental;

/// <summary>
/// Read-only thermal snapshot of a structural node supplied to <see cref="ThermalHeatCore"/>.
/// Kept completely Godot-free so standalone .NET 8 unit tests can run deterministically.
/// </summary>
public readonly record struct ThermalNodeInfo(
    int NodeId,
    GridPos GridPos,
    Vector3 WorldCenter,
    string MaterialId,
    MaterialSpec Material,
    float BaseHp
);

/// <summary>
/// Spatial topology query interface bridging <see cref="ThermalHeatCore"/> to either
/// the live Godot <c>IStructuralEngine</c> or a lightweight pure-C# test world.
/// </summary>
public interface IThermalWorldView
{
    bool TryGetNodeInfo(int nodeId, out ThermalNodeInfo info);
    bool TryGetNodeAt(GridPos gridPos, out int nodeId);
    void QueryNodesInSphere(Vector3 center, float radius, List<ThermalNodeInfo> results);
}

/// <summary>
/// Default in-memory pure-C# structural world view for standalone unit tests and benchmarks.
/// </summary>
public sealed class SimpleThermalWorld : IThermalWorldView
{
    private readonly Dictionary<int, ThermalNodeInfo> _byId = new();
    private readonly Dictionary<GridPos, int> _byGrid = new();

    public float GridSizeMeters { get; set; } = 2.0f;

    public void RegisterNode(int nodeId, GridPos gridPos, MaterialSpec material, float? baseHpOverride = null)
    {
        var worldCenter = gridPos.ToWorldCenter(GridSizeMeters);
        var info = new ThermalNodeInfo(
            nodeId,
            gridPos,
            worldCenter,
            material.Id,
            material,
            baseHpOverride ?? material.BaseHp
        );
        _byId[nodeId] = info;
        _byGrid[gridPos] = nodeId;
    }

    public void RegisterNode(int nodeId, Vector3 worldCenter, MaterialSpec material, float? baseHpOverride = null)
    {
        var gridPos = GridPos.FromWorld(worldCenter, GridSizeMeters);
        var info = new ThermalNodeInfo(
            nodeId,
            gridPos,
            worldCenter,
            material.Id,
            material,
            baseHpOverride ?? material.BaseHp
        );
        _byId[nodeId] = info;
        _byGrid[gridPos] = nodeId;
    }

    public bool UnregisterNode(int nodeId)
    {
        if (!_byId.Remove(nodeId, out var info))
            return false;
        if (_byGrid.TryGetValue(info.GridPos, out int existing) && existing == nodeId)
            _byGrid.Remove(info.GridPos);
        return true;
    }

    public void Clear()
    {
        _byId.Clear();
        _byGrid.Clear();
    }

    public bool TryGetNodeInfo(int nodeId, out ThermalNodeInfo info) =>
        _byId.TryGetValue(nodeId, out info);

    public bool TryGetNodeAt(GridPos gridPos, out int nodeId) =>
        _byGrid.TryGetValue(gridPos, out nodeId);

    public void QueryNodesInSphere(Vector3 center, float radius, List<ThermalNodeInfo> results)
    {
        results.Clear();
        float rSq = radius * radius;
        foreach (var kv in _byId)
        {
            if (Vector3.DistanceSquared(center, kv.Value.WorldCenter) <= rSq)
                results.Add(kv.Value);
        }
    }
}

/// <summary>
/// Sparse per-node thermal state tracked only for nodes that have been heated, burned,
/// wetted, or exposed to smoke soot.
/// </summary>
public struct ThermalNodeState
{
    public int NodeId;
    public Vector3 LastWorldCenter;
    public float Heat;
    public float BurnProgress;
    public float CharAmount;
    public float SootAmount;
    public float Wetness;
    public float EdgeIntegrity;
    public bool IsBurning;
    public bool HasBurnedThrough;

    internal float LastReportedChar;
    internal float LastReportedSoot;
    internal float LastReportedWetness;
    internal bool LastReportedBurning;
}

/// <summary>
/// Active burning fuel puddle zone (typically spawned by Pressurized Fuel Tanks).
/// </summary>
public struct FuelPuddleState
{
    public int PuddleId;
    public Vector3 WorldPos;
    public Vector3 SurfaceNormal;
    public float Radius;
    public float InitialRadius;
    public float TargetRadius;
    public float SpreadDurationSec;
    public float ElapsedSec;
    public float VisualElapsedSec;
    public float TotalDurationSec;
    public float RemainingSec;
    public float VisualRemainingSec;
    public float WetSuppression;
    public float Seed;
    public float SpawnSimTime;

    public float NormalizedLife =>
        TotalDurationSec > 0.001f ? Math.Clamp(RemainingSec / TotalDurationSec, 0f, 1f) : 0f;

    public float SmoothNormalizedLife =>
        TotalDurationSec > 0.001f ? Math.Clamp(VisualRemainingSec / TotalDurationSec, 0f, 1f) : 0f;

    public float SpreadProgress =>
        SpreadDurationSec > 0.01f ? Math.Clamp(ElapsedSec / SpreadDurationSec, 0f, 1f) : 1f;

    public float SmoothSpreadProgress =>
        SpreadDurationSec > 0.01f ? Math.Clamp(VisualElapsedSec / SpreadDurationSec, 0f, 1f) : 1f;

    /// <summary>
    /// Smooth 60 FPS interpolated radius so puddle visuals glide seamlessly without 6 Hz stepping.
    /// </summary>
    public float SmoothRadius
    {
        get
        {
            if (SpreadDurationSec <= 0.01f || TargetRadius <= InitialRadius)
                return Radius;
            float sp = SmoothSpreadProgress;
            float ease = 1f - (1f - sp) * (1f - sp);
            return InitialRadius + (TargetRadius - InitialRadius) * ease;
        }
    }

    /// <summary>
    /// Smoothly grows flame intensity from a tight initial ignition (0.38x) to full blazing oil slick (1.0x)
    /// as the spilled fuel spreads outward across the surface.
    /// </summary>
    public float FireGrowthScale
    {
        get
        {
            if (SpreadDurationSec <= 0.01f) return 1.0f;
            float sp = SpreadProgress;
            float ease = 1f - (1f - sp) * (1f - sp);
            return 0.38f + 0.62f * ease;
        }
    }

    public float HeatIntensity
    {
        get
        {
            float life = NormalizedLife;
            if (life <= 0f) return 0f;
            float burnout = life < 0.25f ? life / 0.25f : 1.0f;
            float rampIn = SpreadDurationSec > 0.01f
                ? FireGrowthScale
                : (life > 0.94f ? Math.Clamp((1f - life) / 0.06f, 0.35f, 1f) : 1.0f);
            return burnout * rampIn * (1f - WetSuppression * 0.45f);
        }
    }
}

/// <summary>
/// Active burning/smoldering debris chunk tracked in the sparse thermal simulation.
/// </summary>
public struct BurningDebrisState
{
    public int DebrisId;
    public Vector3 WorldPos;
    public float Heat;
    public float Radius;
    public float TotalDurationSec;
    public float RemainingSec;
}

public readonly record struct ThermalDamageCommand(
    int NodeId,
    float Damage,
    Vector3 WorldPos,
    float EdgeIntegrity,
    bool IsBurnThrough
);

public readonly record struct SteamBurstEvent(
    Vector3 WorldPos,
    float Intensity
);

public readonly record struct PropHeatCommand(
    Vector3 WorldPos,
    float Radius,
    float HeatAmount
);

public readonly record struct FireEmitterSample(
    Vector3 WorldPos,
    float Intensity,
    float Radius,
    bool IsPuddle,
    bool IsDebris
);

public readonly record struct FireLightCluster(
    Vector3 WorldPos,
    float Intensity,
    float Range,
    float FlickerPhase,
    bool CastShadows
);

/// <summary>
/// Reusable, zero-allocation output container filled on each fixed thermal step.
/// </summary>
public sealed class ThermalStepOutput
{
    public List<FireStateDelta> VisualDeltas { get; } = new(64);
    public List<ThermalDamageCommand> DamageCommands { get; } = new(64);
    public List<SteamBurstEvent> SteamBursts { get; } = new(32);
    public List<PropHeatCommand> PropHeatZones { get; } = new(32);
    public List<int> NewlyIgnitedNodes { get; } = new(16);
    public List<int> NewlyExtinguishedNodes { get; } = new(16);
    public List<FireEmitterSample> ActiveEmitters { get; } = new(64);
    public float TotalSteamActivity { get; set; }

    public void Clear()
    {
        VisualDeltas.Clear();
        DamageCommands.Clear();
        SteamBursts.Clear();
        PropHeatZones.Clear();
        NewlyIgnitedNodes.Clear();
        NewlyExtinguishedNodes.Clear();
        ActiveEmitters.Clear();
        TotalSteamActivity = 0f;
    }
}

/// <summary>
/// Pure-C# Engine 3 Sparse Thermal &amp; Wind Core.
/// Tracks ONLY active warm/burning/wet/sooty structural nodes, burning debris, and fuel puddles,
/// running a deterministic 4-10 Hz (default 6 Hz) thermal solver with zero CPU cost when idle.
/// </summary>
public sealed class ThermalHeatCore
{
    public const float DefaultSolverHz = 6.0f;
    public const float MinSolverHz = 4.0f;
    public const float MaxSolverHz = 10.0f;
    public const int MaxSubstepsPerAdvance = 4;

    private readonly SandboxDataCatalog _catalog;
    private readonly SimpleThermalWorld? _ownedWorld;
    private IThermalWorldView _world;

    // Sparse tracking structures:
    // _nodeStates preserves persistent visual marks (char/soot) on touched nodes,
    // while _activeNodeIds contains ONLY nodes actively heating, burning, cooling, or drying.
    private readonly Dictionary<int, ThermalNodeState> _nodeStates = new(128);
    private readonly HashSet<int> _activeNodeIds = new(128);
    private readonly List<FuelPuddleState> _puddles = new(16);
    private readonly List<BurningDebrisState> _debris = new(32);

    // Reusable per-step scratch buffers (zero GC allocations in steady state)
    private readonly List<int> _activeSnapshot = new(128);
    private readonly List<ThermalNodeInfo> _queryBuf = new(128);
    private readonly Dictionary<int, float> _pendingHeat = new(128);
    private readonly Dictionary<int, float> _pendingSoot = new(128);
    private readonly List<FireEmitterSample> _cachedEmitters = new(64);
    private readonly List<ClusterAccum> _clusterScratch = new(32);

    private float _solverHz = DefaultSolverHz;
    private float _accumulatorSec;
    private int _nextPuddleId = 1;
    private int _nextAutoDebrisId = -1;

    private struct ClusterAccum
    {
        public Vector3 WeightedPosSum;
        public float WeightSum;
        public float PeakIntensity;
        public float MaxRadius;
        public float PhaseSum;
        public int Count;
    }

    public ElementalConfig Config { get; private set; }
    public float WindTimeSec { get; private set; }
    public Vector3 CurrentWind { get; private set; }
    public int BurningNodeCount { get; private set; }
    public int ActiveThermalNodeCount => _activeNodeIds.Count;
    public int TrackedNodeCount => _nodeStates.Count;
    public int ActivePuddleCount => _puddles.Count;
    public int ActiveDebrisCount => _debris.Count;
    public bool IsIdle => _activeNodeIds.Count == 0 && _puddles.Count == 0 && _debris.Count == 0;
    public bool SpawnSmolderingEmbersOnBreak { get; set; } = true;

    public float SolverHz
    {
        get => _solverHz;
        set => _solverHz = Math.Clamp(value, MinSolverHz, MaxSolverHz);
    }

    public float FixedStepSec => 1.0f / _solverHz;

    public IReadOnlyList<FuelPuddleState> Puddles => _puddles;
    public IReadOnlyList<BurningDebrisState> BurningDebris => _debris;
    public IReadOnlyList<FireEmitterSample> LastActiveEmitters => _cachedEmitters;

    public ThermalHeatCore(SandboxDataCatalog? catalog = null, IThermalWorldView? worldView = null, float solverHz = DefaultSolverHz)
    {
        _catalog = catalog ?? SandboxDataCatalog.CreateDefaults();
        Config = _catalog.Atmosphere ?? new ElementalConfig();
        _solverHz = Math.Clamp(solverHz, MinSolverHz, MaxSolverHz);

        if (worldView != null)
        {
            _world = worldView;
        }
        else
        {
            _ownedWorld = new SimpleThermalWorld();
            _world = _ownedWorld;
        }

        UpdateWind(0f);
    }

    public void SetWorldView(IThermalWorldView worldView)
    {
        _world = worldView ?? throw new ArgumentNullException(nameof(worldView));
    }

    public void ApplyConfig(ElementalConfig cfg)
    {
        Config = cfg ?? new ElementalConfig();
        UpdateWind(0f);
    }

    /// <summary>
    /// Helper for pure-C# unit tests using the default internal <see cref="SimpleThermalWorld"/>.
    /// </summary>
    public void RegisterNode(int nodeId, GridPos gridPos, string materialId, float? baseHpOverride = null)
    {
        if (_ownedWorld == null)
            throw new InvalidOperationException("RegisterNode is only available when using the built-in SimpleThermalWorld.");
        var mat = _catalog.GetMaterial(materialId);
        _ownedWorld.RegisterNode(nodeId, gridPos, mat, baseHpOverride);
    }

    /// <summary>
    /// Helper for pure-C# unit tests using arbitrary world positions.
    /// </summary>
    public void RegisterNode(int nodeId, Vector3 worldCenter, string materialId, float? baseHpOverride = null)
    {
        if (_ownedWorld == null)
            throw new InvalidOperationException("RegisterNode is only available when using the built-in SimpleThermalWorld.");
        var mat = _catalog.GetMaterial(materialId);
        _ownedWorld.RegisterNode(nodeId, worldCenter, mat, baseHpOverride);
    }

    public bool UnregisterNode(int nodeId)
    {
        RemoveNodeState(nodeId);
        return _ownedWorld?.UnregisterNode(nodeId) ?? false;
    }

    public void RemoveNodeState(int nodeId)
    {
        if (_nodeStates.Remove(nodeId, out var prev) && prev.IsBurning)
            BurningNodeCount = Math.Max(0, BurningNodeCount - 1);
        _activeNodeIds.Remove(nodeId);
    }

    public bool TryGetNodeState(int nodeId, out ThermalNodeState state) =>
        _nodeStates.TryGetValue(nodeId, out state);

    /// <summary>
    /// Smoothly updates the global horizontal wind vector with harmonic gusts.
    /// Safe to call every render frame for smooth wind-vane and shader advection.
    /// </summary>
    public Vector3 UpdateWind(float deltaSec)
    {
        if (deltaSec > 0f)
            WindTimeSec += deltaSec;

        float baseSpeed = MathF.Max(0f, Config.WindSpeed);
        float gustAmp = MathF.Max(0f, Config.WindGustAmplitude);
        float omega = 2.0f * MathF.PI * MathF.Max(0.01f, Config.WindGustFreq);

        // Multi-harmonic smooth gusts bounded within [-1, +1]
        float gustWave = 0.65f * MathF.Sin(WindTimeSec * omega)
                       + 0.25f * MathF.Sin(WindTimeSec * omega * 1.73f + 1.1f)
                       + 0.10f * MathF.Cos(WindTimeSec * omega * 0.47f + 2.4f);

        float speed = MathF.Max(0f, baseSpeed + gustAmp * gustWave);

        // Subtle directional meander scaled by gust ratio (0 when WindGustAmplitude == 0)
        float gustRatio = gustAmp > 0.0001f ? Math.Clamp(gustAmp / MathF.Max(1.0f, baseSpeed), 0f, 1f) : 0f;
        float meanderRad = 0.14f * gustRatio * MathF.Sin(WindTimeSec * omega * 0.61f + 0.7f);
        float dirRad = Config.WindDirectionDeg * (MathF.PI / 180.0f) + meanderRad;

        CurrentWind = new Vector3(MathF.Cos(dirRad) * speed, 0f, MathF.Sin(dirRad) * speed);
        return CurrentWind;
    }

    /// <summary>
    /// Advances wind continuously and steps the sparse thermal solver at fixed <see cref="SolverHz"/>.
    /// Returns the number of fixed thermal steps executed (0 when idle or awaiting next fixed tick).
    /// </summary>
    public int Advance(float deltaSec, ThermalStepOutput output)
    {
        output.Clear();
        if (deltaSec <= 0f)
            return 0;

        UpdateWind(deltaSec);

        // Zero CPU cost when no active thermal nodes, debris, or puddles exist.
        if (IsIdle)
        {
            _accumulatorSec = 0f;
            _cachedEmitters.Clear();
            return 0;
        }

        // Smooth 60 FPS continuous puddle spread & life interpolation (eliminates 6 Hz stair-stepping!)
        for (int i = 0; i < _puddles.Count; i++)
        {
            var p = _puddles[i];
            p.VisualElapsedSec += deltaSec;
            p.VisualRemainingSec = MathF.Max(0f, p.VisualRemainingSec - deltaSec);
            _puddles[i] = p;
        }

        _accumulatorSec += MathF.Min(deltaSec, FixedStepSec * MaxSubstepsPerAdvance);
        int steps = 0;
        float stepDt = FixedStepSec;

        while (_accumulatorSec >= stepDt && steps < MaxSubstepsPerAdvance)
        {
            _accumulatorSec -= stepDt;
            StepFixedInternal(stepDt, output, clearOutput: steps == 0);
            steps++;
            if (IsIdle)
            {
                _accumulatorSec = 0f;
                break;
            }
        }

        return steps;
    }

    /// <summary>
    /// Executes a single deterministic thermal solver step of duration <paramref name="fixedDt"/>.
    /// Useful for standalone unit tests and fixed-step benchmarks.
    /// </summary>
    public void StepFixed(float fixedDt, ThermalStepOutput output, bool advanceWind = true)
    {
        if (advanceWind)
            UpdateWind(fixedDt);
        StepFixedInternal(fixedDt, output, clearOutput: true);
    }

    public bool IgniteNode(int nodeId, float heatAmount = 1.0f, ThermalStepOutput? immediateOutput = null)
    {
        if (heatAmount <= 0f) return false;
        if (!_world.TryGetNodeInfo(nodeId, out var info))
            return false;

        var state = GetOrCreateNodeState(nodeId, info.WorldCenter);
        bool wasBurning = state.IsBurning;

        float remainingHeat = ApplyWetnessEvaporation(ref state, heatAmount, info.WorldCenter, immediateOutput);
        state.Heat = Math.Clamp(state.Heat + remainingHeat, 0f, 2.8f);

        if (!state.IsBurning
            && info.Material.Flammability > 0.01f
            && state.Wetness <= 0.05f
            && state.Heat >= info.Material.IgnitionHeat)
        {
            state.IsBurning = true;
            state.Heat = MathF.Max(state.Heat, MathF.Max(1.0f, info.Material.IgnitionHeat + 0.35f));
            BurningNodeCount++;
            immediateOutput?.NewlyIgnitedNodes.Add(nodeId);
            _cachedEmitters.Add(new FireEmitterSample(info.WorldCenter, 1.05f, 1.15f, IsPuddle: false, IsDebris: false));
        }

        _activeNodeIds.Add(nodeId);
        EmitDeltaIfChanged(ref state, forceEmit: !wasBurning && state.IsBurning, immediateOutput);
        _nodeStates[nodeId] = state;

        return state.IsBurning;
    }

    public int IgniteAt(Vector3 worldPos, float radius, float heatAmount, ThermalStepOutput? immediateOutput = null)
    {
        if (radius <= 0.01f || heatAmount <= 0f)
            return 0;

        _world.QueryNodesInSphere(worldPos, radius, _queryBuf);
        int ignitedCount = 0;

        for (int i = 0; i < _queryBuf.Count; i++)
        {
            var info = _queryBuf[i];
            float dist = Vector3.Distance(worldPos, info.WorldCenter);
            if (dist > radius) continue;

            float falloff = Math.Clamp(1.0f - (dist / radius), 0.18f, 1.0f);
            float localHeat = heatAmount * falloff;

            var state = GetOrCreateNodeState(info.NodeId, info.WorldCenter);
            bool wasBurning = state.IsBurning;

            // Blast / fire splash deposits immediate scorch soot on nearby masonry, concrete, and wood.
            if (info.Material.SootSusceptibility > 0.01f)
            {
                float flashSoot = falloff * info.Material.SootSusceptibility * Math.Clamp(heatAmount * 0.24f, 0f, 0.38f);
                state.SootAmount = Math.Clamp(state.SootAmount + flashSoot, 0f, 1f);
            }

            float remainingHeat = ApplyWetnessEvaporation(ref state, localHeat, info.WorldCenter, immediateOutput);
            state.Heat = Math.Clamp(state.Heat + remainingHeat, 0f, 2.8f);

            if (!state.IsBurning
                && info.Material.Flammability > 0.01f
                && state.Wetness <= 0.05f
                && state.Heat >= info.Material.IgnitionHeat)
            {
                state.IsBurning = true;
                state.Heat = MathF.Max(state.Heat, MathF.Max(1.0f, info.Material.IgnitionHeat + 0.35f));
                BurningNodeCount++;
                ignitedCount++;
                immediateOutput?.NewlyIgnitedNodes.Add(info.NodeId);
                _cachedEmitters.Add(new FireEmitterSample(info.WorldCenter, 1.05f, 1.15f, IsPuddle: false, IsDebris: false));
            }

            _activeNodeIds.Add(info.NodeId);
            EmitDeltaIfChanged(ref state, forceEmit: true, immediateOutput);
            _nodeStates[info.NodeId] = state;
        }

        return ignitedCount;
    }

    public int SpawnBurningFuelPuddle(Vector3 worldPos, float radius, float durationSec, float spawnSimTime = 0f)
    {
        float clampedRadius = Math.Clamp(radius, 0.75f, 14.0f);
        return SpawnSpreadingFuelPuddle(worldPos, clampedRadius, clampedRadius, 0f, durationSec, spawnSimTime);
    }

    public int SpawnSpreadingFuelPuddle(
        Vector3 worldPos,
        float initialRadius,
        float targetRadius,
        float spreadDurationSec,
        float durationSec,
        float spawnSimTime = 0f,
        Vector3? surfaceNormal = null)
    {
        float clampedTarget = Math.Clamp(targetRadius, 0.55f, 14.0f);
        float clampedInitial = Math.Clamp(initialRadius, 0.25f, clampedTarget);
        float clampedSpread = Math.Clamp(spreadDurationSec, 0f, 15.0f);
        float clampedDuration = Math.Clamp(durationSec, 1.0f, 120.0f);
        Vector3 norm = surfaceNormal.HasValue && surfaceNormal.Value.LengthSquared() > 1e-4f
            ? Vector3.Normalize(surfaceNormal.Value)
            : Vector3.UnitY;

        // Merge with an overlapping existing puddle ONLY on the same surface plane & orientation!
        for (int i = 0; i < _puddles.Count; i++)
        {
            var existing = _puddles[i];
            Vector3 exNorm = existing.SurfaceNormal.LengthSquared() > 1e-4f
                ? Vector3.Normalize(existing.SurfaceNormal)
                : Vector3.UnitY;
            if (Vector3.Dot(exNorm, norm) < 0.78f)
                continue;

            float dist3d = Vector3.Distance(existing.WorldPos, worldPos);
            float normalPlaneSep = MathF.Abs(Vector3.Dot(worldPos - existing.WorldPos, exNorm));
            float mergeThreshold = MathF.Max(existing.TargetRadius, existing.Radius) * 0.45f;
            if (dist3d < mergeThreshold && normalPlaneSep < 0.42f)
            {
                existing.TargetRadius = MathF.Max(existing.TargetRadius, clampedTarget);
                existing.Radius = MathF.Max(existing.Radius, clampedInitial);
                existing.TotalDurationSec = MathF.Max(existing.TotalDurationSec, clampedDuration);
                existing.RemainingSec = MathF.Max(existing.RemainingSec, clampedDuration);
                existing.VisualRemainingSec = MathF.Max(existing.VisualRemainingSec, clampedDuration);
                existing.WetSuppression = 0f;
                if (spawnSimTime > 0f && existing.SpawnSimTime <= 0f)
                    existing.SpawnSimTime = spawnSimTime;
                _puddles[i] = existing;
                return existing.PuddleId;
            }
        }

        int id = _nextPuddleId++;
        float seed = ((id * 73856093) & 0xFFFF) / 65535.0f;
        var created = new FuelPuddleState
        {
            PuddleId = id,
            WorldPos = worldPos,
            SurfaceNormal = norm,
            Radius = clampedInitial,
            InitialRadius = clampedInitial,
            TargetRadius = clampedTarget,
            SpreadDurationSec = clampedSpread,
            ElapsedSec = 0f,
            VisualElapsedSec = 0f,
            TotalDurationSec = clampedDuration,
            RemainingSec = clampedDuration,
            VisualRemainingSec = clampedDuration,
            WetSuppression = 0f,
            Seed = seed,
            SpawnSimTime = spawnSimTime
        };
        _puddles.Add(created);
        _cachedEmitters.Add(new FireEmitterSample(worldPos, created.HeatIntensity * 1.45f, clampedInitial, IsPuddle: true, IsDebris: false));

        return id;
    }

    /// <summary>
    /// Removes fuel puddles (and auto-spawned smoldering embers) that were created after
    /// <paramref name="simTime"/> so Time Rewind cleanly hides unborn puddles when scrubbing back.
    /// </summary>
    public int PrunePuddlesAfterSimTime(float simTime)
    {
        int removed = 0;
        for (int i = _puddles.Count - 1; i >= 0; i--)
        {
            if (_puddles[i].SpawnSimTime > simTime + 0.05f)
            {
                _puddles.RemoveAt(i);
                removed++;
            }
        }
        return removed;
    }

    public void RegisterBurningDebris(int debrisId, Vector3 worldPos, float heat = 0.85f, float durationSec = 5.0f, float radius = 0.9f)
    {
        for (int i = 0; i < _debris.Count; i++)
        {
            if (_debris[i].DebrisId == debrisId)
            {
                var d = _debris[i];
                d.WorldPos = worldPos;
                d.Heat = MathF.Max(d.Heat, heat);
                d.RemainingSec = MathF.Max(d.RemainingSec, durationSec);
                d.TotalDurationSec = MathF.Max(d.TotalDurationSec, durationSec);
                d.Radius = MathF.Max(0.4f, radius);
                _debris[i] = d;
                return;
            }
        }

        _debris.Add(new BurningDebrisState
        {
            DebrisId = debrisId,
            WorldPos = worldPos,
            Heat = Math.Clamp(heat, 0.1f, 2.0f),
            Radius = MathF.Max(0.4f, radius),
            TotalDurationSec = MathF.Max(0.5f, durationSec),
            RemainingSec = MathF.Max(0.5f, durationSec)
        });
    }

    public void UpdateBurningDebrisPosition(int debrisId, Vector3 worldPos)
    {
        for (int i = 0; i < _debris.Count; i++)
        {
            if (_debris[i].DebrisId == debrisId)
            {
                var d = _debris[i];
                d.WorldPos = worldPos;
                _debris[i] = d;
                return;
            }
        }
    }

    public void RemoveBurningDebris(int debrisId)
    {
        for (int i = _debris.Count - 1; i >= 0; i--)
        {
            if (_debris[i].DebrisId == debrisId)
            {
                _debris.RemoveAt(i);
                return;
            }
        }
    }

    /// <summary>
    /// Applies water cooling &amp; wetting across structural nodes, burning debris, and fuel puddles.
    /// Raises <c>Wetness</c>, extinguishes flames, and emits steam bursts wherever water meets hot surfaces.
    /// </summary>
    public int ApplyWaterCooling(Vector3 worldPos, float radius, float coolingStrength, ThermalStepOutput? output = null)
    {
        if (radius <= 0.01f || coolingStrength <= 0f)
            return 0;

        int extinguished = 0;
        _world.QueryNodesInSphere(worldPos, radius, _queryBuf);

        for (int i = 0; i < _queryBuf.Count; i++)
        {
            var info = _queryBuf[i];
            float dist = Vector3.Distance(worldPos, info.WorldCenter);
            if (dist > radius) continue;

            float falloff = Math.Clamp(1.0f - (dist / radius), 0.2f, 1.0f);
            float cool = coolingStrength * falloff;

            var state = GetOrCreateNodeState(info.NodeId, info.WorldCenter);
            bool wasBurning = state.IsBurning;
            float prevHeat = state.Heat;

            // Emit steam burst when water contacts burning or hot structures
            if (wasBurning || prevHeat > 0.22f)
            {
                float steamIntensity = Math.Clamp(MathF.Min(prevHeat + (wasBurning ? 0.5f : 0f), cool * 1.15f), 0.2f, 2.2f);
                if (output != null)
                {
                    output.SteamBursts.Add(new SteamBurstEvent(info.WorldCenter, steamIntensity));
                    output.TotalSteamActivity += steamIntensity;
                }
            }

            state.Heat = MathF.Max(0f, state.Heat - cool * 0.95f);
            state.Wetness = Math.Clamp(state.Wetness + cool * 0.58f, 0f, 1f);

            if (state.IsBurning && (state.Heat < info.Material.IgnitionHeat * 0.72f || state.Wetness >= 0.32f))
            {
                state.IsBurning = false;
                BurningNodeCount = Math.Max(0, BurningNodeCount - 1);
                extinguished++;
                output?.NewlyExtinguishedNodes.Add(info.NodeId);
            }

            _activeNodeIds.Add(info.NodeId);
            EmitDeltaIfChanged(ref state, forceEmit: wasBurning && !state.IsBurning, output);
            _nodeStates[info.NodeId] = state;
        }

        // Cool burning debris in radius
        float rSq = radius * radius;
        for (int i = _debris.Count - 1; i >= 0; i--)
        {
            var d = _debris[i];
            float dSq = Vector3.DistanceSquared(worldPos, d.WorldPos);
            if (dSq > rSq) continue;

            float falloff = Math.Clamp(1f - MathF.Sqrt(dSq) / radius, 0.2f, 1f);
            float cool = coolingStrength * falloff;
            if (output != null)
            {
                float sInt = Math.Clamp(MathF.Min(d.Heat, cool), 0.2f, 1.5f);
                output.SteamBursts.Add(new SteamBurstEvent(d.WorldPos, sInt));
                output.TotalSteamActivity += sInt;
            }

            d.Heat -= cool * 1.1f;
            d.RemainingSec -= cool * 2.5f;
            if (d.Heat <= 0.08f || d.RemainingSec <= 0f)
                _debris.RemoveAt(i);
            else
                _debris[i] = d;
        }

        // Steam bursts & partial suppression on burning fuel puddles
        for (int i = _puddles.Count - 1; i >= 0; i--)
        {
            var p = _puddles[i];
            float reach = radius + p.Radius * 0.85f;
            float dist = Vector3.Distance(worldPos, p.WorldPos);
            if (dist > reach) continue;

            float falloff = Math.Clamp(1f - dist / reach, 0.2f, 1f);
            float cool = coolingStrength * falloff;

            p.WetSuppression = Math.Clamp(p.WetSuppression + cool * 0.35f, 0f, 0.9f);
            // Heavy sustained water cools / thins fuel puddle lifetime
            p.RemainingSec -= cool * 1.25f;

            if (output != null)
            {
                float sInt = Math.Clamp(cool * 1.45f, 0.35f, 2.5f);
                output.SteamBursts.Add(new SteamBurstEvent(p.WorldPos + new Vector3(0f, 0.35f, 0f), sInt));
                output.TotalSteamActivity += sInt;
            }

            if (p.RemainingSec <= 0f)
                _puddles.RemoveAt(i);
            else
                _puddles[i] = p;
        }

        return extinguished;
    }

    /// <summary>
    /// Extinguishes every active flame, fuel puddle, and burning debris chunk,
    /// optionally emitting reset visual deltas for all previously touched nodes.
    /// </summary>
    public void ExtinguishAll(ThermalStepOutput? resetOutput = null)
    {
        if (resetOutput != null)
        {
            resetOutput.Clear();
            foreach (var kv in _nodeStates)
            {
                if (kv.Value.IsBurning)
                    resetOutput.NewlyExtinguishedNodes.Add(kv.Key);
                resetOutput.VisualDeltas.Add(new FireStateDelta(kv.Key, 0f, 0f, 0f, 0f, false));
            }
        }

        _nodeStates.Clear();
        _activeNodeIds.Clear();
        _puddles.Clear();
        _debris.Clear();
        _cachedEmitters.Clear();
        _accumulatorSec = 0f;
        BurningNodeCount = 0;
    }

    /// <summary>
    /// Computes spatially clustered dynamic firelights from active flames &amp; puddles,
    /// strictly capped to <paramref name="maxLights"/> (<c>0/2/4/8</c>) with shadow casting
    /// assigned to the brightest <paramref name="shadowCastingLights"/> (<c>0/0/0/2</c>).
    /// </summary>
    public void ComputeFirelightClusters(
        int maxLights,
        int shadowCastingLights,
        List<FireLightCluster> outClusters,
        float clusterMergeRadius = 5.5f)
    {
        outClusters.Clear();
        if (maxLights <= 0 || _cachedEmitters.Count == 0)
            return;

        _clusterScratch.Clear();
        float mergeSq = clusterMergeRadius * clusterMergeRadius;

        for (int i = 0; i < _cachedEmitters.Count; i++)
        {
            var e = _cachedEmitters[i];
            if (e.Intensity <= 0.05f) continue;

            float weight = e.Intensity * (e.IsPuddle ? 2.2f : 1.0f);
            int bestIdx = -1;
            float bestDistSq = mergeSq;

            for (int c = 0; c < _clusterScratch.Count; c++)
            {
                var cl = _clusterScratch[c];
                Vector3 centroid = cl.WeightedPosSum / MathF.Max(0.001f, cl.WeightSum);
                float dSq = Vector3.DistanceSquared(centroid, e.WorldPos);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestIdx = c;
                }
            }

            float phaseSeed = MathF.Abs(e.WorldPos.X * 1.37f + e.WorldPos.Y * 2.13f + e.WorldPos.Z * 0.91f);
            if (bestIdx >= 0)
            {
                var cl = _clusterScratch[bestIdx];
                cl.WeightedPosSum += e.WorldPos * weight;
                cl.WeightSum += weight;
                cl.PeakIntensity = MathF.Max(cl.PeakIntensity, e.Intensity);
                cl.MaxRadius = MathF.Max(cl.MaxRadius, e.Radius);
                cl.PhaseSum += phaseSeed;
                cl.Count++;
                _clusterScratch[bestIdx] = cl;
            }
            else
            {
                _clusterScratch.Add(new ClusterAccum
                {
                    WeightedPosSum = e.WorldPos * weight,
                    WeightSum = weight,
                    PeakIntensity = e.Intensity,
                    MaxRadius = e.Radius,
                    PhaseSum = phaseSeed,
                    Count = 1
                });
            }
        }

        // Sort clusters by total weight descending (tiny list, simple insertion sort = zero allocations)
        for (int i = 1; i < _clusterScratch.Count; i++)
        {
            var key = _clusterScratch[i];
            int j = i - 1;
            while (j >= 0 && _clusterScratch[j].WeightSum < key.WeightSum)
            {
                _clusterScratch[j + 1] = _clusterScratch[j];
                j--;
            }
            _clusterScratch[j + 1] = key;
        }

        int count = Math.Min(maxLights, _clusterScratch.Count);
        for (int i = 0; i < count; i++)
        {
            var cl = _clusterScratch[i];
            Vector3 centroid = cl.WeightedPosSum / MathF.Max(0.001f, cl.WeightSum);
            // Lift light slightly above burning center for flattering illumination across facades
            centroid.Y += 0.65f;

            // Diminishing returns on stacked fires so HDR exposure stays clean
            float combinedIntensity = Math.Clamp(cl.PeakIntensity + MathF.Log(1.0f + cl.WeightSum) * 0.65f, 0.5f, 3.2f);
            float range = Math.Clamp(7.5f + cl.MaxRadius * 1.2f + MathF.Sqrt(cl.Count) * 1.6f, 7.5f, 18.0f);
            float phase = cl.PhaseSum / Math.Max(1, cl.Count);
            bool castShadow = i < shadowCastingLights;

            outClusters.Add(new FireLightCluster(centroid, combinedIntensity, range, phase, castShadow));
        }
    }

    private void StepFixedInternal(float fixedDt, ThermalStepOutput output, bool clearOutput)
    {
        if (clearOutput)
            output.Clear();

        if (IsIdle)
        {
            _cachedEmitters.Clear();
            return;
        }

        _pendingHeat.Clear();
        _pendingSoot.Clear();
        _cachedEmitters.Clear();

        float windSpeed = CurrentWind.Length();
        Vector3 windDir = windSpeed > 0.05f ? CurrentWind / windSpeed : Vector3.Zero;
        float burnScale = MathF.Max(0.05f, Config.FireBurnSpeedScale);

        // Phase 1: Process active burning nodes -> burn-through, char, damage, wind-skewed radiation
        _activeSnapshot.Clear();
        foreach (int id in _activeNodeIds)
            _activeSnapshot.Add(id);

        for (int i = 0; i < _activeSnapshot.Count; i++)
        {
            int nodeId = _activeSnapshot[i];
            if (!_nodeStates.TryGetValue(nodeId, out var state))
            {
                _activeNodeIds.Remove(nodeId);
                continue;
            }

            if (!_world.TryGetNodeInfo(nodeId, out var info))
            {
                // Node was fractured or removed while tracked
                if (state.IsBurning)
                {
                    BurningNodeCount = Math.Max(0, BurningNodeCount - 1);
                    if (SpawnSmolderingEmbersOnBreak && _debris.Count < 48)
                    {
                        RegisterBurningDebris(_nextAutoDebrisId--, state.LastWorldCenter, 0.72f, 3.5f, 1.0f);
                    }
                }
                _nodeStates.Remove(nodeId);
                _activeNodeIds.Remove(nodeId);
                continue;
            }

            state.LastWorldCenter = info.WorldCenter;

            if (state.IsBurning)
            {
                float burnDuration = MathF.Max(1.0f, info.Material.BurnDurationSec);
                float windOxygenBoost = 0.96f + 0.08f * Math.Clamp(windSpeed / 12.0f, 0f, 1f);
                float burnDelta = (burnScale * windOxygenBoost / burnDuration) * fixedDt;

                state.BurnProgress = Math.Clamp(state.BurnProgress + burnDelta, 0f, 1f);
                state.EdgeIntegrity = Math.Clamp(1.0f - state.BurnProgress, 0f, 1f);

                float charStep = MathF.Max(info.Material.CharRate, 1.0f / burnDuration) * burnScale * fixedDt;
                state.CharAmount = Math.Clamp(MathF.Max(state.CharAmount + charStep, state.BurnProgress), 0f, 1f);
                state.SootAmount = Math.Clamp(state.SootAmount + info.Material.SootSusceptibility * 0.045f * fixedDt, 0f, 1f);

                // Maintain glowing combustion temperature peaking mid-burn
                float burnCurve = 0.55f + 0.45f * MathF.Sin(Math.Clamp(state.BurnProgress, 0.08f, 0.94f) * MathF.PI);
                float targetHeat = 1.05f + 0.40f * burnCurve;
                state.Heat += (targetHeat - state.Heat) * Math.Clamp(fixedDt * 2.4f, 0f, 1f);

                // Progressive structural weakening -> ~15-25s tactical wood burn-through
                float burnDamage = info.BaseHp * 1.06f * burnDelta;
                bool isBurnThrough = state.BurnProgress >= 1.0f && !state.HasBurnedThrough;
                if (isBurnThrough)
                {
                    state.HasBurnedThrough = true;
                    burnDamage = MathF.Max(burnDamage, info.BaseHp * 0.35f);
                }

                output.DamageCommands.Add(new ThermalDamageCommand(
                    nodeId,
                    burnDamage,
                    info.WorldCenter,
                    state.EdgeIntegrity,
                    isBurnThrough
                ));

                var emitter = new FireEmitterSample(info.WorldCenter, 0.70f + 0.50f * burnCurve, 1.05f, IsPuddle: false, IsDebris: false);
                output.ActiveEmitters.Add(emitter);
                _cachedEmitters.Add(emitter);

                float propHeatRadius = Config.HeatSpreadRadius + windSpeed * Config.WindHeatSkew * 0.35f;
                output.PropHeatZones.Add(new PropHeatCommand(info.WorldCenter, propHeatRadius, 0.70f * fixedDt));

                // Radiate heat & soot downwind in a buoyancy-lifted cone
                RadiateFromSource(
                    info.WorldCenter,
                    sourceNodeId: nodeId,
                    baseHeatRate: 0.94f * burnScale,
                    baseSootRate: 0.16f,
                    baseRadius: Config.HeatSpreadRadius,
                    upwardBoost: 1.0f,
                    windDir,
                    windSpeed,
                    fixedDt
                );
            }

            _nodeStates[nodeId] = state;
        }

        // Phase 2: Active burning fuel puddles (oil physically spreads outward as flames grow taller & hotter!)
        for (int i = _puddles.Count - 1; i >= 0; i--)
        {
            var p = _puddles[i];
            p.RemainingSec -= fixedDt;
            p.ElapsedSec += fixedDt;
            p.VisualElapsedSec = MathF.Max(p.VisualElapsedSec, p.ElapsedSec);
            p.VisualRemainingSec = MathF.Min(p.VisualRemainingSec, MathF.Max(0f, p.RemainingSec));
            p.WetSuppression = MathF.Max(0f, p.WetSuppression - fixedDt * 0.32f);

            if (p.RemainingSec <= 0f)
            {
                _puddles.RemoveAt(i);
                continue;
            }

            if (p.SpreadDurationSec > 0.01f && p.TargetRadius > p.InitialRadius)
            {
                float sp = p.SpreadProgress;
                float ease = 1f - (1f - sp) * (1f - sp);
                p.Radius = p.InitialRadius + (p.TargetRadius - p.InitialRadius) * ease;
            }

            _puddles[i] = p;
            float intensity = p.HeatIntensity;
            if (intensity <= 0.01f) continue;

            float puddleHeatRadius = p.Radius + Config.HeatSpreadRadius * (0.35f + 0.37f * p.SpreadProgress);
            RadiateFromSource(
                p.WorldPos + new Vector3(0f, 0.35f, 0f),
                sourceNodeId: int.MinValue,
                baseHeatRate: 1.75f * intensity * burnScale,
                baseSootRate: 0.25f * intensity,
                baseRadius: puddleHeatRadius,
                upwardBoost: 1.45f,
                windDir,
                windSpeed,
                fixedDt
            );

            output.PropHeatZones.Add(new PropHeatCommand(
                p.WorldPos + new Vector3(0f, 0.5f, 0f),
                p.Radius + 2.2f,
                1.45f * intensity * fixedDt
            ));

            var puddleEmitter = new FireEmitterSample(p.WorldPos, intensity * 1.65f, p.Radius, IsPuddle: true, IsDebris: false);
            output.ActiveEmitters.Add(puddleEmitter);
            _cachedEmitters.Add(puddleEmitter);
        }

        // Phase 3: Active burning / smoldering debris
        for (int i = _debris.Count - 1; i >= 0; i--)
        {
            var d = _debris[i];
            d.RemainingSec -= fixedDt;
            if (d.RemainingSec <= 0f || d.Heat <= 0.05f)
            {
                _debris.RemoveAt(i);
                continue;
            }

            float lifeFrac = Math.Clamp(d.RemainingSec / MathF.Max(0.1f, d.TotalDurationSec), 0f, 1f);
            float effectiveHeat = d.Heat * (0.35f + 0.65f * lifeFrac);
            _debris[i] = d;

            RadiateFromSource(
                d.WorldPos,
                sourceNodeId: int.MinValue,
                baseHeatRate: 0.45f * effectiveHeat * burnScale,
                baseSootRate: 0.08f * effectiveHeat,
                baseRadius: MathF.Max(1.8f, Config.HeatSpreadRadius * 0.72f),
                upwardBoost: 1.0f,
                windDir,
                windSpeed,
                fixedDt
            );

            var debrisEmitter = new FireEmitterSample(d.WorldPos, effectiveHeat * 0.75f, d.Radius, IsPuddle: false, IsDebris: true);
            output.ActiveEmitters.Add(debrisEmitter);
            _cachedEmitters.Add(debrisEmitter);
        }

        // Phase 4: Integrate pending heat & soot, evaporate wetness, ignite/cool, and prune idle nodes
        foreach (int id in _pendingHeat.Keys)
            _activeNodeIds.Add(id);
        foreach (int id in _pendingSoot.Keys)
            _activeNodeIds.Add(id);

        _activeSnapshot.Clear();
        foreach (int id in _activeNodeIds)
            _activeSnapshot.Add(id);

        int liveBurningCount = 0;

        for (int i = 0; i < _activeSnapshot.Count; i++)
        {
            int nodeId = _activeSnapshot[i];
            if (!_world.TryGetNodeInfo(nodeId, out var info))
            {
                _activeNodeIds.Remove(nodeId);
                _nodeStates.Remove(nodeId);
                continue;
            }

            var state = GetOrCreateNodeState(nodeId, info.WorldCenter);
            state.LastWorldCenter = info.WorldCenter;

            _pendingHeat.TryGetValue(nodeId, out float heatIn);
            _pendingSoot.TryGetValue(nodeId, out float sootIn);

            if (sootIn > 0f)
                state.SootAmount = Math.Clamp(state.SootAmount + sootIn, 0f, 1f);

            // Water evaporates first before heat can climb or re-ignite wood
            if (state.Wetness > 0.0001f)
            {
                float boilInput = heatIn + (state.Heat > 0.2f ? state.Heat * 0.30f * fixedDt : 0f);
                if (boilInput > 0.001f)
                {
                    heatIn = ApplyWetnessEvaporation(ref state, boilInput, info.WorldCenter, output);
                }

                // Ambient evaporation in studio air + wind
                float dryStep = (0.022f + windSpeed * 0.0035f) * fixedDt;
                state.Wetness = MathF.Max(0f, state.Wetness - dryStep);
            }

            if (heatIn > 0f)
                state.Heat = Math.Clamp(state.Heat + heatIn, 0f, 2.8f);

            // Ignition check (flammable materials only, once wetness has evaporated)
            if (!state.IsBurning
                && info.Material.Flammability > 0.01f
                && state.Wetness <= 0.05f
                && state.Heat >= info.Material.IgnitionHeat)
            {
                state.IsBurning = true;
                state.Heat = MathF.Max(state.Heat, MathF.Max(1.0f, info.Material.IgnitionHeat + 0.35f));
                output.NewlyIgnitedNodes.Add(nodeId);
            }

            // Ambient cooling when not actively burning
            if (!state.IsBurning && state.Heat > 0f)
            {
                float coolRate = (0.06f + state.Wetness * 0.55f + windSpeed * 0.004f) * fixedDt;
                state.Heat = MathF.Max(0f, state.Heat - coolRate);
            }

            bool stillActive = state.IsBurning || state.Heat > 0.005f || state.Wetness > 0.005f;
            if (!stillActive)
            {
                state.Heat = 0f;
                state.Wetness = 0f;
                _activeNodeIds.Remove(nodeId);
            }

            if (state.IsBurning)
                liveBurningCount++;

            EmitDeltaIfChanged(ref state, forceEmit: !stillActive, output);
            _nodeStates[nodeId] = state;
        }

        BurningNodeCount = liveBurningCount;
    }

    private void RadiateFromSource(
        Vector3 srcPos,
        int sourceNodeId,
        float baseHeatRate,
        float baseSootRate,
        float baseRadius,
        float upwardBoost,
        Vector3 windDir,
        float windSpeed,
        float fixedDt)
    {
        float windSkewStrength = windSpeed * MathF.Max(0f, Config.WindHeatSkew);
        float maxDownwindReach = baseRadius * (1.0f + windSkewStrength * 0.44f);
        float maxSootReach = maxDownwindReach * 1.38f;

        // Shift query sphere slightly downwind & upward so it tightly bounds the wind-skewed plume
        Vector3 queryCenter = srcPos + windDir * (windSkewStrength * 0.42f) + new Vector3(0f, 0.85f * upwardBoost, 0f);
        float queryRadius = maxSootReach + 1.25f;

        _world.QueryNodesInSphere(queryCenter, queryRadius, _queryBuf);

        for (int i = 0; i < _queryBuf.Count; i++)
        {
            var target = _queryBuf[i];
            if (target.NodeId == sourceNodeId)
                continue;

            Vector3 delta = target.WorldCenter - srcPos;
            float horizSq = delta.X * delta.X + delta.Z * delta.Z;
            float horizDist = MathF.Sqrt(horizSq);
            float dy = delta.Y;

            // Alignment with horizontal wind vector: +1 downwind, 0 crosswind, -1 upwind
            float windDot = 0f;
            if (horizDist > 0.01f && windSpeed > 0.05f)
            {
                windDot = (delta.X * windDir.X + delta.Z * windDir.Z) / horizDist;
            }

            float downwindExpand = 1.0f + MathF.Max(0f, windDot) * windSkewStrength * 0.44f;
            float upwindSuppress = 1.0f - MathF.Max(0f, -windDot) * MathF.Min(0.45f, windSkewStrength * 0.11f);
            float dirHeatRadius = baseRadius * downwindExpand * upwindSuppress;

            // Buoyancy: heat rises strongly upward (+Y) and conducts slowly downward (-Y)
            float effDy = dy >= 0f ? dy * (0.58f / upwardBoost) : MathF.Abs(dy) * 1.38f;
            float effDist = MathF.Sqrt(horizSq + effDy * effDy);

            if (effDist < dirHeatRadius)
            {
                float falloff = 1.0f - (effDist / MathF.Max(0.1f, dirHeatRadius));
                float coneGain = 1.0f + MathF.Max(0f, windDot) * 0.70f;
                float heatFlux = baseHeatRate * (0.45f + 0.55f * falloff) * falloff * coneGain * fixedDt;

                if (heatFlux > 0.0001f)
                {
                    _pendingHeat.TryGetValue(target.NodeId, out float prevH);
                    _pendingHeat[target.NodeId] = prevH + heatFlux;
                }
            }

            // Smoke plume soot deposition extends further upward and downwind onto masonry/concrete/steel
            if (target.Material.SootSusceptibility > 0.01f)
            {
                float dirSootRadius = dirHeatRadius * 1.38f;
                float sootDy = dy >= -0.35f ? MathF.Max(0f, dy) * (0.42f / upwardBoost) : MathF.Abs(dy) * 2.2f;
                float sootDist = MathF.Sqrt(horizSq + sootDy * sootDy);

                if (sootDist < dirSootRadius)
                {
                    float sFalloff = 1.0f - (sootDist / MathF.Max(0.1f, dirSootRadius));
                    float plumeBoost = 0.50f + 0.80f * MathF.Max(0f, windDot) + (dy > 0.35f ? 0.38f : 0f);
                    float sootGain = baseSootRate * sFalloff * plumeBoost * target.Material.SootSusceptibility * fixedDt;

                    if (sootGain > 0.0001f)
                    {
                        _pendingSoot.TryGetValue(target.NodeId, out float prevS);
                        _pendingSoot[target.NodeId] = prevS + sootGain;
                    }
                }
            }
        }
    }

    private static float ApplyWetnessEvaporation(
        ref ThermalNodeState state,
        float incomingHeat,
        Vector3 worldPos,
        ThermalStepOutput? output)
    {
        if (state.Wetness <= 0.0001f || incomingHeat <= 0f)
            return incomingHeat;

        float boiled = MathF.Min(state.Wetness, incomingHeat * 0.85f);
        state.Wetness = MathF.Max(0f, state.Wetness - boiled);
        float remaining = MathF.Max(0f, incomingHeat - boiled * 1.12f);

        if (output != null && boiled > 0.012f)
        {
            float steamIntensity = Math.Clamp(boiled * 4.2f, 0.18f, 1.8f);
            output.SteamBursts.Add(new SteamBurstEvent(worldPos, steamIntensity));
            output.TotalSteamActivity += steamIntensity;
        }

        return remaining;
    }

    private ThermalNodeState GetOrCreateNodeState(int nodeId, Vector3 worldCenter)
    {
        if (_nodeStates.TryGetValue(nodeId, out var existing))
            return existing;

        return new ThermalNodeState
        {
            NodeId = nodeId,
            LastWorldCenter = worldCenter,
            EdgeIntegrity = 1.0f,
            LastReportedChar = -1f,
            LastReportedSoot = -1f,
            LastReportedWetness = -1f,
            LastReportedBurning = false
        };
    }

    private static void EmitDeltaIfChanged(ref ThermalNodeState state, bool forceEmit, ThermalStepOutput? output)
    {
        if (output == null) return;

        bool changed = forceEmit
            || MathF.Abs(state.CharAmount - state.LastReportedChar) >= 0.012f
            || MathF.Abs(state.SootAmount - state.LastReportedSoot) >= 0.012f
            || MathF.Abs(state.Wetness - state.LastReportedWetness) >= 0.012f
            || state.IsBurning != state.LastReportedBurning;

        if (!changed) return;

        state.LastReportedChar = state.CharAmount;
        state.LastReportedSoot = state.SootAmount;
        state.LastReportedWetness = state.Wetness;
        state.LastReportedBurning = state.IsBurning;

        output.VisualDeltas.Add(new FireStateDelta(
            state.NodeId,
            state.Heat,
            state.CharAmount,
            state.SootAmount,
            state.Wetness,
            state.IsBurning
        ));
    }
}
