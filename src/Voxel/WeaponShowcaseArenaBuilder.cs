using System;
using System.Numerics;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Authoritative coordinates for the dedicated All-Weapons Wall Test Range &amp; Hero Building Showcase
/// (<c>--record-video-weapons</c> / <c>--verify-weapons-shots</c>). Every wall and bay is grounded
/// solidly on <c>vy == 0</c> with authentic material <c>UnitId</c>s and generous studio clearance.
/// </summary>
public sealed record WeaponShowcaseLayout
{
    public int TotalVoxelsStamped { get; init; }
    public int RangeWallVoxels { get; init; }
    public int WarehouseVoxels { get; init; }

    // Station 1: [5] God Hand (Glass Curtain Wall + Red Brick Wall)
    public Vector3 GodHandGlassCenter { get; init; }
    public Vector3 GodHandBrickCenter { get; init; }

    // Station 2: [6] Dynamite (Red Brick Wall + Reinforced Concrete & Rebar Wall)
    public Vector3 DynamiteBrickCenter { get; init; }
    public Vector3 DynamiteConcreteCenter { get; init; }

    // Station 3: [2] Spawn Fire & [4] Water (Cedar Timber Wall w/ Glass Window & Shingle Eaves)
    public Vector3 FireWaterWoodCenter { get; init; }

    // Station 4: [1] Explosive Barrel (Wood vs. Brick vs. Structural Steel Walls)
    public Vector3 BarrelWoodCenter { get; init; }
    public Vector3 BarrelBrickCenter { get; init; }
    public Vector3 BarrelSteelCenter { get; init; }
    public Vector3[] StationBarrelPositions { get; init; } = Array.Empty<Vector3>();

    // Station 5: [3] Metal Anvil (Wood/Brick Deck vs. 2-Tier Concrete vs. Steel Truss Frame)
    public Vector3 AnvilWoodBayCenter { get; init; }
    public Vector3 AnvilConcreteBayCenter { get; init; }
    public Vector3 AnvilSteelBayCenter { get; init; }

    // Station 6: [7] Antimatter Bomb (11m Composite Wood/Brick/Steel/Concrete/Glass Wall + 2 Barrels)
    public Vector3 AntimatterWallCenter { get; init; }
    public Vector3[] AntimatterBarrelPositions { get; init; } = Array.Empty<Vector3>();

    // Grand Finale: Hero Brick Industrial Warehouse
    public Vector3 WarehouseCenter { get; init; }
    public Vector3[] WarehouseBarrelPositions { get; init; } = Array.Empty<Vector3>();
}

/// <summary>
/// Stamps a museum-clean studio Weapon Test Range (all 5 architectural wall materials + 3 anvil test frames
/// + mixed composite wall) alongside the full intact Brick Industrial Warehouse for unhurried weapon showcase videos.
/// </summary>
public static class WeaponShowcaseArenaBuilder
{
    public static WeaponShowcaseLayout StampWeaponShowcaseArena(IVoxelGridAccess grid)
    {
        ArgumentNullException.ThrowIfNull(grid);
        int startVoxels = grid.SolidVoxelCount;

        // Hero Finale Building: Full intact Brick Industrial Warehouse (X: +5.5..+14.5m, Z: +1.5..+8.5m)
        int warehouseVox = VoxelArchitectureBuilder.StampBrickWarehouse(grid, buildingId: 1);

        int beforeWalls = grid.SolidVoxelCount;

        // Station 1 (Front-West, Z = +15.0m, vz = 119..121): Glass Curtain Wall (-19.5) & Red Brick Wall (-14.5)
        StampGlassCurtainTestWall(grid, centerVx: -156, centerVz: 120, buildingId: 10);
        StampBrickTestWall(grid, centerVx: -116, centerVz: 120, buildingId: 11, salt: 101);

        // Station 2 (Front-Center, Z = +15.0m, vz = 119..121): Red Brick Wall (-6.5) & Reinforced Concrete+Rebar (-1.5)
        StampBrickTestWall(grid, centerVx: -52, centerVz: 120, buildingId: 12, salt: 202);
        StampConcreteRebarTestWall(grid, centerVx: -12, centerVz: 120, buildingId: 13);

        // Station 3 (Front-East-Center, Z = +15.0m, vz = 119..121): Cedar Timber Wall w/ Window, Porch & Shingle Eaves (+6.0)
        StampWoodCabinTestWall(grid, centerVx: 48, centerVz: 120, buildingId: 14, salt: 303);

        // Station 4 (Mid-West, Z = +2.5m, vz = 19..21): Wood (-19.5) vs. Brick (-14.5) vs. Structural Steel (-9.5)
        StampWoodPlainTestWall(grid, centerVx: -156, centerVz: 20, buildingId: 15, salt: 404);
        StampBrickTestWall(grid, centerVx: -116, centerVz: 20, buildingId: 16, salt: 405);
        StampStructuralSteelTestWall(grid, centerVx: -76, centerVz: 20, buildingId: 17);

        // Station 5 (North-West, Z = -11.5m, vz = -92): 3 Anvil Structural Bays side-by-side
        StampAnvilWoodBrickBay(grid, centerVx: -144, centerVz: -92, buildingId: 18);
        StampAnvilConcreteTwoTierBay(grid, centerVx: -104, centerVz: -92, buildingId: 19);
        StampAnvilSteelTrussBay(grid, centerVx: -64, centerVz: -92, buildingId: 20);

        // Station 6 (North-East, Z = -11.5m, vz = -92): 11.0m Multi-Material Composite Wall for Antimatter Bomb
        StampAntimatterCompositeWall(grid, centerVx: 68, centerVz: -92, buildingId: 21);

        int rangeWallVox = grid.SolidVoxelCount - beforeWalls;
        int totalVox = grid.SolidVoxelCount - startVoxels;

        return new WeaponShowcaseLayout
        {
            TotalVoxelsStamped = totalVox,
            RangeWallVoxels = rangeWallVox,
            WarehouseVoxels = warehouseVox,

            GodHandGlassCenter = new Vector3(-19.5f, 1.5f, 15.0f),
            GodHandBrickCenter = new Vector3(-14.5f, 1.5f, 15.0f),

            DynamiteBrickCenter = new Vector3(-6.5f, 1.5f, 15.0f),
            DynamiteConcreteCenter = new Vector3(-1.5f, 1.5f, 15.0f),

            FireWaterWoodCenter = new Vector3(6.0f, 1.6f, 15.0f),

            BarrelWoodCenter = new Vector3(-19.5f, 1.5f, 2.5f),
            BarrelBrickCenter = new Vector3(-14.5f, 1.5f, 2.5f),
            BarrelSteelCenter = new Vector3(-9.5f, 1.5f, 2.5f),
            StationBarrelPositions =
            [
                new Vector3(-19.5f, 0.0f, 3.45f),
                new Vector3(-14.5f, 0.0f, 3.45f),
                new Vector3(-9.5f,  0.0f, 3.45f)
            ],

            AnvilWoodBayCenter = new Vector3(-18.0f, 2.9f, -11.5f),
            AnvilConcreteBayCenter = new Vector3(-13.0f, 3.1f, -11.5f),
            AnvilSteelBayCenter = new Vector3(-8.0f, 2.9f, -11.5f),

            AntimatterWallCenter = new Vector3(8.5f, 1.6f, -11.5f),
            AntimatterBarrelPositions =
            [
                new Vector3(4.8f,  0.0f, -10.15f),
                new Vector3(12.2f, 0.0f, -10.15f)
            ],

            WarehouseCenter = new Vector3(10.0f, 2.5f, 5.0f),
            WarehouseBarrelPositions =
            [
                new Vector3(11.45f, 0.0f, 9.35f),
                new Vector3(9.60f,  0.0f, 9.35f),
                new Vector3(11.45f, 0.0f, 7.10f)
            ]
        };
    }

    // -------------------------------------------------------------------------
    // Wall 1: 6-Pane Architectural Glass Curtain Wall (3.5m x 3.0m)
    // -------------------------------------------------------------------------
    private static void StampGlassCurtainTestWall(IVoxelGridAccess grid, int centerVx, int centerVz, byte buildingId)
    {
        int x0 = centerVx - 14;
        int x1 = centerVx + 14; // 29 voxels = 3.625m

        // Concrete sill base (vy = 0..1) and concrete cap beam (vy = 23)
        FillBox(grid, x0, 0, centerVz - 1, x1, 1, centerVz + 1, VoxelMaterial.Concrete, buildingId, 52);
        FillBox(grid, x0, 23, centerVz - 1, x1, 23, centerVz + 1, VoxelMaterial.Concrete, buildingId, 46);

        // Dark anodized aluminum (SheetMetal) outer piers + 2 vertical mullions + mid transom
        FillBox(grid, x0, 2, centerVz - 1, x0 + 1, 22, centerVz + 1, VoxelMaterial.SheetMetal, buildingId, 210);
        FillBox(grid, x1 - 1, 2, centerVz - 1, x1, 22, centerVz + 1, VoxelMaterial.SheetMetal, buildingId, 210);

        int m1 = centerVx - 5;
        int m2 = centerVx + 5;
        FillBox(grid, m1, 2, centerVz, m1, 22, centerVz, VoxelMaterial.SheetMetal, buildingId, 218);
        FillBox(grid, m2, 2, centerVz, m2, 22, centerVz, VoxelMaterial.SheetMetal, buildingId, 218);
        FillBox(grid, x0 + 2, 12, centerVz, x1 - 2, 12, centerVz, VoxelMaterial.SheetMetal, buildingId, 218);

        // 6 translucent sky-reflective glass panes (each with its own UnitId for crisp domino ripple!)
        (int px0, int px1)[] cols = [(x0 + 2, m1 - 1), (m1 + 1, m2 - 1), (m2 + 1, x1 - 2)];
        (int py0, int py1)[] rows = [(2, 11), (13, 22)];
        foreach (var (px0, px1) in cols)
        {
            foreach (var (py0, py1) in rows)
            {
                ushort paneId = grid.AllocateUnitId();
                FillBox(grid, px0, py0, centerVz, px1, py1, centerVz, VoxelMaterial.Glass, buildingId, 96, paneId);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Wall 2: Running-Bond Kiln-Fired Red Brick Masonry Wall (3.5m x 3.0m)
    // -------------------------------------------------------------------------
    private static void StampBrickTestWall(IVoxelGridAccess grid, int centerVx, int centerVz, byte buildingId, int salt)
    {
        int x0 = centerVx - 14;
        int x1 = centerVx + 14;

        // Cut-stone plinth (vy = 0..1)
        VoxelArchitectureBuilder.FillCutStoneWall(grid, true, x0 - 1, x1 + 1, centerVz - 2, centerVz + 2, 0, 1, buildingId, salt + 3);

        // Authentic 2-voxel running-bond brick wall (vy = 2..22)
        VoxelArchitectureBuilder.FillRunningBondBrickWall(
            grid, true, x0, x1, centerVz - 1, centerVz, 2, 22,
            buildingId, salt, VoxelMaterial.Brick, brickLength: 4, courseHeight: 2);

        // Protruding brick end pilasters for architectural weight & rich AO
        VoxelArchitectureBuilder.FillRunningBondBrickWall(
            grid, true, x0 - 1, x0 + 1, centerVz - 2, centerVz + 1, 2, 22,
            buildingId, salt + 11, VoxelMaterial.Brick, brickLength: 3, courseHeight: 2);
        VoxelArchitectureBuilder.FillRunningBondBrickWall(
            grid, true, x1 - 1, x1 + 1, centerVz - 2, centerVz + 1, 2, 22,
            buildingId, salt + 17, VoxelMaterial.Brick, brickLength: 3, courseHeight: 2);

        // Concrete coping stone cap (vy = 23)
        FillBox(grid, x0 - 1, 23, centerVz - 2, x1 + 1, 23, centerVz + 1, VoxelMaterial.Concrete, buildingId, 48);
    }

    // -------------------------------------------------------------------------
    // Wall 3: Reinforced Concrete Wall with Embedded Rebar Steel Grid (3.5m x 3.0m)
    // -------------------------------------------------------------------------
    private static void StampConcreteRebarTestWall(IVoxelGridAccess grid, int centerVx, int centerVz, byte buildingId)
    {
        int x0 = centerVx - 14;
        int x1 = centerVx + 14;

        // Wide poured concrete footing (vy = 0..1)
        FillBox(grid, x0 - 1, 0, centerVz - 2, x1 + 1, 1, centerVz + 2, VoxelMaterial.Concrete, buildingId, 76);

        // Thick 4-voxel (0.50m) reinforced architectural concrete panel with formwork seam tones
        for (int x = x0; x <= x1; x++)
        {
            for (int y = 2; y <= 23; y++)
            {
                bool isSeam = (y == 12) || (x == centerVx);
                byte tone = isSeam ? (byte)118 : (byte)(52 + ((x * 7 + y * 13) & 31));
                for (int z = centerVz - 2; z <= centerVz + 1; z++)
                {
                    bool interiorCore = z == centerVz - 1 || z == centerVz;
                    bool isVertBar = interiorCore && ((x - x0) % 4 == 2) && z == centerVz;
                    bool isHorizBar = interiorCore && (y == 6 || y == 12 || y == 18) && z == centerVz - 1;
                    VoxelMaterial mat = (isVertBar || isHorizBar) ? VoxelMaterial.RebarSteel : VoxelMaterial.Concrete;
                    byte cVar = (isVertBar || isHorizBar) ? (byte)104 : tone;
                    SetVoxelSafe(grid, x, y, z, VoxelCell.Create(mat, 0, cVar, buildingId));
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Wall 4a: Cedar Timber Cabin Wall w/ Window, Porch & Shingle Eaves (Fire + Water!)
    // -------------------------------------------------------------------------
    private static void StampWoodCabinTestWall(IVoxelGridAccess grid, int centerVx, int centerVz, byte buildingId, int salt)
    {
        int x0 = centerVx - 16;
        int x1 = centerVx + 16; // 4.125m wide

        // Cut-stone base sill (vy = 0..1) + honey-cedar front porch deck (vz = centerVz+1..+6)
        VoxelArchitectureBuilder.FillCutStoneWall(grid, true, x0, x1, centerVz - 1, centerVz + 1, 0, 1, buildingId, salt + 1);
        FillBox(grid, x0, 0, centerVz + 2, x1, 0, centerVz + 6, VoxelMaterial.Stone, buildingId, 92);
        VoxelArchitectureBuilder.FillWoodPlankFloor(grid, x0, x1, centerVz + 2, centerVz + 6, 1, alongX: true, buildingId, salt + 5);

        // Window opening on right half (vx = centerVx+2..+12, vy = 8..17)
        bool IsWindow(int x, int y) => x >= centerVx + 2 && x <= centerVx + 12 && y >= 8 && y <= 17;

        // 2-voxel honey-cedar horizontal plank wall
        VoxelArchitectureBuilder.FillWoodPlankWall(
            grid, true, x0 + 2, x1 - 2, centerVz - 1, centerVz, 2, 22,
            buildingId, salt, IsWindow, minPlankLength: 6, maxPlankLength: 10);

        // Heavy timber corner posts, window casing & top beam
        FillBox(grid, x0, 2, centerVz - 1, x0 + 1, 23, centerVz + 1, VoxelMaterial.WoodBeam, buildingId, 92);
        FillBox(grid, x1 - 1, 2, centerVz - 1, x1, 23, centerVz + 1, VoxelMaterial.WoodBeam, buildingId, 92);
        FillBox(grid, x0, 22, centerVz - 1, x1, 23, centerVz + 1, VoxelMaterial.WoodBeam, buildingId, 84);
        // Window frame & center muntin + 2 translucent glass panes
        FillBox(grid, centerVx + 1, 7, centerVz - 1, centerVx + 13, 7, centerVz + 1, VoxelMaterial.WoodBeam, buildingId, 76);
        FillBox(grid, centerVx + 1, 18, centerVz - 1, centerVx + 13, 18, centerVz + 1, VoxelMaterial.WoodBeam, buildingId, 76);
        FillBox(grid, centerVx + 7, 8, centerVz, centerVx + 7, 17, centerVz, VoxelMaterial.WoodBeam, buildingId, 88);
        FillBox(grid, centerVx + 2, 8, centerVz, centerVx + 6, 17, centerVz, VoxelMaterial.Glass, buildingId, 96, grid.AllocateUnitId());
        FillBox(grid, centerVx + 8, 8, centerVz, centerVx + 12, 17, centerVz, VoxelMaterial.Glass, buildingId, 96, grid.AllocateUnitId());

        // Stepped slate roof shingle eaves overhang (100% face-connected to top beam vy=23)
        FillBox(grid, x0 - 1, 24, centerVz - 2, x1 + 1, 24, centerVz + 2, VoxelMaterial.RoofShingle, buildingId, 86);
        FillBox(grid, x0, 25, centerVz - 1, x1, 25, centerVz + 1, VoxelMaterial.RoofShingle, buildingId, 72);
        FillBox(grid, x0 + 1, 26, centerVz, x1 - 1, 26, centerVz, VoxelMaterial.RoofShingle, buildingId, 60);
    }

    // -------------------------------------------------------------------------
    // Wall 4b: Plain Framed Cedar Plank Wall (for Barrel Wood vs. Brick vs. Steel)
    // -------------------------------------------------------------------------
    private static void StampWoodPlainTestWall(IVoxelGridAccess grid, int centerVx, int centerVz, byte buildingId, int salt)
    {
        int x0 = centerVx - 14;
        int x1 = centerVx + 14;
        VoxelArchitectureBuilder.FillCutStoneWall(grid, true, x0, x1, centerVz - 1, centerVz + 1, 0, 1, buildingId, salt + 1);
        VoxelArchitectureBuilder.FillWoodPlankWall(grid, true, x0 + 2, x1 - 2, centerVz - 1, centerVz, 2, 22, buildingId, salt);
        FillBox(grid, x0, 2, centerVz - 1, x0 + 1, 23, centerVz + 1, VoxelMaterial.WoodBeam, buildingId, 90);
        FillBox(grid, x1 - 1, 2, centerVz - 1, x1, 23, centerVz + 1, VoxelMaterial.WoodBeam, buildingId, 90);
        FillBox(grid, x0, 23, centerVz - 1, x1, 23, centerVz + 1, VoxelMaterial.WoodBeam, buildingId, 84);
    }

    // -------------------------------------------------------------------------
    // Wall 5: Riveted Structural Steel Plate & I-Beam Wall (3.5m x 3.0m)
    // -------------------------------------------------------------------------
    private static void StampStructuralSteelTestWall(IVoxelGridAccess grid, int centerVx, int centerVz, byte buildingId)
    {
        int x0 = centerVx - 14;
        int x1 = centerVx + 14;

        // Concrete footing pad (vy = 0..1)
        FillBox(grid, x0 - 1, 0, centerVz - 2, x1 + 1, 1, centerVz + 2, VoxelMaterial.Concrete, buildingId, 74);

        // 2-voxel-thick StructuralSteel bulkhead plating (vy = 2..22)
        for (int x = x0; x <= x1; x++)
        {
            for (int y = 2; y <= 22; y++)
            {
                bool isRib = (y == 2 || y == 12 || y == 22);
                byte tone = isRib ? (byte)64 : (byte)(96 + (((x >> 2) + (y >> 2)) & 1) * 26);
                SetVoxelSafe(grid, x, y, centerVz - 1, VoxelCell.Create(VoxelMaterial.StructuralSteel, 0, tone, buildingId));
                SetVoxelSafe(grid, x, y, centerVz, VoxelCell.Create(VoxelMaterial.StructuralSteel, 0, tone, buildingId));
            }
        }

        // 3 protruding StructuralSteel vertical I-beam stanchions + top flange cap
        int[] cols = [x0, centerVx, x1];
        foreach (int cx in cols)
        {
            FillBox(grid, cx - 1, 2, centerVz - 2, cx + 1, 23, centerVz + 1, VoxelMaterial.StructuralSteel, buildingId, 70);
        }
        FillBox(grid, x0 - 1, 23, centerVz - 2, x1 + 1, 23, centerVz + 1, VoxelMaterial.StructuralSteel, buildingId, 66);
    }

    // -------------------------------------------------------------------------
    // Station 5: 3 Metal Anvil Drop Test Bays (Wood/Brick, 2-Tier Concrete, Steel Frame)
    // -------------------------------------------------------------------------
    private static void StampAnvilWoodBrickBay(IVoxelGridAccess grid, int centerVx, int centerVz, byte buildingId)
    {
        int x0 = centerVx - 12, x1 = centerVx + 12;
        int z0 = centerVz - 12, z1 = centerVz + 12;

        // 4 Brick corner piers (vy = 0..20)
        (int px0, int px1, int pz0, int pz1)[] piers =
        [
            (x0, x0 + 3, z0, z0 + 3),
            (x1 - 3, x1, z0, z0 + 3),
            (x0, x0 + 3, z1 - 3, z1),
            (x1 - 3, x1, z1 - 3, z1)
        ];
        foreach (var (px0, px1, pz0, pz1) in piers)
        {
            FillBox(grid, px0, 0, pz0, px1, 1, pz1, VoxelMaterial.Stone, buildingId, 86);
            VoxelArchitectureBuilder.FillRunningBondBrickWall(grid, true, px0, px1, pz0, pz1, 2, 20, buildingId, px0 + pz0, VoxelMaterial.Brick, brickLength: 4, courseHeight: 2);
        }

        // Wood beam joists (vy = 20..21) + Cedar plank deck (vy = 22) + RoofShingle top (vy = 23)
        FillBox(grid, x0, 20, z0, x1, 21, z0 + 1, VoxelMaterial.WoodBeam, buildingId, 86);
        FillBox(grid, x0, 20, z1 - 1, x1, 21, z1, VoxelMaterial.WoodBeam, buildingId, 86);
        FillBox(grid, x0, 20, z0, x0 + 1, 21, z1, VoxelMaterial.WoodBeam, buildingId, 86);
        FillBox(grid, x1 - 1, 20, z0, x1, 21, z1, VoxelMaterial.WoodBeam, buildingId, 86);
        FillBox(grid, centerVx - 1, 20, z0, centerVx, 21, z1, VoxelMaterial.WoodBeam, buildingId, 88);

        VoxelArchitectureBuilder.FillWoodPlankFloor(grid, x0, x1, z0, z1, 22, alongX: true, buildingId, 511);
        FillBox(grid, x0, 23, z0, x1, 23, z1, VoxelMaterial.RoofShingle, buildingId, 80);
    }

    private static void StampAnvilConcreteTwoTierBay(IVoxelGridAccess grid, int centerVx, int centerVz, byte buildingId)
    {
        int x0 = centerVx - 12, x1 = centerVx + 12;
        int z0 = centerVz - 12, z1 = centerVz + 12;

        // 4 Concrete + Rebar corner columns (vy = 0..24)
        (int px0, int px1, int pz0, int pz1)[] cols =
        [
            (x0, x0 + 3, z0, z0 + 3),
            (x1 - 3, x1, z0, z0 + 3),
            (x0, x0 + 3, z1 - 3, z1),
            (x1 - 3, x1, z1 - 3, z1)
        ];
        foreach (var (px0, px1, pz0, pz1) in cols)
        {
            FillBox(grid, px0, 0, pz0, px1, 24, pz1, VoxelMaterial.Concrete, buildingId, 62);
            FillBox(grid, px0 + 1, 1, pz0 + 1, px0 + 2, 23, pz0 + 2, VoxelMaterial.RebarSteel, buildingId, 102);
        }

        // Tier 1 slab (vy = 11..12) + Tier 2 slab (vy = 23..24) with internal rebar grid
        int[] slabYs = [11, 23];
        foreach (int sy in slabYs)
        {
            for (int x = x0; x <= x1; x++)
            {
                for (int z = z0; z <= z1; z++)
                {
                    bool isRebar = ((x - x0) % 5 == 0) || ((z - z0) % 5 == 0);
                    SetVoxelSafe(grid, x, sy, z, VoxelCell.Create(isRebar ? VoxelMaterial.RebarSteel : VoxelMaterial.Concrete, 0, 74, buildingId));
                    SetVoxelSafe(grid, x, sy + 1, z, VoxelCell.Create(VoxelMaterial.Concrete, 0, 56, buildingId));
                }
            }
        }
    }

    private static void StampAnvilSteelTrussBay(IVoxelGridAccess grid, int centerVx, int centerVz, byte buildingId)
    {
        int x0 = centerVx - 12, x1 = centerVx + 12;
        int z0 = centerVz - 12, z1 = centerVz + 12;

        // 4 heavy StructuralSteel columns on concrete pads (vy = 0..23)
        (int px0, int px1, int pz0, int pz1)[] cols =
        [
            (x0, x0 + 2, z0, z0 + 2),
            (x1 - 2, x1, z0, z0 + 2),
            (x0, x0 + 2, z1 - 2, z1),
            (x1 - 2, x1, z1 - 2, z1)
        ];
        foreach (var (px0, px1, pz0, pz1) in cols)
        {
            FillBox(grid, px0 - 1, 0, pz0 - 1, px1 + 1, 1, pz1 + 1, VoxelMaterial.Concrete, buildingId, 76);
            FillBox(grid, px0, 2, pz0, px1, 23, pz1, VoxelMaterial.StructuralSteel, buildingId, 78);
        }

        // Heavy StructuralSteel girder deck grid (vy = 21..23) capable of arresting a 3.5t Anvil!
        FillBox(grid, x0, 21, z0, x1, 23, z0 + 2, VoxelMaterial.StructuralSteel, buildingId, 72);
        FillBox(grid, x0, 21, z1 - 2, x1, 23, z1, VoxelMaterial.StructuralSteel, buildingId, 72);
        FillBox(grid, x0, 21, z0, x0 + 2, 23, z1, VoxelMaterial.StructuralSteel, buildingId, 72);
        FillBox(grid, x1 - 2, 21, z0, x1, 23, z1, VoxelMaterial.StructuralSteel, buildingId, 72);

        // Cross-girders spanning center so Anvil hits solid steel cleanly
        for (int offset = -6; offset <= 6; offset += 6)
        {
            FillBox(grid, centerVx + offset - 1, 21, z0, centerVx + offset + 1, 23, z1, VoxelMaterial.StructuralSteel, buildingId, 88);
            FillBox(grid, x0, 21, centerVz + offset - 1, x1, 23, centerVz + offset + 1, VoxelMaterial.StructuralSteel, buildingId, 88);
        }
    }

    // -------------------------------------------------------------------------
    // Station 6: 11.0m Multi-Material Composite Wall for Antimatter Bomb
    //   Left: Wood+Shingle+Glass | Mid-Left: Brick | Mid-Right: Steel+Concrete | Right: Brick+Glass
    // -------------------------------------------------------------------------
    private static void StampAntimatterCompositeWall(IVoxelGridAccess grid, int centerVx, int centerVz, byte buildingId)
    {
        int x0 = centerVx - 44; // +3.0m
        int x1 = centerVx + 44; // +14.0m (11.0m wide!)

        // Grounded continuous concrete/stone footing (vy = 0..1)
        FillBox(grid, x0, 0, centerVz - 2, x1, 1, centerVz + 2, VoxelMaterial.Stone, buildingId, 88);

        // Segment A (x0 .. x0+23): Cedar Timber Planks + Glass Window + Roof Shingles (weak/medium -> sucked in!)
        int a0 = x0, a1 = x0 + 23;
        bool IsWindowA(int x, int y) => x >= a0 + 5 && x <= a0 + 17 && y >= 8 && y <= 17;
        VoxelArchitectureBuilder.FillWoodPlankWall(grid, true, a0 + 1, a1, centerVz - 1, centerVz, 2, 22, buildingId, 701, IsWindowA);
        FillBox(grid, a0, 2, centerVz - 1, a0 + 1, 23, centerVz + 1, VoxelMaterial.WoodBeam, buildingId, 88);
        FillBox(grid, a0 + 5, 8, centerVz, a0 + 10, 17, centerVz, VoxelMaterial.Glass, buildingId, 96, grid.AllocateUnitId());
        FillBox(grid, a0 + 12, 8, centerVz, a0 + 17, 17, centerVz, VoxelMaterial.Glass, buildingId, 96, grid.AllocateUnitId());
        FillBox(grid, a0 + 11, 8, centerVz, a0 + 11, 17, centerVz, VoxelMaterial.WoodBeam, buildingId, 84);
        FillBox(grid, a0, 23, centerVz - 2, a1, 24, centerVz + 1, VoxelMaterial.RoofShingle, buildingId, 78);

        // Segment B (a1+1 .. centerVx-1): Running-Bond Red Brick (medium -> touched core breaks, outer rim clumps sucked in!)
        int b0 = a1 + 1, b1 = centerVx - 1;
        VoxelArchitectureBuilder.FillRunningBondBrickWall(grid, true, b0, b1, centerVz - 1, centerVz, 2, 23, buildingId, 702, VoxelMaterial.Brick, brickLength: 4, courseHeight: 2);

        // Segment C (centerVx .. centerVx+20): Reinforced Concrete + Structural Steel I-Beams (STRONG -> touched part breaks 1:1, outer strong half RESISTS suction!)
        int c0 = centerVx, c1 = centerVx + 20;
        FillBox(grid, c0, 2, centerVz - 1, c1, 23, centerVz + 1, VoxelMaterial.Concrete, buildingId, 66);
        FillBox(grid, c0, 2, centerVz - 2, c0 + 2, 24, centerVz + 1, VoxelMaterial.StructuralSteel, buildingId, 74);
        FillBox(grid, c0 + 10, 2, centerVz - 2, c0 + 12, 24, centerVz + 1, VoxelMaterial.StructuralSteel, buildingId, 74);
        FillBox(grid, c1 - 2, 2, centerVz - 2, c1, 24, centerVz + 1, VoxelMaterial.StructuralSteel, buildingId, 74);
        FillBox(grid, c0, 23, centerVz - 2, c1, 24, centerVz + 1, VoxelMaterial.StructuralSteel, buildingId, 68);

        // Segment D (c1+1 .. x1): Red Brick + 2-Pane Glass Window (weak/medium -> random clumps & glass sucked in!)
        int d0 = c1 + 1, d1 = x1;
        bool IsWindowD(int x, int y) => x >= d0 + 4 && x <= d1 - 4 && y >= 8 && y <= 17;
        VoxelArchitectureBuilder.FillRunningBondBrickWall(grid, true, d0, d1, centerVz - 1, centerVz, 2, 23, buildingId, 704, VoxelMaterial.Brick, IsWindowD, brickLength: 4, courseHeight: 2);
        int dMid = (d0 + d1) / 2;
        FillBox(grid, dMid, 8, centerVz, dMid, 17, centerVz, VoxelMaterial.SheetMetal, buildingId, 212);
        FillBox(grid, d0 + 4, 8, centerVz, dMid - 1, 17, centerVz, VoxelMaterial.Glass, buildingId, 96, grid.AllocateUnitId());
        FillBox(grid, dMid + 1, 8, centerVz, d1 - 4, 17, centerVz, VoxelMaterial.Glass, buildingId, 96, grid.AllocateUnitId());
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

    private static void SetVoxelSafe(IVoxelGridAccess grid, int x, int y, int z, VoxelCell cell)
    {
        var c = new VoxelCoord(x, y, z);
        if (VoxelConstants.IsInArenaBounds(c))
            grid.SetVoxel(c, cell);
    }
}
