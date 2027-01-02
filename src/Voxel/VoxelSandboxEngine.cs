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
    private const float PressureSolveIntervalSec = 0.85f;
    private const float FireStepIntervalSec = 0.12f;
    private const float PruneIntervalSec = 1.0f;
    private const float RewindHistoryRetentionSec = 16.5f;
    private const float HeavyIslandLoadMinMassKg = 650.0f;
    private const float HeavyIslandLoadMinY = 1.60f;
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
    public PresetMapLayout? CurrentPresetLayout { get; private set; }
    public SandboxMapKind ActiveMap { get; private set; } = SandboxMapKind.StudioCity;

    // IVoxelSandboxEngine telemetry
    public int TotalSolidVoxels => World.SolidVoxelCount;
    public int WholeBricksPoppedCount { get; private set; }
    public int InternalBrickFracturesCount { get; private set; }
    public int AnvilPenetrationsCount { get; private set; }
    public int BurningVoxelCount => Fire.BurningVoxelCount;
    public int GlassCascadeShattersCount { get; private set; }

    private sealed class PendingGlassRipple
    {
        public Vector3 OriginWorld;
        public Vector3 OutwardDir;
        public float ImpulseSpeed;
        public List<List<VoxelCoord>> Waves = new();
        public int NextWaveIndex;
        public float WaveTimer;
        public float WaveIntervalSec;
    }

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

    private sealed class StampedVehicleMeta
    {
        public byte BuildingId;
        public VoxelVehicleKind Kind;
        public NumVec3 ForwardDir;
        public Vector3 ApproxCenter;
        public List<Node3D> AttachedFuelCores = new();
    }

    private readonly Dictionary<ChunkCoord, ChunkNodeRecord> _chunkNodes = new(256);
    private readonly Dictionary<int, (MeshInstance3D BatchMesh, List<ChunkCoord> Chunks)> _intactBatches = new(32);
    private readonly Dictionary<ChunkCoord, int> _chunkToBatchId = new(256);
    private readonly List<VoxelIslandBody> _islands = new(256);
    private readonly Dictionary<byte, StampedVehicleMeta> _stampedVehicles = new(32);
    private byte _nextVehicleBuildingId = 180;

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
    private readonly List<VoxelCoord> _brokenGlassScratch = new(128);
    private readonly List<PendingGlassRipple> _pendingGlassRipples = new(16);
    private readonly Dictionary<VoxelCoord, float> _macroStressMap = new(2048);
    private readonly Dictionary<VoxelCoord, int> _macroStressBuckets = new(2048);

    private int _maxActiveIslands = 180;
    private bool _governorThrottled;
    private int _nextIslandBodyId = 300_000;
    private bool _stressOverlayEnabled;

    private float _simTime;
    private float _prevRewindBufferedSec;
    private bool _wasRewinding;
    private float _pressureTimer;
    private bool _pressureSolveRequested;
    private ulong _lastPressureLoadHash;
    private float _fireStepAccum;
    private float _pruneTimer;
    private int _ticksWithoutExternalLoad;
    private int _fireEmitCursor;
    private int _hardSplitsThisTick;
    private float _glassAudioCooldown;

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

        if (_glassAudioCooldown > 0f)
            _glassAudioCooldown = MathF.Max(0f, _glassAudioCooldown - dt);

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
            _pendingGlassRipples.Clear();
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

        // 0. Advance fast connected-glass ripple cascades (pane-by-pane domino shattering!)
        if (_pendingGlassRipples.Count > 0)
            TickGlassRipples(dt);

        // 1. Tick dynamic voxel islands & IMMEDIATELY DELETE any part that has faded out, split, been erased, or fallen off the map!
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

            if (island.IsRetired || island.IsVoidParked)
            {
                rewind?.UnregisterTrackedBody(island.IslandBodyId);
                island.DisposeResourcesBeforeFree();
                island.QueueFree();
                _islands.RemoveAt(i);
            }
        }

        // 1b. Drive autonomous living cars & trucks (street cruising AI, obstacle braking, headlights, exhaust puffs)
        TickLivingVehicles(dt, plateHalfExtent);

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

        // 3. Periodic weight & structural pressure solve (only when structural edits happen or heavy loads actually move!)
        _pressureTimer += dt;
        if (_pressureTimer >= PressureSolveIntervalSec)
        {
            _pressureTimer = 0f;
            ulong loadHash = ComputeHeavyLoadSignature();
            bool loadsChanged = loadHash != _lastPressureLoadHash;
            if (_pressureSolveRequested || (loadsChanged && loadHash != 0UL))
            {
                _pressureSolveRequested = false;
                _lastPressureLoadHash = loadHash;
                RunWeightAndPressureSolve();
            }
            else if (loadsChanged)
            {
                _lastPressureLoadHash = 0UL;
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
        StampPresetMap(SandboxMapKind.StudioCity);
    }

    public PresetMapLayout StampPresetMap(SandboxMapKind map)
    {
        ClearAll(clearRubble: true);
        ActiveMap = map;

        PresetMapLayout preset;
        if (map == SandboxMapKind.StudioCity)
        {
            CurrentLayout = VoxelArchitectureBuilder.StampShowcaseCity(World);
            preset = new PresetMapLayout
            {
                MapKind = SandboxMapKind.StudioCity,
                DisplayName = PresetMapBuilder.GetDisplayName(SandboxMapKind.StudioCity),
                TotalVoxelsStamped = CurrentLayout.TotalVoxelsStamped,
                DefaultCameraTarget = new NumVec3(0f, 2.0f, 0f),
                DefaultOrthoSize = 46.0f,
                StarterBarrelPositions = CurrentLayout.StarterBarrelPositions,
                PrimaryLandmark = CurrentLayout.OfficeTowerCenter,
                SecondaryLandmark = CurrentLayout.WarehouseCenter,
                TertiaryLandmark = CurrentLayout.CabinCenter,
                HeroDropPoint = CurrentLayout.TowerRoofDropPoint
            };
        }
        else
        {
            CurrentLayout = null;
            preset = PresetMapBuilder.StampPresetMap(World, map);
        }

        CurrentPresetLayout = preset;

        if (_stressOverlayEnabled)
        {
            _macroStressBuckets.Clear();
            RunWeightAndPressureSolve();
        }

        // Park reference-replicated breakable voxel vehicles naturally on open streets & lanes (0 overlap, 0 floating!)
        if (map == SandboxMapKind.StudioCity)
        {
            StampVoxelVehicle("sedan", new Vector3(0.0f, 0f, 11.0f), yawDeg: 0f, spawnEmbeddedFuelCores: true);
            StampVoxelVehicle("pickup", new Vector3(0.5f, 0f, 15.0f), yawDeg: 180f, spawnEmbeddedFuelCores: true);
            StampVoxelVehicle("tanker", new Vector3(1.0f, 0f, -5.5f), yawDeg: 0f, spawnEmbeddedFuelCores: true);
        }
        else if (map == SandboxMapKind.ForestValley)
        {
            StampVoxelVehicle("pickup", new Vector3(10.0f, 0.5f, 4.5f), yawDeg: 180f, spawnEmbeddedFuelCores: true);
        }
        else if (map == SandboxMapKind.GlassSkyscraper)
        {
            StampVoxelVehicle("sedan", new Vector3(11.5f, 0f, 8.0f), yawDeg: 90f, spawnEmbeddedFuelCores: true);
            StampVoxelVehicle("tanker", new Vector3(2.0f, 0f, 13.5f), yawDeg: 0f, spawnEmbeddedFuelCores: true);
        }

        // Synchronously build ALL initial chunks so the entire map is meshed & collidable immediately,
        // then merge each untouched building into a single draw call until it needs to split!
        RebuildDirtyChunks(maxBudget: int.MaxValue);
        BatchIntactBuildings();
        ActivateLiveMapVehicles();
        OccupancyDirty = true;

        return preset;
    }

    public WeaponShowcaseLayout StampVoxelWeaponShowcaseArena()
    {
        ClearAll(clearRubble: true);
        WeaponShowcaseLayout layout = WeaponShowcaseArenaBuilder.StampWeaponShowcaseArena(World);
        RebuildDirtyChunks(maxBudget: int.MaxValue);
        BatchIntactBuildings();
        OccupancyDirty = true;
        return layout;
    }

    public SingleWeaponShowcaseLayout StampVoxelSingleWeaponShowcaseArena()
    {
        ClearAll(clearRubble: true);
        SingleWeaponShowcaseLayout layout = WeaponShowcaseArenaBuilder.StampSingleWeaponShowcaseArena(World);
        RebuildDirtyChunks(maxBudget: int.MaxValue);
        OccupancyDirty = true;
        return layout;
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
        float peakPressureKpa = Mathf.Clamp(blast.StructuralDamage * 1.45f, 80.0f, 1200.0f);
        // Map BlastEvent.Impulse into weighty chunk velocity while letting 2x-TNT C4 (620 impulse) pack a heavier punch
        float impulseStrength = Mathf.Clamp(4.0f + blast.Impulse * 0.020f, 5.0f, 16.5f);

        _clusterScratch.Clear();
        _brokenGlassScratch.Clear();
        int brokenVoxels = VoxelDestructionSolver.ApplyBlast(
            World,
            origin,
            radius,
            peakPressureKpa,
            impulseStrength,
            _simTime,
            _clusterScratch,
            outBrokenGlassCoords: _brokenGlassScratch);

        if (_brokenGlassScratch.Count > 0)
        {
            QueueConnectedGlassCascade(
                _brokenGlassScratch,
                ToGd(origin),
                Vector3.Up,
                Mathf.Clamp(impulseStrength * 0.65f, 3.0f, 8.5f));
        }

        // Zero-floating-parts connectivity solve (tilts collapsed upper stories toward/away from the blast void!)
        _detachScratch.Clear();
        if (brokenVoxels > 0 || World.DirtyChunks.Count > 0)
        {
            VoxelStructuralSolver.SolveConnectivity(
                World,
                World.DirtyChunks,
                _simTime,
                _detachScratch,
                recentVoidCenter: origin);

            // Impart outward shockwave heave & topple spin to upper wall sections directly undermined by the blast
            // so undermined masonry topples naturally instead of clamping straight down onto lower blast fragments.
            float heaveRadius = radius * 1.95f;
            for (int i = 0; i < _detachScratch.Count; i++)
            {
                DetachedVoxelCluster dc = _detachScratch[i];
                NumVec3 delta = dc.WorldOrigin - origin;
                float dist = delta.Length();
                if (dist >= heaveRadius)
                    continue;

                float falloff = Math.Clamp(1.0f - dist / heaveRadius, 0.15f, 1.0f);
                NumVec3 horizDir = new(delta.X, 0f, delta.Z);
                float hLen = horizDir.Length();
                horizDir = hLen > 1e-4f ? horizDir / hLen : new NumVec3(0f, 0f, -1f);

                float heaveSpeed = Math.Clamp(impulseStrength * 0.34f * falloff, 1.4f, 4.2f);
                NumVec3 tipAxis = NumVec3.Cross(NumVec3.UnitY, horizDir);
                if (tipAxis.LengthSquared() < 1e-4f) tipAxis = NumVec3.UnitX;
                else tipAxis = NumVec3.Normalize(tipAxis);

                dc.InitialLinearVelocity += horizDir * heaveSpeed + new NumVec3(0f, 0.65f * falloff, 0f);
                dc.InitialAngularVelocity += tipAxis * (1.85f * falloff);
            }

            // Remesh immediate blast-zone chunks BEFORE spawning dynamic islands so Jolt never detects
            // overlapping static chunk colliders on newly detached masonry clusters!
            RebuildDirtyChunks(ImmediateImpactChunkBudget);
            OccupancyDirty = true;

            if (_clusterScratch.Count > 0)
                SpawnIslandsFromClusters(_clusterScratch);

            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            // Immediately evaluate structural pressure on remaining overloaded columns/spans
            RunWeightAndPressureSolve();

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
        else if (_clusterScratch.Count > 0)
        {
            SpawnIslandsFromClusters(_clusterScratch);
        }

        // Apply radial blast impulse & secondary splitting to existing dynamic voxel islands
        ApplyBlastToDynamicIslands(ToGd(origin), radius, impulseStrength, peakPressureKpa);

        // Ignite nearby flammable wood/shingle voxels when blast carries thermal flash
        if (blast.FireSplashRadius > 0.10f)
        {
            Fire.IgniteArea(World, origin, blast.FireSplashRadius, heatIntensity: 2.4f, _simTime);
        }
    }

    /// <summary>
    /// WorldBox-style Antimatter total matter erasure:
    /// - Unconditionally deletes ALL static voxels (including Structural Steel &amp; Reinforced Concrete) inside radiusMeters
    ///   with ZERO rubble clusters, ZERO dust clouds, and ZERO fire.
    /// - Silently retires all dynamic voxel islands inside the sphere (100% restored on Time Rewind).
    /// - Immediately remeshes affected chunks and solves structural connectivity so unsupported upper overhangs
    ///   outside the void collapse realistically under gravity.
    /// </summary>
    public int ApplyAntimatterAnnihilation(Vector3 worldOrigin, float radiusMeters, bool solveConnectivity = true)
    {
        if (IsRewindingNow() || radiusMeters <= 0.05f)
            return 0;

        NumVec3 origin = ToNum(worldOrigin);

        // 1. Delete every static solid voxel touched by the black sphere directly to Air (recorded in rewind history!)
        int erasedVoxels = VoxelDestructionSolver.AnnihilateSphere(World, origin, radiusMeters, _simTime);

        // 2. Extinguish/delete any burning voxel flames touched by the sphere cleanly
        ExtinguishVoxelsAt(worldOrigin, radiusMeters * 1.15f, 120.0f);

        // 3. Silently erase all dynamic debris islands touched by the black sphere (rewind-safe via MarkRetiredBySplit)
        int erasedIslands = 0;
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion() || !island.IsActiveInWorld)
                continue;

            float reach = radiusMeters + island.BoundingRadiusMeters * 0.50f;
            if (island.GlobalPosition.DistanceTo(worldOrigin) <= reach)
            {
                island.MarkRetiredBySplit(_simTime);
                erasedIslands++;
            }
        }

        // 4. Immediately remesh touched chunks; solve full structural connectivity when requested (peak / collapse)
        if (erasedVoxels > 0 || World.DirtyChunks.Count > 0)
        {
            if (solveConnectivity)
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

                RunWeightAndPressureSolve();
            }

            RebuildDirtyChunks(Math.Max(ImmediateImpactChunkBudget, 48));
            OccupancyDirty = true;
        }

        return erasedVoxels + erasedIslands;
    }

    public int ApplyAntimatterGravityPull(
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
        if (IsRewindingNow())
            return 0;

        NumVec3 origin = ToNum(worldOrigin);
        int affected = 0;

        // 1. Staggered collapse suction waves: tear random chunky clumps of weak/medium materials (Brick, Wood,
        //    RoofShingle, Glass, Mortar, Interior Concrete, SheetMetal) inward — NEVER strong Concrete/Steel/Stone/Asphalt!
        if (detachRimNow && rimInnerRadiusMeters > 0.25f)
        {
            float effectiveOuter = rimOuterRadiusMeters > rimInnerRadiusMeters + 0.1f
                ? rimOuterRadiusMeters
                : rimInnerRadiusMeters + Math.Clamp(rimInnerRadiusMeters * 0.48f, 1.45f, 2.65f);

            _clusterScratch.Clear();
            int rimVox = VoxelDestructionSolver.DetachAntimatterRimPull(
                World,
                origin,
                MathF.Max(0.20f, rimInnerRadiusMeters),
                effectiveOuter,
                _simTime,
                _clusterScratch,
                maxClusters: Math.Max(1, maxRimClusters),
                randomSeed: randomSeed);

            if (_clusterScratch.Count > 0)
            {
                SpawnIslandsFromClusters(_clusterScratch);
                affected += _clusterScratch.Count;
            }

            if (rimVox > 0 || World.DirtyChunks.Count > 0)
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

                RunWeightAndPressureSolve();
                RebuildDirtyChunks(Math.Max(ImmediateImpactChunkBudget, 48));
                OccupancyDirty = true;
            }
        }

        // 2. Pull weak/medium dynamic voxel clumps toward the collapsing singularity & eat anything touching the black sphere!
        //    Strong structural slabs (Concrete, Stone, StructuralSteel, RebarSteel, Asphalt) resist suction and are NOT sucked inside.
        if (dt <= 0f) return affected;

        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion() || !island.IsActiveInWorld)
                continue;

            Vector3 pos = island.GlobalPosition;
            float dist = pos.DistanceTo(worldOrigin);

            // Anything physically touching the live pitch-black sphere breaks/erases immediately on contact!
            if (eatRadiusMeters > 0.10f && dist <= eatRadiusMeters + island.BoundingRadiusMeters * 0.42f)
            {
                island.MarkRetiredBySplit(_simTime);
                affected++;
                continue;
            }

            if (pullStrength <= 0.01f || dist > pullRadiusMeters)
                continue;

            // Strong structural materials (Concrete, Stone, StructuralSteel, RebarSteel, Asphalt) resist collapse suction!
            float suctionMult = VoxelDestructionSolver.GetAntimatterSuctionPullMultiplier(island.DominantMaterial);
            if (suctionMult <= 0.001f)
                continue;

            NumVec3 accelSys = DestructionSandbox.Tools.AntimatterMath.ComputeGravityPullAcceleration(
                ToNum(pos), origin, pullRadiusMeters, pullStrength, maxAccelMps2: 44.0f * suctionMult);
            if (accelSys.LengthSquared() <= 1e-4f)
                continue;

            island.Sleeping = false;
            Vector3 toVoidDir = dist > 1e-3f ? (worldOrigin - pos) / dist : Vector3.Up;
            Vector3 vel = island.LinearVelocity;
            float inwardSpeed = vel.Dot(toVoidDir);
            Vector3 tangentVel = vel - toVoidDir * inwardSpeed;

            // Converging black-hole suction: pull cleanly inward up to ~11.5 m/s while damping sideways/outward overshoot
            // so sucked clumps curve straight INTO the shrinking black orb (never slingshotting past it off-screen!)
            Vector3 accel = ToGd(accelSys);
            if (inwardSpeed > 11.5f)
                accel -= toVoidDir * ((inwardSpeed - 11.5f) * 6.0f);
            else if (inwardSpeed < 0f)
                accel -= toVoidDir * (inwardSpeed * 4.8f * pullStrength);

            accel -= tangentVel * (3.4f * pullStrength);

            island.ApplyCentralImpulse(accel * island.Mass * dt);
            Vector3 swirlAxis = (worldOrigin - pos).Cross(Vector3.Up);
            if (swirlAxis.LengthSquared() > 1e-4f)
                island.ApplyTorqueImpulse(swirlAxis.Normalized() * (island.Mass * 0.48f * pullStrength * dt));
            affected++;
        }

        return affected;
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
        _brokenGlassScratch.Clear();
        bool punchedThrough = VoxelDestructionSolver.ApplyAnvilPenetration(
            World,
            ToNum(footCenterWorld),
            ToNum(halfExtentsMeters),
            massKg,
            downwardSpeedMps,
            _simTime,
            _clusterScratch,
            out remainingDownwardSpeedMps,
            out voxelsBroken,
            outBrokenGlassCoords: _brokenGlassScratch);

        if (_brokenGlassScratch.Count > 0)
        {
            QueueConnectedGlassCascade(
                _brokenGlassScratch,
                footCenterWorld,
                Vector3.Down,
                Mathf.Clamp(downwardSpeedMps * 0.45f, 3.0f, 7.5f));
        }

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
    // Connected Glass Fast Ripple Cascade & God Hand Voxel Interactions
    // =========================================================================

    private void QueueConnectedGlassCascade(
        List<VoxelCoord> brokenGlassCoords,
        Vector3 originWorld,
        Vector3 outwardDir,
        float impulseSpeed)
    {
        if (IsRewindingNow() || brokenGlassCoords.Count == 0)
            return;

        var waves = new List<List<VoxelCoord>>(6);
        int found = VoxelDestructionSolver.CollectConnectedGlassCascadeWaves(
            World,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(brokenGlassCoords),
            waves,
            maxVoxels: 1024,
            maxWaves: 6);

        if (found <= 0 || waves.Count == 0)
            return;

        // Immediately telegraph fracture stress across connected panes right ahead of the shatter wave!
        for (int w = 0; w < waves.Count; w++)
        {
            List<VoxelCoord> wave = waves[w];
            for (int i = 0; i < wave.Count; i++)
            {
                VoxelCoord c = wave[i];
                VoxelCell cell = World.GetVoxel(c);
                if (cell.Material == VoxelMaterial.Glass && !cell.IsStressed)
                {
                    cell.IsStressed = true;
                    World.SetVoxel(c, cell, recordMutation: true, _simTime);
                }
            }
        }

        // Fast snappy ripple (~0.05–0.14s total duration across the entire window bay / skylight!)
        float interval = Math.Clamp(0.13f / Math.Max(1, waves.Count), 0.018f, 0.030f);
        _pendingGlassRipples.Add(new PendingGlassRipple
        {
            OriginWorld = originWorld,
            OutwardDir = outwardDir.LengthSquared() > 1e-4f ? outwardDir.Normalized() : Vector3.Up,
            ImpulseSpeed = Math.Clamp(impulseSpeed, 2.2f, 8.8f),
            Waves = waves,
            NextWaveIndex = 0,
            WaveTimer = 0.016f, // First connected ripple ring pops one physics beat after seed impact!
            WaveIntervalSec = interval
        });
    }

    private void TickGlassRipples(float dt)
    {
        bool anyShattered = false;

        for (int r = _pendingGlassRipples.Count - 1; r >= 0; r--)
        {
            PendingGlassRipple ripple = _pendingGlassRipples[r];
            ripple.WaveTimer -= dt;
            if (ripple.WaveTimer > 0f)
                continue;

            while (ripple.NextWaveIndex < ripple.Waves.Count && ripple.WaveTimer <= 0f)
            {
                List<VoxelCoord> wave = ripple.Waves[ripple.NextWaveIndex++];
                ripple.WaveTimer += ripple.WaveIntervalSec;

                _clusterScratch.Clear();
                int shattered = VoxelDestructionSolver.ShatterGlassWave(
                    World,
                    wave,
                    ToNum(ripple.OriginWorld),
                    ToNum(ripple.OutwardDir),
                    ripple.ImpulseSpeed,
                    _simTime,
                    _clusterScratch);

                if (shattered > 0)
                {
                    anyShattered = true;
                    GlassCascadeShattersCount += shattered;

                    if (_clusterScratch.Count > 0)
                        SpawnIslandsFromClusters(_clusterScratch);

                    if (_glassAudioCooldown <= 0f)
                    {
                        _glassAudioCooldown = 0.045f;
                        Vector3 wavePos = ToGd(VoxelConstants.VoxelCenterToWorld(wave[0]));
                        SandboxServices.Instance?.Audio?.PlayImpact(
                            new ImpactAudioEvent("glass", ToNum(wavePos), Mathf.Clamp(28f + shattered * 1.4f, 30f, 110f), true));
                    }
                }
            }

            if (ripple.NextWaveIndex >= ripple.Waves.Count)
                _pendingGlassRipples.RemoveAt(r);
        }

        if (anyShattered)
        {
            _detachScratch.Clear();
            VoxelStructuralSolver.SolveConnectivity(World, World.DirtyChunks, _simTime, _detachScratch);
            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            RebuildDirtyChunks(24);
            OccupancyDirty = true;
        }
    }

    private bool TryFindStaticVoxelCoord(Vector3 worldPos, Vector3 surfaceNormal, out VoxelCoord foundCoord, out VoxelCell foundCell)
    {
        Vector3 n = surfaceNormal.LengthSquared() > 1e-4f ? surfaceNormal.Normalized() : Vector3.Up;
        // Step 0.045m inward behind the struck face to land squarely inside the solid voxel
        Vector3 probe = worldPos - n * 0.045f;
        VoxelCoord baseCoord = VoxelConstants.WorldToVoxel(ToNum(probe));
        VoxelCell cell = World.GetVoxel(baseCoord);
        if (cell.IsSolid)
        {
            foundCoord = baseCoord;
            foundCell = cell;
            return true;
        }

        // Fallback: search immediate 3x3x3 neighborhood around hit point
        float bestDistSq = float.MaxValue;
        foundCoord = default;
        foundCell = VoxelCell.Air;
        bool ok = false;
        NumVec3 numHit = ToNum(worldPos);

        for (int dz = -1; dz <= 1; dz++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    VoxelCoord c = new(baseCoord.X + dx, baseCoord.Y + dy, baseCoord.Z + dz);
                    VoxelCell nc = World.GetVoxel(c);
                    if (!nc.IsSolid) continue;
                    float dSq = NumVec3.DistanceSquared(VoxelConstants.VoxelCenterToWorld(c), numHit);
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        foundCoord = c;
                        foundCell = nc;
                        ok = true;
                    }
                }
            }
        }

        return ok;
    }

    public int ApplyPlasmaSawCut(
        Vector3 segmentStart,
        Vector3 segmentEnd,
        float kerfRadiusMeters,
        float plasmaEnergy,
        out VoxelMaterial dominantMaterial,
        out int damagedSurvivingVoxels,
        bool solveConnectivityNow = true)
    {
        dominantMaterial = VoxelMaterial.Air;
        damagedSurvivingVoxels = 0;
        if (IsRewindingNow())
            return 0;

        _brokenGlassScratch.Clear();
        var ignitedCoords = new List<VoxelCoord>(24);

        int vaporized = VoxelDestructionSolver.ApplyPlasmaSawCut(
            World,
            ToNum(segmentStart),
            ToNum(segmentEnd),
            kerfRadiusMeters,
            plasmaEnergy,
            _simTime,
            out dominantMaterial,
            out _,
            out damagedSurvivingVoxels,
            outBrokenGlassCoords: _brokenGlassScratch,
            outIgnitedCoords: ignitedCoords);

        // Cascade connected glass panes cleanly when the plasma blade touches a window!
        if (_brokenGlassScratch.Count > 0)
        {
            Vector3 cutDir = (segmentEnd - segmentStart);
            Vector3 pushDir = cutDir.LengthSquared() > 1e-4f ? cutDir.Normalized() : Vector3.Forward;
            QueueConnectedGlassCascade(_brokenGlassScratch, segmentStart, pushDir, impulseSpeed: 5.4f);
        }

        // Ignite flammable timber/foliage voxels bordering the superheated plasma kerf!
        if (ignitedCoords.Count > 0)
        {
            Vector3 mid = (segmentStart + segmentEnd) * 0.5f;
            Fire.IgniteArea(World, ToNum(mid), MathF.Max(0.45f, kerfRadiusMeters + 0.35f), heatIntensity: 2.2f, _simTime);
            SandboxServices.Instance?.ElementalFire?.IgniteAt(segmentStart, radius: MathF.Max(0.85f, kerfRadiusMeters * 2.8f), heatAmount: 1.55f);
        }

        // Cut / ablate any loose dynamic voxel chunks along the blade path too
        Vector3 cutMid = (segmentStart + segmentEnd) * 0.5f;
        float halfLen = segmentStart.DistanceTo(segmentEnd) * 0.5f;
        int debrisHit = ApplyDamageToDebrisAt(
            cutMid,
            MathF.Min(2.4f, halfLen + kerfRadiusMeters + 0.35f),
            damage: MathF.Min(160f, plasmaEnergy * 0.45f),
            impulseForce: 4.5f,
            allowInstantPulverize: false);

        // Superheat nearby explosive barrels & trigger sympathetic C4 charges!
        SandboxServices.Instance?.Props?.ApplyHeatToProps(segmentStart, MathF.Max(1.35f, kerfRadiusMeters * 3.5f), heat: 3.2f);
        DestructionSandbox.Tools.ToolController.Instance?.C4?.ApplyExternalForce(
            segmentStart, MathF.Max(0.9f, kerfRadiusMeters * 2.4f), forceStrength: 180f);

        if (vaporized > 0 || damagedSurvivingVoxels > 0 || World.DirtyChunks.Count > 0)
        {
            if (solveConnectivityNow && vaporized > 0)
            {
                _detachScratch.Clear();
                VoxelStructuralSolver.SolveConnectivity(
                    World,
                    World.DirtyChunks,
                    _simTime,
                    _detachScratch,
                    recentVoidCenter: ToNum(segmentStart));
                if (_detachScratch.Count > 0)
                    SpawnIslandsFromClusters(_detachScratch);
                _pressureSolveRequested = true;
            }

            // Emit subtle material-colored vaporization dust wisps
            if (vaporized > 0 && dominantMaterial != VoxelMaterial.Air)
            {
                NumVec3 tint = VoxelMaterialTable.GetDustTint(dominantMaterial);
                Vector3 dustNormal = (segmentStart - segmentEnd).LengthSquared() > 1e-4f
                    ? (segmentStart - segmentEnd).Normalized()
                    : Vector3.Up;
                SandboxServices.Instance?.ElementalFire?.SpawnFractureDustParticles(
                    segmentStart,
                    dustNormal,
                    new Color(tint.X, tint.Y, tint.Z, 1.0f),
                    count: Math.Clamp(2 + vaporized / 6, 2, 10),
                    spreadRadius: MathF.Max(0.22f, kerfRadiusMeters),
                    speedScale: 0.72f);
            }

            RebuildDirtyChunks(24);
            OccupancyDirty = true;
        }

        return vaporized + debrisHit;
    }

    public int ApplyCryoFreeze(Vector3 worldCenter, float radiusMeters, out int extinguishedCount)
    {
        extinguishedCount = 0;
        if (IsRewindingNow() || radiusMeters <= 0.08f)
            return 0;

        int frozen = VoxelDestructionSolver.ApplyCryoFreeze(
            World,
            ToNum(worldCenter),
            radiusMeters,
            _simTime,
            out extinguishedCount);

        // Extinguish active fire & cool thermal puddles inside the freeze zone!
        Fire.ExtinguishArea(World, ToNum(worldCenter), radiusMeters * 1.15f, coolingStrength: 3.5f, _simTime);
        SandboxServices.Instance?.ElementalFire?.ApplyWaterCooling(worldCenter, radiusMeters * 1.35f, coolingStrength: 3.5f);

        // Emit crisp glacial mist / crystalline frost burst
        var frostColor = new Color(0.76f, 0.94f, 1.0f, 1.0f);
        SandboxServices.Instance?.ElementalFire?.SpawnFractureDustParticles(
            worldCenter,
            Vector3.Up,
            frostColor,
            count: Math.Clamp(6 + frozen / 22, 6, 18),
            spreadRadius: MathF.Max(0.45f, radiusMeters * 0.72f),
            speedScale: 0.65f);

        // Also chill nearby loose dynamic islands so they turn brittle on next impact!
        float affectSq = (radiusMeters + 0.6f) * (radiusMeters + 0.6f);
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion() || !island.IsActiveInWorld)
                continue;
            if (island.GlobalPosition.DistanceSquaredTo(worldCenter) <= affectSq)
            {
                island.LinearVelocity *= 0.86f;
                island.AngularVelocity *= 0.86f;
            }
        }

        if (frozen > 0 || World.DirtyChunks.Count > 0)
        {
            RebuildDirtyChunks(28);
            OccupancyDirty = true;
        }

        return frozen;
    }

    public int ApplyOrbitalIonStrike(Vector3 targetGroundPos, float coreRadiusMeters, bool solveConnectivityNow = true)
    {
        if (IsRewindingNow() || coreRadiusMeters <= 0.25f)
            return 0;

        _brokenGlassScratch.Clear();
        var ignitedCoords = new List<VoxelCoord>(48);

        int vaporized = VoxelDestructionSolver.ApplyOrbitalIonColumn(
            World,
            ToNum(targetGroundPos),
            coreRadiusMeters,
            _simTime,
            out _,
            outBrokenGlassCoords: _brokenGlassScratch,
            outIgnitedCoords: ignitedCoords);

        if (_brokenGlassScratch.Count > 0)
        {
            QueueConnectedGlassCascade(_brokenGlassScratch, targetGroundPos + Vector3.Up * 2.5f, Vector3.Up, impulseSpeed: 7.5f);
        }

        if (ignitedCoords.Count > 0)
        {
            Fire.IgniteArea(World, ToNum(targetGroundPos + Vector3.Up * 1.0f), coreRadiusMeters + 1.2f, heatIntensity: 3.0f, _simTime);
            SandboxServices.Instance?.ElementalFire?.IgniteAt(targetGroundPos + Vector3.Up * 0.4f, radius: coreRadiusMeters + 1.4f, heatAmount: 2.2f);
        }

        // Vaporize / fling dynamic islands inside & near the sky-to-ground ion column!
        float colOuter = coreRadiusMeters + 2.8f;
        float colOuterSq = colOuter * colOuter;
        float colCoreSq = (coreRadiusMeters + 0.35f) * (coreRadiusMeters + 0.35f);
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion() || !island.IsActiveInWorld)
                continue;

            Vector3 diff = island.GlobalPosition - targetGroundPos;
            float horizSq = diff.X * diff.X + diff.Z * diff.Z;
            if (horizSq <= colCoreSq)
            {
                island.MarkRetiredBySplit(_simTime);
            }
            else if (horizSq <= colOuterSq)
            {
                Vector3 pushDir = new Vector3(diff.X, 0.35f, diff.Z);
                pushDir = pushDir.LengthSquared() > 1e-4f ? pushDir.Normalized() : Vector3.Up;
                ApplySafeCentralImpulse(island, pushDir * MathF.Min(island.Mass * 14.0f, 380f));
            }
        }

        // Detonate barrels, fuel tankers & C4 along the orbital column!
        Vector3 blastCenter = targetGroundPos + Vector3.Up * 1.4f;
        SandboxServices.Instance?.Props?.ApplyBlastToProps(new BlastEvent(
            ToNum(blastCenter),
            coreRadiusMeters + 2.4f,
            Impulse: 34f,
            StructuralDamage: 1200f,
            FireSplashRadius: coreRadiusMeters + 1.8f));
        DestructionSandbox.Tools.ToolController.Instance?.C4?.ApplyExternalForce(
            blastCenter, coreRadiusMeters + 2.6f, forceStrength: 450f);

        SandboxServices.Instance?.ElementalFire?.SpawnGroundScorch(targetGroundPos, coreRadiusMeters + 1.25f);

        if (vaporized > 0 || World.DirtyChunks.Count > 0)
        {
            if (solveConnectivityNow && vaporized > 0)
            {
                _detachScratch.Clear();
                VoxelStructuralSolver.SolveConnectivity(
                    World,
                    World.DirtyChunks,
                    _simTime,
                    _detachScratch,
                    recentVoidCenter: ToNum(targetGroundPos + Vector3.Up * 1.5f));
                if (_detachScratch.Count > 0)
                    SpawnIslandsFromClusters(_detachScratch);
                RunWeightAndPressureSolve();
            }

            RebuildDirtyChunks(36);
            OccupancyDirty = true;
        }

        return vaporized;
    }

    private byte AllocateVehicleBuildingId()
    {
        for (int tries = 0; tries < 70; tries++)
        {
            byte candidate = _nextVehicleBuildingId;
            _nextVehicleBuildingId = _nextVehicleBuildingId >= 249 ? (byte)180 : (byte)(_nextVehicleBuildingId + 1);
            if (!_stampedVehicles.ContainsKey(candidate))
                return candidate;
        }
        return 180;
    }

    public int StampVoxelVehicle(string vehicleKind, Vector3 worldPos, float yawDeg, bool spawnEmbeddedFuelCores = true)
    {
        if (IsRewindingNow())
            return 0;

        bool record = _simTime > 0.05f;
        byte vehicleBuildingId = AllocateVehicleBuildingId();
        VoxelVehicleKind parsedKind = DestructionSandbox.Tools.VehicleDriveMath.ParseVehicleKind(vehicleKind);
        NumVec3 fwdDir = DestructionSandbox.Tools.VehicleDriveMath.ComputeStampedForwardDir(yawDeg);

        VoxelVehicleBuilder.VehicleStampResult res = VoxelVehicleBuilder.StampVehicle(
            World,
            vehicleKind,
            ToNum(worldPos),
            yawDeg,
            buildingId: vehicleBuildingId,
            recordMutation: record,
            simTime: _simTime);

        var meta = new StampedVehicleMeta
        {
            BuildingId = vehicleBuildingId,
            Kind = parsedKind,
            ForwardDir = fwdDir,
            ApproxCenter = worldPos
        };

        if (res.VoxelsPlaced > 0)
        {
            _stampedVehicles[vehicleBuildingId] = meta;
            RebuildDirtyChunks(48);
            OccupancyDirty = true;
            _pressureSolveRequested = true;
        }

        // For the Fuel Tanker Semi-Truck, embed live pressurized FuelTank explosive cores inside the stainless cylinder
        // so slicing/shooting/blasting the tank triggers a colossal chain-reaction fireball!
        if (spawnEmbeddedFuelCores && res.EmbeddedFuelCoreWorldPositions.Length > 0 && SandboxServices.Instance?.Props != null)
        {
            for (int i = 0; i < res.EmbeddedFuelCoreWorldPositions.Length; i++)
            {
                Vector3 corePos = ToGd(res.EmbeddedFuelCoreWorldPositions[i]);
                Node3D prop = SandboxServices.Instance.Props.SpawnProp("fuel_tank", corePos, yawDeg);
                if (prop is RigidBody3D rb)
                {
                    rb.Freeze = true; // Nested snugly inside the hollow steel tank until breached or blasted!
                    rb.Visible = false;
                }
                meta.AttachedFuelCores.Add(prop);
            }
        }

        return res.VoxelsPlaced;
    }

    public int StampPlaceableVoxelItem(
        PlaceableItemKind kind,
        VoxelMaterial material,
        Vector3 worldBasePos,
        int rotY,
        bool asDynamic,
        out RigidBody3D? spawnedBody)
    {
        spawnedBody = null;
        if (IsRewindingNow())
            return 0;

        float yawDeg = (((rotY % 4) + 4) % 4) * 90f;

        // 1. Voxel Interactive Props (Barrel, Steel Anvil, Fuel Tank)
        if (DestructionSandbox.Tools.PlaceWeldMath.IsPropItem(kind))
        {
            string propId = DestructionSandbox.Tools.PlaceWeldMath.GetPropId(kind);
            Node3D? prop = SandboxServices.Instance?.Props?.SpawnProp(propId, worldBasePos + new Vector3(0f, 0.06f, 0f), yawDeg);
            spawnedBody = prop as RigidBody3D;
            return prop != null ? 1 : 0;
        }

        // 2. 100% Breakable & Drivable Voxel Vehicles (Sedan, Pickup, Fuel Tanker)
        if (DestructionSandbox.Tools.PlaceWeldMath.IsVehicleItem(kind))
        {
            string vehKind = DestructionSandbox.Tools.PlaceWeldMath.GetVehicleKindId(kind);
            bool withCores = kind == PlaceableItemKind.FuelTanker;
            int vox = StampVoxelVehicle(vehKind, worldBasePos, yawDeg, spawnEmbeddedFuelCores: withCores);
            if (vox > 0 && asDynamic)
            {
                spawnedBody = TryAcquireDrivableVehicle(worldBasePos + new Vector3(0f, 0.7f, 0f), Vector3.Up, null, out _);
            }
            return vox;
        }

        // 3. Dynamic Physics Voxel Items (Cube, Wall, Pillar, Beam, Slab, Ramp, MiniHouse)
        if (asDynamic)
        {
            DetachedVoxelCluster cluster = DestructionSandbox.Tools.PlaceWeldMath.CreateDynamicPlaceableCluster(
                kind, material, ToNum(worldBasePos), rotY);
            if (cluster.Voxels.Length == 0)
                return 0;

            _clusterScratch.Clear();
            _clusterScratch.Add(cluster);
            VoxelIslandBody? island = SpawnIslandsFromClusters(_clusterScratch);
            _clusterScratch.Clear();
            spawnedBody = island;
            return island != null ? cluster.Voxels.Length : 0;
        }

        // 4. Static Breakable Micro-Voxel Structures (Full Lossless Rewind + Connectivity)
        bool record = _simTime > 0.05f;
        int placed = DestructionSandbox.Tools.PlaceWeldMath.StampPlaceableIntoWorld(
            World, kind, material, ToNum(worldBasePos), rotY, record, _simTime);

        if (placed > 0)
        {
            RebuildDirtyChunks(48);
            OccupancyDirty = true;
            _pressureSolveRequested = true;
        }

        return placed;
    }

    public int StampVoxelWeldBridge(Vector3 pointA, Vector3 pointB)
    {
        if (IsRewindingNow())
            return 0;

        bool record = _simTime > 0.05f;
        int stamped = DestructionSandbox.Tools.PlaceWeldMath.StampStaticVoxelWeldBridge(
            World, ToNum(pointA), ToNum(pointB), _simTime, record);

        if (stamped > 0)
        {
            RebuildDirtyChunks(32);
            OccupancyDirty = true;
            _pressureSolveRequested = true;
        }

        return stamped;
    }

    public int EraseStaticVoxelBox(Vector3 worldCenter, float halfExtentMeters = 0.55f)
    {
        if (IsRewindingNow())
            return 0;

        int r = Math.Clamp((int)MathF.Ceiling(halfExtentMeters / VoxelConstants.VoxelSize), 1, 10);
        int cx = (int)MathF.Floor(worldCenter.X / VoxelConstants.VoxelSize);
        int cy = (int)MathF.Floor(worldCenter.Y / VoxelConstants.VoxelSize);
        int cz = (int)MathF.Floor(worldCenter.Z / VoxelConstants.VoxelSize);

        bool record = _simTime > 0.05f;
        int removed = 0;
        for (int dy = -r; dy <= r; dy++)
        {
            int wy = cy + dy;
            if (wy < 0) continue;
            for (int dz = -r; dz <= r; dz++)
            {
                for (int dx = -r; dx <= r; dx++)
                {
                    var wc = new VoxelCoord(cx + dx, wy, cz + dz);
                    VoxelCell c = World.GetVoxel(wc);
                    if (c.IsAir) continue;
                    // Never erase preset terrain floor layer below Y=0
                    World.SetVoxel(wc, VoxelCell.Air, record, _simTime);
                    removed++;
                }
            }
        }

        if (removed > 0)
        {
            RebuildDirtyChunks(32);
            OccupancyDirty = true;
            _pressureSolveRequested = true;
        }

        return removed;
    }

    public int ApplySculptBrush(Vector3 worldCenter, float radiusMeters, SculptBrushMode mode, VoxelMaterial material)
    {
        if (IsRewindingNow())
            return 0;

        bool record = _simTime > 0.05f;
        NumVec3 c = ToNum(worldCenter);
        int modified = mode switch
        {
            SculptBrushMode.Add => DestructionSandbox.Tools.ContraptionMath.ApplySculptAdd(World, c, radiusMeters, material, _simTime, record),
            SculptBrushMode.Carve => DestructionSandbox.Tools.ContraptionMath.ApplySculptCarve(World, c, radiusMeters, _simTime, record),
            SculptBrushMode.Paint => DestructionSandbox.Tools.ContraptionMath.ApplySculptPaint(World, c, radiusMeters, material, _simTime, record),
            _ => 0
        };

        if (modified > 0)
        {
            // When carving, detach newly unsupported islands if a wall/pillar is severed cleanly!
            if (mode == SculptBrushMode.Carve && !(SandboxServices.Instance?.IsPaused ?? false))
            {
                _detachScratch.Clear();
                VoxelStructuralSolver.SolveConnectivity(World, World.DirtyChunks, _simTime, _detachScratch, recentVoidCenter: c);
                RebuildDirtyChunks(32);
                if (_detachScratch.Count > 0)
                    SpawnIslandsFromClusters(_detachScratch);
            }
            else
            {
                RebuildDirtyChunks(32);
            }

            OccupancyDirty = true;
            _pressureSolveRequested = true;

            NumVec3 tint = VoxelMaterialTable.GetDustTint(material);
            SandboxServices.Instance?.ElementalFire?.SpawnFractureDustParticles(
                worldCenter, Vector3.Up, new Color(tint.X, tint.Y, tint.Z, 1.0f),
                count: Math.Clamp(modified / 4, 4, 16), spreadRadius: radiusMeters * 0.65f, speedScale: 0.75f);
        }

        return modified;
    }

    public bool TryDetectVehicleAt(
        Vector3 worldPos,
        Vector3 surfaceNormal,
        Node? collider,
        out VoxelVehicleKind kind,
        out Vector3 vehicleCenter,
        out float highlightRadius)
    {
        kind = VoxelVehicleKind.None;
        vehicleCenter = worldPos;
        highlightRadius = 2.6f;

        if (collider is VoxelIslandBody dynVehicle &&
            GodotObject.IsInstanceValid(dynVehicle) &&
            dynVehicle.IsActiveInWorld &&
            dynVehicle.IsDrivableVehicle)
        {
            kind = dynVehicle.VehicleKind;
            vehicleCenter = dynVehicle.GlobalPosition;
            highlightRadius = DestructionSandbox.Tools.VehicleDriveMath.GetSpec(kind).HighlightRadiusMeters;
            return true;
        }

        if (TryFindStampedVehicleMetaAt(worldPos, surfaceNormal, out StampedVehicleMeta? meta, out _) && meta != null)
        {
            kind = meta.Kind;
            vehicleCenter = meta.ApproxCenter;
            highlightRadius = DestructionSandbox.Tools.VehicleDriveMath.GetSpec(kind).HighlightRadiusMeters;
            return true;
        }

        // Fallback: check nearest active drivable VoxelIslandBody within 2.4m of cursor click
        VoxelIslandBody? nearDyn = FindNearestDrivableIsland(worldPos, 2.4f);
        if (nearDyn != null)
        {
            kind = nearDyn.VehicleKind;
            vehicleCenter = nearDyn.GlobalPosition;
            highlightRadius = DestructionSandbox.Tools.VehicleDriveMath.GetSpec(kind).HighlightRadiusMeters;
            return true;
        }

        return false;
    }

    public RigidBody3D? TryAcquireDrivableVehicle(
        Vector3 worldPos,
        Vector3 surfaceNormal,
        Node? collider,
        out VoxelVehicleKind kind)
    {
        kind = VoxelVehicleKind.None;
        if (IsRewindingNow())
            return null;

        // 1. Already a dynamic drivable VoxelIslandBody? Hop right back in!
        if (collider is VoxelIslandBody dynVehicle &&
            GodotObject.IsInstanceValid(dynVehicle) &&
            dynVehicle.IsActiveInWorld &&
            dynVehicle.IsDrivableVehicle)
        {
            kind = dynVehicle.VehicleKind;
            return dynVehicle;
        }

        // 2. Clicked a static stamped voxel vehicle? Promote its entire voxel chassis into a live drivable VoxelIslandBody!
        if (TryFindStampedVehicleMetaAt(worldPos, surfaceNormal, out StampedVehicleMeta? meta, out VoxelCoord seedCoord) && meta != null)
        {
            VoxelIslandBody? promoted = PromoteStaticVehicleToDrivableBody(meta, seedCoord);
            if (promoted != null)
            {
                kind = meta.Kind;
                return promoted;
            }
        }

        // 3. Fallback: nearest already-dynamic vehicle within generous click radius
        VoxelIslandBody? nearDyn = FindNearestDrivableIsland(worldPos, 2.6f);
        if (nearDyn != null)
        {
            kind = nearDyn.VehicleKind;
            return nearDyn;
        }

        return null;
    }

    private VoxelIslandBody? FindNearestDrivableIsland(Vector3 worldPos, float maxDist)
    {
        float bestSq = maxDist * maxDist;
        VoxelIslandBody? best = null;
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody isl = _islands[i];
            if (!GodotObject.IsInstanceValid(isl) || !isl.IsActiveInWorld || !isl.IsDrivableVehicle)
                continue;
            float dSq = isl.GlobalPosition.DistanceSquaredTo(worldPos);
            if (dSq < bestSq)
            {
                bestSq = dSq;
                best = isl;
            }
        }
        return best;
    }

    private bool TryFindStampedVehicleMetaAt(
        Vector3 worldPos,
        Vector3 surfaceNormal,
        out StampedVehicleMeta? meta,
        out VoxelCoord seedCoord)
    {
        meta = null;
        seedCoord = default;
        if (_stampedVehicles.Count == 0)
            return false;

        if (TryFindStaticVoxelCoord(worldPos, surfaceNormal, out VoxelCoord hitVc, out VoxelCell hitCell) &&
            hitCell.IsSolid &&
            _stampedVehicles.TryGetValue(hitCell.BuildingId, out StampedVehicleMeta? directMeta))
        {
            meta = directMeta;
            seedCoord = hitVc;
            return true;
        }

        // Small neighborhood scan around worldPos in case the ray hit a wheel bevel edge
        VoxelCoord c0 = VoxelConstants.WorldToVoxel(ToNum(worldPos));
        for (int dy = -2; dy <= 2; dy++)
        for (int dz = -2; dz <= 2; dz++)
        for (int dx = -2; dx <= 2; dx++)
        {
            var vc = new VoxelCoord(c0.X + dx, c0.Y + dy, c0.Z + dz);
            VoxelCell cell = World.GetVoxel(vc);
            if (cell.IsSolid && _stampedVehicles.TryGetValue(cell.BuildingId, out StampedVehicleMeta? nearMeta))
            {
                meta = nearMeta;
                seedCoord = vc;
                return true;
            }
        }

        return false;
    }

    private void ActivateLiveMapVehicles()
    {
        if (_stampedVehicles.Count == 0)
            return;

        var snapshot = new List<StampedVehicleMeta>(_stampedVehicles.Values);
        for (int i = 0; i < snapshot.Count; i++)
        {
            StampedVehicleMeta meta = snapshot[i];
            Vector3 p = meta.ApproxCenter + new Vector3(0f, 0.55f, 0f);
            var seed = new VoxelCoord(
                (int)MathF.Floor(p.X * VoxelConstants.InvVoxelSize),
                Math.Max(0, (int)MathF.Floor(p.Y * VoxelConstants.InvVoxelSize)),
                (int)MathF.Floor(p.Z * VoxelConstants.InvVoxelSize));
            PromoteStaticVehicleToDrivableBody(meta, seed, recordRewindMutation: false);
        }
    }

    private void TickLivingVehicles(float dt, float plateHalfExtent)
    {
        if (_islands.Count == 0 || (SandboxServices.Instance?.IsPaused ?? false))
            return;

        float simDt = MathF.Min(dt, 1.0f / 24.0f);
        var fireEngine = SandboxServices.Instance?.ElementalFire;
        float boundaryLimit = MathF.Max(10.0f, plateHalfExtent - 4.5f);

        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody veh = _islands[i];
            if (!veh.IsDrivableVehicle || !veh.IsActiveInWorld || veh.IsPlayerDriving || !veh.VehicleAiEnabled)
                continue;

            // Keep any Fuel Tanker explosive cores riding smoothly inside the moving stainless tank
            if (veh.AttachedFuelCoreProps != null && veh.AttachedFuelCoreProps.Count > 0)
            {
                Vector3 fwdCore = veh.GetWorldForwardFlat();
                for (int c = 0; c < veh.AttachedFuelCoreProps.Count; c++)
                {
                    Node3D core = veh.AttachedFuelCoreProps[c];
                    if (!GodotObject.IsInstanceValid(core)) continue;
                    float along = -0.35f - c * 1.45f;
                    core.GlobalPosition = veh.GlobalPosition + fwdCore * along + Vector3.Up * 0.25f;
                }
            }

            // Yield to Jolt physics if blasted, airborne, or flipped over!
            bool upright = veh.GlobalTransform.Basis.Y.Y > 0.72f;
            float restingY = veh.VehicleKind == VoxelVehicleKind.FuelTanker ? 1.15f : 0.72f;
            bool grounded = (veh.GlobalPosition.Y - restingY) <= 0.75f;
            float speedSq = veh.LinearVelocity.LengthSquared();

            if (!upright || !grounded || speedSq > 196.0f)
            {
                veh.VehicleAiStunSec = 3.0f;
                veh.UpdateLivingVehicleVisuals(simDt, 0f, isBraking: false, isBoosting: false, fireEngine);
                continue;
            }

            if (veh.VehicleAiStunSec > 0f)
            {
                veh.VehicleAiStunSec = MathF.Max(0f, veh.VehicleAiStunSec - simDt);
                veh.UpdateLivingVehicleVisuals(simDt, 0f, isBraking: true, isBoosting: false, fireEngine);
                continue;
            }

            Vector3 pos = veh.GlobalPosition;
            Vector3 fwd = veh.GetWorldForwardFlat();
            Vector3 right = fwd.Cross(Vector3.Up).Normalized();
            float lookAhead = veh.VehicleHalfLengthMeters + (veh.VehicleKind == VoxelVehicleKind.FuelTanker ? 3.8f : 2.9f);
            float sideOffset = veh.VehicleHalfWidthMeters + 0.55f;

            // Throttle 3-ray feeler probes to 15 Hz (0.066s) so cruising vehicles don't scan rubble every 60Hz tick
            veh.VehicleAiSenseAccum += simDt;
            if (veh.VehicleAiSenseAccum >= 0.066f)
            {
                veh.VehicleAiSenseAccum = 0f;
                veh.VehicleAiBlockedCenter = IsVehicleLaneBlocked(pos, fwd, lookAhead, boundaryLimit, veh);
                veh.VehicleAiBlockedLeft = IsVehicleLaneBlocked(pos - right * sideOffset, (fwd - right * 0.32f).Normalized(), lookAhead * 0.92f, boundaryLimit, veh);
                veh.VehicleAiBlockedRight = IsVehicleLaneBlocked(pos + right * sideOffset, (fwd + right * 0.32f).Normalized(), lookAhead * 0.92f, boundaryLimit, veh);
            }

            bool blockedCenter = veh.VehicleAiBlockedCenter;
            bool blockedLeft = veh.VehicleAiBlockedLeft;
            bool blockedRight = veh.VehicleAiBlockedRight;

            float throttle = 0.58f;
            float steer = 0f;
            bool braking = false;

            if (veh.VehicleAiPauseSec > 0f)
            {
                veh.VehicleAiPauseSec = MathF.Max(0f, veh.VehicleAiPauseSec - simDt);
                throttle = 0f;
                braking = true;
            }
            else if (veh.VehicleAiTurnSec > 0f)
            {
                veh.VehicleAiTurnSec = MathF.Max(0f, veh.VehicleAiTurnSec - simDt);
                throttle = blockedCenter ? -0.34f : 0.42f;
                steer = veh.VehicleAiTurnDir * (blockedCenter ? -1.0f : 1.0f);
                braking = blockedCenter;
            }
            else if (blockedCenter)
            {
                // Smoothly brake before an obstacle/building/car, then pick whichever side is open to turn around!
                braking = true;
                throttle = 0f;
                if (blockedLeft && !blockedRight)
                    veh.VehicleAiTurnDir = -1.0f;
                else if (blockedRight && !blockedLeft)
                    veh.VehicleAiTurnDir = 1.0f;
                else
                    veh.VehicleAiTurnDir = -veh.VehicleAiTurnDir;
                veh.VehicleAiPauseSec = 0.55f;
                veh.VehicleAiTurnSec = 1.75f;
            }
            else if (blockedLeft && !blockedRight)
            {
                steer = -0.65f;
                throttle = 0.45f;
            }
            else if (blockedRight && !blockedLeft)
            {
                steer = 0.65f;
                throttle = 0.45f;
            }

            veh.Sleeping = false;
            var spec = DestructionSandbox.Tools.VehicleDriveMath.GetSpec(veh.VehicleKind);
            // Gentle authentic city-cruising speeds (well below player full-throttle speed)
            float cruiseCap = veh.VehicleKind switch
            {
                VoxelVehicleKind.FuelTanker => 3.8f,
                VoxelVehicleKind.Pickup => 4.9f,
                _ => 5.6f
            };
            var aiSpec = spec with
            {
                MaxForwardSpeedMps = cruiseCap,
                MaxReverseSpeedMps = spec.MaxReverseSpeedMps * 0.55f,
                AccelMps2 = spec.AccelMps2 * 0.65f,
                TurnRateRadPerSec = spec.TurnRateRadPerSec * 0.88f
            };

            DestructionSandbox.Tools.VehicleDriveMath.StepPlanarDriveKinematics(
                new NumVec3(veh.LinearVelocity.X, veh.LinearVelocity.Y, veh.LinearVelocity.Z),
                new NumVec3(fwd.X, 0f, fwd.Z),
                throttle,
                steer,
                handbrake: braking,
                boost: false,
                simDt,
                aiSpec,
                out NumVec3 nextVel,
                out float yawRate);

            veh.LinearVelocity = new Vector3(nextVel.X, veh.LinearVelocity.Y, nextVel.Z);

            // Keep upright chassis stability + crisp steering yaw
            Vector3 upAxis = veh.GlobalTransform.Basis.Y;
            Vector3 tiltCorrection = upAxis.Cross(Vector3.Up) * 9.2f;
            veh.AngularVelocity = new Vector3(
                Mathf.Lerp(veh.AngularVelocity.X, tiltCorrection.X, 0.35f),
                yawRate,
                Mathf.Lerp(veh.AngularVelocity.Z, tiltCorrection.Z, 0.35f));

            veh.UpdateLivingVehicleVisuals(simDt, steer, braking, isBoosting: false, fireEngine);
        }
    }

    private bool IsVehicleLaneBlocked(Vector3 origin, Vector3 dir, float lookAhead, float boundaryLimit, VoxelIslandBody self)
    {
        // 1. Check baseplate edge bounds
        Vector3 farPt = origin + dir * lookAhead;
        if (MathF.Abs(farPt.X) > boundaryLimit || MathF.Abs(farPt.Z) > boundaryLimit)
            return true;

        // 2. Probe static voxels at bumper height (0.45m and 1.05m) along the path
        int steps = 4;
        for (int s = 1; s <= steps; s++)
        {
            float dist = self.VehicleHalfLengthMeters * 0.85f + (lookAhead - self.VehicleHalfLengthMeters * 0.85f) * (s / (float)steps);
            Vector3 pLow = origin + dir * dist;
            pLow.Y = 0.45f;
            if (IsStaticVoxelSolidAt(pLow))
                return true;
            pLow.Y = 1.05f;
            if (IsStaticVoxelSolidAt(pLow))
                return true;
        }

        // 3. Avoid colliding into other live vehicles or big fallen building chunks ahead
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody other = _islands[i];
            if (other == self || !other.IsActiveInWorld)
                continue;
            if (!other.IsDrivableVehicle && other.Voxels.Length < 48)
                continue;

            Vector3 otherPos = other.IsDrivableVehicle ? other.GlobalPosition : other.LastKnownWorldPos;
            Vector3 delta = otherPos - origin;
            delta.Y = 0f;
            float fwdProj = delta.Dot(dir);
            if (fwdProj <= 0.3f || fwdProj > lookAhead + other.BoundingRadiusMeters * 0.7f)
                continue;

            Vector3 latVec = delta - dir * fwdProj;
            float clearance = self.VehicleHalfWidthMeters + (other.IsDrivableVehicle ? other.VehicleHalfWidthMeters : other.BoundingRadiusMeters * 0.65f) + 0.55f;
            if (latVec.LengthSquared() < clearance * clearance)
                return true;
        }

        return false;
    }

    private VoxelIslandBody? PromoteStaticVehicleToDrivableBody(StampedVehicleMeta meta, VoxelCoord seedCoord, bool recordRewindMutation = true)
    {
        byte targetBid = meta.BuildingId;
        int scanR = meta.Kind == VoxelVehicleKind.FuelTanker ? 58 : 34; // voxels (~7.25m semi / ~4.25m car)

        int minVx = Math.Max(VoxelConstants.MinVoxelX, seedCoord.X - scanR);
        int maxVx = Math.Min(VoxelConstants.MaxVoxelX, seedCoord.X + scanR);
        int minVy = Math.Max(0, seedCoord.Y - 20);
        int maxVy = Math.Min(VoxelConstants.MaxVoxelY - 1, seedCoord.Y + 34);
        int minVz = Math.Max(VoxelConstants.MinVoxelZ, seedCoord.Z - scanR);
        int maxVz = Math.Min(VoxelConstants.MaxVoxelZ, seedCoord.Z + scanR);

        var collected = new List<(VoxelCoord Coord, VoxelCell Cell)>(4096);
        int bx0 = int.MaxValue, by0 = int.MaxValue, bz0 = int.MaxValue;
        int bx1 = int.MinValue, by1 = int.MinValue, bz1 = int.MinValue;

        for (int vx = minVx; vx <= maxVx; vx++)
        for (int vz = minVz; vz <= maxVz; vz++)
        for (int vy = minVy; vy <= maxVy; vy++)
        {
            var vc = new VoxelCoord(vx, vy, vz);
            VoxelCell cell = World.GetVoxel(vc);
            if (!cell.IsSolid || cell.BuildingId != targetBid)
                continue;

            collected.Add((vc, cell));
            if (vx < bx0) bx0 = vx; if (vx > bx1) bx1 = vx;
            if (vy < by0) by0 = vy; if (vy > by1) by1 = vy;
            if (vz < bz0) bz0 = vz; if (vz > bz1) bz1 = vz;
        }

        if (collected.Count < 24)
            return null;

        // Remove all vehicle voxels from the static world (with rewind logging when mid-session)
        NumVec3 comAccum = NumVec3.Zero;
        float rawMassKg = 0f;
        var localVoxels = new (VoxelCoord LocalCoord, VoxelCell Cell)[collected.Count];
        VoxelMaterial dominantMat = VoxelMaterial.StructuralSteel;

        for (int i = 0; i < collected.Count; i++)
        {
            VoxelCoord wc = collected[i].Coord;
            VoxelCell cell = collected[i].Cell;
            World.SetVoxel(wc, VoxelCell.Air, recordMutation: recordRewindMutation, simTime: _simTime);

            var lc = new VoxelCoord(wc.X - bx0, wc.Y - by0, wc.Z - bz0);
            localVoxels[i] = (lc, cell);

            float vm = MathF.Max(0.25f, VoxelMaterialTable.Get(cell.Material).VoxelMassKg);
            rawMassKg += vm;
            comAccum += new NumVec3(
                (lc.X + 0.5f) * VoxelConstants.VoxelSize,
                (lc.Y + 0.5f) * VoxelConstants.VoxelSize,
                (lc.Z + 0.5f) * VoxelConstants.VoxelSize) * vm;

            if (cell.Material is VoxelMaterial.CarPaintRed or VoxelMaterial.CarPaintBlue or VoxelMaterial.CarPaintWhite)
                dominantMat = cell.Material;
        }

        // Keep COM slightly low (38% of height) so the vehicle handles crisply without tipping over on turns!
        NumVec3 localCom = comAccum / MathF.Max(1f, rawMassKg);
        float heightM = (by1 - by0 + 1) * VoxelConstants.VoxelSize;
        localCom.Y = MathF.Min(localCom.Y, heightM * 0.40f);

        NumVec3 worldOrigin = new(
            bx0 * VoxelConstants.VoxelSize + localCom.X,
            by0 * VoxelConstants.VoxelSize + localCom.Y + 0.04f, // tiny clearance off floor seam
            bz0 * VoxelConstants.VoxelSize + localCom.Z);

        float tunedMassKg = meta.Kind switch
        {
            VoxelVehicleKind.FuelTanker => 5800f,
            VoxelVehicleKind.Pickup => 2350f,
            _ => 1550f
        };

        var vehicleCluster = new DetachedVoxelCluster
        {
            MinCoord = new VoxelCoord(bx0, by0, bz0),
            MaxCoord = new VoxelCoord(bx1, by1, bz1),
            WorldOrigin = worldOrigin,
            LocalComOffset = localCom,
            TotalMassKg = tunedMassKg,
            InitialLinearVelocity = NumVec3.Zero,
            InitialAngularVelocity = NumVec3.Zero,
            DominantMaterial = dominantMat,
            IsWholeBrickUnit = false,
            FromInternalFracture = false,
            Voxels = localVoxels
        };

        _clusterScratch.Clear();
        _clusterScratch.Add(vehicleCluster);
        VoxelIslandBody? body = SpawnIslandsFromClusters(_clusterScratch);

        RebuildDirtyChunks(ImmediateImpactChunkBudget);
        OccupancyDirty = true;

        if (body != null)
        {
            body.ConfigureAsDrivableVehicle(meta.Kind, ToGd(meta.ForwardDir));
            if (meta.AttachedFuelCores.Count > 0)
            {
                body.AttachedFuelCoreProps = new List<Node3D>(meta.AttachedFuelCores);
                for (int i = 0; i < body.AttachedFuelCoreProps.Count; i++)
                {
                    if (body.AttachedFuelCoreProps[i] is PhysicsBody3D fuelBody)
                    {
                        body.AddCollisionExceptionWith(fuelBody);
                        fuelBody.AddCollisionExceptionWith(body);
                    }
                }
                meta.AttachedFuelCores.Clear();
            }
        }

        _stampedVehicles.Remove(targetBid);
        return body;
    }

    public int ApplyVehicleRamImpact(
        Vector3 bumperWorldPos,
        Vector3 driveForward,
        float vehicleMassKg,
        float speedMps,
        VoxelVehicleKind kind,
        out float speedLossFraction)
    {
        speedLossFraction = 0f;
        if (IsRewindingNow() || speedMps < 3.5f)
            return 0;

        var spec = DestructionSandbox.Tools.VehicleDriveMath.GetSpec(kind);
        float pressureKpa = DestructionSandbox.Tools.VehicleDriveMath.ComputeRamImpactPressureKpa(
            vehicleMassKg, speedMps, spec.RamPowerMultiplier);
        if (pressureKpa <= 1f)
            return 0;

        float breakRadius = spec.FrontBumperHalfWidthMeters + 0.32f;
        Vector3 fwd = driveForward.LengthSquared() > 1e-4f ? driveForward.Normalized() : Vector3.Right;
        NumVec3 origin = ToNum(bumperWorldPos);

        _clusterScratch.Clear();
        _brokenGlassScratch.Clear();

        int broken = VoxelDestructionSolver.ApplyBlast(
            World,
            origin,
            breakRadius,
            pressureKpa,
            impulseStrength: Math.Clamp(speedMps * 0.92f, 5.5f, 20.0f),
            _simTime,
            _clusterScratch,
            outBrokenGlassCoords: _brokenGlassScratch);

        if (_brokenGlassScratch.Count > 0)
        {
            QueueConnectedGlassCascade(_brokenGlassScratch, bumperWorldPos, fwd, impulseSpeed: MathF.Max(7.0f, speedMps * 0.75f));
            _brokenGlassScratch.Clear();
        }

        if (broken > 0)
        {
            // Push fractured debris cleanly forward & outward in the vehicle's driving direction!
            for (int i = 0; i < _clusterScratch.Count; i++)
            {
                DetachedVoxelCluster c = _clusterScratch[i];
                NumVec3 push = ToNum(fwd * (speedMps * 0.85f) + Vector3.Up * 2.2f);
                c.InitialLinearVelocity = c.InitialLinearVelocity * 0.45f + push;
            }

            _detachScratch.Clear();
            VoxelStructuralSolver.SolveConnectivity(World, World.DirtyChunks, _simTime, _detachScratch, recentVoidCenter: origin);

            RebuildDirtyChunks(ImmediateImpactChunkBudget);
            OccupancyDirty = true;

            if (_clusterScratch.Count > 0)
                SpawnIslandsFromClusters(_clusterScratch);
            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            RunWeightAndPressureSolve();

            // Spray colored fracture dust on bumper smash!
            var fx = SandboxServices.Instance?.ElementalFire;
            if (fx != null && _clusterScratch.Count > 0)
            {
                NumVec3 tint = VoxelMaterialTable.GetDustTint(_clusterScratch[0].DominantMaterial);
                fx.SpawnFractureDustParticles(
                    bumperWorldPos,
                    fwd,
                    new Color(tint.X, tint.Y, tint.Z, 1.0f),
                    count: Math.Clamp(broken / 6, 8, 28),
                    spreadRadius: 0.65f,
                    speedScale: 1.35f);
            }

            // Realistic material slowdown: glass barely slows a car, wood slows slightly, brick/concrete slows firmly
            VoxelMaterial domMat = _clusterScratch.Count > 0 ? _clusterScratch[0].DominantMaterial : VoxelMaterial.Brick;
            float matResist = domMat switch
            {
                VoxelMaterial.Glass or VoxelMaterial.CryoIce => 0.05f,
                VoxelMaterial.WoodPlank or VoxelMaterial.WoodBeam or VoxelMaterial.LeafFoliage => 0.14f,
                VoxelMaterial.Brick => 0.26f,
                VoxelMaterial.Concrete or VoxelMaterial.Stone => 0.42f,
                _ => 0.55f
            };
            speedLossFraction = Math.Clamp(matResist / MathF.Sqrt(spec.RamPowerMultiplier), 0.03f, 0.55f);
        }

        return broken;
    }

    public bool IsStaticVoxelSolidAt(Vector3 worldPos)
    {
        VoxelCoord c = VoxelConstants.WorldToVoxel(ToNum(worldPos));
        return World.GetVoxel(c).IsSolid;
    }

    public bool TryRaycastStaticVoxel(
        Vector3 origin,
        Vector3 direction,
        float maxDistanceMeters,
        out Vector3 hitPos,
        out Vector3 hitNormal,
        out VoxelMaterial hitMaterial)
    {
        hitPos = Vector3.Zero;
        hitNormal = Vector3.Up;
        hitMaterial = VoxelMaterial.Air;

        if (maxDistanceMeters <= 0.01f || direction.LengthSquared() < 1e-8f)
            return false;

        VoxelRaycastHit hit = World.Raycast(ToNum(origin), ToNum(direction), maxDistanceMeters);
        if (!hit.Hit || !hit.Cell.IsSolid)
            return false;

        hitPos = ToGd(hit.WorldPoint);
        hitNormal = new Vector3(hit.Normal.X, hit.Normal.Y, hit.Normal.Z);
        if (hitNormal.LengthSquared() < 1e-4f)
            hitNormal = -direction.Normalized();
        else
            hitNormal = hitNormal.Normalized();
        hitMaterial = hit.Cell.Material;
        return true;
    }

    public int ApplyShockwaveImpulse(
        Vector3 worldOrigin,
        float breakRadiusMeters,
        float pressureKpa,
        float forceRadiusMeters,
        float peakLaunchSpeedMps,
        out int pushedDynamicBodies)
    {
        pushedDynamicBodies = 0;
        if (IsRewindingNow())
            return 0;

        NumVec3 origin = ToNum(worldOrigin);
        _clusterScratch.Clear();
        _brokenGlassScratch.Clear();

        // Record pre-existing dynamic island count BEFORE spawning new fracture chunks so new chunks are never double-pushed!
        int existingIslandCount = _islands.Count;

        // 1. Pure kinetic concussion fracture (NO smoke plume, NO fire, NO soot!)
        int brokenVoxels = VoxelDestructionSolver.ApplyBlast(
            World,
            origin,
            MathF.Max(0.5f, breakRadiusMeters),
            MathF.Max(50f, pressureKpa),
            MathF.Max(5f, peakLaunchSpeedMps * 0.78f),
            _simTime,
            _clusterScratch,
            outBrokenGlassCoords: _brokenGlassScratch);

        // Connected glass ripple cascade pushing shattered panes cleanly outward
        if (_brokenGlassScratch.Count > 0)
            QueueConnectedGlassCascade(_brokenGlassScratch, worldOrigin, Vector3.Up, impulseSpeed: MathF.Min(11.0f, peakLaunchSpeedMps * 0.55f));

        // 2. Assign a single controlled outward shockwave velocity to each newly fractured cluster
        for (int i = 0; i < _clusterScratch.Count; i++)
        {
            DetachedVoxelCluster c = _clusterScratch[i];
            NumVec3 launch = DestructionSandbox.Tools.ShockwaveGrenadeMath.ComputeOutwardLaunchVelocity(
                origin, c.WorldOrigin, forceRadiusMeters, peakLaunchSpeedMps);
            c.InitialLinearVelocity = launch;
            NumVec3 radial = c.WorldOrigin - origin;
            NumVec3 spinAxis = NumVec3.Cross(NumVec3.UnitY, radial.LengthSquared() > 1e-4f ? NumVec3.Normalize(radial) : NumVec3.UnitX);
            c.InitialAngularVelocity = (spinAxis.LengthSquared() > 1e-4f ? NumVec3.Normalize(spinAxis) : NumVec3.UnitX) * 3.8f;
        }

        if (brokenVoxels > 0 || World.DirtyChunks.Count > 0)
        {
            _detachScratch.Clear();
            VoxelStructuralSolver.SolveConnectivity(
                World,
                World.DirtyChunks,
                _simTime,
                _detachScratch,
                recentVoidCenter: origin);

            // Push newly detached unsupported overhangs cleanly outward too
            for (int i = 0; i < _detachScratch.Count; i++)
            {
                DetachedVoxelCluster dc = _detachScratch[i];
                NumVec3 launch = DestructionSandbox.Tools.ShockwaveGrenadeMath.ComputeOutwardLaunchVelocity(
                    origin, dc.WorldOrigin, forceRadiusMeters, peakLaunchSpeedMps * 0.65f);
                dc.InitialLinearVelocity += launch;
                NumVec3 radial = dc.WorldOrigin - origin;
                NumVec3 spinAxis = NumVec3.Cross(NumVec3.UnitY, radial.LengthSquared() > 1e-4f ? NumVec3.Normalize(radial) : NumVec3.UnitX);
                dc.InitialAngularVelocity += (spinAxis.LengthSquared() > 1e-4f ? NumVec3.Normalize(spinAxis) : NumVec3.UnitX) * 2.8f;
            }

            RebuildDirtyChunks(ImmediateImpactChunkBudget);
            OccupancyDirty = true;

            if (_clusterScratch.Count > 0)
                SpawnIslandsFromClusters(_clusterScratch);
            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            RunWeightAndPressureSolve();
        }

        // 3. Push pre-existing loose voxel debris & rubble outward (skip newly spawned chunks so nothing is double-launched!)
        float forceR = MathF.Max(1.0f, forceRadiusMeters);
        int loopCount = Math.Min(existingIslandCount, _islands.Count);
        for (int i = 0; i < loopCount; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion() || !island.IsActiveInWorld)
                continue;

            NumVec3 launch = DestructionSandbox.Tools.ShockwaveGrenadeMath.ComputeOutwardLaunchVelocity(
                origin, ToNum(island.GlobalPosition), forceR, peakLaunchSpeedMps);
            if (launch.LengthSquared() <= 0.04f)
                continue;

            island.Sleeping = false;
            Vector3 launchGd = ToGd(launch);
            island.ApplyCentralImpulse(launchGd * island.Mass * 0.85f);

            Vector3 radial = island.GlobalPosition - worldOrigin;
            Vector3 spinAxis = Vector3.Up.Cross(radial.LengthSquared() > 1e-4f ? radial.Normalized() : Vector3.Right);
            if (spinAxis.LengthSquared() > 1e-4f)
                island.ApplyTorqueImpulse(spinAxis.Normalized() * (island.Mass * 1.15f));
            pushedDynamicBodies++;
        }

        // 4. Supersonic shockwave blows out nearby fire cleanly (ZERO smoke/soot!)
        Fire.ExtinguishArea(World, origin, breakRadiusMeters * 1.35f, coolingStrength: 4.5f, _simTime);

        return brokenVoxels;
    }

    public int ApplyNuclearCoreDetonation(Vector3 worldOrigin, float vaporizeRadiusMeters, out int decayingChunks)
    {
        decayingChunks = 0;
        if (IsRewindingNow())
            return 0;

        float r = MathF.Max(1.0f, vaporizeRadiusMeters);
        NumVec3 origin = ToNum(worldOrigin);
        int existingIslandCount = _islands.Count;
        int vaporized = 0;

        // 1. Instant thermal vaporization core — turns EVERY material (glass, wood, brick, concrete, steel) into incandescent ash!
        VoxelCoord minC = VoxelConstants.WorldToVoxel(origin - new NumVec3(r, r, r));
        VoxelCoord maxC = VoxelConstants.WorldToVoxel(origin + new NumVec3(r, r, r));
        float rSq = r * r;
        float scorchOuterSq = (r * 1.65f) * (r * 1.65f);
        var fx = SandboxServices.Instance?.ElementalFire;

        int dustEmitters = 0;
        for (int vx = minC.X; vx <= maxC.X; vx++)
        {
            for (int vy = Math.Max(0, minC.Y); vy <= maxC.Y; vy++)
            {
                for (int vz = minC.Z; vz <= maxC.Z; vz++)
                {
                    var vc = new VoxelCoord(vx, vy, vz);
                    VoxelCell cell = World.GetVoxel(vc);
                    if (!cell.IsSolid) continue;

                    var vp = new NumVec3((vx + 0.5f) * VoxelConstants.VoxelSize, (vy + 0.5f) * VoxelConstants.VoxelSize, (vz + 0.5f) * VoxelConstants.VoxelSize);
                    float dSq = NumVec3.DistanceSquared(vp, origin);
                    if (dSq <= rSq)
                    {
                        if (cell.Material == VoxelMaterial.Glass)
                            _brokenGlassScratch.Add(vc);

                        World.SetVoxel(vc, VoxelCell.Air, recordMutation: true, simTime: _simTime);
                        vaporized++;

                        if (fx != null && dustEmitters < 36 && ((vx * 73856093 ^ vy * 19349663 ^ vz * 83492791) & 63) == 0)
                        {
                            dustEmitters++;
                            NumVec3 tint = VoxelMaterialTable.GetDustTint(cell.Material);
                            Vector3 upOut = (ToGd(vp) - worldOrigin + Vector3.Up * 2.4f).Normalized();
                            fx.SpawnFractureDustParticles(
                                ToGd(vp),
                                upOut,
                                new Color(Mathf.Lerp(tint.X, 0.24f, 0.45f), Mathf.Lerp(tint.Y, 0.20f, 0.45f), Mathf.Lerp(tint.Z, 0.18f, 0.45f), 1.0f),
                                count: 4,
                                spreadRadius: 0.45f,
                                speedScale: 1.45f);
                        }
                    }
                    else if (dSq <= scorchOuterSq)
                    {
                        // Scorch & heavily char surviving rim around the nuclear crater
                        VoxelCell scorched = cell;
                        if (cell.Material == VoxelMaterial.WoodPlank || cell.Material == VoxelMaterial.TreeBark || cell.Material == VoxelMaterial.LeafFoliage)
                        {
                            scorched.Material = VoxelMaterial.CharredWood;
                            scorched.Hp = Math.Min(scorched.Hp, (byte)80);
                            scorched.CharLevel = 14;
                        }
                        else
                        {
                            scorched.Hp = Math.Min(scorched.Hp, (byte)110);
                            scorched.SootLevel = 3;
                        }
                        World.SetVoxel(vc, scorched, recordMutation: true, simTime: _simTime);
                    }
                }
            }
        }

        // 2. Any pre-existing debris inside the vaporization core rapidly decays straight into ash dust!
        float islandCoreR = r * 1.35f;
        for (int i = 0; i < existingIslandCount; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion() || !island.IsActiveInWorld)
                continue;

            float dist = island.GlobalPosition.DistanceTo(worldOrigin);
            if (dist <= islandCoreR)
            {
                island.BeginNuclearDecayToDust(_simTime, worldOrigin, 0.65f);
                decayingChunks++;
            }
        }

        // 3. Solve connectivity on hollowed structures & immediately decay detached close overhangs into dust!
        if (vaporized > 0 || World.DirtyChunks.Count > 0)
        {
            _detachScratch.Clear();
            VoxelStructuralSolver.SolveConnectivity(World, World.DirtyChunks, _simTime, _detachScratch, recentVoidCenter: origin);

            for (int i = 0; i < _detachScratch.Count; i++)
            {
                DetachedVoxelCluster dc = _detachScratch[i];
                dc.InitialLinearVelocity += DestructionSandbox.Tools.NukeMath.ComputeNuclearPushVelocity(origin, dc.WorldOrigin);
                NumVec3 radial = dc.WorldOrigin - origin;
                NumVec3 spinAxis = NumVec3.Cross(NumVec3.UnitY, radial.LengthSquared() > 1e-4f ? NumVec3.Normalize(radial) : NumVec3.UnitX);
                dc.InitialAngularVelocity += (spinAxis.LengthSquared() > 1e-4f ? NumVec3.Normalize(spinAxis) : NumVec3.UnitX) * 4.5f;
            }

            RebuildDirtyChunks(ImmediateImpactChunkBudget);
            OccupancyDirty = true;

            int beforeSpawn = _islands.Count;
            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            for (int i = beforeSpawn; i < _islands.Count; i++)
            {
                VoxelIslandBody spawned = _islands[i];
                if (!GodotObject.IsInstanceValid(spawned) || !spawned.IsActiveInWorld) continue;
                float dist = spawned.GlobalPosition.DistanceTo(worldOrigin);
                float decayDur = DestructionSandbox.Tools.NukeMath.ComputeNuclearDecayDurationSec(dist);
                if (decayDur > 0f)
                {
                    spawned.BeginNuclearDecayToDust(_simTime, worldOrigin, decayDur);
                    decayingChunks++;
                }
            }

            RunWeightAndPressureSolve();
        }

        // 4. Flash-ignite exposed flammable edges around the crater rim
        Fire.IgniteArea(World, origin, r * 1.95f, heatIntensity: 2.8f, _simTime);

        return vaporized;
    }

    public int ApplyNuclearShockwaveBand(
        Vector3 worldOrigin,
        float innerRadiusMeters,
        float outerRadiusMeters,
        float peakPressureKpa,
        float decayRadiusMeters,
        out int decayingChunks)
    {
        decayingChunks = 0;
        if (IsRewindingNow())
            return 0;

        NumVec3 origin = ToNum(worldOrigin);
        int existingIslandCount = _islands.Count;
        _clusterScratch.Clear();
        _brokenGlassScratch.Clear();

        // 1. Shatter structures inside outerRadiusMeters with nuclear overpressure
        int brokenVoxels = VoxelDestructionSolver.ApplyBlast(
            World,
            origin,
            MathF.Max(1.0f, outerRadiusMeters),
            MathF.Max(80f, peakPressureKpa),
            DestructionSandbox.Tools.NukeMath.PeakShockwavePushSpeedMps * 0.72f,
            _simTime,
            _clusterScratch,
            outBrokenGlassCoords: _brokenGlassScratch);

        if (_brokenGlassScratch.Count > 0)
            QueueConnectedGlassCascade(_brokenGlassScratch, worldOrigin, Vector3.Up, impulseSpeed: 12.0f);

        for (int i = 0; i < _clusterScratch.Count; i++)
        {
            DetachedVoxelCluster c = _clusterScratch[i];
            c.InitialLinearVelocity = DestructionSandbox.Tools.NukeMath.ComputeNuclearPushVelocity(origin, c.WorldOrigin);
            NumVec3 radial = c.WorldOrigin - origin;
            NumVec3 spinAxis = NumVec3.Cross(NumVec3.UnitY, radial.LengthSquared() > 1e-4f ? NumVec3.Normalize(radial) : NumVec3.UnitX);
            c.InitialAngularVelocity = (spinAxis.LengthSquared() > 1e-4f ? NumVec3.Normalize(spinAxis) : NumVec3.UnitX) * 4.2f;
        }

        int newlySpawnedStart = _islands.Count;
        if (brokenVoxels > 0 || World.DirtyChunks.Count > 0)
        {
            _detachScratch.Clear();
            VoxelStructuralSolver.SolveConnectivity(World, World.DirtyChunks, _simTime, _detachScratch, recentVoidCenter: origin);

            for (int i = 0; i < _detachScratch.Count; i++)
            {
                DetachedVoxelCluster dc = _detachScratch[i];
                dc.InitialLinearVelocity += DestructionSandbox.Tools.NukeMath.ComputeNuclearPushVelocity(origin, dc.WorldOrigin) * 0.78f;
            }

            RebuildDirtyChunks(ImmediateImpactChunkBudget);
            OccupancyDirty = true;

            if (_clusterScratch.Count > 0)
                SpawnIslandsFromClusters(_clusterScratch);
            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            RunWeightAndPressureSolve();
        }

        // 2. Flag ALL newly fractured chunks inside decayRadiusMeters to progressively decay-fade into drifting dust!
        for (int i = newlySpawnedStart; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || !island.IsActiveInWorld || island.DissolvingToDust)
                continue;

            float dist = island.GlobalPosition.DistanceTo(worldOrigin);
            if (dist <= decayRadiusMeters)
            {
                float dur = DestructionSandbox.Tools.NukeMath.ComputeNuclearDecayDurationSec(dist);
                if (dur <= 0f) dur = 2.2f;
                island.BeginNuclearDecayToDust(_simTime, worldOrigin, dur);
                decayingChunks++;
            }
        }

        // 3. Push pre-existing loose debris inside the expanding shockwave band outward & decay inner rubble into dust!
        int loopCount = Math.Min(existingIslandCount, _islands.Count);
        for (int i = 0; i < loopCount; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion() || !island.IsActiveInWorld)
                continue;

            float dist = island.GlobalPosition.DistanceTo(worldOrigin);
            if (dist < innerRadiusMeters * 0.80f || dist > outerRadiusMeters * 1.15f)
                continue;

            NumVec3 launch = DestructionSandbox.Tools.NukeMath.ComputeNuclearPushVelocity(origin, ToNum(island.GlobalPosition));
            if (launch.LengthSquared() > 0.04f)
            {
                if (island.IsSettledStaticFreeze)
                    island.WakeFromSettledFreeze();
                if (!island.Freeze)
                {
                    island.Sleeping = false;
                    island.ApplyCentralImpulse(ToGd(launch) * island.Mass * 0.78f);
                }
            }

            if (dist <= decayRadiusMeters && !island.DissolvingToDust)
            {
                float dur = DestructionSandbox.Tools.NukeMath.ComputeNuclearDecayDurationSec(dist);
                if (dur <= 0f) dur = 2.1f;
                island.BeginNuclearDecayToDust(_simTime, worldOrigin, dur);
                decayingChunks++;
            }
        }

        // 4. Thermal pulse chars & ignites exposed timber along the outer shockwave sweep
        Fire.IgniteArea(World, origin, MathF.Min(outerRadiusMeters, 16.5f), heatIntensity: 1.6f, _simTime);

        return brokenVoxels;
    }

    public int ApplyNuclearThermalErosionTick(Vector3 worldOrigin, float maxRadiusMeters, int maxVoxelsToErode, int randomSeed)
    {
        if (IsRewindingNow() || maxVoxelsToErode <= 0)
            return 0;

        float r = MathF.Max(2.0f, maxRadiusMeters);
        NumVec3 origin = ToNum(worldOrigin);
        var rng = new Random(randomSeed);
        var fx = SandboxServices.Instance?.ElementalFire;
        int eroded = 0;

        // Sample random exposed solid voxel edges inside maxRadiusMeters and dissolve them straight into drifting ash/dust!
        int attempts = maxVoxelsToErode * 14;
        for (int a = 0; a < attempts && eroded < maxVoxelsToErode; a++)
        {
            float ang = (float)(rng.NextDouble() * Math.PI * 2.0);
            float dist = (float)(Math.Sqrt(rng.NextDouble()) * r);
            float y = (float)(rng.NextDouble() * 8.5);
            var sampleWorld = new NumVec3(origin.X + MathF.Cos(ang) * dist, MathF.Max(0.15f, y), origin.Z + MathF.Sin(ang) * dist);
            VoxelCoord vc = VoxelConstants.WorldToVoxel(sampleWorld);
            VoxelCell cell = World.GetVoxel(vc);
            if (!cell.IsSolid) continue;

            // Only erode exposed surface voxels (at least 1 air neighbor) so walls visibly flake & decay from the outside in!
            bool exposed =
                !World.GetVoxel(new VoxelCoord(vc.X + 1, vc.Y, vc.Z)).IsSolid ||
                !World.GetVoxel(new VoxelCoord(vc.X - 1, vc.Y, vc.Z)).IsSolid ||
                !World.GetVoxel(new VoxelCoord(vc.X, vc.Y + 1, vc.Z)).IsSolid ||
                !World.GetVoxel(new VoxelCoord(vc.X, vc.Y, vc.Z + 1)).IsSolid ||
                !World.GetVoxel(new VoxelCoord(vc.X, vc.Y, vc.Z - 1)).IsSolid;
            if (!exposed) continue;

            // Steel resists longer unless very close to ground zero
            if (cell.Material == VoxelMaterial.StructuralSteel && dist > r * 0.55f)
                continue;

            World.SetVoxel(vc, VoxelCell.Air, recordMutation: true, simTime: _simTime);
            eroded++;

            if (fx != null && (eroded & 1) == 0)
            {
                var wp = new Vector3((vc.X + 0.5f) * VoxelConstants.VoxelSize, (vc.Y + 0.5f) * VoxelConstants.VoxelSize, (vc.Z + 0.5f) * VoxelConstants.VoxelSize);
                // Drift dust slightly outward + gently up toward the rising mushroom stem!
                Vector3 toCenter = (worldOrigin - wp);
                Vector3 driftDir = (new Vector3(toCenter.X * 0.35f, 1.85f, toCenter.Z * 0.35f)).Normalized();
                NumVec3 tint = VoxelMaterialTable.GetDustTint(cell.Material);
                Color ashCol = new(
                    Mathf.Lerp(tint.X, 0.30f, 0.55f),
                    Mathf.Lerp(tint.Y, 0.26f, 0.55f),
                    Mathf.Lerp(tint.Z, 0.24f, 0.55f),
                    1.0f);
                fx.SpawnFractureDustParticles(wp, driftDir, ashCol, count: 3, spreadRadius: 0.22f, speedScale: 0.85f);
            }
        }

        if (eroded > 0)
        {
            RebuildDirtyChunks(Math.Min(ImmediateImpactChunkBudget, 18));
            OccupancyDirty = true;
        }

        return eroded;
    }

    public int ApplyNuclearBlastWindRoofShear(Vector3 worldOrigin, float innerRadiusMeters, float outerRadiusMeters, out int blownRoofClusters)
    {
        blownRoofClusters = 0;
        if (IsRewindingNow())
            return 0;

        float inR = MathF.Max(2.0f, innerRadiusMeters);
        float outR = MathF.Max(inR + 1.0f, outerRadiusMeters);
        float inRSq = inR * inR;
        float outRSq = outR * outR;
        NumVec3 origin = ToNum(worldOrigin);

        // Horizontal roof-shear pass:
        // Finds nearby houses/buildings inside [inR, outR], cleanly severs their roof/upper-story eaves
        // (Y ~ 2.75m..3.00m for 2-story houses + roof-cap attachment seams on cabins) along with vertical
        // wind-tear seams so the ENTIRE ROOF & TOP STORY breaks into 3..8 dramatic slabs and blows sideways!
        int minVx = (int)MathF.Floor((origin.X - outR) * VoxelConstants.InvVoxelSize);
        int maxVx = (int)MathF.Ceiling((origin.X + outR) * VoxelConstants.InvVoxelSize);
        int minVz = (int)MathF.Floor((origin.Z - outR) * VoxelConstants.InvVoxelSize);
        int maxVz = (int)MathF.Ceiling((origin.Z + outR) * VoxelConstants.InvVoxelSize);

        // Shear seam bands:
        // - Lower-cabin / shed roof eaves (~1.62m..1.87m -> vy 13..14) when RoofShingle/WoodPlank roof sits directly above
        // - Multi-story house upper-story / roof eaves (~2.75m..3.12m -> vy 22..24) where top story & roof tear cleanly off!
        int shearedVoxels = 0;
        var fx = SandboxServices.Instance?.ElementalFire;
        int dustEmitted = 0;

        for (int vx = minVx; vx <= maxVx; vx++)
        {
            float wx = (vx + 0.5f) * VoxelConstants.VoxelSize;
            float dx = wx - origin.X;
            float dxSq = dx * dx;
            if (dxSq > outRSq) continue;

            for (int vz = minVz; vz <= maxVz; vz++)
            {
                float wz = (vz + 0.5f) * VoxelConstants.VoxelSize;
                float dz = wz - origin.Z;
                float distSq = dxSq + dz * dz;
                if (distSq < inRSq || distSq > outRSq) continue;

                // Quick scan downward in this column to see if a roof / upper story exists above Y = 1.6m
                int highestSolidY = -1;
                bool hasRoofMatAbove = false;
                for (int vy = 64; vy >= 12; vy--)
                {
                    VoxelCell c = World.GetVoxel(new VoxelCoord(vx, vy, vz));
                    if (!c.IsSolid) continue;
                    if (highestSolidY < 0) highestSolidY = vy;
                    if (c.Material == VoxelMaterial.RoofShingle ||
                        c.Material == VoxelMaterial.SheetMetal ||
                        c.Material == VoxelMaterial.WoodPlank ||
                        c.Material == VoxelMaterial.WoodBeam ||
                        c.Material == VoxelMaterial.Glass ||
                        c.Material == VoxelMaterial.Brick ||
                        c.Material == VoxelMaterial.Concrete)
                    {
                        hasRoofMatAbove = true;
                        break;
                    }
                }
                if (highestSolidY < 13 || !hasRoofMatAbove)
                    continue;

                // Compute clean uniform horizontal roof-eave shear altitude:
                // - Tall 2-story houses (highest 42..64, e.g. Hero Building pitched roof vy=42..48):
                //   shear uniformly right below the roof joists (vy = 39..41) so the ENTIRE pitched roof rips clean off!
                // - Mid-height structures / barns / towers (highest 28..41):
                //   shear right under the upper roof cap (highest - 7 .. highest - 5).
                // - 1-story cabins, mini-bunkers, pavilions & porch canopies (highest 13..27):
                //   shear right below their roof slab/cap (max(10, highest - 5) .. +2).
                int shearY0;
                if (highestSolidY >= 42)
                    shearY0 = 39;
                else if (highestSolidY >= 28)
                    shearY0 = highestSolidY - 7;
                else
                    shearY0 = Math.Max(10, highestSolidY - 5);
                int shearY1 = shearY0 + 2;

                // Add vertical blast-wind rip seams every 2.0m (16 voxels) through the roof above shearY1
                // so wide roofs peel & split into 4..10 dramatic flying roof slabs & rafters instead of one stuck monolith!
                bool onWindRipLine = ((vx & 15) == 0) || ((vz & 15) == 0);

                for (int vy = shearY0; vy <= highestSolidY; vy++)
                {
                    bool inHorizontalShearBand = vy <= shearY1;
                    if (!inHorizontalShearBand && !onWindRipLine)
                        continue;

                    var vc = new VoxelCoord(vx, vy, vz);
                    VoxelCell cell = World.GetVoxel(vc);
                    if (!cell.IsSolid) continue;

                    // StructuralSteel resists outer shear unless closer (< 15m)
                    if (cell.Material == VoxelMaterial.StructuralSteel && distSq > 15.0f * 15.0f)
                        continue;

                    if (cell.Material == VoxelMaterial.Glass)
                        _brokenGlassScratch.Add(vc);

                    World.SetVoxel(vc, VoxelCell.Air, recordMutation: true, simTime: _simTime);
                    shearedVoxels++;

                    if (fx != null && dustEmitted < 140 && ((vx * 31 ^ vy * 17 ^ vz * 13) & 15) == 0)
                    {
                        dustEmitted++;
                        var wp = new Vector3(wx, (vy + 0.5f) * VoxelConstants.VoxelSize, wz);
                        NumVec3 windV = DestructionSandbox.Tools.NukeMath.ComputeRoofBlowOffVelocity(origin, ToNum(wp));
                        Vector3 windDir = windV.LengthSquared() > 1e-3f ? ToGd(windV).Normalized() : Vector3.Up;
                        NumVec3 tint = VoxelMaterialTable.GetDustTint(cell.Material);
                        fx.SpawnFractureDustParticles(wp, windDir, new Color(tint.X, tint.Y, tint.Z, 1.0f), count: 5, spreadRadius: 0.38f, speedScale: 1.65f);
                    }
                }
            }
        }

        if (_brokenGlassScratch.Count > 0)
        {
            QueueConnectedGlassCascade(_brokenGlassScratch, worldOrigin, Vector3.Up, impulseSpeed: 15.0f);
            _brokenGlassScratch.Clear();
        }

        if (shearedVoxels > 0 || World.DirtyChunks.Count > 0)
        {
            _detachScratch.Clear();
            VoxelStructuralSolver.SolveConnectivity(World, World.DirtyChunks, _simTime, _detachScratch, recentVoidCenter: origin);

            // Launch every detached rooftop slab, gable & upper story violently sideways + upward away from Ground Zero!
            for (int i = 0; i < _detachScratch.Count; i++)
            {
                DetachedVoxelCluster dc = _detachScratch[i];
                NumVec3 roofVel = DestructionSandbox.Tools.NukeMath.ComputeRoofBlowOffVelocity(origin, dc.WorldOrigin);
                dc.InitialLinearVelocity = roofVel;
                NumVec3 radial = dc.WorldOrigin - origin;
                NumVec3 spinAxis = NumVec3.Cross(NumVec3.UnitY, radial.LengthSquared() > 1e-4f ? NumVec3.Normalize(radial) : NumVec3.UnitX);
                dc.InitialAngularVelocity = (spinAxis.LengthSquared() > 1e-4f ? NumVec3.Normalize(spinAxis) : NumVec3.UnitX) * 3.2f;
                blownRoofClusters++;
            }

            RebuildDirtyChunks(ImmediateImpactChunkBudget);
            OccupancyDirty = true;

            int beforeSpawn = _islands.Count;
            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            // Smaller sheared roof fragments inside 18m also decay-fade into drifting dust & ash as they fly!
            for (int i = beforeSpawn; i < _islands.Count; i++)
            {
                VoxelIslandBody island = _islands[i];
                if (!GodotObject.IsInstanceValid(island) || !island.IsActiveInWorld) continue;
                float dist = island.GlobalPosition.DistanceTo(worldOrigin);
                if (dist <= DestructionSandbox.Tools.NukeMath.DecayDustRadiusMeters * 1.15f)
                {
                    island.BeginNuclearDecayToDust(_simTime, worldOrigin, 1.85f + (dist / 16.0f) * 1.25f);
                }
            }

            RunWeightAndPressureSolve();
        }

        return shearedVoxels;
    }

    public int ApplyEarthquakeRavineCarve(
        Vector3 center,
        Vector3 faultDir,
        float halfLenMeters,
        float currentMaxHalfWidthMeters,
        float seed,
        Dictionary<VoxelCoord, VoxelCell> savedTerrainCells,
        out int detachedClusters)
    {
        detachedClusters = 0;
        if (IsRewindingNow() || currentMaxHalfWidthMeters <= 0.05f)
            return 0;

        System.Numerics.Vector2 c2 = new(center.X, center.Z);
        System.Numerics.Vector2 d2 = new(faultDir.X, faultDir.Z);
        if (d2.LengthSquared() < 1e-6f) d2 = System.Numerics.Vector2.UnitX;
        d2 = System.Numerics.Vector2.Normalize(d2);
        System.Numerics.Vector2 perp2 = new(-d2.Y, d2.X);

        // Register the real open ground void + live seismic shaking intensity on VoxelWorldCore so ALL structural
        // connectivity & weight solves apply real earthquake stress without deleting building parts!
        World.ActiveRavineVoid = new SeismicRavineVoid
        {
            Active = true,
            Center = c2,
            Dir = d2,
            HalfLengthMeters = halfLenMeters,
            HalfWidthMeters = currentMaxHalfWidthMeters,
            Seed = seed,
            SeismicIntensity = 1.0f
        };

        float scanR = halfLenMeters + currentMaxHalfWidthMeters + 4.8f;
        int minVx = Math.Max(VoxelConstants.MinVoxelX, (int)MathF.Floor((center.X - scanR) * VoxelConstants.InvVoxelSize));
        int maxVx = Math.Min(VoxelConstants.MaxVoxelX, (int)MathF.Ceiling((center.X + scanR) * VoxelConstants.InvVoxelSize));
        int minVz = Math.Max(VoxelConstants.MinVoxelZ, (int)MathF.Floor((center.Z - scanR) * VoxelConstants.InvVoxelSize));
        int maxVz = Math.Min(VoxelConstants.MaxVoxelZ, (int)MathF.Ceiling((center.Z + scanR) * VoxelConstants.InvVoxelSize));

        int carvedTerrain = 0;
        int stressedVoxels = 0;
        int dustEmitted = 0;
        var fx = SandboxServices.Instance?.ElementalFire;
        _brokenGlassScratch.Clear();

        // 1. ONLY carve actual ground-terrain voxels (Forest grass/dirt/stone, Castle cobblestone) inside the opening.
        // 2. Apply real seismic shear stress & fatigue weakening (reducing Hp + setting IsStressed) to structures
        //    over & beside the fault (and shattering brittle Glass panes!) — NEVER deleting solid building walls!
        for (int vx = minVx; vx <= maxVx; vx++)
        {
            float wx = (vx + 0.5f) * VoxelConstants.VoxelSize;
            for (int vz = minVz; vz <= maxVz; vz++)
            {
                float wz = (vz + 0.5f) * VoxelConstants.VoxelSize;
                var rel = new System.Numerics.Vector2(wx - c2.X, wz - c2.Y);
                float along = System.Numerics.Vector2.Dot(rel, d2);
                if (MathF.Abs(along) > halfLenMeters + 3.5f)
                    continue;

                float across = System.Numerics.Vector2.Dot(rel, perp2);
                float halfW = DestructionSandbox.Tools.EarthquakeMath.EvaluateHalfWidthAt(
                    Math.Clamp(along, -halfLenMeters, halfLenMeters), halfLenMeters, currentMaxHalfWidthMeters);
                if (halfW <= 0.04f) continue;

                float zig = DestructionSandbox.Tools.EarthquakeMath.EvaluateZigzagOffset(
                    Math.Clamp(along, -halfLenMeters, halfLenMeters), seed);
                float distFromCenter = MathF.Abs(across - zig);
                bool insideCut = MathF.Abs(along) <= halfLenMeters + 0.5f && distFromCenter <= halfW;
                bool inStressBand = distFromCenter <= halfW + 4.2f;
                if (!insideCut && !inStressBand)
                    continue;

                int maxVy = inStressBand ? 40 : 8;
                for (int vy = 0; vy <= maxVy; vy++)
                {
                    var vc = new VoxelCoord(vx, vy, vz);
                    VoxelCell cell = World.GetVoxel(vc);
                    if (!cell.IsSolid) continue;

                    if (insideCut && vy <= 8)
                    {
                        bool isGroundTerrain =
                            cell.Material == VoxelMaterial.GrassTop ||
                            cell.Material == VoxelMaterial.DirtSoil ||
                            cell.Material == VoxelMaterial.Stone ||
                            cell.Material == VoxelMaterial.Asphalt ||
                            cell.Material == VoxelMaterial.MossyStone;

                        if (isGroundTerrain)
                        {
                            savedTerrainCells.TryAdd(vc, cell);
                            World.SetVoxel(vc, VoxelCell.Air, recordMutation: true, simTime: _simTime);
                            carvedTerrain++;

                            if (fx != null && dustEmitted < 64 && ((vx * 29 ^ vy * 19 ^ vz * 11) & 31) == 0)
                            {
                                dustEmitted++;
                                NumVec3 tint = VoxelMaterialTable.GetDustTint(cell.Material);
                                fx.SpawnFractureDustParticles(
                                    new Vector3(wx, (vy + 0.5f) * VoxelConstants.VoxelSize, wz),
                                    Vector3.Up,
                                    new Color(tint.X, tint.Y, tint.Z, 1.0f),
                                    count: 3,
                                    spreadRadius: 0.30f,
                                    speedScale: 1.1f);
                            }
                            continue;
                        }
                    }

                    // Seismic ground-wave stress fatigue: shatter brittle Glass panes & stress lower/overhanging supports
                    if (cell.Material == VoxelMaterial.Glass && distFromCenter <= halfW + 2.8f)
                    {
                        if (((vx * 13 + vy * 7 + vz * 17) & 7) == 0)
                            _brokenGlassScratch.Add(vc);
                        continue;
                    }

                    // Weaken Hp & mark IsStressed on masonry/wood/concrete in the fault stress zone (NEVER deleting them!)
                    if (cell.Material != VoxelMaterial.StructuralSteel && distFromCenter <= halfW + 3.4f)
                    {
                        float prox = Math.Clamp(1.0f - MathF.Max(0f, distFromCenter - halfW) / 3.4f, 0.15f, 1.0f);
                        int hpDrop = (int)(prox * (vy <= 12 ? 48f : 26f));
                        byte nextHp = (byte)Math.Max(55, cell.Hp - hpDrop);
                        if (nextHp < cell.Hp || !cell.IsStressed)
                        {
                            cell.Hp = nextHp;
                            cell.IsStressed = true;
                            World.SetVoxel(vc, cell, recordMutation: true, simTime: _simTime);
                            stressedVoxels++;
                        }
                    }
                }
            }
        }

        if (_brokenGlassScratch.Count > 0)
        {
            QueueConnectedGlassCascade(_brokenGlassScratch, center, Vector3.Up, impulseSpeed: 5.5f);
            _brokenGlassScratch.Clear();
        }

        // Wake any sleeping dynamic islands/vehicles resting over the opening so gravity drops them straight into the chasm!
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || !island.IsActiveInWorld)
                continue;
            Vector3 p = island.GlobalPosition;
            if (World.ActiveRavineVoid.ContainsPoint(p.X, p.Z))
            {
                island.Sleeping = false;
                if (island.LinearVelocity.Y > -0.25f)
                    island.LinearVelocity += new Vector3(0f, -0.45f, 0f);
            }
        }

        // Run real structural connectivity + weight/span collapse with ActiveRavineVoid + live SeismicIntensity:
        //  - Structures completely over the opening lose 100% of ground support and detach INTACT to fall right in!
        //  - Structures bridging or flanking the fault receive real seismic stress -> crack & collapse naturally if overloaded!
        _detachScratch.Clear();
        VoxelStructuralSolver.SolveConnectivity(World, World.DirtyChunks, _simTime, _detachScratch, recentVoidCenter: ToNum(center));

        for (int i = 0; i < _detachScratch.Count; i++)
        {
            DetachedVoxelCluster dc = _detachScratch[i];
            var rel = new System.Numerics.Vector2(dc.WorldOrigin.X - c2.X, dc.WorldOrigin.Z - c2.Y);
            float along = System.Numerics.Vector2.Dot(rel, d2);
            float across = System.Numerics.Vector2.Dot(rel, perp2);
            float zig = DestructionSandbox.Tools.EarthquakeMath.EvaluateZigzagOffset(along, seed);
            float signToCenter = (across - zig) >= 0f ? -1f : 1f;
            var gentleTilt = perp2 * (signToCenter * 0.65f);
            dc.InitialLinearVelocity = new NumVec3(gentleTilt.X, -1.35f, gentleTilt.Y);
            dc.InitialAngularVelocity = new NumVec3(d2.X * signToCenter * 0.95f, 0.12f, d2.Y * signToCenter * 0.95f);
            detachedClusters++;
        }

        if (_detachScratch.Count > 0)
            SpawnIslandsFromClusters(_detachScratch);

        // Run real weight/cantilever/seismic stress solve IMMEDIATELY so stress X-ray spikes & overloaded spans crack right away!
        RunWeightAndPressureSolve();

        if (carvedTerrain > 0 || detachedClusters > 0 || stressedVoxels > 0 || World.DirtyChunks.Count > 0)
        {
            RebuildDirtyChunks(ImmediateImpactChunkBudget);
            OccupancyDirty = true;
        }

        return carvedTerrain + detachedClusters + (stressedVoxels > 0 ? 1 : 0);
    }

    public int ApplyEarthquakeRavineClose(
        Vector3 center,
        Vector3 faultDir,
        float halfLenMeters,
        float currentMaxHalfWidthMeters,
        float seed,
        Dictionary<VoxelCoord, VoxelCell> savedTerrainCells,
        float closeProgress,
        out int crushedIslands)
    {
        crushedIslands = 0;
        if (IsRewindingNow())
            return 0;

        System.Numerics.Vector2 c2 = new(center.X, center.Z);
        System.Numerics.Vector2 d2 = new(faultDir.X, faultDir.Z);
        if (d2.LengthSquared() < 1e-6f) d2 = System.Numerics.Vector2.UnitX;
        d2 = System.Numerics.Vector2.Normalize(d2);
        System.Numerics.Vector2 perp2 = new(-d2.Y, d2.X);

        bool forceAll = closeProgress >= 0.96f || currentMaxHalfWidthMeters <= 0.08f;
        World.ActiveRavineVoid = forceAll
            ? default
            : new SeismicRavineVoid
            {
                Active = true,
                Center = c2,
                Dir = d2,
                HalfLengthMeters = halfLenMeters,
                HalfWidthMeters = currentMaxHalfWidthMeters,
                Seed = seed,
                SeismicIntensity = 0.45f * Math.Clamp(1.0f - closeProgress, 0f, 1f)
            };

        int restored = 0;
        var fx = SandboxServices.Instance?.ElementalFire;

        // 1. Progressively restore saved terrain voxels from outer closing edges inward (100% restored at closeProgress >= 0.96)
        if (savedTerrainCells.Count > 0)
        {
            var toRestore = new List<VoxelCoord>();
            foreach (var kv in savedTerrainCells)
            {
                if (forceAll)
                {
                    toRestore.Add(kv.Key);
                    continue;
                }
                var wp = new System.Numerics.Vector2(
                    (kv.Key.X + 0.5f) * VoxelConstants.VoxelSize,
                    (kv.Key.Z + 0.5f) * VoxelConstants.VoxelSize);
                if (!DestructionSandbox.Tools.EarthquakeMath.IsInsideRavineCorridor(wp, c2, d2, halfLenMeters, currentMaxHalfWidthMeters, seed))
                    toRestore.Add(kv.Key);
            }

            for (int i = 0; i < toRestore.Count; i++)
            {
                VoxelCoord vc = toRestore[i];
                if (savedTerrainCells.TryGetValue(vc, out VoxelCell original))
                {
                    World.SetVoxel(vc, original, recordMutation: true, simTime: _simTime);
                    savedTerrainCells.Remove(vc);
                    restored++;
                }
            }

            if (restored > 0)
            {
                RebuildDirtyChunks(ImmediateImpactChunkBudget);
                OccupancyDirty = true;
            }
        }

        // 2. Smoothly lift & eject dynamic chunks/buildings trapped inside the closing chasm back onto solid ground
        //    (NEVER delete or vanish fallen buildings — everything stays physical!)
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || !island.IsActiveInWorld)
                continue;

            Vector3 pos = island.GlobalPosition;
            if (pos.Y > 0.45f)
                continue;

            var rel = new System.Numerics.Vector2(pos.X - c2.X, pos.Z - c2.Y);
            float along = System.Numerics.Vector2.Dot(rel, d2);
            float across = System.Numerics.Vector2.Dot(rel, perp2);
            if (MathF.Abs(along) > halfLenMeters + 1.2f || MathF.Abs(across) > DestructionSandbox.Tools.EarthquakeMath.RavineMaxHalfWidthMeters + 1.4f)
                continue;

            island.Sleeping = false;
            float minSafeY = MathF.Max(0.42f, island.BoundingRadiusMeters * 0.55f);
            if (forceAll && pos.Y < minSafeY)
            {
                // Final seal: heave cleanly above the restored baseplate surface so zero chunks clip underground or vanish!
                island.GlobalPosition = new Vector3(pos.X, minSafeY + 0.12f, pos.Z);
                island.LinearVelocity = new Vector3(island.LinearVelocity.X * 0.4f, 2.8f, island.LinearVelocity.Z * 0.4f);
                crushedIslands++;
                if (fx != null)
                {
                    NumVec3 tint = VoxelMaterialTable.GetDustTint(island.DominantMaterial);
                    fx.SpawnFractureDustParticles(
                        new Vector3(pos.X, 0.25f, pos.Z),
                        Vector3.Up,
                        new Color(tint.X, tint.Y, tint.Z, 1.0f),
                        count: 6,
                        spreadRadius: 0.40f,
                        speedScale: 1.15f);
                }
            }
            else if (pos.Y < minSafeY)
            {
                // Progressively heave rubble upward as the tectonic ravine walls squeeze shut!
                Vector3 v = island.LinearVelocity;
                island.LinearVelocity = new Vector3(v.X * 0.72f, MathF.Max(v.Y, 5.2f + closeProgress * 5.0f), v.Z * 0.72f);
            }
        }

        if (forceAll)
        {
            // Relax live seismic stress heatmap cleanly once the fault fully seals
            RunWeightAndPressureSolve();
            if (World.DirtyChunks.Count > 0)
                RebuildDirtyChunks(ImmediateImpactChunkBudget);
        }

        return restored;
    }

    public int ApplyGravityWellTick(
        Vector3 wellCenter,
        float radiusMeters,
        bool isCrushMode,
        float dt,
        bool pulseStructureNow,
        int pulseSeed,
        out int affectedIslands)
    {
        affectedIslands = 0;
        if (IsRewindingNow())
            return 0;

        NumVec3 centerNum = ToNum(wellCenter);
        var mode = isCrushMode ? DestructionSandbox.Tools.GravityWellMode.Crush : DestructionSandbox.Tools.GravityWellMode.Lift;

        // 1. Accelerate every dynamic VoxelIslandBody inside the Lift / Crush envelope!
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || !island.IsActiveInWorld)
                continue;

            NumVec3 accel = DestructionSandbox.Tools.GravityWellMath.ComputeFieldAcceleration(
                centerNum,
                ToNum(island.GlobalPosition),
                ToNum(island.LinearVelocity),
                mode,
                radiusMeters);

            if (accel.LengthSquared() <= 1e-4f)
                continue;

            island.Sleeping = false;
            Vector3 nextVel = island.LinearVelocity + ToGd(accel * dt);
            // Gently damp horizontal drift inside the well so bodies rise purely UP or slam purely DOWN!
            nextVel.X *= MathF.Exp(-2.2f * dt);
            nextVel.Z *= MathF.Exp(-2.2f * dt);
            float maxYSpd = isCrushMode ? 32.0f : 22.0f;
            nextVel.Y = Math.Clamp(nextVel.Y, -maxYSpd, maxYSpd);
            island.LinearVelocity = nextVel;
            affectedIslands++;
        }

        if (!pulseStructureNow)
            return 0;

        // 2. Periodic structural shear (Lift rips roofs/upper bricks straight UP; Crush pancakes standing walls straight DOWN!)
        float r = radiusMeters * (isCrushMode ? 0.88f : 0.84f);
        float rSq = r * r;
        int minVx = Math.Max(VoxelConstants.MinVoxelX, (int)MathF.Floor((wellCenter.X - r) * VoxelConstants.InvVoxelSize));
        int maxVx = Math.Min(VoxelConstants.MaxVoxelX, (int)MathF.Ceiling((wellCenter.X + r) * VoxelConstants.InvVoxelSize));
        int minVz = Math.Max(VoxelConstants.MinVoxelZ, (int)MathF.Floor((wellCenter.Z - r) * VoxelConstants.InvVoxelSize));
        int maxVz = Math.Min(VoxelConstants.MaxVoxelZ, (int)MathF.Ceiling((wellCenter.Z + r) * VoxelConstants.InvVoxelSize));

        int modified = 0;
        int dustBudget = 48;
        var fx = SandboxServices.Instance?.ElementalFire;

        if (!isCrushMode)
        {
            // LIFT MODE: tear loose upper roof/masonry/glass chunks along horizontal lift-shear seams and float them straight UP!
            for (int vx = minVx; vx <= maxVx; vx++)
            {
                float wx = (vx + 0.5f) * VoxelConstants.VoxelSize;
                float dx = wx - wellCenter.X;
                if (dx * dx > rSq) continue;

                for (int vz = minVz; vz <= maxVz; vz++)
                {
                    float wz = (vz + 0.5f) * VoxelConstants.VoxelSize;
                    float dz = wz - wellCenter.Z;
                    float dSq = dx * dx + dz * dz;
                    if (dSq > rSq) continue;

                    int topY = -1;
                    for (int vy = 52; vy >= 3; vy--)
                    {
                        if (World.GetVoxel(new VoxelCoord(vx, vy, vz)).IsSolid)
                        {
                            topY = vy;
                            break;
                        }
                    }
                    if (topY < 4) continue;

                    // Carve a crisp lift-rip seam 4..6 voxels below the top so whole roof/wall chunks lift cleanly straight UP!
                    int shearY = Math.Max(2, topY - 5);
                    bool onVerticalSplit = ((vx + pulseSeed) & 7) == 0 || ((vz + pulseSeed) & 7) == 0;
                    for (int vy = shearY; vy <= topY; vy++)
                    {
                        if (vy > shearY + 1 && !onVerticalSplit) continue;
                        var vc = new VoxelCoord(vx, vy, vz);
                        VoxelCell cell = World.GetVoxel(vc);
                        if (!cell.IsSolid) continue;
                        if (cell.Material == VoxelMaterial.StructuralSteel && dSq > (r * 0.45f) * (r * 0.45f)) continue;
                        if (cell.Material == VoxelMaterial.Glass) _brokenGlassScratch.Add(vc);

                        World.SetVoxel(vc, VoxelCell.Air, recordMutation: true, simTime: _simTime);
                        modified++;
                        if (modified >= 520) break;
                    }
                    if (modified >= 520) break;
                }
                if (modified >= 520) break;
            }
        }
        else
        {
            // CRUSH MODE: 3× downward gravity pancaking! Crushes upper layers straight DOWN!
            for (int vx = minVx; vx <= maxVx; vx++)
            {
                float wx = (vx + 0.5f) * VoxelConstants.VoxelSize;
                float dx = wx - wellCenter.X;
                if (dx * dx > rSq) continue;

                for (int vz = minVz; vz <= maxVz; vz++)
                {
                    float wz = (vz + 0.5f) * VoxelConstants.VoxelSize;
                    float dz = wz - wellCenter.Z;
                    float dSq = dx * dx + dz * dz;
                    if (dSq > rSq) continue;

                    int topY = -1;
                    for (int vy = 52; vy >= 3; vy--)
                    {
                        if (World.GetVoxel(new VoxelCoord(vx, vy, vz)).IsSolid)
                        {
                            topY = vy;
                            break;
                        }
                    }
                    if (topY < 3) continue;

                    int crushLow = Math.Max(2, topY - 4);
                    bool onCrushCrack = ((vx * 5 + vz * 3 + pulseSeed) & 7) == 0;
                    for (int vy = topY; vy >= crushLow; vy--)
                    {
                        var vc = new VoxelCoord(vx, vy, vz);
                        VoxelCell cell = World.GetVoxel(vc);
                        if (!cell.IsSolid) continue;
                        if (cell.Material == VoxelMaterial.StructuralSteel && dSq > (r * 0.55f) * (r * 0.55f) && !onCrushCrack) continue;
                        if (cell.Material == VoxelMaterial.Glass) _brokenGlassScratch.Add(vc);

                        if (vy == crushLow || vy == crushLow + 1 || onCrushCrack)
                        {
                            World.SetVoxel(vc, VoxelCell.Air, recordMutation: true, simTime: _simTime);
                            modified++;

                            if (fx != null && dustBudget > 0 && ((vx ^ vy ^ vz) & 15) == 0)
                            {
                                dustBudget--;
                                NumVec3 tint = VoxelMaterialTable.GetDustTint(cell.Material);
                                fx.SpawnFractureDustParticles(
                                    new Vector3(wx, (vy + 0.5f) * VoxelConstants.VoxelSize, wz),
                                    Vector3.Down,
                                    new Color(tint.X, tint.Y, tint.Z, 1.0f),
                                    count: 3,
                                    spreadRadius: 0.28f,
                                    speedScale: 1.15f);
                            }
                        }
                        if (modified >= 680) break;
                    }
                    if (modified >= 680) break;
                }
                if (modified >= 680) break;
            }
        }

        if (_brokenGlassScratch.Count > 0)
        {
            QueueConnectedGlassCascade(_brokenGlassScratch, wellCenter, isCrushMode ? Vector3.Down : Vector3.Up, impulseSpeed: isCrushMode ? 9.5f : 6.0f);
            _brokenGlassScratch.Clear();
        }

        if (modified > 0 || World.DirtyChunks.Count > 0)
        {
            _detachScratch.Clear();
            VoxelStructuralSolver.SolveConnectivity(World, World.DirtyChunks, _simTime, _detachScratch, recentVoidCenter: centerNum);

            for (int i = 0; i < _detachScratch.Count; i++)
            {
                DetachedVoxelCluster dc = _detachScratch[i];
                if (!isCrushMode)
                {
                    // Pure vertical lift straight UP (zero horizontal drift — 2× upward anti-gravity takes over!)
                    dc.InitialLinearVelocity = new NumVec3(0f, 5.2f, 0f);
                    dc.InitialAngularVelocity = new NumVec3(0.35f, 0.25f, -0.35f);
                }
                else
                {
                    // Pure vertical crush straight DOWN (zero horizontal spread — 3× downward gravity slams it flat!)
                    dc.InitialLinearVelocity = new NumVec3(0f, -9.8f, 0f);
                    dc.InitialAngularVelocity = new NumVec3(0.45f, 0.1f, -0.45f);
                }
            }

            RebuildDirtyChunks(ImmediateImpactChunkBudget);
            OccupancyDirty = true;

            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            RunWeightAndPressureSolve();
        }

        return modified;
    }

    public int ApplySledgehammerStrike(
        Vector3 hitPos,
        Vector3 swingDir,
        bool isHeavyStrike,
        out VoxelMaterial hitMaterial,
        out int brokenClusters)
    {
        hitMaterial = VoxelMaterial.Concrete;
        brokenClusters = 0;
        if (IsRewindingNow())
            return 0;

        Vector3 dir = swingDir.LengthSquared() > 1e-6f ? swingDir.Normalized() : Vector3.Forward;
        Vector3 strikeCenter = hitPos + dir * 0.14f;

        // Detect dominant struck material near hitPos for audio/sparks
        VoxelCoord probe = VoxelConstants.WorldToVoxel(ToNum(strikeCenter));
        VoxelCell probeCell = World.GetVoxel(probe);
        if (probeCell.IsSolid)
        {
            hitMaterial = probeCell.Material;
        }
        else
        {
            for (int dy = -1; dy <= 1 && !probeCell.IsSolid; dy++)
                for (int dx = -1; dx <= 1 && !probeCell.IsSolid; dx++)
                    for (int dz = -1; dz <= 1 && !probeCell.IsSolid; dz++)
                    {
                        VoxelCell c = World.GetVoxel(new VoxelCoord(probe.X + dx, probe.Y + dy, probe.Z + dz));
                        if (c.IsSolid) { hitMaterial = c.Material; probeCell = c; }
                    }
        }

        float radius = isHeavyStrike ? DestructionSandbox.Tools.SledgeMath.HeavyRadiusMeters : DestructionSandbox.Tools.SledgeMath.NormalRadiusMeters;
        float pressure = isHeavyStrike ? DestructionSandbox.Tools.SledgeMath.HeavyPressureKpa : DestructionSandbox.Tools.SledgeMath.NormalPressureKpa;
        NumVec3 knockVel = DestructionSandbox.Tools.SledgeMath.ComputeKnockbackVelocity(ToNum(dir), isHeavyStrike);

        _detachScratch.Clear();
        _brokenGlassScratch.Clear();

        int broken = VoxelDestructionSolver.ApplyBlast(
            World,
            ToNum(strikeCenter),
            radius,
            pressure,
            knockVel.Length(),
            _simTime,
            _detachScratch,
            _brokenGlassScratch);

        // Bias detached chunks forward along the hammer swing direction so bricks & planks fly away from the blow!
        for (int i = 0; i < _detachScratch.Count; i++)
        {
            DetachedVoxelCluster dc = _detachScratch[i];
            dc.InitialLinearVelocity = dc.InitialLinearVelocity * 0.45f + knockVel * 0.72f;
            dc.InitialAngularVelocity += new NumVec3(dir.Z * 5.2f, 2.2f, -dir.X * 5.2f);
            brokenClusters++;
        }

        if (_brokenGlassScratch.Count > 0)
        {
            QueueConnectedGlassCascade(_brokenGlassScratch, hitPos, dir, impulseSpeed: knockVel.Length());
            _brokenGlassScratch.Clear();
        }

        if (broken > 0 || World.DirtyChunks.Count > 0)
        {
            RebuildDirtyChunks(ImmediateImpactChunkBudget);
            OccupancyDirty = true;

            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            RunWeightAndPressureSolve();
        }

        // Also whack any existing loose VoxelIslandBody near the hammer head violently forward!
        float whackR = radius + 0.72f;
        float whackRSq = whackR * whackR;
        Vector3 whackGd = ToGd(knockVel);
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || !island.IsActiveInWorld)
                continue;
            float dSq = island.GlobalPosition.DistanceSquaredTo(hitPos);
            if (dSq > whackRSq)
                continue;

            float f = 1.0f - MathF.Sqrt(dSq) / whackR;
            island.Sleeping = false;
            island.LinearVelocity += whackGd * (0.55f + 0.65f * f);
            island.AngularVelocity += new Vector3(dir.Z, 0.6f, -dir.X) * (5.5f * (0.4f + 0.6f * f));
        }

        // Material-tinted dust burst right at the sledgehammer impact point
        var fx = SandboxServices.Instance?.ElementalFire;
        if (fx != null)
        {
            NumVec3 tint = VoxelMaterialTable.GetDustTint(hitMaterial);
            fx.SpawnFractureDustParticles(
                hitPos,
                -dir * 0.45f + Vector3.Up * 0.55f,
                new Color(tint.X, tint.Y, tint.Z, 1.0f),
                count: isHeavyStrike ? 22 : 12,
                spreadRadius: isHeavyStrike ? 0.42f : 0.26f,
                speedScale: isHeavyStrike ? 1.55f : 1.15f);
        }

        return broken;
    }

    public RigidBody3D? FindNearestDynamicIsland(Vector3 worldPos, float maxDistanceMeters = 0.85f)
    {
        float bestDist = MathF.Max(0.05f, maxDistanceMeters);
        VoxelIslandBody? best = null;

        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion() || !island.IsActiveInWorld)
                continue;

            // Exact point-to-OBB distance in island local space so large detached wall slabs match at their surface
            Vector3 localP = island.GlobalTransform.AffineInverse() * worldPos;
            Vector3 minL = -ToGd(island.LocalComOffset);
            Vector3 maxL = minL + new Vector3(island.BoundsSize.X, island.BoundsSize.Y, island.BoundsSize.Z) * VoxelConstants.VoxelSize;
            Vector3 clamped = localP.Clamp(minL, maxL);
            float dist = localP.DistanceTo(clamped);

            if (dist < bestDist)
            {
                bestDist = dist;
                best = island;
            }
        }

        return best;
    }

    public bool TrySampleStaticVoxelAt(
        Vector3 worldPos,
        Vector3 surfaceNormal,
        out string materialId,
        out Vector3 voxelWorldCenter,
        out float ripThreshold)
    {
        materialId = "concrete";
        voxelWorldCenter = worldPos;
        ripThreshold = 85f;

        if (!TryFindStaticVoxelCoord(worldPos, surfaceNormal, out VoxelCoord coord, out VoxelCell cell))
            return false;

        ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(cell.Material);
        materialId = props.AudioBankId;
        voxelWorldCenter = ToGd(VoxelConstants.VoxelCenterToWorld(coord));
        ripThreshold = cell.Material switch
        {
            VoxelMaterial.Glass => 10f,
            VoxelMaterial.CharredWood or VoxelMaterial.RoofShingle => 34f,
            VoxelMaterial.WoodPlank or VoxelMaterial.WoodBeam => 44f,
            VoxelMaterial.Mortar or VoxelMaterial.ConcreteInterior or VoxelMaterial.SheetMetal => 62f,
            VoxelMaterial.Brick => 68f,
            VoxelMaterial.Concrete or VoxelMaterial.Asphalt or VoxelMaterial.Stone => 92f,
            VoxelMaterial.RebarSteel => 112f,
            VoxelMaterial.StructuralSteel => 138f,
            _ => 75f
        };
        return true;
    }

    public RigidBody3D? RipVoxelClusterAt(
        Vector3 anchorWorld,
        Vector3 surfaceNormal,
        Vector3 pullImpulse,
        float radiusMeters = 1.05f)
    {
        if (IsRewindingNow())
            return null;

        if (!TryFindStaticVoxelCoord(anchorWorld, surfaceNormal, out VoxelCoord seedCoord, out VoxelCell seedCell))
            return null;

        Vector3 outNormal = surfaceNormal.LengthSquared() > 1e-4f ? surfaceNormal.Normalized() : Vector3.Up;
        _clusterScratch.Clear();
        _brokenGlassScratch.Clear();

        int ripped = VoxelDestructionSolver.RipVoxelCluster(
            World,
            seedCoord,
            ToNum(pullImpulse),
            radiusMeters,
            _simTime,
            _clusterScratch,
            outBrokenGlassCoords: _brokenGlassScratch);

        if (ripped <= 0)
            return null;

        // Pop solid ripped masonry/wood/concrete chunks cleanly past a 2-voxel (0.25m) wall thickness along
        // surfaceNormal with clean perpendicular exit velocity so jagged brick courses never wedge on top lintels!
        if (seedCell.Material != VoxelMaterial.Glass)
        {
            for (int i = 0; i < _clusterScratch.Count; i++)
            {
                DetachedVoxelCluster c = _clusterScratch[i];
                Vector3 popVel = outNormal * MathF.Max(7.2f, ToGd(c.InitialLinearVelocity).Length() * 0.85f)
                    + Vector3.Up * 0.45f;
                _clusterScratch[i] = new DetachedVoxelCluster
                {
                    MinCoord = c.MinCoord,
                    MaxCoord = c.MaxCoord,
                    WorldOrigin = c.WorldOrigin + ToNum(outNormal * 0.28f),
                    LocalComOffset = c.LocalComOffset,
                    TotalMassKg = c.TotalMassKg,
                    InitialLinearVelocity = ToNum(popVel),
                    InitialAngularVelocity = c.InitialAngularVelocity * 0.35f,
                    DominantMaterial = c.DominantMaterial,
                    IsWholeBrickUnit = c.IsWholeBrickUnit,
                    FromInternalFracture = c.FromInternalFracture,
                    Voxels = c.Voxels
                };
            }
        }

        VoxelIslandBody? primaryBody = SpawnIslandsFromClusters(_clusterScratch);

        if (_brokenGlassScratch.Count > 0)
        {
            // Blast connected glass outward along surfaceNormal (cleanly perpendicular to the window bay!)
            QueueConnectedGlassCascade(_brokenGlassScratch, anchorWorld, outNormal, impulseSpeed: 6.4f);
        }

        // Solve structural connectivity immediately so ripping a load-bearing pier collapses upper stories!
        _detachScratch.Clear();
        VoxelStructuralSolver.SolveConnectivity(
            World,
            World.DirtyChunks,
            _simTime,
            _detachScratch,
            recentVoidCenter: ToNum(anchorWorld));
        if (_detachScratch.Count > 0)
            SpawnIslandsFromClusters(_detachScratch);

        RunWeightAndPressureSolve();
        RebuildDirtyChunks(32);
        OccupancyDirty = true;

        NumVec3 tint = VoxelMaterialTable.GetDustTint(seedCell.Material);
        SandboxServices.Instance?.ElementalFire?.SpawnDustPlume(
            anchorWorld,
            Mathf.Clamp(radiusMeters * 1.15f, 0.85f, 2.4f),
            0.75f,
            new Color(tint.X, tint.Y, tint.Z, 1.0f));

        // If the player ripped Glass, let the shattered pane fly free instead of holding tiny glass dust
        return seedCell.Material == VoxelMaterial.Glass ? null : primaryBody;
    }

    public int ApplyGodHandShockwavePunch(
        Vector3 worldPos,
        Vector3 surfaceNormal,
        Vector3 punchDir,
        float radiusMeters = 2.6f,
        float punchForce = 185f)
    {
        if (IsRewindingNow())
            return 0;

        Vector3 dir = punchDir.LengthSquared() > 1e-4f ? punchDir.Normalized() : -surfaceNormal.Normalized();
        float radius = Mathf.Clamp(radiusMeters, 1.0f, 4.2f);
        float peakPressure = Mathf.Clamp(punchForce * 2.35f, 260f, 540f);
        float impulseStrength = Mathf.Clamp(9.0f + punchForce * 0.040f, 10.5f, 18.0f);

        _clusterScratch.Clear();
        _brokenGlassScratch.Clear();

        // Pure telekinetic crater + brick pop + connected glass shatter (zero fire/soot!)
        int broken = VoxelDestructionSolver.ApplyBlast(
            World,
            ToNum(worldPos),
            radius,
            peakPressure,
            impulseStrength,
            _simTime,
            _clusterScratch,
            outBrokenGlassCoords: _brokenGlassScratch);

        // Drive punched wall debris cleanly past the 0.25m wall thickness in the punch direction so craters blow wide open!
        for (int i = 0; i < _clusterScratch.Count; i++)
        {
            DetachedVoxelCluster c = _clusterScratch[i];
            Vector3 radialOut = ToGd(c.WorldOrigin) - worldPos;
            radialOut = radialOut.LengthSquared() > 1e-4f ? radialOut.Normalized() : dir;
            Vector3 biasedVel = dir * Mathf.Clamp(impulseStrength * 1.05f, 9.5f, 17.0f)
                + radialOut * 2.6f
                + Vector3.Up * 0.35f;
            _clusterScratch[i] = new DetachedVoxelCluster
            {
                MinCoord = c.MinCoord,
                MaxCoord = c.MaxCoord,
                WorldOrigin = c.WorldOrigin + ToNum(dir * 0.26f),
                LocalComOffset = c.LocalComOffset,
                TotalMassKg = c.TotalMassKg,
                InitialLinearVelocity = ToNum(biasedVel),
                InitialAngularVelocity = c.InitialAngularVelocity,
                DominantMaterial = c.DominantMaterial,
                IsWholeBrickUnit = c.IsWholeBrickUnit,
                FromInternalFracture = c.FromInternalFracture,
                Voxels = c.Voxels
            };
        }

        if (_clusterScratch.Count > 0)
            SpawnIslandsFromClusters(_clusterScratch);

        if (_brokenGlassScratch.Count > 0)
        {
            QueueConnectedGlassCascade(_brokenGlassScratch, worldPos, dir, Mathf.Clamp(impulseStrength * 0.68f, 5.2f, 9.5f));
        }

        if (broken > 0 || World.DirtyChunks.Count > 0)
        {
            _detachScratch.Clear();
            VoxelStructuralSolver.SolveConnectivity(World, World.DirtyChunks, _simTime, _detachScratch, recentVoidCenter: ToNum(worldPos));
            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            RunWeightAndPressureSolve();
            RebuildDirtyChunks(36);
            OccupancyDirty = true;
        }

        // Also blast nearby loose dynamic islands & interactive props (barrels, anvils, rubble) with kinetic shockwave!
        int knocked = ApplyDamageToDebrisAt(worldPos, radius * 1.45f, damage: punchForce * 0.55f, impulseForce: punchForce * 0.45f, allowInstantPulverize: false);
        SandboxServices.Instance?.Props?.ApplyBlastToProps(new BlastEvent(ToNum(worldPos), radius * 1.4f, punchForce * 0.9f, punchForce * 0.65f, FireSplashRadius: 0f));

        NumVec3 dustTint = _clusterScratch.Count > 0
            ? VoxelMaterialTable.GetDustTint(_clusterScratch[0].DominantMaterial)
            : new NumVec3(0.72f, 0.80f, 0.86f);
        SandboxServices.Instance?.ElementalFire?.SpawnDustPlume(
            worldPos,
            Mathf.Clamp(radius * 0.85f, 1.1f, 3.4f),
            Mathf.Clamp(0.45f + broken / 160f, 0.45f, 1.25f),
            new Color(dustTint.X, dustTint.Y, dustTint.Z, 1.0f));

        return broken + knocked;
    }

    public bool ApplyThrownBodyImpact(Vector3 worldPos, Vector3 impactNormal, float massKg, float impactSpeedMps)
    {
        if (IsRewindingNow() || impactSpeedMps < 5.5f || massKg < 12f)
            return false;

        // Kinetic slam energy -> localized punch radius & pressure (smashes glass & brick cleanly when hurling slabs!)
        float kineticJ = 0.5f * MathF.Min(massKg, 4500f) * impactSpeedMps * impactSpeedMps;
        float radius = Mathf.Clamp(0.45f + MathF.Pow(kineticJ / 2200f, 0.25f) * 0.55f, 0.55f, 2.35f);
        float pressureKpa = Mathf.Clamp(65f + MathF.Sqrt(kineticJ) * 1.65f, 95f, 410f);
        float impulse = Mathf.Clamp(impactSpeedMps * 0.48f, 3.5f, 11.5f);

        _clusterScratch.Clear();
        _brokenGlassScratch.Clear();
        int broken = VoxelDestructionSolver.ApplyBlast(
            World,
            ToNum(worldPos),
            radius,
            pressureKpa,
            impulse,
            _simTime,
            _clusterScratch,
            outBrokenGlassCoords: _brokenGlassScratch);

        if (_clusterScratch.Count > 0)
            SpawnIslandsFromClusters(_clusterScratch);

        if (_brokenGlassScratch.Count > 0)
        {
            Vector3 push = impactNormal.LengthSquared() > 1e-4f ? -impactNormal.Normalized() : Vector3.Down;
            QueueConnectedGlassCascade(_brokenGlassScratch, worldPos, push, Mathf.Clamp(impactSpeedMps * 0.45f, 3.5f, 8.2f));
        }

        if (broken > 0 || World.DirtyChunks.Count > 0)
        {
            _detachScratch.Clear();
            VoxelStructuralSolver.SolveConnectivity(World, World.DirtyChunks, _simTime, _detachScratch, recentVoidCenter: ToNum(worldPos));
            if (_detachScratch.Count > 0)
                SpawnIslandsFromClusters(_detachScratch);

            _pressureSolveRequested = true;
            RebuildDirtyChunks(12);
            OccupancyDirty = true;
            return true;
        }

        return false;
    }

    // =========================================================================
    // Dynamic Island Spawning, Secondary Fracture & Budget Enforcement
    // =========================================================================

    private VoxelIslandBody? SpawnIslandsFromClusters(
        List<DetachedVoxelCluster> clusters,
        Basis? inheritedBasis = null,
        int splitGeneration = 0)
    {
        if (clusters.Count == 0)
            return null;

        EnsureContainersInitialized();
        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
        IElementalFireEngine? fx = SandboxServices.Instance?.ElementalFire;
        VoxelIslandBody? firstSpawned = null;
        int dustBudgetRemaining = 96;

        // Hard per-blast spawn throttle: keep the largest, most impressive chunks as real physics bodies (<= 48 per burst)
        // and turn excess tiny crumbs directly into crisp material-tinted dust instead of spawning 400 laggy 1-voxel RigidBody3Ds!
        const int MaxClustersPerBurst = 48;
        if (clusters.Count > MaxClustersPerBurst)
        {
            clusters.Sort((a, b) => (b.Voxels?.Length ?? 0).CompareTo(a.Voxels?.Length ?? 0));
        }

        int spawnedThisBurst = 0;
        for (int i = 0; i < clusters.Count; i++)
        {
            DetachedVoxelCluster c = clusters[i];
            if (c.Voxels == null || c.Voxels.Length == 0)
                continue;

            if (spawnedThisBurst >= MaxClustersPerBurst)
            {
                if (fx != null && dustBudgetRemaining > 0 && !IsRewindingNow())
                {
                    NumVec3 tint = VoxelMaterialTable.GetDustTint(c.DominantMaterial);
                    Vector3 pos = ToGd(c.WorldOrigin);
                    fx.SpawnFractureDustParticles(pos, Vector3.Up, new Color(tint.X, tint.Y, tint.Z, 1f), 2, spreadRadius: 0.22f, speedScale: 0.95f);
                    dustBudgetRemaining -= 2;
                }
                continue;
            }

            if (c.IsWholeBrickUnit)
                WholeBricksPoppedCount++;
            if (c.FromInternalFracture)
                InternalBrickFracturesCount++;

            var island = new VoxelIslandBody();
            _islandsRoot.AddChild(island);

            int bodyId = _nextIslandBodyId++;
            island.Initialize(bodyId, c, _simTime, OnIslandHardImpact, inheritedBasis, splitGeneration);
            _islands.Add(island);
            firstSpawned ??= island;
            spawnedThisBurst++;

            rewind?.RegisterTrackedBody(bodyId, island, "voxel_island");

            // Slight, exact material-colored dust particles right along where the voxel / chunk broke off!
            if (fx != null && dustBudgetRemaining > 0 && !IsRewindingNow())
            {
                NumVec3 tint = VoxelMaterialTable.GetDustTint(c.DominantMaterial);
                var dustColor = new Color(tint.X, tint.Y, tint.Z, 1.0f);
                Vector3 breakNormal = c.InitialLinearVelocity.LengthSquared() > 0.04f
                    ? ToGd(NumVec3.Normalize(c.InitialLinearVelocity))
                    : Vector3.Up;

                int motesForChunk = c.Voxels.Length <= 4 ? 1 : (c.Voxels.Length <= 24 ? 2 : 4);
                motesForChunk = Math.Min(motesForChunk, dustBudgetRemaining);
                dustBudgetRemaining -= motesForChunk;

                VoxelCoord lc = c.Voxels[0].LocalCoord;
                Vector3 edgeWorld = ToGd(c.WorldOrigin + new NumVec3(lc.X, lc.Y, lc.Z) * VoxelConstants.VoxelSize);
                float spread = c.Voxels.Length <= 6 ? 0.14f : 0.28f;
                fx.SpawnFractureDustParticles(edgeWorld, breakNormal, dustColor, motesForChunk, spreadRadius: spread, speedScale: 0.90f);
            }
        }

        EnforceIslandSafetyCap();
        return firstSpawned;
    }

    private static void ApplySafeCentralImpulse(VoxelIslandBody island, Vector3 impulse)
    {
        if (!GodotObject.IsInstanceValid(island))
            return;

        if (island.IsSettledStaticFreeze)
            island.WakeFromSettledFreeze();
        if (island.Freeze)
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
        if (IsRewindingNow() || !GodotObject.IsInstanceValid(island))
            return;

        // Heavy fast-flung/falling voxel slab slamming into a static wall or window smashes it & ripples connected glass!
        if (impactSpeedMps >= 8.0f &&
            island.Mass >= 22.0f &&
            contactWorld.Y >= 0.30f &&
            TryFindStaticVoxelCoord(contactWorld, impactNormal, out _, out _))
        {
            ApplyThrownBodyImpact(contactWorld, impactNormal, island.Mass, impactSpeedMps);
        }

        if (!island.CanSecondarySplit || _hardSplitsThisTick >= 14)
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
                (island.Freeze && !island.IsSettledStaticFreeze) ||
                !island.IsInsideTree() ||
                island.AgeSec < 0.08f)
            {
                continue;
            }

            Vector3 islandPos = island.IsSettledStaticFreeze ? island.LastKnownWorldPos : island.GlobalPosition;
            Vector3 delta = islandPos - blastOrigin;
            float distSq = delta.LengthSquared();
            if (distSq > affectRadiusSq)
                continue;

            if (island.IsSettledStaticFreeze)
                island.WakeFromSettledFreeze();

            float dist = MathF.Sqrt(MathF.Max(0.04f, distSq));
            float falloff = MathF.Max(0f, 1.0f - dist / affectRadius);
            Vector3 dir = dist > 0.05f ? (delta / dist) : Vector3.Up;
            Vector3 pushDir = (dir + Vector3.Up * 0.42f).Normalized();

            float impulseMag = impulseStrength * falloff * falloff * MathF.Min(island.Mass, 180.0f) * 0.28f;
            ApplySafeCentralImpulse(island, pushDir * impulseMag);

            if (dist < radius * 1.10f &&
                island.AgeSec >= 0.18f &&
                island.CanSecondarySplit &&
                island.SplitGeneration < island.MaxAllowedSplitGeneration &&
                island.Voxels.Length >= VoxelIslandBody.HardImpactMinVoxels &&
                peakPressureKpa * falloff >= 115.0f &&
                _splitCandidateScratch.Count < 4)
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
                (island.Freeze && !island.IsSettledStaticFreeze) ||
                !island.IsInsideTree() ||
                island.AgeSec < 0.10f)
            {
                continue;
            }

            Vector3 pos = island.IsSettledStaticFreeze ? island.LastKnownWorldPos : island.GlobalPosition;
            Vector3 d = pos - footCenterWorld;
            if (MathF.Abs(d.X) <= expandX && MathF.Abs(d.Y) <= expandY && MathF.Abs(d.Z) <= expandZ)
            {
                if (island.IsSettledStaticFreeze)
                    island.WakeFromSettledFreeze();
                island.Sleeping = false;
                if (island.CanSecondarySplit &&
                    island.SplitGeneration < island.MaxAllowedSplitGeneration &&
                    island.Voxels.Length >= VoxelIslandBody.HardImpactMinVoxels &&
                    _splitCandidateScratch.Count < 4)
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

        // Pass 1: Immediately fade out & delete oldest small rubble (<= 24 voxels)
        for (int i = 0; i < _islands.Count && excess > 0; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) ||
                !island.IsActiveInWorld ||
                island.IsDrivableVehicle ||
                !island.IsTinyLooseRubble ||
                island.DissolvingToDust)
            {
                continue;
            }

            island.BeginDustDissolve(_simTime, forceAnySize: true);
            excess--;
        }

        // Pass 2: If still above cap (e.g., multiple buildings collapsed), fade out oldest non-vehicle rubble
        for (int i = 0; i < _islands.Count && excess > 0; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) ||
                !island.IsActiveInWorld ||
                island.IsDrivableVehicle ||
                island.DissolvingToDust ||
                island.AgeSec < 1.5f)
            {
                continue;
            }

            island.BeginDustDissolve(_simTime, forceAnySize: true);
            excess--;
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

    private ulong ComputeHeavyLoadSignature()
    {
        ulong hash = 0UL;
        for (int i = 0; i < _latestExternalLoads.Count; i++)
        {
            ExternalWeightLoad load = _latestExternalLoads[i];
            int qx = (int)MathF.Round(load.WorldCenter.X * 2.0f);
            int qy = (int)MathF.Round(load.WorldCenter.Y * 2.0f);
            int qz = (int)MathF.Round(load.WorldCenter.Z * 2.0f);
            int qf = (int)MathF.Round(load.WeightNewtons * 0.01f);
            ulong item = ((ulong)(uint)qx * 73856093UL) ^ ((ulong)(uint)qy * 19349663UL) ^ ((ulong)(uint)qz * 83492791UL) ^ ((ulong)(uint)qf * 2654435761UL);
            hash ^= item + 0x9E3779B97F4A7C15UL + (hash << 6) + (hash >> 2);
        }

        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) ||
                !island.IsActiveInWorld ||
                island.Mass < HeavyIslandLoadMinMassKg)
            {
                continue;
            }

            Vector3 pos = island.Sleeping ? island.LastKnownWorldPos : island.GlobalPosition;
            // Ground-cruising vehicles and low floor rubble NEVER load upper building roofs
            if (island.IsDrivableVehicle && pos.Y < 1.8f)
                continue;
            if (pos.Y < HeavyIslandLoadMinY)
                continue;
            if (!island.Sleeping && island.LinearVelocity.LengthSquared() >= 1.0f)
                continue;

            int qx = (int)MathF.Round(pos.X);
            int qy = (int)MathF.Round(pos.Y);
            int qz = (int)MathF.Round(pos.Z);
            ulong item = ((ulong)(uint)island.IslandBodyId * 2654435761UL) ^ ((ulong)(uint)qx * 73856093UL) ^ ((ulong)(uint)qy * 19349663UL) ^ ((ulong)(uint)qz * 83492791UL);
            hash ^= item + 0x9E3779B97F4A7C15UL + (hash << 6) + (hash >> 2);
        }
        return hash;
    }

    private void RunWeightAndPressureSolve()
    {
        _combinedLoadsScratch.Clear();
        for (int i = 0; i < _latestExternalLoads.Count; i++)
            _combinedLoadsScratch.Add(_latestExternalLoads[i]);

        // Also include heavy resting fallen slabs (>= 650 kg resting on roofs/floors above Y = 1.6m)
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) ||
                !island.IsActiveInWorld ||
                island.Mass < HeavyIslandLoadMinMassKg)
            {
                continue;
            }

            Vector3 pos = island.Sleeping ? island.LastKnownWorldPos : island.GlobalPosition;
            if (island.IsDrivableVehicle && pos.Y < 1.8f)
                continue;
            if (pos.Y < HeavyIslandLoadMinY)
                continue;
            if (!island.Sleeping && island.LinearVelocity.LengthSquared() >= 1.0f)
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
            out _,
            outMacroStressMap: _macroStressMap);

        if (_stressOverlayEnabled)
            MarkStressChangedChunksDirty();

        if (_detachScratch.Count > 0)
            SpawnIslandsFromClusters(_detachScratch);

        if (detachedVoxels > 0)
            OccupancyDirty = true;
    }

    private float SampleMacroStress(int mx, int my, int mz) =>
        _macroStressMap.TryGetValue(new VoxelCoord(mx, my, mz), out float ratio) ? ratio : 0f;

    private void MarkStressChangedChunksDirty()
    {
        foreach (KeyValuePair<VoxelCoord, float> kv in _macroStressMap)
        {
            int newBucket = Math.Clamp((int)MathF.Round(kv.Value * 15.0f), 0, 15);
            if (!_macroStressBuckets.TryGetValue(kv.Key, out int oldBucket) || oldBucket != newBucket)
            {
                _macroStressBuckets[kv.Key] = newBucket;
                ChunkCoord cc = new(kv.Key.X >> 2, kv.Key.Y >> 2, kv.Key.Z >> 2);
                if (World.TryGetChunk(cc, out VoxelChunk chunk) && chunk.SolidCount > 0)
                {
                    chunk.MarkDirty(mesh: true, collider: false);
                    World.DirtyChunks.Add(cc);
                }
            }
        }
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
        // Lazily split an intact single-mesh building ONLY when a chunk inside it actually needs modification!
        SplitIntactBatchForChunk(cc);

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

        VoxelMeshData meshData = VoxelGreedyMesher.BuildChunkMesh(
            World,
            cc,
            buildColliders: true,
            macroStressLookup: _stressOverlayEnabled ? SampleMacroStress : null);
        ArrayMesh? gdMesh = VoxelMeshBridge.BuildGodotMesh(meshData);

        if (!_chunkNodes.TryGetValue(cc, out ChunkNodeRecord? rec))
        {
            rec = CreateChunkNodeRecord(cc);
            _chunkNodes[cc] = rec;
        }

        rec.MeshNode.Mesh = gdMesh;
        rec.MeshNode.Visible = true;
        bool hasGeometry = gdMesh != null;
        rec.Body.Visible = hasGeometry;
        rec.Body.CollisionLayer = hasGeometry ? StructuralLayers.StaticStructure : 0u;
        rec.Body.CollisionMask = hasGeometry ? 0xFFFFFFFFu : 0u;

        VoxelMeshBridge.RebuildBoxColliders(rec.Body, meshData.ColliderBoxes, rec.ColliderPool);
        chunk.MarkClean();
    }

    private void ClearIntactBatches()
    {
        foreach (var kv in _intactBatches)
        {
            if (GodotObject.IsInstanceValid(kv.Value.BatchMesh))
                kv.Value.BatchMesh.QueueFree();
            List<ChunkCoord> list = kv.Value.Chunks;
            for (int i = 0; i < list.Count; i++)
            {
                if (_chunkNodes.TryGetValue(list[i], out ChunkNodeRecord? rec) && GodotObject.IsInstanceValid(rec.MeshNode))
                    rec.MeshNode.Visible = true;
            }
        }
        _intactBatches.Clear();
        _chunkToBatchId.Clear();
    }

    private void SplitIntactBatchForChunk(ChunkCoord cc)
    {
        if (!_chunkToBatchId.TryGetValue(cc, out int batchId))
            return;

        if (_intactBatches.TryGetValue(batchId, out var entry))
        {
            if (GodotObject.IsInstanceValid(entry.BatchMesh))
                entry.BatchMesh.QueueFree();

            List<ChunkCoord> list = entry.Chunks;
            for (int i = 0; i < list.Count; i++)
            {
                ChunkCoord member = list[i];
                _chunkToBatchId.Remove(member);
                if (_chunkNodes.TryGetValue(member, out ChunkNodeRecord? rec) && GodotObject.IsInstanceValid(rec.MeshNode))
                    rec.MeshNode.Visible = true;
            }
            _intactBatches.Remove(batchId);
        }
        else
        {
            _chunkToBatchId.Remove(cc);
        }
    }

    /// <summary>
    /// Merges every intact untouched building (and terrain sector) into ONE single MeshInstance3D draw call.
    /// Individual chunk meshes stay hidden (while StaticBody3D colliders stay active) until a chunk is
    /// damaged or edited, at which point only that building lazily splits back into per-chunk meshes!
    /// </summary>
    private void BatchIntactBuildings()
    {
        ClearIntactBatches();
        EnsureContainersInitialized();

        var groups = new Dictionary<int, List<ChunkCoord>>(16);
        foreach (KeyValuePair<ChunkCoord, ChunkNodeRecord> kv in _chunkNodes)
        {
            ChunkCoord cc = kv.Key;
            ChunkNodeRecord rec = kv.Value;
            if (!GodotObject.IsInstanceValid(rec.Body) || !rec.Body.Visible || rec.MeshNode.Mesh == null)
                continue;
            if (!World.TryGetChunk(cc, out VoxelChunk chunk) || chunk.SolidCount <= 0)
                continue;

            int batchKey = ResolveChunkBatchKey(cc, chunk);
            if (batchKey < 0)
                continue;

            if (!groups.TryGetValue(batchKey, out List<ChunkCoord>? list))
            {
                list = new List<ChunkCoord>(32);
                groups[batchKey] = list;
            }
            list.Add(cc);
        }

        var partsScratch = new List<(VoxelMeshData Data, Vector3 WorldOffset)>(64);
        foreach (KeyValuePair<int, List<ChunkCoord>> g in groups)
        {
            List<ChunkCoord> chunkList = g.Value;
            if (chunkList.Count < 2)
                continue;

            partsScratch.Clear();
            for (int i = 0; i < chunkList.Count; i++)
            {
                ChunkCoord cc = chunkList[i];
                VoxelMeshData md = VoxelGreedyMesher.BuildChunkMesh(
                    World,
                    cc,
                    buildColliders: false,
                    macroStressLookup: _stressOverlayEnabled ? SampleMacroStress : null);
                if (!md.HasOpaque && !md.HasGlass)
                    continue;
                Vector3 offset = new(cc.X * ChunkSizeMeters, cc.Y * ChunkSizeMeters, cc.Z * ChunkSizeMeters);
                partsScratch.Add((md, offset));
            }

            ArrayMesh? merged = VoxelMeshBridge.BuildMergedGodotMesh(partsScratch);
            if (merged == null)
                continue;

            var batchMeshNode = new MeshInstance3D
            {
                Name = $"IntactBatch_{g.Key}",
                Mesh = merged,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On
            };
            _chunksRoot.AddChild(batchMeshNode);

            _intactBatches[g.Key] = (batchMeshNode, chunkList);
            for (int i = 0; i < chunkList.Count; i++)
            {
                ChunkCoord cc = chunkList[i];
                _chunkToBatchId[cc] = g.Key;
                if (_chunkNodes.TryGetValue(cc, out ChunkNodeRecord? rec) && GodotObject.IsInstanceValid(rec.MeshNode))
                    rec.MeshNode.Visible = false;
            }
        }
    }

    private static int ResolveChunkBatchKey(ChunkCoord cc, VoxelChunk chunk)
    {
        byte firstId = 255;
        bool mixed = false;
        for (int i = 0; i < VoxelConstants.ChunkVolume; i++)
        {
            VoxelCell cell = chunk.Cells[i];
            if (cell.IsAir) continue;
            if (firstId == 255)
            {
                firstId = cell.BuildingId;
            }
            else if (cell.BuildingId != firstId)
            {
                mixed = true;
                break;
            }
        }

        if (firstId == 255)
            return -1;

        // If a chunk mixes two buildings (rare border chunk), leave it individual so splitting one building never touches another
        if (mixed)
            return -1;

        // Ground terrain chunks (buildingId == 0) batch into 4x4 chunk sectors (~8m x 8m)
        if (firstId == 0)
            return 1000 + ((cc.X >> 2) & 0x1F) * 32 + ((cc.Z >> 2) & 0x1F);

        // Intact building -> 1 single merged draw call for the entire building!
        return firstId;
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
        ClearIntactBatches();

        if (enabled)
        {
            _macroStressBuckets.Clear();
            RunWeightAndPressureSolve();
        }

        foreach (KeyValuePair<ChunkCoord, VoxelChunk> kv in World.Chunks)
        {
            if (kv.Value.SolidCount > 0)
            {
                kv.Value.MarkDirty(mesh: true, collider: false);
                World.DirtyChunks.Add(kv.Key);
            }
        }

        // Synchronously drain initial chunks so toggling Stress View (V) reveals the full heatmap instantly!
        RebuildDirtyChunks(maxBudget: enabled ? 256 : 64);
    }

    public void RefreshMaterialVisuals()
    {
        ClearIntactBatches();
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
        World.ActiveRavineVoid = default;
        _stampedVehicles.Clear();
        _nextVehicleBuildingId = 180;
        Fire.Clear();
        _pendingGlassRipples.Clear();
        _pendingExternalLoads.Clear();
        _latestExternalLoads.Clear();
        _combinedLoadsScratch.Clear();
        _macroStressMap.Clear();
        _macroStressBuckets.Clear();

        ClearIntactBatches();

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
        GlassCascadeShattersCount = 0;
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
            QualityTier.Low => 100,
            QualityTier.Medium => 140,
            QualityTier.High => 180,
            QualityTier.Ultra => 240,
            _ => 180
        };
        if (governorThrottled)
            _maxActiveIslands = Math.Max(90, (_maxActiveIslands * 3) / 4);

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
                (island.Freeze && !island.IsSettledStaticFreeze) ||
                !island.IsInsideTree() ||
                island.AgeSec < 0.08f)
            {
                continue;
            }

            Vector3 pos = island.IsSettledStaticFreeze ? island.LastKnownWorldPos : island.GlobalPosition;
            Vector3 delta = pos - worldPos;
            float distSq = delta.LengthSquared();
            if (distSq > radSq)
                continue;

            if (island.IsSettledStaticFreeze)
                island.WakeFromSettledFreeze();

            affected++;
            float dist = MathF.Sqrt(MathF.Max(0.04f, distSq));
            Vector3 pushDir = dist > 0.05f ? (delta / dist) : Vector3.Up;
            ApplySafeCentralImpulse(island, (pushDir + Vector3.Up * 0.3f).Normalized() * Mathf.Clamp(impulseForce * 1.2f, 4f, 65f));

            if (island.CanSecondarySplit &&
                (damage >= 45f || allowInstantPulverize) &&
                _splitCandidateScratch.Count < 4)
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

        if (island.IsSettledStaticFreeze)
            island.WakeFromSettledFreeze();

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

        // High-pressure water stream (Fire Hose / Flood deluge) shatters struck glass & ripples across connected panes!
        float speed = velocity.Length();
        if (speed >= 5.5f || strength >= 2.2f)
        {
            VoxelCoord centerVc = VoxelConstants.WorldToVoxel(ToNum(worldPos));
            _brokenGlassScratch.Clear();
            const int rVox = 4; // 0.50m scan around fluid impact point
            for (int dz = -rVox; dz <= rVox; dz++)
            {
                for (int dy = -rVox; dy <= rVox; dy++)
                {
                    for (int dx = -rVox; dx <= rVox; dx++)
                    {
                        VoxelCoord vc = new(centerVc.X + dx, centerVc.Y + dy, centerVc.Z + dz);
                        if (World.GetVoxel(vc).Material == VoxelMaterial.Glass)
                            _brokenGlassScratch.Add(vc);
                    }
                }
            }

            if (_brokenGlassScratch.Count > 0)
            {
                Vector3 pushDir = speed > 0.1f ? velocity / speed : Vector3.Down;
                QueueConnectedGlassCascade(_brokenGlassScratch, worldPos, pushDir, Mathf.Clamp(speed * 0.45f, 3.2f, 7.5f));
            }
        }

        float radSq = 2.4f * 2.4f;
        for (int i = 0; i < _islands.Count; i++)
        {
            VoxelIslandBody island = _islands[i];
            if (!GodotObject.IsInstanceValid(island) ||
                !island.IsActiveInWorld ||
                (island.Freeze && !island.IsSettledStaticFreeze) ||
                !island.IsInsideTree() ||
                island.AgeSec < 0.08f)
            {
                continue;
            }

            Vector3 pos = island.IsSettledStaticFreeze ? island.LastKnownWorldPos : island.GlobalPosition;
            if (pos.DistanceSquaredTo(worldPos) > radSq)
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
