using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Structural;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Drop-in Teardown-style 0.125m micro-voxel destruction engine implementing
/// <see cref="IVoxelSandboxEngine"/> and <see cref="IStructuralEngine"/>.
///
/// Registers itself as <c>SandboxServices.Instance.Structural = this</c> in <see cref="_Ready"/>,
/// orchestrating:
///   - Budgeted greedy-meshed static chunk StaticBody3Ds + pooled unscaled BoxShape3D colliders
///   - Dynamic <see cref="VoxelIslandBody"/> Jolt RigidBody3Ds with permanent solid persistence
///     (&gt; 6 voxels never vanish; &lt;= 6-voxel tiny chips gently dust-dissolve after 25–32s rest)
///   - Brick mortar-seam separation vs. mid-brick internal fracture on blasts &amp; ground slams
///   - Kinetic Metal Anvil floor-by-floor smash-through penetration + continuous resting weight/pressure
///   - Voxel-by-voxel fire spread, charring, soot, buoyant flames/smoke, and burn-out gravity drops
///   - Lossless 15-second Hold-Ctrl+Z Time Rewind across static voxels, dynamic islands, and fire
/// </summary>
public partial class VoxelSandboxEngine : Node3D, IVoxelSandboxEngine
{
    private const int DirtyChunksPerPhysicsTick = 24;
    private const int DirtyChunksPerRewindTick = 48;
    private const int ImmediateImpactChunkBudget = 18;
    private const float PressureSolveIntervalSec = 0.20f;
    private const float FireStepIntervalSec = 0.12f;
    private const float PruneIntervalSec = 1.0f;
    private const float RewindHistoryRetentionSec = 16.5f;
    private const float HeavyIslandLoadMinMassKg = 400.0f;
    private const float HeavyIslandLoadMinY = 0.60f;
    private const float ChunkSizeMeters = VoxelConstants.ChunkSize * VoxelConstants.VoxelSize; // 2.0m

    private sealed class ChunkNodeRecord
    {
        public ChunkCoord Coord;
        public StaticBody3D Body = null!;
        public MeshInstance3D MeshNode = null!;
        public List<CollisionShape3D> ColliderPool = new(8);
    }

    public VoxelWorldCore World { get; } = new();
    public VoxelFireSolver Fire { get; } = new();
    public VoxelShowcaseLayout? CurrentLayout { get; private set; }

    // IVoxelSandboxEngine telemetry
    public int TotalSolidVoxels => World.SolidVoxelCount;
    public int WholeBricksPoppedCount { get; private set; }
    public int InternalBrickFracturesCount { get; private set; }
    public int AnvilPenetrationsCount { get; private set; }
    public int BurningVoxelCount => Fire.BurningVoxelCount;

    public int ActiveVoxelIslandCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _islands.Count; i++)
            {
                VoxelIslandBody island = _islands[i];
                if (GodotObject.IsInstanceValid(island) && !island.IsQueuedForDeletion() && island.IsActiveInWorld)
                    count++;
            }
            return count;
        }
    }

    // IStructuralEngine telemetry & occupancy
    public bool OccupancyDirty { get; set; } = true;
    public bool StressOverlayEnabled => _stressOverlayEnabled;
    public int StaticPieceCount => World.SolidVoxelCount;
    public int ActiveShardCount => ActiveVoxelIslandCount;
    public int ActivePulverizedCount { get; private set; }

    public int StaticRubbleCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _islands.Count; i++)
            {
                VoxelIslandBody island = _islands[i];
                if (GodotObject.IsInstanceValid(island) &&
                    !island.IsQueuedForDeletion() &&
                    island.IsActiveInWorld &&
                    island.Sleeping)
                {
                    count++;
                }
            }
            return count;
        }
    }

    private Node3D _chunksRoot = null!;
    private Node3D _islandsRoot = null!;
    private PhysicsMaterial _chunkPhysicsMat = null!;

    private readonly Dictionary<ChunkCoord, ChunkNodeRecord> _chunkNodes = new(256);
    private readonly List<VoxelIslandBody> _islands = new(256);

    // Double-buffered per-tick external weight loads so 60Hz resting anvil registration never stacks 12x
    private readonly List<ExternalWeightLoad> _pendingExternalLoads = new(16);
    private readonly List<ExternalWeightLoad> _latestExternalLoads = new(16);
    private readonly List<ExternalWeightLoad> _combinedLoadsScratch = new(48);

    // Zero-GC scratch buffers
    private readonly List<ChunkCoord> _dirtyDrainScratch = new(64);
    private readonly List<DetachedVoxelCluster> _clusterScratch = new(64);
    private readonly List<DetachedVoxelCluster> _detachScratch = new(64);
    private readonly List<VoxelCoord> _burnedOutScratch = new(64);
    private readonly List<NumVec3> _flameEmitScratch = new(64);
    private readonly List<NumVec3> _smokeEmitScratch = new(64);
    private readonly List<VoxelIslandBody> _splitCandidateScratch = new(16);

    private int _maxActiveIslands = 550;
    private bool _governorThrottled;
    private int _nextIslandBodyId = 300_000;
    private bool _stressOverlayEnabled;

    private float _simTime;
    private float _prevRewindBufferedSec;
    private bool _wasRewinding;
    private float _pressureTimer;
    private bool _pressureSolveRequested;
    private float _fireStepAccum;
    private float _pruneTimer;
    private int _ticksWithoutExternalLoad;
    private int _fireEmitCursor;
    private int _hardSplitsThisTick;

    private void EnsureContainersInitialized()
    {
        if (_chunksRoot == null || !GodotObject.IsInstanceValid(_chunksRoot))
        {
            _chunksRoot = new Node3D { Name = "VoxelWorldChunks" };
            AddChild(_chunksRoot);
        }

        if (_islandsRoot == null || !GodotObject.IsInstanceValid(_islandsRoot))
        {
            _islandsRoot = new Node3D { Name = "VoxelDynamicIslands" };
            AddChild(_islandsRoot);
        }

        _chunkPhysicsMat ??= new PhysicsMaterial
        {
            Friction = 0.86f,
            Bounce = 0.05f
        };
    }

    public override void _Ready()
    {
        EnsureContainersInitialized();

        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.Structural = this;
            QualityPreset quality = SandboxServices.Instance.GetCurrentEffectiveQuality();
            ApplyQualityPreset(quality, SandboxServices.Instance.Governor.IsThrottling);
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        _hardSplitsThisTick = 0;

        float dt = (float)delta;
        if (dt <= 0f)
            return;

        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
        bool isRewinding = rewind is { IsRewinding: true };
        float curBuffered = rewind?.BufferedSeconds ?? 0f;
        float rewindDelta = isRewinding
            ? Mathf.Max(0f, _prevRewindBufferedSec - curBuffered)
            : 0f;
        _prevRewindBufferedSec = curBuffered;

        // Snapshot this tick's external weight loads cleanly so 60Hz resting props contribute exact 1x weight
        if (_pendingExternalLoads.Count > 0)
        {
            _latestExternalLoads.Clear();
            _latestExternalLoads.AddRange(_pendingExternalLoads);
            _pendingExternalLoads.Clear();
            _ticksWithoutExternalLoad = 0;
        }
        else if (_latestExternalLoads.Count > 0)
        {
            _ticksWithoutExternalLoad++;
            if (_ticksWithoutExternalLoad >= 3)
                _latestExternalLoads.Clear();
        }

        if (isRewinding)
        {
            _wasRewinding = true;
            _simTime = Mathf.Max(0f, _simTime - rewindDelta);
            StepRewindPlayback();
            return;
        }

        if (_wasRewinding)
        {
            CommitRewindToLive();
            _wasRewinding = false;
        }

        _simTime += dt;

        // 1. Tick all dynamic voxel islands (high-impact fracture dispatch, void parking, 25-32s tiny-chip dust)
        float plateHalfExtent = (SandboxServices.Instance?.TestbedPlate?.SizeMeters ?? 64) * 0.5f;
        for (int i = _islands.Count - 1; i >= 0; i--)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion())
            {
                _islands.RemoveAt(i);
                continue;
            }

            if (island.TickLive(dt, _simTime, plateHalfExtent))
                ActivePulverizedCount++;
        }

        // 2. Step voxel-by-voxel fire simulation (0.12s cadence)
        if (Fire.ActiveVoxelCount > 0)
        {
            _fireStepAccum += dt;
            if (_fireStepAccum >= FireStepIntervalSec)
            {
                float stepDt = MathF.Min(_fireStepAccum, 0.35f);
                _fireStepAccum = 0f;
                StepVoxelFire(stepDt);
            }
        }
        else
        {
            _fireStepAccum = 0f;
        }

        // 3. Periodic weight & structural pressure solve (0.20s cadence when resting loads or structural edits exist)
        _pressureTimer += dt;
        if (_pressureTimer >= PressureSolveIntervalSec)
        {
            _pressureTimer = 0f;
            if (_pressureSolveRequested || _latestExternalLoads.Count > 0 || HasHeavyElevatedIslands())
            {
                _pressureSolveRequested = false;
                RunWeightAndPressureSolve();
            }
        }

        // 4. Budgeted greedy chunk remeshing + Jolt BoxShape3D collider updates
        if (World.DirtyChunks.Count > 0)
        {
            int budget = _governorThrottled ? 12 : DirtyChunksPerPhysicsTick;
            RebuildDirtyChunks(budget);
        }

        // 5. Periodic 16.5s rewind history pruning & expired retired-island cleanup
        _pruneTimer += dt;
        if (_pruneTimer >= PruneIntervalSec)
        {
            _pruneTimer = 0f;
            PruneExpiredHistory();
        }
    }

    // =========================================================================
    // Showcase City Stamping
    // =========================================================================

    public void StampVoxelShowcaseCity()
    {
        ClearAll(clearRubble: true);

        CurrentLayout = VoxelArchitectureBuilder.StampShowcaseCity(World);

        // Synchronously build ALL initial chunks so all 4 buildings are meshed & collidable immediately
        RebuildDirtyChunks(maxBudget: int.MaxValue);
        OccupancyDirty = true;

        // Spawn starter Explosive Barrels cleanly on top of concrete slab / ground at authored coordinates
        IPropManager? props = SandboxServices.Instance?.Props;
        if (props != null && CurrentLayout.StarterBarrelPositions.Length > 0)
        {
            for (int i = 0; i < CurrentLayout.StarterBarrelPositions.Length; i++)
            {
                NumVec3 bp = CurrentLayout.StarterBarrelPositions[i];
                float restingY = FindRestingSurfaceY(bp.X, bp.Y, bp.Z);
                props.SpawnProp("explosive_barrel", new Vector3(bp.X, restingY, bp.Z), rotDeg: (i * 37f) % 360f);
            }
        }
    }

    private float FindRestingSurfaceY(float worldX, float hintY, float worldZ)
    {
        int vx = (int)MathF.Floor(worldX * VoxelConstants.InvVoxelSize);
        int vz = (int)MathF.Floor(worldZ * VoxelConstants.InvVoxelSize);
        int startVy = Math.Max(0, (int)MathF.Floor(hintY * VoxelConstants.InvVoxelSize));

        // If the barrel sits inside a building with a raised concrete floor slab (e.g. vy = 0..2),
        // lift its resting surface cleanly to the top of the slab so it never spawns penetrating voxels.
        int vy = startVy;
        int maxScan = Math.Min(startVy + 6, VoxelConstants.MaxVoxelY);
        while (vy < maxScan && World.GetVoxel(new VoxelCoord(vx, vy, vz)).IsSolid)
            vy++;

        return MathF.Max(hintY, vy * VoxelConstants.VoxelSize);
    }

    // =========================================================================
    // Blasts, Anvil Penetration, Weight/Pressure & Voxel Fire
    // =========================================================================

    public void ApplyBlast(BlastEvent blast)
    {
        if (IsRewindingNow())
            return;

        NumVec3 origin = blast.WorldOrigin;
        float radius = MathF.Max(0.40f, blast.Radius);
        float peakPressureKpa = Mathf.Clamp(blast.StructuralDamage * 1.45f, 80.0f, 560.0f);
        // Map BlastEvent.Impulse (force-impulse units 150..450) into realistic weighty chunk velocity (5..12.5 m/s)
        // so cohesive wall slabs & masonry chunks heave outward and settle around the breach instead of flying 25m!
        float impulseStrength = Mathf.Clamp(4.0f + blast.Impulse * 0.020f, 5.0f, 12.5f);

        _clusterScratch.Clear();
        int brokenVoxels = VoxelDestructionSolver.ApplyBlast(
            World,
            origin,
            radius,
            peakPressureKpa,
            impulseStrength,
            _simTime,
            _clusterScratch);

        if (_clusterScratch.Count > 0)
            SpawnIslandsFromClusters(_clusterScratch);

        // Zero-floating-parts connectivity solve (tilts collapsed upper stories toward the blast void!)
        if (brokenVoxels > 0 || World.DirtyChunks.Count > 0)
        {
            _detachScratch.Clear();
            VoxelStructuralSolver.SolveConnectivity(
                World,
                World.DirtyChunks,
                _simTime,
                _detachScratch,
                recentVoidCenter: origin);

            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            // Immediately evaluate structural pressure on remaining overloaded columns/spans
            RunWeightAndPressureSolve();

            // Remesh immediate blast-zone chunks right away for instant tactile response
            RebuildDirtyChunks(ImmediateImpactChunkBudget);
            OccupancyDirty = true;

            // Subtle material-tinted impact dust cloud
            if (_clusterScratch.Count > 0)
            {
                NumVec3 tint = VoxelMaterialTable.GetDustTint(_clusterScratch[0].DominantMaterial);
                SandboxServices.Instance?.ElementalFire?.SpawnDustPlume(
                    ToGd(origin),
                    Mathf.Clamp(radius * 0.95f, 1.0f, 5.5f),
                    Mathf.Clamp(brokenVoxels / 140.0f, 0.35f, 1.4f),
                    new Color(tint.X, tint.Y, tint.Z, 1.0f));
            }
        }

        // Apply radial blast impulse & secondary splitting to existing dynamic voxel islands
        ApplyBlastToDynamicIslands(ToGd(origin), radius, impulseStrength, peakPressureKpa);

        // Ignite nearby flammable wood/shingle voxels when blast carries thermal flash
        if (blast.FireSplashRadius > 0.10f)
        {
            Fire.IgniteArea(World, origin, blast.FireSplashRadius, heatIntensity: 2.4f, _simTime);
        }
    }

    public bool ApplyAnvilPenetration(
        Vector3 footCenterWorld,
        Vector3 halfExtentsMeters,
        float massKg,
        float downwardSpeedMps,
        out float remainingDownwardSpeedMps,
        out int voxelsBroken)
    {
        remainingDownwardSpeedMps = downwardSpeedMps;
        voxelsBroken = 0;

        if (IsRewindingNow())
            return false;

        _clusterScratch.Clear();
        bool punchedThrough = VoxelDestructionSolver.ApplyAnvilPenetration(
            World,
            ToNum(footCenterWorld),
            ToNum(halfExtentsMeters),
            massKg,
            downwardSpeedMps,
            _simTime,
            _clusterScratch,
            out remainingDownwardSpeedMps,
            out voxelsBroken);

        if (_clusterScratch.Count > 0 || voxelsBroken > 0)
        {
            AnvilPenetrationsCount++;
            SpawnIslandsFromClusters(_clusterScratch);

            _detachScratch.Clear();
            VoxelStructuralSolver.SolveConnectivity(
                World,
                World.DirtyChunks,
                _simTime,
                _detachScratch,
                recentVoidCenter: ToNum(footCenterWorld));

            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            _pressureSolveRequested = true;

            // CRITICAL FOR FLOOR-BY-FLOOR SMASH-THROUGH:
            // Rebuild touched chunk colliders immediately so the opened floor hole is live in Jolt next step!
            RebuildDirtyChunks(ImmediateImpactChunkBudget);
            OccupancyDirty = true;
        }

        // Also crush/split any large dynamic voxel islands trapped directly beneath the descending anvil face
        CrushDynamicIslandsUnderFootprint(footCenterWorld, halfExtentsMeters, downwardSpeedMps);

        return punchedThrough || voxelsBroken > 0;
    }

    public void RegisterExternalWeightLoad(Vector3 worldCenter, float footprintRadiusMeters, float weightNewtons)
    {
        if (IsRewindingNow() || weightNewtons <= 10f || footprintRadiusMeters <= 0.05f)
            return;

        _pendingExternalLoads.Add(new ExternalWeightLoad(
            ToNum(worldCenter),
            footprintRadiusMeters,
            weightNewtons));
    }

    public void IgniteVoxelsAt(Vector3 worldPos, float radiusMeters, float heatIntensity)
    {
        if (IsRewindingNow())
            return;

        Fire.IgniteArea(
            World,
            ToNum(worldPos),
            MathF.Max(0.25f, radiusMeters),
            MathF.Max(0.20f, heatIntensity),
            _simTime);
    }

    public int ExtinguishVoxelsAt(Vector3 worldPos, float radiusMeters, float coolingStrength)
    {
        if (IsRewindingNow() || Fire.ActiveVoxelCount <= 0)
            return 0;

        return Fire.ExtinguishArea(
            World,
            ToNum(worldPos),
            MathF.Max(0.25f, radiusMeters),
            MathF.Max(0.10f, coolingStrength),
            _simTime);
    }

    // =========================================================================
    // Dynamic Island Spawning, Secondary Fracture & Budget Enforcement
    // =========================================================================

    private void SpawnIslandsFromClusters(
        List<DetachedVoxelCluster> clusters,
        Basis? inheritedBasis = null,
        int splitGeneration = 0)
    {
        if (clusters.Count == 0)
            return;

        EnsureContainersInitialized();
        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;

        for (int i = 0; i < clusters.Count; i++)
        {
            DetachedVoxelCluster c = clusters[i];
            if (c.Voxels == null || c.Voxels.Length == 0)
                continue;

            if (c.IsWholeBrickUnit)
                WholeBricksPoppedCount++;
            if (c.FromInternalFracture)
                InternalBrickFracturesCount++;

            var island = new VoxelIslandBody();
            _islandsRoot.AddChild(island);

            int bodyId = _nextIslandBodyId++;
            island.Initialize(bodyId, c, _simTime, OnIslandHardImpact, inheritedBasis, splitGeneration);
            _islands.Add(island);

            rewind?.RegisterTrackedBody(bodyId, island, "voxel_island");
        }

        EnforceIslandSafetyCap();
    }

    private static void ApplySafeCentralImpulse(VoxelIslandBody island, Vector3 impulse)
    {
        if (!GodotObject.IsInstanceValid(island) || island.Freeze)
            return;

        // Jolt Physics rejects ApplyCentralImpulse before a newly added RigidBody3D enters the physics space.
        if (!island.IsInsideTree() || island.AgeSec < 0.04f)
        {
            Vector3 dv = impulse / MathF.Max(0.8f, island.Mass);
            Vector3 nextVel = island.LinearVelocity + dv;
            float lenSq = nextVel.LengthSquared();
            if (lenSq > 55.0f * 55.0f)
                nextVel *= 55.0f / MathF.Sqrt(lenSq);
            island.LinearVelocity = nextVel;
            return;
        }

        island.Sleeping = false;
        island.ApplyCentralImpulse(impulse);
    }

    private void OnIslandHardImpact(
        VoxelIslandBody island,
        Vector3 contactWorld,
        float impactSpeedMps,
        Vector3 impactNormal)
    {
        if (IsRewindingNow() ||
            !GodotObject.IsInstanceValid(island) ||
            !island.CanSecondarySplit ||
            _hardSplitsThisTick >= 14)
        {
            return;
        }

        // Preserve active-body headroom when already near cap (allow only very large slabs >= 48 vox to split)
        if (ActiveVoxelIslandCount >= _maxActiveIslands - 32 && island.Voxels.Length < 48)
            return;

        // Preserve exact parent rotation/position/velocity so tumbling walls shatter pixel-locked in place!
        Basis parentBasis = island.GlobalTransform.Basis.Orthonormalized();
        Vector3 parentOrigin = island.GlobalPosition;
        Vector3 parentLinVel = island.LinearVelocity;
        Vector3 parentAngVel = island.AngularVelocity;

        // Transform world impact normal into parent's unrotated voxel local frame for accurate cross-section area
        Vector3 localNormal = (parentBasis.Inverse() * impactNormal).Normalized();

        _clusterScratch.Clear();
        bool fractured = VoxelDestructionSolver.TryFractureDynamicIsland(
            island.Voxels,
            ToNum(parentOrigin),
            island.LocalComOffset,
            island.Mass,
            impactSpeedMps,
            ToNum(localNormal),
            _clusterScratch);

        if (!fractured || _clusterScratch.Count < 2)
            return;

        _hardSplitsThisTick++;
        island.MarkRetiredBySplit(_simTime);

        // Rotate each sub-cluster's local offset & scatter velocity from unrotated frame into parent's live pose
        for (int i = 0; i < _clusterScratch.Count; i++)
        {
            DetachedVoxelCluster sub = _clusterScratch[i];
            Vector3 localSubOffset = ToGd(sub.WorldOrigin) - parentOrigin;
            Vector3 rotatedOffset = parentBasis * localSubOffset;
            Vector3 worldSubPos = parentOrigin + rotatedOffset;

            Vector3 scatterVel = parentBasis * ToGd(sub.InitialLinearVelocity);
            Vector3 inheritedVel = parentLinVel * 0.45f + parentAngVel.Cross(rotatedOffset) * 0.45f;
            Vector3 subAngVel = parentBasis * ToGd(sub.InitialAngularVelocity) + parentAngVel * 0.40f;

            _clusterScratch[i] = new DetachedVoxelCluster
            {
                MinCoord = sub.MinCoord,
                MaxCoord = sub.MaxCoord,
                WorldOrigin = ToNum(worldSubPos),
                LocalComOffset = sub.LocalComOffset,
                TotalMassKg = sub.TotalMassKg,
                InitialLinearVelocity = ToNum(inheritedVel + scatterVel),
                InitialAngularVelocity = ToNum(subAngVel),
                DominantMaterial = sub.DominantMaterial,
                IsWholeBrickUnit = sub.IsWholeBrickUnit,
                FromInternalFracture = sub.FromInternalFracture,
                Voxels = sub.Voxels
            };
        }

        SpawnIslandsFromClusters(_clusterScratch, inheritedBasis: parentBasis, splitGeneration: island.SplitGeneration + 1);

        // Subtle impact dust puff at the shatter point
        NumVec3 tint = VoxelMaterialTable.GetDustTint(island.DominantMaterial);
        SandboxServices.Instance?.ElementalFire?.SpawnDustPlume(
            contactWorld,
            Mathf.Clamp(island.BoundingRadiusMeters * 1.15f, 0.45f, 2.2f),
            Mathf.Clamp(impactSpeedMps / 18.0f, 0.25f, 0.85f),
            new Color(tint.X, tint.Y, tint.Z, 1.0f));
    }

    private void ApplyBlastToDynamicIslands(
        Vector3 blastOrigin,
        float radius,
        float impulseStrength,
        float peakPressureKpa)
    {
        float affectRadius = radius * 2.25f;
        float affectRadiusSq = affectRadius * affectRadius;

        _splitCandidateScratch.Clear();

        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) ||
                !island.IsActiveInWorld ||
                island.Freeze ||
                !island.IsInsideTree() ||
                island.AgeSec < 0.08f)
            {
                continue;
            }

            Vector3 delta = island.GlobalPosition - blastOrigin;
            float distSq = delta.LengthSquared();
            if (distSq > affectRadiusSq)
                continue;

            float dist = MathF.Sqrt(MathF.Max(0.04f, distSq));
            float falloff = MathF.Max(0f, 1.0f - dist / affectRadius);
            Vector3 dir = dist > 0.05f ? (delta / dist) : Vector3.Up;
            Vector3 pushDir = (dir + Vector3.Up * 0.42f).Normalized();

            float impulseMag = impulseStrength * falloff * falloff * MathF.Min(island.Mass, 180.0f) * 0.28f;
            ApplySafeCentralImpulse(island, pushDir * impulseMag);

            // Trigger secondary fracture on large slabs right inside a heavy blast core
            if (dist < radius * 1.10f &&
                island.AgeSec >= 0.18f &&
                island.CanSecondarySplit &&
                island.SplitGeneration < island.MaxAllowedSplitGeneration &&
                island.Voxels.Length >= VoxelIslandBody.HardImpactMinVoxels &&
                peakPressureKpa * falloff >= 115.0f &&
                _splitCandidateScratch.Count < 6)
            {
                _splitCandidateScratch.Add(island);
            }
        }

        for (int i = 0; i < _splitCandidateScratch.Count; i++)
        {
            VoxelIslandBody target = _splitCandidateScratch[i];
            if (!GodotObject.IsInstanceValid(target) || !target.IsActiveInWorld)
                continue;

            Vector3 normal = target.GlobalPosition - blastOrigin;
            float dist = MathF.Max(0.15f, normal.Length());
            float equivSpeed = Mathf.Clamp(12.0f + (1.0f - dist / (radius * 1.25f)) * 12.0f, 12.0f, 22.0f);
            OnIslandHardImpact(target, target.GlobalPosition, equivSpeed, normal / dist);
        }
    }

    private void CrushDynamicIslandsUnderFootprint(
        Vector3 footCenterWorld,
        Vector3 halfExtentsMeters,
        float downwardSpeedMps)
    {
        if (downwardSpeedMps < 5.5f)
            return;

        float expandX = halfExtentsMeters.X + 0.35f;
        float expandY = halfExtentsMeters.Y + 0.45f;
        float expandZ = halfExtentsMeters.Z + 0.35f;

        _splitCandidateScratch.Clear();
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) ||
                !island.IsActiveInWorld ||
                island.Freeze ||
                !island.IsInsideTree() ||
                island.AgeSec < 0.10f)
            {
                continue;
            }

            Vector3 d = island.GlobalPosition - footCenterWorld;
            if (MathF.Abs(d.X) <= expandX && MathF.Abs(d.Y) <= expandY && MathF.Abs(d.Z) <= expandZ)
            {
                island.Sleeping = false;
                if (island.CanSecondarySplit &&
                    island.SplitGeneration < island.MaxAllowedSplitGeneration &&
                    island.Voxels.Length >= VoxelIslandBody.HardImpactMinVoxels &&
                    _splitCandidateScratch.Count < 6)
                {
                    _splitCandidateScratch.Add(island);
                }
            }
        }

        for (int i = 0; i < _splitCandidateScratch.Count; i++)
        {
            VoxelIslandBody target = _splitCandidateScratch[i];
            if (GodotObject.IsInstanceValid(target) && target.IsActiveInWorld)
                OnIslandHardImpact(target, footCenterWorld, downwardSpeedMps * 1.15f, Vector3.Up);
        }
    }

    private void EnforceIslandSafetyCap()
    {
        int activeCount = ActiveVoxelIslandCount;
        if (activeCount <= _maxActiveIslands)
            return;

        int excess = activeCount - _maxActiveIslands;

        // NEVER delete falling, fresh, or > 6-voxel chunks!
        // Only gently accelerate dust dissolve on the oldest undisturbed sleeping tiny (<= 6 voxel) chips.
        for (int i = 0; i < _islands.Count && excess > 0; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) ||
                !island.IsActiveInWorld ||
                !island.IsTinyLooseRubble ||
                island.DissolvingToDust)
            {
                continue;
            }

            if (island.RestAgeSec >= 6.0f)
            {
                island.BeginDustDissolve(_simTime);
                excess--;
            }
        }
    }

    // =========================================================================
    // Voxel Fire, Structural Pressure & Chunk Remeshing
    // =========================================================================

    private void StepVoxelFire(float dt)
    {
        IElementalFireEngine? fx = SandboxServices.Instance?.ElementalFire;
        Vector3 windVec = fx?.CurrentWind ?? new Vector3(2.5f, 0f, 1.0f);
        float windSpeed = windVec.Length();
        NumVec3 windDir = windSpeed > 0.05f
            ? new NumVec3(windVec.X / windSpeed, windVec.Y / windSpeed, windVec.Z / windSpeed)
            : new NumVec3(1f, 0f, 0f);

        _burnedOutScratch.Clear();
        _flameEmitScratch.Clear();
        _smokeEmitScratch.Clear();

        Fire.Step(
            World,
            dt,
            _simTime,
            windDir,
            windSpeed,
            _burnedOutScratch,
            _flameEmitScratch,
            _smokeEmitScratch);

        // Full Wave-9 volumetric licking flame columns + wind-bent rising charcoal smoke + micro-embers
        if (fx != null)
        {
            var fireEngine = fx as DestructionSandbox.Elemental.ElementalFireEngine;
            int flameCount = _flameEmitScratch.Count;
            int maxFlames = _governorThrottled ? 2 : 3;
            if (flameCount > 0)
            {
                int stride = Math.Max(1, flameCount / maxFlames);
                int start = _fireEmitCursor % stride;
                int emitted = 0;
                for (int i = start; i < flameCount && emitted < maxFlames; i += stride)
                {
                    Vector3 pos = ToGd(_flameEmitScratch[i]);
                    fireEngine?.InjectVoxelFlamePuff(pos, dt, _simTime + i * 0.73f, emitSmoke: (emitted < 2));
                    SandboxServices.Instance?.Props?.ApplyHeatToProps(pos, radius: 1.85f, heat: 0.75f);
                    emitted++;
                }
            }

            _fireEmitCursor++;
        }

        // Whenever wood supports burn out to Air, immediately drop unsupported stone chimneys/roofs/anvils!
        if (_burnedOutScratch.Count > 0)
        {
            _detachScratch.Clear();
            VoxelStructuralSolver.SolveConnectivity(
                World,
                World.DirtyChunks,
                _simTime,
                _detachScratch);

            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            _pressureSolveRequested = true;
            OccupancyDirty = true;
        }
    }

    private bool HasHeavyElevatedIslands()
    {
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (GodotObject.IsInstanceValid(island) &&
                island.IsActiveInWorld &&
                island.Mass >= HeavyIslandLoadMinMassKg &&
                island.GlobalPosition.Y >= HeavyIslandLoadMinY &&
                island.LinearVelocity.LengthSquared() < 4.0f)
            {
                return true;
            }
        }
        return false;
    }

    private void RunWeightAndPressureSolve()
    {
        _combinedLoadsScratch.Clear();
        for (int i = 0; i < _latestExternalLoads.Count; i++)
            _combinedLoadsScratch.Add(_latestExternalLoads[i]);

        // Also include heavy resting fallen slabs (> 400 kg above Y = 0.6m) exerting real dead weight
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) ||
                !island.IsActiveInWorld ||
                island.Mass < HeavyIslandLoadMinMassKg)
            {
                continue;
            }

            Vector3 pos = island.GlobalPosition;
            if (pos.Y < HeavyIslandLoadMinY || island.LinearVelocity.LengthSquared() >= 4.0f)
                continue;

            float radius = Mathf.Clamp(island.BoundingRadiusMeters * 0.85f, 0.45f, 2.5f);
            float footY = MathF.Max(0f, pos.Y - island.BoundingRadiusMeters * 0.45f);
            _combinedLoadsScratch.Add(new ExternalWeightLoad(
                new NumVec3(pos.X, footY, pos.Z),
                radius,
                island.Mass * 9.81f));
        }

        _detachScratch.Clear();
        int detachedVoxels = VoxelStructuralSolver.SolveWeightAndPressure(
            World,
            _combinedLoadsScratch,
            _simTime,
            _detachScratch,
            out _);

        if (_detachScratch.Count > 0)
            SpawnIslandsFromClusters(_detachScratch);

        if (detachedVoxels > 0)
            OccupancyDirty = true;
    }

    private void RebuildDirtyChunks(int maxBudget)
    {
        if (World.DirtyChunks.Count == 0 || maxBudget <= 0)
            return;

        _dirtyDrainScratch.Clear();
        foreach (ChunkCoord cc in World.DirtyChunks)
        {
            _dirtyDrainScratch.Add(cc);
            if (_dirtyDrainScratch.Count >= maxBudget)
                break;
        }

        for (int i = 0; i < _dirtyDrainScratch.Count; i++)
        {
            ChunkCoord cc = _dirtyDrainScratch[i];
            World.DirtyChunks.Remove(cc);
            RebuildSingleChunk(cc);
        }

        if (_dirtyDrainScratch.Count > 0)
            OccupancyDirty = true;
    }

    private void RebuildSingleChunk(ChunkCoord cc)
    {
        bool hasChunk = World.TryGetChunk(cc, out VoxelChunk chunk);
        if (!hasChunk || chunk.SolidCount <= 0)
        {
            if (_chunkNodes.TryGetValue(cc, out ChunkNodeRecord? emptyRec))
            {
                emptyRec.MeshNode.Mesh = null;
                emptyRec.Body.Visible = false;
                emptyRec.Body.CollisionLayer = 0;
                emptyRec.Body.CollisionMask = 0;
                VoxelMeshBridge.RebuildBoxColliders(emptyRec.Body, Array.Empty<VoxelColliderBox>(), emptyRec.ColliderPool);
            }

            if (hasChunk)
                chunk.MarkClean();
            return;
        }

        VoxelMeshData meshData = VoxelGreedyMesher.BuildChunkMesh(World, cc, buildColliders: true);
        ArrayMesh? gdMesh = VoxelMeshBridge.BuildGodotMesh(meshData);

        if (!_chunkNodes.TryGetValue(cc, out ChunkNodeRecord? rec))
        {
            rec = CreateChunkNodeRecord(cc);
            _chunkNodes[cc] = rec;
        }

        rec.MeshNode.Mesh = gdMesh;
        bool hasGeometry = gdMesh != null;
        rec.Body.Visible = hasGeometry;
        rec.Body.CollisionLayer = hasGeometry ? StructuralLayers.StaticStructure : 0u;
        rec.Body.CollisionMask = hasGeometry ? 0xFFFFFFFFu : 0u;

        VoxelMeshBridge.RebuildBoxColliders(rec.Body, meshData.ColliderBoxes, rec.ColliderPool);
        chunk.MarkClean();
    }

    private ChunkNodeRecord CreateChunkNodeRecord(ChunkCoord cc)
    {
        EnsureContainersInitialized();
        var body = new StaticBody3D
        {
            Name = $"Chunk_{cc.X}_{cc.Y}_{cc.Z}",
            Position = new Vector3(
                cc.X * ChunkSizeMeters,
                cc.Y * ChunkSizeMeters,
                cc.Z * ChunkSizeMeters),
            Scale = Vector3.One, // STRICT JOLT RULE
            CollisionLayer = StructuralLayers.StaticStructure,
            CollisionMask = 0xFFFFFFFFu,
            PhysicsMaterialOverride = _chunkPhysicsMat
        };
        body.SetMeta("is_voxel_chunk", true);

        var meshNode = new MeshInstance3D
        {
            Name = "ChunkMesh",
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        body.AddChild(meshNode);
        _chunksRoot.AddChild(body);

        return new ChunkNodeRecord
        {
            Coord = cc,
            Body = body,
            MeshNode = meshNode
        };
    }

    // =========================================================================
    // Lossless 15-Second Hold-Ctrl+Z Time Rewind
    // =========================================================================

    private void StepRewindPlayback()
    {
        int undone = World.RewindToTime(_simTime);
        if (undone > 0)
        {
            Fire.RewindSync(World);
            OccupancyDirty = true;
        }

        for (int i = _islands.Count - 1; i >= 0; i--)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion())
            {
                _islands.RemoveAt(i);
                continue;
            }

            if (island.BornSimTime > _simTime + 0.005f)
            {
                island.SetHiddenForRewind(true);
            }
            else
            {
                if (island.HiddenForRewind)
                    island.SetHiddenForRewind(false);

                if (island.IsRetired)
                {
                    if (island.RetiredAtSimTime > _simTime)
                    {
                        bool wasDissolved = island.RetiredByDissolve;
                        island.RestoreFromRetirementForRewind(_simTime);
                        if (wasDissolved && ActivePulverizedCount > 0)
                            ActivePulverizedCount--;
                    }
                    else
                    {
                        island.Visible = false;
                    }
                }
                else if (island.DissolvingToDust)
                {
                    island.SyncDissolveVisualDuringRewind(_simTime);
                }
            }
        }

        if (World.DirtyChunks.Count > 0)
            RebuildDirtyChunks(DirtyChunksPerRewindTick);
    }

    private void CommitRewindToLive()
    {
        World.CommitAtTime(_simTime);
        Fire.RewindSync(World);

        if (World.DirtyChunks.Count > 0)
            RebuildDirtyChunks(maxBudget: 64);

        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;

        for (int i = _islands.Count - 1; i >= 0; i--)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion())
            {
                _islands.RemoveAt(i);
                continue;
            }

            if (island.BornSimTime > _simTime + 0.005f)
            {
                rewind?.UnregisterTrackedBody(island.IslandBodyId);
                island.QueueFree();
                _islands.RemoveAt(i);
                continue;
            }

            island.CommitLiveStateAfterRewind();
        }

        OccupancyDirty = true;
    }

    private void PruneExpiredHistory()
    {
        float minKeepTime = _simTime - RewindHistoryRetentionSec;
        if (minKeepTime > 0f)
            World.PruneMutationsOlderThan(minKeepTime);

        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;

        for (int i = _islands.Count - 1; i >= 0; i--)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion())
            {
                _islands.RemoveAt(i);
                continue;
            }

            if (island.IsRetired && (_simTime - island.RetiredAtSimTime) > RewindHistoryRetentionSec)
            {
                rewind?.UnregisterTrackedBody(island.IslandBodyId);
                island.QueueFree();
                _islands.RemoveAt(i);
            }
        }
    }

    // =========================================================================
    // Remaining IStructuralEngine Contract Methods
    // =========================================================================

    public void GetOccupancyGrid(byte[] dst, int sizeX, int sizeY, int sizeZ, Vector3 origin, float cellSize)
    {
        if (dst == null || sizeX <= 0 || sizeY <= 0 || sizeZ <= 0 || cellSize <= 0.01f)
            return;

        int total = sizeX * sizeY * sizeZ;
        if (dst.Length < total)
            return;

        Array.Clear(dst, 0, total);

        float halfCell = cellSize * 0.5f;
        float quarterCell = cellSize * 0.25f;

        for (int z = 0; z < sizeZ; z++)
        {
            float wz = origin.Z + z * cellSize + halfCell;
            int zOff = z * sizeY * sizeX;
            for (int y = 0; y < sizeY; y++)
            {
                float wy = origin.Y + y * cellSize + halfCell;
                int yzOff = zOff + y * sizeX;
                for (int x = 0; x < sizeX; x++)
                {
                    float wx = origin.X + x * cellSize + halfCell;

                    // Sample center + 2 slight offsets so thin 0.25m voxel walls cleanly contain PBF water
                    if (World.GetVoxel(VoxelConstants.WorldToVoxel(new NumVec3(wx, wy, wz))).IsSolid ||
                        World.GetVoxel(VoxelConstants.WorldToVoxel(new NumVec3(wx - quarterCell, wy, wz - quarterCell))).IsSolid ||
                        World.GetVoxel(VoxelConstants.WorldToVoxel(new NumVec3(wx + quarterCell, wy, wz + quarterCell))).IsSolid)
                    {
                        dst[yzOff + x] = 1;
                    }
                }
            }
        }

        OccupancyDirty = false;
    }

    public void UpdateStressOverlay(bool enabled)
    {
        _stressOverlayEnabled = enabled;
        RenderingServer.GlobalShaderParameterSet("u_stress_view", enabled ? 1.0f : 0.0f);
    }

    public void RefreshMaterialVisuals()
    {
        VoxelMeshBridge.ClearMaterialCache();
        foreach (KeyValuePair<ChunkCoord, VoxelChunk> kv in World.Chunks)
        {
            if (kv.Value.SolidCount > 0)
            {
                kv.Value.MarkDirty(mesh: true, collider: false);
                World.DirtyChunks.Add(kv.Key);
            }
        }
    }

    public void ClearAll(bool clearRubble = true)
    {
        World.ClearAll();
        Fire.Clear();
        _pendingExternalLoads.Clear();
        _latestExternalLoads.Clear();
        _combinedLoadsScratch.Clear();

        foreach (KeyValuePair<ChunkCoord, ChunkNodeRecord> kv in _chunkNodes)
        {
            ChunkNodeRecord rec = kv.Value;
            if (GodotObject.IsInstanceValid(rec.Body))
                rec.Body.QueueFree();
        }
        _chunkNodes.Clear();

        if (clearRubble)
        {
            ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
            for (int i = 0; i < _islands.Count; i++)
            {
                VoxelIslandBody island = _islands[i];
                if (GodotObject.IsInstanceValid(island))
                {
                    rewind?.UnregisterTrackedBody(island.IslandBodyId);
                    island.QueueFree();
                }
            }
            _islands.Clear();
        }

        WholeBricksPoppedCount = 0;
        InternalBrickFracturesCount = 0;
        AnvilPenetrationsCount = 0;
        ActivePulverizedCount = 0;
        _pressureSolveRequested = false;
        _pressureTimer = 0f;
        _fireStepAccum = 0f;
        OccupancyDirty = true;
    }

    public void ClearTinyShards()
    {
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (GodotObject.IsInstanceValid(island) &&
                island.IsActiveInWorld &&
                island.IsTinyLooseRubble &&
                !island.DissolvingToDust)
            {
                island.BeginDustDissolve(_simTime);
            }
        }
    }

    public void ApplyQualityPreset(QualityPreset preset, bool governorThrottled)
    {
        _governorThrottled = governorThrottled;
        _maxActiveIslands = preset.Tier switch
        {
            QualityTier.Low => 280,
            QualityTier.Medium => 400,
            QualityTier.High => 550,
            QualityTier.Ultra => 750,
            _ => 550
        };
        if (governorThrottled)
            _maxActiveIslands = Math.Max(220, (_maxActiveIslands * 3) / 4);

        EnforceIslandSafetyCap();
    }

    public void ApplyDamage(int nodeId, float damage, Vector3 impactPos, Vector3 impactImpulse)
    {
        if (IsRewindingNow() || damage <= 0.1f)
            return;

        float radius = Mathf.Clamp(0.42f + damage * 0.0085f, 0.42f, 1.85f);
        float impulse = Mathf.Clamp(impactImpulse.Length(), 4.0f, 38.0f);
        ApplyBlast(new BlastEvent(ToNum(impactPos), radius, impulse, damage, FireSplashRadius: 0f));
    }

    public int ApplyDamageToDebrisAt(
        Vector3 worldPos,
        float radius,
        float damage,
        float impulseForce,
        bool allowInstantPulverize = false)
    {
        if (IsRewindingNow() || radius <= 0.05f)
            return 0;

        // Thermal burn path from ElementalFireEngine (impulseForce <= 0.001f && !allowInstantPulverize)
        if (impulseForce <= 0.001f && !allowInstantPulverize)
        {
            Fire.IgniteArea(World, ToNum(worldPos), radius, MathF.Max(0.8f, damage * 0.25f), _simTime);
            return 0;
        }

        int affected = 0;
        float radSq = radius * radius;
        _splitCandidateScratch.Clear();

        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) ||
                !island.IsActiveInWorld ||
                island.Freeze ||
                !island.IsInsideTree() ||
                island.AgeSec < 0.08f)
            {
                continue;
            }

            Vector3 delta = island.GlobalPosition - worldPos;
            float distSq = delta.LengthSquared();
            if (distSq > radSq)
                continue;

            affected++;
            float dist = MathF.Sqrt(MathF.Max(0.04f, distSq));
            Vector3 pushDir = dist > 0.05f ? (delta / dist) : Vector3.Up;
            ApplySafeCentralImpulse(island, (pushDir + Vector3.Up * 0.3f).Normalized() * Mathf.Clamp(impulseForce * 1.2f, 4f, 65f));

            if (island.CanSecondarySplit &&
                (damage >= 45f || allowInstantPulverize) &&
                _splitCandidateScratch.Count < 6)
            {
                _splitCandidateScratch.Add(island);
            }
        }

        for (int i = 0; i < _splitCandidateScratch.Count; i++)
        {
            VoxelIslandBody target = _splitCandidateScratch[i];
            if (GodotObject.IsInstanceValid(target) && target.IsActiveInWorld)
            {
                Vector3 n = (target.GlobalPosition - worldPos).Normalized();
                if (n.LengthSquared() < 0.01f) n = Vector3.Up;
                OnIslandHardImpact(target, worldPos, Mathf.Clamp(8.5f + damage * 0.14f, 8.5f, 26.0f), n);
            }
        }

        return affected;
    }

    public bool ApplyDamageToShardBody(Node hitBody, Vector3 hitWorldPos, float damage, float impulseForce)
    {
        if (IsRewindingNow() || hitBody is not VoxelIslandBody island || !island.IsActiveInWorld)
            return false;

        Vector3 pushDir = (island.GlobalPosition - hitWorldPos).Normalized();
        if (pushDir.LengthSquared() < 0.01f)
            pushDir = Vector3.Up;

        ApplySafeCentralImpulse(island, (pushDir + Vector3.Up * 0.25f).Normalized() * Mathf.Clamp(impulseForce * 1.4f, 4f, 75f));

        if (island.CanSecondarySplit && damage >= 30f)
        {
            OnIslandHardImpact(island, hitWorldPos, Mathf.Clamp(8.5f + damage * 0.15f, 8.5f, 26.0f), pushDir);
        }

        return true;
    }

    public void ApplyFluidImpulseAt(Vector3 worldPos, Vector3 velocity, float strength)
    {
        if (IsRewindingNow() || strength <= 0.01f)
            return;

        // Water stream cools & extinguishes burning micro-voxels!
        if (Fire.ActiveVoxelCount > 0)
        {
            Fire.ExtinguishArea(World, ToNum(worldPos), radiusMeters: 1.65f, coolingStrength: strength * 0.85f, _simTime);
        }

        float radSq = 2.4f * 2.4f;
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) ||
                !island.IsActiveInWorld ||
                island.Freeze ||
                !island.IsInsideTree() ||
                island.AgeSec < 0.08f)
            {
                continue;
            }

            if (island.GlobalPosition.DistanceSquaredTo(worldPos) > radSq)
                continue;

            ApplySafeCentralImpulse(island, velocity * (strength * MathF.Min(island.Mass, 45f) * 0.06f));
        }
    }

    // Legacy 2m piece-grid stubs (safe no-ops / voxel-backed equivalents so interface stays 100% crash-free)
    public int PlacePiece(GridPos pos, int rotY, string pieceId, string materialId, bool runStressCheck = true) => -1;
    public bool RemovePiece(int nodeId, bool runStressCheck = true) => false;
    public bool RemovePieceAt(GridPos pos, bool runStressCheck = true) => false;

    public StabilityPreviewState PreviewPlacement(
        GridPos pos,
        int rotY,
        string pieceId,
        string materialId,
        out float loadRatio)
    {
        loadRatio = 0f;
        return StabilityPreviewState.Stable;
    }

    public bool TryGetNodeAt(GridPos pos, out int nodeId)
    {
        nodeId = -1;
        return false;
    }

    public bool TryGetNodeInfo(
        int nodeId,
        out GridPos pos,
        out int rotY,
        out string pieceId,
        out string materialId,
        out float loadRatio)
    {
        pos = default;
        rotY = 0;
        pieceId = string.Empty;
        materialId = "concrete";
        loadRatio = 0f;
        return false;
    }

    public int FindNearestNode(Vector3 worldPos, float maxDistMeters) => -1;
    public float GetPieceRipThreshold(int nodeId) => 100f;
    public bool RipPiece(int nodeId, Vector3 pullImpulse) => false;
    public void SetNodeThermalVisuals(int nodeId, float charAmount, float sootAmount, float wetness) { }

    public BlueprintDocument ExportToBlueprint(string name, string type) => new()
    {
        Name = string.IsNullOrWhiteSpace(name) ? "voxel_showcase" : name,
        Type = string.IsNullOrWhiteSpace(type) ? "arena" : type
    };

    public void StampBlueprint(BlueprintDocument doc, GridPos originOffset, int rotY = 0, bool clearFirst = false)
    {
        if (clearFirst)
            StampVoxelShowcaseCity();
    }

    public IEnumerable<int> GetAllActiveNodeIds() => Array.Empty<int>();

    private static bool IsRewindingNow() => SandboxServices.Instance?.TimeRewind is { IsRewinding: true };
    private static Vector3 ToGd(NumVec3 v) => new(v.X, v.Y, v.Z);
    private static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);
}
