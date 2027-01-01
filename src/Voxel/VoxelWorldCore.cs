using System;
using System.Collections.Generic;
using System.Numerics;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Active open seismic ravine corridor in XZ world space.
/// While active, static voxels at vy == 0 inside this opening have NO ground-floor support underneath them,
/// allowing unsupported buildings to detach intact and fall into the chasm while structures anchored on
/// solid flanking ground naturally bridge across or break under real span/cantilever load!
/// </summary>
public readonly struct SeismicRavineVoid
{
    public bool Active { get; init; }
    public Vector2 Center { get; init; }
    public Vector2 Dir { get; init; }
    public float HalfLengthMeters { get; init; }
    public float HalfWidthMeters { get; init; }
    public float Seed { get; init; }
    public float SeismicIntensity { get; init; }

    public bool ContainsPoint(float wx, float wz)
    {
        if (!Active || HalfWidthMeters <= 0.04f)
            return false;

        return DestructionSandbox.Tools.EarthquakeMath.IsInsideRavineCorridor(
            new Vector2(wx, wz), Center, Dir, HalfLengthMeters, HalfWidthMeters, Seed);
    }

    /// <summary>
    /// Smooth seismic ground-acceleration proximity [0..1] radiating up to 8.5m beyond the ravine edges.
    /// </summary>
    public float EvaluateSeismicProximity(float wx, float wz)
    {
        if (!Active || SeismicIntensity <= 0.001f)
            return 0f;

        Vector2 dir = Dir.LengthSquared() > 1e-6f ? Vector2.Normalize(Dir) : Vector2.UnitX;
        Vector2 perp = new(-dir.Y, dir.X);
        Vector2 rel = new(wx - Center.X, wz - Center.Y);
        float along = Vector2.Dot(rel, dir);
        float across = Vector2.Dot(rel, perp);

        float alongOver = MathF.Max(0f, MathF.Abs(along) - (HalfLengthMeters + 1.0f));
        if (alongOver >= 6.5f) return 0f;

        float zig = DestructionSandbox.Tools.EarthquakeMath.EvaluateZigzagOffset(
            Math.Clamp(along, -HalfLengthMeters, HalfLengthMeters), Seed);
        float edgeDist = MathF.Max(0f, MathF.Abs(across - zig) - HalfWidthMeters);
        float totalDist = MathF.Sqrt(edgeDist * edgeDist + alongOver * alongOver);

        const float seismicReachM = 8.5f;
        if (totalDist >= seismicReachM) return 0f;
        float t = 1.0f - (totalDist / seismicReachM);
        return t * t * (3.0f - 2.0f * t);
    }
}

/// <summary>
/// Sparse pure-C# micro-voxel world container implementing <see cref="IVoxelGridAccess"/>:
/// 16^3 chunk dictionary, boundary-aware dirty propagation (for seamless cross-chunk faces &amp; corner AO),
/// unit ID allocator (bricks/planks/panes), 6-neighbor unit flood-fill, fast 3D DDA raycast,
/// and lossless 15-second Time Rewind mutation log.
/// </summary>
public sealed class VoxelWorldCore : IVoxelGridAccess
{
    private static readonly VoxelCoord[] SixNeighbors =
    {
        new(1, 0, 0), new(-1, 0, 0),
        new(0, 1, 0), new(0, -1, 0),
        new(0, 0, 1), new(0, 0, -1)
    };

    private readonly Dictionary<ChunkCoord, VoxelChunk> _chunks = new(256);
    private readonly HashSet<ChunkCoord> _dirtyChunks = new(128);
    private readonly List<VoxelMutationRecord> _mutations = new(16384);

    // Reusable scratch containers for CollectUnitVoxels (non-reentrant single-thread fast path).
    private readonly Queue<VoxelCoord> _unitQueue = new(64);
    private readonly HashSet<VoxelCoord> _unitVisited = new(64);

    private int _mutationCursor;
    private ushort _nextUnitId;

    public Dictionary<ChunkCoord, VoxelChunk> Chunks => _chunks;
    public HashSet<ChunkCoord> DirtyChunks => _dirtyChunks;
    public int SolidVoxelCount { get; private set; }
    public int ChunkCount => _chunks.Count;
    public int MutationCount => _mutations.Count;
    public int AppliedMutationCount => _mutationCursor;
    public IReadOnlyList<VoxelMutationRecord> Mutations => _mutations;
    public SeismicRavineVoid ActiveRavineVoid { get; set; }

    public bool TryGetChunk(ChunkCoord coord, out VoxelChunk chunk) =>
        _chunks.TryGetValue(coord, out chunk!);

    public VoxelCell GetVoxel(VoxelCoord coord)
    {
        if (!VoxelConstants.IsInArenaBounds(coord))
        {
            return VoxelCell.Air;
        }

        ChunkCoord cc = VoxelConstants.VoxelToChunk(coord);
        if (!_chunks.TryGetValue(cc, out VoxelChunk? chunk))
        {
            return VoxelCell.Air;
        }

        return chunk.Get(
            coord.X & VoxelConstants.ChunkMask,
            coord.Y & VoxelConstants.ChunkMask,
            coord.Z & VoxelConstants.ChunkMask);
    }

    public void SetVoxel(VoxelCoord coord, VoxelCell cell, bool recordMutation = false, float simTime = 0f)
    {
        if (!VoxelConstants.IsInArenaBounds(coord))
        {
            return;
        }

        ChunkCoord cc = VoxelConstants.VoxelToChunk(coord);
        int lx = coord.X & VoxelConstants.ChunkMask;
        int ly = coord.Y & VoxelConstants.ChunkMask;
        int lz = coord.Z & VoxelConstants.ChunkMask;

        if (!_chunks.TryGetValue(cc, out VoxelChunk? chunk))
        {
            if (cell.IsAir)
            {
                return;
            }

            chunk = new VoxelChunk(cc);
            _chunks[cc] = chunk;
        }

        VoxelCell oldCell = chunk.Get(lx, ly, lz);
        if (VoxelChunk.CellsEqual(in oldCell, in cell))
        {
            return;
        }

        bool oldSolid = oldCell.IsSolid;
        bool newSolid = cell.IsSolid;
        bool opacityOrSolidChanged = oldSolid != newSolid || oldCell.IsOpaque != cell.IsOpaque;

        if (!chunk.Set(lx, ly, lz, cell))
        {
            return;
        }

        if (oldSolid != newSolid)
        {
            SolidVoxelCount += newSolid ? 1 : -1;
            if (SolidVoxelCount < 0) SolidVoxelCount = 0;
        }

        if (chunk.MeshDirty || chunk.ColliderDirty)
        {
            _dirtyChunks.Add(cc);
        }

        // Propagate mesh dirtiness to neighboring chunks (including diagonal edge/corner chunks)
        // whenever a chunk-boundary voxel changes solidity or opacity, so cross-chunk face culling
        // and 4-neighbor corner ambient occlusion stay 100% seamless!
        if (opacityOrSolidChanged)
        {
            int dxMin = lx == 0 ? -1 : 0;
            int dxMax = lx == VoxelConstants.ChunkMask ? 1 : 0;
            int dyMin = ly == 0 ? -1 : 0;
            int dyMax = ly == VoxelConstants.ChunkMask ? 1 : 0;
            int dzMin = lz == 0 ? -1 : 0;
            int dzMax = lz == VoxelConstants.ChunkMask ? 1 : 0;

            if (dxMin != 0 || dxMax != 0 || dyMin != 0 || dyMax != 0 || dzMin != 0 || dzMax != 0)
            {
                for (int dx = dxMin; dx <= dxMax; dx++)
                {
                    for (int dy = dyMin; dy <= dyMax; dy++)
                    {
                        for (int dz = dzMin; dz <= dzMax; dz++)
                        {
                            if (dx == 0 && dy == 0 && dz == 0) continue;
                            var neighborCoord = new ChunkCoord(cc.X + dx, cc.Y + dy, cc.Z + dz);
                            if (_chunks.TryGetValue(neighborCoord, out VoxelChunk? neighbor))
                            {
                                neighbor.MeshDirty = true;
                                _dirtyChunks.Add(neighborCoord);
                            }
                        }
                    }
                }
            }
        }

        if (recordMutation)
        {
            // If new mutations arrive after a partial rewind without CommitAtTime, truncate orphaned future.
            if (_mutationCursor < _mutations.Count)
            {
                _mutations.RemoveRange(_mutationCursor, _mutations.Count - _mutationCursor);
            }

            _mutations.Add(new VoxelMutationRecord(simTime, coord, oldCell, cell));
            _mutationCursor = _mutations.Count;
        }
    }

    /// <summary>
    /// Allocates a unique non-zero masonry/plank/pane unit ID cycling through 1..65535.
    /// </summary>
    public ushort AllocateUnitId()
    {
        _nextUnitId++;
        if (_nextUnitId == 0)
        {
            _nextUnitId = 1;
        }
        return _nextUnitId;
    }

    /// <summary>
    /// Flood-fills contiguous 6-neighbors sharing the same non-zero <see cref="VoxelCell.UnitId"/>
    /// and <see cref="VoxelCell.Material"/> starting at <paramref name="seed"/>.
    /// Clears <paramref name="outCoords"/> first and returns the collected count.
    /// </summary>
    public int CollectUnitVoxels(VoxelCoord seed, List<VoxelCoord> outCoords, int maxCount = 64)
    {
        outCoords.Clear();
        if (maxCount <= 0)
        {
            return 0;
        }

        VoxelCell seedCell = GetVoxel(seed);
        if (!seedCell.IsSolid)
        {
            return 0;
        }

        ushort targetUnitId = seedCell.UnitId;
        VoxelMaterial targetMat = seedCell.Material;

        if (targetUnitId == 0)
        {
            outCoords.Add(seed);
            return 1;
        }

        _unitQueue.Clear();
        _unitVisited.Clear();

        _unitQueue.Enqueue(seed);
        _unitVisited.Add(seed);

        while (_unitQueue.Count > 0 && outCoords.Count < maxCount)
        {
            VoxelCoord curr = _unitQueue.Dequeue();
            outCoords.Add(curr);

            if (outCoords.Count >= maxCount)
            {
                break;
            }

            for (int i = 0; i < SixNeighbors.Length; i++)
            {
                VoxelCoord next = curr + SixNeighbors[i];
                if (!_unitVisited.Add(next))
                {
                    continue;
                }

                VoxelCell nCell = GetVoxel(next);
                if (nCell.IsSolid && nCell.UnitId == targetUnitId && nCell.Material == targetMat)
                {
                    _unitQueue.Enqueue(next);
                }
            }
        }

        return outCoords.Count;
    }

    /// <summary>
    /// Fast Amanatides &amp; Woo 3D DDA raycast through the sparse voxel grid with arena AABB clip
    /// and cached current-chunk lookup.
    /// </summary>
    public VoxelRaycastHit Raycast(Vector3 origin, Vector3 dir, float maxDistanceMeters)
    {
        if (maxDistanceMeters <= 0f || SolidVoxelCount <= 0)
        {
            return default;
        }

        float dirLenSq = dir.LengthSquared();
        if (dirLenSq < 1e-12f)
        {
            return default;
        }

        Vector3 d = dir / MathF.Sqrt(dirLenSq);

        // Clip ray against arena world AABB.
        Vector3 boxMin = new(
            VoxelConstants.MinVoxelX * VoxelConstants.VoxelSize,
            VoxelConstants.MinVoxelY * VoxelConstants.VoxelSize,
            VoxelConstants.MinVoxelZ * VoxelConstants.VoxelSize);
        Vector3 boxMax = new(
            (VoxelConstants.MaxVoxelX + 1) * VoxelConstants.VoxelSize,
            (VoxelConstants.MaxVoxelY + 1) * VoxelConstants.VoxelSize,
            (VoxelConstants.MaxVoxelZ + 1) * VoxelConstants.VoxelSize);

        float tMin = 0f;
        float tMax = maxDistanceMeters;
        VoxelCoord entryNormal = default;

        if (!ClipRayAxis(origin.X, d.X, boxMin.X, boxMax.X, 0, ref tMin, ref tMax, ref entryNormal) ||
            !ClipRayAxis(origin.Y, d.Y, boxMin.Y, boxMax.Y, 1, ref tMin, ref tMax, ref entryNormal) ||
            !ClipRayAxis(origin.Z, d.Z, boxMin.Z, boxMax.Z, 2, ref tMin, ref tMax, ref entryNormal))
        {
            return default;
        }

        const float Epsilon = 1e-5f;
        float tStart = tMin > 0f ? MathF.Min(tMin + Epsilon, tMax) : 0f;
        Vector3 p = origin + d * tStart;

        int vx = Math.Clamp((int)MathF.Floor(p.X * VoxelConstants.InvVoxelSize), VoxelConstants.MinVoxelX, VoxelConstants.MaxVoxelX);
        int vy = Math.Clamp((int)MathF.Floor(p.Y * VoxelConstants.InvVoxelSize), VoxelConstants.MinVoxelY, VoxelConstants.MaxVoxelY);
        int vz = Math.Clamp((int)MathF.Floor(p.Z * VoxelConstants.InvVoxelSize), VoxelConstants.MinVoxelZ, VoxelConstants.MaxVoxelZ);

        // Cached chunk lookup to avoid hashing per voxel step.
        ChunkCoord cachedChunkCoord = new(vx >> VoxelConstants.ChunkShift, vy >> VoxelConstants.ChunkShift, vz >> VoxelConstants.ChunkShift);
        _chunks.TryGetValue(cachedChunkCoord, out VoxelChunk? cachedChunk);

        // Check starting voxel.
        if (cachedChunk != null && cachedChunk.SolidCount > 0)
        {
            VoxelCell startCell = cachedChunk.Get(vx & VoxelConstants.ChunkMask, vy & VoxelConstants.ChunkMask, vz & VoxelConstants.ChunkMask);
            if (startCell.IsSolid)
            {
                VoxelCoord hitNormal = entryNormal != default ? entryNormal : DominantNegativeNormal(d);
                return new VoxelRaycastHit(true, new VoxelCoord(vx, vy, vz), hitNormal, origin + d * tMin, tMin, startCell);
            }
        }

        int stepX, stepY, stepZ;
        float tMaxX, tMaxY, tMaxZ;
        float tDeltaX, tDeltaY, tDeltaZ;

        InitDdaAxis(p.X, d.X, vx, tStart, out stepX, out tMaxX, out tDeltaX);
        InitDdaAxis(p.Y, d.Y, vy, tStart, out stepY, out tMaxY, out tDeltaY);
        InitDdaAxis(p.Z, d.Z, vz, tStart, out stepZ, out tMaxZ, out tDeltaZ);

        float tCurrent = tStart;
        VoxelCoord lastNormal = entryNormal;

        while (true)
        {
            if (tMaxX <= tMaxY && tMaxX <= tMaxZ)
            {
                tCurrent = tMaxX;
                if (tCurrent > tMax) break;
                vx += stepX;
                tMaxX += tDeltaX;
                lastNormal = new VoxelCoord(-stepX, 0, 0);
                if (vx < VoxelConstants.MinVoxelX || vx > VoxelConstants.MaxVoxelX) break;
            }
            else if (tMaxY <= tMaxZ)
            {
                tCurrent = tMaxY;
                if (tCurrent > tMax) break;
                vy += stepY;
                tMaxY += tDeltaY;
                lastNormal = new VoxelCoord(0, -stepY, 0);
                if (vy < VoxelConstants.MinVoxelY || vy > VoxelConstants.MaxVoxelY) break;
            }
            else
            {
                tCurrent = tMaxZ;
                if (tCurrent > tMax) break;
                vz += stepZ;
                tMaxZ += tDeltaZ;
                lastNormal = new VoxelCoord(0, 0, -stepZ);
                if (vz < VoxelConstants.MinVoxelZ || vz > VoxelConstants.MaxVoxelZ) break;
            }

            ChunkCoord cc = new(vx >> VoxelConstants.ChunkShift, vy >> VoxelConstants.ChunkShift, vz >> VoxelConstants.ChunkShift);
            if (cc != cachedChunkCoord)
            {
                cachedChunkCoord = cc;
                _chunks.TryGetValue(cc, out cachedChunk);
            }

            if (cachedChunk != null && cachedChunk.SolidCount > 0)
            {
                VoxelCell cell = cachedChunk.Get(vx & VoxelConstants.ChunkMask, vy & VoxelConstants.ChunkMask, vz & VoxelConstants.ChunkMask);
                if (cell.IsSolid)
                {
                    return new VoxelRaycastHit(
                        true,
                        new VoxelCoord(vx, vy, vz),
                        lastNormal,
                        origin + d * tCurrent,
                        tCurrent,
                        cell);
                }
            }
        }

        return default;
    }

    /// <summary>
    /// Rewinds (or scrubs forward within uncommitted history) the voxel world to <paramref name="targetSimTime"/>,
    /// undoing mutations with <c>SimTime &gt; targetSimTime</c> in exact reverse order and marking affected chunks dirty.
    /// Returns the number of mutations undone/reapplied.
    /// </summary>
    public int RewindToTime(float targetSimTime)
    {
        int applied = 0;

        // Undo backwards across mutations newer than targetSimTime.
        while (_mutationCursor > 0 && _mutations[_mutationCursor - 1].SimTime > targetSimTime + 1e-6f)
        {
            _mutationCursor--;
            VoxelMutationRecord rec = _mutations[_mutationCursor];
            SetVoxel(rec.Coord, rec.OldCell, recordMutation: false);
            applied++;
        }

        // Support symmetric forward scrub if caller moves rewind cursor slightly forward before committing.
        while (_mutationCursor < _mutations.Count && _mutations[_mutationCursor].SimTime <= targetSimTime + 1e-6f)
        {
            VoxelMutationRecord rec = _mutations[_mutationCursor];
            SetVoxel(rec.Coord, rec.NewCell, recordMutation: false);
            _mutationCursor++;
            applied++;
        }

        return applied;
    }

    /// <summary>
    /// Finalizes a rewind at <paramref name="commitSimTime"/>, rewinding if needed and truncating
    /// all future mutations beyond the committed point so live play resumes cleanly.
    /// Returns the number of truncated future mutations.
    /// </summary>
    public int CommitAtTime(float commitSimTime)
    {
        RewindToTime(commitSimTime);

        int truncated = _mutations.Count - _mutationCursor;
        if (truncated > 0)
        {
            _mutations.RemoveRange(_mutationCursor, truncated);
        }
        return truncated;
    }

    /// <summary>
    /// Drops committed mutations strictly older than <paramref name="minSimTime"/> to keep the
    /// 15-second rewind buffer bounded in memory. Returns the number of pruned records.
    /// </summary>
    public int PruneMutationsOlderThan(float minSimTime)
    {
        if (_mutationCursor <= 0)
        {
            return 0;
        }

        int pruneCount = 0;
        while (pruneCount < _mutationCursor && _mutations[pruneCount].SimTime < minSimTime - 1e-6f)
        {
            pruneCount++;
        }

        if (pruneCount > 0)
        {
            _mutations.RemoveRange(0, pruneCount);
            _mutationCursor -= pruneCount;
        }

        return pruneCount;
    }

    /// <summary>
    /// Completely resets chunks, dirty set, solid voxel counter, mutation log, and unit ID allocator.
    /// </summary>
    public void ClearAll()
    {
        _chunks.Clear();
        _dirtyChunks.Clear();
        _mutations.Clear();
        _mutationCursor = 0;
        SolidVoxelCount = 0;
        _nextUnitId = 0;
    }

    /// <summary>
    /// Removes empty chunks that have already been consumed (neither mesh-dirty nor collider-dirty)
    /// to keep the sparse chunk dictionary compact after large structures are demolished.
    /// </summary>
    public int PruneCleanEmptyChunks()
    {
        if (_chunks.Count == 0) return 0;

        List<ChunkCoord>? toRemove = null;
        foreach (var kvp in _chunks)
        {
            VoxelChunk chunk = kvp.Value;
            if (chunk.SolidCount == 0 && !chunk.MeshDirty && !chunk.ColliderDirty && !_dirtyChunks.Contains(kvp.Key))
            {
                toRemove ??= new List<ChunkCoord>(16);
                toRemove.Add(kvp.Key);
            }
        }

        if (toRemove == null) return 0;

        for (int i = 0; i < toRemove.Count; i++)
        {
            _chunks.Remove(toRemove[i]);
        }
        return toRemove.Count;
    }

    /// <summary>
    /// Counts current solid micro-voxels per <see cref="VoxelCell.BuildingId"/>.
    /// </summary>
    public Dictionary<byte, int> SnapshotSolidCountByBuilding()
    {
        var counts = new Dictionary<byte, int>(8);
        SnapshotSolidCountByBuilding(counts);
        return counts;
    }

    /// <summary>
    /// Allocation-free overload populating <paramref name="dest"/> with solid voxel counts per <see cref="VoxelCell.BuildingId"/>.
    /// </summary>
    public void SnapshotSolidCountByBuilding(Dictionary<byte, int> dest)
    {
        dest.Clear();
        foreach (VoxelChunk chunk in _chunks.Values)
        {
            if (chunk.SolidCount <= 0) continue;

            int minY = chunk.MinLocalY;
            int maxY = chunk.MaxLocalY;
            VoxelCell[] cells = chunk.Cells;

            for (int lz = 0; lz < VoxelConstants.ChunkSize; lz++)
            {
                int zBase = lz << (VoxelConstants.ChunkShift * 2);
                for (int ly = minY; ly <= maxY; ly++)
                {
                    int yBase = zBase | (ly << VoxelConstants.ChunkShift);
                    for (int lx = 0; lx < VoxelConstants.ChunkSize; lx++)
                    {
                        VoxelCell cell = cells[yBase | lx];
                        if (!cell.IsSolid) continue;

                        if (dest.TryGetValue(cell.BuildingId, out int cur))
                        {
                            dest[cell.BuildingId] = cur + 1;
                        }
                        else
                        {
                            dest[cell.BuildingId] = 1;
                        }
                    }
                }
            }
        }
    }

    private static bool ClipRayAxis(
        float originAxis,
        float dirAxis,
        float minAxis,
        float maxAxis,
        int axisIndex,
        ref float tMin,
        ref float tMax,
        ref VoxelCoord entryNormal)
    {
        if (MathF.Abs(dirAxis) < 1e-8f)
        {
            return originAxis >= minAxis && originAxis <= maxAxis;
        }

        float invD = 1.0f / dirAxis;
        float t1 = (minAxis - originAxis) * invD;
        float t2 = (maxAxis - originAxis) * invD;
        int enterSign = -1;

        if (t1 > t2)
        {
            (t1, t2) = (t2, t1);
            enterSign = 1;
        }

        if (t1 > tMin)
        {
            tMin = t1;
            entryNormal = axisIndex switch
            {
                0 => new VoxelCoord(enterSign, 0, 0),
                1 => new VoxelCoord(0, enterSign, 0),
                _ => new VoxelCoord(0, 0, enterSign)
            };
        }

        if (t2 < tMax)
        {
            tMax = t2;
        }

        return tMin <= tMax;
    }

    private static void InitDdaAxis(
        float posAxis,
        float dirAxis,
        int voxelAxis,
        float tStart,
        out int step,
        out float tMaxAxis,
        out float tDeltaAxis)
    {
        if (dirAxis > 1e-8f)
        {
            step = 1;
            float nextBoundary = (voxelAxis + 1) * VoxelConstants.VoxelSize;
            tMaxAxis = tStart + (nextBoundary - posAxis) / dirAxis;
            tDeltaAxis = VoxelConstants.VoxelSize / dirAxis;
        }
        else if (dirAxis < -1e-8f)
        {
            step = -1;
            float nextBoundary = voxelAxis * VoxelConstants.VoxelSize;
            tMaxAxis = tStart + (nextBoundary - posAxis) / dirAxis;
            tDeltaAxis = VoxelConstants.VoxelSize / -dirAxis;
        }
        else
        {
            step = 0;
            tMaxAxis = float.PositiveInfinity;
            tDeltaAxis = float.PositiveInfinity;
        }
    }

    private static VoxelCoord DominantNegativeNormal(Vector3 d)
    {
        float ax = MathF.Abs(d.X);
        float ay = MathF.Abs(d.Y);
        float az = MathF.Abs(d.Z);
        if (ax >= ay && ax >= az) return new VoxelCoord(d.X >= 0f ? -1 : 1, 0, 0);
        if (ay >= az) return new VoxelCoord(0, d.Y >= 0f ? -1 : 1, 0);
        return new VoxelCoord(0, 0, d.Z >= 0f ? -1 : 1);
    }
}
