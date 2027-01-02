using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Pure-C# Teardown-grade 2D greedy voxel mesher + 3D greedy box collider decomposer.
/// Zero Godot imports so standalone .NET 8 unit tests &amp; benchmarks compile it directly.
///
/// CUSTOM0 channel contract (matched 1:1 by VoxelMeshBridge.cs &amp; assets/shaders/voxel_pbr.gdshader):
///   - X (r): Effective surface roughness [0..1] (base material roughness, slightly matted by soot)
///   - Y (g): Effective surface metallic  [0..1] (base material metallic, attenuated by soot)
///   - Z (b): Char level normalized       [0..1] (repChar / 15.0f; exact 0.0f when uncharred)
///   - W (a): Packed state flag           [0..1]:
///            0.00f = Normal
///            0.35f = IsStressed only
///            0.70f = IsBurning only
///            1.00f = IsBurning AND IsStressed
///
/// OpaqueColors channel contract:
///   - RGB: Deterministic per-voxel/brick/plank sRGB albedo from VoxelMaterialTable.EvaluateAlbedo
///   - A:   Baked 4-neighbor corner Ambient Occlusion in {0.42f, 0.64f, 0.83f, 1.0f}
///
/// OpaqueUvs channel contract:
///   - (u_voxels, v_voxels) in exact voxel units (1.0 = 0.125m) for moire-free micro-bevels &amp; mortar lines.
///
/// Triangle winding follows Godot 4 Forward+ front-face convention (clockwise when viewed from outside:
/// Vector3.Dot(Vector3.Cross(v2 - v0, v1 - v0), outwardNormal) &gt; 0).
/// </summary>
public static class VoxelGreedyMesher
{
    public const int MaxColliderBoxes = 24;
    public const int MaxIslandColliderBoxes = 48;

    public const float CustomFlagNone = 0.0f;
    public const float CustomFlagStressed = 0.35f;
    public const float CustomFlagBurning = 0.70f;
    public const float CustomFlagBurningAndStressed = 1.0f;

    private static readonly float[] AoLookup = [0.42f, 0.64f, 0.83f, 1.0f];

    private static readonly VoxelMeshData EmptyMesh = new();

    private readonly struct FaceDesc
    {
        public readonly int NAxis;
        public readonly int NSign;
        public readonly int UAxis;
        public readonly int VAxis;
        public readonly int Nx;
        public readonly int Ny;
        public readonly int Nz;
        public readonly int Ux;
        public readonly int Uy;
        public readonly int Uz;
        public readonly int Vx;
        public readonly int Vy;
        public readonly int Vz;
        public readonly Vector3 Normal;
        public readonly bool CwOrder; // True when Cross(V, U) == +Normal (Godot CW front face)

        public FaceDesc(int nAxis, int nSign, int uAxis, int vAxis, bool cwOrder)
        {
            NAxis = nAxis;
            NSign = nSign;
            UAxis = uAxis;
            VAxis = vAxis;
            CwOrder = cwOrder;

            Nx = nAxis == 0 ? nSign : 0;
            Ny = nAxis == 1 ? nSign : 0;
            Nz = nAxis == 2 ? nSign : 0;

            Ux = uAxis == 0 ? 1 : 0;
            Uy = uAxis == 1 ? 1 : 0;
            Uz = uAxis == 2 ? 1 : 0;

            Vx = vAxis == 0 ? 1 : 0;
            Vy = vAxis == 1 ? 1 : 0;
            Vz = vAxis == 2 ? 1 : 0;

            Normal = new Vector3(Nx, Ny, Nz);
        }
    }

    // All 6 faces verified so Cross(v2 - v0, v1 - v0) aligns strictly with outward Normal (Godot 4 CW front-face).
    // Vertical wall faces (+X,-X,+Z,-Z) keep U horizontal and V vertical (+Y) for consistent brick/plank UV lines.
    private static readonly FaceDesc[] Faces =
    [
        new FaceDesc(nAxis: 0, nSign: +1, uAxis: 2, vAxis: 1, cwOrder: true),  // +X: V(+Y) x U(+Z) = +X
        new FaceDesc(nAxis: 0, nSign: -1, uAxis: 2, vAxis: 1, cwOrder: false), // -X: V(+Y) x U(+Z) = +X = -N
        new FaceDesc(nAxis: 1, nSign: +1, uAxis: 0, vAxis: 2, cwOrder: true),  // +Y: V(+Z) x U(+X) = +Y
        new FaceDesc(nAxis: 1, nSign: -1, uAxis: 0, vAxis: 2, cwOrder: false), // -Y: V(+Z) x U(+X) = +Y = -N
        new FaceDesc(nAxis: 2, nSign: +1, uAxis: 0, vAxis: 1, cwOrder: false), // +Z: V(+Y) x U(+X) = -Z = -N
        new FaceDesc(nAxis: 2, nSign: -1, uAxis: 0, vAxis: 1, cwOrder: true),  // -Z: V(+Y) x U(+X) = -Z = +N
    ];

    private sealed class MeshScratch
    {
        public readonly VoxelCell[] ChunkPadded = new VoxelCell[(VoxelConstants.ChunkSize + 2) * (VoxelConstants.ChunkSize + 2) * (VoxelConstants.ChunkSize + 2)];
        public readonly bool[] ChunkOccupied = new bool[VoxelConstants.ChunkVolume];
        public uint[] Mask = new uint[VoxelConstants.ChunkSize * VoxelConstants.ChunkSize];

        public readonly List<Vector3> OpaquePos = new(512);
        public readonly List<Vector3> OpaqueNrm = new(512);
        public readonly List<Vector4> OpaqueCol = new(512);
        public readonly List<Vector4> OpaqueCustom0 = new(512);
        public readonly List<Vector2> OpaqueUv = new(512);
        public readonly List<Vector2> OpaqueUv2 = new(512);
        public readonly List<int> OpaqueIdx = new(768);

        public readonly List<Vector3> GlassPos = new(64);
        public readonly List<Vector3> GlassNrm = new(64);
        public readonly List<Vector4> GlassCol = new(64);
        public readonly List<int> GlassIdx = new(96);

        public void ClearMeshLists()
        {
            OpaquePos.Clear();
            OpaqueNrm.Clear();
            OpaqueCol.Clear();
            OpaqueCustom0.Clear();
            OpaqueUv.Clear();
            OpaqueUv2.Clear();
            OpaqueIdx.Clear();

            GlassPos.Clear();
            GlassNrm.Clear();
            GlassCol.Clear();
            GlassIdx.Clear();
        }

        public uint[] EnsureMaskCapacity(int size)
        {
            if (Mask.Length < size)
                Mask = new uint[size];
            return Mask;
        }
    }

    [ThreadStatic]
    private static MeshScratch? _scratch;

    private static MeshScratch GetScratch() => _scratch ??= new MeshScratch();

    /// <summary>
    /// Builds a 2D greedy-meshed static chunk mesh (chunk-local coordinates 0..2.0m) sampling
    /// cross-chunk neighbors seamlessly via <paramref name="world"/> so zero internal faces exist
    /// across chunk borders and corner AO interpolates smoothly across adjacent chunks.
    /// </summary>
    public static VoxelMeshData BuildChunkMesh(
        IVoxelGridAccess world,
        ChunkCoord chunkCoord,
        bool buildColliders = true,
        Func<int, int, int, float>? macroStressLookup = null)
    {
        ArgumentNullException.ThrowIfNull(world);

        const int cs = VoxelConstants.ChunkSize;
        const int pad = cs + 2;
        const int strideY = pad;
        const int strideZ = pad * pad;

        var scratch = GetScratch();
        VoxelCell[] padded = scratch.ChunkPadded;
        bool[] occupied = scratch.ChunkOccupied;

        int baseVx = chunkCoord.X << VoxelConstants.ChunkShift;
        int baseVy = chunkCoord.Y << VoxelConstants.ChunkShift;
        int baseVz = chunkCoord.Z << VoxelConstants.ChunkShift;

        int solidCount = 0;
        int minX = cs, minY = cs, minZ = cs;
        int maxX = -1, maxY = -1, maxZ = -1;

        if (buildColliders)
            Array.Clear(occupied, 0, occupied.Length);

        // Pass 1: Sample interior 16x16x16 voxels and compute tight occupied bounds
        for (int lz = 0; lz < cs; lz++)
        {
            int wz = baseVz + lz;
            int padZOff = (lz + 1) * strideZ;
            int occZOff = lz * cs * cs;
            for (int ly = 0; ly < cs; ly++)
            {
                int wy = baseVy + ly;
                int padYZOff = padZOff + (ly + 1) * strideY;
                int occYZOff = occZOff + ly * cs;
                for (int lx = 0; lx < cs; lx++)
                {
                    VoxelCell cell = world.GetVoxel(new VoxelCoord(baseVx + lx, wy, wz));
                    padded[padYZOff + (lx + 1)] = cell;

                    if (cell.IsSolid)
                    {
                        solidCount++;
                        if (buildColliders)
                            occupied[occYZOff + lx] = true;

                        if (lx < minX) minX = lx;
                        if (lx > maxX) maxX = lx;
                        if (ly < minY) minY = ly;
                        if (ly > maxY) maxY = ly;
                        if (lz < minZ) minZ = lz;
                        if (lz > maxZ) maxZ = lz;
                    }
                }
            }
        }

        if (solidCount == 0)
            return EmptyMesh;

        // Pass 2: Populate 1-voxel exterior halo around occupied bounds for seamless cross-chunk
        // face culling AND cross-chunk 4-neighbor corner AO.
        int hxMin = minX - 1;
        int hxMax = maxX + 1;
        int hyMin = minY - 1;
        int hyMax = maxY + 1;
        int hzMin = minZ - 1;
        int hzMax = maxZ + 1;

        for (int z = hzMin; z <= hzMax; z++)
        {
            bool zOuter = z < 0 || z >= cs;
            int padZOff = (z + 1) * strideZ;
            int wz = baseVz + z;
            for (int y = hyMin; y <= hyMax; y++)
            {
                bool yzOuter = zOuter || y < 0 || y >= cs;
                int padYZOff = padZOff + (y + 1) * strideY;
                int wy = baseVy + y;

                if (yzOuter)
                {
                    for (int x = hxMin; x <= hxMax; x++)
                    {
                        padded[padYZOff + (x + 1)] = world.GetVoxel(new VoxelCoord(baseVx + x, wy, wz));
                    }
                }
                else
                {
                    if (hxMin < 0)
                        padded[padYZOff + (hxMin + 1)] = world.GetVoxel(new VoxelCoord(baseVx + hxMin, wy, wz));
                    if (hxMax >= cs)
                        padded[padYZOff + (hxMax + 1)] = world.GetVoxel(new VoxelCoord(baseVx + hxMax, wy, wz));
                }
            }
        }

        scratch.ClearMeshLists();

        GreedyMeshVolume(
            padded,
            cs, cs, cs,
            minX, maxX, minY, maxY, minZ, maxZ,
            Vector3.Zero,
            scratch,
            baseVx, baseVy, baseVz,
            macroStressLookup);

        VoxelColliderBox[] colliders = buildColliders
            ? BuildGreedyBoxCollidersInternal(occupied, cs, cs, cs, minX, maxX, minY, maxY, minZ, maxZ, Vector3.Zero, MaxColliderBoxes, preserveAirGaps: true)
            : Array.Empty<VoxelColliderBox>();

        return BuildResult(scratch, colliders);
    }

    /// <summary>
    /// Builds a 2D greedy-meshed local grid mesh + merged 3D box colliders for any dynamic
    /// VoxelIslandBody, shifted by <paramref name="localComOffset"/> so the mesh origin aligns
    /// with the RigidBody3D's exact Center of Mass.
    /// </summary>
    public static VoxelMeshData BuildLocalGridMesh(
        ReadOnlySpan<(VoxelCoord LocalCoord, VoxelCell Cell)> voxels,
        VoxelCoord boundsSize,
        Vector3 localComOffset,
        bool buildColliders = true,
        int? maxColliderBoxesOverride = null)
    {
        if (voxels.IsEmpty)
            return EmptyMesh;

        // Compute exact tight bounds of solid voxels (guards against undersized/oversized boundsSize or shifted coords)
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        int solidCount = 0;
        int opaqueCount = 0;

        for (int i = 0; i < voxels.Length; i++)
        {
            if (!voxels[i].Cell.IsSolid)
                continue;

            var c = voxels[i].LocalCoord;
            if (c.X < minX) minX = c.X;
            if (c.X > maxX) maxX = c.X;
            if (c.Y < minY) minY = c.Y;
            if (c.Y > maxY) maxY = c.Y;
            if (c.Z < minZ) minZ = c.Z;
            if (c.Z > maxZ) maxZ = c.Z;
            solidCount++;
            if (voxels[i].Cell.Material != VoxelMaterial.Glass)
                opaqueCount++;
        }

        if (solidCount == 0)
            return EmptyMesh;

        int sx = maxX - minX + 1;
        int sy = maxY - minY + 1;
        int sz = maxZ - minZ + 1;

        int px = sx + 2;
        int py = sy + 2;
        int pz = sz + 2;
        int strideY = px;
        int strideZ = px * py;

        var padded = new VoxelCell[px * py * pz];
        bool[]? occupied = buildColliders ? new bool[sx * sy * sz] : null;
        bool excludeFragileGlassFromCollider = opaqueCount > 0;

        for (int i = 0; i < voxels.Length; i++)
        {
            var entry = voxels[i];
            if (!entry.Cell.IsSolid)
                continue;

            int lx = entry.LocalCoord.X - minX;
            int ly = entry.LocalCoord.Y - minY;
            int lz = entry.LocalCoord.Z - minZ;

            padded[(lz + 1) * strideZ + (ly + 1) * strideY + (lx + 1)] = entry.Cell;
            if (occupied != null && (!excludeFragileGlassFromCollider || entry.Cell.Material != VoxelMaterial.Glass))
                occupied[(lz * sy + ly) * sx + lx] = true;
        }

        // Shift origin from tight minCoord into COM-centered local space
        Vector3 originOffset = new Vector3(
            minX * VoxelConstants.VoxelSize,
            minY * VoxelConstants.VoxelSize,
            minZ * VoxelConstants.VoxelSize) - localComOffset;

        var scratch = GetScratch();
        scratch.ClearMeshLists();

        GreedyMeshVolume(
            padded,
            sx, sy, sz,
            0, sx - 1, 0, sy - 1, 0, sz - 1,
            originOffset,
            scratch);

        int maxBoxes = maxColliderBoxesOverride.HasValue
            ? Math.Max(1, maxColliderBoxesOverride.Value)
            : (solidCount >= 180 ? MaxIslandColliderBoxes : MaxColliderBoxes);
        VoxelColliderBox[] colliders = occupied != null
            ? BuildGreedyBoxCollidersInternal(occupied, sx, sy, sz, 0, sx - 1, 0, sy - 1, 0, sz - 1, originOffset, maxBoxes, preserveAirGaps: true)
            : Array.Empty<VoxelColliderBox>();

        return BuildResult(scratch, colliders);
    }

    /// <summary>
    /// Runs a 3D greedy box-merging sweep over a solid occupancy grid (<paramref name="occupied"/>
    /// indexed as <c>(z * sizeY + y) * sizeX + x</c>), coalescing smoothly to at most
    /// <paramref name="maxBoxes"/> tight bounding boxes.
    /// </summary>
    public static VoxelColliderBox[] BuildGreedyBoxColliders(
        ReadOnlySpan<bool> occupied,
        int sizeX,
        int sizeY,
        int sizeZ,
        Vector3 gridOriginOffsetMeters,
        int maxBoxes = MaxColliderBoxes,
        bool preserveAirGaps = false)
    {
        if (sizeX <= 0 || sizeY <= 0 || sizeZ <= 0 || occupied.Length < sizeX * sizeY * sizeZ)
            return Array.Empty<VoxelColliderBox>();

        bool[] copy = new bool[sizeX * sizeY * sizeZ];
        occupied.Slice(0, copy.Length).CopyTo(copy);

        int minX = sizeX, minY = sizeY, minZ = sizeZ;
        int maxX = -1, maxY = -1, maxZ = -1;

        for (int z = 0; z < sizeZ; z++)
        {
            int zOff = z * sizeY * sizeX;
            for (int y = 0; y < sizeY; y++)
            {
                int yzOff = zOff + y * sizeX;
                for (int x = 0; x < sizeX; x++)
                {
                    if (!copy[yzOff + x]) continue;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                    if (z < minZ) minZ = z;
                    if (z > maxZ) maxZ = z;
                }
            }
        }

        if (maxX < minX)
            return Array.Empty<VoxelColliderBox>();

        return BuildGreedyBoxCollidersInternal(
            copy, sizeX, sizeY, sizeZ,
            minX, maxX, minY, maxY, minZ, maxZ,
            gridOriginOffsetMeters,
            Math.Max(1, maxBoxes),
            preserveAirGaps);
    }

    /// <summary>
    /// Packs the per-voxel simulation flags into the CUSTOM0.a float channel.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float PackCustomStateFlag(bool isBurning, bool isStressed)
    {
        if (isBurning)
            return isStressed ? CustomFlagBurningAndStressed : CustomFlagBurning;
        return isStressed ? CustomFlagStressed : CustomFlagNone;
    }

    private static void GreedyMeshVolume(
        VoxelCell[] padded,
        int sx, int sy, int sz,
        int minX, int maxX,
        int minY, int maxY,
        int minZ, int maxZ,
        Vector3 originOffset,
        MeshScratch scratch,
        int baseVx = 0,
        int baseVy = 0,
        int baseVz = 0,
        Func<int, int, int, float>? macroStressLookup = null)
    {
        int px = sx + 2;
        int py = sy + 2;
        int strideY = px;
        int strideZ = px * py;

        ReadOnlySpan<int> dims = [sx, sy, sz];
        ReadOnlySpan<int> mins = [minX, minY, minZ];
        ReadOnlySpan<int> maxs = [maxX, maxY, maxZ];
        ReadOnlySpan<int> strides = [1, strideY, strideZ];

        for (int f = 0; f < Faces.Length; f++)
        {
            ref readonly var face = ref Faces[f];

            int sizeU = dims[face.UAxis];
            int sizeV = dims[face.VAxis];
            int minD = mins[face.NAxis];
            int maxD = maxs[face.NAxis];
            int minU = mins[face.UAxis];
            int maxU = maxs[face.UAxis];
            int minV = mins[face.VAxis];
            int maxV = maxs[face.VAxis];

            int stepD = strides[face.NAxis];
            int stepU = strides[face.UAxis];
            int stepV = strides[face.VAxis];
            int stepFront = face.NSign * stepD;

            uint[] mask = scratch.EnsureMaskCapacity(sizeU * sizeV);

            for (int d = minD; d <= maxD; d++)
            {
                bool anyExposed = false;
                int baseDIdx = (d + 1) * stepD;

                // 1) Build 2D face-key mask for this slice (only over tight occupied [minU..maxU] x [minV..maxV])
                for (int v = minV; v <= maxV; v++)
                {
                    int maskRow = v * sizeU;
                    int dvIdx = baseDIdx + (v + 1) * stepV;

                    for (int u = minU; u <= maxU; u++)
                    {
                        int cellIdx = dvIdx + (u + 1) * stepU;
                        VoxelCell cell = padded[cellIdx];
                        if (cell.IsAir || IsTireWedge(cell))
                        {
                            mask[maskRow + u] = 0u;
                            continue;
                        }

                        int frontIdx = cellIdx + stepFront;
                        VoxelCell front = padded[frontIdx];

                        bool frontBlocks = front.IsOpaque && !IsTireWedge(front);
                        bool exposed = cell.IsOpaque ? !frontBlocks : front.IsAir;
                        if (!exposed)
                        {
                            mask[maskRow + u] = 0u;
                            continue;
                        }

                        // Sample 8 tangent neighbors around front cell for 4-corner smooth voxel AO
                        bool nUm = padded[frontIdx - stepU].IsOpaque;
                        bool nUp = padded[frontIdx + stepU].IsOpaque;
                        bool nVm = padded[frontIdx - stepV].IsOpaque;
                        bool nVp = padded[frontIdx + stepV].IsOpaque;

                        bool nUmVm = padded[frontIdx - stepU - stepV].IsOpaque;
                        bool nUpVm = padded[frontIdx + stepU - stepV].IsOpaque;
                        bool nUpVp = padded[frontIdx + stepU + stepV].IsOpaque;
                        bool nUmVp = padded[frontIdx - stepU + stepV].IsOpaque;

                        int ao0 = ComputeVertexAo(nUm, nVm, nUmVm); // corner (u0,   v0)
                        int ao1 = ComputeVertexAo(nUp, nVm, nUpVm); // corner (u0+w, v0)
                        int ao2 = ComputeVertexAo(nUp, nVp, nUpVp); // corner (u0+w, v0+h)
                        int ao3 = ComputeVertexAo(nUm, nVp, nUmVp); // corner (u0,   v0+h)

                        uint stressBucket = cell.IsStressed ? 14u : 0u;
                        if (macroStressLookup != null)
                        {
                            int lx = face.NAxis == 0 ? d : (face.UAxis == 0 ? u : v);
                            int ly = face.NAxis == 1 ? d : (face.UAxis == 1 ? u : v);
                            int lz = face.NAxis == 2 ? d : (face.UAxis == 2 ? u : v);
                            float r = macroStressLookup((baseVx + lx) >> 2, (baseVy + ly) >> 2, (baseVz + lz) >> 2);
                            if (cell.IsStressed && r < 0.86f) r = 0.86f;
                            stressBucket = (uint)Math.Clamp((int)MathF.Round(r * 15.0f), 0, 15);
                        }

                        // Greedy merge key (28 bits used of 32):
                        //   bits  0..4 : Material (5 bits, 0..31)
                        //   bits  5..8 : ColorBucket = ColorVar >> 4 (4 bits)
                        //   bits  9..11: CharBucket = CharLevel >> 1 (3 bits)
                        //   bits 12..13: SootLevel (2 bits)
                        //   bit  14    : IsBurning (1 bit)
                        //   bit  15    : IsStressed (1 bit)
                        //   bits 16..23: AO4Tuple (8 bits)
                        //   bits 24..27: StressBucket (4 bits, 0..15 continuous loadRatio)
                        uint key =
                            ((uint)cell.Material & 0x1Fu) |
                            ((uint)(cell.ColorVar >> 4) << 5) |
                            ((uint)(cell.CharLevel >> 1) << 9) |
                            ((uint)cell.SootLevel << 12) |
                            (cell.IsBurning ? (1u << 14) : 0u) |
                            (cell.IsStressed ? (1u << 15) : 0u) |
                            ((uint)ao0 << 16) |
                            ((uint)ao1 << 18) |
                            ((uint)ao2 << 20) |
                            ((uint)ao3 << 22) |
                            (stressBucket << 24);

                        mask[maskRow + u] = key;
                        anyExposed = true;
                    }
                }

                if (!anyExposed)
                    continue;

                int planeD = face.NSign > 0 ? d + 1 : d;

                // 2) Greedy 2D maximal rectangle merge over the slice mask
                for (int v = minV; v <= maxV; v++)
                {
                    int maskRow = v * sizeU;
                    for (int u = minU; u <= maxU; u++)
                    {
                        uint key = mask[maskRow + u];
                        if (key == 0u)
                            continue;

                        // Expand width along +U
                        int w = 1;
                        while (u + w <= maxU && mask[maskRow + u + w] == key)
                            w++;

                        // Expand height along +V
                        int h = 1;
                        while (v + h <= maxV)
                        {
                            int nextRow = (v + h) * sizeU + u;
                            bool rowMatches = true;
                            for (int k = 0; k < w; k++)
                            {
                                if (mask[nextRow + k] != key)
                                {
                                    rowMatches = false;
                                    break;
                                }
                            }
                            if (!rowMatches)
                                break;
                            h++;
                        }

                        // Clear merged rectangle in mask
                        for (int dv = 0; dv < h; dv++)
                        {
                            int clearRow = (v + dv) * sizeU + u;
                            for (int du = 0; du < w; du++)
                                mask[clearRow + du] = 0u;
                        }

                        EmitQuad(in face, planeD, u, v, w, h, key, originOffset, scratch);

                        u += w - 1;
                    }
                }
            }
        }

        // Pass 2: Emit true 45-degree beveled diagonal wheel wedges for RubberTire corners (ColorVar 241..248)
        EmitDiagonalWheelWedges(padded, sx, sy, sz, minX, maxX, minY, maxY, minZ, maxZ, originOffset, scratch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsTireWedge(VoxelCell c) =>
        c.Material == VoxelMaterial.RubberTire && c.ColorVar >= 241 && c.ColorVar <= 248;

    private static void EmitDiagonalWheelWedges(
        VoxelCell[] padded,
        int sx, int sy, int sz,
        int minX, int maxX, int minY, int maxY, int minZ, int maxZ,
        Vector3 originOffset,
        MeshScratch scratch)
    {
        int px = sx + 2;
        int py = sy + 2;
        int strideY = px;
        int strideZ = px * py;
        const float s = VoxelConstants.VoxelSize;

        for (int z = minZ; z <= maxZ; z++)
        {
            int zOff = (z + 1) * strideZ;
            for (int y = minY; y <= maxY; y++)
            {
                int yzOff = zOff + (y + 1) * strideY;
                for (int x = minX; x <= maxX; x++)
                {
                    VoxelCell cell = padded[yzOff + (x + 1)];
                    if (!IsTireWedge(cell)) continue;

                    Vector3 b = new Vector3(x * s, y * s, z * s) + originOffset;
                    Vector3 albedo = VoxelMaterialTable.EvaluateAlbedo(cell.Material, 90, cell.CharLevel, cell.SootLevel);
                    ref readonly var props = ref VoxelMaterialTable.Get(cell.Material);
                    Vector4 custom0 = new(props.Roughness, props.Metallic, cell.CharLevel / 15.0f, PackCustomStateFlag(cell.IsBurning, cell.IsStressed));
                    Vector2 uv2 = new((int)cell.Material / 31.0f, cell.IsStressed ? 14f / 15f : 0f);

                    // 241..244: Z-axle wheel (bevel slope in XY plane); 245..248: X-axle wheel (bevel slope in ZY plane)
                    int code = cell.ColorVar - 241; // 0..7
                    bool zAxle = code < 4;
                    int corner = code & 3; // 0: +A,+Y cut; 1: -A,+Y cut; 2: +A,-Y cut; 3: -A,-Y cut

                    // Build the 3 vertices (q0, q1, q2) of the right triangle in the (A, Y) plane, where A = X (zAxle) or Z (!zAxle)
                    // corner 0 (+A,+Y outer clipped -> triangle keeps (0,0), (s,0), (0,s), diagonal faces (+A,+Y))
                    // corner 1 (-A,+Y outer clipped -> triangle keeps (0,0), (s,0), (s,s), diagonal faces (-A,+Y))
                    // corner 2 (+A,-Y outer clipped -> triangle keeps (0,0), (s,s), (0,s), diagonal faces (+A,-Y))
                    // corner 3 (-A,-Y outer clipped -> triangle keeps (s,0), (s,s), (0,s), diagonal faces (-A,-Y))
                    Vector2 t0, t1, t2, diagN2;
                    switch (corner)
                    {
                        case 0: t0 = new(0, 0); t1 = new(s, 0); t2 = new(0, s); diagN2 = Vector2.Normalize(new(1, 1)); break;
                        case 1: t0 = new(0, 0); t1 = new(s, 0); t2 = new(s, s); diagN2 = Vector2.Normalize(new(-1, 1)); break;
                        case 2: t0 = new(0, 0); t1 = new(s, s); t2 = new(0, s); diagN2 = Vector2.Normalize(new(1, -1)); break;
                        default: t0 = new(s, 0); t1 = new(s, s); t2 = new(0, s); diagN2 = Vector2.Normalize(new(-1, -1)); break;
                    }

                    Vector3 MakePt(Vector2 ay, float depth) => zAxle
                        ? new Vector3(b.X + ay.X, b.Y + ay.Y, b.Z + depth)
                        : new Vector3(b.X + depth, b.Y + ay.Y, b.Z + ay.X);

                    Vector3 f0 = MakePt(t0, 0f);
                    Vector3 f1 = MakePt(t1, 0f);
                    Vector3 f2 = MakePt(t2, 0f);
                    Vector3 r0 = MakePt(t0, s);
                    Vector3 r1 = MakePt(t1, s);
                    Vector3 r2 = MakePt(t2, s);

                    Vector3 capNegN = zAxle ? -Vector3.UnitZ : -Vector3.UnitX;
                    Vector3 capPosN = zAxle ? Vector3.UnitZ : Vector3.UnitX;
                    Vector3 slopeN = zAxle ? new Vector3(diagN2.X, diagN2.Y, 0f) : new Vector3(0f, diagN2.Y, diagN2.X);

                    // Two triangular side caps (tire sidewall faces)
                    EmitWedgeTri(scratch, f0, f1, f2, capNegN, albedo, custom0, uv2);
                    EmitWedgeTri(scratch, r0, r1, r2, capPosN, albedo, custom0, uv2);

                    // Sloped 45° outer diagonal tire tread quad (always between the two non-right-angle vertices!)
                    Vector3 dA0, dB0, dA1, dB1;
                    Vector3 o1A0, o1B0, o1A1, o1B1, o1N;
                    Vector3 o2A0, o2B0, o2A1, o2B1, o2N;
                    switch (corner)
                    {
                        case 0: // right angle at (0,0)=t0; hypotenuse t1-t2
                            dA0 = f1; dB0 = f2; dA1 = r1; dB1 = r2;
                            o1A0 = f0; o1B0 = f1; o1A1 = r0; o1B1 = r1; o1N = -Vector3.UnitY;
                            o2A0 = f0; o2B0 = f2; o2A1 = r0; o2B1 = r2; o2N = zAxle ? -Vector3.UnitX : -Vector3.UnitZ;
                            break;
                        case 1: // right angle at (s,0)=t1; hypotenuse t0-t2
                            dA0 = f0; dB0 = f2; dA1 = r0; dB1 = r2;
                            o1A0 = f0; o1B0 = f1; o1A1 = r0; o1B1 = r1; o1N = -Vector3.UnitY;
                            o2A0 = f1; o2B0 = f2; o2A1 = r1; o2B1 = r2; o2N = zAxle ? Vector3.UnitX : Vector3.UnitZ;
                            break;
                        case 2: // right angle at (0,s)=t2; hypotenuse t0-t1
                            dA0 = f0; dB0 = f1; dA1 = r0; dB1 = r1;
                            o1A0 = f2; o1B0 = f1; o1A1 = r2; o1B1 = r1; o1N = Vector3.UnitY;
                            o2A0 = f0; o2B0 = f2; o2A1 = r0; o2B1 = r2; o2N = zAxle ? -Vector3.UnitX : -Vector3.UnitZ;
                            break;
                        default: // right angle at (s,s)=t1; hypotenuse t0-t2
                            dA0 = f0; dB0 = f2; dA1 = r0; dB1 = r2;
                            o1A0 = f1; o1B0 = f2; o1A1 = r1; o1B1 = r2; o1N = Vector3.UnitY;
                            o2A0 = f0; o2B0 = f1; o2A1 = r0; o2B1 = r1; o2N = zAxle ? Vector3.UnitX : Vector3.UnitZ;
                            break;
                    }

                    // 45° diagonal bevel face + 2 orthogonal inner faces
                    EmitWedgeQuad(scratch, dA0, dB0, dB1, dA1, slopeN, albedo, custom0, uv2);
                    EmitWedgeQuad(scratch, o1A0, o1B0, o1B1, o1A1, o1N, albedo, custom0, uv2);
                    EmitWedgeQuad(scratch, o2A0, o2B0, o2B1, o2A1, o2N, albedo, custom0, uv2);
                }
            }
        }
    }

    private static void EmitWedgeQuad(
        MeshScratch scratch,
        Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
        Vector3 outwardNormal,
        Vector3 albedo, Vector4 custom0, Vector2 uv2)
    {
        EmitWedgeTri(scratch, p0, p1, p2, outwardNormal, albedo, custom0, uv2);
        EmitWedgeTri(scratch, p0, p2, p3, outwardNormal, albedo, custom0, uv2);
    }

    private static void EmitWedgeTri(
        MeshScratch scratch,
        Vector3 a, Vector3 b, Vector3 c,
        Vector3 outwardNormal,
        Vector3 albedo, Vector4 custom0, Vector2 uv2)
    {
        // Godot ArrayMesh CW front-face convention: Cross(c - a, b - a) aligns with +outwardNormal
        if (Vector3.Dot(Vector3.Cross(c - a, b - a), outwardNormal) < 0f)
            (b, c) = (c, b);

        int idx = scratch.OpaquePos.Count;
        scratch.OpaquePos.Add(a);
        scratch.OpaquePos.Add(b);
        scratch.OpaquePos.Add(c);
        scratch.OpaqueNrm.Add(outwardNormal);
        scratch.OpaqueNrm.Add(outwardNormal);
        scratch.OpaqueNrm.Add(outwardNormal);
        Vector4 col = new(albedo, 0.92f);
        scratch.OpaqueCol.Add(col);
        scratch.OpaqueCol.Add(col);
        scratch.OpaqueCol.Add(col);
        scratch.OpaqueCustom0.Add(custom0);
        scratch.OpaqueCustom0.Add(custom0);
        scratch.OpaqueCustom0.Add(custom0);
        scratch.OpaqueUv.Add(new Vector2(0f, 0f));
        scratch.OpaqueUv.Add(new Vector2(1f, 0f));
        scratch.OpaqueUv.Add(new Vector2(0f, 1f));
        scratch.OpaqueUv2.Add(uv2);
        scratch.OpaqueUv2.Add(uv2);
        scratch.OpaqueUv2.Add(uv2);
        scratch.OpaqueIdx.Add(idx);
        scratch.OpaqueIdx.Add(idx + 1);
        scratch.OpaqueIdx.Add(idx + 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeVertexAo(bool side1, bool side2, bool corner)
    {
        if (side1 && side2)
            return 0;
        return 3 - ((side1 ? 1 : 0) + (side2 ? 1 : 0) + (corner ? 1 : 0));
    }

    private static void EmitQuad(
        in FaceDesc face,
        int planeD,
        int u0,
        int v0,
        int w,
        int h,
        uint key,
        Vector3 originOffset,
        MeshScratch scratch)
    {
        VoxelMaterial mat = (VoxelMaterial)(key & 0x1Fu);
        int colorBucket = (int)((key >> 5) & 0x0Fu);
        int charBucket = (int)((key >> 9) & 0x07u);
        int sootLevel = (int)((key >> 12) & 0x03u);
        bool isBurning = ((key >> 14) & 0x01u) != 0u;
        bool isStressed = ((key >> 15) & 0x01u) != 0u;

        int ao0Idx = (int)((key >> 16) & 0x03u);
        int ao1Idx = (int)((key >> 18) & 0x03u);
        int ao2Idx = (int)((key >> 20) & 0x03u);
        int ao3Idx = (int)((key >> 22) & 0x03u);
        int stressBucket = (int)((key >> 24) & 0x0Fu);

        float ao0 = AoLookup[ao0Idx];
        float ao1 = AoLookup[ao1Idx];
        float ao2 = AoLookup[ao2Idx];
        float ao3 = AoLookup[ao3Idx];

        // Deterministic bucket representatives (0..255 for color, exact 0 for uncharred and 15 at max char)
        byte repColorVar = (byte)(colorBucket * 17);
        int repCharLevel = charBucket == 0 ? 0 : Math.Min(15, (charBucket << 1) + 1);

        Vector3 albedo = VoxelMaterialTable.EvaluateAlbedo(mat, repColorVar, repCharLevel, sootLevel);

        // Compute 4 corner positions in meters
        const float s = VoxelConstants.VoxelSize;
        Vector3 p0 = MakeCornerPosition(in face, planeD, u0, v0, s, originOffset);
        Vector3 p1 = MakeCornerPosition(in face, planeD, u0 + w, v0, s, originOffset);
        Vector3 p2 = MakeCornerPosition(in face, planeD, u0 + w, v0 + h, s, originOffset);
        Vector3 p3 = MakeCornerPosition(in face, planeD, u0, v0 + h, s, originOffset);

        // Flip diagonal when ao0 + ao2 < ao1 + ao3 so AO interpolation is 100% symmetric (zero anisotropy)
        bool flipDiag = (ao0Idx + ao2Idx) < (ao1Idx + ao3Idx);

        if (mat == VoxelMaterial.Glass)
        {
            int baseIdx = scratch.GlassPos.Count;
            scratch.GlassPos.Add(p0);
            scratch.GlassPos.Add(p1);
            scratch.GlassPos.Add(p2);
            scratch.GlassPos.Add(p3);

            Vector3 nrm = face.Normal;
            scratch.GlassNrm.Add(nrm);
            scratch.GlassNrm.Add(nrm);
            scratch.GlassNrm.Add(nrm);
            scratch.GlassNrm.Add(nrm);

            scratch.GlassCol.Add(new Vector4(albedo, ao0));
            scratch.GlassCol.Add(new Vector4(albedo, ao1));
            scratch.GlassCol.Add(new Vector4(albedo, ao2));
            scratch.GlassCol.Add(new Vector4(albedo, ao3));

            AppendQuadIndices(scratch.GlassIdx, baseIdx, face.CwOrder, flipDiag);
            return;
        }

        // Opaque voxel surface
        ref readonly var props = ref VoxelMaterialTable.Get(mat);
        float sootT = sootLevel / 3.0f;
        float roughness = Math.Clamp(props.Roughness + (0.95f - props.Roughness) * sootT * 0.65f, 0.04f, 1.0f);
        float metallic = Math.Clamp(props.Metallic * (1.0f - sootT * 0.65f), 0.0f, 1.0f);
        float charNorm = repCharLevel / 15.0f;
        float stateFlag = PackCustomStateFlag(isBurning, isStressed);
        Vector4 custom0 = new(roughness, metallic, charNorm, stateFlag);
        Vector2 uv2 = new((int)mat / 31.0f, stressBucket / 15.0f);

        int oBase = scratch.OpaquePos.Count;
        scratch.OpaquePos.Add(p0);
        scratch.OpaquePos.Add(p1);
        scratch.OpaquePos.Add(p2);
        scratch.OpaquePos.Add(p3);

        Vector3 oNrm = face.Normal;
        scratch.OpaqueNrm.Add(oNrm);
        scratch.OpaqueNrm.Add(oNrm);
        scratch.OpaqueNrm.Add(oNrm);
        scratch.OpaqueNrm.Add(oNrm);

        scratch.OpaqueCol.Add(new Vector4(albedo, ao0));
        scratch.OpaqueCol.Add(new Vector4(albedo, ao1));
        scratch.OpaqueCol.Add(new Vector4(albedo, ao2));
        scratch.OpaqueCol.Add(new Vector4(albedo, ao3));

        scratch.OpaqueCustom0.Add(custom0);
        scratch.OpaqueCustom0.Add(custom0);
        scratch.OpaqueCustom0.Add(custom0);
        scratch.OpaqueCustom0.Add(custom0);

        // Voxel-unit UVs preserve exact integer voxel grid lines even across greedy-merged quads
        scratch.OpaqueUv.Add(new Vector2(u0, v0));
        scratch.OpaqueUv.Add(new Vector2(u0 + w, v0));
        scratch.OpaqueUv.Add(new Vector2(u0 + w, v0 + h));
        scratch.OpaqueUv.Add(new Vector2(u0, v0 + h));

        // UV2 carries exact material ID (for per-material procedural PBR textures) + continuous structural loadRatio
        scratch.OpaqueUv2.Add(uv2);
        scratch.OpaqueUv2.Add(uv2);
        scratch.OpaqueUv2.Add(uv2);
        scratch.OpaqueUv2.Add(uv2);

        AppendQuadIndices(scratch.OpaqueIdx, oBase, face.CwOrder, flipDiag);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 MakeCornerPosition(
        in FaceDesc face,
        int planeD,
        int u,
        int v,
        float voxelSize,
        Vector3 originOffset)
    {
        float x = (face.NAxis == 0 ? planeD : (face.UAxis == 0 ? u : v)) * voxelSize + originOffset.X;
        float y = (face.NAxis == 1 ? planeD : (face.UAxis == 1 ? u : v)) * voxelSize + originOffset.Y;
        float z = (face.NAxis == 2 ? planeD : (face.UAxis == 2 ? u : v)) * voxelSize + originOffset.Z;
        return new Vector3(x, y, z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendQuadIndices(List<int> indices, int b, bool cwOrder, bool flipDiag)
    {
        if (!flipDiag)
        {
            // Diagonal 0-2
            if (cwOrder)
            {
                indices.Add(b + 0); indices.Add(b + 1); indices.Add(b + 2);
                indices.Add(b + 0); indices.Add(b + 2); indices.Add(b + 3);
            }
            else
            {
                indices.Add(b + 0); indices.Add(b + 2); indices.Add(b + 1);
                indices.Add(b + 0); indices.Add(b + 3); indices.Add(b + 2);
            }
        }
        else
        {
            // Diagonal 1-3
            if (cwOrder)
            {
                indices.Add(b + 1); indices.Add(b + 2); indices.Add(b + 3);
                indices.Add(b + 1); indices.Add(b + 3); indices.Add(b + 0);
            }
            else
            {
                indices.Add(b + 1); indices.Add(b + 3); indices.Add(b + 2);
                indices.Add(b + 1); indices.Add(b + 0); indices.Add(b + 3);
            }
        }
    }

    private struct IntBox
    {
        public int MinX, MinY, MinZ;
        public int MaxX, MaxY, MaxZ; // exclusive
        public int FilledVoxels;

        public readonly int Volume => (MaxX - MinX) * (MaxY - MinY) * (MaxZ - MinZ);

        public static IntBox Union(in IntBox a, in IntBox b) => new()
        {
            MinX = Math.Min(a.MinX, b.MinX),
            MinY = Math.Min(a.MinY, b.MinY),
            MinZ = Math.Min(a.MinZ, b.MinZ),
            MaxX = Math.Max(a.MaxX, b.MaxX),
            MaxY = Math.Max(a.MaxY, b.MaxY),
            MaxZ = Math.Max(a.MaxZ, b.MaxZ),
            FilledVoxels = a.FilledVoxels + b.FilledVoxels
        };
    }

    private static VoxelColliderBox[] BuildGreedyBoxCollidersInternal(
        bool[] occupied,
        int sx, int sy, int sz,
        int minX, int maxX,
        int minY, int maxY,
        int minZ, int maxZ,
        Vector3 originOffset,
        int maxBoxes,
        bool preserveAirGaps = false)
    {
        var boxes = new List<IntBox>(32);
        int planeSize = sx * sy;

        // 3D maximal box sweep: expand +X, then +Z, then +Y (optimal for horizontal slabs & walls)
        for (int y = minY; y <= maxY; y++)
        {
            for (int z = minZ; z <= maxZ; z++)
            {
                int rowBase = z * planeSize + y * sx;
                for (int x = minX; x <= maxX; x++)
                {
                    if (!occupied[rowBase + x])
                        continue;

                    // Expand +X
                    int xEnd = x + 1;
                    while (xEnd <= maxX && occupied[rowBase + xEnd])
                        xEnd++;

                    // Expand +Z
                    int zEnd = z + 1;
                    while (zEnd <= maxZ)
                    {
                        int nextZRow = zEnd * planeSize + y * sx;
                        bool rowFull = true;
                        for (int ix = x; ix < xEnd; ix++)
                        {
                            if (!occupied[nextZRow + ix])
                            {
                                rowFull = false;
                                break;
                            }
                        }
                        if (!rowFull)
                            break;
                        zEnd++;
                    }

                    // Expand +Y
                    int yEnd = y + 1;
                    while (yEnd <= maxY)
                    {
                        bool layerFull = true;
                        for (int iz = z; iz < zEnd && layerFull; iz++)
                        {
                            int yzOff = iz * planeSize + yEnd * sx;
                            for (int ix = x; ix < xEnd; ix++)
                            {
                                if (!occupied[yzOff + ix])
                                {
                                    layerFull = false;
                                    break;
                                }
                            }
                        }
                        if (!layerFull)
                            break;
                        yEnd++;
                    }

                    // Mark consumed voxels as false in-place
                    for (int iy = y; iy < yEnd; iy++)
                    {
                        for (int iz = z; iz < zEnd; iz++)
                        {
                            int clearOff = iz * planeSize + iy * sx;
                            for (int ix = x; ix < xEnd; ix++)
                                occupied[clearOff + ix] = false;
                        }
                    }

                    int vol = (xEnd - x) * (yEnd - y) * (zEnd - z);
                    boxes.Add(new IntBox
                    {
                        MinX = x,
                        MinY = y,
                        MinZ = z,
                        MaxX = xEnd,
                        MaxY = yEnd,
                        MaxZ = zEnd,
                        FilledVoxels = vol
                    });

                    x = xEnd - 1;
                }
            }
        }

        if (boxes.Count == 0)
            return Array.Empty<VoxelColliderBox>();

        if (boxes.Count > maxBoxes)
            CoalesceBoxes(boxes, sx, sy, sz, maxBoxes, preserveAirGaps);

        // Convert integer voxel AABBs to metric VoxelColliderBox(CenterLocal, SizeMeters)
        const float s = VoxelConstants.VoxelSize;
        var result = new VoxelColliderBox[boxes.Count];
        for (int i = 0; i < boxes.Count; i++)
        {
            IntBox b = boxes[i];
            Vector3 sizeMeters = new(
                (b.MaxX - b.MinX) * s,
                (b.MaxY - b.MinY) * s,
                (b.MaxZ - b.MinZ) * s);
            Vector3 centerLocal = new Vector3(
                (b.MinX + b.MaxX) * 0.5f * s,
                (b.MinY + b.MaxY) * 0.5f * s,
                (b.MinZ + b.MaxZ) * 0.5f * s) + originOffset;
            result[i] = new VoxelColliderBox(centerLocal, sizeMeters);
        }

        return result;
    }

    /// <summary>
    /// Gracefully reduces a complex/lacy collider box list to &lt;= <paramref name="maxBoxes"/> tight
    /// bounding boxes while keeping large structural slabs/walls razor-sharp and openings open.
    /// When <paramref name="preserveAirGaps"/> is true, merges across &gt; 2-voxel gaps or below
    /// 42% fill ratio are strictly forbidden so hollow rooms, windows, and craters NEVER become
    /// invisible air-filled blocks in Jolt Physics.
    /// </summary>
    private static void CoalesceBoxes(
        List<IntBox> boxes,
        int sx, int sy, int sz,
        int maxBoxes,
        bool preserveAirGaps = false)
    {
        int pairwiseLimit = preserveAirGaps ? 96 : 64;

        // Phase 1: If very fragmented, spatially bucket tiny local chips first
        // so large wall/floor boxes stay uninflated and doorway/room/crater holes remain open.
        if (boxes.Count > pairwiseLimit)
        {
            if (preserveAirGaps)
            {
                SpatialBucketMerge(boxes, cellSize: 3, maxVolumeToBucket: 6);
                if (boxes.Count > pairwiseLimit)
                    SpatialBucketMerge(boxes, cellSize: 4, maxVolumeToBucket: 24);

                // Never bridge room-spanning structural slabs; drop smallest outlier nubs beyond pairwiseLimit
                if (boxes.Count > pairwiseLimit)
                {
                    boxes.Sort(static (a, b) => b.FilledVoxels.CompareTo(a.FilledVoxels));
                    boxes.RemoveRange(pairwiseLimit, boxes.Count - pairwiseLimit);
                }
            }
            else
            {
                int maxDim = Math.Max(sx, Math.Max(sy, sz));
                int cellSize4 = Math.Max(4, (maxDim + 3) / 4);
                SpatialBucketMerge(boxes, cellSize4, maxVolumeToBucket: 8);

                if (boxes.Count > pairwiseLimit)
                    SpatialBucketMerge(boxes, cellSize4, maxVolumeToBucket: 32);

                if (boxes.Count > pairwiseLimit)
                    SpatialBucketMerge(boxes, cellSize4, maxVolumeToBucket: int.MaxValue);

                if (boxes.Count > pairwiseLimit)
                {
                    int cellSize2 = Math.Max(cellSize4 * 2, (maxDim + 1) / 2);
                    SpatialBucketMerge(boxes, cellSize2, maxVolumeToBucket: int.MaxValue);
                }
            }
        }

        // Phase 2: Exact greedy minimum-added-volume pairwise coalescing down to <= maxBoxes
        while (boxes.Count > maxBoxes)
        {
            int bestI = -1;
            int bestJ = -1;
            long bestScore = long.MaxValue;

            int count = boxes.Count;
            for (int i = 0; i < count; i++)
            {
                IntBox a = boxes[i];
                long volA = a.Volume;
                for (int j = i + 1; j < count; j++)
                {
                    IntBox b = boxes[j];

                    if (preserveAirGaps)
                    {
                        int gapX = Math.Max(0, Math.Max(a.MinX - b.MaxX, b.MinX - a.MaxX));
                        int gapY = Math.Max(0, Math.Max(a.MinY - b.MaxY, b.MinY - a.MaxY));
                        int gapZ = Math.Max(0, Math.Max(a.MinZ - b.MaxZ, b.MinZ - a.MaxZ));
                        if (gapX > 2 || gapY > 2 || gapZ > 2)
                            continue;
                    }

                    IntBox u = IntBox.Union(in a, in b);
                    long volU = u.Volume;
                    long filledU = (long)a.FilledVoxels + b.FilledVoxels;

                    // Strictly forbid merging two walls/floors into an air-bloated hollow bounding box (>58% empty air)
                    if (preserveAirGaps && filledU * 100L < volU * 42L)
                        continue;

                    long deltaVol = volU - (volA + b.Volume);
                    long deltaEmpty = volU - filledU;

                    // Strongly prefer touching/overlapping & small local merges over bridging voids
                    long score = deltaVol * 2L + deltaEmpty;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestI = i;
                        bestJ = j;
                        if (score <= 0L)
                            goto MergePair;
                    }
                }
            }

        MergePair:
            if (bestI < 0)
            {
                // No dense local merge exists without bridging empty room air:
                // drop the smallest trim/chip box instead of fabricating an invisible solid cube!
                int dropIdx = 0;
                int minFilled = boxes[0].FilledVoxels;
                for (int i = 1; i < boxes.Count; i++)
                {
                    if (boxes[i].FilledVoxels < minFilled)
                    {
                        minFilled = boxes[i].FilledVoxels;
                        dropIdx = i;
                    }
                }
                int lastDrop = boxes.Count - 1;
                if (dropIdx != lastDrop)
                    boxes[dropIdx] = boxes[lastDrop];
                boxes.RemoveAt(lastDrop);
                continue;
            }

            boxes[bestI] = IntBox.Union(boxes[bestI], boxes[bestJ]);
            int last = boxes.Count - 1;
            if (bestJ != last)
                boxes[bestJ] = boxes[last];
            boxes.RemoveAt(last);
        }
    }

    private static void SpatialBucketMerge(List<IntBox> boxes, int cellSize, int maxVolumeToBucket)
    {
        var kept = new List<IntBox>(boxes.Count);
        var buckets = new Dictionary<long, IntBox>(64);

        for (int i = 0; i < boxes.Count; i++)
        {
            IntBox b = boxes[i];
            if (b.Volume > maxVolumeToBucket)
            {
                kept.Add(b);
                continue;
            }

            int cx = ((b.MinX + b.MaxX) >> 1) / cellSize;
            int cy = ((b.MinY + b.MaxY) >> 1) / cellSize;
            int cz = ((b.MinZ + b.MaxZ) >> 1) / cellSize;
            long key = ((long)(cx & 0xFFFFF) << 40) | ((long)(cy & 0xFFFFF) << 20) | (long)(cz & 0xFFFFF);

            if (buckets.TryGetValue(key, out IntBox existing))
                buckets[key] = IntBox.Union(in existing, in b);
            else
                buckets[key] = b;
        }

        boxes.Clear();
        boxes.AddRange(kept);
        foreach (var kv in buckets)
            boxes.Add(kv.Value);
    }

    private static VoxelMeshData BuildResult(MeshScratch scratch, VoxelColliderBox[] colliders)
    {
        return new VoxelMeshData
        {
            OpaquePositions = scratch.OpaquePos.Count > 0 ? scratch.OpaquePos.ToArray() : Array.Empty<Vector3>(),
            OpaqueNormals = scratch.OpaqueNrm.Count > 0 ? scratch.OpaqueNrm.ToArray() : Array.Empty<Vector3>(),
            OpaqueColors = scratch.OpaqueCol.Count > 0 ? scratch.OpaqueCol.ToArray() : Array.Empty<Vector4>(),
            OpaqueCustom0 = scratch.OpaqueCustom0.Count > 0 ? scratch.OpaqueCustom0.ToArray() : Array.Empty<Vector4>(),
            OpaqueUvs = scratch.OpaqueUv.Count > 0 ? scratch.OpaqueUv.ToArray() : Array.Empty<Vector2>(),
            OpaqueUv2 = scratch.OpaqueUv2.Count > 0 ? scratch.OpaqueUv2.ToArray() : Array.Empty<Vector2>(),
            OpaqueIndices = scratch.OpaqueIdx.Count > 0 ? scratch.OpaqueIdx.ToArray() : Array.Empty<int>(),

            GlassPositions = scratch.GlassPos.Count > 0 ? scratch.GlassPos.ToArray() : Array.Empty<Vector3>(),
            GlassNormals = scratch.GlassNrm.Count > 0 ? scratch.GlassNrm.ToArray() : Array.Empty<Vector3>(),
            GlassColors = scratch.GlassCol.Count > 0 ? scratch.GlassCol.ToArray() : Array.Empty<Vector4>(),
            GlassIndices = scratch.GlassIdx.Count > 0 ? scratch.GlassIdx.ToArray() : Array.Empty<int>(),

            ColliderBoxes = colliders
        };
    }
}
