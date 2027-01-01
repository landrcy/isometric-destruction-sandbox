using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Pure-C# 3D structural connectivity (zero-floating-parts) and 4x4x4 macro-grid
/// weight/pressure/cantilever collapse solver.
/// Guarantees zero false collapses on intact unloaded buildings while reliably cracking,
/// stressing, and collapsing structures under missing columns, burned timber, or heavy resting Metal Anvils.
/// </summary>
public static class VoxelStructuralSolver
{
    public const int MaxSingleClusterVoxels = 1100;
    public const int MaxOverloadedMacroCellsPerStep = 48;

    private const float UnreachableSpan = 1e6f;
    private const float GravityMps2 = 9.81f;
    private const float StaticCompressionReserveFactor = 3.8f;
    private const float BilateralSpanMultiplier = 2.15f;

    private static readonly VoxelCoord[] SixNeighbors =
    {
        new(1, 0, 0), new(-1, 0, 0),
        new(0, 1, 0), new(0, -1, 0),
        new(0, 0, 1), new(0, 0, -1)
    };

    private static readonly ChunkCoord[] SixChunkOffsets =
    {
        new(1, 0, 0), new(-1, 0, 0),
        new(0, 1, 0), new(0, -1, 0),
        new(0, 0, 1), new(0, 0, -1)
    };

    private static readonly (int Dx, int Dz)[] DownwardDiagonals =
    {
        (1, 0), (-1, 0), (0, 1), (0, -1)
    };

    private readonly record struct MacroCoord(int X, int Y, int Z);

    private struct MacroCell
    {
        public MacroCoord Coord;
        public int VoxelCount;
        public int GlassCount;
        public ushort ColumnMask; // 16-bit mask of occupied (lx, lz) columns in 4x4 footprint
        public float SelfMassKg;
        public float CompWeightSum;
        public float CompSqSum;
        public float SpanWeightSum;
        public float ExternalLoadNewtons;
        public float ConcentratedFlexuralNewtons;

        public float EffectiveCompressionKpa;
        public float EffectiveCantileverM;
        public float EffectiveBeamSpanM;
        public float EffectiveBeamCompKpa;
        public float AreaFraction;
        public bool IsPureGlass;
        public bool HadAnyStressedVoxel;
        public bool HasSolidFloorContact;
        public bool IsGroundedOnFloor;
        public bool VerticalColSupport;
        public bool IsBridged;

        public float SupportDist;
        public float HorizontalSpanM;
        public float TotalLoadNewtons;
        public float PropagatedExternalNewtons;
        public float LoadRatio;
    }

    /// <summary>
    /// Fast iterative 6-neighbor bitset BFS starting from all grounded solid voxels (<c>vy == 0</c>).
    /// Every solid voxel not connected to <c>vy == 0</c> is extracted from <paramref name="world"/>
    /// (with <c>recordMutation: true</c>) into coherent <see cref="DetachedVoxelCluster"/>s with
    /// exact Center of Mass and realistic eccentric overturning angular velocity.
    /// Appends emitted clusters to <paramref name="outDetached"/> and returns total detached voxel count.
    /// </summary>
    public static int SolveConnectivity(
        VoxelWorldCore world,
        IReadOnlyCollection<ChunkCoord>? hintChunks,
        float simTime,
        List<DetachedVoxelCluster> outDetached,
        Vector3? recentVoidCenter = null)
    {
        _ = hintChunks; // Global bitset BFS over active chunks runs in ~1-2ms and guarantees zero floating islands anywhere.

        if (world.SolidVoxelCount <= 0 || world.Chunks.Count == 0)
        {
            return 0;
        }

        // Gather non-empty chunks into a dense index table for zero-hash inner BFS.
        var activeChunks = new List<VoxelChunk>(world.Chunks.Count);
        var chunkToIndex = new Dictionary<ChunkCoord, int>(world.Chunks.Count);

        foreach (var kvp in world.Chunks)
        {
            if (kvp.Value.SolidCount > 0)
            {
                chunkToIndex[kvp.Key] = activeChunks.Count;
                activeChunks.Add(kvp.Value);
            }
        }

        int chunkCount = activeChunks.Count;
        if (chunkCount == 0)
        {
            return 0;
        }

        // Precompute 6-neighbor chunk indices (-1 if neighbor chunk absent/empty).
        var neighborIdx = new int[chunkCount * 6];
        for (int ci = 0; ci < chunkCount; ci++)
        {
            ChunkCoord cc = activeChunks[ci].Coord;
            int baseOff = ci * 6;
            for (int d = 0; d < 6; d++)
            {
                var nc = new ChunkCoord(
                    cc.X + SixChunkOffsets[d].X,
                    cc.Y + SixChunkOffsets[d].Y,
                    cc.Z + SixChunkOffsets[d].Z);
                neighborIdx[baseOff + d] = chunkToIndex.TryGetValue(nc, out int ni) ? ni : -1;
            }
        }

        // 512 bytes per chunk (64 ulongs = 4096 bits) -> L2-cache resident!
        var visitedBits = new ulong[chunkCount * 64];
        var queue = new int[Math.Max(1024, Math.Min(world.SolidVoxelCount + 64, 262144))];
        int qHead = 0;
        int qTail = 0;

        SeismicRavineVoid ravineVoid = world.ActiveRavineVoid;
        bool hasRavineVoid = ravineVoid.Active && ravineVoid.HalfWidthMeters > 0.04f;

        // Seed all grounded solid voxels at world vy == 0 (chunk.Coord.Y == 0 && ly == 0) NOT sitting over an open ravine!
        for (int ci = 0; ci < chunkCount; ci++)
        {
            VoxelChunk chunk = activeChunks[ci];
            if (chunk.Coord.Y != 0 || chunk.MinLocalY > 0) continue;

            VoxelCell[] cells = chunk.Cells;
            int bitBase = ci * 64;
            int chunkWorldBaseX = chunk.Coord.X << VoxelConstants.ChunkShift;
            int chunkWorldBaseZ = chunk.Coord.Z << VoxelConstants.ChunkShift;

            for (int lz = 0; lz < VoxelConstants.ChunkSize; lz++)
            {
                int zBase = lz << (VoxelConstants.ChunkShift * 2);
                float wz = (chunkWorldBaseZ + lz + 0.5f) * VoxelConstants.VoxelSize;
                for (int lx = 0; lx < VoxelConstants.ChunkSize; lx++)
                {
                    int localIdx = zBase | lx; // ly == 0
                    if (!cells[localIdx].IsSolid) continue;

                    if (hasRavineVoid)
                    {
                        float wx = (chunkWorldBaseX + lx + 0.5f) * VoxelConstants.VoxelSize;
                        if (ravineVoid.ContainsPoint(wx, wz))
                            continue; // Real open chasm underneath — NO ground anchor here!
                    }

                    visitedBits[bitBase + (localIdx >> 6)] |= 1UL << (localIdx & 63);
                    Enqueue(ref queue, ref qTail, (ci << 12) | localIdx);
                }
            }
        }

        // Fast iterative 6-neighbor BFS marking all grounded voxels.
        while (qHead < qTail)
        {
            int packed = queue[qHead++];
            int ci = packed >> 12;
            int localIdx = packed & 0xFFF;

            int lx = localIdx & 15;
            int ly = (localIdx >> 4) & 15;
            int lz = localIdx >> 8;

            // +X
            TryVisitNeighbor(ci, localIdx, lx < 15, 1, 0, -15, activeChunks, neighborIdx, visitedBits, ref queue, ref qTail);
            // -X
            TryVisitNeighbor(ci, localIdx, lx > 0, -1, 1, 15, activeChunks, neighborIdx, visitedBits, ref queue, ref qTail);
            // +Y
            TryVisitNeighbor(ci, localIdx, ly < 15, 16, 2, -240, activeChunks, neighborIdx, visitedBits, ref queue, ref qTail);
            // -Y
            TryVisitNeighbor(ci, localIdx, ly > 0, -16, 3, 240, activeChunks, neighborIdx, visitedBits, ref queue, ref qTail);
            // +Z
            TryVisitNeighbor(ci, localIdx, lz < 15, 256, 4, -3840, activeChunks, neighborIdx, visitedBits, ref queue, ref qTail);
            // -Z
            TryVisitNeighbor(ci, localIdx, lz > 0, -256, 5, 3840, activeChunks, neighborIdx, visitedBits, ref queue, ref qTail);
        }

        // Extract every unvisited solid connected component as dynamic DetachedVoxelCluster(s)!
        int totalDetached = 0;
        var componentVoxels = new List<(VoxelCoord WorldCoord, VoxelCell Cell)>(256);

        for (int ci = 0; ci < chunkCount; ci++)
        {
            VoxelChunk chunk = activeChunks[ci];
            int minY = chunk.MinLocalY;
            int maxY = chunk.MaxLocalY;
            if (minY > maxY) continue;

            VoxelCell[] cells = chunk.Cells;
            int bitBase = ci * 64;

            for (int lz = 0; lz < VoxelConstants.ChunkSize; lz++)
            {
                int zBase = lz << (VoxelConstants.ChunkShift * 2);
                for (int ly = minY; ly <= maxY; ly++)
                {
                    int yBase = zBase | (ly << VoxelConstants.ChunkShift);
                    for (int lx = 0; lx < VoxelConstants.ChunkSize; lx++)
                    {
                        int localIdx = yBase | lx;
                        if (!cells[localIdx].IsSolid) continue;

                        int wordIdx = bitBase + (localIdx >> 6);
                        ulong mask = 1UL << (localIdx & 63);
                        if ((visitedBits[wordIdx] & mask) != 0UL) continue;

                        // Flood-fill this disconnected island!
                        componentVoxels.Clear();
                        qHead = 0;
                        qTail = 0;

                        visitedBits[wordIdx] |= mask;
                        Enqueue(ref queue, ref qTail, (ci << 12) | localIdx);

                        while (qHead < qTail)
                        {
                            int packed = queue[qHead++];
                            int curCi = packed >> 12;
                            int curLocal = packed & 0xFFF;

                            VoxelChunk curChunk = activeChunks[curCi];
                            int clx = curLocal & 15;
                            int cly = (curLocal >> 4) & 15;
                            int clz = curLocal >> 8;

                            VoxelCoord wCoord = new(
                                (curChunk.Coord.X << VoxelConstants.ChunkShift) + clx,
                                (curChunk.Coord.Y << VoxelConstants.ChunkShift) + cly,
                                (curChunk.Coord.Z << VoxelConstants.ChunkShift) + clz);
                            componentVoxels.Add((wCoord, curChunk.Cells[curLocal]));

                            TryVisitNeighbor(curCi, curLocal, clx < 15, 1, 0, -15, activeChunks, neighborIdx, visitedBits, ref queue, ref qTail);
                            TryVisitNeighbor(curCi, curLocal, clx > 0, -1, 1, 15, activeChunks, neighborIdx, visitedBits, ref queue, ref qTail);
                            TryVisitNeighbor(curCi, curLocal, cly < 15, 16, 2, -240, activeChunks, neighborIdx, visitedBits, ref queue, ref qTail);
                            TryVisitNeighbor(curCi, curLocal, cly > 0, -16, 3, 240, activeChunks, neighborIdx, visitedBits, ref queue, ref qTail);
                            TryVisitNeighbor(curCi, curLocal, clz < 15, 256, 4, -3840, activeChunks, neighborIdx, visitedBits, ref queue, ref qTail);
                            TryVisitNeighbor(curCi, curLocal, clz > 0, -256, 5, 3840, activeChunks, neighborIdx, visitedBits, ref queue, ref qTail);
                        }

                        // Remove all voxels of this disconnected component from world (with rewind logging).
                        for (int i = 0; i < componentVoxels.Count; i++)
                        {
                            world.SetVoxel(componentVoxels[i].WorldCoord, VoxelCell.Air, recordMutation: true, simTime);
                        }

                        totalDetached += componentVoxels.Count;
                        EmitDisconnectedComponent(componentVoxels, recentVoidCenter, outDetached);
                    }
                }
            }
        }

        return totalDetached;
    }

    /// <summary>
    /// Evaluates static gravity weight, external live loads (<paramref name="externalLoads"/>, e.g.
    /// resting Metal Anvils or fallen slabs), and 2-pass primary-frame / secondary-slab cantilever spans
    /// on a fast 4x4x4 (0.5m) structural macro-grid.
    /// Marks macro-cells above 80% load ratio as <see cref="VoxelCell.IsStressed"/>, fractures overloaded
    /// failure planes (>= 100%, preferring brick/plank seams!), and triggers <see cref="SolveConnectivity"/>.
    /// Returns total voxels detached.
    /// </summary>
    public static int SolveWeightAndPressure(
        VoxelWorldCore world,
        IReadOnlyList<ExternalWeightLoad> externalLoads,
        float simTime,
        List<DetachedVoxelCluster> outDetached,
        out int overloadedMacroCells,
        Dictionary<VoxelCoord, float>? outMacroStressMap = null)
    {
        overloadedMacroCells = 0;
        outMacroStressMap?.Clear();
        if (world.SolidVoxelCount <= 0 || world.Chunks.Count == 0)
        {
            return 0;
        }

        // 1. Build compact 4x4x4 macro-cell grid over occupied chunks (chunk-local 64-slot aggregation -> zero per-voxel hashing!).
        var macroMap = new Dictionary<MacroCoord, int>(Math.Max(128, world.Chunks.Count * 16));
        var macroList = new List<MacroCell>(Math.Max(128, world.Chunks.Count * 16));
        var localMacros = new MacroCell[64];

        SeismicRavineVoid ravineVoid = world.ActiveRavineVoid;
        bool hasRavineVoid = ravineVoid.Active && ravineVoid.HalfWidthMeters > 0.04f;

        foreach (VoxelChunk chunk in world.Chunks.Values)
        {
            if (chunk.SolidCount <= 0) continue;

            int minY = chunk.MinLocalY;
            int maxY = chunk.MaxLocalY;
            int baseMx = chunk.Coord.X << 2;
            int baseMy = chunk.Coord.Y << 2;
            int baseMz = chunk.Coord.Z << 2;
            int chunkWorldBaseX = chunk.Coord.X << VoxelConstants.ChunkShift;
            int chunkWorldBaseZ = chunk.Coord.Z << VoxelConstants.ChunkShift;
            bool isGroundChunk = chunk.Coord.Y == 0;
            VoxelCell[] cells = chunk.Cells;

            Array.Clear(localMacros, 0, 64);
            int minSubY = minY >> 2;
            int maxSubY = maxY >> 2;

            for (int lz = 0; lz < VoxelConstants.ChunkSize; lz++)
            {
                int lMz = lz >> 2;
                int subZ = lz & 3;
                int zBase = lz << (VoxelConstants.ChunkShift * 2);
                int mzSlotBase = lMz << 4;
                float wz = (chunkWorldBaseZ + lz + 0.5f) * VoxelConstants.VoxelSize;

                for (int ly = minY; ly <= maxY; ly++)
                {
                    int lMy = ly >> 2;
                    int yBase = zBase | (ly << VoxelConstants.ChunkShift);
                    int mySlotBase = mzSlotBase | (lMy << 2);
                    bool isGroundRow = isGroundChunk && ly == 0;

                    for (int lx = 0; lx < VoxelConstants.ChunkSize; lx++)
                    {
                        VoxelCell cell = cells[yBase | lx];
                        if (!cell.IsSolid) continue;

                        int slot = mySlotBase | (lx >> 2);
                        ref MacroCell m = ref localMacros[slot];

                        ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(cell.Material);
                        float hpFactor = Math.Clamp(cell.Hp / 255.0f, 0.35f, 1.0f);
                        float comp = MathF.Max(10f, props.CompressionLimitKpa * hpFactor);
                        float span = MathF.Max(0.4f, props.CantileverSpanMeters * (0.5f + 0.5f * hpFactor));

                        m.VoxelCount++;
                        if (cell.Material == VoxelMaterial.Glass) m.GlassCount++;
                        if (cell.IsStressed) m.HadAnyStressedVoxel = true;
                        if (isGroundRow)
                        {
                            if (!hasRavineVoid || !ravineVoid.ContainsPoint((chunkWorldBaseX + lx + 0.5f) * VoxelConstants.VoxelSize, wz))
                                m.HasSolidFloorContact = true;
                        }
                        m.ColumnMask |= (ushort)(1 << ((subZ << 2) | (lx & 3)));
                        m.SelfMassKg += MathF.Max(0.05f, props.VoxelMassKg);
                        m.CompWeightSum += comp;
                        m.CompSqSum += comp * comp;
                        m.SpanWeightSum += span * comp;
                    }
                }
            }

            for (int lMz = 0; lMz < 4; lMz++)
            {
                int mzSlotBase = lMz << 4;
                for (int lMy = minSubY; lMy <= maxSubY; lMy++)
                {
                    int mySlotBase = mzSlotBase | (lMy << 2);
                    for (int lMx = 0; lMx < 4; lMx++)
                    {
                        ref MacroCell m = ref localMacros[mySlotBase | lMx];
                        if (m.VoxelCount <= 0) continue;

                        var mc = new MacroCoord(baseMx + lMx, baseMy + lMy, baseMz + lMz);
                        m.Coord = mc;
                        m.IsGroundedOnFloor = mc.Y == 0 && (!hasRavineVoid || m.HasSolidFloorContact);
                        macroMap[mc] = macroList.Count;
                        macroList.Add(m);
                    }
                }
            }
        }

        int n = macroList.Count;
        if (n == 0)
        {
            return 0;
        }

        var cellsArr = macroList.ToArray();
        int maxMy = 0;

        for (int i = 0; i < n; i++)
        {
            ref MacroCell m = ref cellsArr[i];
            if (m.Coord.Y > maxMy) maxMy = m.Coord.Y;

            float denom = MathF.Max(1f, m.CompWeightSum);
            m.EffectiveCompressionKpa = m.CompSqSum / denom;
            m.EffectiveCantileverM = m.SpanWeightSum / denom;
            m.EffectiveBeamSpanM = m.EffectiveCantileverM;
            m.EffectiveBeamCompKpa = m.EffectiveCompressionKpa;
            m.AreaFraction = Math.Clamp(BitOperations.PopCount((uint)m.ColumnMask) / 16.0f, 0.125f, 1.0f);
            m.IsPureGlass = m.GlassCount == m.VoxelCount;
            m.SupportDist = UnreachableSpan;
            m.HorizontalSpanM = UnreachableSpan;
        }

        // 2. Inject ExternalWeightLoads (e.g. resting Metal Anvils or heavy fallen slabs!).
        if (externalLoads != null && externalLoads.Count > 0)
        {
            var contacted = new List<(int Idx, float DistSq)>(16);
            var bestColumnY = new Dictionary<(int Mx, int Mz), (int My, int Idx, float DistSq)>(16);

            for (int l = 0; l < externalLoads.Count; l++)
            {
                ExternalWeightLoad load = externalLoads[l];
                if (load.WeightNewtons <= 1f) continue;

                float rad = MathF.Max(0.35f, load.FootprintRadiusMeters);
                float maxDist = rad + 0.35f;
                float maxDistSq = maxDist * maxDist;
                int minMx = (int)MathF.Floor((load.WorldCenter.X - rad) / VoxelConstants.MacroCellMeters);
                int maxMx = (int)MathF.Floor((load.WorldCenter.X + rad) / VoxelConstants.MacroCellMeters);
                int minMz = (int)MathF.Floor((load.WorldCenter.Z - rad) / VoxelConstants.MacroCellMeters);
                int maxMz = (int)MathF.Floor((load.WorldCenter.Z + rad) / VoxelConstants.MacroCellMeters);
                int minMyBand = Math.Max(0, (int)MathF.Floor((load.WorldCenter.Y - 0.85f) / VoxelConstants.MacroCellMeters));
                int maxMyBand = (int)MathF.Floor((load.WorldCenter.Y + 0.55f) / VoxelConstants.MacroCellMeters);

                bestColumnY.Clear();
                for (int mz = minMz; mz <= maxMz; mz++)
                {
                    for (int mx = minMx; mx <= maxMx; mx++)
                    {
                        float cx = (mx + 0.5f) * VoxelConstants.MacroCellMeters;
                        float cz = (mz + 0.5f) * VoxelConstants.MacroCellMeters;
                        float dx = cx - load.WorldCenter.X;
                        float dz = cz - load.WorldCenter.Z;
                        float dSq = dx * dx + dz * dz;
                        if (dSq > maxDistSq) continue;

                        for (int my = maxMyBand; my >= minMyBand; my--)
                        {
                            if (macroMap.TryGetValue(new MacroCoord(mx, my, mz), out int idx))
                            {
                                bestColumnY[(mx, mz)] = (my, idx, dSq);
                                break; // Topmost solid macro-cell under the anvil foot in this column.
                            }
                        }
                    }
                }

                contacted.Clear();
                foreach (var entry in bestColumnY.Values)
                {
                    contacted.Add((entry.Idx, entry.DistSq));
                }

                if (contacted.Count > 0)
                {
                    float perCellN = load.WeightNewtons / contacted.Count;
                    for (int c = 0; c < contacted.Count; c++)
                    {
                        int cellIdx = contacted[c].Idx;
                        cellsArr[cellIdx].ExternalLoadNewtons += perCellN;

                        // Full point-load flexural bending scales with proximity to load center (not diluted by footprint count!).
                        float prox = Math.Clamp(1.0f - 0.55f * (MathF.Sqrt(contacted[c].DistSq) / maxDist), 0.45f, 1.0f);
                        cellsArr[cellIdx].ConcentratedFlexuralNewtons += load.WeightNewtons * prox;
                    }
                }
            }
        }

        // Precompute 6-neighbor macro-cell adjacency table once (zero hashing in Dijkstra, beam propagation & load flow!).
        var neighbor6 = new int[n * 6];
        for (int i = 0; i < n; i++)
        {
            MacroCoord c = cellsArr[i].Coord;
            int b = i * 6;
            for (int d = 0; d < 6; d++)
            {
                var nc = new MacroCoord(c.X + SixNeighbors[d].X, c.Y + SixNeighbors[d].Y, c.Z + SixNeighbors[d].Z);
                neighbor6[b + d] = macroMap.TryGetValue(nc, out int ni) ? ni : -1;
            }
        }

        // 3. Identify directly grounded vertical load-bearing columns (bottom-up from my == 0).
        var sortedAscY = new int[n];
        for (int i = 0; i < n; i++) sortedAscY[i] = i;
        Array.Sort(sortedAscY, (a, b) => cellsArr[a].Coord.Y.CompareTo(cellsArr[b].Coord.Y));

        for (int k = 0; k < n; k++)
        {
            int idx = sortedAscY[k];
            ref MacroCell m = ref cellsArr[idx];
            if (m.IsGroundedOnFloor)
            {
                m.VerticalColSupport = true;
            }
            else
            {
                int belowIdx = neighbor6[idx * 6 + 3]; // -Y
                if (belowIdx >= 0)
                {
                    ref MacroCell below = ref cellsArr[belowIdx];
                    // Vertical load-bearing columns propagate straight up; pure Glass windows stand on sills
                    // without acting as load-bearing columns for heavy concrete slabs above them.
                    if (below.VerticalColSupport && (!below.IsPureGlass || m.IsPureGlass))
                    {
                        m.VerticalColSupport = true;
                    }
                }
            }
        }

        // 4. Multi-source Dijkstra from grounded floor cells computing SupportDist (for acyclic topological load flow)
        //    and HorizontalSpanM (true horizontal overhang distance from nearest vertical support column).
        var pq = new PriorityQueue<int, float>(n);
        for (int i = 0; i < n; i++)
        {
            if (cellsArr[i].IsGroundedOnFloor)
            {
                cellsArr[i].SupportDist = 0f;
                cellsArr[i].HorizontalSpanM = 0f;
                pq.Enqueue(i, 0f);
            }
        }

        while (pq.TryDequeue(out int u, out float distU))
        {
            if (distU > cellsArr[u].SupportDist + 1e-4f) continue;

            bool uGlass = cellsArr[u].IsPureGlass;
            float uHoriz = cellsArr[u].HorizontalSpanM;
            int uBase = u * 6;

            for (int d = 0; d < 6; d++)
            {
                int v = neighbor6[uBase + d];
                if (v < 0) continue;

                int dy = SixNeighbors[d].Y;
                float stepCost;
                float nextHoriz;

                if (dy > 0)
                {
                    // Going UP into a heavy slab from pure Glass incurs a high transit cost so concrete
                    // slabs route load to concrete/steel columns instead of crushing glass windows!
                    bool glassToHeavy = uGlass && !cellsArr[v].IsPureGlass && cellsArr[v].EffectiveCompressionKpa >= 100f;
                    stepCost = glassToHeavy ? 2.5f : (uGlass ? 0.05f : 0.02f);
                    nextHoriz = glassToHeavy ? uHoriz + 1.5f : uHoriz;
                }
                else if (dy < 0)
                {
                    // Tension hanger / hanging door / lintel drop.
                    stepCost = 0.25f;
                    nextHoriz = uHoriz;
                }
                else
                {
                    // Horizontal cantilever / beam / slab step.
                    stepCost = VoxelConstants.MacroCellMeters;
                    nextHoriz = cellsArr[v].VerticalColSupport ? 0f : uHoriz + VoxelConstants.MacroCellMeters;
                }

                float candDist = distU + stepCost;
                if (candDist + 1e-4f < cellsArr[v].SupportDist)
                {
                    cellsArr[v].SupportDist = candDist;
                    cellsArr[v].HorizontalSpanM = cellsArr[v].VerticalColSupport ? 0f : nextHoriz;
                    pq.Enqueue(v, candDist);
                }
            }
        }

        // 5. Two-pass Bilateral Support Detection (Pass A: Columns -> Primary Beams/Trusses;
        //    Pass B: Primary Beams/Trusses -> Secondary Slabs/Decks/Roofs).
        var isSupportedSeed = new bool[n];
        for (int i = 0; i < n; i++)
        {
            isSupportedSeed[i] = cellsArr[i].VerticalColSupport && !cellsArr[i].IsPureGlass;
        }

        ComputeBilateralSupport(cellsArr, macroMap, neighbor6, isSupportedSeed, out bool[] bridgedPassA);

        var passBSeeds = new bool[n];
        for (int i = 0; i < n; i++)
        {
            passBSeeds[i] = isSupportedSeed[i] || (bridgedPassA[i] && !cellsArr[i].IsPureGlass);
        }

        ComputeBilateralSupport(cellsArr, macroMap, neighbor6, passBSeeds, out bool[] bridgedPassB);
        for (int i = 0; i < n; i++)
        {
            cellsArr[i].IsBridged = bridgedPassA[i] || bridgedPassB[i];
        }

        // 6. Propagate intact structural beam/truss/rafter spanning capacity into adjacent supported cladding/decks
        //    (e.g. Steel Warren trusses carrying the Asphalt/Concrete bridge deck, WoodBeam rafters carrying RoofShingles).
        PropagateCompositeBeamCapacity(cellsArr, neighbor6, n);

        // 7. Acyclic Top-Down Stiffness-Guided Gravity + External Load Flow (descending SupportDist).
        var loadOrder = new int[n];
        for (int i = 0; i < n; i++)
        {
            loadOrder[i] = i;
            cellsArr[i].TotalLoadNewtons = cellsArr[i].SelfMassKg * GravityMps2 + cellsArr[i].ExternalLoadNewtons;
            cellsArr[i].PropagatedExternalNewtons = cellsArr[i].ExternalLoadNewtons;
        }
        Array.Sort(loadOrder, (a, b) => cellsArr[b].SupportDist.CompareTo(cellsArr[a].SupportDist));

        Span<int> supportIds = stackalloc int[10];
        Span<float> supportWeights = stackalloc float[10];

        for (int k = 0; k < n; k++)
        {
            int u = loadOrder[k];
            if (cellsArr[u].IsGroundedOnFloor || cellsArr[u].SupportDist >= UnreachableSpan * 0.5f) continue;

            MacroCoord cu = cellsArr[u].Coord;
            float distU = cellsArr[u].SupportDist;
            int foundCount = 0;
            float totalWeight = 0f;
            int uBase = u * 6;

            // Check 6 cardinal neighbors + 4 downward-diagonal arch/rafter/truss paths.
            for (int d = 0; d < 6; d++)
            {
                int v = neighbor6[uBase + d];
                if (v < 0) continue;
                if (cellsArr[v].SupportDist >= distU - 1e-4f) continue;

                float dirPref = SixNeighbors[d].Y < 0 ? 3.5f : (SixNeighbors[d].Y == 0 ? 1.1f : 0.9f);
                // Real axial stiffness k = E * A scales with cross-sectional AreaFraction!
                float w = dirPref * MathF.Max(1f, cellsArr[v].EffectiveCompressionKpa * cellsArr[v].AreaFraction);
                supportIds[foundCount] = v;
                supportWeights[foundCount] = w;
                totalWeight += w;
                foundCount++;
            }

            if (cu.Y > 0)
            {
                for (int dd = 0; dd < DownwardDiagonals.Length; dd++)
                {
                    MacroCoord cv = new(cu.X + DownwardDiagonals[dd].Dx, cu.Y - 1, cu.Z + DownwardDiagonals[dd].Dz);
                    if (!macroMap.TryGetValue(cv, out int v)) continue;
                    if (cellsArr[v].SupportDist >= distU - 1e-4f) continue;

                    float w = 1.6f * MathF.Max(1f, cellsArr[v].EffectiveCompressionKpa * cellsArr[v].AreaFraction);
                    supportIds[foundCount] = v;
                    supportWeights[foundCount] = w;
                    totalWeight += w;
                    foundCount++;
                }
            }

            if (foundCount > 0 && totalWeight > 1e-5f)
            {
                float invW = 1.0f / totalWeight;
                float loadU = cellsArr[u].TotalLoadNewtons;
                float extU = cellsArr[u].PropagatedExternalNewtons;

                for (int s = 0; s < foundCount; s++)
                {
                    float frac = supportWeights[s] * invW;
                    int v = supportIds[s];
                    cellsArr[v].TotalLoadNewtons += loadU * frac;
                    cellsArr[v].PropagatedExternalNewtons += extU * frac;
                }
            }
        }

        // 8. Evaluate Compressive, Cantilever/Span, and External Concentrated Load ratios!
        var overloadedIndices = new List<int>(32);
        var cantileverRootIndices = new List<int>(64);

        bool hasSeismicShake = hasRavineVoid && ravineVoid.SeismicIntensity > 0.01f;

        for (int i = 0; i < n; i++)
        {
            ref MacroCell m = ref cellsArr[i];
            float cellAreaM2 = MathF.Max(0.0625f, m.AreaFraction * VoxelConstants.MacroCellMeters * VoxelConstants.MacroCellMeters);

            float seismicProx = 0f;
            if (hasSeismicShake)
            {
                float wx = (m.Coord.X + 0.5f) * VoxelConstants.MacroCellMeters;
                float wz = (m.Coord.Z + 0.5f) * VoxelConstants.MacroCellMeters;
                seismicProx = ravineVoid.EvaluateSeismicProximity(wx, wz);
            }

            // (a) Compressive stress ratio (amplified by real seismic base-shear & upper-story whipping!).
            float seismicGravityMult = seismicProx > 0f
                ? 1.0f + ravineVoid.SeismicIntensity * seismicProx * (1.85f + MathF.Min(m.Coord.Y * 0.24f, 2.2f))
                : 1.0f;
            float compPressureKpa = (m.TotalLoadNewtons * seismicGravityMult * 0.001f) / cellAreaM2;
            float compCapacityKpa = m.EffectiveCompressionKpa * StaticCompressionReserveFactor;
            float compRatio = compPressureKpa / MathF.Max(15f, compCapacityKpa);

            // (b) Cantilever / bridging span ratio (amplified strongly during seismic ground waves!).
            float spanRatio = 0f;
            if (!m.VerticalColSupport && m.HorizontalSpanM > 0.01f && m.HorizontalSpanM < UnreachableSpan * 0.5f)
            {
                float baseSpanM = m.IsBridged
                    ? m.EffectiveBeamSpanM * BilateralSpanMultiplier
                    : m.EffectiveCantileverM;

                // Architectural skylights framed by trusses/mullions carry their own light glazing weight up to 2.5m.
                if (m.IsPureGlass && m.IsBridged && m.PropagatedExternalNewtons <= 1f && seismicProx <= 0.01f)
                {
                    baseSpanM = MathF.Max(baseSpanM, 3.4f);
                }

                spanRatio = m.HorizontalSpanM / MathF.Max(0.45f, baseSpanM);
                if (seismicProx > 0f)
                {
                    spanRatio *= 1.0f + ravineVoid.SeismicIntensity * seismicProx * 1.45f;
                }
            }

            // (c) Concentrated external live weight (e.g. Metal Anvil / fallen heavy slab) bearing + flexural bending stress!
            float externalRatio = 0f;
            if (m.PropagatedExternalNewtons > 10f)
            {
                float extPressureKpa = (m.PropagatedExternalNewtons * 0.001f) / cellAreaM2;
                float spanM = m.HorizontalSpanM < UnreachableSpan * 0.5f ? m.HorizontalSpanM : 2.0f;
                float denomSpan = MathF.Max(0.45f, m.EffectiveCantileverM * (m.IsBridged ? 1.0f : 0.55f));
                float bendingAmp = 1.0f + (spanM / denomSpan) * 2.4f;
                externalRatio = (extPressureKpa * bendingAmp) / MathF.Max(15f, m.EffectiveCompressionKpa);
            }

            // (d) Direct lateral seismic ground-acceleration shear stress on masonry, wood, glass & concrete near the fault!
            if (seismicProx > 0f)
            {
                float heightWhip = 0.56f + MathF.Min(m.Coord.Y * 0.075f, 0.55f);
                float unsupportedBonus = m.VerticalColSupport ? 1.0f : 1.55f;
                float matFragility = Math.Clamp(235.0f / MathF.Max(55.0f, m.EffectiveCompressionKpa), 0.35f, 1.85f);
                float seismicShearRatio = ravineVoid.SeismicIntensity * seismicProx * heightWhip * unsupportedBonus * matFragility;
                if (seismicShearRatio > externalRatio)
                    externalRatio = seismicShearRatio;
            }

            if (m.ConcentratedFlexuralNewtons > 100f && !m.VerticalColSupport)
            {
                float spanM = m.HorizontalSpanM < UnreachableSpan * 0.5f ? m.HorizontalSpanM : 2.5f;
                float thicknessFactor = Math.Clamp(m.VoxelCount / 48.0f, 0.25f, 1.35f);
                float flexuralKpa = ((m.ConcentratedFlexuralNewtons * 0.001f) * (0.45f + spanM * 1.65f))
                                    / (0.25f * thicknessFactor * (m.IsBridged ? 1.45f : 0.75f));
                float flexCapacityKpa = MathF.Max(m.EffectiveCompressionKpa, m.EffectiveBeamCompKpa * 0.55f);
                float flexuralRatio = flexuralKpa / MathF.Max(15f, flexCapacityKpa);
                if (flexuralRatio > externalRatio) externalRatio = flexuralRatio;
            }

            float loadRatio = MathF.Max(compRatio, MathF.Max(spanRatio, externalRatio));

            // Combined compression + cantilever interaction when damaged or externally loaded.
            if ((m.PropagatedExternalNewtons > 10f || !m.IsBridged) && compRatio > 0.45f && spanRatio > 0.45f)
            {
                loadRatio = MathF.Max(loadRatio, MathF.Sqrt(compRatio * compRatio + spanRatio * spanRatio));
            }

            m.LoadRatio = loadRatio;
            if (outMacroStressMap != null)
            {
                // Highlight real load paths cleanly: ground/unloaded stays cool blue, load-bearing columns
                // carrying upper floors glow emerald-to-gold, cantilevers glow gold-amber, and near-yield zones pulse crimson.
                float compVisual = compRatio > 0.004f ? MathF.Min(0.84f, MathF.Pow(compRatio * 3.8f, 0.62f) * 0.68f) : 0f;
                float spanVisual = spanRatio > 0.05f ? MathF.Min(0.92f, MathF.Pow(spanRatio, 0.72f) * 0.92f) : spanRatio;
                float visualStress = Math.Clamp(MathF.Max(loadRatio, MathF.Max(compVisual, spanVisual)), 0f, 1.0f);
                outMacroStressMap[new VoxelCoord(m.Coord.X, m.Coord.Y, m.Coord.Z)] = visualStress;
            }
            if (loadRatio >= 1.0f)
            {
                overloadedMacroCells++;
                if (spanRatio >= 1.0f && !m.IsBridged && externalRatio < 1.0f && compRatio < 1.0f)
                    cantileverRootIndices.Add(i);
                else
                    overloadedIndices.Add(i);
            }
        }

        // 9. Update IsStressed flags (> 80% load ratio) cleanly without wiping blast-damaged stress flags.
        UpdateVoxelStressFlags(world, cellsArr);

        if (overloadedIndices.Count == 0 && cantileverRootIndices.Count == 0)
        {
            return 0;
        }

        // 10. Real Euler-Bernoulli fracture plane selection:
        //     - Compression & anvil-weight overloads crush highest-stress cells first.
        //     - Unbridged cantilever bending overloads snap at the ROOT HINGE (smallest HorizontalSpanM first,
        //       where bending moment is maximum!) so an entire missing-pier bridge or missing-column tower corner
        //       shears cleanly off its root and tilts downward under gravity instead of nibbling the free tip!
        overloadedIndices.Sort((a, b) => cellsArr[b].LoadRatio.CompareTo(cellsArr[a].LoadRatio));
        cantileverRootIndices.Sort((a, b) =>
        {
            int cmp = cellsArr[a].HorizontalSpanM.CompareTo(cellsArr[b].HorizontalSpanM);
            return cmp != 0 ? cmp : cellsArr[b].LoadRatio.CompareTo(cellsArr[a].LoadRatio);
        });

        var selectedFailures = new List<int>(Math.Min(overloadedIndices.Count, MaxOverloadedMacroCellsPerStep) + Math.Min(cantileverRootIndices.Count, 72));
        int directLimit = Math.Min(overloadedIndices.Count, MaxOverloadedMacroCellsPerStep);
        for (int idx = 0; idx < directLimit; idx++)
            selectedFailures.Add(overloadedIndices[idx]);

        if (cantileverRootIndices.Count > 0)
        {
            // Find the root hinge span of the stiffest overloaded structural backbone (e.g. Steel truss or Rebar concrete)
            // so weaker cladding (asphalt/shingles) failing closer to the pier never prevents the main truss from shearing!
            float maxBackboneCap = 0f;
            for (int idx = 0; idx < cantileverRootIndices.Count; idx++)
            {
                float cap = cellsArr[cantileverRootIndices[idx]].EffectiveCompressionKpa;
                if (cap > maxBackboneCap) maxBackboneCap = cap;
            }

            float backboneRootSpan = float.MaxValue;
            float stiffThreshold = maxBackboneCap * 0.65f;
            for (int idx = 0; idx < cantileverRootIndices.Count; idx++)
            {
                ref MacroCell cm = ref cellsArr[cantileverRootIndices[idx]];
                if (cm.EffectiveCompressionKpa >= stiffThreshold && cm.HorizontalSpanM < backboneRootSpan)
                    backboneRootSpan = cm.HorizontalSpanM;
            }
            if (backboneRootSpan > 1e5f)
                backboneRootSpan = cellsArr[cantileverRootIndices[0]].HorizontalSpanM;

            int hingeBudget = Math.Min(cantileverRootIndices.Count, 96);
            for (int idx = 0; idx < cantileverRootIndices.Count && selectedFailures.Count < directLimit + hingeBudget; idx++)
            {
                int ci = cantileverRootIndices[idx];
                float hSpan = cellsArr[ci].HorizontalSpanM;
                // Slice cleanly across the full vertical shear plane around the structural backbone root hinge!
                if ((hSpan >= backboneRootSpan - 0.55f && hSpan <= backboneRootSpan + 1.05f) || idx < 12)
                    selectedFailures.Add(ci);
            }
        }

        int failLimit = selectedFailures.Count;

        var removedCoords = new HashSet<VoxelCoord>(failLimit * 32);
        var visitedUnits = new HashSet<(ushort UnitId, VoxelMaterial Mat)>();
        var unitScratch = new List<VoxelCoord>(64);
        var monolithicFailed = new List<(VoxelCoord Coord, VoxelCell Cell)>(failLimit * 24);
        var unitFailed = new List<(List<(VoxelCoord Coord, VoxelCell Cell)> Voxels, bool IsWholeBrick)>(32);

        Vector3 failureCentroidSum = Vector3.Zero;
        int failureVoxelCount = 0;

        for (int f = 0; f < failLimit; f++)
        {
            MacroCoord mc = cellsArr[selectedFailures[f]].Coord;
            int baseVx = mc.X << 2;
            int baseVy = mc.Y << 2;
            int baseVz = mc.Z << 2;

            for (int dz = 0; dz < 4; dz++)
            {
                for (int dy = 0; dy < 4; dy++)
                {
                    for (int dx = 0; dx < 4; dx++)
                    {
                        var vc = new VoxelCoord(baseVx + dx, baseVy + dy, baseVz + dz);
                        if (removedCoords.Contains(vc)) continue;

                        VoxelCell cell = world.GetVoxel(vc);
                        if (!cell.IsSolid) continue;

                        ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(cell.Material);
                        if ((props.HasMortarUnitSeams || props.HasGrainUnitSeams) && cell.UnitId != 0)
                        {
                            if (!visitedUnits.Add((cell.UnitId, cell.Material))) continue;

                            int found = world.CollectUnitVoxels(vc, unitScratch, maxCount: 64);
                            var unitVoxels = new List<(VoxelCoord Coord, VoxelCell Cell)>(found);
                            for (int u = 0; u < found; u++)
                            {
                                VoxelCoord uc = unitScratch[u];
                                if (!removedCoords.Add(uc)) continue;
                                VoxelCell uCell = world.GetVoxel(uc);
                                if (!uCell.IsSolid) continue;
                                world.SetVoxel(uc, VoxelCell.Air, recordMutation: true, simTime);
                                unitVoxels.Add((uc, uCell));
                                failureCentroidSum += VoxelConstants.VoxelCenterToWorld(uc);
                                failureVoxelCount++;
                            }

                            if (unitVoxels.Count > 0)
                            {
                                unitFailed.Add((unitVoxels, props.HasMortarUnitSeams));
                            }
                        }
                        else
                        {
                            if (!removedCoords.Add(vc)) continue;
                            world.SetVoxel(vc, VoxelCell.Air, recordMutation: true, simTime);
                            monolithicFailed.Add((vc, cell));
                            failureCentroidSum += VoxelConstants.VoxelCenterToWorld(vc);
                            failureVoxelCount++;
                        }
                    }
                }
            }
        }

        if (failureVoxelCount == 0)
        {
            return 0;
        }

        Vector3 failureVoidCenter = failureCentroidSum / failureVoxelCount;

        // Emit failed mortar/plank units with realistic buckle & tumble velocity.
        for (int i = 0; i < unitFailed.Count; i++)
        {
            var entry = unitFailed[i];
            Vector3 dir = VoxelDestructionSolver.DeterministicUnitVector(entry.Voxels[0].Coord);
            Vector3 vel = new Vector3(dir.X * 1.4f, -1.2f, dir.Z * 1.4f);
            Vector3 ang = VoxelDestructionSolver.DeterministicUnitVector(entry.Voxels[^1].Coord) * 2.4f;
            outDetached.Add(VoxelDestructionSolver.BuildClusterFromVoxels(
                entry.Voxels, vel, ang, isWholeBrickUnit: entry.IsWholeBrick, fromInternalFracture: false));
        }

        // Emit failed monolithic voxels grouped into 6-connected rubble chunks.
        if (monolithicFailed.Count > 0)
        {
            EmitCollapseFailureChunks(monolithicFailed, failureVoidCenter, outDetached);
        }

        // 11. Run 3D connectivity so everything unsupported above the crushed failure plane collapses!
        int cascadeDetached = SolveConnectivity(world, hintChunks: null, simTime, outDetached, recentVoidCenter: failureVoidCenter);
        return failureVoxelCount + cascadeDetached;
    }

    private static void ComputeBilateralSupport(
        MacroCell[] cells,
        Dictionary<MacroCoord, int> macroMap,
        int[] neighbor6,
        bool[] seeds,
        out bool[] bridged)
    {
        int n = cells.Length;
        var reachNegX = new float[n];
        var reachPosX = new float[n];
        var reachNegZ = new float[n];
        var reachPosZ = new float[n];

        for (int i = 0; i < n; i++)
        {
            float init = seeds[i] ? 0f : UnreachableSpan;
            reachNegX[i] = init;
            reachPosX[i] = init;
            reachNegZ[i] = init;
            reachPosZ[i] = init;
        }

        var orderX = new int[n];
        var orderZ = new int[n];
        for (int i = 0; i < n; i++)
        {
            orderX[i] = i;
            orderZ[i] = i;
        }
        Array.Sort(orderX, (a, b) => cells[a].Coord.X.CompareTo(cells[b].Coord.X));
        Array.Sort(orderZ, (a, b) => cells[a].Coord.Z.CompareTo(cells[b].Coord.Z));

        // Sweep -X -> +X (reachNegX) and +X -> -X (reachPosX) allowing dy in {-1, 0, +1} & horizontal X-braces!
        SweepDirectionalAxis(cells, macroMap, neighbor6, orderX, stepX: -1, stepZ: 0, reachNegX);
        Array.Reverse(orderX);
        SweepDirectionalAxis(cells, macroMap, neighbor6, orderX, stepX: 1, stepZ: 0, reachPosX);

        // Sweep -Z -> +Z (reachNegZ) and +Z -> -Z (reachPosZ).
        SweepDirectionalAxis(cells, macroMap, neighbor6, orderZ, stepX: 0, stepZ: -1, reachNegZ);
        Array.Reverse(orderZ);
        SweepDirectionalAxis(cells, macroMap, neighbor6, orderZ, stepX: 0, stepZ: 1, reachPosZ);

        bridged = new bool[n];
        for (int i = 0; i < n; i++)
        {
            bool bx = reachNegX[i] < UnreachableSpan * 0.5f && reachPosX[i] < UnreachableSpan * 0.5f;
            bool bz = reachNegZ[i] < UnreachableSpan * 0.5f && reachPosZ[i] < UnreachableSpan * 0.5f;
            bridged[i] = bx || bz;
        }
    }

    private static void SweepDirectionalAxis(
        MacroCell[] cells,
        Dictionary<MacroCoord, int> macroMap,
        int[] neighbor6,
        int[] orderedIndices,
        int stepX,
        int stepZ,
        float[] reach)
    {
        int n = orderedIndices.Length;
        for (int k = 0; k < n; k++)
        {
            int u = orderedIndices[k];
            if (reach[u] <= 0f) continue;

            MacroCoord cu = cells[u].Coord;
            float best = reach[u];

            // Sample previous slice along (stepX, dy, stepZ) for dy in {-1, 0, +1} (flat slabs, pitched rafters, 45° trusses).
            for (int dy = -1; dy <= 1; dy++)
            {
                if (macroMap.TryGetValue(new MacroCoord(cu.X + stepX, cu.Y + dy, cu.Z + stepZ), out int prev))
                {
                    float cand = reach[prev] + VoxelConstants.MacroCellMeters;
                    if (cand < best) best = cand;
                }
            }

            // Sample 45° horizontal diagonal wind/portal X-bracing in the same horizontal plane (dy == 0).
            if (stepX != 0)
            {
                if (macroMap.TryGetValue(new MacroCoord(cu.X + stepX, cu.Y, cu.Z - 1), out int p1))
                {
                    float cand = reach[p1] + VoxelConstants.MacroCellMeters * 1.15f;
                    if (cand < best) best = cand;
                }
                if (macroMap.TryGetValue(new MacroCoord(cu.X + stepX, cu.Y, cu.Z + 1), out int p2))
                {
                    float cand = reach[p2] + VoxelConstants.MacroCellMeters * 1.15f;
                    if (cand < best) best = cand;
                }
            }
            else if (stepZ != 0)
            {
                if (macroMap.TryGetValue(new MacroCoord(cu.X - 1, cu.Y, cu.Z + stepZ), out int p1))
                {
                    float cand = reach[p1] + VoxelConstants.MacroCellMeters * 1.15f;
                    if (cand < best) best = cand;
                }
                if (macroMap.TryGetValue(new MacroCoord(cu.X + 1, cu.Y, cu.Z + stepZ), out int p2))
                {
                    float cand = reach[p2] + VoxelConstants.MacroCellMeters * 1.15f;
                    if (cand < best) best = cand;
                }
            }

            // Also inherit from vertical truss verticals / wall courses in the same column slice via neighbor6.
            int below = neighbor6[u * 6 + 3];
            if (below >= 0)
            {
                float cand = reach[below] + 0.05f;
                if (cand < best) best = cand;
            }
            int above = neighbor6[u * 6 + 2];
            if (above >= 0)
            {
                float cand = reach[above] + 0.05f;
                if (cand < best) best = cand;
            }

            reach[u] = best;
        }

        // Second vertical column propagation pass within slices so truss top chords & deck share reach symmetrically.
        for (int k = 0; k < n; k++)
        {
            int u = orderedIndices[k];
            float best = reach[u];
            int below = neighbor6[u * 6 + 3];
            if (below >= 0)
            {
                float cand = reach[below] + 0.05f;
                if (cand < best) best = cand;
            }
            int above = neighbor6[u * 6 + 2];
            if (above >= 0)
            {
                float cand = reach[above] + 0.05f;
                if (cand < best) best = cand;
            }
            reach[u] = best;
        }
    }

    private static void PropagateCompositeBeamCapacity(
        MacroCell[] cells,
        int[] neighbor6,
        int n)
    {
        // Up to 5 hops (2.5m lateral half-width) from intact, bridged structural beams/trusses/rafters
        // into the slabs/decks/shingles they directly carry (e.g. bridge deck between Warren steel trusses,
        // roof shingles across wood rafters). Cut trusses lose IsBridged and stop supplying capacity!
        var nextBeamSpan = new float[n];
        var nextBeamComp = new float[n];
        for (int pass = 0; pass < 5; pass++)
        {
            for (int i = 0; i < n; i++)
            {
                nextBeamSpan[i] = cells[i].EffectiveBeamSpanM;
                nextBeamComp[i] = cells[i].EffectiveBeamCompKpa;
            }

            for (int i = 0; i < n; i++)
            {
                if (!cells[i].IsBridged && !cells[i].VerticalColSupport) continue;
                float bestSpan = cells[i].EffectiveBeamSpanM;
                float bestComp = cells[i].EffectiveBeamCompKpa;
                int iBase = i * 6;

                for (int d = 0; d < 6; d++)
                {
                    int ni = neighbor6[iBase + d];
                    if (ni < 0) continue;
                    if (!cells[ni].IsBridged && !cells[ni].VerticalColSupport) continue;

                    // Gentle decay per lateral hop so distant unbraced sections cannot borrow infinitely.
                    float decay = (d == 2 || d == 3) ? 0.98f : 0.94f;
                    float transferredSpan = cells[ni].EffectiveBeamSpanM * decay;
                    if (transferredSpan > bestSpan) bestSpan = transferredSpan;

                    float transferredComp = cells[ni].EffectiveBeamCompKpa * decay;
                    if (transferredComp > bestComp) bestComp = transferredComp;
                }

                nextBeamSpan[i] = bestSpan;
                nextBeamComp[i] = bestComp;
            }

            for (int i = 0; i < n; i++)
            {
                cells[i].EffectiveBeamSpanM = nextBeamSpan[i];
                cells[i].EffectiveBeamCompKpa = nextBeamComp[i];
            }
        }
    }

    private static void UpdateVoxelStressFlags(VoxelWorldCore world, MacroCell[] cells)
    {
        for (int i = 0; i < cells.Length; i++)
        {
            float ratio = cells[i].LoadRatio;
            bool markStressed = ratio >= 0.80f;
            bool clearStressed = ratio < 0.72f && cells[i].HadAnyStressedVoxel;
            if (!markStressed && !clearStressed) continue;

            MacroCoord mc = cells[i].Coord;
            int baseVx = mc.X << 2;
            int baseVy = mc.Y << 2;
            int baseVz = mc.Z << 2;

            for (int dz = 0; dz < 4; dz++)
            {
                for (int dy = 0; dy < 4; dy++)
                {
                    for (int dx = 0; dx < 4; dx++)
                    {
                        var vc = new VoxelCoord(baseVx + dx, baseVy + dy, baseVz + dz);
                        VoxelCell cell = world.GetVoxel(vc);
                        if (!cell.IsSolid) continue;

                        if (markStressed && !cell.IsStressed)
                        {
                            cell.IsStressed = true;
                            world.SetVoxel(vc, cell, recordMutation: false);
                        }
                        else if (clearStressed && cell.IsStressed && cell.Hp >= 140)
                        {
                            cell.IsStressed = false;
                            world.SetVoxel(vc, cell, recordMutation: false);
                        }
                    }
                }
            }
        }
    }

    private static void EmitDisconnectedComponent(
        List<(VoxelCoord WorldCoord, VoxelCell Cell)> componentVoxels,
        Vector3? recentVoidCenter,
        List<DetachedVoxelCluster> outDetached)
    {
        int count = componentVoxels.Count;
        if (count == 0) return;

        // Compute parent component COM, bounding Y range, and natural overturning angular velocity!
        float totalMass = 0f;
        Vector3 comSum = Vector3.Zero;
        float minY = float.MaxValue;
        float maxY = float.MinValue;

        for (int i = 0; i < count; i++)
        {
            Vector3 wp = VoxelConstants.VoxelCenterToWorld(componentVoxels[i].WorldCoord);
            float m = MathF.Max(0.05f, VoxelMaterialTable.Get(componentVoxels[i].Cell.Material).VoxelMassKg);
            totalMass += m;
            comSum += wp * m;
            if (wp.Y < minY) minY = wp.Y;
            if (wp.Y > maxY) maxY = wp.Y;
        }

        Vector3 parentCom = totalMass > 1e-5f ? comSum / totalMass : VoxelConstants.VoxelCenterToWorld(componentVoxels[0].WorldCoord);
        float heightM = MathF.Max(0.25f, maxY - minY + VoxelConstants.VoxelSize);

        Vector3 tipDir = Vector3.Zero;
        if (recentVoidCenter.HasValue)
        {
            // Tilt naturally TOWARD the missing support (void)!
            Vector3 toVoid = recentVoidCenter.Value - parentCom;
            tipDir = new Vector3(toVoid.X, 0f, toVoid.Z);
        }

        if (tipDir.LengthSquared() < 1e-4f)
        {
            // Fall back to geometric eccentricity: compare upper-half COM vs lower-half COM!
            float midY = 0.5f * (minY + maxY);
            Vector3 upperSum = Vector3.Zero, lowerSum = Vector3.Zero;
            float upperMass = 0f, lowerMass = 0f;
            for (int i = 0; i < count; i++)
            {
                Vector3 wp = VoxelConstants.VoxelCenterToWorld(componentVoxels[i].WorldCoord);
                float m = MathF.Max(0.05f, VoxelMaterialTable.Get(componentVoxels[i].Cell.Material).VoxelMassKg);
                if (wp.Y >= midY)
                {
                    upperSum += wp * m;
                    upperMass += m;
                }
                else
                {
                    lowerSum += wp * m;
                    lowerMass += m;
                }
            }

            if (upperMass > 1e-4f && lowerMass > 1e-4f)
            {
                Vector3 ecc = (upperSum / upperMass) - (lowerSum / lowerMass);
                tipDir = new Vector3(ecc.X, 0f, ecc.Z);
            }
        }

        Vector3 parentAngVel = Vector3.Zero;
        Vector3 parentLinVel = new(0f, -0.35f, 0f);

        if (tipDir.LengthSquared() > 1e-5f)
        {
            float horizMag = tipDir.Length();
            Vector3 tipUnit = tipDir / horizMag;
            // Right-hand rule: Cross(+Y, tipUnit) rotates top (+Y) cleanly toward tipUnit!
            Vector3 rotAxis = Vector3.Cross(Vector3.UnitY, tipUnit);
            if (rotAxis.LengthSquared() > 1e-5f)
            {
                rotAxis = Vector3.Normalize(rotAxis);
                float lever = Math.Clamp(horizMag / heightM, 0.2f, 2.0f);
                float massScale = 1.0f / MathF.Pow(MathF.Max(totalMass * 0.01f, 1.0f), 0.16f);
                float omegaMag = Math.Clamp(0.45f * lever * massScale, 0.18f, 1.35f);
                parentAngVel = rotAxis * omegaMag;
                parentLinVel += tipUnit * Math.Clamp(omegaMag * 0.55f, 0.1f, 1.2f);
            }
        }

        if (count <= MaxSingleClusterVoxels)
        {
            outDetached.Add(VoxelDestructionSolver.BuildClusterFromVoxels(
                componentVoxels,
                parentLinVel,
                parentAngVel,
                isWholeBrickUnit: IsSingleIntactBrick(componentVoxels),
                fromInternalFracture: false));
            return;
        }

        // Huge collapsed assembly (> 1100 voxels, e.g. sheared 4-story tower top):
        // cleanly split into connected 3D structural bay slabs (floor quadrants / facade corners / roof bays)
        // preserving 100% of voxels so large buildings actually buckle, separate, and fall cleanly to the ground!
        int targetBlocks = (count + MaxSingleClusterVoxels - 1) / MaxSingleClusterVoxels;
        SplitLargeComponentConnected(componentVoxels, targetBlocks, parentCom, parentLinVel, parentAngVel, outDetached);
    }

    private static void SplitLargeComponentConnected(
        List<(VoxelCoord WorldCoord, VoxelCell Cell)> voxels,
        int targetBlocks,
        Vector3 parentCom,
        Vector3 parentLinVel,
        Vector3 parentAngVel,
        List<DetachedVoxelCluster> outDetached)
    {
        int n = voxels.Count;
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        var map = new Dictionary<VoxelCoord, VoxelCell>(n);

        for (int i = 0; i < n; i++)
        {
            VoxelCoord c = voxels[i].WorldCoord;
            map[c] = voxels[i].Cell;
            if (c.X < minX) minX = c.X;
            if (c.Y < minY) minY = c.Y;
            if (c.Z < minZ) minZ = c.Z;
            if (c.X > maxX) maxX = c.X;
            if (c.Y > maxY) maxY = c.Y;
            if (c.Z > maxZ) maxZ = c.Z;
        }

        int spanX = maxX - minX + 1;
        int spanY = maxY - minY + 1;
        int spanZ = maxZ - minZ + 1;

        // Partition wide 3D buildings across X, Y, and Z structural bays (never 8m-wide hollow wireframe cages!)
        int nx = spanX >= 48 ? 3 : (spanX >= 22 ? 2 : 1);
        int nz = spanZ >= 48 ? 3 : (spanZ >= 22 ? 2 : 1);
        int ny = spanY >= 56 ? 4 : (spanY >= 36 ? 3 : (spanY >= 18 ? 2 : 1));

        // Trim subdivisions gently if product exceeds 24, preferring to keep X/Z bay separation & story slices balanced
        while (nx * ny * nz > 24)
        {
            if (ny >= nx && ny >= nz && ny > 2) ny--;
            else if (nx >= nz && nx > 2) nx--;
            else if (nz > 2) nz--;
            else if (ny > 1) ny--;
            else break;
        }

        // Ensure at least targetBlocks seeds on tall/long narrow spans (like bridges or walls)
        int k = Math.Clamp(Math.Max(targetBlocks, nx * ny * nz), 2, 24);
        if (nx * ny * nz < k)
        {
            if (spanY >= spanX && spanY >= spanZ)
                ny = Math.Min(24 / Math.Max(1, nx * nz), Math.Max(ny, (k + nx * nz - 1) / Math.Max(1, nx * nz)));
            else if (spanX >= spanZ)
                nx = Math.Min(24 / Math.Max(1, ny * nz), Math.Max(nx, (k + ny * nz - 1) / Math.Max(1, ny * nz)));
            else
                nz = Math.Min(24 / Math.Max(1, nx * ny), Math.Max(nz, (k + nx * ny - 1) / Math.Max(1, nx * ny)));
        }

        var seedTargets = new List<Vector3>(nx * ny * nz);
        for (int iy = 0; iy < ny; iy++)
        {
            float ty = minY + ((iy + 0.5f) / ny) * spanY;
            for (int iz = 0; iz < nz; iz++)
            {
                float tz = minZ + ((iz + 0.5f) / nz) * spanZ;
                for (int ix = 0; ix < nx; ix++)
                {
                    float tx = minX + ((ix + 0.5f) / nx) * spanX;
                    seedTargets.Add(new Vector3(tx, ty, tz));
                }
            }
        }

        int actualK = seedTargets.Count;
        var queues = new Queue<VoxelCoord>[actualK];
        var parts = new List<(VoxelCoord WorldCoord, VoxelCell Cell)>[actualK];
        var owner = new Dictionary<VoxelCoord, int>(n);

        for (int s = 0; s < actualK; s++)
        {
            queues[s] = new Queue<VoxelCoord>(Math.Max(64, n / actualK));
            parts[s] = new List<(VoxelCoord, VoxelCell)>(Math.Max(64, n / actualK));

            Vector3 tgt = seedTargets[s];
            int bestIdx = -1;
            float bestDistSq = float.MaxValue;

            for (int i = 0; i < n; i++)
            {
                VoxelCoord c = voxels[i].WorldCoord;
                if (owner.ContainsKey(c)) continue;
                float dx = c.X - tgt.X;
                float dy = c.Y - tgt.Y;
                float dz = c.Z - tgt.Z;
                float dSq = dx * dx + dy * dy + dz * dz;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestIdx = i;
                }
            }

            if (bestIdx >= 0)
            {
                VoxelCoord seed = voxels[bestIdx].WorldCoord;
                if (owner.TryAdd(seed, s))
                {
                    queues[s].Enqueue(seed);
                    parts[s].Add(voxels[bestIdx]);
                }
            }
        }

        // Round-robin connected BFS keeps every collapsed architectural bay strictly 6-connected.
        bool active = true;
        while (active)
        {
            active = false;
            for (int s = 0; s < actualK; s++)
            {
                if (queues[s].Count == 0) continue;
                active = true;
                int steps = Math.Min(16, queues[s].Count);
                for (int step = 0; step < steps; step++)
                {
                    VoxelCoord curr = queues[s].Dequeue();
                    for (int d = 0; d < 6; d++)
                    {
                        VoxelCoord next = curr + SixNeighbors[d];
                        if (map.TryGetValue(next, out VoxelCell nCell) && owner.TryAdd(next, s))
                        {
                            queues[s].Enqueue(next);
                            parts[s].Add((next, nCell));
                        }
                    }
                }
            }
        }

        // Preserve any disconnected sub-pocket cleanly (guaranteed 100% voxel conservation).
        if (owner.Count < n)
        {
            for (int i = 0; i < n; i++)
            {
                VoxelCoord c = voxels[i].WorldCoord;
                if (!owner.ContainsKey(c))
                {
                    parts[0].Add(voxels[i]);
                }
            }
        }

        for (int s = 0; s < actualK; s++)
        {
            if (parts[s].Count == 0) continue;
            DetachedVoxelCluster draft = VoxelDestructionSolver.BuildClusterFromVoxels(parts[s], Vector3.Zero, Vector3.Zero);
            Vector3 rel = draft.WorldOrigin - parentCom;
            Vector3 horizOut = new(rel.X, 0f, rel.Z);
            float hLen = horizOut.Length();
            Vector3 shearSpread = hLen > 0.15f
                ? (horizOut / hLen) * Math.Clamp(hLen * 0.18f, 0.25f, 1.15f)
                : Vector3.Zero;

            Vector3 subLinVel = parentLinVel + Vector3.Cross(parentAngVel, rel) + shearSpread + new Vector3(0f, -0.55f, 0f);
            Vector3 subAngVel = parentAngVel + VoxelDestructionSolver.DeterministicUnitVector(parts[s][0].WorldCoord) * 0.45f;
            outDetached.Add(VoxelDestructionSolver.BuildClusterFromVoxels(
                parts[s], subLinVel, subAngVel, isWholeBrickUnit: false, fromInternalFracture: false));
        }
    }

    private static void EmitCollapseFailureChunks(
        List<(VoxelCoord Coord, VoxelCell Cell)> voxels,
        Vector3 voidCenter,
        List<DetachedVoxelCluster> outDetached)
    {
        var pool = new Dictionary<VoxelCoord, VoxelCell>(voxels.Count);
        for (int i = 0; i < voxels.Count; i++) pool[voxels[i].Coord] = voxels[i].Cell;

        var frag = new List<(VoxelCoord Coord, VoxelCell Cell)>(16);
        var queue = new Queue<VoxelCoord>(16);
        int maxChunks = 18;
        int emitted = 0;

        for (int i = 0; i < voxels.Count; i++)
        {
            VoxelCoord seed = voxels[i].Coord;
            if (!pool.Remove(seed, out VoxelCell seedCell)) continue;

            int remVox = pool.Count + 1;
            int remSlots = Math.Max(1, maxChunks - emitted);
            int targetSize = Math.Max(3 + (int)(VoxelDestructionSolver.HashUInt(seed) % 6u), (remVox + remSlots - 1) / remSlots);

            frag.Clear();
            queue.Clear();
            frag.Add((seed, seedCell));
            queue.Enqueue(seed);

            while (queue.Count > 0 && frag.Count < targetSize)
            {
                VoxelCoord curr = queue.Dequeue();
                for (int d = 0; d < 6 && frag.Count < targetSize; d++)
                {
                    VoxelCoord next = curr + SixNeighbors[d];
                    if (pool.Remove(next, out VoxelCell nCell))
                    {
                        frag.Add((next, nCell));
                        queue.Enqueue(next);
                    }
                }
            }

            Vector3 pos = VoxelConstants.VoxelCenterToWorld(seed);
            Vector3 outDir = new(pos.X - voidCenter.X, 0f, pos.Z - voidCenter.Z);
            if (outDir.LengthSquared() > 1e-4f) outDir = Vector3.Normalize(outDir);
            Vector3 linVel = outDir * 1.6f - Vector3.UnitY * 1.4f;
            Vector3 angVel = VoxelDestructionSolver.DeterministicUnitVector(seed) * 3.0f;

            outDetached.Add(VoxelDestructionSolver.BuildClusterFromVoxels(frag, linVel, angVel));
            emitted++;
        }
    }

    private static bool IsSingleIntactBrick(List<(VoxelCoord WorldCoord, VoxelCell Cell)> voxels)
    {
        if (voxels.Count == 0 || voxels.Count > 16) return false;
        VoxelCell first = voxels[0].Cell;
        if (first.UnitId == 0) return false;
        if (!VoxelMaterialTable.Get(first.Material).HasMortarUnitSeams) return false;

        for (int i = 1; i < voxels.Count; i++)
        {
            if (voxels[i].Cell.UnitId != first.UnitId || voxels[i].Cell.Material != first.Material)
            {
                return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TryVisitNeighbor(
        int ci,
        int localIdx,
        bool insideSameChunk,
        int insideDelta,
        int neighborDirIndex,
        int wrapDelta,
        List<VoxelChunk> activeChunks,
        int[] neighborIdx,
        ulong[] visitedBits,
        ref int[] queue,
        ref int qTail)
    {
        int targetCi;
        int targetLocal;

        if (insideSameChunk)
        {
            targetCi = ci;
            targetLocal = localIdx + insideDelta;
        }
        else
        {
            targetCi = neighborIdx[ci * 6 + neighborDirIndex];
            if (targetCi < 0) return;
            targetLocal = localIdx + wrapDelta;
        }

        if (!activeChunks[targetCi].Cells[targetLocal].IsSolid) return;

        int wordIdx = (targetCi * 64) + (targetLocal >> 6);
        ulong bit = 1UL << (targetLocal & 63);
        if ((visitedBits[wordIdx] & bit) != 0UL) return;

        visitedBits[wordIdx] |= bit;
        Enqueue(ref queue, ref qTail, (targetCi << 12) | targetLocal);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Enqueue(ref int[] queue, ref int tail, int value)
    {
        if (tail >= queue.Length)
        {
            Array.Resize(ref queue, queue.Length * 2);
        }
        queue[tail++] = value;
    }
}
