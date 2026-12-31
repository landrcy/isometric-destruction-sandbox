using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Global constants for the Teardown-style 0.125m (8 voxels/m) micro-voxel destruction engine.
/// Every constant is an exact power-of-two float/int for drift-free greedy meshing &amp; chunk alignment.
/// </summary>
public static class VoxelConstants
{
    public const float VoxelSize = 0.125f;          // 12.5 cm per micro-voxel (8 voxels per meter)
    public const float InvVoxelSize = 8.0f;
    public const float VoxelVolumeM3 = VoxelSize * VoxelSize * VoxelSize; // 0.001953125 m^3
    public const float VoxelFaceAreaM2 = VoxelSize * VoxelSize;           // 0.015625 m^2

    public const int ChunkSize = 16;                // 16x16x16 voxels per chunk = 2.0m x 2.0m x 2.0m
    public const int ChunkShift = 4;
    public const int ChunkMask = ChunkSize - 1;
    public const int ChunkVolume = ChunkSize * ChunkSize * ChunkSize; // 4096 cells (32 KB per chunk)

    // Arena horizontal & vertical voxel bounds (64m x 32m x 64m solid core)
    public const int MinVoxelX = -256;
    public const int MaxVoxelX = 255;
    public const int MinVoxelY = 0;
    public const int MaxVoxelY = 255;
    public const int MinVoxelZ = -256;
    public const int MaxVoxelZ = 255;

    // Structural macro-cell size for ultra-fast weight & pressure solving (4x4x4 = 0.5m cells)
    public const int MacroCellVoxels = 4;
    public const float MacroCellMeters = MacroCellVoxels * VoxelSize; // 0.5m

    // Debris persistence policy: NEVER delete on impact; only tiny loose chips (<= 6 voxels)
    // softly weather into dust after sitting undisturbed for 25+ seconds.
    public const int TinyRubbleMaxVoxels = 6;
    public const float TinyRubbleDustDelayMinSec = 25.0f;
    public const float TinyRubbleDustDelayMaxSec = 32.0f;
    public const float TinyRubbleDissolveDurationSec = 2.2f;

    public static VoxelCoord WorldToVoxel(Vector3 worldPos) => new(
        (int)MathF.Floor(worldPos.X * InvVoxelSize),
        (int)MathF.Floor(worldPos.Y * InvVoxelSize),
        (int)MathF.Floor(worldPos.Z * InvVoxelSize)
    );

    public static Vector3 VoxelCenterToWorld(VoxelCoord c) => new(
        (c.X + 0.5f) * VoxelSize,
        (c.Y + 0.5f) * VoxelSize,
        (c.Z + 0.5f) * VoxelSize
    );

    public static Vector3 VoxelMinToWorld(VoxelCoord c) => new(
        c.X * VoxelSize,
        c.Y * VoxelSize,
        c.Z * VoxelSize
    );

    public static ChunkCoord VoxelToChunk(VoxelCoord c) => new(
        c.X >> ChunkShift,
        c.Y >> ChunkShift,
        c.Z >> ChunkShift
    );

    public static int LocalIndex(int lx, int ly, int lz) =>
        (lz << (ChunkShift * 2)) | (ly << ChunkShift) | lx;

    public static bool IsInArenaBounds(VoxelCoord c) =>
        c.X >= MinVoxelX && c.X <= MaxVoxelX &&
        c.Y >= MinVoxelY && c.Y <= MaxVoxelY &&
        c.Z >= MinVoxelZ && c.Z <= MaxVoxelZ;
}

public enum VoxelMaterial : byte
{
    Air = 0,
    Brick = 1,            // Kiln-fired terracotta masonry; separates along mortar seams at medium force, fractures mid-brick under heavy force!
    Mortar = 2,           // Soft lime mortar / masonry trim
    WoodPlank = 3,        // Cedar/pine plank siding & flooring (grain-aligned UnitIds, flammable)
    WoodBeam = 4,         // Heavy structural timber posts, joists & rafters (flammable, higher load capacity)
    Concrete = 5,         // Heavy poured structural concrete (high compressive durability)
    ConcreteInterior = 6, // Lighter interior concrete / plaster wall partitions
    RebarSteel = 7,       // Embedded steel reinforcing rods inside concrete
    StructuralSteel = 8,  // Dark anodized/riveted I-beams, bridge trusses, window mullions (extreme durability, fireproof)
    Glass = 9,            // Translucent sky-reflective architectural glass panes (fragile, crisp shatter)
    RoofShingle = 10,     // Dark slate/asphalt pitched roof shingles (flammable under intense heat)
    Asphalt = 11,         // Bridge road deck wearing surface
    Stone = 12,           // Heavy cut stone foundations, bridge piers, cabin chimney
    SheetMetal = 13,      // HVAC housings, flashing, garage roll-up doors
    CharredWood = 14,     // Heavily charred timber mid-burn before crumbling to ash
    GrassTop = 15,        // Lush meadow grass turf top with organic grassy lip over soil (100% breakable)
    DirtSoil = 16,        // Stratified earthen subsoil with pebbles (100% breakable craters)
    TreeBark = 17,        // Deeply furrowed wooden tree trunks & branches (flammable, chops/topples cleanly)
    LeafFoliage = 18,     // Lightweight dappled leafy tree canopies (flammable, organic foliage shading)
    MossyStone = 19,      // Weathered castle & rural fieldstone masonry with moss crevices
    CryoIce = 20,         // Flash-frozen brittle crystalline ice — shatters like glass in connected cascades!
    CarPaintRed = 21,     // Glossy automotive crimson clearcoat (Red Sport Sedan & Fuel Tanker hazard stripes)
    CarPaintBlue = 22,    // Glossy metallic cobalt blue automotive clearcoat (Crew-Cab Pickup Truck)
    CarPaintWhite = 23,   // Pearl-white cab paint & gleaming stainless-steel chrome (Tanker trailer, grilles & rims)
    RubberTire = 24       // Vulcanized matte tire rubber (supports 45° diagonal beveled wheel wedges via ColorVar 241..248)
}

public enum SandboxMapKind : byte
{
    StudioCity = 0,
    ForestValley = 1,
    GlassSkyscraper = 2,
    StoneCastle = 3
}

public readonly record struct VoxelCoord(int X, int Y, int Z)
{
    public static VoxelCoord operator +(VoxelCoord a, VoxelCoord b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static VoxelCoord operator -(VoxelCoord a, VoxelCoord b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
}

public readonly record struct ChunkCoord(int X, int Y, int Z);

/// <summary>
/// Packed 8-byte micro-voxel cell (32 KB per 16^3 chunk — L1/L2 cache resident!).
/// Stores material, remaining HP, per-brick/plank color shade variation, thermal char/soot/burn flags,
/// masonry/plank UnitId (for mortar-seam vs. mid-brick fracture!), building tag, and live temperature.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct VoxelCell
{
    public VoxelMaterial Material; // 1 byte
    public byte Hp;                // 1 byte (0..255 normalized remaining integrity)
    public byte ColorVar;          // 1 byte (0..255 deterministic tone variation per brick/plank/voxel)
    public byte Flags;             // bits 0..3: CharLevel (0..15), bits 4..5: SootLevel (0..3), bit 6: IsBurning, bit 7: IsStressed
    public ushort UnitId;          // 2 bytes: Brick ID / Plank ID / Glass Pane ID (0 = monolithic)
    public byte BuildingId;        // 1 byte: Logical building/structure tag
    public byte Heat;              // 1 byte: Live temperature 0..255 (ignition threshold varies by material)

    public readonly bool IsAir => Material == VoxelMaterial.Air;
    public readonly bool IsSolid => Material != VoxelMaterial.Air;
    public readonly bool IsTransparent => Material == VoxelMaterial.Glass;
    public readonly bool IsOpaque => Material != VoxelMaterial.Air && Material != VoxelMaterial.Glass;

    public int CharLevel
    {
        readonly get => Flags & 0x0F;
        set => Flags = (byte)((Flags & 0xF0) | (Math.Clamp(value, 0, 15) & 0x0F));
    }

    public int SootLevel
    {
        readonly get => (Flags >> 4) & 0x03;
        set => Flags = (byte)((Flags & 0xCF) | ((Math.Clamp(value, 0, 3) & 0x03) << 4));
    }

    public bool IsBurning
    {
        readonly get => (Flags & 0x40) != 0;
        set => Flags = value ? (byte)(Flags | 0x40) : (byte)(Flags & ~0x40);
    }

    public bool IsStressed
    {
        readonly get => (Flags & 0x80) != 0;
        set => Flags = value ? (byte)(Flags | 0x80) : (byte)(Flags & ~0x80);
    }

    public static VoxelCell Air => default;

    public static VoxelCell Create(
        VoxelMaterial mat,
        ushort unitId = 0,
        byte colorVar = 128,
        byte buildingId = 0) => new()
    {
        Material = mat,
        Hp = mat == VoxelMaterial.Air ? (byte)0 : (byte)255,
        ColorVar = colorVar,
        Flags = 0,
        UnitId = unitId,
        BuildingId = buildingId,
        Heat = 0
    };
}

/// <summary>
/// Records a single reversible voxel change for lossless 15-second Hold-Ctrl+Z Time Rewind.
/// </summary>
public readonly record struct VoxelMutationRecord(
    float SimTime,
    VoxelCoord Coord,
    VoxelCell OldCell,
    VoxelCell NewCell
);

/// <summary>
/// A detached contiguous cluster of micro-voxels ready to spawn as a Jolt RigidBody3D island
/// with exact physical mass, center of mass, and initial linear + tipping angular velocity.
/// </summary>
public sealed class DetachedVoxelCluster
{
    public VoxelCoord MinCoord { get; init; }
    public VoxelCoord MaxCoord { get; init; }
    public Vector3 WorldOrigin { get; init; }        // World position of cluster Center of Mass
    public Vector3 LocalComOffset { get; init; }     // Offset from MinCoord world corner to COM
    public float TotalMassKg { get; init; }
    public Vector3 InitialLinearVelocity { get; set; }
    public Vector3 InitialAngularVelocity { get; set; }
    public VoxelMaterial DominantMaterial { get; init; }
    public bool IsWholeBrickUnit { get; init; }      // True when popped cleanly along brick mortar seams
    public bool FromInternalFracture { get; init; }  // True when shattered right through bricks/slabs under high force
    public (VoxelCoord LocalCoord, VoxelCell Cell)[] Voxels { get; init; } = Array.Empty<(VoxelCoord, VoxelCell)>();
}

/// <summary>
/// Compact pure-C# mesh payload produced by VoxelGreedyMesher for either a static world chunk
/// or a dynamic VoxelIslandBody (opaque surface + optional translucent glass surface + merged box colliders).
/// </summary>
public sealed class VoxelMeshData
{
    public Vector3[] OpaquePositions { get; init; } = Array.Empty<Vector3>();
    public Vector3[] OpaqueNormals { get; init; } = Array.Empty<Vector3>();
    public Vector4[] OpaqueColors { get; init; } = Array.Empty<Vector4>();     // rgb = albedo, a = baked corner AO
    public Vector4[] OpaqueCustom0 { get; init; } = Array.Empty<Vector4>();    // r=roughness, g=metallic, b=char, a=ember/stress
    public Vector2[] OpaqueUvs { get; init; } = Array.Empty<Vector2>();        // local tile coords for micro-detail/mortar lines
    public Vector2[] OpaqueUv2 { get; init; } = Array.Empty<Vector2>();        // x=materialId/31.0, y=continuous stress loadRatio [0..1]
    public int[] OpaqueIndices { get; init; } = Array.Empty<int>();

    public Vector3[] GlassPositions { get; init; } = Array.Empty<Vector3>();
    public Vector3[] GlassNormals { get; init; } = Array.Empty<Vector3>();
    public Vector4[] GlassColors { get; init; } = Array.Empty<Vector4>();
    public int[] GlassIndices { get; init; } = Array.Empty<int>();

    public VoxelColliderBox[] ColliderBoxes { get; init; } = Array.Empty<VoxelColliderBox>();
    public bool HasOpaque => OpaqueIndices.Length > 0;
    public bool HasGlass => GlassIndices.Length > 0;
}

public readonly record struct VoxelColliderBox(Vector3 CenterLocal, Vector3 SizeMeters);

/// <summary>
/// External static/dynamic weight exerted on the voxel world (e.g., resting Metal Anvils or heavy fallen slabs)
/// so the structural pressure solver bends, cracks, and collapses overloaded roofs, floors, and bridges.
/// </summary>
public readonly record struct ExternalWeightLoad(
    Vector3 WorldCenter,
    float FootprintRadiusMeters,
    float WeightNewtons
);

public readonly record struct VoxelRaycastHit(
    bool Hit,
    VoxelCoord Coord,
    VoxelCoord Normal,
    Vector3 WorldPoint,
    float DistanceMeters,
    VoxelCell Cell
);

/// <summary>
/// Minimal grid contract shared by VoxelWorldCore, VoxelGreedyMesher, VoxelArchitectureBuilder,
/// and solvers so all subsystems compile and unit-test cleanly with zero coupling cycles.
/// </summary>
public interface IVoxelGridAccess
{
    VoxelCell GetVoxel(VoxelCoord coord);
    void SetVoxel(VoxelCoord coord, VoxelCell cell, bool recordMutation = false, float simTime = 0f);
    ushort AllocateUnitId();
    int SolidVoxelCount { get; }
}

