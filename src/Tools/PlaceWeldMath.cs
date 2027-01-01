using System;
using System.Collections.Generic;
using System.Numerics;
using DestructionSandbox.Data;
using DestructionSandbox.Voxel;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# Place Mode &amp; Weld geometry, voxel stamping, dynamic cluster generation,
/// and static structural steel weld-bridge math.
/// 100% voxel-built across every placeable block, wall, pillar, beam, slab, ramp, mini-house,
/// and weld strut — shared identically by Place/Weld controllers and headless unit tests.
/// </summary>
public static class PlaceWeldMath
{
    public const float PlacementSnapMeters = 0.25f;
    public const float MaxWeldSpanMeters = 8.5f;
    public const float WeldStrutHalfThicknessVoxels = 1.15f; // 3x3 micro-voxels = 0.375m solid steel strut!

    public static bool IsVehicleItem(PlaceableItemKind kind) =>
        kind is PlaceableItemKind.Sedan or PlaceableItemKind.Pickup or PlaceableItemKind.FuelTanker;

    public static bool IsPropItem(PlaceableItemKind kind) =>
        kind is PlaceableItemKind.ExplosiveBarrel or PlaceableItemKind.SteelAnvil or PlaceableItemKind.FuelTank;

    public static bool IsStructuralVoxelItem(PlaceableItemKind kind) =>
        !IsVehicleItem(kind) && !IsPropItem(kind);

    public static string GetItemLabel(PlaceableItemKind kind) => kind switch
    {
        PlaceableItemKind.Cube => "Cube",
        PlaceableItemKind.Wall => "Wall",
        PlaceableItemKind.Pillar => "Pillar",
        PlaceableItemKind.Beam => "Beam",
        PlaceableItemKind.Slab => "Slab",
        PlaceableItemKind.Ramp => "Ramp",
        PlaceableItemKind.MiniHouse => "House",
        PlaceableItemKind.Sedan => "Sedan",
        PlaceableItemKind.Pickup => "Pickup",
        PlaceableItemKind.FuelTanker => "Tanker",
        PlaceableItemKind.ExplosiveBarrel => "Barrel",
        PlaceableItemKind.SteelAnvil => "Anvil",
        PlaceableItemKind.FuelTank => "Fuel Tank",
        _ => "Cube"
    };

    public static string GetVehicleKindId(PlaceableItemKind kind) => kind switch
    {
        PlaceableItemKind.Pickup => "pickup",
        PlaceableItemKind.FuelTanker => "tanker",
        _ => "sedan"
    };

    public static string GetPropId(PlaceableItemKind kind) => kind switch
    {
        PlaceableItemKind.SteelAnvil => "drop_weight",
        PlaceableItemKind.FuelTank => "fuel_tank",
        _ => "explosive_barrel"
    };

    public static VoxelMaterial ParseVoxelMaterial(string? materialId)
    {
        if (string.IsNullOrWhiteSpace(materialId))
            return VoxelMaterial.Brick;

        return materialId.Trim().ToLowerInvariant() switch
        {
            "wood" or "timber" or "woodplank" => VoxelMaterial.WoodPlank,
            "brick" or "masonry" => VoxelMaterial.Brick,
            "concrete" => VoxelMaterial.Concrete,
            "steel" or "metal" or "structuralsteel" => VoxelMaterial.StructuralSteel,
            "glass" => VoxelMaterial.Glass,
            "stone" => VoxelMaterial.MossyStone,
            _ => VoxelMaterial.Brick
        };
    }

    /// <summary>
    /// Returns the preview bounding box dimensions (width X, height Y, depth Z in meters)
    /// for a placeable item after applying 90-degree Y rotation steps.
    /// </summary>
    public static Vector3 GetItemSizeMeters(PlaceableItemKind kind, int rotY)
    {
        Vector3 raw = kind switch
        {
            PlaceableItemKind.Cube => new Vector3(1.0f, 1.0f, 1.0f),
            PlaceableItemKind.Wall => new Vector3(3.0f, 2.5f, 0.5f),
            PlaceableItemKind.Pillar => new Vector3(0.75f, 3.0f, 0.75f),
            PlaceableItemKind.Beam => new Vector3(3.5f, 0.5f, 0.5f),
            PlaceableItemKind.Slab => new Vector3(3.0f, 0.5f, 3.0f),
            PlaceableItemKind.Ramp => new Vector3(3.0f, 1.5f, 2.0f),
            PlaceableItemKind.MiniHouse => new Vector3(3.0f, 2.5f, 3.0f),
            PlaceableItemKind.Sedan => new Vector3(4.25f, 1.45f, 2.0f),
            PlaceableItemKind.Pickup => new Vector3(4.75f, 1.65f, 2.15f),
            PlaceableItemKind.FuelTanker => new Vector3(8.5f, 2.65f, 2.5f),
            PlaceableItemKind.ExplosiveBarrel => new Vector3(0.72f, 1.04f, 0.72f),
            PlaceableItemKind.SteelAnvil => new Vector3(1.25f, 0.90f, 0.72f),
            PlaceableItemKind.FuelTank => new Vector3(1.50f, 0.95f, 0.95f),
            _ => new Vector3(1.0f, 1.0f, 1.0f)
        };

        int r = ((rotY % 4) + 4) % 4;
        return (r == 1 || r == 3) ? new Vector3(raw.Z, raw.Y, raw.X) : raw;
    }

    public static Vector3 SnapPlacementPosition(Vector3 hitPos, Vector3 hitNormal, PlaceableItemKind kind, int rotY, bool snapToGrid)
    {
        Vector3 size = GetItemSizeMeters(kind, rotY);
        Vector3 basePos = hitPos;

        // If hitting a vertical wall side, offset outward by half footprint so placed blocks sit flush against the face!
        if (MathF.Abs(hitNormal.Y) < 0.55f)
        {
            basePos.X += hitNormal.X * (size.X * 0.5f + 0.02f);
            basePos.Z += hitNormal.Z * (size.Z * 0.5f + 0.02f);
            basePos.Y = MathF.Max(0f, basePos.Y - size.Y * 0.5f);
        }
        else if (hitNormal.Y < -0.55f)
        {
            basePos.Y = MathF.Max(0f, basePos.Y - size.Y);
        }

        if (snapToGrid)
        {
            basePos.X = MathF.Round(basePos.X / PlacementSnapMeters) * PlacementSnapMeters;
            basePos.Z = MathF.Round(basePos.Z / PlacementSnapMeters) * PlacementSnapMeters;
            basePos.Y = MathF.Max(0f, MathF.Round(basePos.Y / VoxelConstants.VoxelSize) * VoxelConstants.VoxelSize);
        }
        else
        {
            basePos.Y = MathF.Max(0f, basePos.Y);
        }

        return basePos;
    }

    /// <summary>
    /// Builds the exact local 0.125m micro-voxel list (centered on X/Z, starting at Y=0) for any structural placeable item.
    /// </summary>
    public static List<(VoxelCoord LocalCoord, VoxelCell Cell)> BuildPlaceableVoxels(
        PlaceableItemKind kind,
        VoxelMaterial mat,
        int rotY,
        byte buildingId = 150)
    {
        var raw = new List<(int X, int Y, int Z, VoxelCell Cell)>(1024);

        byte ColorVarFor(int x, int y, int z)
        {
            uint h = (uint)(x * 73856093 ^ y * 19349663 ^ z * 83492791);
            return (byte)(96 + (h & 63u));
        }

        void FillBox(int x0, int x1, int y0, int y1, int z0, int z1, VoxelMaterial m)
        {
            for (int y = y0; y <= y1; y++)
                for (int z = z0; z <= z1; z++)
                    for (int x = x0; x <= x1; x++)
                        raw.Add((x, y, z, VoxelCell.Create(m, ColorVarFor(x, y, z), buildingId)));
        }

        switch (kind)
        {
            case PlaceableItemKind.Cube:
                // 1.0 x 1.0 x 1.0m (8x8x8)
                FillBox(-4, 3, 0, 7, -4, 3, mat);
                break;

            case PlaceableItemKind.Wall:
                // 3.0 x 2.5 x 0.5m (24x20x4)
                FillBox(-12, 11, 0, 19, -2, 1, mat);
                break;

            case PlaceableItemKind.Pillar:
                // 0.75 x 3.0 x 0.75m (6x24x6) with crisp voxel base & capital plinths
                FillBox(-3, 2, 0, 2, -3, 2, mat);
                FillBox(-2, 1, 3, 20, -2, 1, mat);
                FillBox(-3, 2, 21, 23, -3, 2, mat);
                break;

            case PlaceableItemKind.Beam:
                // 3.5 x 0.5 x 0.5m (28x4x4) structural bar / battering ram!
                FillBox(-14, 13, 0, 3, -2, 1, mat);
                break;

            case PlaceableItemKind.Slab:
                // 3.0 x 0.5 x 3.0m (24x4x24) floor / bridge deck
                FillBox(-12, 11, 0, 3, -12, 11, mat);
                break;

            case PlaceableItemKind.Ramp:
                // 3.0 x 1.5 x 2.0m (24 wide X, rising 0..11 Y along Z = -8..7) drivable voxel wedge ramp!
                for (int z = -8; z <= 7; z++)
                {
                    int topY = Math.Clamp(((z + 8) * 11) / 15, 0, 11);
                    for (int y = 0; y <= topY; y++)
                        for (int x = -12; x <= 11; x++)
                            raw.Add((x, y, z, VoxelCell.Create(mat, ColorVarFor(x, y, z), buildingId)));
                }
                break;

            case PlaceableItemKind.MiniHouse:
                // 3.0 x 2.5 x 3.0m hollow breakable voxel house with open doorway & side windows!
                for (int y = 0; y < 18; y++)
                {
                    for (int z = -12; z <= 11; z++)
                    {
                        for (int x = -12; x <= 11; x++)
                        {
                            bool onEdge = x <= -10 || x >= 9 || z <= -10 || z >= 9;
                            if (!onEdge) continue;
                            // Front doorway opening (-Z face)
                            if (z <= -10 && x >= -4 && x <= 3 && y < 12) continue;
                            // Side windows (+X and -X faces)
                            if ((x <= -10 || x >= 9) && z >= -4 && z <= 3 && y >= 6 && y <= 12)
                            {
                                raw.Add((x, y, z, VoxelCell.Create(VoxelMaterial.Glass, 128, buildingId)));
                                continue;
                            }
                            raw.Add((x, y, z, VoxelCell.Create(mat, ColorVarFor(x, y, z), buildingId)));
                        }
                    }
                }
                // Roof deck (y = 18..19)
                FillBox(-12, 11, 18, 19, -12, 11, mat == VoxelMaterial.Glass ? VoxelMaterial.Glass : mat);
                break;

            default:
                FillBox(-4, 3, 0, 7, -4, 3, mat);
                break;
        }

        int r = ((rotY % 4) + 4) % 4;
        var result = new List<(VoxelCoord, VoxelCell)>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            var (x, y, z, cell) = raw[i];
            int rx, rz;
            switch (r)
            {
                case 1: rx = -z - 1; rz = x; break;
                case 2: rx = -x - 1; rz = -z - 1; break;
                case 3: rx = z; rz = -x - 1; break;
                default: rx = x; rz = z; break;
            }
            result.Add((new VoxelCoord(rx, y, rz), cell));
        }

        return result;
    }

    /// <summary>
    /// Stamps a structural placeable voxel item into the static <see cref="VoxelWorldCore"/> with full lossless rewind history.
    /// </summary>
    public static int StampPlaceableIntoWorld(
        VoxelWorldCore world,
        PlaceableItemKind kind,
        VoxelMaterial mat,
        Vector3 worldBaseCenter,
        int rotY,
        bool recordMutation,
        float simTime,
        byte buildingId = 150)
    {
        List<(VoxelCoord LocalCoord, VoxelCell Cell)> voxels = BuildPlaceableVoxels(kind, mat, rotY, buildingId);
        int baseVx = (int)MathF.Round(worldBaseCenter.X / VoxelConstants.VoxelSize);
        int baseVy = Math.Max(0, (int)MathF.Round(worldBaseCenter.Y / VoxelConstants.VoxelSize));
        int baseVz = (int)MathF.Round(worldBaseCenter.Z / VoxelConstants.VoxelSize);

        int placed = 0;
        for (int i = 0; i < voxels.Count; i++)
        {
            var (lc, cell) = voxels[i];
            var wc = new VoxelCoord(baseVx + lc.X, baseVy + lc.Y, baseVz + lc.Z);
            if (wc.Y < 0) continue;
            world.SetVoxel(wc, cell, recordMutation, simTime);
            placed++;
        }

        return placed;
    }

    /// <summary>
    /// Builds a ready-to-spawn dynamic <see cref="DetachedVoxelCluster"/> for placing a live physics voxel object
    /// (cube, beam, wall, ramp, etc.) that immediately simulates with Jolt gravity, shatters on impact, and can be welded to cars!
    /// </summary>
    public static DetachedVoxelCluster CreateDynamicPlaceableCluster(
        PlaceableItemKind kind,
        VoxelMaterial mat,
        Vector3 worldBaseCenter,
        int rotY)
    {
        List<(VoxelCoord LocalCoord, VoxelCell Cell)> raw = BuildPlaceableVoxels(kind, mat, rotY, buildingId: 151);

        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        for (int i = 0; i < raw.Count; i++)
        {
            VoxelCoord c = raw[i].LocalCoord;
            if (c.X < minX) minX = c.X;
            if (c.Y < minY) minY = c.Y;
            if (c.Z < minZ) minZ = c.Z;
            if (c.X > maxX) maxX = c.X;
            if (c.Y > maxY) maxY = c.Y;
            if (c.Z > maxZ) maxZ = c.Z;
        }

        const float s = VoxelConstants.VoxelSize;
        var shifted = new (VoxelCoord LocalCoord, VoxelCell Cell)[raw.Count];
        Vector3 weightedSum = Vector3.Zero;
        float totalMass = 0f;

        for (int i = 0; i < raw.Count; i++)
        {
            VoxelCoord c = raw[i].LocalCoord;
            var lc = new VoxelCoord(c.X - minX, c.Y - minY, c.Z - minZ);
            VoxelCell cell = raw[i].Cell;
            shifted[i] = (lc, cell);

            float m = MathF.Max(0.25f, VoxelMaterialTable.Get(cell.Material).VoxelMassKg);
            Vector3 localPos = new((lc.X + 0.5f) * s, (lc.Y + 0.5f) * s, (lc.Z + 0.5f) * s);
            weightedSum += localPos * m;
            totalMass += m;
        }

        Vector3 localCom = totalMass > 1e-4f ? weightedSum / totalMass : Vector3.Zero;
        Vector3 minCornerWorld = new(
            worldBaseCenter.X + minX * s,
            MathF.Max(0.02f, worldBaseCenter.Y + minY * s),
            worldBaseCenter.Z + minZ * s);

        return new DetachedVoxelCluster
        {
            MinCoord = new VoxelCoord(minX, minY, minZ),
            MaxCoord = new VoxelCoord(maxX, maxY, maxZ),
            WorldOrigin = minCornerWorld + localCom,
            LocalComOffset = localCom,
            TotalMassKg = Math.Clamp(totalMass, 12f, 4500f),
            DominantMaterial = mat,
            Voxels = shifted
        };
    }

    /// <summary>
    /// Rasterizes a sturdy 0.375m-thick solid <see cref="VoxelMaterial.StructuralSteel"/> micro-voxel weld beam
    /// directly into <paramref name="world"/> connecting static world points <paramref name="worldA"/> and <paramref name="worldB"/>,
    /// physically fusing separate static structures in the voxel connectivity &amp; structural stress solver!
    /// </summary>
    public static int StampStaticVoxelWeldBridge(
        VoxelWorldCore world,
        Vector3 worldA,
        Vector3 worldB,
        float simTime,
        bool recordMutation = true)
    {
        float dist = Vector3.Distance(worldA, worldB);
        if (dist > MaxWeldSpanMeters)
            return 0;

        int steps = Math.Max(4, (int)MathF.Ceiling(dist / (VoxelConstants.VoxelSize * 0.65f)));
        int stamped = 0;
        var seen = new HashSet<VoxelCoord>(steps * 12);

        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            Vector3 p = Vector3.Lerp(worldA, worldB, t);
            int cx = (int)MathF.Floor(p.X / VoxelConstants.VoxelSize);
            int cy = (int)MathF.Floor(p.Y / VoxelConstants.VoxelSize);
            int cz = (int)MathF.Floor(p.Z / VoxelConstants.VoxelSize);

            for (int dy = -1; dy <= 1; dy++)
            {
                int wy = cy + dy;
                if (wy < 0) continue;
                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        // Chamfered 3x3 cross-section (skip far corners if not at weld endpoints)
                        if (i > 1 && i < steps - 1 && Math.Abs(dx) + Math.Abs(dy) + Math.Abs(dz) >= 3)
                            continue;

                        var wc = new VoxelCoord(cx + dx, wy, cz + dz);
                        if (!seen.Add(wc)) continue;

                        // Keep existing stronger/occupied voxels intact; fill air with StructuralSteel weld!
                        if (!world.GetVoxel(wc).IsAir)
                            continue;

                        byte cv = (byte)(118 + (((wc.X * 17 + wc.Y * 31 + wc.Z * 13) & 15)));
                        var cell = VoxelCell.Create(VoxelMaterial.StructuralSteel, cv, buildingId: 152);
                        world.SetVoxel(wc, cell, recordMutation, simTime);
                        stamped++;
                    }
                }
            }
        }

        return stamped;
    }
}
