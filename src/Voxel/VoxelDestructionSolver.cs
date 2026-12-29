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
        Span<float> materialMass = stackalloc float[16];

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
            if ((uint)matIdx < 16u)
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
        for (int m = 1; m < 16; m++)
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
        List<DetachedVoxelCluster> outClusters)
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

                                if (cell.Material == VoxelMaterial.Glass)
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
                if (current.Material != VoxelMaterial.Glass) continue;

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
                        totalBroken++;
                    }
                }
                else
                {
                    // Flood-fill contiguous un-tagged glass pane up to 96 voxels.
                    CollectContiguousMaterial(world, s.Coord, VoxelMaterial.Glass, unitScratch, maxCount: 96);
                    for (int g = 0; g < unitScratch.Count; g++)
                    {
                        VoxelCoord gc = unitScratch[g];
                        if (!removedCoords.Add(gc)) continue;
                        VoxelCell gCell = world.GetVoxel(gc);
                        if (!gCell.IsSolid) continue;
                        world.SetVoxel(gc, VoxelCell.Air, recordMutation: true, simTime);
                        removedGlass.Add((gc, gCell));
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
        out int voxelsBroken)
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
        Span<float> matMass = stackalloc float[16];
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
            if ((uint)idx < 16u) matMass[idx] += m;
        }

        VoxelMaterial dominantMat = voxels[0].Cell.Material;
        float bestM = -1f;
        for (int m = 1; m < 16; m++)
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
        Span<float> matMass = stackalloc float[16];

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
            if ((uint)idx < 16u) matMass[idx] += m;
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
        for (int m = 1; m < 16; m++)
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
        Vector3 dir = dist > 1e-4f ? offset / dist : Vector3.UnitY;

        // Weighty, grounded outward heave so cohesive masonry & wall slabs pile around the breach instead of flying 25m!
        Vector3 launchDir = Vector3.Normalize(dir + new Vector3(0f, 0.24f, 0f));
        float proximity = Math.Clamp(1.08f - dist / MathF.Max(0.25f, radiusMeters * 1.30f), 0.22f, 1.08f);
        float massAtten = 1.0f / MathF.Pow(MathF.Max(mass, 0.5f), 0.34f);
        float speed = Math.Clamp(impulseStrength * proximity * massAtten, 1.2f, 13.5f);

        Vector3 linVel = launchDir * speed;

        Vector3 tumbleAxis = Vector3.Cross(launchDir, Vector3.UnitY) + DeterministicUnitVector(voxels[0].Coord) * 0.40f;
        if (tumbleAxis.LengthSquared() < 1e-5f) tumbleAxis = Vector3.UnitX;
        else tumbleAxis = Vector3.Normalize(tumbleAxis);
        float tumbleSpeed = Math.Clamp(speed * 0.48f / MathF.Pow(MathF.Max(mass, 0.5f), 0.22f), 1.0f, 6.5f);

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
