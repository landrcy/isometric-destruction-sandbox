using System;
using System.Collections.Generic;
using System.Numerics;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Pure-C# material-authentic micro-voxel destruction, blast fracture, Metal Anvil kinetic
/// penetration, and falling-island impact sub-fracture solver.
/// Implements brick mortar-seam vs. mid-brick internal fracture, wood grain splitting, wide-radius
/// glass pane shattering, and 100% voxel conservation (zero parts ever vanish on impact).
/// </summary>
public static class VoxelDestructionSolver
{
    public const int MaxClustersPerBlast = 18;
    public const int MaxClustersPerAnvilStep = 10;
    public const int MaxSubClustersPerImpact = 4;

    private static readonly VoxelCoord[] SixNeighbors =
    {
        new(1, 0, 0), new(-1, 0, 0),
        new(0, 1, 0), new(0, -1, 0),
        new(0, 0, 1), new(0, 0, -1)
    };

    private readonly record struct BlastVoxelSample(VoxelCoord Coord, VoxelCell Cell, float PressureKpa, float DistanceMeters);

    /// <summary>
    /// Builds a physically exact <see cref="DetachedVoxelCluster"/> from a non-empty set of world-space
    /// voxels, computing exact volume/mass-weighted Center of Mass, <see cref="DetachedVoxelCluster.LocalComOffset"/>,
    /// <see cref="DetachedVoxelCluster.DominantMaterial"/>, and local-zeroed voxel coordinates.
    /// </summary>
    public static DetachedVoxelCluster BuildClusterFromVoxels(
        IReadOnlyList<(VoxelCoord WorldCoord, VoxelCell Cell)> worldVoxels,
        Vector3 initialLinearVelocity,
        Vector3 initialAngularVelocity,
        bool isWholeBrickUnit = false,
        bool fromInternalFracture = false)
    {
        int count = worldVoxels.Count;
        if (count == 0)
        {
            return new DetachedVoxelCluster
            {
                InitialLinearVelocity = initialLinearVelocity,
                InitialAngularVelocity = initialAngularVelocity,
                IsWholeBrickUnit = isWholeBrickUnit,
                FromInternalFracture = fromInternalFracture
            };
        }

        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;

        float totalMass = 0f;
        Vector3 weightedPosSum = Vector3.Zero;
        Span<float> materialMass = stackalloc float[32];

        for (int i = 0; i < count; i++)
        {
            (VoxelCoord c, VoxelCell cell) = worldVoxels[i];
            if (c.X < minX) minX = c.X;
            if (c.Y < minY) minY = c.Y;
            if (c.Z < minZ) minZ = c.Z;
            if (c.X > maxX) maxX = c.X;
            if (c.Y > maxY) maxY = c.Y;
            if (c.Z > maxZ) maxZ = c.Z;

            ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(cell.Material);
            float mass = MathF.Max(0.05f, props.VoxelMassKg);
            totalMass += mass;
            weightedPosSum += VoxelConstants.VoxelCenterToWorld(c) * mass;

            int matIdx = (int)cell.Material;
            if ((uint)matIdx < 32u)
            {
                materialMass[matIdx] += mass;
            }
        }

        VoxelCoord minCoord = new(minX, minY, minZ);
        VoxelCoord maxCoord = new(maxX, maxY, maxZ);
        Vector3 worldCom = totalMass > 1e-5f
            ? weightedPosSum / totalMass
            : VoxelConstants.VoxelCenterToWorld(minCoord);
        Vector3 localComOffset = worldCom - VoxelConstants.VoxelMinToWorld(minCoord);

        VoxelMaterial dominantMat = worldVoxels[0].Cell.Material;
        float bestMatMass = -1f;
        for (int m = 1; m < 32; m++)
        {
            if (materialMass[m] > bestMatMass)
            {
                bestMatMass = materialMass[m];
                dominantMat = (VoxelMaterial)m;
            }
        }

        var localVoxels = new (VoxelCoord LocalCoord, VoxelCell Cell)[count];
        for (int i = 0; i < count; i++)
        {
            (VoxelCoord c, VoxelCell cell) = worldVoxels[i];
            localVoxels[i] = (c - minCoord, cell);
        }

        return new DetachedVoxelCluster
        {
            MinCoord = minCoord,
            MaxCoord = maxCoord,
            WorldOrigin = worldCom,
            LocalComOffset = localComOffset,
            TotalMassKg = MathF.Max(0.05f, totalMass),
            InitialLinearVelocity = initialLinearVelocity,
            InitialAngularVelocity = initialAngularVelocity,
            DominantMaterial = dominantMat,
            IsWholeBrickUnit = isWholeBrickUnit,
            FromInternalFracture = fromInternalFracture,
            Voxels = localVoxels
        };
    }

    /// <summary>
    /// Applies a radial blast overpressure wave to <paramref name="world"/> with material-authentic
    /// brick mortar-seam detachment vs. mid-brick fracture, wood grain splitting, wider-radius glass
    /// pane shattering, and HP/stress damage on tough materials.
    /// Appends emitted solid rubble clusters to <paramref name="outClusters"/> (preserving 100% of broken voxels)
    /// and returns total voxels removed from the static grid.
    /// </summary>
    public static int ApplyBlast(
        VoxelWorldCore world,
        Vector3 worldOrigin,
        float radiusMeters,
        float peakPressureKpa,
        float impulseStrength,
        float simTime,
        List<DetachedVoxelCluster> outClusters,
        List<VoxelCoord>? outBrokenGlassCoords = null)
    {
        if (radiusMeters <= 0.01f || peakPressureKpa <= 0.01f || world.SolidVoxelCount <= 0)
        {
            return 0;
        }

        float glassRadius = radiusMeters * 1.45f;
        float solidScanRadius = radiusMeters * 1.08f;

        int minVx = Math.Max(VoxelConstants.MinVoxelX, (int)MathF.Floor((worldOrigin.X - glassRadius) * VoxelConstants.InvVoxelSize));
        int maxVx = Math.Min(VoxelConstants.MaxVoxelX, (int)MathF.Ceiling((worldOrigin.X + glassRadius) * VoxelConstants.InvVoxelSize));
        int minVy = Math.Max(VoxelConstants.MinVoxelY, (int)MathF.Floor((worldOrigin.Y - glassRadius) * VoxelConstants.InvVoxelSize));
        int maxVy = Math.Min(VoxelConstants.MaxVoxelY, (int)MathF.Ceiling((worldOrigin.Y + glassRadius) * VoxelConstants.InvVoxelSize));
        int minVz = Math.Max(VoxelConstants.MinVoxelZ, (int)MathF.Floor((worldOrigin.Z - glassRadius) * VoxelConstants.InvVoxelSize));
        int maxVz = Math.Min(VoxelConstants.MaxVoxelZ, (int)MathF.Ceiling((worldOrigin.Z + glassRadius) * VoxelConstants.InvVoxelSize));

        int minCx = minVx >> VoxelConstants.ChunkShift;
        int maxCx = maxVx >> VoxelConstants.ChunkShift;
        int minCy = minVy >> VoxelConstants.ChunkShift;
        int maxCy = maxVy >> VoxelConstants.ChunkShift;
        int minCz = minVz >> VoxelConstants.ChunkShift;
        int maxCz = maxVz >> VoxelConstants.ChunkShift;

        var internalFractureVoxels = new List<BlastVoxelSample>(256);
        var mortarUnitCandidates = new List<BlastVoxelSample>(256);
        var glassSeeds = new List<BlastVoxelSample>(64);
        var monolithicDetachVoxels = new List<BlastVoxelSample>(128);
        var partialDamageVoxels = new List<BlastVoxelSample>(256);

        // Pass 1: Chunk-accelerated pressure evaluation & failure-mode classification.
        for (int cz = minCz; cz <= maxCz; cz++)
        {
            for (int cy = minCy; cy <= maxCy; cy++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    var cc = new ChunkCoord(cx, cy, cz);
                    if (!world.TryGetChunk(cc, out VoxelChunk chunk) || chunk.SolidCount <= 0)
                    {
                        continue;
                    }

                    int baseX = cx << VoxelConstants.ChunkShift;
                    int baseY = cy << VoxelConstants.ChunkShift;
                    int baseZ = cz << VoxelConstants.ChunkShift;

                    int lxStart = Math.Max(0, minVx - baseX);
                    int lxEnd = Math.Min(VoxelConstants.ChunkMask, maxVx - baseX);
                    int lyStart = Math.Max(chunk.MinLocalY, minVy - baseY);
                    int lyEnd = Math.Min(chunk.MaxLocalY, maxVy - baseY);
                    int lzStart = Math.Max(0, minVz - baseZ);
                    int lzEnd = Math.Min(VoxelConstants.ChunkMask, maxVz - baseZ);

                    if (lyStart > lyEnd) continue;

                    VoxelCell[] cells = chunk.Cells;
                    for (int lz = lzStart; lz <= lzEnd; lz++)
                    {
                        int vz = baseZ + lz;
                        int zBase = lz << (VoxelConstants.ChunkShift * 2);

                        for (int ly = lyStart; ly <= lyEnd; ly++)
                        {
                            int vy = baseY + ly;
                            int yBase = zBase | (ly << VoxelConstants.ChunkShift);

                            for (int lx = lxStart; lx <= lxEnd; lx++)
                            {
                                VoxelCell cell = cells[yBase | lx];
                                if (!cell.IsSolid) continue;

                                var coord = new VoxelCoord(baseX + lx, vy, vz);
                                Vector3 center = VoxelConstants.VoxelCenterToWorld(coord);
                                float dist = Vector3.Distance(worldOrigin, center);

                                ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(cell.Material);
                                float noise = 1.0f + HashNoiseSigned(coord) * 0.16f;

                                if (cell.Material is VoxelMaterial.Glass or VoxelMaterial.CryoIce)
                                {
                                    if (dist > glassRadius) continue;
                                    float uGlass = dist / glassRadius;
                                    float falloffGlass = MathF.Max(0f, 1.0f - uGlass);
                                    float pGlass = peakPressureKpa * (falloffGlass * 0.55f + falloffGlass * falloffGlass * 0.45f) * noise;
                                    if (pGlass >= props.MortarSeamThresholdKpa)
                                    {
                                        glassSeeds.Add(new BlastVoxelSample(coord, cell, pGlass, dist));
                                    }
                                    continue;
                                }

                                if (dist > solidScanRadius) continue;

                                float u = dist / radiusMeters;
                                float falloff = MathF.Max(0f, 1.0f - u * 0.92f);
                                if (falloff <= 0f) continue;

                                float pressure = peakPressureKpa * (falloff * falloff * 0.65f + falloff * 0.35f) * noise;

                                // Pre-damaged voxels fracture at proportionally lower effective thresholds.
                                float hpScale = Math.Clamp(cell.Hp / 255.0f, 0.20f, 1.0f);
                                float effInternal = props.InternalFractureKpa * hpScale;
                                float effSeam = props.MortarSeamThresholdKpa * (0.45f + 0.55f * hpScale);

                                if (pressure >= effInternal)
                                {
                                    internalFractureVoxels.Add(new BlastVoxelSample(coord, cell, pressure, dist));
                                }
                                else if ((props.HasMortarUnitSeams || props.HasGrainUnitSeams) && cell.UnitId != 0 && pressure >= effSeam)
                                {
                                    mortarUnitCandidates.Add(new BlastVoxelSample(coord, cell, pressure, dist));
                                }
                                else if (pressure >= effSeam)
                                {
                                    monolithicDetachVoxels.Add(new BlastVoxelSample(coord, cell, pressure, dist));
                                }
                                else if (pressure >= props.MortarSeamThresholdKpa * 0.22f)
                                {
                                    partialDamageVoxels.Add(new BlastVoxelSample(coord, cell, pressure, dist));
                                }
                            }
                        }
                    }
                }
            }
        }

        // Pass 2: Execute removals with strict deduplication and 100% voxel conservation.
        var removedCoords = new HashSet<VoxelCoord>(
            internalFractureVoxels.Count + mortarUnitCandidates.Count * 6 + glassSeeds.Count * 8 + monolithicDetachVoxels.Count);
        var internallyFracturedUnits = new HashSet<(ushort UnitId, VoxelMaterial Mat)>();

        int initialClusterCount = outClusters.Count;
        int totalBroken = 0;

        // 2a. Internal mid-brick / heavy-core fractures FIRST so core bricks genuinely shatter mid-body.
        if (internalFractureVoxels.Count > 0)
        {
            var removedInternal = new List<(VoxelCoord Coord, VoxelCell Cell)>(internalFractureVoxels.Count);
            for (int i = 0; i < internalFractureVoxels.Count; i++)
            {
                BlastVoxelSample s = internalFractureVoxels[i];
                if (!removedCoords.Add(s.Coord)) continue;

                VoxelCell current = world.GetVoxel(s.Coord);
                if (!current.IsSolid) continue;

                if (current.UnitId != 0)
                {
                    internallyFracturedUnits.Add((current.UnitId, current.Material));
                }

                world.SetVoxel(s.Coord, VoxelCell.Air, recordMutation: true, simTime);
                removedInternal.Add((s.Coord, current));
                totalBroken++;
            }

            if (removedInternal.Count > 0)
            {
                int internalBudget = Math.Max(3, Math.Min(6, MaxClustersPerBlast / 3));
                EmitFragmentedBlastClusters(
                    removedInternal,
                    worldOrigin,
                    radiusMeters,
                    impulseStrength * 1.10f,
                    minFragSize: 16,
                    maxFragSize: 64,
                    clusterBudget: internalBudget,
                    fromInternalFracture: true,
                    outClusters);
            }
        }

        // 2b. Mortar-seam whole-brick & wood-plank unit detachments SECOND!
        if (mortarUnitCandidates.Count > 0)
        {
            // Sort closest-first so inner rim bricks get individual whole-brick bodies first.
            mortarUnitCandidates.Sort((a, b) => a.DistanceMeters.CompareTo(b.DistanceMeters));

            var visitedUnits = new HashSet<(ushort UnitId, VoxelMaterial Mat)>();
            var unitCoordScratch = new List<VoxelCoord>(64);
            var poppedUnits = new List<(List<(VoxelCoord Coord, VoxelCell Cell)> Voxels, bool IsWholeBrick, bool FromInternal)>(mortarUnitCandidates.Count);

            for (int i = 0; i < mortarUnitCandidates.Count; i++)
            {
                BlastVoxelSample s = mortarUnitCandidates[i];
                if (removedCoords.Contains(s.Coord)) continue;
                if (!visitedUnits.Add((s.Cell.UnitId, s.Cell.Material))) continue;

                int found = world.CollectUnitVoxels(s.Coord, unitCoordScratch, maxCount: 64);
                if (found <= 0) continue;

                var unitVoxels = new List<(VoxelCoord Coord, VoxelCell Cell)>(found);
                for (int uIdx = 0; uIdx < found; uIdx++)
                {
                    VoxelCoord uc = unitCoordScratch[uIdx];
                    if (!removedCoords.Add(uc)) continue;

                    VoxelCell uCell = world.GetVoxel(uc);
                    if (!uCell.IsSolid) continue;

                    world.SetVoxel(uc, VoxelCell.Air, recordMutation: true, simTime);
                    unitVoxels.Add((uc, uCell));
                    totalBroken++;
                }

                if (unitVoxels.Count == 0) continue;

                ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(s.Cell.Material);
                bool wasInternallySheared = internallyFracturedUnits.Contains((s.Cell.UnitId, s.Cell.Material));
                bool isWholeBrick = props.HasMortarUnitSeams && !wasInternallySheared;

                poppedUnits.Add((unitVoxels, isWholeBrick, wasInternallySheared));
            }

            if (poppedUnits.Count > 0)
            {
                int remainingBudget = Math.Max(4, Math.Min(9, MaxClustersPerBlast - (outClusters.Count - initialClusterCount) - 3));
                EmitUnitClustersWithStairStepCap(
                    poppedUnits,
                    worldOrigin,
                    radiusMeters,
                    impulseStrength,
                    remainingBudget,
                    outClusters);
            }
        }

        // 2c. Wide-radius Glass pane shattering THIRD!
        if (glassSeeds.Count > 0)
        {
            var removedGlass = new List<(VoxelCoord Coord, VoxelCell Cell)>(glassSeeds.Count * 8);
            var unitScratch = new List<VoxelCoord>(128);
            var visitedGlassUnits = new HashSet<ushort>();

            for (int i = 0; i < glassSeeds.Count; i++)
            {
                BlastVoxelSample s = glassSeeds[i];
                if (removedCoords.Contains(s.Coord)) continue;

                VoxelCell current = world.GetVoxel(s.Coord);
                if (current.Material != VoxelMaterial.Glass && current.Material != VoxelMaterial.CryoIce) continue;

                if (current.UnitId != 0)
                {
                    if (!visitedGlassUnits.Add(current.UnitId)) continue;
                    int found = world.CollectUnitVoxels(s.Coord, unitScratch, maxCount: 192);
                    for (int g = 0; g < found; g++)
                    {
                        VoxelCoord gc = unitScratch[g];
                        if (!removedCoords.Add(gc)) continue;
                        VoxelCell gCell = world.GetVoxel(gc);
                        if (!gCell.IsSolid) continue;
                        world.SetVoxel(gc, VoxelCell.Air, recordMutation: true, simTime);
                        removedGlass.Add((gc, gCell));
                        outBrokenGlassCoords?.Add(gc);
                        totalBroken++;
                    }
                }
                else
                {
                    // Flood-fill contiguous un-tagged glass or CryoIce patch up to 96 voxels.
                    CollectContiguousMaterial(world, s.Coord, current.Material, unitScratch, maxCount: 96);
                    for (int g = 0; g < unitScratch.Count; g++)
                    {
                        VoxelCoord gc = unitScratch[g];
                        if (!removedCoords.Add(gc)) continue;
                        VoxelCell gCell = world.GetVoxel(gc);
                        if (!gCell.IsSolid) continue;
                        world.SetVoxel(gc, VoxelCell.Air, recordMutation: true, simTime);
                        removedGlass.Add((gc, gCell));
                        outBrokenGlassCoords?.Add(gc);
                        totalBroken++;
                    }
                }
            }

            if (removedGlass.Count > 0)
            {
                int glassBudget = Math.Max(2, Math.Min(4, MaxClustersPerBlast - (outClusters.Count - initialClusterCount)));
                EmitFragmentedBlastClusters(
                    removedGlass,
                    worldOrigin,
                    glassRadius,
                    impulseStrength * 0.95f,
                    minFragSize: 10,
                    maxFragSize: 36,
                    clusterBudget: glassBudget,
                    fromInternalFracture: true,
                    outClusters);
            }
        }

        // 2d. Monolithic medium-pressure detachments + partial HP wear (promotes 0-HP voxels to detachments!).
        var monolithicRemoved = new List<(VoxelCoord Coord, VoxelCell Cell)>(monolithicDetachVoxels.Count + 32);

        for (int i = 0; i < monolithicDetachVoxels.Count; i++)
        {
            BlastVoxelSample s = monolithicDetachVoxels[i];
            if (!removedCoords.Add(s.Coord)) continue;

            VoxelCell current = world.GetVoxel(s.Coord);
            if (!current.IsSolid) continue;

            world.SetVoxel(s.Coord, VoxelCell.Air, recordMutation: true, simTime);
            monolithicRemoved.Add((s.Coord, current));
            totalBroken++;
        }

        for (int i = 0; i < partialDamageVoxels.Count; i++)
        {
            BlastVoxelSample s = partialDamageVoxels[i];
            if (removedCoords.Contains(s.Coord)) continue;

            VoxelCell current = world.GetVoxel(s.Coord);
            if (!current.IsSolid) continue;

            ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(current.Material);
            int hpLoss = (int)MathF.Round((s.PressureKpa / MathF.Max(1f, props.DurabilityHp)) * 180f);
            if (hpLoss <= 0) continue;

            int newHp = current.Hp - hpLoss;
            if (newHp <= 0)
            {
                if (removedCoords.Add(s.Coord))
                {
                    world.SetVoxel(s.Coord, VoxelCell.Air, recordMutation: true, simTime);
                    monolithicRemoved.Add((s.Coord, current));
                    totalBroken++;
                }
            }
            else
            {
                VoxelCell damaged = current;
                damaged.Hp = (byte)newHp;
                if (newHp < 140)
                {
                    damaged.IsStressed = true;
                }
                world.SetVoxel(s.Coord, damaged, recordMutation: true, simTime);
            }
        }

        if (monolithicRemoved.Count > 0)
        {
            int monoBudget = Math.Max(2, Math.Min(5, MaxClustersPerBlast - (outClusters.Count - initialClusterCount)));
            EmitFragmentedBlastClusters(
                monolithicRemoved,
                worldOrigin,
                radiusMeters,
                impulseStrength * 0.85f,
                minFragSize: 24,
                maxFragSize: 96,
                clusterBudget: monoBudget,
                fromInternalFracture: false,
                outClusters);
        }

        return totalBroken;
    }

    /// <summary>
    /// Simulates kinetic punch-through of a heavy falling Metal Anvil (or drop weight) against the voxel
    /// layer directly beneath its iron face plus a 1-voxel rim. Computes real kinetic energy
    /// <c>E = 0.5 * m * v^2</c> and contact pressure, pops whole rim bricks along mortar seams while
    /// fracturing core voxels directly under the iron face, subtracts real absorbed fracture work, and
    /// returns <c>true</c> if the anvil punched through to keep driving into the next floor below.
    /// </summary>
    public static bool ApplyAnvilPenetration(
        VoxelWorldCore world,
        Vector3 footCenterWorld,
        Vector3 halfExtentsMeters,
        float massKg,
        float downwardSpeedMps,
        float simTime,
        List<DetachedVoxelCluster> outClusters,
        out float remainingDownwardSpeedMps,
        out int voxelsBroken,
        List<VoxelCoord>? outBrokenGlassCoords = null)
    {
        voxelsBroken = 0;
        float speed = MathF.Max(0f, downwardSpeedMps);
        remainingDownwardSpeedMps = speed;

        if (massKg <= 0f || world.SolidVoxelCount <= 0)
        {
            return false;
        }

        float hx = MathF.Max(VoxelConstants.VoxelSize * 0.5f, halfExtentsMeters.X);
        float hz = MathF.Max(VoxelConstants.VoxelSize * 0.5f, halfExtentsMeters.Z);
        // Use the anvil's concentrated iron-face bearing area (not inflated by clearance margins) for impact pressure.
        float contactAreaM2 = Math.Clamp(4.0f * hx * hz, 0.0625f, 2.20f);

        float kineticEnergyJ = 0.5f * massKg * speed * speed;
        float weightN = massKg * 9.81f;
        // Impact pressure over a ~0.18m deceleration band plus static weight.
        float contactPressureKpa = ((weightN + kineticEnergyJ / 0.18f) / contactAreaM2) * 0.001f;

        float rim = VoxelConstants.VoxelSize;
        float scanHalfX = hx + rim;
        float scanHalfZ = hz + rim;

        int minVx = Math.Max(VoxelConstants.MinVoxelX, (int)MathF.Floor((footCenterWorld.X - scanHalfX) * VoxelConstants.InvVoxelSize));
        int maxVx = Math.Min(VoxelConstants.MaxVoxelX, (int)MathF.Floor((footCenterWorld.X + scanHalfX) * VoxelConstants.InvVoxelSize));
        int minVz = Math.Max(VoxelConstants.MinVoxelZ, (int)MathF.Floor((footCenterWorld.Z - scanHalfZ) * VoxelConstants.InvVoxelSize));
        int maxVz = Math.Min(VoxelConstants.MaxVoxelZ, (int)MathF.Floor((footCenterWorld.Z + scanHalfZ) * VoxelConstants.InvVoxelSize));

        // Straddle contact plane deeply enough on fast drops so 3-voxel reinforced concrete+rebar slabs punch cleanly through.
        float belowBandVoxels = speed >= 6.0f ? 2.55f : 1.50f;
        int minVy = Math.Max(VoxelConstants.MinVoxelY, (int)MathF.Floor((footCenterWorld.Y - VoxelConstants.VoxelSize * belowBandVoxels) * VoxelConstants.InvVoxelSize));
        int maxVy = Math.Min(VoxelConstants.MaxVoxelY, (int)MathF.Floor((footCenterWorld.Y + VoxelConstants.VoxelSize * 1.35f) * VoxelConstants.InvVoxelSize));

        var coreCandidates = new List<(VoxelCoord Coord, VoxelCell Cell)>(128);
        var rimCandidates = new List<(VoxelCoord Coord, VoxelCell Cell)>(96);

        // Scan top-to-bottom so the upper contacted surface absorbs fracture work first.
        for (int vy = maxVy; vy >= minVy; vy--)
        {
            for (int vz = minVz; vz <= maxVz; vz++)
            {
                for (int vx = minVx; vx <= maxVx; vx++)
                {
                    var coord = new VoxelCoord(vx, vy, vz);
                    VoxelCell cell = world.GetVoxel(coord);
                    if (!cell.IsSolid) continue;

                    Vector3 vc = VoxelConstants.VoxelCenterToWorld(coord);
                    bool inCore = MathF.Abs(vc.X - footCenterWorld.X) <= hx + 0.01f &&
                                  MathF.Abs(vc.Z - footCenterWorld.Z) <= hz + 0.01f;
                    if (inCore)
                    {
                        coreCandidates.Add((coord, cell));
                    }
                    else
                    {
                        rimCandidates.Add((coord, cell));
                    }
                }
            }
        }

        if (coreCandidates.Count == 0 && rimCandidates.Count == 0)
        {
            return false;
        }

        float remainingEnergyJ = kineticEnergyJ;
        var removedCoords = new HashSet<VoxelCoord>(coreCandidates.Count + rimCandidates.Count * 4);
        var fracturedCoreVoxels = new List<(VoxelCoord Coord, VoxelCell Cell)>(coreCandidates.Count);
        var fracturedUnits = new HashSet<(ushort UnitId, VoxelMaterial Mat)>();
        int unbreakableCoreCount = 0;

        float heavyMomentumFactor = massKg >= 5000f ? 0.62f : 1.0f;

        // 1. Core iron-face penetration: shatter directly under the anvil footprint!
        for (int i = 0; i < coreCandidates.Count; i++)
        {
            (VoxelCoord coord, VoxelCell cell) = coreCandidates[i];
            if (removedCoords.Contains(coord)) continue;

            ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(cell.Material);
            float hpScale = Math.Clamp(cell.Hp / 255.0f, 0.20f, 1.0f);
            float requiredPressureKpa = cell.Material == VoxelMaterial.Glass
                ? props.MortarSeamThresholdKpa
                : cell.Material == VoxelMaterial.RebarSteel
                    ? props.InternalFractureKpa * 0.58f * hpScale
                    : (props.HasMortarUnitSeams ? props.InternalFractureKpa * 0.85f : props.InternalFractureKpa * 0.88f) * hpScale;

            float workJ = props.DurabilityHp * 1.35f * heavyMomentumFactor * hpScale;

            if (contactPressureKpa >= requiredPressureKpa && remainingEnergyJ >= workJ)
            {
                removedCoords.Add(coord);
                if (cell.UnitId != 0)
                {
                    fracturedUnits.Add((cell.UnitId, cell.Material));
                }

                world.SetVoxel(coord, VoxelCell.Air, recordMutation: true, simTime);
                fracturedCoreVoxels.Add((coord, cell));
                if (cell.Material == VoxelMaterial.Glass)
                    outBrokenGlassCoords?.Add(coord);
                remainingEnergyJ -= workJ;
                voxelsBroken++;
            }
            else
            {
                unbreakableCoreCount++;
                // Still deal heavy crushing stress damage to arrested surface voxels.
                int dmg = (int)MathF.Round((contactPressureKpa / MathF.Max(1f, props.DurabilityHp)) * 85f);
                if (dmg > 0)
                {
                    int newHp = Math.Max(1, cell.Hp - dmg);
                    VoxelCell stressed = cell;
                    stressed.Hp = (byte)newHp;
                    if (newHp < 140) stressed.IsStressed = true;
                    world.SetVoxel(coord, stressed, recordMutation: true, simTime);
                }
            }
        }

        // 2. Rim mortar-seam / glass pop-out: pop WHOLE BRICKS around the anvil perimeter!
        var rimUnitsToEmit = new List<(List<(VoxelCoord Coord, VoxelCell Cell)> Voxels, bool IsWholeBrick, bool FromInternal)>(32);
        var visitedRimUnits = new HashSet<(ushort UnitId, VoxelMaterial Mat)>();
        var unitScratch = new List<VoxelCoord>(64);

        for (int i = 0; i < rimCandidates.Count; i++)
        {
            (VoxelCoord coord, VoxelCell cell) = rimCandidates[i];
            if (removedCoords.Contains(coord)) continue;

            ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(cell.Material);
            float rimPressureKpa = contactPressureKpa * 0.65f;
            if (rimPressureKpa < props.MortarSeamThresholdKpa) continue;

            if ((props.HasMortarUnitSeams || props.HasGrainUnitSeams) && cell.UnitId != 0)
            {
                if (!visitedRimUnits.Add((cell.UnitId, cell.Material))) continue;

                int found = world.CollectUnitVoxels(coord, unitScratch, maxCount: 64);
                if (found <= 0) continue;

                float unitWorkJ = props.DurabilityHp * 0.55f * MathF.Min(found, 8);
                if (remainingEnergyJ < unitWorkJ) continue;

                var unitVoxels = new List<(VoxelCoord Coord, VoxelCell Cell)>(found);
                for (int u = 0; u < found; u++)
                {
                    VoxelCoord uc = unitScratch[u];
                    if (!removedCoords.Add(uc)) continue;
                    VoxelCell uCell = world.GetVoxel(uc);
                    if (!uCell.IsSolid) continue;
                    world.SetVoxel(uc, VoxelCell.Air, recordMutation: true, simTime);
                    unitVoxels.Add((uc, uCell));
                    voxelsBroken++;
                }

                if (unitVoxels.Count > 0)
                {
                    remainingEnergyJ = MathF.Max(0f, remainingEnergyJ - unitWorkJ);
                    bool sheared = fracturedUnits.Contains((cell.UnitId, cell.Material));
                    rimUnitsToEmit.Add((unitVoxels, props.HasMortarUnitSeams && !sheared, sheared));
                }
            }
            else if (cell.Material == VoxelMaterial.Glass)
            {
                float workJ = props.DurabilityHp * 1.2f;
                if (remainingEnergyJ < workJ) continue;
                removedCoords.Add(coord);
                world.SetVoxel(coord, VoxelCell.Air, recordMutation: true, simTime);
                fracturedCoreVoxels.Add((coord, cell));
                outBrokenGlassCoords?.Add(coord);
                remainingEnergyJ = MathF.Max(0f, remainingEnergyJ - workJ);
                voxelsBroken++;
            }
        }

        // Emit fractured core chunks pushed downward & outward from the anvil face.
        int startClusters = outClusters.Count;
        if (fracturedCoreVoxels.Count > 0)
        {
            EmitAnvilSplashClusters(
                fracturedCoreVoxels,
                footCenterWorld,
                speed,
                clusterBudget: Math.Max(3, MaxClustersPerAnvilStep / 2),
                outClusters);
        }

        // Emit popped rim whole bricks / planks cleanly (grouped into cohesive slabs beyond the immediate rim)!
        if (rimUnitsToEmit.Count > 0)
        {
            int rimBudget = Math.Max(3, MaxClustersPerAnvilStep - (outClusters.Count - startClusters));
            EmitUnitClustersWithStairStepCap(
                rimUnitsToEmit,
                footCenterWorld + new Vector3(0f, 0.25f, 0f),
                MathF.Max(scanHalfX, scanHalfZ) * 1.5f,
                Math.Clamp(speed * 0.42f, 1.8f, 6.5f),
                rimBudget,
                outClusters);
        }

        remainingDownwardSpeedMps = remainingEnergyJ > 0f
            ? MathF.Sqrt(2.0f * remainingEnergyJ / massKg)
            : 0f;

        // Punched through if material broke, anvil retains downward momentum, and core is not blocked by solid steel/concrete.
        bool mostlyClearedCore = coreCandidates.Count == 0 ||
                                 unbreakableCoreCount <= Math.Max(1, coreCandidates.Count / 6);
        return voxelsBroken > 0 && remainingDownwardSpeedMps > 0.35f && mostlyClearedCore;
    }

    /// <summary>
    /// Evaluates impact stress when a falling dynamic <c>VoxelIslandBody</c> slams into the ground or
    /// another structure. If stress overcomes the dominant material's mortar-seam threshold, splits
    /// the island cleanly into 2..4 solid connected sub-clusters (preserving 100% of voxels!).
    /// Appends emitted sub-clusters to <paramref name="outSubClusters"/> and returns <c>true</c> if fractured.
    /// </summary>
    public static bool TryFractureDynamicIsland(
        ReadOnlySpan<(VoxelCoord LocalCoord, VoxelCell Cell)> voxels,
        Vector3 worldOrigin,
        Vector3 localComOffset,
        float totalMassKg,
        float impactSpeedMps,
        Vector3 impactNormal,
        List<DetachedVoxelCluster> outSubClusters)
    {
        if (voxels.Length <= 1 || impactSpeedMps <= 0.5f)
        {
            return false;
        }

        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        Span<float> matMass = stackalloc float[32];
        float computedMass = 0f;

        for (int i = 0; i < voxels.Length; i++)
        {
            VoxelCoord c = voxels[i].LocalCoord;
            if (c.X < minX) minX = c.X;
            if (c.Y < minY) minY = c.Y;
            if (c.Z < minZ) minZ = c.Z;
            if (c.X > maxX) maxX = c.X;
            if (c.Y > maxY) maxY = c.Y;
            if (c.Z > maxZ) maxZ = c.Z;

            ref readonly VoxelMaterialProps p = ref VoxelMaterialTable.Get(voxels[i].Cell.Material);
            float m = MathF.Max(0.05f, p.VoxelMassKg);
            computedMass += m;
            int idx = (int)voxels[i].Cell.Material;
            if ((uint)idx < 32u) matMass[idx] += m;
        }

        VoxelMaterial dominantMat = voxels[0].Cell.Material;
        float bestM = -1f;
        for (int m = 1; m < 32; m++)
        {
            if (matMass[m] > bestM)
            {
                bestM = matMass[m];
                dominantMat = (VoxelMaterial)m;
            }
        }

        ref readonly VoxelMaterialProps domProps = ref VoxelMaterialTable.Get(dominantMat);
        float mass = totalMassKg > 0.05f ? totalMassKg : MathF.Max(0.05f, computedMass);

        float sizeX = (maxX - minX + 1) * VoxelConstants.VoxelSize;
        float sizeY = (maxY - minY + 1) * VoxelConstants.VoxelSize;
        float sizeZ = (maxZ - minZ + 1) * VoxelConstants.VoxelSize;

        // Cross-section contact area estimated perpendicular to impact normal, adjusted for
        // actual solid fill so hollow room bays don't divide impact force by empty interior air.
        Vector3 nNorm = impactNormal.LengthSquared() > 1e-6f ? Vector3.Normalize(impactNormal) : Vector3.UnitY;
        float areaM2 = MathF.Abs(nNorm.Y) * (sizeX * sizeZ) +
                       MathF.Abs(nNorm.X) * (sizeY * sizeZ) +
                       MathF.Abs(nNorm.Z) * (sizeX * sizeY);
        float bboxVolM3 = MathF.Max(0.002f, sizeX * sizeY * sizeZ);
        float solidFill = Math.Clamp((voxels.Length * VoxelConstants.VoxelVolumeM3) / bboxVolM3, 0.14f, 1.0f);
        float effectiveAreaM2 = MathF.Max(VoxelConstants.VoxelFaceAreaM2, areaM2 * solidFill);
        // Wide multi-meter slabs strike uneven rubble/ground on edges & corners, concentrating load
        if (voxels.Length >= 180)
        {
            effectiveAreaM2 = MathF.Min(effectiveAreaM2, 1.35f + 0.15f * effectiveAreaM2);
        }

        // Stagnation stress + impulse momentum stress over ~40ms rigid impact duration.
        float stagnationKpa = 0.5f * domProps.DensityKgPerM3 * impactSpeedMps * impactSpeedMps * 0.001f;
        float momentumKpa = (mass * impactSpeedMps / (0.04f * effectiveAreaM2)) * 0.001f;
        float impactStressKpa = stagnationKpa + momentumKpa;

        if (impactStressKpa < domProps.MortarSeamThresholdKpa)
        {
            return false;
        }

        bool internalFracture = impactStressKpa >= domProps.InternalFractureKpa;
        Vector3 parentMinWorld = worldOrigin - localComOffset;

        // Build lookup map of all local voxels.
        var localMap = new Dictionary<VoxelCoord, VoxelCell>(voxels.Length);
        for (int i = 0; i < voxels.Length; i++)
        {
            localMap[voxels[i].LocalCoord] = voxels[i].Cell;
        }

        List<List<(VoxelCoord LocalCoord, VoxelCell Cell)>>? rawGroups = null;
        bool isWholeBrickSplit = false;

        // Mortar-seam / grain-seam splitting when below internal body fracture strength!
        if (!internalFracture && (domProps.HasMortarUnitSeams || domProps.HasGrainUnitSeams))
        {
            var unitGroups = new Dictionary<(ushort UnitId, VoxelMaterial Mat), List<(VoxelCoord, VoxelCell)>>();
            for (int i = 0; i < voxels.Length; i++)
            {
                (VoxelCoord lc, VoxelCell cell) = voxels[i];
                var key = (cell.UnitId, cell.Material);
                if (!unitGroups.TryGetValue(key, out var list))
                {
                    list = new List<(VoxelCoord, VoxelCell)>(8);
                    unitGroups[key] = list;
                }
                list.Add((lc, cell));
            }

            // A single indivisible brick/plank cannot split along mortar seams below InternalFractureKpa!
            if (unitGroups.Count <= 1)
            {
                return false;
            }

            isWholeBrickSplit = domProps.HasMortarUnitSeams;
            rawGroups = GroupUnitsIntoConnectedSubClusters(unitGroups, MaxSubClustersPerImpact);
        }

        // Internal mid-brick fracture (or monolithic Concrete/Glass/Stone/Steel impact split):
        // crack cleanly into 2..3 cohesive chunks for normal rubble, or up to 5 slabs for huge (>=240 vox) collapsing bays.
        if (rawGroups == null)
        {
            int partCap = voxels.Length >= 240 ? 5 : 3;
            int maxInternalParts = Math.Min(partCap, Math.Min(MaxSubClustersPerImpact, voxels.Length));
            int targetParts = Math.Clamp(
                2 + (int)((impactStressKpa - domProps.MortarSeamThresholdKpa) / MathF.Max(45f, domProps.MortarSeamThresholdKpa * 0.95f)),
                2,
                maxInternalParts);

            rawGroups = PartitionVoxelsVoronoiConnected(voxels, localMap, targetParts);
        }

        if (rawGroups.Count < 2)
        {
            return false;
        }

        for (int g = 0; g < rawGroups.Count; g++)
        {
            List<(VoxelCoord LocalCoord, VoxelCell Cell)> group = rawGroups[g];
            if (group.Count == 0) continue;

            DetachedVoxelCluster sub = BuildSubClusterInParentFrame(
                group,
                parentMinWorld,
                worldOrigin,
                impactSpeedMps,
                nNorm,
                isWholeBrickUnit: isWholeBrickSplit && !internalFracture,
                fromInternalFracture: internalFracture);

            outSubClusters.Add(sub);
        }

        return true;
    }

    /// <summary>
    /// Discovers all static <see cref="VoxelMaterial.Glass"/> voxels connected to <paramref name="seedOrigins"/>
    /// via 26-connected face/edge/corner contact AND thin 1-voxel glazing mullions (<see cref="VoxelMaterial.SheetMetal"/>
    /// or <see cref="VoxelMaterial.StructuralSteel"/> bars sandwiched directly between two glass panes),
    /// strictly stopping at solid concrete/brick/wood walls, columns, or floor slabs.
    /// Buckets discovered voxels by outward distance into 1..<paramref name="maxWaves"/> ordered ripple waves.
    /// </summary>
    public static int CollectConnectedGlassCascadeWaves(
        VoxelWorldCore world,
        ReadOnlySpan<VoxelCoord> seedOrigins,
        List<List<VoxelCoord>> outWaves,
        int maxVoxels = 1024,
        int maxWaves = 6)
    {
        outWaves.Clear();
        if (seedOrigins.IsEmpty || world.SolidVoxelCount <= 0 || maxVoxels <= 0)
            return 0;

        var queue = new Queue<(VoxelCoord Coord, int Dist)>(128);
        var visited = new HashSet<VoxelCoord>(256);
        var discovered = new List<(VoxelCoord Coord, int Dist)>(128);

        for (int i = 0; i < seedOrigins.Length; i++)
        {
            VoxelCoord seed = seedOrigins[i];
            VoxelMaterial sm = world.GetVoxel(seed).Material;
            if ((sm == VoxelMaterial.Glass || sm == VoxelMaterial.CryoIce) && visited.Add(seed))
            {
                queue.Enqueue((seed, 0));
            }

            // Expand 26-connected neighbors immediately around broken glass/cryo-ice seeds (already set to Air)
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0 && dz == 0) continue;
                        VoxelCoord n = new(seed.X + dx, seed.Y + dy, seed.Z + dz);
                        VoxelMaterial nm = world.GetVoxel(n).Material;
                        if ((nm == VoxelMaterial.Glass || nm == VoxelMaterial.CryoIce) && visited.Add(n))
                        {
                            queue.Enqueue((n, 1));
                        }
                    }
                }
            }

            // Thin 1-voxel glazing mullion / skylight bar hop directly from broken seed
            for (int d = 0; d < SixNeighbors.Length; d++)
            {
                VoxelCoord dir = SixNeighbors[d];
                VoxelCoord mid = seed + dir;
                VoxelMaterial midMat = world.GetVoxel(mid).Material;
                if (midMat is VoxelMaterial.SheetMetal or VoxelMaterial.StructuralSteel)
                {
                    VoxelCoord far = mid + dir;
                    VoxelMaterial fm = world.GetVoxel(far).Material;
                    if ((fm == VoxelMaterial.Glass || fm == VoxelMaterial.CryoIce) && visited.Add(far))
                    {
                        queue.Enqueue((far, 3));
                    }
                }
            }
        }

        int minDist = int.MaxValue;
        int maxDist = int.MinValue;

        while (queue.Count > 0 && discovered.Count < maxVoxels)
        {
            (VoxelCoord curr, int dist) = queue.Dequeue();
            discovered.Add((curr, dist));
            if (dist < minDist) minDist = dist;
            if (dist > maxDist) maxDist = dist;

            if (discovered.Count >= maxVoxels)
                break;

            // 26-connected directly touching glass/cryo-ice voxels
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0 && dz == 0) continue;
                        VoxelCoord next = new(curr.X + dx, curr.Y + dy, curr.Z + dz);
                        VoxelMaterial nm = world.GetVoxel(next).Material;
                        if (!visited.Contains(next) && (nm == VoxelMaterial.Glass || nm == VoxelMaterial.CryoIce))
                        {
                            visited.Add(next);
                            queue.Enqueue((next, dist + 1));
                        }
                    }
                }
            }

            // Jump across thin 1-voxel glazing mullions / skylight bars (never solid concrete/brick/wood walls!)
            for (int d = 0; d < SixNeighbors.Length; d++)
            {
                VoxelCoord dir = SixNeighbors[d];
                VoxelCoord mid = curr + dir;
                VoxelMaterial midMat = world.GetVoxel(mid).Material;
                if (midMat is VoxelMaterial.SheetMetal or VoxelMaterial.StructuralSteel)
                {
                    VoxelCoord far = mid + dir;
                    VoxelMaterial fm = world.GetVoxel(far).Material;
                    if (!visited.Contains(far) && (fm == VoxelMaterial.Glass || fm == VoxelMaterial.CryoIce))
                    {
                        visited.Add(far);
                        queue.Enqueue((far, dist + 3));
                    }
                }
            }
        }

        if (discovered.Count == 0)
            return 0;

        int span = Math.Max(0, maxDist - minDist);
        int waveCount = Math.Clamp((span / 4) + 1, 1, Math.Max(1, maxWaves));
        for (int w = 0; w < waveCount; w++)
        {
            outWaves.Add(new List<VoxelCoord>(Math.Max(8, discovered.Count / waveCount)));
        }

        for (int i = 0; i < discovered.Count; i++)
        {
            (VoxelCoord c, int d) = discovered[i];
            int bucket = span == 0
                ? 0
                : Math.Clamp(((d - minDist) * waveCount) / (span + 1), 0, waveCount - 1);
            outWaves[bucket].Add(c);
        }

        // Remove any empty buckets cleanly
        for (int w = outWaves.Count - 1; w >= 0; w--)
        {
            if (outWaves[w].Count == 0)
                outWaves.RemoveAt(w);
        }

        return discovered.Count;
    }

    /// <summary>
    /// Removes a single ripple wave of connected <see cref="VoxelMaterial.Glass"/> voxels from
    /// <paramref name="world"/> (with rewind logging) and emits crisp, mullion-free translucent glass shard clusters.
    /// Partitioned strictly by <see cref="VoxelCell.UnitId"/> so no shard ever straddles a static glazing bar.
    /// </summary>
    public static int ShatterGlassWave(
        VoxelWorldCore world,
        IReadOnlyList<VoxelCoord> waveCoords,
        Vector3 originWorld,
        Vector3 outwardDir,
        float impulseSpeed,
        float simTime,
        List<DetachedVoxelCluster> outClusters)
    {
        if (waveCoords.Count == 0)
            return 0;

        var removed = new List<(VoxelCoord Coord, VoxelCell Cell)>(waveCoords.Count);
        for (int i = 0; i < waveCoords.Count; i++)
        {
            VoxelCoord c = waveCoords[i];
            VoxelCell cell = world.GetVoxel(c);
            if (cell.Material != VoxelMaterial.Glass && cell.Material != VoxelMaterial.CryoIce)
                continue;

            world.SetVoxel(c, VoxelCell.Air, recordMutation: true, simTime);
            removed.Add((c, cell));
        }

        if (removed.Count == 0)
            return 0;

        Vector3 pushDir = outwardDir.LengthSquared() > 1e-4f
            ? Vector3.Normalize(outwardDir)
            : Vector3.UnitY;
        float speed = Math.Clamp(impulseSpeed, 3.2f, 10.5f);

        // Group strictly by UnitId (each glass pane between mullions has its own UnitId) so NO shard
        // ever spans across a static SheetMetal/StructuralSteel mullion bar and gets handcuffed in Jolt!
        var byPane = new Dictionary<ushort, List<(VoxelCoord Coord, VoxelCell Cell)>>(6);
        for (int i = 0; i < removed.Count; i++)
        {
            var item = removed[i];
            if (!byPane.TryGetValue(item.Cell.UnitId, out var paneList))
            {
                paneList = new List<(VoxelCoord, VoxelCell)>(24);
                byPane[item.Cell.UnitId] = paneList;
            }
            paneList.Add(item);
        }

        // Emit 1..3 compact shards per pane slice (capped cleanly at 8 total clusters per wave)
        int maxTotalShards = 8;
        int paneCount = Math.Max(1, byPane.Count);
        int perPaneCap = Math.Max(1, maxTotalShards / paneCount);

        foreach (var kvp in byPane)
        {
            List<(VoxelCoord Coord, VoxelCell Cell)> paneVoxels = kvp.Value;
            int shardCount = paneVoxels.Count >= 32
                ? Math.Min(perPaneCap, 3)
                : (paneVoxels.Count >= 14 ? Math.Min(perPaneCap, 2) : 1);

            if (shardCount <= 1)
            {
                EmitGlassShardCluster(paneVoxels, originWorld, pushDir, speed, outClusters);
                continue;
            }

            // Split pane slice cleanly along a deterministic diagonal projection so jagged glass facets burst apart!
            Vector3 splitAxis = DeterministicUnitVector(paneVoxels[0].Coord);
            var buckets = new List<(VoxelCoord Coord, VoxelCell Cell)>[shardCount];
            for (int b = 0; b < shardCount; b++)
                buckets[b] = new List<(VoxelCoord, VoxelCell)>(paneVoxels.Count / shardCount + 4);

            float minProj = float.MaxValue;
            float maxProj = float.MinValue;
            for (int i = 0; i < paneVoxels.Count; i++)
            {
                float p = Vector3.Dot(VoxelConstants.VoxelCenterToWorld(paneVoxels[i].Coord), splitAxis);
                if (p < minProj) minProj = p;
                if (p > maxProj) maxProj = p;
            }
            float span = MathF.Max(0.01f, maxProj - minProj);

            for (int i = 0; i < paneVoxels.Count; i++)
            {
                float p = Vector3.Dot(VoxelConstants.VoxelCenterToWorld(paneVoxels[i].Coord), splitAxis);
                int bIdx = Math.Clamp((int)(((p - minProj) / span) * shardCount), 0, shardCount - 1);
                buckets[bIdx].Add(paneVoxels[i]);
            }

            for (int b = 0; b < shardCount; b++)
            {
                if (buckets[b].Count > 0)
                    EmitGlassShardCluster(buckets[b], originWorld, pushDir, speed, outClusters);
            }
        }

        return removed.Count;
    }

    private static void EmitGlassShardCluster(
        List<(VoxelCoord Coord, VoxelCell Cell)> shardVoxels,
        Vector3 originWorld,
        Vector3 pushDir,
        float speed,
        List<DetachedVoxelCluster> outClusters)
    {
        Vector3 avgPos = Vector3.Zero;
        for (int i = 0; i < shardVoxels.Count; i++)
            avgPos += VoxelConstants.VoxelCenterToWorld(shardVoxels[i].Coord);
        avgPos /= shardVoxels.Count;

        Vector3 radial = avgPos - originWorld;
        radial = radial.LengthSquared() > 1e-4f ? Vector3.Normalize(radial) : pushDir;

        // Strongly bias outward perpendicular to the window frame so shards burst cleanly clear of mullions!
        uint h = HashUInt(shardVoxels[0].Coord);
        Vector3 jitter = DeterministicUnitVector(shardVoxels[0].Coord) * 0.22f;
        Vector3 launchDir = Vector3.Normalize(pushDir * 0.78f + radial * 0.26f + new Vector3(0f, 0.16f, 0f) + jitter);
        Vector3 linVel = launchDir * (speed * (0.85f + (h % 45u) * 0.01f));
        Vector3 angVel = DeterministicUnitVector(shardVoxels[^1].Coord) * Math.Clamp(speed * 1.25f, 3.8f, 11.5f);

        DetachedVoxelCluster raw = BuildClusterFromVoxels(
            shardVoxels, linVel, angVel, isWholeBrickUnit: false, fromInternalFracture: true);

        // Nudge 0.09m along pushDir so the dynamic shard clears the tight 1-voxel glazing groove cleanly
        outClusters.Add(new DetachedVoxelCluster
        {
            MinCoord = raw.MinCoord,
            MaxCoord = raw.MaxCoord,
            WorldOrigin = raw.WorldOrigin + pushDir * 0.09f,
            LocalComOffset = raw.LocalComOffset,
            TotalMassKg = raw.TotalMassKg,
            InitialLinearVelocity = raw.InitialLinearVelocity,
            InitialAngularVelocity = raw.InitialAngularVelocity,
            DominantMaterial = raw.DominantMaterial,
            IsWholeBrickUnit = raw.IsWholeBrickUnit,
            FromInternalFracture = raw.FromInternalFracture,
            Voxels = raw.Voxels
        });
    }

    /// <summary>
    /// Rips a cohesive structural voxel chunk straight out of an intact building for the Telekinetic God Hand,
    /// respecting mortar/plank seams and flagging any touched/shattered glass for connected glass rippling.
    /// </summary>
    public static int RipVoxelCluster(
        VoxelWorldCore world,
        VoxelCoord seedCoord,
        Vector3 pullImpulse,
        float radiusMeters,
        float simTime,
        List<DetachedVoxelCluster> outClusters,
        List<VoxelCoord>? outBrokenGlassCoords = null)
    {
        VoxelCell seedCell = world.GetVoxel(seedCoord);
        if (!seedCell.IsSolid)
            return 0;

        Vector3 seedWorld = VoxelConstants.VoxelCenterToWorld(seedCoord);
        float maxRad = Math.Clamp(radiusMeters, 0.45f, 1.65f);
        float maxRadSq = maxRad * maxRad;

        var collected = new List<(VoxelCoord Coord, VoxelCell Cell)>(128);
        var visited = new HashSet<VoxelCoord>(256);
        var queue = new Queue<VoxelCoord>(128);

        // Glass rips shatter an immediate initial patch (strictly within the struck pane) and trigger connected ripple!
        if (seedCell.Material == VoxelMaterial.Glass)
        {
            const int maxInitialGlass = 18;
            ushort seedUnitId = seedCell.UnitId;
            queue.Enqueue(seedCoord);
            visited.Add(seedCoord);

            while (queue.Count > 0 && collected.Count < maxInitialGlass)
            {
                VoxelCoord curr = queue.Dequeue();
                VoxelCell c = world.GetVoxel(curr);
                if (c.Material != VoxelMaterial.Glass) continue;
                collected.Add((curr, c));

                for (int d = 0; d < SixNeighbors.Length && collected.Count < maxInitialGlass; d++)
                {
                    VoxelCoord next = curr + SixNeighbors[d];
                    if (visited.Add(next))
                    {
                        VoxelCell nc = world.GetVoxel(next);
                        if (nc.Material == VoxelMaterial.Glass &&
                            (seedUnitId == 0 || nc.UnitId == seedUnitId) &&
                            Vector3.DistanceSquared(VoxelConstants.VoxelCenterToWorld(next), seedWorld) <= 0.48f * 0.48f)
                        {
                            queue.Enqueue(next);
                        }
                    }
                }
            }

            for (int i = 0; i < collected.Count; i++)
            {
                world.SetVoxel(collected[i].Coord, VoxelCell.Air, recordMutation: true, simTime);
                outBrokenGlassCoords?.Add(collected[i].Coord);
            }

            Vector3 dir = pullImpulse.LengthSquared() > 1e-4f ? Vector3.Normalize(pullImpulse) : Vector3.UnitY;
            EmitGlassShardCluster(collected, seedWorld, dir, Math.Clamp(pullImpulse.Length() * 0.45f, 4.5f, 9.5f), outClusters);
            return collected.Count;
        }

        // Solid masonry/concrete/wood/steel rip: grow a cohesive 6-connected chunk respecting brick/plank UnitIds!
        const int maxRipVoxels = 210;
        byte targetBuildingId = seedCell.BuildingId;
        var unitScratch = new List<VoxelCoord>(48);
        var addedUnits = new HashSet<(ushort UnitId, VoxelMaterial Mat)>();

        queue.Enqueue(seedCoord);
        visited.Add(seedCoord);

        while (queue.Count > 0 && collected.Count < maxRipVoxels)
        {
            VoxelCoord curr = queue.Dequeue();
            VoxelCell c = world.GetVoxel(curr);
            if (!c.IsSolid || c.Material == VoxelMaterial.Glass) continue;

            ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(c.Material);
            if ((props.HasMortarUnitSeams || props.HasGrainUnitSeams) && c.UnitId != 0 && addedUnits.Add((c.UnitId, c.Material)))
            {
                int found = world.CollectUnitVoxels(curr, unitScratch, maxCount: 32);
                for (int u = 0; u < found && collected.Count < maxRipVoxels; u++)
                {
                    VoxelCoord uc = unitScratch[u];
                    VoxelCell uCell = world.GetVoxel(uc);
                    if (!uCell.IsSolid || uCell.Material == VoxelMaterial.Glass) continue;
                    visited.Add(uc);
                    collected.Add((uc, uCell));
                    EnqueueRipNeighbors(world, uc, seedWorld, maxRadSq, targetBuildingId, visited, queue, outBrokenGlassCoords);
                }
            }
            else if (c.UnitId == 0 || !props.HasMortarUnitSeams && !props.HasGrainUnitSeams)
            {
                collected.Add((curr, c));
                EnqueueRipNeighbors(world, curr, seedWorld, maxRadSq, targetBuildingId, visited, queue, outBrokenGlassCoords);
            }
        }

        if (collected.Count == 0)
            return 0;

        // Deduplicate & remove ripped voxels cleanly with rewind mutation logging
        var uniqueRemoved = new List<(VoxelCoord Coord, VoxelCell Cell)>(collected.Count);
        var removedSet = new HashSet<VoxelCoord>(collected.Count);
        for (int i = 0; i < collected.Count; i++)
        {
            VoxelCoord rc = collected[i].Coord;
            if (!removedSet.Add(rc)) continue;
            VoxelCell cur = world.GetVoxel(rc);
            if (!cur.IsSolid) continue;
            world.SetVoxel(rc, VoxelCell.Air, recordMutation: true, simTime);
            uniqueRemoved.Add((rc, cur));
        }

        if (uniqueRemoved.Count == 0)
            return 0;

        Vector3 pullDir = pullImpulse.LengthSquared() > 1e-4f ? Vector3.Normalize(pullImpulse) : Vector3.UnitY;
        float tearSpeed = Math.Clamp(pullImpulse.Length() * 0.14f, 1.8f, 6.2f);
        Vector3 linVel = pullDir * tearSpeed + new Vector3(0f, 1.25f, 0f);
        Vector3 angVel = DeterministicUnitVector(seedCoord) * 1.4f;

        outClusters.Add(BuildClusterFromVoxels(
            uniqueRemoved,
            linVel,
            angVel,
            isWholeBrickUnit: addedUnits.Count == 1 && uniqueRemoved.Count <= 16,
            fromInternalFracture: false));

        return uniqueRemoved.Count;
    }

    private static void EnqueueRipNeighbors(
        VoxelWorldCore world,
        VoxelCoord curr,
        Vector3 seedWorld,
        float maxRadSq,
        byte targetBuildingId,
        HashSet<VoxelCoord> visited,
        Queue<VoxelCoord> queue,
        List<VoxelCoord>? outBrokenGlassCoords)
    {
        for (int d = 0; d < SixNeighbors.Length; d++)
        {
            VoxelCoord next = curr + SixNeighbors[d];
            VoxelCell nc = world.GetVoxel(next);
            if (!nc.IsSolid) continue;

            if (nc.Material == VoxelMaterial.Glass)
            {
                // Tearing away a mullion/frame right next to a glass pane shatters the connected window!
                outBrokenGlassCoords?.Add(next);
                continue;
            }

            if (targetBuildingId != 0 && nc.BuildingId != targetBuildingId)
                continue;

            if (Vector3.DistanceSquared(VoxelConstants.VoxelCenterToWorld(next), seedWorld) > maxRadSq)
                continue;

            if (visited.Add(next))
                queue.Enqueue(next);
        }
    }

    private static DetachedVoxelCluster BuildSubClusterInParentFrame(
        List<(VoxelCoord LocalCoord, VoxelCell Cell)> group,
        Vector3 parentMinWorld,
        Vector3 parentComWorld,
        float impactSpeedMps,
        Vector3 impactNormal,
        bool isWholeBrickUnit,
        bool fromInternalFracture)
    {
        int count = group.Count;
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;

        float totalMass = 0f;
        Vector3 weightedLocalMeters = Vector3.Zero;
        Span<float> matMass = stackalloc float[32];

        for (int i = 0; i < count; i++)
        {
            (VoxelCoord lc, VoxelCell cell) = group[i];
            if (lc.X < minX) minX = lc.X;
            if (lc.Y < minY) minY = lc.Y;
            if (lc.Z < minZ) minZ = lc.Z;
            if (lc.X > maxX) maxX = lc.X;
            if (lc.Y > maxY) maxY = lc.Y;
            if (lc.Z > maxZ) maxZ = lc.Z;

            ref readonly VoxelMaterialProps p = ref VoxelMaterialTable.Get(cell.Material);
            float m = MathF.Max(0.05f, p.VoxelMassKg);
            totalMass += m;
            weightedLocalMeters += VoxelConstants.VoxelCenterToWorld(lc) * m;
            int idx = (int)cell.Material;
            if ((uint)idx < 32u) matMass[idx] += m;
        }

        VoxelCoord subMin = new(minX, minY, minZ);
        VoxelCoord subMax = new(maxX, maxY, maxZ);
        Vector3 subComLocalMeters = totalMass > 1e-5f
            ? weightedLocalMeters / totalMass
            : VoxelConstants.VoxelCenterToWorld(subMin);

        Vector3 subWorldOrigin = parentMinWorld + subComLocalMeters;
        Vector3 subLocalComOffset = subComLocalMeters - VoxelConstants.VoxelMinToWorld(subMin);

        VoxelMaterial dominantMat = group[0].Cell.Material;
        float bestM = -1f;
        for (int m = 1; m < 32; m++)
        {
            if (matMass[m] > bestM)
            {
                bestM = matMass[m];
                dominantMat = (VoxelMaterial)m;
            }
        }

        var rebased = new (VoxelCoord LocalCoord, VoxelCell Cell)[count];
        for (int i = 0; i < count; i++)
        {
            rebased[i] = (group[i].LocalCoord - subMin, group[i].Cell);
        }

        // Gentle cohesive tangential separation + low rebound so fractured halves settle together in a pile.
        Vector3 radial = subWorldOrigin - parentComWorld;
        Vector3 tangent = radial - impactNormal * Vector3.Dot(radial, impactNormal);
        if (tangent.LengthSquared() < 1e-5f)
        {
            tangent = DeterministicUnitVector(subMin);
            tangent -= impactNormal * Vector3.Dot(tangent, impactNormal);
        }
        if (tangent.LengthSquared() > 1e-6f)
        {
            tangent = Vector3.Normalize(tangent);
        }

        float scatterSpeed = Math.Clamp(impactSpeedMps * 0.20f, 0.5f, 4.5f);
        float bounceSpeed = Math.Clamp(impactSpeedMps * 0.10f, 0.2f, 1.8f);
        Vector3 linVel = tangent * scatterSpeed + impactNormal * bounceSpeed;

        Vector3 spinAxis = Vector3.Cross(impactNormal, tangent);
        if (spinAxis.LengthSquared() < 1e-5f) spinAxis = DeterministicUnitVector(subMax);
        else spinAxis = Vector3.Normalize(spinAxis);
        float spinMag = Math.Clamp(impactSpeedMps * 0.30f / MathF.Pow(MathF.Max(totalMass, 0.5f), 0.28f), 0.6f, 5.5f);

        return new DetachedVoxelCluster
        {
            MinCoord = subMin,
            MaxCoord = subMax,
            WorldOrigin = subWorldOrigin,
            LocalComOffset = subLocalComOffset,
            TotalMassKg = MathF.Max(0.05f, totalMass),
            InitialLinearVelocity = linVel,
            InitialAngularVelocity = spinAxis * spinMag,
            DominantMaterial = dominantMat,
            IsWholeBrickUnit = isWholeBrickUnit,
            FromInternalFracture = fromInternalFracture,
            Voxels = rebased
        };
    }

    private static List<List<(VoxelCoord LocalCoord, VoxelCell Cell)>> GroupUnitsIntoConnectedSubClusters(
        Dictionary<(ushort UnitId, VoxelMaterial Mat), List<(VoxelCoord LocalCoord, VoxelCell Cell)>> unitGroups,
        int maxClusters)
    {
        var allUnits = new List<List<(VoxelCoord LocalCoord, VoxelCell Cell)>>(unitGroups.Count);
        foreach (var list in unitGroups.Values)
        {
            allUnits.Add(list);
        }

        if (allUnits.Count <= maxClusters)
        {
            return SplitIntoConnectedComponents(allUnits);
        }

        // Merge spatially adjacent units into <= maxClusters balanced multi-brick clusters.
        var centroids = new Vector3[allUnits.Count];
        for (int i = 0; i < allUnits.Count; i++)
        {
            Vector3 sum = Vector3.Zero;
            var u = allUnits[i];
            for (int j = 0; j < u.Count; j++)
            {
                sum += new Vector3(u[j].LocalCoord.X, u[j].LocalCoord.Y, u[j].LocalCoord.Z);
            }
            centroids[i] = sum / u.Count;
        }

        int k = Math.Min(maxClusters, allUnits.Count);
        var seedIndices = PickFarthestPointSeeds(centroids, k);
        var buckets = new List<(VoxelCoord LocalCoord, VoxelCell Cell)>[k];
        for (int i = 0; i < k; i++) buckets[i] = new List<(VoxelCoord, VoxelCell)>(16);

        for (int i = 0; i < allUnits.Count; i++)
        {
            int bestSeed = 0;
            float bestDistSq = float.MaxValue;
            for (int s = 0; s < k; s++)
            {
                float dSq = Vector3.DistanceSquared(centroids[i], centroids[seedIndices[s]]);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestSeed = s;
                }
            }
            buckets[bestSeed].AddRange(allUnits[i]);
        }

        var result = new List<List<(VoxelCoord LocalCoord, VoxelCell Cell)>>(k);
        for (int i = 0; i < k; i++)
        {
            if (buckets[i].Count > 0) result.Add(buckets[i]);
        }
        return result;
    }

    private static List<List<(VoxelCoord LocalCoord, VoxelCell Cell)>> SplitIntoConnectedComponents(
        List<List<(VoxelCoord LocalCoord, VoxelCell Cell)>> groups)
    {
        var output = new List<List<(VoxelCoord LocalCoord, VoxelCell Cell)>>(groups.Count);
        var queue = new Queue<VoxelCoord>(32);

        for (int g = 0; g < groups.Count; g++)
        {
            var list = groups[g];
            if (list.Count <= 1)
            {
                if (list.Count == 1) output.Add(list);
                continue;
            }

            var remaining = new Dictionary<VoxelCoord, VoxelCell>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                remaining[list[i].LocalCoord] = list[i].Cell;
            }

            for (int i = 0; i < list.Count; i++)
            {
                VoxelCoord seed = list[i].LocalCoord;
                if (!remaining.Remove(seed, out VoxelCell seedCell)) continue;

                var comp = new List<(VoxelCoord, VoxelCell)>(list.Count) { (seed, seedCell) };
                queue.Clear();
                queue.Enqueue(seed);

                while (queue.Count > 0)
                {
                    VoxelCoord curr = queue.Dequeue();
                    for (int n = 0; n < SixNeighbors.Length; n++)
                    {
                        VoxelCoord next = curr + SixNeighbors[n];
                        if (remaining.Remove(next, out VoxelCell nCell))
                        {
                            comp.Add((next, nCell));
                            queue.Enqueue(next);
                        }
                    }
                }

                output.Add(comp);
            }
        }

        return output;
    }

    private static List<List<(VoxelCoord LocalCoord, VoxelCell Cell)>> PartitionVoxelsVoronoiConnected(
        ReadOnlySpan<(VoxelCoord LocalCoord, VoxelCell Cell)> voxels,
        Dictionary<VoxelCoord, VoxelCell> localMap,
        int targetParts)
    {
        int n = voxels.Length;
        int k = Math.Clamp(targetParts, 2, Math.Min(MaxSubClustersPerImpact, n));

        var positions = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            VoxelCoord c = voxels[i].LocalCoord;
            positions[i] = new Vector3(c.X, c.Y, c.Z);
        }

        int[] seedIdx = PickFarthestPointSeeds(positions, k);
        var owner = new Dictionary<VoxelCoord, int>(n);
        var queues = new Queue<VoxelCoord>[k];
        var parts = new List<(VoxelCoord LocalCoord, VoxelCell Cell)>[k];

        for (int s = 0; s < k; s++)
        {
            queues[s] = new Queue<VoxelCoord>(Math.Max(4, n / k));
            parts[s] = new List<(VoxelCoord, VoxelCell)>(Math.Max(4, n / k));
            VoxelCoord sc = voxels[seedIdx[s]].LocalCoord;
            if (owner.TryAdd(sc, s))
            {
                queues[s].Enqueue(sc);
                parts[s].Add(voxels[seedIdx[s]]);
            }
        }

        // Round-robin multi-source 6-neighbor BFS guarantees each region is connected!
        bool progressed = true;
        while (progressed)
        {
            progressed = false;
            for (int s = 0; s < k; s++)
            {
                if (queues[s].Count == 0) continue;
                progressed = true;
                VoxelCoord curr = queues[s].Dequeue();

                for (int d = 0; d < SixNeighbors.Length; d++)
                {
                    VoxelCoord next = curr + SixNeighbors[d];
                    if (localMap.TryGetValue(next, out VoxelCell nCell) && owner.TryAdd(next, s))
                    {
                        queues[s].Enqueue(next);
                        parts[s].Add((next, nCell));
                    }
                }
            }
        }

        // Any disconnected island pockets not reached from seeds are cleanly assigned to nearest part.
        if (owner.Count < n)
        {
            for (int i = 0; i < n; i++)
            {
                VoxelCoord c = voxels[i].LocalCoord;
                if (owner.ContainsKey(c)) continue;

                int bestPart = 0;
                float bestDistSq = float.MaxValue;
                for (int s = 0; s < k; s++)
                {
                    float dSq = Vector3.DistanceSquared(positions[i], positions[seedIdx[s]]);
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        bestPart = s;
                    }
                }
                owner[c] = bestPart;
                parts[bestPart].Add(voxels[i]);
            }
        }

        var result = new List<List<(VoxelCoord LocalCoord, VoxelCell Cell)>>(k);
        for (int s = 0; s < k; s++)
        {
            if (parts[s].Count > 0) result.Add(parts[s]);
        }
        return result;
    }

    private static int[] PickFarthestPointSeeds(Vector3[] points, int k)
    {
        int n = points.Length;
        var seeds = new int[k];
        var minDistSq = new float[n];
        Array.Fill(minDistSq, float.MaxValue);

        // Deterministic first seed: point farthest from centroid.
        Vector3 mean = Vector3.Zero;
        for (int i = 0; i < n; i++) mean += points[i];
        mean /= Math.Max(1, n);

        int first = 0;
        float bestFirst = -1f;
        for (int i = 0; i < n; i++)
        {
            float d = Vector3.DistanceSquared(points[i], mean);
            if (d > bestFirst)
            {
                bestFirst = d;
                first = i;
            }
        }

        seeds[0] = first;
        for (int s = 1; s < k; s++)
        {
            Vector3 prev = points[seeds[s - 1]];
            int farthest = 0;
            float bestD = -1f;

            for (int i = 0; i < n; i++)
            {
                float d = Vector3.DistanceSquared(points[i], prev);
                if (d < minDistSq[i]) minDistSq[i] = d;
                if (minDistSq[i] > bestD)
                {
                    bestD = minDistSq[i];
                    farthest = i;
                }
            }
            seeds[s] = farthest;
        }

        return seeds;
    }

    private static void EmitUnitClustersWithStairStepCap(
        List<(List<(VoxelCoord Coord, VoxelCell Cell)> Voxels, bool IsWholeBrick, bool FromInternal)> units,
        Vector3 blastOrigin,
        float radiusMeters,
        float impulseStrength,
        int budget,
        List<DetachedVoxelCluster> outClusters)
    {
        int count = units.Count;
        if (count == 0) return;

        int safeBudget = Math.Max(1, budget);
        if (count <= 4)
        {
            for (int i = 0; i < count; i++)
            {
                var u = units[i];
                EmitSingleBlastCluster(u.Voxels, blastOrigin, radiusMeters, impulseStrength, u.IsWholeBrick, u.FromInternal, outClusters);
            }
            return;
        }

        // Pop only 3-4 innermost rim bricks individually so mortar-seam whole bricks are unmistakable,
        // while keeping the remaining outer masonry/timber bonded together in cohesive 6-neighbor-connected chunks!
        int individualCount = Math.Min(count, Math.Min(4, Math.Max(1, safeBudget / 3)));
        for (int i = 0; i < individualCount && i < count; i++)
        {
            var u = units[i];
            EmitSingleBlastCluster(u.Voxels, blastOrigin, radiusMeters, impulseStrength, u.IsWholeBrick, u.FromInternal, outClusters);
        }

        int remainingUnits = count - individualCount;
        if (remainingUnits <= 0) return;

        int remainingSlots = Math.Max(1, safeBudget - individualCount);
        int groupSize = Math.Max(4, (remainingUnits + remainingSlots - 1) / remainingSlots);

        // Index remaining units by voxel coordinate for 6-neighbor stair-step adjacency grouping.
        var coordToUnit = new Dictionary<VoxelCoord, int>(remainingUnits * 6);
        for (int idx = individualCount; idx < count; idx++)
        {
            var vox = units[idx].Voxels;
            for (int v = 0; v < vox.Count; v++)
            {
                coordToUnit[vox[v].Coord] = idx;
            }
        }

        var consumed = new bool[count];
        var mergedVoxels = new List<(VoxelCoord Coord, VoxelCell Cell)>(64);
        var queue = new Queue<int>(16);

        for (int start = individualCount; start < count; start++)
        {
            if (consumed[start]) continue;

            mergedVoxels.Clear();
            queue.Clear();
            consumed[start] = true;
            queue.Enqueue(start);

            bool allWhole = true;
            bool anyInternal = false;
            int mergedCount = 0;

            while (queue.Count > 0 && mergedCount < groupSize)
            {
                int uIdx = queue.Dequeue();
                var entry = units[uIdx];
                mergedVoxels.AddRange(entry.Voxels);
                allWhole &= entry.IsWholeBrick;
                anyInternal |= entry.FromInternal;
                mergedCount++;

                if (mergedCount >= groupSize) break;

                for (int v = 0; v < entry.Voxels.Count && mergedCount + queue.Count < groupSize; v++)
                {
                    VoxelCoord c = entry.Voxels[v].Coord;
                    for (int d = 0; d < SixNeighbors.Length; d++)
                    {
                        if (coordToUnit.TryGetValue(c + SixNeighbors[d], out int nUnit) && !consumed[nUnit])
                        {
                            consumed[nUnit] = true;
                            queue.Enqueue(nUnit);
                            if (mergedCount + queue.Count >= groupSize) break;
                        }
                    }
                }
            }

            EmitSingleBlastCluster(mergedVoxels, blastOrigin, radiusMeters, impulseStrength * 0.86f, allWhole, anyInternal, outClusters);
        }
    }

    private static void EmitFragmentedBlastClusters(
        List<(VoxelCoord Coord, VoxelCell Cell)> voxels,
        Vector3 blastOrigin,
        float radiusMeters,
        float impulseStrength,
        int minFragSize,
        int maxFragSize,
        int clusterBudget,
        bool fromInternalFracture,
        List<DetachedVoxelCluster> outClusters)
    {
        int total = voxels.Count;
        if (total == 0) return;

        int budget = Math.Max(1, clusterBudget);
        var pool = new Dictionary<VoxelCoord, VoxelCell>(total);
        for (int i = 0; i < total; i++)
        {
            pool[voxels[i].Coord] = voxels[i].Cell;
        }

        var frag = new List<(VoxelCoord Coord, VoxelCell Cell)>(64);
        var queue = new Queue<VoxelCoord>(64);
        int emitted = 0;

        for (int i = 0; i < total; i++)
        {
            VoxelCoord seed = voxels[i].Coord;
            if (!pool.Remove(seed, out VoxelCell seedCell)) continue;

            int remainingVoxels = pool.Count + 1;
            int remainingSlots = Math.Max(1, budget - emitted);
            int minRequiredForCap = (remainingVoxels + remainingSlots - 1) / remainingSlots;

            int span = Math.Max(1, maxFragSize - minFragSize + 1);
            int hashTarget = minFragSize + (int)(HashUInt(seed) % (uint)span);
            int targetSize = Math.Max(hashTarget, minRequiredForCap);

            frag.Clear();
            queue.Clear();
            frag.Add((seed, seedCell));
            queue.Enqueue(seed);

            while (queue.Count > 0 && frag.Count < targetSize)
            {
                VoxelCoord curr = queue.Dequeue();
                for (int d = 0; d < SixNeighbors.Length && frag.Count < targetSize; d++)
                {
                    VoxelCoord next = curr + SixNeighbors[d];
                    if (pool.Remove(next, out VoxelCell nCell))
                    {
                        frag.Add((next, nCell));
                        queue.Enqueue(next);
                    }
                }
            }

            EmitSingleBlastCluster(frag, blastOrigin, radiusMeters, impulseStrength, isWholeBrick: false, fromInternalFracture, outClusters);
            emitted++;
        }
    }

    private static void EmitAnvilSplashClusters(
        List<(VoxelCoord Coord, VoxelCell Cell)> voxels,
        Vector3 footCenterWorld,
        float anvilSpeedMps,
        int clusterBudget,
        List<DetachedVoxelCluster> outClusters)
    {
        int total = voxels.Count;
        if (total == 0) return;

        int budget = Math.Max(1, clusterBudget);
        var pool = new Dictionary<VoxelCoord, VoxelCell>(total);
        for (int i = 0; i < total; i++)
        {
            pool[voxels[i].Coord] = voxels[i].Cell;
        }

        var frag = new List<(VoxelCoord Coord, VoxelCell Cell)>(48);
        var queue = new Queue<VoxelCoord>(48);
        int emitted = 0;

        for (int i = 0; i < total; i++)
        {
            VoxelCoord seed = voxels[i].Coord;
            if (!pool.Remove(seed, out VoxelCell seedCell)) continue;

            int remainingVoxels = pool.Count + 1;
            int remainingSlots = Math.Max(1, budget - emitted);
            // Keep punched roof/floor slabs together in hefty 18..48-voxel chunks!
            int targetSize = Math.Max(18 + (int)(HashUInt(seed) % 30u), (remainingVoxels + remainingSlots - 1) / remainingSlots);

            frag.Clear();
            queue.Clear();
            frag.Add((seed, seedCell));
            queue.Enqueue(seed);

            while (queue.Count > 0 && frag.Count < targetSize)
            {
                VoxelCoord curr = queue.Dequeue();
                for (int d = 0; d < SixNeighbors.Length && frag.Count < targetSize; d++)
                {
                    VoxelCoord next = curr + SixNeighbors[d];
                    if (pool.Remove(next, out VoxelCell nCell))
                    {
                        frag.Add((next, nCell));
                        queue.Enqueue(next);
                    }
                }
            }

            DetachedVoxelCluster temp = BuildClusterFromVoxels(frag, Vector3.Zero, Vector3.Zero, isWholeBrickUnit: false, fromInternalFracture: true);
            Vector3 horiz = new(temp.WorldOrigin.X - footCenterWorld.X, 0f, temp.WorldOrigin.Z - footCenterWorld.Z);
            if (horiz.LengthSquared() < 1e-4f) horiz = DeterministicUnitVector(seed) with { Y = 0f };
            if (horiz.LengthSquared() > 1e-5f) horiz = Vector3.Normalize(horiz);

            float outwardSpeed = Math.Clamp(anvilSpeedMps * 0.24f, 1.0f, 4.2f);
            float downwardSpeed = Math.Clamp(anvilSpeedMps * 0.48f, 1.8f, 8.5f);
            Vector3 linVel = horiz * outwardSpeed - Vector3.UnitY * downwardSpeed;

            Vector3 spinAxis = Vector3.Cross(Vector3.UnitY, horiz);
            if (spinAxis.LengthSquared() < 1e-5f) spinAxis = Vector3.UnitX;
            else spinAxis = Vector3.Normalize(spinAxis);
            Vector3 angVel = spinAxis * Math.Clamp(outwardSpeed * 0.85f, 1.0f, 5.2f);

            outClusters.Add(BuildClusterFromVoxels(frag, linVel, angVel, isWholeBrickUnit: false, fromInternalFracture: true));
            emitted++;
        }
    }

    private static void EmitSingleBlastCluster(
        List<(VoxelCoord Coord, VoxelCell Cell)> voxels,
        Vector3 blastOrigin,
        float radiusMeters,
        float impulseStrength,
        bool isWholeBrick,
        bool fromInternalFracture,
        List<DetachedVoxelCluster> outClusters)
    {
        if (voxels.Count == 0) return;

        // Compute mass & center first for realistic radial impulse.
        float mass = 0f;
        Vector3 weightedPos = Vector3.Zero;
        for (int i = 0; i < voxels.Count; i++)
        {
            float m = MathF.Max(0.05f, VoxelMaterialTable.Get(voxels[i].Cell.Material).VoxelMassKg);
            mass += m;
            weightedPos += VoxelConstants.VoxelCenterToWorld(voxels[i].Coord) * m;
        }
        Vector3 com = mass > 1e-5f ? weightedPos / mass : VoxelConstants.VoxelCenterToWorld(voxels[0].Coord);

        Vector3 offset = com - blastOrigin;
        float dist = offset.Length();
        // Emphasize horizontal shockwave blow-out on ground-level wall blasts so masonry bursts cleanly
        // through the wall instead of driving straight upward into upper courses and clamping in place.
        Vector3 horizBiased = new(offset.X * 1.45f, offset.Y * 0.65f, offset.Z * 1.45f);
        Vector3 dir = horizBiased.LengthSquared() > 1e-5f
            ? Vector3.Normalize(horizBiased)
            : Vector3.UnitY;

        // Weighty, grounded outward heave normalized to a ~16 kg brick unit (blast force acts on exposed
        // face area ~m^(2/3) over mass -> scales as (m/16)^-0.26) so masonry slabs burst cleanly out of
        // the wall and topple into realistic rubble heaps instead of stalling motionless in place!
        Vector3 launchDir = Vector3.Normalize(dir + new Vector3(0f, 0.24f, 0f));
        float proximity = Math.Clamp(1.08f - dist / MathF.Max(0.25f, radiusMeters * 1.30f), 0.30f, 1.08f);
        float relMass = MathF.Max(0.4f, mass / 16.0f);
        float massAtten = 1.0f / MathF.Pow(relMass, 0.26f);
        float speed = Math.Clamp(impulseStrength * proximity * massAtten * 0.78f, 3.2f, 13.5f);

        Vector3 linVel = launchDir * speed;

        Vector3 tumbleAxis = Vector3.Cross(launchDir, Vector3.UnitY) + DeterministicUnitVector(voxels[0].Coord) * 0.45f;
        if (tumbleAxis.LengthSquared() < 1e-5f) tumbleAxis = Vector3.UnitX;
        else tumbleAxis = Vector3.Normalize(tumbleAxis);
        float tumbleSpeed = Math.Clamp(speed * 0.62f / MathF.Pow(relMass, 0.16f), 1.8f, 6.5f);

        outClusters.Add(BuildClusterFromVoxels(voxels, linVel, tumbleAxis * tumbleSpeed, isWholeBrick, fromInternalFracture));
    }

    private static void CollectContiguousMaterial(
        VoxelWorldCore world,
        VoxelCoord seed,
        VoxelMaterial targetMat,
        List<VoxelCoord> outCoords,
        int maxCount)
    {
        outCoords.Clear();
        var queue = new Queue<VoxelCoord>(32);
        var visited = new HashSet<VoxelCoord>(64);

        queue.Enqueue(seed);
        visited.Add(seed);

        while (queue.Count > 0 && outCoords.Count < maxCount)
        {
            VoxelCoord curr = queue.Dequeue();
            outCoords.Add(curr);
            if (outCoords.Count >= maxCount) break;

            for (int d = 0; d < SixNeighbors.Length; d++)
            {
                VoxelCoord next = curr + SixNeighbors[d];
                if (!visited.Add(next)) continue;
                VoxelCell nc = world.GetVoxel(next);
                if (nc.Material == targetMat)
                {
                    queue.Enqueue(next);
                }
            }
        }
    }

    /// <summary>
    /// WorldBox-style Antimatter total matter erasure: unconditionally deletes EVERY solid voxel
    /// inside <paramref name="radiusMeters"/> (including Concrete, ReinforcedConcrete, and StructuralSteel)
    /// directly to <see cref="VoxelCell.Air"/> with ZERO rubble clusters, ZERO knockback, and ZERO fire.
    /// Records every mutation in <see cref="VoxelWorldCore"/> for 100% lossless Time Rewind restoration.
    /// </summary>
    public static int AnnihilateSphere(
        VoxelWorldCore world,
        Vector3 worldOrigin,
        float radiusMeters,
        float simTime)
    {
        if (radiusMeters <= 0.01f || world.SolidVoxelCount <= 0)
            return 0;

        float radiusSq = radiusMeters * radiusMeters;
        int minVx = Math.Max(VoxelConstants.MinVoxelX, (int)MathF.Floor((worldOrigin.X - radiusMeters) * VoxelConstants.InvVoxelSize));
        int maxVx = Math.Min(VoxelConstants.MaxVoxelX, (int)MathF.Ceiling((worldOrigin.X + radiusMeters) * VoxelConstants.InvVoxelSize));
        int minVy = Math.Max(VoxelConstants.MinVoxelY, (int)MathF.Floor((worldOrigin.Y - radiusMeters) * VoxelConstants.InvVoxelSize));
        int maxVy = Math.Min(VoxelConstants.MaxVoxelY, (int)MathF.Ceiling((worldOrigin.Y + radiusMeters) * VoxelConstants.InvVoxelSize));
        int minVz = Math.Max(VoxelConstants.MinVoxelZ, (int)MathF.Floor((worldOrigin.Z - radiusMeters) * VoxelConstants.InvVoxelSize));
        int maxVz = Math.Min(VoxelConstants.MaxVoxelZ, (int)MathF.Ceiling((worldOrigin.Z + radiusMeters) * VoxelConstants.InvVoxelSize));

        int minCx = minVx >> VoxelConstants.ChunkShift;
        int maxCx = maxVx >> VoxelConstants.ChunkShift;
        int minCy = minVy >> VoxelConstants.ChunkShift;
        int maxCy = maxVy >> VoxelConstants.ChunkShift;
        int minCz = minVz >> VoxelConstants.ChunkShift;
        int maxCz = maxVz >> VoxelConstants.ChunkShift;

        var toErase = new List<VoxelCoord>(512);

        for (int cz = minCz; cz <= maxCz; cz++)
        {
            for (int cy = minCy; cy <= maxCy; cy++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    var cc = new ChunkCoord(cx, cy, cz);
                    if (!world.TryGetChunk(cc, out VoxelChunk chunk) || chunk.SolidCount <= 0)
                        continue;

                    int baseX = cx << VoxelConstants.ChunkShift;
                    int baseY = cy << VoxelConstants.ChunkShift;
                    int baseZ = cz << VoxelConstants.ChunkShift;

                    int lxStart = Math.Max(0, minVx - baseX);
                    int lxEnd = Math.Min(VoxelConstants.ChunkMask, maxVx - baseX);
                    int lyStart = Math.Max(chunk.MinLocalY, minVy - baseY);
                    int lyEnd = Math.Min(chunk.MaxLocalY, maxVy - baseY);
                    int lzStart = Math.Max(0, minVz - baseZ);
                    int lzEnd = Math.Min(VoxelConstants.ChunkMask, maxVz - baseZ);

                    if (lyStart > lyEnd) continue;

                    VoxelCell[] cells = chunk.Cells;
                    for (int lz = lzStart; lz <= lzEnd; lz++)
                    {
                        int vz = baseZ + lz;
                        int zBase = lz << (VoxelConstants.ChunkShift * 2);

                        for (int ly = lyStart; ly <= lyEnd; ly++)
                        {
                            int vy = baseY + ly;
                            int yBase = zBase | (ly << VoxelConstants.ChunkShift);

                            for (int lx = lxStart; lx <= lxEnd; lx++)
                            {
                                if (!cells[yBase | lx].IsSolid) continue;

                                var coord = new VoxelCoord(baseX + lx, vy, vz);
                                Vector3 center = VoxelConstants.VoxelCenterToWorld(coord);
                                if (Vector3.DistanceSquared(worldOrigin, center) <= radiusSq)
                                {
                                    toErase.Add(coord);
                                }
                            }
                        }
                    }
                }
            }
        }

        int erased = 0;
        for (int i = 0; i < toErase.Count; i++)
        {
            world.SetVoxel(toErase[i], VoxelCell.Air, recordMutation: true, simTime);
            erased++;
        }

        return erased;
    }

    /// <summary>
    /// Strong structural materials resist Antimatter gravitational collapse suction:
    /// they still break if the black sphere physically touches them, but they are NOT ripped off
    /// or sucked inside during collapse.
    /// </summary>
    public static bool IsStrongSuctionResistantMaterial(VoxelMaterial mat) => mat switch
    {
        VoxelMaterial.StructuralSteel => true,
        VoxelMaterial.RebarSteel => true,
        VoxelMaterial.Stone => true,
        VoxelMaterial.MossyStone => true,
        VoxelMaterial.Concrete => true,
        VoxelMaterial.ConcreteInterior => true,
        VoxelMaterial.Asphalt => true,
        _ => false
    };

    /// <summary>
    /// True for weaker/medium materials (Glass, Wood, RoofShingle, Brick, Mortar,
    /// SheetMetal, CharredWood, GrassTop, DirtSoil, TreeBark, LeafFoliage) that can be ripped off in random clumps
    /// and sucked inside by a collapsing Antimatter sphere.
    /// </summary>
    public static bool CanAntimatterSuctionPullMaterial(VoxelMaterial mat) =>
        mat != VoxelMaterial.Air && !IsStrongSuctionResistantMaterial(mat);

    /// <summary>
    /// Relative inward suction acceleration multiplier for already-detached dynamic voxel chunks:
    /// strong structural materials return 0.0 (immune to being sucked inside), light/fragile materials
    /// pull slightly faster (1.24x), and medium masonry/metal chunks pull cleanly at 1.0x.
    /// </summary>
    public static float GetAntimatterSuctionPullMultiplier(VoxelMaterial mat)
    {
        if (!CanAntimatterSuctionPullMaterial(mat))
            return 0f;

        return mat switch
        {
            VoxelMaterial.Glass or VoxelMaterial.CharredWood or VoxelMaterial.RoofShingle or VoxelMaterial.WoodPlank or VoxelMaterial.LeafFoliage or VoxelMaterial.GrassTop => 1.24f,
            VoxelMaterial.Mortar or VoxelMaterial.WoodBeam or VoxelMaterial.TreeBark or VoxelMaterial.DirtSoil => 1.10f,
            _ => 1.0f // Brick, SheetMetal
        };
    }

    /// <summary>
    /// Rips random, visibly chunky clumps of exposed weaker/medium materials (Brick, Wood, RoofShingle,
    /// Glass, Mortar, Interior Concrete, SheetMetal) from the surrounding halo and pulls them straight
    /// inward toward the collapsing Antimatter sphere. Strong structural materials (Concrete, Stone,
    /// StructuralSteel, RebarSteel, Asphalt) and foundation rows (vy &lt;= 1) resist suction and are NEVER
    /// ripped or sucked inside (100% lossless rewind via recorded mutations).
    /// </summary>
    public static int DetachAntimatterRimPull(
        VoxelWorldCore world,
        Vector3 worldOrigin,
        float innerVoidRadiusMeters,
        float outerPullRadiusMeters,
        float simTime,
        List<DetachedVoxelCluster> outClusters,
        int maxClusters = 7,
        int randomSeed = 0)
    {
        if (outerPullRadiusMeters <= innerVoidRadiusMeters + 0.05f || world.SolidVoxelCount <= 0 || maxClusters <= 0)
            return 0;

        float innerSq = innerVoidRadiusMeters * innerVoidRadiusMeters;
        float outerSq = outerPullRadiusMeters * outerPullRadiusMeters;

        int minVx = Math.Max(VoxelConstants.MinVoxelX, (int)MathF.Floor((worldOrigin.X - outerPullRadiusMeters) * VoxelConstants.InvVoxelSize));
        int maxVx = Math.Min(VoxelConstants.MaxVoxelX, (int)MathF.Ceiling((worldOrigin.X + outerPullRadiusMeters) * VoxelConstants.InvVoxelSize));
        int minVy = Math.Max(2, (int)MathF.Floor((worldOrigin.Y - outerPullRadiusMeters) * VoxelConstants.InvVoxelSize));
        int maxVy = Math.Min(VoxelConstants.MaxVoxelY, (int)MathF.Ceiling((worldOrigin.Y + outerPullRadiusMeters) * VoxelConstants.InvVoxelSize));
        int minVz = Math.Max(VoxelConstants.MinVoxelZ, (int)MathF.Floor((worldOrigin.Z - outerPullRadiusMeters) * VoxelConstants.InvVoxelSize));
        int maxVz = Math.Min(VoxelConstants.MaxVoxelZ, (int)MathF.Ceiling((worldOrigin.Z + outerPullRadiusMeters) * VoxelConstants.InvVoxelSize));

        int minCx = minVx >> VoxelConstants.ChunkShift;
        int maxCx = maxVx >> VoxelConstants.ChunkShift;
        int minCy = minVy >> VoxelConstants.ChunkShift;
        int maxCy = maxVy >> VoxelConstants.ChunkShift;
        int minCz = minVz >> VoxelConstants.ChunkShift;
        int maxCz = maxVz >> VoxelConstants.ChunkShift;

        var rimCandidates = new List<VoxelCoord>(256);

        for (int cz = minCz; cz <= maxCz; cz++)
        {
            for (int cy = minCy; cy <= maxCy; cy++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    if (!world.TryGetChunk(new ChunkCoord(cx, cy, cz), out VoxelChunk chunk) || chunk.SolidCount <= 0)
                        continue;

                    int baseX = cx << VoxelConstants.ChunkShift;
                    int baseY = cy << VoxelConstants.ChunkShift;
                    int baseZ = cz << VoxelConstants.ChunkShift;

                    int lxStart = Math.Max(0, minVx - baseX);
                    int lxEnd = Math.Min(VoxelConstants.ChunkMask, maxVx - baseX);
                    int lyStart = Math.Max(chunk.MinLocalY, minVy - baseY);
                    int lyEnd = Math.Min(chunk.MaxLocalY, maxVy - baseY);
                    int lzStart = Math.Max(0, minVz - baseZ);
                    int lzEnd = Math.Min(VoxelConstants.ChunkMask, maxVz - baseZ);
                    if (lyStart > lyEnd) continue;

                    VoxelCell[] cells = chunk.Cells;
                    for (int lz = lzStart; lz <= lzEnd; lz++)
                    {
                        int vz = baseZ + lz;
                        int zBase = lz << (VoxelConstants.ChunkShift * 2);
                        for (int ly = lyStart; ly <= lyEnd; ly++)
                        {
                            int vy = baseY + ly;
                            if (vy <= 1) continue;
                            int yBase = zBase | (ly << VoxelConstants.ChunkShift);
                            for (int lx = lxStart; lx <= lxEnd; lx++)
                            {
                                VoxelCell cell = cells[yBase | lx];
                                if (!CanAntimatterSuctionPullMaterial(cell.Material))
                                    continue;

                                var coord = new VoxelCoord(baseX + lx, vy, vz);
                                Vector3 center = VoxelConstants.VoxelCenterToWorld(coord);
                                float distSq = Vector3.DistanceSquared(worldOrigin, center);
                                if (distSq < innerSq || distSq > outerSq)
                                    continue;

                                // Must be exposed to open air (surface/rim/window/roof, not buried deep inside a wall)
                                bool exposed = false;
                                for (int n = 0; n < SixNeighbors.Length; n++)
                                {
                                    VoxelCoord nb = new(coord.X + SixNeighbors[n].X, coord.Y + SixNeighbors[n].Y, coord.Z + SixNeighbors[n].Z);
                                    if (!world.GetVoxel(nb).IsSolid)
                                    {
                                        exposed = true;
                                        break;
                                    }
                                }
                                if (!exposed) continue;

                                // Subsample surface grid lightly so shuffle stays O(few hundred) and fast
                                if ((HashUInt(coord) & 7u) == 0u)
                                    rimCandidates.Add(coord);
                            }
                        }
                    }
                }
            }
        }

        if (rimCandidates.Count == 0)
            return 0;

        // Shuffle exposed candidates with the per-drop random seed so genuinely RANDOM clumps tear free each time
        int effectiveSeed = randomSeed != 0
            ? randomSeed
            : unchecked((int)HashUInt(VoxelConstants.WorldToVoxel(worldOrigin)) ^ 0x5F3759DF);
        var rng = new Random(effectiveSeed);
        for (int i = rimCandidates.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (rimCandidates[i], rimCandidates[j]) = (rimCandidates[j], rimCandidates[i]);
        }

        var claimed = new HashSet<VoxelCoord>();
        var pickedCenters = new List<Vector3>(maxClusters);
        var queue = new Queue<VoxelCoord>(96);
        var chunkVoxels = new List<(VoxelCoord Coord, VoxelCell Cell)>(96);
        var unitScratch = new List<VoxelCoord>(64);
        int detachedTotal = 0;
        int spawnedClusters = 0;
        const float MinClumpSpacingSq = 0.72f * 0.72f;
        float maxGrowRadiusSq = (outerPullRadiusMeters + 0.85f) * (outerPullRadiusMeters + 0.85f);

        for (int i = 0; i < rimCandidates.Count && spawnedClusters < maxClusters; i++)
        {
            VoxelCoord seed = rimCandidates[i];
            if (claimed.Contains(seed)) continue;

            VoxelCell seedCell = world.GetVoxel(seed);
            if (!CanAntimatterSuctionPullMaterial(seedCell.Material))
                continue;

            Vector3 seedWorld = VoxelConstants.VoxelCenterToWorld(seed);
            bool tooClose = false;
            for (int p = 0; p < pickedCenters.Count; p++)
            {
                if (Vector3.DistanceSquared(seedWorld, pickedCenters[p]) < MinClumpSpacingSq)
                {
                    tooClose = true;
                    break;
                }
            }
            if (tooClose) continue;

            chunkVoxels.Clear();
            bool wholeBrick = false;

            if (seedCell.UnitId != 0 && seedCell.Material == VoxelMaterial.Brick)
            {
                // Grab a chunky multi-brick clump (2-4 bonded bricks, ~24-84 voxels) so real wall clumps tear inward!
                int targetVoxels = rng.Next(26, 82);
                queue.Clear();
                int firstFound = world.CollectUnitVoxels(seed, unitScratch, maxCount: 36);
                for (int u = 0; u < firstFound && chunkVoxels.Count < targetVoxels; u++)
                {
                    VoxelCoord uc = unitScratch[u];
                    if (uc.Y <= 1 || !claimed.Add(uc)) continue;
                    VoxelCell cell = world.GetVoxel(uc);
                    if (!CanAntimatterSuctionPullMaterial(cell.Material)) continue;
                    chunkVoxels.Add((uc, cell));
                    queue.Enqueue(uc);
                }

                while (queue.Count > 0 && chunkVoxels.Count < targetVoxels)
                {
                    VoxelCoord cur = queue.Dequeue();
                    for (int n = 0; n < SixNeighbors.Length && chunkVoxels.Count < targetVoxels; n++)
                    {
                        VoxelCoord nb = new(cur.X + SixNeighbors[n].X, cur.Y + SixNeighbors[n].Y, cur.Z + SixNeighbors[n].Z);
                        if (nb.Y <= 1 || claimed.Contains(nb)) continue;
                        VoxelCell nbCell = world.GetVoxel(nb);
                        if (!CanAntimatterSuctionPullMaterial(nbCell.Material)) continue;
                        Vector3 nbPos = VoxelConstants.VoxelCenterToWorld(nb);
                        if (Vector3.DistanceSquared(worldOrigin, nbPos) > maxGrowRadiusSq) continue;

                        if (nbCell.UnitId != 0 && nbCell.Material == VoxelMaterial.Brick)
                        {
                            int unitCount = world.CollectUnitVoxels(nb, unitScratch, maxCount: 32);
                            for (int u = 0; u < unitCount && chunkVoxels.Count < targetVoxels; u++)
                            {
                                VoxelCoord uc = unitScratch[u];
                                if (uc.Y <= 1 || !claimed.Add(uc)) continue;
                                VoxelCell ucCell = world.GetVoxel(uc);
                                if (!CanAntimatterSuctionPullMaterial(ucCell.Material)) continue;
                                chunkVoxels.Add((uc, ucCell));
                                queue.Enqueue(uc);
                            }
                        }
                        else if (nbCell.Material == VoxelMaterial.Mortar || nbCell.Material == VoxelMaterial.Brick)
                        {
                            claimed.Add(nb);
                            chunkVoxels.Add((nb, nbCell));
                            queue.Enqueue(nb);
                        }
                    }
                }
                wholeBrick = chunkVoxels.Count <= 28;
            }
            else if (seedCell.UnitId != 0 && seedCell.Material == VoxelMaterial.Glass)
            {
                // Suck whole glass panes / chunky glass clusters inward!
                int found = world.CollectUnitVoxels(seed, unitScratch, maxCount: 72);
                for (int u = 0; u < found; u++)
                {
                    VoxelCoord uc = unitScratch[u];
                    if (uc.Y <= 1 || !claimed.Add(uc)) continue;
                    VoxelCell cell = world.GetVoxel(uc);
                    if (!CanAntimatterSuctionPullMaterial(cell.Material)) continue;
                    chunkVoxels.Add((uc, cell));
                }
            }
            else
            {
                // Chunky organic random clump (24..78 voxels) of weak/medium materials — strictly stops at strong materials!
                int targetSize = rng.Next(24, 78);
                queue.Clear();
                queue.Enqueue(seed);
                claimed.Add(seed);

                while (queue.Count > 0 && chunkVoxels.Count < targetSize)
                {
                    VoxelCoord cur = queue.Dequeue();
                    VoxelCell curCell = world.GetVoxel(cur);
                    if (!CanAntimatterSuctionPullMaterial(curCell.Material))
                        continue;

                    chunkVoxels.Add((cur, curCell));
                    for (int n = 0; n < SixNeighbors.Length && chunkVoxels.Count < targetSize; n++)
                    {
                        VoxelCoord nb = new(cur.X + SixNeighbors[n].X, cur.Y + SixNeighbors[n].Y, cur.Z + SixNeighbors[n].Z);
                        if (nb.Y <= 1 || claimed.Contains(nb)) continue;
                        VoxelCell nbCell = world.GetVoxel(nb);
                        if (!CanAntimatterSuctionPullMaterial(nbCell.Material)) continue;
                        Vector3 nbPos = VoxelConstants.VoxelCenterToWorld(nb);
                        if (Vector3.DistanceSquared(worldOrigin, nbPos) > maxGrowRadiusSq) continue;

                        // Keep clump compact around its own seed (<= 0.95m) so it reads like a real cohesive clump, not a thin snake
                        if (Vector3.DistanceSquared(seedWorld, nbPos) > 0.95f * 0.95f) continue;

                        claimed.Add(nb);
                        queue.Enqueue(nb);
                    }
                }
            }

            if (chunkVoxels.Count < 8)
                continue;

            Vector3 sumPos = Vector3.Zero;
            for (int v = 0; v < chunkVoxels.Count; v++)
            {
                world.SetVoxel(chunkVoxels[v].Coord, VoxelCell.Air, recordMutation: true, simTime);
                sumPos += VoxelConstants.VoxelCenterToWorld(chunkVoxels[v].Coord);
            }

            Vector3 chunkCenter = sumPos / chunkVoxels.Count;
            pickedCenters.Add(chunkCenter);

            Vector3 toVoid = worldOrigin - chunkCenter;
            Vector3 inwardDir = toVoid.LengthSquared() > 1e-4f ? Vector3.Normalize(toVoid) : Vector3.UnitY;
            float matSpeedBoost = GetAntimatterSuctionPullMultiplier(seedCell.Material);
            float pullSpeed = (2.8f + (float)rng.NextDouble() * 2.4f) * matSpeedBoost;
            float liftArc = 0.65f + (float)rng.NextDouble() * 0.65f;
            Vector3 linVel = inwardDir * pullSpeed + new Vector3(0f, liftArc, 0f);
            Vector3 angVel = DeterministicUnitVector(seed) * (3.2f + (float)rng.NextDouble() * 3.8f);

            outClusters.Add(BuildClusterFromVoxels(
                chunkVoxels,
                linVel,
                angVel,
                isWholeBrickUnit: wholeBrick,
                fromInternalFracture: !wholeBrick));
            detachedTotal += chunkVoxels.Count;
            spawnedClusters++;
        }

        return detachedTotal;
    }

    /// <summary>
    /// Surgical Plasma Saw capsule cut along [<paramref name="segmentStart"/>, <paramref name="segmentEnd"/>].
    /// Vaporizes voxels inside <paramref name="kerfRadiusMeters"/> according to each material's thermal cut
    /// resistance (Glass instant -> Wood fast + ignites -> Brick/Concrete sparks -> StructuralSteel slow but cuttable!),
    /// scorches/chars the surviving kerf border, and logs every mutation for 100% lossless Time Rewind.
    /// </summary>
    public static int ApplyPlasmaSawCut(
        VoxelWorldCore world,
        Vector3 segmentStart,
        Vector3 segmentEnd,
        float kerfRadiusMeters,
        float plasmaEnergy,
        float simTime,
        out VoxelMaterial dominantCutMaterial,
        out int scorchedEdgeCount,
        out int damagedSurvivingCount,
        List<VoxelCoord>? outBrokenGlassCoords = null,
        List<VoxelCoord>? outIgnitedCoords = null)
    {
        dominantCutMaterial = VoxelMaterial.Air;
        scorchedEdgeCount = 0;
        damagedSurvivingCount = 0;

        if (kerfRadiusMeters <= 0.04f || plasmaEnergy <= 0f)
            return 0;

        float scorchRadius = kerfRadiusMeters + DestructionSandbox.Tools.PlasmaSawMath.ScorchBorderExtraMeters;
        float kerfSq = kerfRadiusMeters * kerfRadiusMeters;
        float scorchSq = scorchRadius * scorchRadius;

        Vector3 bbMin = Vector3.Min(segmentStart, segmentEnd) - new Vector3(scorchRadius);
        Vector3 bbMax = Vector3.Max(segmentStart, segmentEnd) + new Vector3(scorchRadius);

        int minVx = Math.Max(VoxelConstants.MinVoxelX, (int)MathF.Floor(bbMin.X * VoxelConstants.InvVoxelSize));
        int maxVx = Math.Min(VoxelConstants.MaxVoxelX, (int)MathF.Ceiling(bbMax.X * VoxelConstants.InvVoxelSize));
        int minVy = Math.Max(VoxelConstants.MinVoxelY, (int)MathF.Floor(bbMin.Y * VoxelConstants.InvVoxelSize));
        int maxVy = Math.Min(VoxelConstants.MaxVoxelY, (int)MathF.Ceiling(bbMax.Y * VoxelConstants.InvVoxelSize));
        int minVz = Math.Max(VoxelConstants.MinVoxelZ, (int)MathF.Floor(bbMin.Z * VoxelConstants.InvVoxelSize));
        int maxVz = Math.Min(VoxelConstants.MaxVoxelZ, (int)MathF.Ceiling(bbMax.Z * VoxelConstants.InvVoxelSize));

        if (minVx > maxVx || minVy > maxVy || minVz > maxVz)
            return 0;

        int minCx = minVx >> VoxelConstants.ChunkShift;
        int maxCx = maxVx >> VoxelConstants.ChunkShift;
        int minCy = minVy >> VoxelConstants.ChunkShift;
        int maxCy = maxVy >> VoxelConstants.ChunkShift;
        int minCz = minVz >> VoxelConstants.ChunkShift;
        int maxCz = maxVz >> VoxelConstants.ChunkShift;

        Span<int> matHistogram = stackalloc int[32];
        int vaporized = 0;

        for (int cz = minCz; cz <= maxCz; cz++)
        {
            for (int cy = minCy; cy <= maxCy; cy++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    var cc = new ChunkCoord(cx, cy, cz);
                    if (!world.TryGetChunk(cc, out VoxelChunk chunk) || chunk.SolidCount <= 0)
                        continue;

                    int baseX = cx << VoxelConstants.ChunkShift;
                    int baseY = cy << VoxelConstants.ChunkShift;
                    int baseZ = cz << VoxelConstants.ChunkShift;

                    int lxStart = Math.Max(0, minVx - baseX);
                    int lxEnd = Math.Min(VoxelConstants.ChunkMask, maxVx - baseX);
                    int lyStart = Math.Max(chunk.MinLocalY, minVy - baseY);
                    int lyEnd = Math.Min(chunk.MaxLocalY, maxVy - baseY);
                    int lzStart = Math.Max(0, minVz - baseZ);
                    int lzEnd = Math.Min(VoxelConstants.ChunkMask, maxVz - baseZ);
                    if (lyStart > lyEnd) continue;

                    VoxelCell[] cells = chunk.Cells;
                    for (int lz = lzStart; lz <= lzEnd; lz++)
                    {
                        int vz = baseZ + lz;
                        int zBase = lz << (VoxelConstants.ChunkShift * 2);
                        for (int ly = lyStart; ly <= lyEnd; ly++)
                        {
                            int vy = baseY + ly;
                            int yBase = zBase | (ly << VoxelConstants.ChunkShift);
                            for (int lx = lxStart; lx <= lxEnd; lx++)
                            {
                                VoxelCell cell = cells[yBase | lx];
                                if (!cell.IsSolid) continue;

                                var coord = new VoxelCoord(baseX + lx, vy, vz);
                                Vector3 center = VoxelConstants.VoxelCenterToWorld(coord);
                                float dSq = DestructionSandbox.Tools.PlasmaSawMath.DistancePointToSegmentSq(
                                    center, segmentStart, segmentEnd, out _);
                                if (dSq > scorchSq) continue;

                                int matIdx = (int)cell.Material;

                                if (dSq <= kerfSq)
                                {
                                    float dist = MathF.Sqrt(dSq);
                                    float falloff = Math.Clamp(1.16f - (dist / kerfRadiusMeters) * 0.44f, 0.38f, 1.0f);
                                    int dmg = DestructionSandbox.Tools.PlasmaSawMath.ComputeVoxelHpDamage(
                                        cell.Material, plasmaEnergy, falloff);

                                    if (matIdx > 0 && matIdx < 32)
                                        matHistogram[matIdx] += 2;

                                    if (cell.Material == VoxelMaterial.Glass || cell.Hp <= dmg)
                                    {
                                        if (cell.Material == VoxelMaterial.Glass)
                                            outBrokenGlassCoords?.Add(coord);

                                        world.SetVoxel(coord, VoxelCell.Air, recordMutation: true, simTime);
                                        vaporized++;
                                    }
                                    else
                                    {
                                        VoxelCell damaged = cell;
                                        damaged.Hp = (byte)Math.Max(1, cell.Hp - dmg);
                                        damaged.SootLevel = (int)Math.Max(damaged.SootLevel, 2);
                                        damaged.CharLevel = (int)Math.Max(damaged.CharLevel, 6);
                                        damaged.Heat = 255;
                                        world.SetVoxel(coord, damaged, recordMutation: true, simTime);
                                        damagedSurvivingCount++;
                                    }
                                }
                                else
                                {
                                    // Surviving thermal scorch rim directly bordering the plasma kerf
                                    bool flammable = DestructionSandbox.Tools.PlasmaSawMath.ShouldPlasmaIgnite(cell.Material);
                                    VoxelCell scorched = cell;
                                    int targetChar = flammable ? 10 : 4;
                                    int targetSoot = flammable ? 3 : 2;
                                    byte targetHeat = flammable ? (byte)255 : (byte)190;

                                    bool changed = false;
                                    if (scorched.CharLevel < targetChar) { scorched.CharLevel = targetChar; changed = true; }
                                    if (scorched.SootLevel < targetSoot) { scorched.SootLevel = targetSoot; changed = true; }
                                    if (scorched.Heat < targetHeat) { scorched.Heat = targetHeat; changed = true; }
                                    if (flammable && !scorched.IsBurning)
                                    {
                                        scorched.IsBurning = true;
                                        outIgnitedCoords?.Add(coord);
                                        changed = true;
                                    }

                                    if (changed)
                                    {
                                        world.SetVoxel(coord, scorched, recordMutation: true, simTime);
                                        scorchedEdgeCount++;
                                        if (matIdx > 0 && matIdx < 32)
                                            matHistogram[matIdx] += 1;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        int bestCount = 0;
        for (int m = 1; m < 32; m++)
        {
            if (matHistogram[m] > bestCount)
            {
                bestCount = matHistogram[m];
                dominantCutMaterial = (VoxelMaterial)m;
            }
        }

        return vaporized;
    }

    /// <summary>
    /// Flash-freezes solid voxels inside <paramref name="radiusMeters"/> into brittle crystalline
    /// <see cref="VoxelMaterial.CryoIce"/> (extinguishing fire &amp; clearing char/heat) so any subsequent
    /// blast, impact, anvil, or tap shatters the frozen section like glass! 100% lossless rewind via recordMutation.
    /// </summary>
    public static int ApplyCryoFreeze(
        VoxelWorldCore world,
        Vector3 worldCenter,
        float radiusMeters,
        float simTime,
        out int extinguishedBurningVoxels)
    {
        extinguishedBurningVoxels = 0;
        if (radiusMeters <= 0.08f) return 0;

        float rSq = radiusMeters * radiusMeters;
        int minVx = Math.Max(VoxelConstants.MinVoxelX, (int)MathF.Floor((worldCenter.X - radiusMeters) * VoxelConstants.InvVoxelSize));
        int maxVx = Math.Min(VoxelConstants.MaxVoxelX, (int)MathF.Ceiling((worldCenter.X + radiusMeters) * VoxelConstants.InvVoxelSize));
        int minVy = Math.Max(VoxelConstants.MinVoxelY, (int)MathF.Floor((worldCenter.Y - radiusMeters) * VoxelConstants.InvVoxelSize));
        int maxVy = Math.Min(VoxelConstants.MaxVoxelY, (int)MathF.Ceiling((worldCenter.Y + radiusMeters) * VoxelConstants.InvVoxelSize));
        int minVz = Math.Max(VoxelConstants.MinVoxelZ, (int)MathF.Floor((worldCenter.Z - radiusMeters) * VoxelConstants.InvVoxelSize));
        int maxVz = Math.Min(VoxelConstants.MaxVoxelZ, (int)MathF.Ceiling((worldCenter.Z + radiusMeters) * VoxelConstants.InvVoxelSize));

        int minCx = minVx >> VoxelConstants.ChunkShift;
        int maxCx = maxVx >> VoxelConstants.ChunkShift;
        int minCy = minVy >> VoxelConstants.ChunkShift;
        int maxCy = maxVy >> VoxelConstants.ChunkShift;
        int minCz = minVz >> VoxelConstants.ChunkShift;
        int maxCz = maxVz >> VoxelConstants.ChunkShift;

        int frozen = 0;
        for (int cz = minCz; cz <= maxCz; cz++)
        {
            for (int cy = minCy; cy <= maxCy; cy++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    if (!world.TryGetChunk(new ChunkCoord(cx, cy, cz), out VoxelChunk chunk) || chunk.SolidCount <= 0)
                        continue;

                    int baseX = cx << VoxelConstants.ChunkShift;
                    int baseY = cy << VoxelConstants.ChunkShift;
                    int baseZ = cz << VoxelConstants.ChunkShift;
                    int lxStart = Math.Max(0, minVx - baseX);
                    int lxEnd = Math.Min(VoxelConstants.ChunkMask, maxVx - baseX);
                    int lyStart = Math.Max(chunk.MinLocalY, minVy - baseY);
                    int lyEnd = Math.Min(chunk.MaxLocalY, maxVy - baseY);
                    int lzStart = Math.Max(0, minVz - baseZ);
                    int lzEnd = Math.Min(VoxelConstants.ChunkMask, maxVz - baseZ);
                    if (lyStart > lyEnd) continue;

                    VoxelCell[] cells = chunk.Cells;
                    for (int lz = lzStart; lz <= lzEnd; lz++)
                    {
                        int vz = baseZ + lz;
                        int zBase = lz << (VoxelConstants.ChunkShift * 2);
                        for (int ly = lyStart; ly <= lyEnd; ly++)
                        {
                            int vy = baseY + ly;
                            int yBase = zBase | (ly << VoxelConstants.ChunkShift);
                            for (int lx = lxStart; lx <= lxEnd; lx++)
                            {
                                VoxelCell cell = cells[yBase | lx];
                                if (!cell.IsSolid || cell.Material == VoxelMaterial.CryoIce) continue;

                                var coord = new VoxelCoord(baseX + lx, vy, vz);
                                Vector3 pos = VoxelConstants.VoxelCenterToWorld(coord);
                                float dSq = Vector3.DistanceSquared(worldCenter, pos);
                                // Organic frost fringe at the outer 15% of the dome
                                float fringe = 1.0f + HashNoiseSigned(coord) * 0.14f;
                                if (dSq > rSq * fringe * fringe) continue;

                                if (cell.IsBurning) extinguishedBurningVoxels++;
                                byte iceShade = (byte)(60 + (HashUInt(coord) % 165));
                                VoxelCell frozenCell = VoxelCell.Create(
                                    VoxelMaterial.CryoIce,
                                    unitId: 0,
                                    colorVar: iceShade,
                                    buildingId: cell.BuildingId);
                                world.SetVoxel(coord, frozenCell, recordMutation: true, simTime);
                                frozen++;
                            }
                        }
                    }
                }
            }
        }

        return frozen;
    }

    /// <summary>
    /// Orbital Ion Cannon sky-to-ground vertical beam strike: punches cleanly from sky height straight down
    /// to ground level (y=0), vaporizing EVERY material inside <paramref name="coreRadiusMeters"/> (including
    /// StructuralSteel &amp; Reinforced Concrete!), scorching the molten rim, and collecting brittle glass/ice seeds.
    /// </summary>
    public static int ApplyOrbitalIonColumn(
        VoxelWorldCore world,
        Vector3 targetGroundPos,
        float coreRadiusMeters,
        float simTime,
        out int rimScorchedCount,
        List<VoxelCoord>? outBrokenGlassCoords = null,
        List<VoxelCoord>? outIgnitedCoords = null)
    {
        rimScorchedCount = 0;
        if (coreRadiusMeters <= 0.25f) return 0;

        float outerRim = coreRadiusMeters + 0.65f;
        float coreSq = coreRadiusMeters * coreRadiusMeters;
        float rimSq = outerRim * outerRim;

        int minVx = Math.Max(VoxelConstants.MinVoxelX, (int)MathF.Floor((targetGroundPos.X - outerRim) * VoxelConstants.InvVoxelSize));
        int maxVx = Math.Min(VoxelConstants.MaxVoxelX, (int)MathF.Ceiling((targetGroundPos.X + outerRim) * VoxelConstants.InvVoxelSize));
        int minVz = Math.Max(VoxelConstants.MinVoxelZ, (int)MathF.Floor((targetGroundPos.Z - outerRim) * VoxelConstants.InvVoxelSize));
        int maxVz = Math.Min(VoxelConstants.MaxVoxelZ, (int)MathF.Ceiling((targetGroundPos.Z + outerRim) * VoxelConstants.InvVoxelSize));

        int minCx = minVx >> VoxelConstants.ChunkShift;
        int maxCx = maxVx >> VoxelConstants.ChunkShift;
        int minCz = minVz >> VoxelConstants.ChunkShift;
        int maxCz = maxVz >> VoxelConstants.ChunkShift;

        int vaporized = 0;
        for (int cz = minCz; cz <= maxCz; cz++)
        {
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                for (int cy = 0; cy <= (VoxelConstants.MaxVoxelY >> VoxelConstants.ChunkShift); cy++)
                {
                    if (!world.TryGetChunk(new ChunkCoord(cx, cy, cz), out VoxelChunk chunk) || chunk.SolidCount <= 0)
                        continue;

                    int baseX = cx << VoxelConstants.ChunkShift;
                    int baseY = cy << VoxelConstants.ChunkShift;
                    int baseZ = cz << VoxelConstants.ChunkShift;
                    int lxStart = Math.Max(0, minVx - baseX);
                    int lxEnd = Math.Min(VoxelConstants.ChunkMask, maxVx - baseX);
                    int lyStart = chunk.MinLocalY;
                    int lyEnd = chunk.MaxLocalY;
                    int lzStart = Math.Max(0, minVz - baseZ);
                    int lzEnd = Math.Min(VoxelConstants.ChunkMask, maxVz - baseZ);
                    if (lyStart > lyEnd) continue;

                    VoxelCell[] cells = chunk.Cells;
                    for (int lz = lzStart; lz <= lzEnd; lz++)
                    {
                        int vz = baseZ + lz;
                        float dz = (vz + 0.5f) * VoxelConstants.VoxelSize - targetGroundPos.Z;
                        int zBase = lz << (VoxelConstants.ChunkShift * 2);
                        for (int lx = lxStart; lx <= lxEnd; lx++)
                        {
                            int vx = baseX + lx;
                            float dx = (vx + 0.5f) * VoxelConstants.VoxelSize - targetGroundPos.X;
                            float horizSq = dx * dx + dz * dz;
                            if (horizSq > rimSq) continue;

                            for (int ly = lyStart; ly <= lyEnd; ly++)
                            {
                                VoxelCell cell = cells[zBase | (ly << VoxelConstants.ChunkShift) | lx];
                                if (!cell.IsSolid) continue;

                                var coord = new VoxelCoord(vx, baseY + ly, vz);
                                float jitter = 1.0f + HashNoiseSigned(coord) * 0.12f;
                                if (horizSq <= coreSq * jitter * jitter)
                                {
                                    if (cell.Material is VoxelMaterial.Glass or VoxelMaterial.CryoIce)
                                        outBrokenGlassCoords?.Add(coord);
                                    world.SetVoxel(coord, VoxelCell.Air, recordMutation: true, simTime);
                                    vaporized++;
                                }
                                else
                                {
                                    // Superheated molten rim scorches masonry/steel and ignites wood/foliage
                                    VoxelCell scorched = cell;
                                    bool flam = VoxelMaterialTable.Get(cell.Material).Flammability > 0.25f;
                                    scorched.SootLevel = 3;
                                    scorched.CharLevel = (int)Math.Max(scorched.CharLevel, flam ? 12 : 6);
                                    scorched.Heat = 255;
                                    if (flam && !scorched.IsBurning)
                                    {
                                        scorched.IsBurning = true;
                                        outIgnitedCoords?.Add(coord);
                                    }
                                    world.SetVoxel(coord, scorched, recordMutation: true, simTime);
                                    rimScorchedCount++;
                                }
                            }
                        }
                    }
                }
            }
        }

        return vaporized;
    }

    internal static uint HashUInt(VoxelCoord c)
    {
        unchecked
        {
            uint h = (uint)c.X * 374761393u + (uint)c.Y * 668265263u + (uint)c.Z * 2147483647u;
            h = (h ^ (h >> 13)) * 1274126177u;
            return h ^ (h >> 16);
        }
    }

    internal static float HashNoiseSigned(VoxelCoord c)
    {
        uint h = HashUInt(c);
        return ((h & 0xFFFFu) / 32767.5f) - 1.0f;
    }

    internal static Vector3 DeterministicUnitVector(VoxelCoord c)
    {
        float x = HashNoiseSigned(c);
        float y = HashNoiseSigned(new VoxelCoord(c.Y + 17, c.Z - 31, c.X + 7));
        float z = HashNoiseSigned(new VoxelCoord(c.Z - 13, c.X + 29, c.Y - 19));
        Vector3 v = new(x, y, z);
        return v.LengthSquared() > 1e-5f ? Vector3.Normalize(v) : Vector3.UnitX;
    }
}
