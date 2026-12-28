using System;
using System.Runtime.CompilerServices;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Sparse 16x16x16 (2.0m^3) micro-voxel chunk storing 4,096 packed 8-byte <see cref="VoxelCell"/>s
/// (32 KB flat array, L1/L2 cache resident) with O(1) vertical bounds and mesh/collider dirty flags.
/// Pure C# — zero Godot imports.
/// </summary>
public sealed class VoxelChunk
{
    public ChunkCoord Coord { get; }
    public VoxelCell[] Cells { get; }
    public int SolidCount { get; private set; }
    public bool MeshDirty { get; set; }
    public bool ColliderDirty { get; set; }
    public int MinLocalY { get; private set; }
    public int MaxLocalY { get; private set; }

    public bool IsEmpty => SolidCount <= 0;

    // 16-entry per-layer solid counts (32 bytes) for exact O(1) MinLocalY / MaxLocalY tracking.
    private readonly ushort[] _layerSolidCounts = new ushort[VoxelConstants.ChunkSize];

    public VoxelChunk(ChunkCoord coord)
    {
        Coord = coord;
        Cells = new VoxelCell[VoxelConstants.ChunkVolume];
        SolidCount = 0;
        MeshDirty = false;
        ColliderDirty = false;
        MinLocalY = VoxelConstants.ChunkSize;
        MaxLocalY = -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public VoxelCell Get(int lx, int ly, int lz)
    {
        if (((uint)lx | (uint)ly | (uint)lz) >= VoxelConstants.ChunkSize)
        {
            return VoxelCell.Air;
        }
        return Cells[VoxelConstants.LocalIndex(lx, ly, lz)];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref readonly VoxelCell GetRef(int lx, int ly, int lz)
    {
        return ref Cells[VoxelConstants.LocalIndex(lx, ly, lz)];
    }

    /// <summary>
    /// Writes a cell at chunk-local coordinates (0..15), updating <see cref="SolidCount"/>,
    /// <see cref="MinLocalY"/>, <see cref="MaxLocalY"/>, <see cref="MeshDirty"/>, and <see cref="ColliderDirty"/>.
    /// Returns true if the stored cell actually changed.
    /// </summary>
    public bool Set(int lx, int ly, int lz, VoxelCell cell)
    {
        if (((uint)lx | (uint)ly | (uint)lz) >= VoxelConstants.ChunkSize)
        {
            return false;
        }

        int idx = VoxelConstants.LocalIndex(lx, ly, lz);
        VoxelCell oldCell = Cells[idx];
        if (CellsEqual(in oldCell, in cell))
        {
            return false;
        }

        Cells[idx] = cell;

        bool oldSolid = oldCell.IsSolid;
        bool newSolid = cell.IsSolid;

        if (oldSolid != newSolid)
        {
            if (newSolid)
            {
                SolidCount++;
                _layerSolidCounts[ly]++;
                if (ly < MinLocalY) MinLocalY = ly;
                if (ly > MaxLocalY) MaxLocalY = ly;
            }
            else
            {
                SolidCount--;
                if (_layerSolidCounts[ly] > 0)
                {
                    _layerSolidCounts[ly]--;
                }

                if (SolidCount <= 0)
                {
                    SolidCount = 0;
                    MinLocalY = VoxelConstants.ChunkSize;
                    MaxLocalY = -1;
                }
                else if (_layerSolidCounts[ly] == 0 && (ly == MinLocalY || ly == MaxLocalY))
                {
                    RecomputeVerticalBounds();
                }
            }

            MeshDirty = true;
            ColliderDirty = true;
        }
        else if (VisualFieldsChanged(in oldCell, in cell))
        {
            MeshDirty = true;
        }

        return true;
    }

    public void MarkDirty(bool mesh = true, bool collider = false)
    {
        if (mesh) MeshDirty = true;
        if (collider) ColliderDirty = true;
    }

    public void MarkClean()
    {
        MeshDirty = false;
        ColliderDirty = false;
    }

    public void Clear()
    {
        Array.Clear(Cells, 0, Cells.Length);
        Array.Clear(_layerSolidCounts, 0, _layerSolidCounts.Length);
        bool hadSolids = SolidCount > 0;
        SolidCount = 0;
        MinLocalY = VoxelConstants.ChunkSize;
        MaxLocalY = -1;
        if (hadSolids)
        {
            MeshDirty = true;
            ColliderDirty = true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CellsEqual(in VoxelCell a, in VoxelCell b) =>
        a.Material == b.Material &&
        a.Hp == b.Hp &&
        a.ColorVar == b.ColorVar &&
        a.Flags == b.Flags &&
        a.UnitId == b.UnitId &&
        a.BuildingId == b.BuildingId &&
        a.Heat == b.Heat;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool VisualFieldsChanged(in VoxelCell a, in VoxelCell b) =>
        a.Material != b.Material ||
        a.ColorVar != b.ColorVar ||
        a.Flags != b.Flags;

    private void RecomputeVerticalBounds()
    {
        int minY = VoxelConstants.ChunkSize;
        int maxY = -1;
        for (int y = 0; y < VoxelConstants.ChunkSize; y++)
        {
            if (_layerSolidCounts[y] > 0)
            {
                if (y < minY) minY = y;
                maxY = y;
            }
        }
        MinLocalY = minY;
        MaxLocalY = maxY;
    }
}
