using System;
using System.Numerics;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Spatial anchor &amp; metric summary returned by <see cref="VoxelArchitectureBuilder.StampShowcaseCity"/>.
/// Provides exact starter explosive-barrel spawn bases (<c>Y</c> = resting surface height) and
/// camera / drop-weight showcase anchors aligned to the 0.125m micro-voxel grid.
/// </summary>
public sealed record VoxelShowcaseLayout
{
    public int TotalVoxelsStamped { get; init; }
    public int WarehouseVoxels { get; init; }
    public int CabinVoxels { get; init; }
    public int OfficeTowerVoxels { get; init; }
    public int BridgeVoxels { get; init; }

    public Vector3[] StarterBarrelPositions { get; init; } = Array.Empty<Vector3>();

    public Vector3 WarehouseCenter { get; init; }
    public Vector3 CabinCenter { get; init; }
    public Vector3 OfficeTowerCenter { get; init; }
    public Vector3 BridgeCenter { get; init; }

    public Vector3 TowerRoofDropPoint { get; init; }
    public Vector3 WarehouseRoofDropPoint { get; init; }
    public Vector3 BridgeMidspanDropPoint { get; init; }
}

/// <summary>
/// Pure-C# procedural micro-voxel (0.125m / 8 voxels per meter) architectural showcase generator.
/// Stamps four grounded, hollow-interior, Teardown-style destructible buildings into any
/// <see cref="IVoxelGridAccess"/>:
/// <list type="number">
/// <item>Brick Industrial Warehouse (running-bond terracotta masonry, stone plinth, twin roll-up shutters, trusses, skylight, HVAC).</item>
/// <item>Timber Craftsman Cabin (honey-cedar horizontal planks, porch, gable roof on rafters, timber-cribbed heavy stone/brick chimney).</item>
/// <item>4-Story Reinforced-Concrete Office Tower (rebar-cored columns &amp; waffle floor slabs, curtain walls, lobby arcade, core, rooftop HVAC).</item>
/// <item>16m Steel Warren Through-Truss Bridge (battered cut-stone piers, steel floor girders, concrete+rebar+asphalt deck, overhead portal trusses).</item>
/// </list>
/// Every stamped voxel is strictly 6-neighbor connected to <c>vy == 0</c> with authentic masonry/plank/glass <c>UnitId</c>s.
/// </summary>
public static class VoxelArchitectureBuilder
{
    // =========================================================================
    // Public Showcase Entry Point
    // =========================================================================

    /// <summary>
    /// Stamps all 4 showcase buildings into <paramref name="grid"/> around the 64m concrete testbed core,
    /// balanced cleanly for the default isometric camera (Yaw = 45 deg, viewing from (+X, +Y, +Z)).
    /// </summary>
    public static VoxelShowcaseLayout StampShowcaseCity(IVoxelGridAccess grid)
    {
        ArgumentNullException.ThrowIfNull(grid);

        int startCount = grid.SolidVoxelCount;
        int warehouseVoxels = StampBrickWarehouse(grid, buildingId: 1);
        int cabinVoxels = StampTimberCabin(grid, buildingId: 2);
        int officeVoxels = StampOfficeTower(grid, buildingId: 3);
        int bridgeVoxels = StampSteelTrussBridge(grid, buildingId: 4);
        int totalStamped = grid.SolidVoxelCount - startCount;

        // Starter explosive barrel base positions (Y = resting surface height, safely clear of walls/columns)
        Vector3[] starterBarrels =
        {
            // 3 barrels at the Brick Warehouse loading bay & inside the partially raised right bay
            new Vector3(11.45f, 0.0f, 9.35f),   // Outside partially raised right loading bay (+Z)
            new Vector3(9.60f,  0.0f, 9.35f),   // Beside central brick pier between twin bays (+Z)
            new Vector3(11.45f, 0.0f, 7.10f),   // Inside the open right loading bay on concrete slab

            // 1 barrel beside the Timber Cabin front porch steps (+Z)
            new Vector3(-10.10f, 0.0f, 12.25f),

            // 2 barrels at the Office Tower ground-floor camera-facing columns (+X/+Z corner & +Z mid-column)
            new Vector3(-9.75f,  0.0f, -2.85f),
            new Vector3(-14.50f, 0.0f, -1.75f),

            // 1 barrel against the Steel Truss Bridge left stone/concrete pier (+Z camera-facing face)
            new Vector3(0.25f,   0.0f, -12.75f),
        };

        return new VoxelShowcaseLayout
        {
            TotalVoxelsStamped = totalStamped,
            WarehouseVoxels = warehouseVoxels,
            CabinVoxels = cabinVoxels,
            OfficeTowerVoxels = officeVoxels,
            BridgeVoxels = bridgeVoxels,
            StarterBarrelPositions = starterBarrels,

            WarehouseCenter = new Vector3(10.0f, 2.5f, 5.0f),
            CabinCenter = new Vector3(-11.0f, 2.5f, 8.75f),
            OfficeTowerCenter = new Vector3(-14.5f, 6.0f, -6.5f),
            BridgeCenter = new Vector3(7.0f, 3.75f, -15.75f),

            // Front-right (+X/+Z) structural slab bay of Office Tower: unobstructed concrete+rebar slabs all 4 floors down!
            TowerRoofDropPoint = new Vector3(-12.75f, 12.25f, -4.75f),
            // Centered over Warehouse raised steel-and-glass skylight & interior wood roof trusses
            WarehouseRoofDropPoint = new Vector3(10.0f, 4.75f, 5.0f),
            // Exact midspan over Bridge center Warren truss bay & asphalt roadway
            BridgeMidspanDropPoint = new Vector3(7.0f, 6.625f, -15.75f),
        };
    }

    // =========================================================================
    // 1. Brick Industrial Warehouse (X: +5.5..+14.5m, Z: +1.5..+8.5m, H: ~4.8m)
    // =========================================================================

    /// <summary>
    /// Stamps the Brick Industrial Warehouse into <paramref name="grid"/>:
    /// <c>vx = 44..115</c> (9.0m), <c>vz = 12..67</c> (7.0m), <c>vy = 0..37</c> (4.75m).
    /// Features cut-stone plinth, 2-voxel running-bond brick walls with protruding corner &amp; bay pilasters,
    /// twin roll-up sheet-metal loading bay doors (one partially raised), multi-pane steel-framed glass windows
    /// with concrete sills &amp; lintels, interior steel columns &amp; wood roof trusses, industrial pallet rack,
    /// roof parapet, raised pitched skylight, and twin rooftop sheet-metal HVAC units.
    /// </summary>
    public static int StampBrickWarehouse(IVoxelGridAccess grid, byte buildingId = 1)
    {
        ArgumentNullException.ThrowIfNull(grid);
        int before = grid.SolidVoxelCount;

        const int xOutMin = 44, xOutMax = 115; // 72 voxels = 9.0m
        const int zOutMin = 12, zOutMax = 67;  // 56 voxels = 7.0m

        // Main 2-voxel brick wall shell sits 1 voxel inset from outer pilaster/plinth plane for rich 3D AO depth
        const int xMin = 45, xMax = 114;
        const int zMin = 13, zMax = 66;
        const int wallTopY = 29;
        const int roofDeckY = 30;

        // Opening predicates for each facade
        // +Z Front (camera-facing): twin loading bays (left closed, right partially raised) + clerestory windows
        static bool IsSouthOpening(int x, int y)
        {
            if (x >= 52 && x <= 71 && y >= 1 && y <= 19) return true;
            if (x >= 82 && x <= 101 && y >= 1 && y <= 19) return true;
            if (y >= 23 && y <= 27 && ((x >= 54 && x <= 69) || (x >= 84 && x <= 99))) return true;
            return false;
        }

        // -Z Back: 4 tall industrial multi-pane windows
        static bool IsNorthOpening(int x, int y)
        {
            if (y < 8 || y > 22) return false;
            return (x >= 51 && x <= 60) || (x >= 67 && x <= 76) ||
                   (x >= 83 && x <= 92) || (x >= 99 && x <= 108);
        }

        // +X East (camera-facing): 3 tall industrial multi-pane windows
        static bool IsEastOpening(int z, int y)
        {
            if (y < 8 || y > 22) return false;
            return (z >= 19 && z <= 28) || (z >= 35 && z <= 44) || (z >= 51 && z <= 60);
        }

        // -X West (plaza-facing): 2 tall windows + central personnel door with transom window
        static bool IsWestOpening(int z, int y)
        {
            if (z >= 36 && z <= 43 && y >= 1 && y <= 15) return true;
            if (z >= 36 && z <= 43 && y >= 18 && y <= 22) return true;
            if (y >= 8 && y <= 22 && ((z >= 19 && z <= 28) || (z >= 51 && z <= 60))) return true;
            return false;
        }

        // --- 1. Heavy Cut-Stone Plinth Base (vy = 0..2, 2 voxels thick on main shell + proud stone toe vy=0) ---
        FillQuoinedPerimeterMasonry(
            grid, xMin, xMax, zMin, zMax,
            thickness: 2, yMin: 0, yMax: 2,
            buildingId, VoxelMaterial.Stone, brickLength: 4, courseHeight: 2, saltBase: 100,
            isNorthOpening: IsNorthOpening,
            isSouthOpening: IsSouthOpening,
            isWestOpening: IsWestOpening,
            isEastOpening: IsEastOpening);
        FillCutStoneWall(grid, true,  xOutMin, xOutMax, zOutMin, zOutMin, 0, 0, buildingId, 111, IsNorthOpening);
        FillCutStoneWall(grid, true,  xOutMin, xOutMax, zOutMax, zOutMax, 0, 0, buildingId, 112, IsSouthOpening);
        FillCutStoneWall(grid, false, zOutMin + 1, zOutMax - 1, xOutMin, xOutMin, 0, 0, buildingId, 113, IsWestOpening);
        FillCutStoneWall(grid, false, zOutMin + 1, zOutMax - 1, xOutMax, xOutMax, 0, 0, buildingId, 114, IsEastOpening);

        // Grounded concrete threshold sills at vy = 0 under both loading bays & west door
        FillBox(grid, 52, 0, 65, 71, 0, 67, VoxelMaterial.Concrete, buildingId, 96);
        FillBox(grid, 82, 0, 65, 101, 0, 67, VoxelMaterial.Concrete, buildingId, 96);
        FillBox(grid, 44, 0, 36, 46, 0, 43, VoxelMaterial.Concrete, buildingId, 96);

        // --- 2. Running-Bond Terracotta Brick Perimeter Walls (vy = 3..29, 2 voxels thick, quoined corners) ---
        FillQuoinedPerimeterMasonry(
            grid, xMin, xMax, zMin, zMax,
            thickness: 2, yMin: 3, yMax: wallTopY,
            buildingId, VoxelMaterial.Brick, brickLength: 3, courseHeight: 1, saltBase: 200,
            isNorthOpening: IsNorthOpening,
            isSouthOpening: IsSouthOpening,
            isWestOpening: IsWestOpening,
            isEastOpening: IsEastOpening);

        // --- 3. Protruding Corner & Bay Brick Pilasters (vy = 2..29) ---
        StampBrickPilaster(grid, alongX: true,  44, 46, 12, 12, 2, wallTopY, buildingId, 241);
        StampBrickPilaster(grid, alongX: false, 12, 14, 44, 44, 2, wallTopY, buildingId, 242);
        StampBrickPilaster(grid, alongX: true,  113, 115, 12, 12, 2, wallTopY, buildingId, 243);
        StampBrickPilaster(grid, alongX: false, 12, 14, 115, 115, 2, wallTopY, buildingId, 244);
        StampBrickPilaster(grid, alongX: true,  44, 46, 67, 67, 2, wallTopY, buildingId, 245);
        StampBrickPilaster(grid, alongX: false, 65, 67, 44, 44, 2, wallTopY, buildingId, 246);
        StampBrickPilaster(grid, alongX: true,  113, 115, 67, 67, 2, wallTopY, buildingId, 247);
        StampBrickPilaster(grid, alongX: false, 65, 67, 115, 115, 2, wallTopY, buildingId, 248);

        StampBrickPilaster(grid, alongX: true, 76, 77, 67, 67, 2, wallTopY, buildingId, 251);
        StampBrickPilaster(grid, alongX: true, 79, 80, 12, 12, 2, wallTopY, buildingId, 254);
        StampBrickPilaster(grid, alongX: false, 31, 32, 115, 115, 2, wallTopY, buildingId, 256);
        StampBrickPilaster(grid, alongX: false, 47, 48, 115, 115, 2, wallTopY, buildingId, 257);
        StampBrickPilaster(grid, alongX: false, 31, 32, 44, 44, 2, wallTopY, buildingId, 258);
        StampBrickPilaster(grid, alongX: false, 47, 48, 44, 44, 2, wallTopY, buildingId, 259);

        // Protruding decorative brick corbel cornice band at vy = 29
        FillRunningBondBrickWall(grid, true,  xOutMin, xOutMax, zOutMin, zOutMin, wallTopY, wallTopY, buildingId, 261);
        FillRunningBondBrickWall(grid, true,  xOutMin, xOutMax, zOutMax, zOutMax, wallTopY, wallTopY, buildingId, 262);
        FillRunningBondBrickWall(grid, false, zOutMin + 1, zOutMax - 1, xOutMin, xOutMin, wallTopY, wallTopY, buildingId, 263);
        FillRunningBondBrickWall(grid, false, zOutMin + 1, zOutMax - 1, xOutMax, xOutMax, wallTopY, wallTopY, buildingId, 264);

        // --- 4. Twin Roll-Up SheetMetal Loading Bay Doors (+Z Facade, vz = 65..66) ---
        StampRollUpLoadingDoor(grid, xMinDoor: 52, xMaxDoor: 71, zWallInner: 65, zWallOuter: 66,
            yBottom: 1, yTop: 19, raisedBottomY: 1, buildingId);
        StampRollUpLoadingDoor(grid, xMinDoor: 82, xMaxDoor: 101, zWallInner: 65, zWallOuter: 66,
            yBottom: 1, yTop: 19, raisedBottomY: 12, buildingId);

        // Reinforced Concrete header lintels & StructuralSteel lintel angles over both loading bays (vy = 20..21)
        FillBox(grid, 51, 20, 65, 72, 21, 67, VoxelMaterial.Concrete, buildingId, 80);
        FillBox(grid, 52, 20, 65, 71, 20, 65, VoxelMaterial.StructuralSteel, buildingId, 110);
        FillBox(grid, 81, 20, 65, 102, 21, 67, VoxelMaterial.Concrete, buildingId, 80);
        FillBox(grid, 82, 20, 65, 101, 20, 65, VoxelMaterial.StructuralSteel, buildingId, 110);

        // --- 5. Multi-Pane Recessed Industrial Glass Windows with Concrete Sills & Lintels ---
        StampIndustrialWindow(grid, alongX: true,  54, 69, 23, 27, zRecess: 65, zOuterWall: 66, zProud: 67, cols: 3, rows: 1, buildingId);
        StampIndustrialWindow(grid, alongX: true,  84, 99, 23, 27, zRecess: 65, zOuterWall: 66, zProud: 67, cols: 3, rows: 1, buildingId);

        StampIndustrialWindow(grid, alongX: false, 19, 28, 8, 22, zRecess: 113, zOuterWall: 114, zProud: 115, cols: 2, rows: 3, buildingId);
        StampIndustrialWindow(grid, alongX: false, 35, 44, 8, 22, zRecess: 113, zOuterWall: 114, zProud: 115, cols: 2, rows: 3, buildingId);
        StampIndustrialWindow(grid, alongX: false, 51, 60, 8, 22, zRecess: 113, zOuterWall: 114, zProud: 115, cols: 2, rows: 3, buildingId);

        StampIndustrialWindow(grid, alongX: true,  51, 60, 8, 22, zRecess: 14, zOuterWall: 13, zProud: 12, cols: 2, rows: 3, buildingId);
        StampIndustrialWindow(grid, alongX: true,  67, 76, 8, 22, zRecess: 14, zOuterWall: 13, zProud: 12, cols: 2, rows: 3, buildingId);
        StampIndustrialWindow(grid, alongX: true,  83, 92, 8, 22, zRecess: 14, zOuterWall: 13, zProud: 12, cols: 2, rows: 3, buildingId);
        StampIndustrialWindow(grid, alongX: true,  99, 108, 8, 22, zRecess: 14, zOuterWall: 13, zProud: 12, cols: 2, rows: 3, buildingId);

        StampIndustrialWindow(grid, alongX: false, 19, 28, 8, 22, zRecess: 46, zOuterWall: 45, zProud: 44, cols: 2, rows: 3, buildingId);
        StampIndustrialWindow(grid, alongX: false, 51, 60, 8, 22, zRecess: 46, zOuterWall: 45, zProud: 44, cols: 2, rows: 3, buildingId);
        StampIndustrialWindow(grid, alongX: false, 36, 43, 18, 22, zRecess: 46, zOuterWall: 45, zProud: 44, cols: 2, rows: 1, buildingId);

        // West steel personnel door & concrete lintel
        FillBox(grid, 44, 16, 35, 46, 17, 44, VoxelMaterial.Concrete, buildingId, 84);
        FillBox(grid, 46, 1, 36, 46, 15, 36, VoxelMaterial.StructuralSteel, buildingId, 112);
        FillBox(grid, 46, 1, 43, 46, 15, 43, VoxelMaterial.StructuralSteel, buildingId, 112);
        FillBox(grid, 46, 15, 36, 46, 15, 43, VoxelMaterial.StructuralSteel, buildingId, 112);
        FillBox(grid, 46, 1, 37, 46, 14, 42, VoxelMaterial.SheetMetal, buildingId, 132);
        ushort doorGlassId = grid.AllocateUnitId();
        FillBox(grid, 46, 9, 38, 46, 12, 41, VoxelMaterial.Glass, buildingId, 118, doorGlassId);

        // --- 6. Interior Structural Steel Columns, WoodBeam Roof Trusses & Storage Rack ---
        int[] colXs = { 66, 93 };
        int[] colZs = { 28, 50 };
        foreach (int cx in colXs)
        {
            foreach (int cz in colZs)
            {
                FillBox(grid, cx - 1, 0, cz - 1, cx + 1, 1, cz + 1, VoxelMaterial.Concrete, buildingId, 108);
                FillBox(grid, cx, 2, cz, cx, roofDeckY, cz + 1, VoxelMaterial.StructuralSteel, buildingId, 102);
            }
        }

        FillBox(grid, xMin + 1, 28, 28, xMax - 1, 29, 28, VoxelMaterial.StructuralSteel, buildingId, 108);
        FillBox(grid, xMin + 1, 28, 50, xMax - 1, 29, 50, VoxelMaterial.StructuralSteel, buildingId, 108);

        int[] trussXs = { 54, 66, 80, 93, 105 };
        foreach (int tx in trussXs)
        {
            ushort tieId = grid.AllocateUnitId();
            ushort topId = grid.AllocateUnitId();
            FillBox(grid, tx, 26, zMin + 2, tx, 26, zMax - 2, VoxelMaterial.WoodBeam, buildingId, 100, tieId);
            FillBox(grid, tx, 29, zMin + 2, tx, 29, zMax - 2, VoxelMaterial.WoodBeam, buildingId, 128, topId);
            for (int vz = 20; vz <= 58; vz += 7)
            {
                FillBox(grid, tx, 27, vz, tx, 28, vz, VoxelMaterial.WoodBeam, buildingId, 148);
            }
            FillBox(grid, tx, 25, zMin + 2, tx, 28, zMin + 3, VoxelMaterial.StructuralSteel, buildingId, 96);
            FillBox(grid, tx, 25, zMax - 3, tx, 28, zMax - 2, VoxelMaterial.StructuralSteel, buildingId, 96);
        }

        int[] purlinZs = { 21, 39, 58 };
        foreach (int pz in purlinZs)
        {
            FillBox(grid, xMin + 2, 29, pz, xMax - 2, 29, pz, VoxelMaterial.WoodBeam, buildingId, 116);
        }

        StampWarehouseStorageRack(grid, xStart: 78, xEnd: 104, zBack: 17, zFront: 23, buildingId);

        // --- 7. Roof Deck, Skylight Opening, Parapet & Coping ---
        const int skyXMin = 61, skyXMax = 98; // 38 voxels = 4.75m
        const int skyZMin = 28, skyZMax = 51; // 24 voxels = 3.0m

        for (int vx = xMin; vx <= xMax; vx++)
        {
            for (int vz = zMin; vz <= zMax; vz++)
            {
                if (vx > skyXMin && vx < skyXMax && vz > skyZMin && vz < skyZMax)
                    continue;

                bool perimeterBand = vx <= xMin + 1 || vx >= xMax - 1 || vz <= zMin + 1 || vz >= zMax - 1;
                VoxelMaterial deckMat = perimeterBand ? VoxelMaterial.Concrete : VoxelMaterial.RoofShingle;
                byte cv = perimeterBand ? (byte)112 : (byte)(80 + ((Hash3(vx >> 2, 30, vz >> 1, 303) % 5) * 24));
                SetVoxelSafe(grid, vx, roofDeckY, vz, VoxelCell.Create(deckMat, 0, cv, buildingId));
            }
        }

        FillQuoinedPerimeterMasonry(
            grid, xMin, xMax, zMin, zMax,
            thickness: 1, yMin: 31, yMax: 32,
            buildingId, VoxelMaterial.Brick, brickLength: 3, courseHeight: 1, saltBase: 280);
        FillHollowRect(grid, xMin, xMax, zMin, zMax, 33, 33, VoxelMaterial.Concrete, buildingId, 64);

        // --- 8. Raised Pitched Steel-and-Glass Industrial Skylight (vy = 31..36) ---
        StampWarehouseSkylight(grid, skyXMin, skyXMax, skyZMin, skyZMax, baseY: 31, buildingId);

        // --- 9. Twin Rooftop SheetMetal HVAC Units (vy = 31..36) ---
        StampRooftopHvacUnit(grid, x0: 49, z0: 17, widthX: 8, depthZ: 7, baseY: 31, height: 6, buildingId);
        StampRooftopHvacUnit(grid, x0: 102, z0: 17, widthX: 8, depthZ: 7, baseY: 31, height: 6, buildingId);

        return grid.SolidVoxelCount - before;
    }

    private static void StampBrickPilaster(
        IVoxelGridAccess grid, bool alongX, int uMin, int uMax, int vMin, int vMax,
        int yMin, int yMax, byte buildingId, int salt)
    {
        FillRunningBondBrickWall(grid, alongX, uMin, uMax, vMin, vMax, yMin, yMax, buildingId, salt,
            VoxelMaterial.Brick, isOpening: null, brickLength: 3, courseHeight: 1);
    }

    private static void StampRollUpLoadingDoor(
        IVoxelGridAccess grid, int xMinDoor, int xMaxDoor, int zWallInner, int zWallOuter,
        int yBottom, int yTop, int raisedBottomY, byte buildingId)
    {
        // Vertical dark StructuralSteel door tracks on left & right jambs
        FillBox(grid, xMinDoor, yBottom, zWallInner, xMinDoor, yTop, zWallOuter, VoxelMaterial.StructuralSteel, buildingId, 92);
        FillBox(grid, xMaxDoor, yBottom, zWallInner, xMaxDoor, yTop, zWallOuter, VoxelMaterial.StructuralSteel, buildingId, 92);
        // Overhead shutter roller box inside top of doorway
        FillBox(grid, xMinDoor + 1, yTop - 1, zWallInner, xMaxDoor - 1, yTop, zWallInner, VoxelMaterial.StructuralSteel, buildingId, 120);

        // Horizontal corrugated SheetMetal slats from raisedBottomY up to yTop - 2
        for (int y = raisedBottomY; y <= yTop - 2; y++)
        {
            bool isBottomRail = y == raisedBottomY;
            if (isBottomRail)
            {
                // Crisp dark StructuralSteel bottom edge bar / handle bar
                FillBox(grid, xMinDoor + 1, y, zWallInner, xMaxDoor - 1, y, zWallInner, VoxelMaterial.StructuralSteel, buildingId, 86);
            }
            else
            {
                ushort slatId = grid.AllocateUnitId();
                // Alternating horizontal rib tone every 2 voxels for crisp industrial corrugated shutter look
                byte slatTone = ((y & 1) == 0) ? (byte)64 : (byte)168;
                FillBox(grid, xMinDoor + 1, y, zWallInner, xMaxDoor - 1, y, zWallInner, VoxelMaterial.SheetMetal, buildingId, slatTone, slatId);
            }
        }
    }

    private static void StampIndustrialWindow(
        IVoxelGridAccess grid, bool alongX,
        int uMin, int uMax, int yMin, int yMax,
        int zRecess, int zOuterWall, int zProud,
        int cols, int rows, byte buildingId)
    {
        int vLo = Math.Min(zRecess, Math.Min(zOuterWall, zProud));
        int vHi = Math.Max(zRecess, Math.Max(zOuterWall, zProud));

        // Projecting Concrete sill (1 voxel below window, extending 1 voxel wider and proud onto exterior)
        StampWallSpan(grid, alongX, uMin - 1, uMax + 1, vLo, vHi, yMin - 1, yMin - 1, VoxelMaterial.Concrete, buildingId, 68);
        // Concrete header lintel (1 voxel above window)
        StampWallSpan(grid, alongX, uMin - 1, uMax + 1, vLo, vHi, yMax + 1, yMax + 1, VoxelMaterial.Concrete, buildingId, 76);

        // Dark StructuralSteel outer frame perimeter recessed at zRecess
        StampWallSpan(grid, alongX, uMin, uMax, zRecess, zRecess, yMin, yMin, VoxelMaterial.StructuralSteel, buildingId, 96);
        StampWallSpan(grid, alongX, uMin, uMax, zRecess, zRecess, yMax, yMax, VoxelMaterial.StructuralSteel, buildingId, 96);
        StampWallSpan(grid, alongX, uMin, uMin, zRecess, zRecess, yMin, yMax, VoxelMaterial.StructuralSteel, buildingId, 96);
        StampWallSpan(grid, alongX, uMax, uMax, zRecess, zRecess, yMin, yMax, VoxelMaterial.StructuralSteel, buildingId, 96);

        int innerUMin = uMin + 1, innerUMax = uMax - 1;
        int innerYMin = yMin + 1, innerYMax = yMax - 1;
        if (innerUMin > innerUMax || innerYMin > innerYMax) return;

        // Compute interior mullion positions cleanly
        int innerW = innerUMax - innerUMin + 1;
        int innerH = innerYMax - innerYMin + 1;

        for (int r = 0; r < rows; r++)
        {
            int py0 = innerYMin + (r * innerH) / rows + (r > 0 ? 1 : 0);
            int py1 = (r == rows - 1) ? innerYMax : innerYMin + ((r + 1) * innerH) / rows - 1;
            if (r > 0)
            {
                int my = innerYMin + (r * innerH) / rows;
                StampWallSpan(grid, alongX, innerUMin, innerUMax, zRecess, zRecess, my, my, VoxelMaterial.StructuralSteel, buildingId, 104);
            }

            for (int c = 0; c < cols; c++)
            {
                int pu0 = innerUMin + (c * innerW) / cols + (c > 0 ? 1 : 0);
                int pu1 = (c == cols - 1) ? innerUMax : innerUMin + ((c + 1) * innerW) / cols - 1;
                if (c > 0 && r == 0)
                {
                    int mu = innerUMin + (c * innerW) / cols;
                    StampWallSpan(grid, alongX, mu, mu, zRecess, zRecess, innerYMin, innerYMax, VoxelMaterial.StructuralSteel, buildingId, 104);
                }

                if (pu0 <= pu1 && py0 <= py1)
                {
                    ushort paneId = grid.AllocateUnitId();
                    byte tint = (byte)(96 + ((Hash3(pu0, py0, zRecess, 511) % 4) * 20));
                    StampWallSpan(grid, alongX, pu0, pu1, zRecess, zRecess, py0, py1, VoxelMaterial.Glass, buildingId, tint, paneId);
                }
            }
        }
    }

    private static void StampWarehouseStorageRack(
        IVoxelGridAccess grid, int xStart, int xEnd, int zBack, int zFront, byte buildingId)
    {
        // Grounded WoodBeam rack posts at 3 bays
        int midX = (xStart + xEnd) / 2;
        int[] postXs = { xStart, midX, xEnd };
        foreach (int px in postXs)
        {
            FillBox(grid, px, 0, zBack, px, 14, zBack, VoxelMaterial.WoodBeam, buildingId, 112);
            FillBox(grid, px, 0, zFront, px, 14, zFront, VoxelMaterial.WoodBeam, buildingId, 112);
            // Cross-braces connecting front & back rack posts
            FillBox(grid, px, 7, zBack, px, 7, zFront, VoxelMaterial.WoodBeam, buildingId, 128);
            FillBox(grid, px, 14, zBack, px, 14, zFront, VoxelMaterial.WoodBeam, buildingId, 128);
        }

        // Two horizontal WoodPlank pallet shelving decks (vy = 7 and vy = 14)
        FillWoodPlankFloor(grid, xStart, xEnd, zBack, zFront, y: 7, alongX: true, buildingId, wallSalt: 340);
        FillWoodPlankFloor(grid, xStart, xEnd, zBack, zFront, y: 14, alongX: true, buildingId, wallSalt: 341);

        // Two grounded hollow wooden shipping crates resting on the lower shelf & floor
        StampWoodenCrate(grid, xStart + 3, 0, zBack + 1, sizeX: 6, sizeY: 5, sizeZ: 5, buildingId);
        StampWoodenCrate(grid, midX + 3, 8, zBack + 1, sizeX: 6, sizeY: 5, sizeZ: 5, buildingId);
    }

    private static void StampWoodenCrate(
        IVoxelGridAccess grid, int x0, int y0, int z0, int sizeX, int sizeY, int sizeZ, byte buildingId)
    {
        int x1 = x0 + sizeX - 1, y1 = y0 + sizeY - 1, z1 = z0 + sizeZ - 1;
        ushort crateId = grid.AllocateUnitId();
        for (int x = x0; x <= x1; x++)
        {
            for (int y = y0; y <= y1; y++)
            {
                for (int z = z0; z <= z1; z++)
                {
                    bool onSurface = x == x0 || x == x1 || y == y0 || y == y1 || z == z0 || z == z1;
                    if (!onSurface) continue;
                    bool onEdge = ((x == x0 || x == x1 ? 1 : 0) + (y == y0 || y == y1 ? 1 : 0) + (z == z0 || z == z1 ? 1 : 0)) >= 2;
                    VoxelMaterial mat = onEdge ? VoxelMaterial.WoodBeam : VoxelMaterial.WoodPlank;
                    byte cv = onEdge ? (byte)96 : (byte)136;
                    SetVoxelSafe(grid, x, y, z, VoxelCell.Create(mat, crateId, cv, buildingId));
                }
            }
        }
    }

    private static void StampWarehouseSkylight(
        IVoxelGridAccess grid, int xMin, int xMax, int zMin, int zMax, int baseY, byte buildingId)
    {
        // Raised StructuralSteel skylight curb resting cleanly on vy = 34 roof deck
        FillHollowRect(grid, xMin, xMax, zMin, zMax, baseY, baseY, VoxelMaterial.StructuralSteel, buildingId, 92);

        // Pitched glass & steel skylight rising 5 voxels from baseY+1 up to ridge at midZ (100% 6-neighbor face-connected!)
        int midZLo = (zMin + zMax) / 2;
        int midZHi = midZLo + 1;
        int halfSpan = midZLo - zMin; // 10 voxels
        const int rise = 5;           // peak at vy = baseY + 5 = 40

        for (int dz = 0; dz <= halfSpan; dz++)
        {
            int yCurr = baseY + 1 + (dz * rise) / halfSpan;
            int yPrev = dz == 0 ? baseY : baseY + 1 + ((dz - 1) * rise) / halfSpan;
            int yLo = Math.Min(yCurr, yPrev);
            int yHi = Math.Max(yCurr, yPrev);

            int zSouth = zMax - dz;
            int zNorth = zMin + dz;

            // End gable steel frames at xMin and xMax (closing both triangular ends cleanly)
            FillBox(grid, xMin, baseY + 1, zNorth, xMin, yCurr, zNorth, VoxelMaterial.StructuralSteel, buildingId, 100);
            FillBox(grid, xMin, baseY + 1, zSouth, xMin, yCurr, zSouth, VoxelMaterial.StructuralSteel, buildingId, 100);
            FillBox(grid, xMax, baseY + 1, zNorth, xMax, yCurr, zNorth, VoxelMaterial.StructuralSteel, buildingId, 100);
            FillBox(grid, xMax, baseY + 1, zSouth, xMax, yCurr, zSouth, VoxelMaterial.StructuralSteel, buildingId, 100);

            // Sloped glazing panes & transverse steel mullions every 8 voxels
            for (int vx = xMin + 1; vx <= xMax - 1; vx++)
            {
                bool isMullion = ((vx - xMin) % 8 == 0) || dz == halfSpan;
                VoxelMaterial m = isMullion ? VoxelMaterial.StructuralSteel : VoxelMaterial.Glass;
                byte cv = isMullion ? (byte)96 : (byte)112;
                // Stamp vertical overlap [yLo..yHi] when stepping up so every sloped voxel shares a face!
                for (int yy = yLo; yy <= yHi; yy++)
                {
                    SetVoxelSafe(grid, vx, yy, zNorth, VoxelCell.Create(m, 0, cv, buildingId));
                    SetVoxelSafe(grid, vx, yy, zSouth, VoxelCell.Create(m, 0, cv, buildingId));
                }
            }
        }

        // Assign distinct UnitIds to each skylight Glass bay for crisp shattering
        for (int bay = 0; bay < 4; bay++)
        {
            int bx0 = xMin + 1 + bay * 8;
            int bx1 = Math.Min(xMax - 1, bx0 + 6);
            ushort northPane = grid.AllocateUnitId();
            ushort southPane = grid.AllocateUnitId();
            for (int vx = bx0; vx <= bx1; vx++)
            {
                for (int vz = zMin; vz <= zMax; vz++)
                {
                    for (int vy = baseY + 1; vy <= baseY + rise; vy++)
                    {
                        var cell = grid.GetVoxel(new VoxelCoord(vx, vy, vz));
                        if (cell.Material == VoxelMaterial.Glass)
                        {
                            cell.UnitId = vz <= midZLo ? northPane : southPane;
                            grid.SetVoxel(new VoxelCoord(vx, vy, vz), cell);
                        }
                    }
                }
            }
        }

        // Continuous dark StructuralSteel ridge beam at peak
        FillBox(grid, xMin, baseY + rise, midZLo, xMax, baseY + rise, midZHi, VoxelMaterial.StructuralSteel, buildingId, 88);
    }

    private static void StampRooftopHvacUnit(
        IVoxelGridAccess grid, int x0, int z0, int widthX, int depthZ, int baseY, int height, byte buildingId)
    {
        int x1 = x0 + widthX - 1;
        int z1 = z0 + depthZ - 1;
        int y1 = baseY + height - 1;

        // Grounded steel skid rails sitting directly on roof deck
        FillBox(grid, x0, baseY, z0, x1, baseY, z0, VoxelMaterial.StructuralSteel, buildingId, 96);
        FillBox(grid, x0, baseY, z1, x1, baseY, z1, VoxelMaterial.StructuralSteel, buildingId, 96);

        // Hollow brushed SheetMetal housing with louvered side intake & top fan grille
        for (int x = x0; x <= x1; x++)
        {
            for (int y = baseY + 1; y <= y1; y++)
            {
                for (int z = z0; z <= z1; z++)
                {
                    bool onWall = x == x0 || x == x1 || z == z0 || z == z1;
                    bool onTop = y == y1;
                    if (!onWall && !onTop) continue;

                    // Dark StructuralSteel exhaust fan shroud on top center & horizontal louver strip on sides
                    bool isTopFan = onTop && x >= x0 + 2 && x <= x1 - 2 && z >= z0 + 2 && z <= z1 - 2;
                    bool isSideLouver = onWall && !onTop && y == baseY + 2 && (x > x0 + 1 && x < x1 - 1 || z > z0 + 1 && z < z1 - 1);
                    if (isTopFan)
                    {
                        bool gridBar = ((x - x0) & 1) == 0 || ((z - z0) & 1) == 0;
                        SetVoxelSafe(grid, x, y, z, VoxelCell.Create(VoxelMaterial.StructuralSteel, 0, gridBar ? (byte)80 : (byte)160, buildingId));
                    }
                    else if (isSideLouver)
                    {
                        SetVoxelSafe(grid, x, y, z, VoxelCell.Create(VoxelMaterial.StructuralSteel, 0, 128, buildingId));
                    }
                    else
                    {
                        byte cv = (byte)((y & 1) == 0 ? 88 : 136);
                        SetVoxelSafe(grid, x, y, z, VoxelCell.Create(VoxelMaterial.SheetMetal, 0, cv, buildingId));
                    }
                }
            }
        }

        // SheetMetal supply duct elbow stepping down onto roof deck beside unit
        FillBox(grid, x1 + 1, baseY, z0 + 2, x1 + 2, baseY + 2, z0 + 4, VoxelMaterial.SheetMetal, buildingId, 112);
    }

    // =========================================================================
    // 2. Timber Craftsman Cabin (X: -14.0..-8.0m, Z: +6.0..+11.5m, H: ~5.5m)
    // =========================================================================

    /// <summary>
    /// Stamps the Timber Craftsman Cabin into <paramref name="grid"/>:
    /// <c>vx = -112..-64</c> (~6.0m), <c>vz = 48..91</c> (5.5m), <c>vy = 0..44</c> (5.625m).
    /// Features cut-stone foundation skirt, 100% flush honey-cedar horizontal plank walls with dark
    /// <see cref="VoxelMaterial.WoodBeam"/> corner posts &amp; top plate, front covered porch with timber columns
    /// &amp; plank deck, recessed multi-pane glass windows, stepped pitched <see cref="VoxelMaterial.RoofShingle"/>
    /// gable roof resting on interior timber rafters &amp; ridge beam, and a heavy cut-stone &amp; running-bond brick
    /// chimney braced on a timber hearth mantel collar so burning the cabin drops the heavy chimney dramatically!
    /// </summary>
    public static int StampTimberCabin(IVoxelGridAccess grid, byte buildingId = 2)
    {
        ArgumentNullException.ThrowIfNull(grid);
        int before = grid.SolidVoxelCount;

        // Main cabin body: vx = -112..-70 (43 voxels = 5.375m), vz = 48..79 (32 voxels = 4.0m)
        // Front covered porch (+Z camera-facing): vz = 80..91 (12 voxels = 1.5m)
        // Heavy exterior Stone & Brick Chimney (+X camera-facing gable side): vx = -70..-64, vz = 59..68
        const int xMin = -112, xMax = -70;
        const int zMin = 48, zMax = 79;
        const int zPorchMax = 91;
        const int eaveY = 23; // Top of perimeter walls / wood top plate
        const int ridgeZLo = 63, ridgeZHi = 64; // Exact center of vz = 48..79 (16 voxels each slope)
        const int ridgePeakY = 39;              // 1:1 45-deg pitched gable roof (23 + 16 = 39)

        // --- 1. Cut-Stone Foundation Skirt (vy = 0..2), Porch Piers & Front Stone Steps ---
        FillQuoinedPerimeterMasonry(
            grid, xMin, xMax, zMin, zMax,
            thickness: 2, yMin: 0, yMax: 2,
            buildingId, VoxelMaterial.Stone, brickLength: 4, courseHeight: 2, saltBase: 400);

        // Grounded Stone piers under the 4 front porch columns + perimeter porch stone apron
        int[] porchPostXs = { -112, -99, -84, -71 };
        foreach (int px in porchPostXs)
        {
            FillBox(grid, px, 0, zPorchMax - 2, px + 1, 2, zPorchMax - 1, VoxelMaterial.Stone, buildingId, 118);
        }
        // Continuous 1-voxel cut-stone porch skirt apron (vy = 0..1) connecting the 2x2 stone porch piers cleanly
        FillCutStoneWall(grid, alongX: true, xMin, xMax, zPorchMax - 1, zPorchMax - 1, 0, 1, buildingId, 408);
        FillCutStoneWall(grid, alongX: false, zMax + 1, zPorchMax - 2, xMin, xMin, 0, 1, buildingId, 409);
        FillCutStoneWall(grid, alongX: false, zMax + 1, zPorchMax - 2, xMax, xMax, 0, 1, buildingId, 410);
        // Stone entry steps in front of porch opening
        FillBox(grid, -96, 0, zPorchMax, -86, 1, zPorchMax, VoxelMaterial.Stone, buildingId, 88);

        // Grounded interior WoodBeam sleeper joists (vy = 0..1) supporting the vy = 2 wood plank floor
        for (int jx = xMin + 8; jx <= xMax - 8; jx += 9)
        {
            FillBox(grid, jx, 0, zMin + 2, jx, 1, zPorchMax - 2, VoxelMaterial.WoodBeam, buildingId, 120);
        }

        // --- 2. Honey-Cedar WoodPlank Cabin Floor & Covered Porch Deck (vy = 2) ---
        FillWoodPlankFloor(grid, xMin + 2, xMax - 2, zMin + 2, zMax - 2, y: 2, alongX: true, buildingId, 420);
        FillWoodPlankFloor(grid, xMin, xMax, zMax, zPorchMax - 1, y: 2, alongX: true, buildingId, 421);

        // --- 3. 100% Flush Honey-Cedar WoodPlank Walls (vy = 3..22) + Dark WoodBeam Corner Posts & Top Plate ---
        static bool IsCabinFrontOpening(int x, int y)
        {
            // Front door: x in [-94..-88], y in [3..17]
            if (x >= -94 && x <= -88 && y >= 3 && y <= 17) return true;
            // Two flanking windows: y in [8..16]
            if (y >= 8 && y <= 16 && ((x >= -107 && x <= -100) || (x >= -82 && x <= -75))) return true;
            return false;
        }

        static bool IsCabinBackOpening(int x, int y)
        {
            return y >= 8 && y <= 16 && ((x >= -105 && x <= -96) || (x >= -86 && x <= -77));
        }

        static bool IsCabinWestOpening(int z, int y)
        {
            return y >= 8 && y <= 16 && (z >= 58 && z <= 69);
        }

        static bool IsCabinEastOpening(int z, int y)
        {
            // Chimney breast occupies z in [59..68] — flanking windows at [52..56] & [71..75]
            if (z >= 59 && z <= 68 && y >= 3 && y <= 23) return true;
            return y >= 9 && y <= 16 && ((z >= 52 && z <= 56) || (z >= 71 && z <= 75));
        }

        // Flush horizontal honey-cedar plank walls between the 2x2 corner posts
        FillWoodPlankWall(grid, true,  xMin + 2, xMax - 2, zMax - 1, zMax,     3, eaveY - 1, buildingId, 430, IsCabinFrontOpening);
        FillWoodPlankWall(grid, true,  xMin + 2, xMax - 2, zMin,     zMin + 1, 3, eaveY - 1, buildingId, 431, IsCabinBackOpening);
        FillWoodPlankWall(grid, false, zMin + 2, zMax - 2, xMin,     xMin + 1, 3, eaveY - 1, buildingId, 432, IsCabinWestOpening);
        FillWoodPlankWall(grid, false, zMin + 2, zMax - 2, xMax - 1, xMax,     3, eaveY - 1, buildingId, 433, IsCabinEastOpening);

        // Dark structural WoodBeam 2x2 corner posts (vy = 3..23)
        FillBox(grid, xMin,     3, zMin,     xMin + 1, eaveY, zMin + 1, VoxelMaterial.WoodBeam, buildingId, 96);
        FillBox(grid, xMax - 1, 3, zMin,     xMax,     eaveY, zMin + 1, VoxelMaterial.WoodBeam, buildingId, 96);
        FillBox(grid, xMin,     3, zMax - 1, xMin + 1, eaveY, zMax,     VoxelMaterial.WoodBeam, buildingId, 96);
        FillBox(grid, xMax - 1, 3, zMax - 1, xMax,     eaveY, zMax,     VoxelMaterial.WoodBeam, buildingId, 96);

        // Continuous dark WoodBeam top plate around all 4 cabin walls (vy = 23)
        FillBox(grid, xMin, eaveY, zMin, xMax, eaveY, zMin + 1, VoxelMaterial.WoodBeam, buildingId, 112);
        FillBox(grid, xMin, eaveY, zMax - 1, xMax, eaveY, zMax, VoxelMaterial.WoodBeam, buildingId, 112);
        FillBox(grid, xMin, eaveY, zMin + 2, xMin + 1, eaveY, zMax - 2, VoxelMaterial.WoodBeam, buildingId, 112);
        FillBox(grid, xMax - 1, eaveY, zMin + 2, xMax, eaveY, zMax - 2, VoxelMaterial.WoodBeam, buildingId, 112);

        // --- 4. Front Covered Porch Columns, Railing & Header Beam (+Z) ---
        foreach (int px in porchPostXs)
        {
            FillBox(grid, px, 3, zPorchMax - 2, px + 1, 20, zPorchMax - 1, VoxelMaterial.WoodBeam, buildingId, 100);
        }
        // Heavy dark WoodBeam front porch header beam (vy = 20..21) & side porch tie beams
        FillBox(grid, xMin, 20, zPorchMax - 2, xMax, 21, zPorchMax - 1, VoxelMaterial.WoodBeam, buildingId, 108);
        FillBox(grid, xMin, 21, zMax + 1, xMin + 1, 22, zPorchMax - 2, VoxelMaterial.WoodBeam, buildingId, 108);
        FillBox(grid, xMax - 1, 21, zMax + 1, xMax, 22, zPorchMax - 2, VoxelMaterial.WoodBeam, buildingId, 108);

        // Craftsman wooden porch railings (left bay, right bay, and porch sides; open center stairs [-97..-85])
        StampPorchRailing(grid, alongX: true,  xMin + 2, -100, zPorchMax - 1, yDeck: 2, buildingId);
        StampPorchRailing(grid, alongX: true,  -82, xMax - 2, zPorchMax - 1, yDeck: 2, buildingId);
        StampPorchRailing(grid, alongX: false, zMax + 1, zPorchMax - 3, xMin, yDeck: 2, buildingId);
        StampPorchRailing(grid, alongX: false, zMax + 1, zPorchMax - 3, xMax, yDeck: 2, buildingId);

        // --- 5. Cabin Front Door & Recessed Multi-Pane Windows ---
        // Front door frame (WoodBeam) + recessed cedar door panel + upper glass window lite
        FillBox(grid, -94, 3, zMax - 1, -94, 17, zMax, VoxelMaterial.WoodBeam, buildingId, 88);
        FillBox(grid, -88, 3, zMax - 1, -88, 17, zMax, VoxelMaterial.WoodBeam, buildingId, 88);
        FillBox(grid, -94, 17, zMax - 1, -88, 17, zMax, VoxelMaterial.WoodBeam, buildingId, 88);
        FillWoodPlankWall(grid, true, -93, -89, zMax - 1, zMax - 1, 3, 11, buildingId, 445);
        ushort doorLiteId = grid.AllocateUnitId();
        FillBox(grid, -93, 12, zMax - 1, -89, 16, zMax - 1, VoxelMaterial.Glass, buildingId, 116, doorLiteId);
        // Cross mullion inside door lite
        FillBox(grid, -91, 12, zMax - 1, -91, 16, zMax - 1, VoxelMaterial.WoodBeam, buildingId, 96);
        FillBox(grid, -93, 14, zMax - 1, -89, 14, zMax - 1, VoxelMaterial.WoodBeam, buildingId, 96);

        // Recessed cabin windows with dark WoodBeam frames & mullions
        StampCabinWindow(grid, alongX: true,  -107, -100, 8, 16, vRecess: zMax - 1, vOuter: zMax, cols: 2, rows: 2, buildingId);
        StampCabinWindow(grid, alongX: true,  -82,  -75,  8, 16, vRecess: zMax - 1, vOuter: zMax, cols: 2, rows: 2, buildingId);
        StampCabinWindow(grid, alongX: true,  -105, -96,  8, 16, vRecess: zMin + 1, vOuter: zMin, cols: 2, rows: 2, buildingId);
        StampCabinWindow(grid, alongX: true,  -86,  -77,  8, 16, vRecess: zMin + 1, vOuter: zMin, cols: 2, rows: 2, buildingId);
        StampCabinWindow(grid, alongX: false, 58,   69,   8, 16, vRecess: xMin + 1, vOuter: xMin, cols: 3, rows: 2, buildingId);
        StampCabinWindow(grid, alongX: false, 52,   56,   9, 16, vRecess: xMax - 1, vOuter: xMax, cols: 1, rows: 2, buildingId);
        StampCabinWindow(grid, alongX: false, 71,   75,   9, 16, vRecess: xMax - 1, vOuter: xMax, cols: 1, rows: 2, buildingId);

        // --- 6. Flush Triangular WoodPlank Gable End Walls (vy = 24..38) ---
        for (int dy = 1; dy <= 15; dy++)
        {
            int y = eaveY + dy;
            int gzMin = zMin + dy;
            int gzMax = zMax - dy;
            if (gzMin > gzMax) break;
            // West (-X) gable triangle (1-voxel flush outer cedar siding!)
            FillWoodPlankWall(grid, false, gzMin, gzMax, xMin, xMin, y, y, buildingId, 460 + dy);
            // East (+X) gable triangle (leaving chimney shaft slot z in [60..67] cleanly framed)
            FillWoodPlankWall(grid, false, gzMin, gzMax, xMax, xMax, y, y, buildingId, 480 + dy,
                isOpening: (z, _) => z >= 60 && z <= 67);
        }

        // --- 7. Interior WoodBeam Ridge Beam, Rafters, Collar Ties & Pitched RoofShingle Gable Roof ---
        // Heavy central WoodBeam ridge beam spanning the full gable length
        FillBox(grid, xMin, ridgePeakY - 2, ridgeZLo, xMax, ridgePeakY - 1, ridgeZHi, VoxelMaterial.WoodBeam, buildingId, 92);

        // 5 interior WoodBeam rafters (1.0m realistic spacing) & collar ties underneath the roof slopes
        int[] rafterXs = { -108, -100, -91, -82, -74 };
        foreach (int rx in rafterXs)
        {
            for (int step = 0; step <= 15; step++)
            {
                int ry = eaveY + step;
                int rzBack = zMin + step;
                int rzFront = zMax - step;
                SetVoxelSafe(grid, rx, ry, rzBack, VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 108, buildingId));
                if (step > 0) SetVoxelSafe(grid, rx, ry - 1, rzBack, VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 108, buildingId));

                SetVoxelSafe(grid, rx, ry, rzFront, VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 108, buildingId));
                if (step > 0) SetVoxelSafe(grid, rx, ry - 1, rzFront, VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 108, buildingId));
            }
            if (rx == -100 || rx == -91 || rx == -82)
            {
                FillBox(grid, rx, 29, zMin + 6, rx, 29, zMax - 6, VoxelMaterial.WoodBeam, buildingId, 118);
            }
        }

        // Stepped 45-deg pitched RoofShingle gable roof (1 voxel overhang at gable ends vx = -112..-69)
        // Each step places a horizontal RoofShingle course with a vertical WoodPlank/RoofShingle backing
        // so every single roof voxel is 6-neighbor face-connected with zero light leaks!
        for (int step = 0; step <= 15; step++)
        {
            int yShingle = eaveY + 1 + step; // 24..39
            int zNorth = zMin + step;        // 48..63
            int zSouth = zMax - step;        // 79..64

            ushort northCourseId = grid.AllocateUnitId();
            ushort southCourseId = grid.AllocateUnitId();
            byte northShade = (byte)(64 + ((step * 37) % 128));
            byte southShade = (byte)(64 + (((step + 2) * 37) % 128));

            for (int vx = xMin; vx <= xMax; vx++)
            {
                // Keep chimney flue exit slot open at vx >= xMax - 1, z in [60..67]
                bool inChimneyNorth = vx >= xMax - 1 && zNorth >= 60 && zNorth <= 67;
                bool inChimneySouth = vx >= xMax - 1 && zSouth >= 60 && zSouth <= 67;

                // Change shingle UnitId every 6 voxels along X so roof shingles break in realistic slate strips
                if ((vx - xMin) % 6 == 0 && vx > xMin)
                {
                    northCourseId = grid.AllocateUnitId();
                    southCourseId = grid.AllocateUnitId();
                    northShade = (byte)(56 + ((Hash3(vx, yShingle, zNorth, 601) % 7) * 24));
                    southShade = (byte)(56 + ((Hash3(vx, yShingle, zSouth, 602) % 7) * 24));
                }

                if (!inChimneyNorth)
                {
                    SetVoxelSafe(grid, vx, yShingle, zNorth, VoxelCell.Create(VoxelMaterial.RoofShingle, northCourseId, northShade, buildingId));
                    // 6-neighbor face-bridge step directly beneath shingle (WoodPlank roof sheathing!)
                    if (step > 0)
                        SetVoxelSafe(grid, vx, yShingle - 1, zNorth, VoxelCell.Create(VoxelMaterial.WoodPlank, 0, 128, buildingId));
                }

                if (!inChimneySouth)
                {
                    SetVoxelSafe(grid, vx, yShingle, zSouth, VoxelCell.Create(VoxelMaterial.RoofShingle, southCourseId, southShade, buildingId));
                    if (step > 0)
                        SetVoxelSafe(grid, vx, yShingle - 1, zSouth, VoxelCell.Create(VoxelMaterial.WoodPlank, 0, 128, buildingId));
                }
            }
        }
        // Dark slate RoofShingle ridge cap running cleanly along peak (vy = 40, vz = 63..64)
        FillBox(grid, xMin, ridgePeakY + 1, ridgeZLo, xMax - 2, ridgePeakY + 1, ridgeZHi, VoxelMaterial.RoofShingle, buildingId, 52);

        // Seamless gentle-slope front covered porch roof extending from vz = 80 (vy = 24) to vz = 91 (vy = 21)
        for (int dz = 1; dz <= 12; dz++)
        {
            int vz = zMax + dz; // 80..91
            int yPorchRoof = 24 - (dz - 1) / 4; // 24,24,24,24, 23,23,23,23, 22,22,22,22
            int yPrev = dz == 1 ? 24 : 24 - (dz - 2) / 4;

            for (int vx = xMin; vx <= xMax; vx++)
            {
                byte shade = (byte)(64 + ((Hash3(vx >> 2, yPorchRoof, vz, 615) % 6) * 24));
                SetVoxelSafe(grid, vx, yPorchRoof, vz, VoxelCell.Create(VoxelMaterial.RoofShingle, 0, shade, buildingId));
                // Ensure step-down is 6-neighbor face connected
                if (yPorchRoof < yPrev)
                    SetVoxelSafe(grid, vx, yPrev, vz, VoxelCell.Create(VoxelMaterial.WoodPlank, 0, 124, buildingId));
                // WoodBeam porch rafters underneath every 7 voxels connecting cleanly into porch header beam (vy = 20..21)
                if ((vx - xMin) % 7 == 0 || vx == xMax)
                {
                    SetVoxelSafe(grid, vx, yPorchRoof - 1, vz, VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 104, buildingId));
                }
            }
        }

        // --- 8. Heavy Cut-Stone & Brick Chimney on +X Gable Wall (vx = -70..-64, vz = 59..68, vy = 0..44) ---
        // Architecture designed specifically for authentic fire-collapse physics:
        // - vy = 0..4:  Grounded Cut-Stone fireplace hearth & base plinth.
        // - vy = 5..7:  Heavy dark WoodBeam rustic timber mantel & hearth crib collar tied into the cabin timber walls!
        //               (Rock-solid when intact: ~85 kPa vs 340 kPa WoodBeam limit!)
        // - vy = 8..24: Heavy running-bond Cut-Stone lower chimney breast (hollow smoke flue inside).
        // - vy = 25..42: Running-bond kiln-fired Brick upper chimney stack rising high through the roofline!
        // - vy = 43..44: Corbeled Cut-Stone chimney crown cap!
        // When fire burns away the cabin's timber walls, rafters & timber mantel collar (vy = 5..7), the entire
        // heavy Stone+Brick upper chimney stack (vy = 8..44) completely loses support and tips/crashes through the ruins!

        // Grounded Stone fireplace hearth base (vy = 0..4) with recessed interior firebox opening
        FillCutStoneBoxHollow(grid, x0: -70, x1: -64, z0: 59, z1: 68, y0: 0, y1: 4,
            wallThick: 2, buildingId, salt: 501,
            isCutout: (x, y, z) => x <= -69 && y >= 2 && y <= 4 && z >= 62 && z <= 65);
        // Solid stone hearth floor pad inside firebox at vy = 0..2
        FillBox(grid, -70, 0, 61, -66, 2, 66, VoxelMaterial.Stone, buildingId, 112);

        // Heavy rustic dark WoodBeam timber mantel & chimney-breast crib saddle (vy = 5..7)
        // Spans the entire chimney cross-section so burning wood severs 100% of ground paths to upper chimney!
        for (int vy = 5; vy <= 7; vy++)
        {
            ushort mantelId = grid.AllocateUnitId();
            byte cv = vy == 6 ? (byte)84 : (byte)112;
            for (int vx = -70; vx <= -64; vx++)
            {
                for (int vz = 59; vz <= 68; vz++)
                {
                    bool insideFlue = vx >= -68 && vx <= -67 && vz >= 62 && vz <= 65;
                    if (insideFlue) continue;
                    SetVoxelSafe(grid, vx, vy, vz, VoxelCell.Create(VoxelMaterial.WoodBeam, mantelId, cv, buildingId));
                }
            }
        }

        // Heavy Cut-Stone lower chimney shaft (vy = 8..17 full breast, vy = 18..24 stepped taper)
        FillCutStoneBoxHollow(grid, x0: -70, x1: -64, z0: 59, z1: 68, y0: 8, y1: 17,
            wallThick: 2, buildingId, salt: 510);
        FillCutStoneBoxHollow(grid, x0: -70, x1: -64, z0: 60, z1: 67, y0: 18, y1: 24,
            wallThick: 2, buildingId, salt: 520);

        // Tall Running-Bond Brick upper chimney stack (vy = 25..42) rising proudly through the roof!
        FillQuoinedPerimeterMasonry(
            grid, xMin: -70, xMax: -65, zMin: 61, zMax: 66,
            thickness: 2, yMin: 25, yMax: 42,
            buildingId, VoxelMaterial.Brick, brickLength: 3, courseHeight: 1, saltBase: 540);

        // Corbeled Cut-Stone chimney crown cap (vy = 43..44) with open smoke flue center
        FillCutStoneBoxHollow(grid, x0: -70, x1: -64, z0: 60, z1: 67, y0: 43, y1: 44,
            wallThick: 2, buildingId, salt: 560);

        return grid.SolidVoxelCount - before;
    }

    private static void StampPorchRailing(
        IVoxelGridAccess grid, bool alongX, int uMin, int uMax, int vLine, int yDeck, byte buildingId)
    {
        if (uMin > uMax) return;
        ushort topRailId = grid.AllocateUnitId();
        ushort botRailId = grid.AllocateUnitId();
        // Bottom rail (yDeck + 2) and top handrail (yDeck + 6)
        StampWallSpan(grid, alongX, uMin, uMax, vLine, vLine, yDeck + 2, yDeck + 2, VoxelMaterial.WoodBeam, buildingId, 118, botRailId);
        StampWallSpan(grid, alongX, uMin, uMax, vLine, vLine, yDeck + 6, yDeck + 6, VoxelMaterial.WoodBeam, buildingId, 92, topRailId);
        // Vertical balusters grounded into porch deck every 3 voxels
        for (int u = uMin; u <= uMax; u += 3)
        {
            StampWallSpan(grid, alongX, u, u, vLine, vLine, yDeck + 1, yDeck + 5, VoxelMaterial.WoodPlank, buildingId, 136);
        }
    }

    private static void StampCabinWindow(
        IVoxelGridAccess grid, bool alongX, int uMin, int uMax, int yMin, int yMax,
        int vRecess, int vOuter, int cols, int rows, byte buildingId)
    {
        int vLo = Math.Min(vRecess, vOuter);
        int vHi = Math.Max(vRecess, vOuter);

        // Rustic dark WoodBeam sill & header frame
        StampWallSpan(grid, alongX, uMin - 1, uMax + 1, vLo, vHi, yMin - 1, yMin - 1, VoxelMaterial.WoodBeam, buildingId, 88);
        StampWallSpan(grid, alongX, uMin - 1, uMax + 1, vLo, vHi, yMax + 1, yMax + 1, VoxelMaterial.WoodBeam, buildingId, 88);

        // Inner WoodBeam window sash frame recessed at vRecess
        StampWallSpan(grid, alongX, uMin, uMax, vRecess, vRecess, yMin, yMin, VoxelMaterial.WoodBeam, buildingId, 96);
        StampWallSpan(grid, alongX, uMin, uMax, vRecess, vRecess, yMax, yMax, VoxelMaterial.WoodBeam, buildingId, 96);
        StampWallSpan(grid, alongX, uMin, uMin, vRecess, vRecess, yMin, yMax, VoxelMaterial.WoodBeam, buildingId, 96);
        StampWallSpan(grid, alongX, uMax, uMax, vRecess, vRecess, yMin, yMax, VoxelMaterial.WoodBeam, buildingId, 96);

        int iu0 = uMin + 1, iu1 = uMax - 1;
        int iy0 = yMin + 1, iy1 = yMax - 1;
        if (iu0 > iu1 || iy0 > iy1) return;

        int iw = iu1 - iu0 + 1;
        int ih = iy1 - iy0 + 1;

        for (int r = 0; r < rows; r++)
        {
            int py0 = iy0 + (r * ih) / rows + (r > 0 ? 1 : 0);
            int py1 = (r == rows - 1) ? iy1 : iy0 + ((r + 1) * ih) / rows - 1;
            if (r > 0)
            {
                int my = iy0 + (r * ih) / rows;
                StampWallSpan(grid, alongX, iu0, iu1, vRecess, vRecess, my, my, VoxelMaterial.WoodBeam, buildingId, 108);
            }

            for (int c = 0; c < cols; c++)
            {
                int pu0 = iu0 + (c * iw) / cols + (c > 0 ? 1 : 0);
                int pu1 = (c == cols - 1) ? iu1 : iu0 + ((c + 1) * iw) / cols - 1;
                if (c > 0 && r == 0)
                {
                    int mu = iu0 + (c * iw) / cols;
                    StampWallSpan(grid, alongX, mu, mu, vRecess, vRecess, iy0, iy1, VoxelMaterial.WoodBeam, buildingId, 108);
                }

                if (pu0 <= pu1 && py0 <= py1)
                {
                    ushort paneId = grid.AllocateUnitId();
                    StampWallSpan(grid, alongX, pu0, pu1, vRecess, vRecess, py0, py1, VoxelMaterial.Glass, buildingId, 108, paneId);
                }
            }
        }
    }

    private static void FillCutStoneBoxHollow(
        IVoxelGridAccess grid, int x0, int x1, int z0, int z1, int y0, int y1,
        int wallThick, byte buildingId, int salt, Func<int, int, int, bool>? isCutout = null)
    {
        for (int y = y0; y <= y1; y += 2)
        {
            int courseY1 = Math.Min(y1, y + 1);
            int courseIdx = (y - y0) / 2;
            bool odd = (courseIdx & 1) == 1;

            int innerX0 = x0 + wallThick;
            int innerX1 = x1 - wallThick;
            int innerZ0 = z0 + wallThick;
            int innerZ1 = z1 - wallThick;

            // North & South faces
            int xSpan0 = odd ? innerX0 : x0;
            int xSpan1 = odd ? innerX1 : x1;
            if (xSpan0 <= xSpan1)
            {
                FillRunningBondBrickWall(grid, true, xSpan0, xSpan1, z0, Math.Min(z1, z0 + wallThick - 1), y, courseY1,
                    buildingId, salt + courseIdx * 11, VoxelMaterial.Stone,
                    isCutout == null ? null : (x, yy) => isCutout(x, yy, z0), brickLength: 3, courseHeight: 2);
                FillRunningBondBrickWall(grid, true, xSpan0, xSpan1, Math.Max(z0, z1 - wallThick + 1), z1, y, courseY1,
                    buildingId, salt + courseIdx * 13 + 3, VoxelMaterial.Stone,
                    isCutout == null ? null : (x, yy) => isCutout(x, yy, z1), brickLength: 3, courseHeight: 2);
            }

            // West & East faces
            int zSpan0 = odd ? z0 : innerZ0;
            int zSpan1 = odd ? z1 : innerZ1;
            if (zSpan0 <= zSpan1)
            {
                FillRunningBondBrickWall(grid, false, zSpan0, zSpan1, x0, Math.Min(x1, x0 + wallThick - 1), y, courseY1,
                    buildingId, salt + courseIdx * 17 + 5, VoxelMaterial.Stone,
                    isCutout == null ? null : (z, yy) => isCutout(x0, yy, z), brickLength: 3, courseHeight: 2);
                FillRunningBondBrickWall(grid, false, zSpan0, zSpan1, Math.Max(x0, x1 - wallThick + 1), x1, y, courseY1,
                    buildingId, salt + courseIdx * 19 + 7, VoxelMaterial.Stone,
                    isCutout == null ? null : (z, yy) => isCutout(x1, yy, z), brickLength: 3, courseHeight: 2);
            }
        }
    }

    // =========================================================================
    // 3. 4-Story Reinforced Concrete Office Tower (X: -18.5..-10.5m, Z: -10.5..-2.5m, H: 12.0m)
    // =========================================================================

    /// <summary>
    /// Stamps the 4-Story Office Tower into <paramref name="grid"/>:
    /// <c>vx = -148..-85</c> (8.0m), <c>vz = -84..-21</c> (8.0m), <c>vy = 0..96</c> (12.125m, 4 stories x 22 voxels).
    /// Features 8 heavy <c>4x4</c> poured concrete perimeter columns with internal <see cref="VoxelMaterial.RebarSteel"/>
    /// vertical cores, 5 reinforced 3-voxel-thick coffered concrete + rebar floor/roof slabs (<c>vy = 0..2, 22..24, 44..46, 66..68, 88..90</c>),
    /// recessed translucent glass curtain walls framed in dark anodized <see cref="VoxelMaterial.StructuralSteel"/> mullions,
    /// ground-floor modernist concrete lobby arcade &amp; recessed entry doors, interior <see cref="VoxelMaterial.ConcreteInterior"/>
    /// core walls, roof parapet (<c>vy = 91..95</c>), rooftop glass skylight, and twin sheet-metal HVAC units.
    /// </summary>
    public static int StampOfficeTower(IVoxelGridAccess grid, byte buildingId = 3)
    {
        ArgumentNullException.ThrowIfNull(grid);
        int before = grid.SolidVoxelCount;

        const int xMin = -148, xMax = -85; // 64 voxels = 8.000m (X in [-18.5m .. -10.5m])
        const int zMin = -84,  zMax = -21; // 64 voxels = 8.000m (Z in [-10.5m .. -2.5m])

        // 8 perimeter 4x4 structural concrete columns: corners + mid-span (exact symmetry: 4 + 26 + 4 + 26 + 4 = 64!)
        int[] colXStarts = { -148, -118, -88 };
        int[] colZStarts = { -84,  -54,  -24 };

        // Central interior ConcreteInterior elevator/service core (8x8 footprint with 2x2 structural Concrete corner piers)
        const int coreX0 = -120, coreX1 = -113;
        const int coreZ0 = -56,  coreZ1 = -49;

        // Multi-story sunlit atrium & rooftop glass skylight well in back-left quadrant (22x22 open sunlit gallery!)
        // (keeps front-right anvil drop bay [-110..-89, -46..-25] 100% solid reinforced concrete+rebar all 4 floors!)
        const int skyX0 = -144, skyX1 = -123;
        const int skyZ0 = -80,  skyZ1 = -59;

        // --- 1. 5 Reinforced Concrete + RebarSteel Floor & Roof Slabs (3 voxels thick each) ---
        int[] slabBaseYs = { 0, 22, 44, 66, 88 };
        for (int s = 0; s < slabBaseYs.Length; s++)
        {
            int y0 = slabBaseYs[s];
            bool isGround = s == 0;
            bool isRoof = s == slabBaseYs.Length - 1;
            StampReinforcedOfficeSlab(
                grid, xMin, xMax, zMin, zMax, y0,
                coreX0, coreX1, coreZ0, coreZ1,
                isGroundSlab: isGround,
                hasElevatorShaftHole: !isGround && !isRoof,
                hasAtriumOpening: !isGround,
                skyX0, skyX1, skyZ0, skyZ1,
                buildingId);
        }

        // --- 2. 8 Heavy 4x4 Concrete Perimeter Columns with Embedded 2x2 RebarSteel Cores (vy = 0..90) ---
        foreach (int cx0 in colXStarts)
        {
            foreach (int cz0 in colZStarts)
            {
                // Skip center grid intersection (occupied by hollow elevator core)
                if (cx0 == -118 && cz0 == -54) continue;

                for (int vy = 0; vy <= 90; vy++)
                {
                    byte formTone = (byte)(64 + ((vy / 11) % 3) * 18);
                    for (int dx = 0; dx < 4; dx++)
                    {
                        for (int dz = 0; dz < 4; dz++)
                        {
                            // Embed 4 continuous vertical RebarSteel rods inside the concrete column core
                            bool isRebar = (dx == 1 || dx == 2) && (dz == 1 || dz == 2) && vy >= 1 && vy <= 89;
                            VoxelMaterial mat = isRebar ? VoxelMaterial.RebarSteel : VoxelMaterial.Concrete;
                            byte cv = isRebar ? (byte)112 : formTone;
                            SetVoxelSafe(grid, cx0 + dx, vy, cz0 + dz, VoxelCell.Create(mat, 0, cv, buildingId));
                        }
                    }
                }
            }
        }

        // --- 3. Interior Core Walls (Reinforced Concrete Corner/Jamb Piers + ConcreteInterior Infill) ---
        for (int floor = 0; floor < 4; floor++)
        {
            int clearY0 = slabBaseYs[floor] + 3;     // 3, 25, 47, 69
            int clearY1 = slabBaseYs[floor + 1] - 1; // 21, 43, 65, 87

            for (int vy = clearY0; vy <= clearY1; vy++)
            {
                byte wallTone = (byte)(88 + ((vy / 8) % 2) * 20);
                for (int vx = coreX0; vx <= coreX1; vx++)
                {
                    for (int vz = coreZ0; vz <= coreZ1; vz++)
                    {
                        bool onCoreEdge = vx == coreX0 || vx == coreX1 || vz == coreZ0 || vz == coreZ1;
                        // 2x2 structural Concrete corner piers carry 4-story core load cleanly!
                        bool isCorePier = (vx <= coreX0 + 1 || vx >= coreX1 - 1) && (vz <= coreZ0 + 1 || vz >= coreZ1 - 1);
                        if (!onCoreEdge && !isCorePier) continue;

                        // Elevator lobby doorway opening on camera-facing +Z core wall
                        bool isDoorway = vz >= coreZ1 - 1 && vx >= -118 && vx <= -115 && vy <= clearY0 + 14;
                        if (isDoorway) continue;

                        VoxelMaterial m = isCorePier ? VoxelMaterial.Concrete : VoxelMaterial.ConcreteInterior;
                        SetVoxelSafe(grid, vx, vy, vz, VoxelCell.Create(m, 0, wallTone, buildingId));
                    }
                }
            }
            // Dark anodized aluminum (SheetMetal) elevator doorway lintel trim
            FillBox(grid, -118, clearY0 + 15, coreZ1, -115, clearY0 + 15, coreZ1, VoxelMaterial.SheetMetal, buildingId, 240);

            // Sleek dark anodized atrium gallery safety guardrail around back-left sunlit atrium on Floors 2..4
            if (floor >= 1)
            {
                int railY = clearY0 + 4;
                FillHollowRect(grid, skyX0 - 1, skyX1 + 1, skyZ0 - 1, skyZ1 + 1, railY, railY, VoxelMaterial.SheetMetal, buildingId, 240);
                int[] postXs = { skyX0 - 1, (skyX0 + skyX1) / 2, skyX1 + 1 };
                int[] postZs = { skyZ0 - 1, (skyZ0 + skyZ1) / 2, skyZ1 + 1 };
                foreach (int px in postXs)
                {
                    FillBox(grid, px, clearY0, skyZ0 - 1, px, railY, skyZ0 - 1, VoxelMaterial.SheetMetal, buildingId, 240);
                    FillBox(grid, px, clearY0, skyZ1 + 1, px, railY, skyZ1 + 1, VoxelMaterial.SheetMetal, buildingId, 240);
                }
                foreach (int pz in postZs)
                {
                    FillBox(grid, skyX0 - 1, clearY0, pz, skyX0 - 1, railY, pz, VoxelMaterial.SheetMetal, buildingId, 240);
                    FillBox(grid, skyX1 + 1, clearY0, pz, skyX1 + 1, railY, pz, VoxelMaterial.SheetMetal, buildingId, 240);
                }
            }
        }

        // --- 4. Ground-Floor Modernist Concrete Lobby Arcade & Recessed Entry Doors (vy = 3..21) ---
        StampOfficeLobbyWall(grid, alongX: true,  uMin: xMin + 4, uMax: xMax - 4, vLine: zMax - 4, y0: 3, y1: 21, doorCenterU: -102, buildingId);
        StampOfficeLobbyWall(grid, alongX: false, uMin: zMin + 4, uMax: zMax - 4, vLine: xMax - 4, y0: 3, y1: 21, doorCenterU: -38,  buildingId);
        StampOfficeCurtainBay(grid, alongX: true,  -144, -119, vRecess: zMin + 2, y0: 3, y1: 21, hasSpandrelBase: true, buildingId);
        StampOfficeCurtainBay(grid, alongX: true,  -114, -89,  vRecess: zMin + 2, y0: 3, y1: 21, hasSpandrelBase: true, buildingId);
        StampOfficeCurtainBay(grid, alongX: false, -80,  -55,  vRecess: xMin + 2, y0: 3, y1: 21, hasSpandrelBase: true, buildingId);
        StampOfficeCurtainBay(grid, alongX: false, -50,  -25,  vRecess: xMin + 2, y0: 3, y1: 21, hasSpandrelBase: true, buildingId);
        // Clean arcade corner closure tying recessed +Z/-X and +X/-Z lobby walls into corner columns down to vy=0 apron
        FillBox(grid, xMin + 4, 1, zMax - 3, xMin + 4, 21, zMax - 1, VoxelMaterial.Concrete, buildingId, 92);
        FillBox(grid, xMax - 3, 1, zMin + 4, xMax - 1, 21, zMin + 4, VoxelMaterial.Concrete, buildingId, 92);

        // --- 5. Upper Stories (Floors 2, 3, 4): Recessed Glass Curtain Wall Bays & Anodized Aluminum Mullions ---
        for (int floor = 1; floor < 4; floor++)
        {
            int clearY0 = slabBaseYs[floor] + 3;
            int clearY1 = slabBaseYs[floor + 1] - 1;

            StampOfficeCurtainBay(grid, alongX: true,  -144, -119, vRecess: zMax - 1, y0: clearY0, y1: clearY1, hasSpandrelBase: true, buildingId);
            StampOfficeCurtainBay(grid, alongX: true,  -114, -89,  vRecess: zMax - 1, y0: clearY0, y1: clearY1, hasSpandrelBase: true, buildingId);
            StampOfficeCurtainBay(grid, alongX: true,  -144, -119, vRecess: zMin + 1, y0: clearY0, y1: clearY1, hasSpandrelBase: true, buildingId);
            StampOfficeCurtainBay(grid, alongX: true,  -114, -89,  vRecess: zMin + 1, y0: clearY0, y1: clearY1, hasSpandrelBase: true, buildingId);
            StampOfficeCurtainBay(grid, alongX: false, -80,  -55,  vRecess: xMax - 1, y0: clearY0, y1: clearY1, hasSpandrelBase: true, buildingId);
            StampOfficeCurtainBay(grid, alongX: false, -50,  -25,  vRecess: xMax - 1, y0: clearY0, y1: clearY1, hasSpandrelBase: true, buildingId);
            StampOfficeCurtainBay(grid, alongX: false, -80,  -55,  vRecess: xMin + 1, y0: clearY0, y1: clearY1, hasSpandrelBase: true, buildingId);
            StampOfficeCurtainBay(grid, alongX: false, -50,  -25,  vRecess: xMin + 1, y0: clearY0, y1: clearY1, hasSpandrelBase: true, buildingId);
        }

        // --- 6. Roof Parapet (vy = 91..95), Rooftop Skylight & Twin SheetMetal HVAC Units (up to vy = 96) ---
        for (int vy = 91; vy <= 95; vy++)
        {
            byte tone = vy == 95 ? (byte)56 : (byte)96;
            FillHollowRect(grid, xMin, xMax, zMin, zMax, vy, vy, VoxelMaterial.Concrete, buildingId, tone);
        }
        foreach (int cx0 in new[] { -148, -87 })
        {
            foreach (int cz0 in new[] { -84, -23 })
            {
                FillBox(grid, cx0, 91, cz0, cx0 + 2, 95, cz0 + 2, VoxelMaterial.Concrete, buildingId, 76);
            }
        }

        // Rooftop anodized-aluminum-framed raised glass skylight over back-left sunlit atrium (vy = 91..93, 100% 6-neighbor face-connected!)
        FillHollowRect(grid, skyX0 - 1, skyX1 + 1, skyZ0 - 1, skyZ1 + 1, 91, 93, VoxelMaterial.SheetMetal, buildingId, 240);
        for (int vx = skyX0; vx <= skyX1; vx++)
        {
            for (int vz = skyZ0; vz <= skyZ1; vz++)
            {
                bool isBar = (vx == skyX0 + 7 || vx == skyX0 + 14 || vz == skyZ0 + 7 || vz == skyZ0 + 14);
                VoxelMaterial m = isBar ? VoxelMaterial.SheetMetal : VoxelMaterial.Glass;
                SetVoxelSafe(grid, vx, 93, vz, VoxelCell.Create(m, 0, isBar ? (byte)240 : (byte)112, buildingId));
            }
        }
        // Assign crisp Glass pane UnitIds across the 3x3 rooftop skylight grid
        for (int gx = 0; gx < 3; gx++)
        {
            for (int gz = 0; gz < 3; gz++)
            {
                ushort paneId = grid.AllocateUnitId();
                int px0 = skyX0 + gx * 7 + (gx > 0 ? 1 : 0);
                int pz0 = skyZ0 + gz * 7 + (gz > 0 ? 1 : 0);
                for (int vx = px0; vx <= Math.Min(skyX1, px0 + 6); vx++)
                {
                    for (int vz = pz0; vz <= Math.Min(skyZ1, pz0 + 6); vz++)
                    {
                        var c = grid.GetVoxel(new VoxelCoord(vx, 93, vz));
                        if (c.Material == VoxelMaterial.Glass)
                        {
                            c.UnitId = paneId;
                            grid.SetVoxel(new VoxelCoord(vx, 93, vz), c);
                        }
                    }
                }
            }
        }

        // Twin rooftop SheetMetal HVAC cooling units (leaving front-right drop bay [-110..-89, -46..-25] 100% clear!)
        StampRooftopHvacUnit(grid, x0: -107, z0: -77, widthX: 10, depthZ: 8, baseY: 91, height: 6, buildingId); // Back-right
        StampRooftopHvacUnit(grid, x0: -141, z0: -40, widthX: 10, depthZ: 8, baseY: 91, height: 6, buildingId); // Front-left

        return grid.SolidVoxelCount - before;
    }

    private static void StampReinforcedOfficeSlab(
        IVoxelGridAccess grid,
        int xMin, int xMax, int zMin, int zMax, int y0,
        int coreX0, int coreX1, int coreZ0, int coreZ1,
        bool isGroundSlab,
        bool hasElevatorShaftHole,
        bool hasAtriumOpening,
        int skyX0, int skyX1, int skyZ0, int skyZ1,
        byte buildingId)
    {
        // Lean 3-voxel-thick Reinforced Concrete Waffle/Girder Slab (y0 = soffit, y0+1 = rebar girder grid, y0+2 = solid floor):
        // - Exterior spandrel edges (y0..y0+2) + 3-wide primary column cross-girders + 3-wide front-right drop-bay ribs
        //   (directly under TowerRoofDropPoint at (-102, -38)!) carry 100% concrete-encased RebarSteel strands.
        // - Top layer (y0+2) is a 100% continuous Concrete floor deck so a dropped Metal Anvil punches cleanly
        //   through reinforced concrete + exposed rebar on every single story!
        bool IsInSlabRib(int vx, int vz)
        {
            bool inPerimX = (vx == xMin) || (vx == xMax);
            bool inPerimZ = (vz == zMin) || (vz == zMax);
            bool inPrimaryX = vx >= -118 && vx <= -116;
            bool inPrimaryZ = vz >= -54 && vz <= -52;
            bool inDropRibX = (vx >= -103 && vx <= -101) && vz >= -54;
            bool inDropRibZ = (vz >= -39 && vz <= -37) && vx >= -118;
            bool inCoreRing = (vx >= coreX0 && vx <= coreX1 && (vz <= coreZ0 + 1 || vz >= coreZ1 - 1)) ||
                              (vz >= coreZ0 && vz <= coreZ1 && (vx <= coreX0 + 1 || vx >= coreX1 - 1));
            bool inLobbyWallFoot = isGroundSlab && ((vz == zMax - 4 && vx <= xMax - 4) || (vx == xMax - 4 && vz <= zMax - 4) ||
                                                    (vz == zMin + 2) || (vx == xMin + 2));
            return inPerimX || inPerimZ || inPrimaryX || inPrimaryZ || inDropRibX || inDropRibZ || inCoreRing || inLobbyWallFoot;
        }

        for (int vx = xMin; vx <= xMax; vx++)
        {
            bool isRebarXCenter = vx == -117 || vx == -102;
            for (int vz = zMin; vz <= zMax; vz++)
            {
                if (hasElevatorShaftHole && vx > coreX0 && vx < coreX1 && vz > coreZ0 && vz < coreZ1)
                    continue;
                if (hasAtriumOpening && vx >= skyX0 && vx <= skyX1 && vz >= skyZ0 && vz <= skyZ1)
                    continue;

                // Ground-floor open colonnade apron & sunlit back-left atrium court sit flush on the solid TestbedPlate!
                if (isGroundSlab && (vz > zMax - 4 || vx > xMax - 4 || (vx >= skyX0 && vx <= skyX1 && vz >= skyZ0 && vz <= skyZ1)))
                    continue;

                bool inRib = IsInSlabRib(vx, vz);

                // Top floor deck (y0 + 2): 100% solid architectural Concrete (on ground floor, keep solid in drop quadrant + structural grade beams!)
                bool onGroundNonDrop = isGroundSlab && !(vx >= -118 && vz >= -54) && !inRib;
                if (!onGroundNonDrop)
                {
                    byte topTone = (vx <= xMin + 1 || vx >= xMax - 1 || vz <= zMin + 1 || vz >= zMax - 1) ? (byte)68 : (byte)102;
                    SetVoxelSafe(grid, vx, y0 + 2, vz, VoxelCell.Create(VoxelMaterial.Concrete, 0, topTone, buildingId));
                }

                if (inRib)
                {
                    // Middle structural layer (y0 + 1): Embedded RebarSteel strands guaranteed 100% encased in Concrete!
                    bool isRebarZCenter = vz == -53 || vz == -38;
                    bool wantsRebar = isRebarXCenter || isRebarZCenter;
                    bool placeRebar = false;

                    if (wantsRebar && vx > xMin && vx < xMax && vz > zMin && vz < zMax)
                    {
                        bool nearShaft = hasElevatorShaftHole &&
                            vx >= coreX0 && vx <= coreX1 && vz >= coreZ0 && vz <= coreZ1;
                        bool nearAtrium = (hasAtriumOpening || isGroundSlab) &&
                            vx >= skyX0 - 1 && vx <= skyX1 + 1 && vz >= skyZ0 - 1 && vz <= skyZ1 + 1;
                        bool nearArcade = isGroundSlab && (vz >= zMax - 4 || vx >= xMax - 4);

                        if (!nearShaft && !nearAtrium && !nearArcade &&
                            IsInSlabRib(vx - 1, vz) && IsInSlabRib(vx + 1, vz) &&
                            IsInSlabRib(vx, vz - 1) && IsInSlabRib(vx, vz + 1))
                        {
                            placeRebar = true;
                        }
                    }

                    // Architectural T-beam soffit (y0): encases 100% of rebar from below, grounds perimeter/core/lobby walls,
                    // and forms crisp 3-voxel-tall exterior spandrel bands!
                    bool needsSoffit = placeRebar || vx == xMin || vx == xMax || vz == zMin || vz == zMax ||
                        (vx >= coreX0 && vx <= coreX1 && vz >= coreZ0 && vz <= coreZ1) ||
                        (isGroundSlab && (vz == zMax - 4 || vx == xMax - 4 || vz == zMin + 2 || vx == xMin + 2));
                    if (needsSoffit)
                    {
                        SetVoxelSafe(grid, vx, y0, vz, VoxelCell.Create(VoxelMaterial.Concrete, 0, 88, buildingId));
                    }

                    VoxelMaterial midMat = placeRebar ? VoxelMaterial.RebarSteel : VoxelMaterial.Concrete;
                    byte midTone = placeRebar ? (byte)108 : (byte)80;
                    SetVoxelSafe(grid, vx, y0 + 1, vz, VoxelCell.Create(midMat, 0, midTone, buildingId));
                }
            }
        }
    }

    private static void StampOfficeLobbyWall(
        IVoxelGridAccess grid, bool alongX, int uMin, int uMax, int vLine, int y0, int y1, int doorCenterU, byte buildingId)
    {
        // Recessed lobby curtain wall behind the outer concrete arcade colonnade with tall double entry doors
        int doorU0 = doorCenterU - 4;
        int doorU1 = doorCenterU + 4;
        int doorTopY = y0 + 14;

        // Top & bottom dark anodized aluminum (SheetMetal) lobby mullions — breaks realistically instead of acting like bridge girders!
        StampWallSpan(grid, alongX, uMin, uMax, vLine, vLine, y0, y0, VoxelMaterial.SheetMetal, buildingId, 240);
        StampWallSpan(grid, alongX, uMin, uMax, vLine, vLine, y1, y1, VoxelMaterial.SheetMetal, buildingId, 240);
        StampWallSpan(grid, alongX, uMin, uMax, vLine, vLine, doorTopY + 1, doorTopY + 1, VoxelMaterial.SheetMetal, buildingId, 244);

        // Tall double entry door frame (open entrance bay in center with recessed glass transom above!)
        StampWallSpan(grid, alongX, doorU0, doorU0, vLine, vLine, y0, y1, VoxelMaterial.SheetMetal, buildingId, 236);
        StampWallSpan(grid, alongX, doorU1, doorU1, vLine, vLine, y0, y1, VoxelMaterial.SheetMetal, buildingId, 236);
        // Clear floor threshold right inside entry doors (leaves crisp open lobby entrance!)
        for (int u = doorU0 + 1; u <= doorU1 - 1; u++)
        {
            StampWallSpan(grid, alongX, u, u, vLine, vLine, y0, y0, VoxelMaterial.Air, buildingId, 0);
        }
        // Transom glass above entry doorway
        ushort transomId = grid.AllocateUnitId();
        StampWallSpan(grid, alongX, doorU0 + 1, doorU1 - 1, vLine, vLine, doorTopY + 2, y1 - 1, VoxelMaterial.Glass, buildingId, 112, transomId);

        // Tall lobby glass panes flanking entry doors with crisp vertical dark-anodized mullions every 7 voxels
        int segStart = uMin;
        for (int u = uMin; u <= uMax; u++)
        {
            bool inDoor = u >= doorU0 && u <= doorU1;
            bool isMullion = !inDoor && (u == uMin || u == uMax || ((u - uMin) % 7 == 0));
            if (isMullion)
            {
                StampWallSpan(grid, alongX, u, u, vLine, vLine, y0, y1, VoxelMaterial.SheetMetal, buildingId, 244);
            }
            if (inDoor || isMullion || u == uMax)
            {
                int p0 = segStart;
                int p1 = (inDoor || isMullion) ? u - 1 : u;
                if (p0 <= p1)
                {
                    ushort loPane = grid.AllocateUnitId();
                    ushort hiPane = grid.AllocateUnitId();
                    StampWallSpan(grid, alongX, p0, p1, vLine, vLine, y0 + 1, doorTopY, VoxelMaterial.Glass, buildingId, 108, loPane);
                    StampWallSpan(grid, alongX, p0, p1, vLine, vLine, doorTopY + 2, y1 - 1, VoxelMaterial.Glass, buildingId, 120, hiPane);
                }
                segStart = u + 1;
            }
        }
    }

    private static void StampOfficeCurtainBay(
        IVoxelGridAccess grid, bool alongX, int uMin, int uMax, int vRecess, int y0, int y1,
        bool hasSpandrelBase, byte buildingId)
    {
        // Exact 26-voxel bay layout: 8 (glass) + 1 (mullion) + 8 (glass) + 1 (mullion) + 8 (glass) = 26!
        int glassY0 = y0 + (hasSpandrelBase ? 1 : 0);
        int transomY = y1 - 3;

        // Sleek 1-voxel architectural Concrete curb + dark anodized aluminum (SheetMetal) sill & transom rails
        if (hasSpandrelBase)
            StampWallSpan(grid, alongX, uMin, uMax, vRecess, vRecess, y0, y0, VoxelMaterial.Concrete, buildingId, 118);
        StampWallSpan(grid, alongX, uMin, uMax, vRecess, vRecess, glassY0, glassY0, VoxelMaterial.SheetMetal, buildingId, 240);
        StampWallSpan(grid, alongX, uMin, uMax, vRecess, vRecess, transomY, transomY, VoxelMaterial.SheetMetal, buildingId, 244);
        StampWallSpan(grid, alongX, uMin, uMax, vRecess, vRecess, y1, y1, VoxelMaterial.SheetMetal, buildingId, 240);

        int m1 = uMin + 8;
        int m2 = uMin + 17;
        StampWallSpan(grid, alongX, m1, m1, vRecess, vRecess, y0, y1, VoxelMaterial.SheetMetal, buildingId, 238);
        StampWallSpan(grid, alongX, m2, m2, vRecess, vRecess, y0, y1, VoxelMaterial.SheetMetal, buildingId, 238);

        // 3 equal 1.0m-wide vertical curtain wall bays (lower main pane + upper clerestory pane each)
        (int a, int b)[] paneCols = { (uMin, m1 - 1), (m1 + 1, m2 - 1), (m2 + 1, uMax) };
        foreach (var (pu0, pu1) in paneCols)
        {
            ushort mainPaneId = grid.AllocateUnitId();
            ushort topPaneId = grid.AllocateUnitId();
            byte shade = (byte)(96 + ((Hash3(pu0, y0, vRecess, 709) % 3) * 18));
            StampWallSpan(grid, alongX, pu0, pu1, vRecess, vRecess, glassY0 + 1, transomY - 1, VoxelMaterial.Glass, buildingId, shade, mainPaneId);
            StampWallSpan(grid, alongX, pu0, pu1, vRecess, vRecess, transomY + 1, y1 - 1, VoxelMaterial.Glass, buildingId, (byte)(shade + 16), topPaneId);
        }
    }

    // =========================================================================
    // 4. 16m Steel Warren Through-Truss Bridge (X: -1.0..+15.0m, Z: -18.0..-13.5m)
    // =========================================================================

    /// <summary>
    /// Stamps the 16.0m Steel Warren Through-Truss Bridge into <paramref name="grid"/>:
    /// <c>vx = -8..119</c> (16.0m span), <c>vz = -144..-109</c> (4.5m wide), deck at <c>vy = 26..29</c> (3.25m),
    /// truss top chord at <c>vy = 50..51</c> (6.25m).
    /// Features massive battered cut-stone &amp; concrete end abutment piers grounded at <c>vy = 0..25</c>,
    /// dark steel floor stringers &amp; cross-girders, reinforced concrete + rebar road slab topped with
    /// dark asphalt, dashed lane striping &amp; raised concrete curbs, and twin riveted dark steel Warren
    /// through-trusses with ~45-deg diagonals, verticals, portal knee-braces, and overhead wind X-bracing.
    /// </summary>
    public static int StampSteelTrussBridge(IVoxelGridAccess grid, byte buildingId = 4)
    {
        ArgumentNullException.ThrowIfNull(grid);
        int before = grid.SolidVoxelCount;

        const int xMin = -8, xMax = 119;    // 128 voxels = 16.000m (X in [-1.0m .. +15.0m])
        const int zMin = -144, zMax = -109; // 36 voxels  = 4.500m  (Z in [-18.0m .. -13.5m])

        // --- 1. Massive Sloped / Battered Cut-Stone & Concrete End Abutment Piers (vy = 0..25) ---
        StampBridgeAbutmentPier(grid, xBaseMin: -8,  xBaseMax: 11,  zMin, zMax, buildingId, saltBase: 800); // X = -1.0..+1.5m
        StampBridgeAbutmentPier(grid, xBaseMin: 100, xBaseMax: 119, zMin, zMax, buildingId, saltBase: 850); // X = +12.5..+15.0m

        // --- 2. Steel Floor System + Reinforced Concrete/Rebar Deck + Asphalt Road & Curbs (vy = 26..30) ---
        // vy = 26: Riveted StructuralSteel longitudinal I-beam stringers & transverse floor cross-beams at truss nodes
        FillBox(grid, xMin, 26, zMin,     xMax, 26, zMin,     VoxelMaterial.StructuralSteel, buildingId, 96);
        FillBox(grid, xMin, 26, zMax,     xMax, 26, zMax,     VoxelMaterial.StructuralSteel, buildingId, 96);
        FillBox(grid, xMin, 26, -133,     xMax, 26, -133,     VoxelMaterial.StructuralSteel, buildingId, 112);
        FillBox(grid, xMin, 26, -120,     xMax, 26, -120,     VoxelMaterial.StructuralSteel, buildingId, 112);
        for (int bx = -5; bx <= 115; bx += 20)
        {
            FillBox(grid, bx, 26, zMin + 1, bx, 26, zMax - 1, VoxelMaterial.StructuralSteel, buildingId, 108);
        }

        // vy = 27: Steel I-beam bottom chord web + concrete/rebar longitudinal haunches over stringers
        for (int vx = xMin; vx <= xMax; vx++)
        {
            bool onNodeRib = ((vx + 5) % 20 == 0) || vx == xMin || vx == xMax;
            for (int vz = zMin; vz <= zMax; vz++)
            {
                if (vz == zMin || vz == zMax)
                {
                    SetVoxelSafe(grid, vx, 27, vz, VoxelCell.Create(VoxelMaterial.StructuralSteel, 0, 92, buildingId));
                    continue;
                }
                bool onLongRib = vz == -133 || vz == -120;
                if (!onLongRib && !onNodeRib) continue;

                bool isRebar = (onLongRib || ((vx + 5) % 20 == 0)) && vx > xMin && vx < xMax;
                VoxelMaterial m = isRebar ? VoxelMaterial.RebarSteel : VoxelMaterial.Concrete;
                SetVoxelSafe(grid, vx, 27, vz, VoxelCell.Create(m, 0, isRebar ? (byte)108 : (byte)96, buildingId));
            }
        }

        // vy = 28: 100% solid reinforced Concrete structural deck with embedded longitudinal RebarSteel strands
        for (int vx = xMin; vx <= xMax; vx++)
        {
            for (int vz = zMin; vz <= zMax; vz++)
            {
                if (vz <= zMin + 1 || vz >= zMax - 1)
                {
                    SetVoxelSafe(grid, vx, 28, vz, VoxelCell.Create(VoxelMaterial.StructuralSteel, 0, 88, buildingId));
                    continue;
                }
                bool isRebar = vx > xMin && vx < xMax && ((vz - zMin) % 6 == 0);
                VoxelMaterial m = isRebar ? VoxelMaterial.RebarSteel : VoxelMaterial.Concrete;
                SetVoxelSafe(grid, vx, 28, vz, VoxelCell.Create(m, 0, isRebar ? (byte)110 : (byte)84, buildingId));
            }
        }

        // vy = 29: Dark Asphalt roadway + crisp off-white dashed center-line + raised light Concrete side curbs
        for (int vx = xMin; vx <= xMax; vx++)
        {
            bool isCenterDash = ((vx + 8) % 10) < 5;
            for (int vz = zMin; vz <= zMax; vz++)
            {
                bool isSideCurb = vz <= zMin + 3 || vz >= zMax - 3;
                if (isSideCurb)
                {
                    SetVoxelSafe(grid, vx, 29, vz, VoxelCell.Create(VoxelMaterial.Concrete, 0, 44, buildingId));
                    if (vz == zMin + 2 || vz == zMax - 2)
                        SetVoxelSafe(grid, vx, 30, vz, VoxelCell.Create(VoxelMaterial.Concrete, 0, 36, buildingId));
                }
                else if (isCenterDash && (vz == -127 || vz == -126))
                {
                    SetVoxelSafe(grid, vx, 29, vz, VoxelCell.Create(VoxelMaterial.ConcreteInterior, 0, 20, buildingId));
                }
                else
                {
                    byte roadTone = (byte)(100 + ((Hash3(vx >> 1, 29, vz >> 1, 881) % 4) * 18));
                    SetVoxelSafe(grid, vx, 29, vz, VoxelCell.Create(VoxelMaterial.Asphalt, 0, roadTone, buildingId));
                }
            }
        }

        // --- 3. Twin Riveted Dark StructuralSteel Warren Through-Trusses (vy = 28..51) ---
        int[] trussZ0s = { zMin, zMax - 1 }; // vz = -144..-143 (North) and vz = -110..-109 (South)
        const int chordBotY = 28;
        const int chordTopY = 50; // Top chord occupies vy = 50..51 (Y = 6.25m..6.50m)

        foreach (int tz0 in trussZ0s)
        {
            int tz1 = tz0 + 1;
            int outerZ = tz0 == zMin ? tz0 : tz1;

            // Continuous bottom chord steel rail flush atop curb (vy = 29)
            FillBox(grid, xMin, 29, outerZ, xMax, 29, outerZ, VoxelMaterial.StructuralSteel, buildingId, 86);

            // Continuous top chord box girder (vx = 15..96, vy = 50..51)
            FillBox(grid, 15, chordTopY, outerZ, 96, chordTopY + 1, outerZ, VoxelMaterial.StructuralSteel, buildingId, 82);

            // 5 Vertical Steel Posts at x = 15, 35, 55, 75, 95 (heavy 2x2 portals/center, sleek 1x2 intermediate hangers)
            int[] vertXs = { 15, 35, 55, 75, 95 };
            foreach (int vx in vertXs)
            {
                int w = (vx == 15 || vx == 55 || vx == 95) ? 1 : 0;
                FillBox(grid, vx, 29, tz0, vx + w, chordTopY, tz1, VoxelMaterial.StructuralSteel, buildingId, 96);
                FillBox(grid, vx - 1, 30, outerZ, vx + w + 1, 30, outerZ, VoxelMaterial.StructuralSteel, buildingId, 72);
                FillBox(grid, vx - 1, chordTopY - 1, outerZ, vx + w + 1, chordTopY - 1, outerZ, VoxelMaterial.StructuralSteel, buildingId, 72);
            }

            // 6 Crisp ~45-deg Diagonal Warren Truss Struts (sleek 1x1x2 L-stepped face-connected steel lattice girders!)
            DrawConnectedSteelBeam(grid, -5,  chordBotY + 1, tz0, 15,  chordTopY,     tz0, 1, 1, 2, buildingId, 84);
            DrawConnectedSteelBeam(grid, 15,  chordTopY,     tz0, 35,  chordBotY + 1, tz0, 1, 1, 2, buildingId, 92);
            DrawConnectedSteelBeam(grid, 35,  chordBotY + 1, tz0, 55,  chordTopY,     tz0, 1, 1, 2, buildingId, 84);
            DrawConnectedSteelBeam(grid, 55,  chordTopY,     tz0, 75,  chordBotY + 1, tz0, 1, 1, 2, buildingId, 92);
            DrawConnectedSteelBeam(grid, 75,  chordBotY + 1, tz0, 95,  chordTopY,     tz0, 1, 1, 2, buildingId, 84);
            DrawConnectedSteelBeam(grid, 95,  chordTopY,     tz0, 115, chordBotY + 1, tz0, 1, 1, 2, buildingId, 84);

            // Low industrial steel guardrail along roadway edge (vy = 34) connecting all diagonals & posts
            FillBox(grid, -1, 34, outerZ, 112, 34, outerZ, VoxelMaterial.StructuralSteel, buildingId, 118);
        }

        // --- 4. Overhead Portal Cross-Braces, Portal Knee Braces & Top Horizontal Wind X-Bracing ---
        int[] portalXs = { 15, 35, 55, 75, 95 };
        foreach (int px in portalXs)
        {
            int pw = (px == 15 || px == 55 || px == 95) ? 1 : 0;
            FillBox(grid, px, chordTopY, zMin + 1, px + pw, chordTopY + 1, zMax - 1, VoxelMaterial.StructuralSteel, buildingId, 88);

            if (px == 15 || px == 95)
            {
                DrawConnectedSteelBeam(grid, px, 45, zMin + 1, px, chordTopY, zMin + 6, 2, 1, 1, buildingId, 102);
                DrawConnectedSteelBeam(grid, px, 45, zMax - 1, px, chordTopY, zMax - 6, 2, 1, 1, buildingId, 102);
                FillBox(grid, px, 47, zMin + 2, px + 1, 47, zMax - 2, VoxelMaterial.StructuralSteel, buildingId, 104);
            }
        }

        // Overhead diagonal horizontal wind X-bracing across all 4 top bays (vy = 51)
        for (int bay = 0; bay < 4; bay++)
        {
            int bx0 = portalXs[bay] + 1;
            int bx1 = portalXs[bay + 1];
            DrawConnectedSteelBeam(grid, bx0, chordTopY + 1, zMin + 1, bx1, chordTopY + 1, zMax - 1, 1, 1, 1, buildingId, 112);
            DrawConnectedSteelBeam(grid, bx0, chordTopY + 1, zMax - 1, bx1, chordTopY + 1, zMin + 1, 1, 1, 1, buildingId, 112);
        }

        return grid.SolidVoxelCount - before;
    }

    private static void StampBridgeAbutmentPier(
        IVoxelGridAccess grid, int xBaseMin, int xBaseMax, int zMin, int zMax, byte buildingId, int saltBase)
    {
        // Classic sloped/battered Cut-Stone & Concrete Bridge Abutment Pier with a vaulted central stone archway!
        const int archZMid = -127;
        const int archHalfW = 8;

        static bool IsPierArchOpening(int z, int y)
        {
            if (y > 15) return false;
            int dz = Math.Abs(z - archZMid);
            if (dz > archHalfW) return false;
            if (y <= 8) return true;
            int dy = y - 8;
            return dz * dz + dy * dy < archHalfW * archHalfW;
        }

        // Tier 1 (vy = 0..3): Heavy 2-thick cut-stone stepped footing
        FillCutStoneBoxHollow(grid, xBaseMin, xBaseMax, zMin, zMax, 0, 3, wallThick: 2, buildingId, saltBase,
            isCutout: (_, y, z) => IsPierArchOpening(z, y));
        // Tier 2 (vy = 4..13): Battered hollow cut-stone pier shaft (1-thick vaulted stone shell)
        FillCutStoneBoxHollow(grid, xBaseMin + 2, xBaseMax - 2, zMin + 1, zMax - 1, 4, 13, wallThick: 1, buildingId, saltBase + 10,
            isCutout: (_, y, z) => IsPierArchOpening(z, y));
        // Tier 3 (vy = 14..21): Upper tapered cut-stone spandrel bridging solidly across both pier legs
        FillCutStoneBoxHollow(grid, xBaseMin + 4, xBaseMax - 4, zMin + 2, zMax - 2, 14, 21, wallThick: 1, buildingId, saltBase + 20,
            isCutout: (_, y, z) => IsPierArchOpening(z, y));

        // Stone arch barrel vault lining connecting front & back pier faces cleanly
        for (int vy = 0; vy <= 16; vy++)
        {
            int xLo = vy <= 3 ? xBaseMin + 2 : (vy <= 13 ? xBaseMin + 3 : xBaseMin + 5);
            int xHi = vy <= 3 ? xBaseMax - 2 : (vy <= 13 ? xBaseMax - 3 : xBaseMax - 5);
            for (int vx = xLo; vx <= xHi; vx++)
            {
                for (int vz = archZMid - archHalfW - 1; vz <= archZMid + archHalfW + 1; vz++)
                {
                    if (IsPierArchOpening(vz, vy)) continue;
                    bool adjOpen = IsPierArchOpening(vz - 1, vy) || IsPierArchOpening(vz + 1, vy) ||
                                   (vy > 0 && IsPierArchOpening(vz, vy - 1));
                    if (adjOpen)
                    {
                        SetVoxelSafe(grid, vx, vy, vz, VoxelCell.Create(VoxelMaterial.Stone, 0, 132, buildingId));
                    }
                }
            }
        }

        // Step-in bridging stone ledges at vy = 3 & vy = 13 outside the archway (guarantees 100% flush overlap!)
        for (int vz = zMin + 1; vz <= zMax - 1; vz++)
        {
            if (!IsPierArchOpening(vz, 3))
            {
                FillBox(grid, xBaseMin + 1, 3, vz, xBaseMin + 2, 3, vz, VoxelMaterial.Stone, buildingId, 108);
                FillBox(grid, xBaseMax - 2, 3, vz, xBaseMax - 1, 3, vz, VoxelMaterial.Stone, buildingId, 108);
            }
            if (!IsPierArchOpening(vz, 13) && vz >= zMin + 2 && vz <= zMax - 2)
            {
                FillBox(grid, xBaseMin + 3, 13, vz, xBaseMin + 4, 13, vz, VoxelMaterial.Stone, buildingId, 108);
                FillBox(grid, xBaseMax - 4, 13, vz, xBaseMax - 3, 13, vz, VoxelMaterial.Stone, buildingId, 108);
            }
        }

        // Corbeled reinforced Concrete bridge seat capital (vy = 22..25) with 100% 6-neighbor vertical overlap onto Tier 3 (+4, +2)
        FillHollowRect(grid, xBaseMin + 4, xBaseMax - 4, zMin + 2, zMax - 2, 22, 22, VoxelMaterial.Concrete, buildingId, 86);
        FillHollowRect(grid, xBaseMin + 3, xBaseMax - 3, zMin + 1, zMax - 1, 22, 22, VoxelMaterial.Concrete, buildingId, 86);
        FillHollowRect(grid, xBaseMin + 3, xBaseMax - 3, zMin + 1, zMax - 1, 23, 23, VoxelMaterial.Concrete, buildingId, 78);
        FillHollowRect(grid, xBaseMin + 2, xBaseMax - 2, zMin,     zMax,     23, 23, VoxelMaterial.Concrete, buildingId, 76);
        FillHollowRect(grid, xBaseMin + 1, xBaseMax - 1, zMin,     zMax,     23, 23, VoxelMaterial.Concrete, buildingId, 76);

        // vy = 24..25: Reinforced Concrete + RebarSteel perimeter & girder bearing seat directly under steel girders!
        for (int vx = xBaseMin; vx <= xBaseMax; vx++)
        {
            bool onRibX = vx <= xBaseMin + 2 || vx >= xBaseMax - 2 || vx == xBaseMin + 3 || vx == xBaseMax - 3;
            for (int vz = zMin; vz <= zMax; vz++)
            {
                bool onRibZ = vz <= zMin + 2 || vz >= zMax - 2 || vz == -133 || vz == -120;
                if (onRibX || onRibZ)
                {
                    bool isRebar = vx > xBaseMin && vx < xBaseMax && vz > zMin && vz < zMax &&
                                   (vz == zMin + 1 || vz == zMax - 1 || vz == -133 || vz == -120);
                    SetVoxelSafe(grid, vx, 24, vz, VoxelCell.Create(
                        isRebar ? VoxelMaterial.RebarSteel : VoxelMaterial.Concrete, 0, isRebar ? (byte)108 : (byte)72, buildingId));
                    SetVoxelSafe(grid, vx, 25, vz, VoxelCell.Create(VoxelMaterial.Concrete, 0, 66, buildingId));
                }
            }
        }

        // Heavy dark StructuralSteel truss bearing shoes at vy = 25 directly under the twin truss bottom chords
        FillBox(grid, xBaseMin + 1, 25, zMin,     xBaseMax - 1, 25, zMin + 1, VoxelMaterial.StructuralSteel, buildingId, 84);
        FillBox(grid, xBaseMin + 1, 25, zMax - 1, xBaseMax - 1, 25, zMax,     VoxelMaterial.StructuralSteel, buildingId, 84);
    }

    // =========================================================================
    // Reusable Masonry, Carpentry & Structural Geometry Helpers
    // =========================================================================

    /// <summary>
    /// Lays an authentic staggered running-bond masonry wall (<see cref="VoxelMaterial.Brick"/> or
    /// <see cref="VoxelMaterial.Stone"/>) where each individual brick (<c>3x1x2</c>, or <c>2x1x2</c> at
    /// staggered ends/closers) receives a fresh <see cref="IVoxelGridAccess.AllocateUnitId"/> and a
    /// kiln-varied deterministic <c>ColorVar</c> so adjacent bricks vary naturally in terracotta/sienna/russet
    /// and separate cleanly along mortar seams under medium blast/impact stress!
    /// </summary>
    public static void FillRunningBondBrickWall(
        IVoxelGridAccess grid,
        bool alongX,
        int uMin,
        int uMax,
        int vMin,
        int vMax,
        int yMin,
        int yMax,
        byte buildingId,
        int wallSalt = 0,
        VoxelMaterial material = VoxelMaterial.Brick,
        Func<int, int, bool>? isOpening = null,
        int brickLength = 3,
        int courseHeight = 1)
    {
        if (uMin > uMax || vMin > vMax || yMin > yMax) return;
        int effBrickLen = Math.Max(2, brickLength);
        int effCourseH = Math.Max(1, courseHeight);
        int halfCloser = Math.Max(2, (effBrickLen + 1) / 2);

        int courseIdx = 0;
        for (int y = yMin; y <= yMax; y += effCourseH)
        {
            int yEnd = Math.Min(yMax, y + effCourseH - 1);
            bool stagger = (courseIdx & 1) == 1;
            int u = uMin;
            int brickIdx = 0;
            int prevBucket = -99;

            while (u <= uMax)
            {
                int rem = uMax - u + 1;
                int len;
                if (stagger && u == uMin && rem > halfCloser)
                {
                    len = halfCloser;
                }
                else if (rem == effBrickLen + 1 && effBrickLen >= 3)
                {
                    // Avoid thin 1-voxel slivers at wall ends: split 4 into 2 + 2
                    len = 2;
                }
                else
                {
                    len = Math.Min(effBrickLen, rem);
                }

                int uEnd = u + len - 1;
                byte colorVar = PickDistinctTone(material, courseIdx, brickIdx, wallSalt, ref prevBucket);

                if (isOpening == null)
                {
                    ushort unitId = grid.AllocateUnitId();
                    StampWallSpan(grid, alongX, u, uEnd, vMin, vMax, y, yEnd, material, buildingId, colorVar, unitId);
                }
                else
                {
                    // Split brick cleanly across any opening boundary so every UnitId remains 100% 6-neighbor contiguous
                    bool inSegment = false;
                    int subStart = 0;
                    for (int uu = u; uu <= uEnd + 1; uu++)
                    {
                        bool hasSolidAtU = false;
                        if (uu <= uEnd)
                        {
                            for (int yy = y; yy <= yEnd; yy++)
                            {
                                if (!isOpening(uu, yy))
                                {
                                    hasSolidAtU = true;
                                    break;
                                }
                            }
                        }

                        if (hasSolidAtU && !inSegment)
                        {
                            inSegment = true;
                            subStart = uu;
                        }
                        else if (!hasSolidAtU && inSegment)
                        {
                            ushort unitId = grid.AllocateUnitId();
                            for (int su = subStart; su < uu; su++)
                            {
                                for (int yy = y; yy <= yEnd; yy++)
                                {
                                    if (isOpening(su, yy)) continue;
                                    StampWallSpan(grid, alongX, su, su, vMin, vMax, yy, yy, material, buildingId, colorVar, unitId);
                                }
                            }
                            inSegment = false;
                        }
                    }
                }

                u += len;
                brickIdx++;
            }

            courseIdx++;
        }
    }

    /// <summary>
    /// Convenience wrapper for running-bond cut ashlar <see cref="VoxelMaterial.Stone"/> walls (<c>4x2x2</c> blocks).
    /// </summary>
    public static void FillCutStoneWall(
        IVoxelGridAccess grid,
        bool alongX,
        int uMin,
        int uMax,
        int vMin,
        int vMax,
        int yMin,
        int yMax,
        byte buildingId,
        int wallSalt = 0,
        Func<int, int, bool>? isOpening = null)
    {
        FillRunningBondBrickWall(
            grid, alongX, uMin, uMax, vMin, vMax, yMin, yMax,
            buildingId, wallSalt, VoxelMaterial.Stone, isOpening,
            brickLength: 4, courseHeight: 2);
    }

    /// <summary>
    /// Lays horizontal <see cref="VoxelMaterial.WoodPlank"/> wall courses (<c>6..10</c> voxels long x 1 tall x 1..2 thick)
    /// with staggered vertical butt joints, unique <see cref="IVoxelGridAccess.AllocateUnitId"/>, and warm
    /// honey-cedar <c>ColorVar</c> variation per plank.
    /// </summary>
    public static void FillWoodPlankWall(
        IVoxelGridAccess grid,
        bool alongX,
        int uMin,
        int uMax,
        int vMin,
        int vMax,
        int yMin,
        int yMax,
        byte buildingId,
        int wallSalt = 0,
        Func<int, int, bool>? isOpening = null,
        int minPlankLength = 6,
        int maxPlankLength = 10)
    {
        if (uMin > uMax || vMin > vMax || yMin > yMax) return;
        int minLen = Math.Max(2, minPlankLength);
        int maxLen = Math.Max(minLen, maxPlankLength);
        int spanRange = maxLen - minLen + 1;

        for (int y = yMin; y <= yMax; y++)
        {
            int courseIdx = y - yMin;
            // Stagger first butt joint per course so vertical joints never line up across courses
            int firstOffset = 3 + ((courseIdx * 5 + wallSalt * 3) % (minLen - 1));
            int u = uMin;
            int plankIdx = 0;
            int prevBucket = -99;

            while (u <= uMax)
            {
                int rem = uMax - u + 1;
                int len;
                if (u == uMin && rem > firstOffset + 2)
                {
                    len = firstOffset;
                }
                else
                {
                    uint h = Hash3(u, y, wallSalt, 919);
                    int target = minLen + (int)(h % (uint)spanRange);
                    len = (rem - target > 0 && rem - target < 3) ? rem : Math.Min(target, rem);
                }

                int uEnd = u + len - 1;
                byte colorVar = PickDistinctTone(VoxelMaterial.WoodPlank, courseIdx, plankIdx, wallSalt, ref prevBucket);

                if (isOpening == null)
                {
                    ushort unitId = grid.AllocateUnitId();
                    StampWallSpan(grid, alongX, u, uEnd, vMin, vMax, y, y, VoxelMaterial.WoodPlank, buildingId, colorVar, unitId);
                }
                else
                {
                    bool inSegment = false;
                    int subStart = 0;
                    for (int uu = u; uu <= uEnd + 1; uu++)
                    {
                        bool solid = uu <= uEnd && !isOpening(uu, y);
                        if (solid && !inSegment)
                        {
                            inSegment = true;
                            subStart = uu;
                        }
                        else if (!solid && inSegment)
                        {
                            ushort unitId = grid.AllocateUnitId();
                            StampWallSpan(grid, alongX, subStart, uu - 1, vMin, vMax, y, y, VoxelMaterial.WoodPlank, buildingId, colorVar, unitId);
                            inSegment = false;
                        }
                    }
                }

                u += len;
                plankIdx++;
            }
        }
    }

    /// <summary>
    /// Lays staggered horizontal <see cref="VoxelMaterial.WoodPlank"/> floor / porch deck boards
    /// (<c>6..10</c> voxels long x 2 voxels wide x 1 thick) with unique <c>UnitId</c> and honey-cedar <c>ColorVar</c>.
    /// </summary>
    public static void FillWoodPlankFloor(
        IVoxelGridAccess grid,
        int xMin, int xMax, int zMin, int zMax, int y,
        bool alongX, byte buildingId, int wallSalt = 0, int plankWidth = 2)
    {
        if (xMin > xMax || zMin > zMax) return;
        int w = Math.Max(1, plankWidth);
        int stripMin = alongX ? zMin : xMin;
        int stripMax = alongX ? zMax : xMax;
        int runMin = alongX ? xMin : zMin;
        int runMax = alongX ? xMax : zMax;

        int stripIdx = 0;
        for (int s = stripMin; s <= stripMax; s += w)
        {
            int sEnd = Math.Min(stripMax, s + w - 1);
            int firstLen = 4 + ((stripIdx * 3 + wallSalt) % 5);
            int u = runMin;
            int plankIdx = 0;
            int prevBucket = -99;

            while (u <= runMax)
            {
                int rem = runMax - u + 1;
                int target = (u == runMin && rem > firstLen + 2)
                    ? firstLen
                    : 6 + (int)(Hash3(u, s, wallSalt, 977) % 5u);
                int len = (rem - target > 0 && rem - target < 3) ? rem : Math.Min(target, rem);
                int uEnd = u + len - 1;

                byte colorVar = PickDistinctTone(VoxelMaterial.WoodPlank, stripIdx, plankIdx, wallSalt, ref prevBucket);
                ushort unitId = grid.AllocateUnitId();
                StampWallSpan(grid, alongX, u, uEnd, s, sEnd, y, y, VoxelMaterial.WoodPlank, buildingId, colorVar, unitId);

                u += len;
                plankIdx++;
            }

            stripIdx++;
        }
    }

    /// <summary>
    /// Stamps a 4-wall rectangular masonry perimeter with alternating interlocking quoined corners so
    /// zero vertical corner cleavage seams exist and zero corner voxels are double-stamped.
    /// </summary>
    private static void FillQuoinedPerimeterMasonry(
        IVoxelGridAccess grid,
        int xMin, int xMax, int zMin, int zMax,
        int thickness, int yMin, int yMax,
        byte buildingId, VoxelMaterial material,
        int brickLength, int courseHeight, int saltBase,
        Func<int, int, bool>? isNorthOpening = null,
        Func<int, int, bool>? isSouthOpening = null,
        Func<int, int, bool>? isWestOpening = null,
        Func<int, int, bool>? isEastOpening = null)
    {
        int courseIdx = 0;
        for (int y = yMin; y <= yMax; y += courseHeight)
        {
            int yEnd = Math.Min(yMax, y + courseHeight - 1);
            bool zOwnsCorners = (courseIdx & 1) == 1;

            int xU0 = zOwnsCorners ? xMin + thickness : xMin;
            int xU1 = zOwnsCorners ? xMax - thickness : xMax;
            int zU0 = zOwnsCorners ? zMin : zMin + thickness;
            int zU1 = zOwnsCorners ? zMax : zMax - thickness;

            // North (-Z) & South (+Z) walls
            FillRunningBondBrickWall(grid, true,  xU0, xU1, zMin, zMin + thickness - 1, y, yEnd,
                buildingId, saltBase + courseIdx * 7 + 1, material, isNorthOpening, brickLength, courseHeight);
            FillRunningBondBrickWall(grid, true,  xU0, xU1, zMax - thickness + 1, zMax, y, yEnd,
                buildingId, saltBase + courseIdx * 7 + 2, material, isSouthOpening, brickLength, courseHeight);

            // West (-X) & East (+X) walls
            FillRunningBondBrickWall(grid, false, zU0, zU1, xMin, xMin + thickness - 1, y, yEnd,
                buildingId, saltBase + courseIdx * 7 + 3, material, isWestOpening, brickLength, courseHeight);
            FillRunningBondBrickWall(grid, false, zU0, zU1, xMax - thickness + 1, xMax, y, yEnd,
                buildingId, saltBase + courseIdx * 7 + 4, material, isEastOpening, brickLength, courseHeight);

            courseIdx++;
        }
    }

    /// <summary>
    /// Draws a thick 3D <see cref="VoxelMaterial.StructuralSteel"/> girder/strut from
    /// <c>(x0, y0, z0)</c> to <c>(x1, y1, z1)</c> using explicit axis-by-axis L-stepping so EVERY
    /// single voxel along diagonal struts and overhead wind X-braces is 100% 6-neighbor face-connected!
    /// </summary>
    private static void DrawConnectedSteelBeam(
        IVoxelGridAccess grid,
        int x0, int y0, int z0,
        int x1, int y1, int z1,
        int sizeX, int sizeY, int sizeZ,
        byte buildingId, byte colorVar)
    {
        int dx = x1 - x0;
        int dy = y1 - y0;
        int dz = z1 - z0;
        int steps = Math.Max(1, Math.Max(Math.Abs(dx), Math.Max(Math.Abs(dy), Math.Abs(dz))) * 2);

        int prevX = x0, prevY = y0, prevZ = z0;
        StampBeamBlock(grid, prevX, prevY, prevZ, sizeX, sizeY, sizeZ, buildingId, colorVar);

        for (int i = 1; i <= steps; i++)
        {
            float t = i / (float)steps;
            int nx = x0 + (int)MathF.Round(dx * t);
            int ny = y0 + (int)MathF.Round(dy * t);
            int nz = z0 + (int)MathF.Round(dz * t);

            // Advance one axis at a time whenever >1 coordinate changes simultaneously (guarantees 6-neighbor face adjacency!)
            while (prevX != nx || prevY != ny || prevZ != nz)
            {
                if (prevX != nx)
                {
                    prevX += Math.Sign(nx - prevX);
                    StampBeamBlock(grid, prevX, prevY, prevZ, sizeX, sizeY, sizeZ, buildingId, colorVar);
                }
                if (prevY != ny)
                {
                    prevY += Math.Sign(ny - prevY);
                    StampBeamBlock(grid, prevX, prevY, prevZ, sizeX, sizeY, sizeZ, buildingId, colorVar);
                }
                if (prevZ != nz)
                {
                    prevZ += Math.Sign(nz - prevZ);
                    StampBeamBlock(grid, prevX, prevY, prevZ, sizeX, sizeY, sizeZ, buildingId, colorVar);
                }
            }
        }
    }

    private static void StampBeamBlock(
        IVoxelGridAccess grid, int x, int y, int z, int sx, int sy, int sz, byte buildingId, byte colorVar)
    {
        for (int ix = 0; ix < sx; ix++)
        {
            for (int iy = 0; iy < sy; iy++)
            {
                for (int iz = 0; iz < sz; iz++)
                {
                    SetVoxelSafe(grid, x + ix, y + iy, z + iz,
                        VoxelCell.Create(VoxelMaterial.StructuralSteel, 0, colorVar, buildingId));
                }
            }
        }
    }

    private static void StampWallSpan(
        IVoxelGridAccess grid,
        bool alongX,
        int uMin, int uMax,
        int vMin, int vMax,
        int yMin, int yMax,
        VoxelMaterial material,
        byte buildingId,
        byte colorVar,
        ushort unitId = 0)
    {
        VoxelCell cell = VoxelCell.Create(material, unitId, colorVar, buildingId);
        if (alongX)
        {
            for (int x = uMin; x <= uMax; x++)
                for (int y = yMin; y <= yMax; y++)
                    for (int z = vMin; z <= vMax; z++)
                        SetVoxelSafe(grid, x, y, z, cell);
        }
        else
        {
            for (int z = uMin; z <= uMax; z++)
                for (int y = yMin; y <= yMax; y++)
                    for (int x = vMin; x <= vMax; x++)
                        SetVoxelSafe(grid, x, y, z, cell);
        }
    }

    private static void FillBox(
        IVoxelGridAccess grid,
        int x0, int y0, int z0,
        int x1, int y1, int z1,
        VoxelMaterial material,
        byte buildingId,
        byte colorVar = 128,
        ushort unitId = 0)
    {
        if (x0 > x1 || y0 > y1 || z0 > z1) return;
        VoxelCell cell = VoxelCell.Create(material, unitId, colorVar, buildingId);
        for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
                for (int z = z0; z <= z1; z++)
                    SetVoxelSafe(grid, x, y, z, cell);
    }

    private static void FillHollowRect(
        IVoxelGridAccess grid,
        int x0, int x1, int z0, int z1, int y0, int y1,
        VoxelMaterial material, byte buildingId, byte colorVar)
    {
        FillBox(grid, x0, y0, z0, x1, y1, z0, material, buildingId, colorVar);
        FillBox(grid, x0, y0, z1, x1, y1, z1, material, buildingId, colorVar);
        FillBox(grid, x0, y0, z0 + 1, x0, y1, z1 - 1, material, buildingId, colorVar);
        FillBox(grid, x1, y0, z0 + 1, x1, y1, z1 - 1, material, buildingId, colorVar);
    }

    private static void SetVoxelSafe(IVoxelGridAccess grid, int x, int y, int z, VoxelCell cell)
    {
        var c = new VoxelCoord(x, y, z);
        if (VoxelConstants.IsInArenaBounds(c))
            grid.SetVoxel(c, cell);
    }

    /// <summary>
    /// Picks a deterministic per-brick / per-plank / per-stone <c>ColorVar</c> mapped across distinct
    /// 16-value greedy-mesher color buckets (<c>ColorVar &gt;&gt; 4</c>), guaranteeing neighboring masonry
    /// units never accidentally collapse into flat monochrome patches.
    /// </summary>
    private static byte PickDistinctTone(
        VoxelMaterial material, int courseIdx, int unitIdx, int wallSalt, ref int prevBucket)
    {
        int minBucket = material switch
        {
            VoxelMaterial.Brick => 1,      // Rich kiln-fired terracotta .. deep burnt sienna/russet
            VoxelMaterial.WoodPlank => 1,  // Warm honey cedar .. deep amber cedar
            VoxelMaterial.Stone => 2,      // Light quarry limestone .. weathered granite
            _ => 2
        };
        int maxBucket = material switch
        {
            VoxelMaterial.Brick => 14,
            VoxelMaterial.WoodPlank => 13,
            VoxelMaterial.Stone => 13,
            _ => 12
        };

        int range = maxBucket - minBucket + 1;
        uint h = Hash3(unitIdx * 17 + courseIdx * 31, courseIdx * 13, wallSalt * 29 + (int)material, 0x517CC1B7);
        int bucket = minBucket + (int)(h % (uint)range);

        // Enforce clear visual separation (>= 2 buckets) from previous brick/plank in the same course
        if (Math.Abs(bucket - prevBucket) < 2)
        {
            bucket = minBucket + ((bucket - minBucket + 4) % range);
        }

        prevBucket = bucket;
        return (byte)Math.Clamp(bucket * 16 + 8, 8, 248);
    }

    private static uint Hash3(int x, int y, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)seed;
            h ^= (uint)x * 0x9E3779B1u;
            h = (h << 13) | (h >> 19);
            h *= 0x85EBCA77u;
            h ^= (uint)y * 0xC2B2AE3Du;
            h = (h << 15) | (h >> 17);
            h *= 0x27D4EB2Fu;
            h ^= (uint)z * 0x165667B1u;
            h ^= h >> 16;
            h *= 0x7FEB352Du;
            h ^= h >> 15;
            return h;
        }
    }
}
