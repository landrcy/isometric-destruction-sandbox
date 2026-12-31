using System;
using System.Collections.Generic;
using System.Numerics;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Metadata &amp; camera/prop anchors returned when stamping any of the 4 playable preset maps.
/// </summary>
public sealed record PresetMapLayout
{
    public SandboxMapKind MapKind { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public int TotalVoxelsStamped { get; init; }
    public Vector3 DefaultCameraTarget { get; init; }
    public float DefaultOrthoSize { get; init; } = 44.0f;
    public Vector3[] StarterBarrelPositions { get; init; } = Array.Empty<Vector3>();

    // Key landmarks for tests & automated showcase cameras
    public Vector3 PrimaryLandmark { get; init; }
    public Vector3 SecondaryLandmark { get; init; }
    public Vector3 TertiaryLandmark { get; init; }
    public Vector3 HeroDropPoint { get; init; }
}

/// <summary>
/// Pure-C# procedural builder for all 4 selectable micro-voxel preset maps:
/// <list type="number">
/// <item><see cref="SandboxMapKind.StudioCity"/> — Classic 4-building architectural showcase.</item>
/// <item><see cref="SandboxMapKind.ForestValley"/> — 100% breakable Grass &amp; Dirt countryside floor, rolling hills,
/// pebbled creek + stone arch footbridge, 14 breakable &amp; flammable Pine/Oak trees, Red Gambrel Barn,
/// Timber Homestead Cabin, Cross-Braced Lookout Watchtower, Mossy Well, Split-Rail Fences &amp; Boulders.</item>
/// <item><see cref="SandboxMapKind.GlassSkyscraper"/> — 6-story Concrete/Steel core tower with wrap-around
/// connected Glass curtain walls, cantilevered sky-balconies, rooftop helipad &amp; skylight, plus lobby pavilion.</item>
/// <item><see cref="SandboxMapKind.StoneCastle"/> — Medieval Stone/MossyStone fortress atop a breakable grass-and-dirt
/// plateau with 4 crenelated corner towers, curtain walls, gatehouse/drawbridge, central keep, courtyard stables &amp; pines.</item>
/// </list>
/// Every voxel on every map is strictly 6-neighbor grounded to <c>vy == 0</c> with 0 floating voxels and 0 overloaded macro-cells.
/// </summary>
public static class PresetMapBuilder
{
    public static string GetDisplayName(SandboxMapKind map) => map switch
    {
        SandboxMapKind.StudioCity => "Studio City",
        SandboxMapKind.ForestValley => "Forest Valley",
        SandboxMapKind.GlassSkyscraper => "Glass Skyscraper",
        SandboxMapKind.StoneCastle => "Stone Castle",
        _ => "Studio City"
    };

    public static string GetShortLabel(SandboxMapKind map) => map switch
    {
        SandboxMapKind.StudioCity => "City",
        SandboxMapKind.ForestValley => "Forest",
        SandboxMapKind.GlassSkyscraper => "Tower",
        SandboxMapKind.StoneCastle => "Castle",
        _ => "City"
    };

    public static PresetMapLayout StampPresetMap(IVoxelGridAccess grid, SandboxMapKind map)
    {
        ArgumentNullException.ThrowIfNull(grid);

        return map switch
        {
            SandboxMapKind.ForestValley => StampForestValley(grid),
            SandboxMapKind.GlassSkyscraper => StampGlassSkyscraper(grid),
            SandboxMapKind.StoneCastle => StampStoneCastle(grid),
            _ => WrapStudioCity(VoxelArchitectureBuilder.StampShowcaseCity(grid))
        };
    }

    private static PresetMapLayout WrapStudioCity(VoxelShowcaseLayout city) => new()
    {
        MapKind = SandboxMapKind.StudioCity,
        DisplayName = GetDisplayName(SandboxMapKind.StudioCity),
        TotalVoxelsStamped = city.TotalVoxelsStamped,
        DefaultCameraTarget = new Vector3(0f, 2.0f, 0f),
        DefaultOrthoSize = 46.0f,
        StarterBarrelPositions = city.StarterBarrelPositions,
        PrimaryLandmark = city.OfficeTowerCenter,
        SecondaryLandmark = city.WarehouseCenter,
        TertiaryLandmark = city.CabinCenter,
        HeroDropPoint = city.TowerRoofDropPoint
    };

    // =========================================================================
    // MAP 2: FOREST VALLEY — 100% Breakable Grass & Dirt Floor, Trees & Rural Village
    // =========================================================================

    public static PresetMapLayout StampForestValley(IVoxelGridAccess grid)
    {
        int startCount = grid.SolidVoxelCount;

        // 32m x 32m sculpted breakable diorama terrain (vx = -128..+127, vz = -128..+127)
        const int minX = -128, maxX = 127;
        const int minZ = -128, maxZ = 127;

        // Precompute terrain height & surface type so every tree, cabin, barn, fence, and well grounds flush!
        int sizeX = maxX - minX + 1;
        int sizeZ = maxZ - minZ + 1;
        var heightMap = new int[sizeX * sizeZ];

        int TerrainTopY(int vx, int vz)
        {
            // Gentle rolling meadow hills on back-left (-X,-Z) & far-north (-Z), flat village clearing in center,
            // and a sunken meandering pebble creek running roughly along x = 22 + 12*sin(z*0.045)
            float fx = vx * VoxelConstants.VoxelSize;
            float fz = vz * VoxelConstants.VoxelSize;

            float h = 4.0f; // Base 5-voxel (0.625m) thick breakable grass & dirt slab

            // North-west scenic grassy knoll (around watchtower & pine ridge)
            float dNorthHill = MathF.Sqrt((fx + 2.0f) * (fx + 2.0f) * 0.45f + (fz + 11.5f) * (fz + 11.5f));
            if (dNorthHill < 8.5f)
            {
                float t = 1.0f - dNorthHill / 8.5f;
                h += t * t * 3.2f; // Rises gently to vy = 7
            }

            // South-west gentle mossy rise
            float dWestKnoll = MathF.Sqrt((fx + 13.0f) * (fx + 13.0f) + (fz - 9.0f) * (fz - 9.0f) * 0.7f);
            if (dWestKnoll < 6.5f)
            {
                float t = 1.0f - dWestKnoll / 6.5f;
                h += t * t * 2.1f;
            }

            // Flatten footprints cleanly for Barn, Cabin, and Watchtower so foundations sit 100% level
            bool inBarnPad = vx >= 44 && vx <= 108 && vz >= -68 && vz <= 8;
            bool inCabinPad = vx >= -104 && vx <= -42 && vz >= 4 && vz <= 66;
            bool inTowerPad = vx >= -32 && vx <= 8 && vz >= -106 && vz <= -66;
            if (inBarnPad || inCabinPad)
                h = 4.0f;
            else if (inTowerPad)
                h = 6.0f;

            // Sunken meandering creek bed on the east-center meadow (x ~ 2.5m + wave)
            float creekCenterX = 2.2f + MathF.Sin(fz * 0.24f) * 1.65f;
            float distCreek = MathF.Abs(fx - creekCenterX);
            if (!inBarnPad && !inCabinPad && !inTowerPad && distCreek < 2.2f)
            {
                float ct = 1.0f - distCreek / 2.2f;
                h -= ct * ct * 2.6f; // Drops cleanly to vy = 2 rocky creek bed
            }

            return Math.Clamp((int)MathF.Round(h), 2, 7);
        }

        static bool IsDirtRoad(int vx, int vz)
        {
            float fx = vx * VoxelConstants.VoxelSize;
            float fz = vz * VoxelConstants.VoxelSize;

            // Main curving country lane from (+12, +14) past the Barn (+9, +2), across the Creek Bridge (+2.2, +2.0), to Cabin (-8, +9)
            float roadZ = 2.0f + MathF.Sin(fx * 0.22f) * 1.5f + (fx > 6f ? (fx - 6f) * 0.55f : 0f) + (fx < -3f ? (-3f - fx) * 0.42f : 0f);
            if (MathF.Abs(fz - roadZ) <= 1.25f && fx >= -11.5f && fx <= 15.0f)
                return true;

            // Branch path north to Watchtower (-1.5, -10.5)
            float pathX = -1.5f + MathF.Sin(fz * 0.35f) * 0.7f;
            if (MathF.Abs(fx - pathX) <= 0.90f && fz >= -9.0f && fz <= 2.5f)
                return true;

            return false;
        }

        // 1. Stamp the 100% breakable Grass, Dirt & Stone-Creek Terrain Slab
        for (int vz = minZ; vz <= maxZ; vz++)
        {
            float fz = vz * VoxelConstants.VoxelSize;
            float creekCenterX = 2.2f + MathF.Sin(fz * 0.24f) * 1.65f;
            int zRow = (vz - minZ) * sizeX;

            for (int vx = minX; vx <= maxX; vx++)
            {
                int topY = TerrainTopY(vx, vz);
                heightMap[zRow + (vx - minX)] = topY;

                float fx = vx * VoxelConstants.VoxelSize;
                float distCreek = MathF.Abs(fx - creekCenterX);
                bool isCreekBed = topY <= 2 && distCreek < 1.35f;
                bool isCreekBank = !isCreekBed && distCreek < 2.15f && topY <= 3;
                bool isRoad = !isCreekBed && !isCreekBank && IsDirtRoad(vx, vz);

                for (int vy = 0; vy <= topY; vy++)
                {
                    uint h = Hash3(vx, vy, vz, 701);
                    VoxelMaterial mat;
                    byte colorVar;

                    if (vy == topY)
                    {
                        if (isCreekBed)
                        {
                            mat = (h % 3 == 0) ? VoxelMaterial.MossyStone : VoxelMaterial.Stone;
                            colorVar = (byte)(95 + (h % 115));
                        }
                        else if (isRoad || isCreekBank)
                        {
                            mat = VoxelMaterial.DirtSoil;
                            // Lighter packed sunlit lane vs darker damp bank
                            colorVar = isRoad ? (byte)(40 + (h % 75)) : (byte)(145 + (h % 90));
                        }
                        else
                        {
                            mat = VoxelMaterial.GrassTop;
                            // Smooth organic rolling meadow drifts (no blocky grid patches!)
                            float wave = MathF.Sin(vx * 0.048f + vz * 0.032f) * 0.55f
                                       + MathF.Cos(vx * 0.028f - vz * 0.058f) * 0.45f;
                            int drift = (int)MathF.Round(wave * 34.0f);
                            colorVar = (byte)Math.Clamp(128 + drift + (int)(h % 36) - 18, 28, 230);
                        }
                    }
                    else if (vy == 0)
                    {
                        // Bottom soil/sub-stone layer (still 100% breakable!)
                        mat = (h % 5 == 0) ? VoxelMaterial.Stone : VoxelMaterial.DirtSoil;
                        colorVar = (byte)(150 + (h % 90));
                    }
                    else
                    {
                        // Rich stratified subsoil
                        mat = (vy == 1 && h % 11 == 0) ? VoxelMaterial.Stone : VoxelMaterial.DirtSoil;
                        colorVar = (byte)(80 + (vy * 18) + (h % 75));
                    }

                    grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(mat, unitId: 0, colorVar: colorVar, buildingId: 10));
                }
            }
        }

        int SampleGroundY(int vx, int vz)
        {
            int cx = Math.Clamp(vx - minX, 0, sizeX - 1);
            int cz = Math.Clamp(vz - minZ, 0, sizeZ - 1);
            return heightMap[cz * sizeX + cx];
        }

        // 2. Classic Red Timber Gambrel Barn (East-Central: vx = 50..102, vz = -60..0, grounded on vy = 4)
        StampForestBarn(grid, xMin: 50, xMax: 102, zMin: -60, zMax: 0, groundY: 4, buildingId: 11);

        // 3. Cozy Timber Homestead Cabin (West-Central: vx = -98..-48, vz = 12..58, grounded on vy = 4)
        StampForestCabin(grid, xMin: -98, xMax: -48, zMin: 12, zMax: 58, groundY: 4, buildingId: 12);

        // 4. Tall Cross-Braced Wooden Lookout Watchtower (North Hilltop: vx = -24..0, vz = -98..-74, grounded on vy = 6)
        StampLookoutWatchtower(grid, xMin: -24, xMax: 0, zMin: -98, zMax: -74, groundY: 6, buildingId: 13);

        // 5. Mossy Stone Arch Creek Footbridge (spans the sunken creek along the dirt lane around vx = 4..36, vz = 6..24)
        StampStoneArchFootbridge(grid, xMin: 2, xMax: 38, zMin: 8, zMax: 24, SampleGroundY, buildingId: 14);

        // 6. Mossy Fieldstone Wishing Well (central meadow courtyard: vx = -22..-10, vz = 32..44)
        StampMossyWell(grid, cx: -16, cz: 38, groundY: SampleGroundY(-16, 38), buildingId: 15);

        // 7. Split-Rail Timber Fences bordering the barn paddock and western lane
        StampSplitRailFence(grid, 48, 8, 108, 8, SampleGroundY, buildingId: 16);
        StampSplitRailFence(grid, 108, -62, 108, 8, SampleGroundY, buildingId: 16);
        StampSplitRailFence(grid, -108, 70, -40, 70, SampleGroundY, buildingId: 16);

        // 8. Weathered Mossy Field Boulders & Firewood Stack
        StampBoulder(grid, 36, -42, SampleGroundY(36, -42), radX: 5, radY: 4, radZ: 4, buildingId: 17);
        StampBoulder(grid, -38, -28, SampleGroundY(-38, -28), radX: 6, radY: 4, radZ: 5, buildingId: 17);
        StampBoulder(grid, 34, 48, SampleGroundY(34, 48), radX: 5, radY: 3, radZ: 5, buildingId: 17);
        StampBoulder(grid, -66, -72, SampleGroundY(-66, -72), radX: 7, radY: 5, radZ: 6, buildingId: 17);
        StampFirewoodStack(grid, -42, 42, SampleGroundY(-42, 42), buildingId: 17);

        // 9. 14 Breakable & Flammable Trees (Conifer Pines, Spreading Broadleaf Oaks, and Saplings)
        // Tall Conifer Pines on the northern ridge, behind the barn, and west border
        StampPineTree(grid, -96, -88, SampleGroundY(-96, -88), trunkHeight: 34, maxRadius: 11, seed: 101, buildingId: 20);
        StampPineTree(grid, -62, -102, SampleGroundY(-62, -102), trunkHeight: 40, maxRadius: 12, seed: 102, buildingId: 21);
        StampPineTree(grid, 32, -98, SampleGroundY(32, -98), trunkHeight: 38, maxRadius: 12, seed: 103, buildingId: 22);
        StampPineTree(grid, 84, -96, SampleGroundY(84, -96), trunkHeight: 32, maxRadius: 10, seed: 104, buildingId: 23);
        StampPineTree(grid, -112, -32, SampleGroundY(-112, -32), trunkHeight: 36, maxRadius: 11, seed: 105, buildingId: 24);
        StampPineTree(grid, 112, -88, SampleGroundY(112, -88), trunkHeight: 30, maxRadius: 10, seed: 106, buildingId: 25);

        // Spreading Broadleaf Oaks framing the meadow, creek, cabin yard, and south pasture
        StampOakTree(grid, -82, -46, SampleGroundY(-82, -46), trunkHeight: 20, crownRadius: 12, seed: 201, buildingId: 26);
        StampOakTree(grid, 76, 56, SampleGroundY(76, 56), trunkHeight: 22, crownRadius: 13, seed: 202, buildingId: 27);
        StampOakTree(grid, -20, 86, SampleGroundY(-20, 86), trunkHeight: 20, crownRadius: 12, seed: 203, buildingId: 28);
        StampOakTree(grid, -108, 92, SampleGroundY(-108, 92), trunkHeight: 18, crownRadius: 11, seed: 204, buildingId: 29);
        StampOakTree(grid, 108, 88, SampleGroundY(108, 88), trunkHeight: 19, crownRadius: 11, seed: 205, buildingId: 30);

        // Young Saplings near creek & clearing
        StampPineTree(grid, -38, -56, SampleGroundY(-38, -56), trunkHeight: 22, maxRadius: 8, seed: 301, buildingId: 31);
        StampOakTree(grid, 44, 96, SampleGroundY(44, 96), trunkHeight: 15, crownRadius: 9, seed: 302, buildingId: 32);
        StampPineTree(grid, -76, 98, SampleGroundY(-76, 98), trunkHeight: 24, maxRadius: 8, seed: 303, buildingId: 33);

        float GroundWorldY(float wx, float wz)
        {
            int vx = (int)MathF.Floor(wx * VoxelConstants.InvVoxelSize);
            int vz = (int)MathF.Floor(wz * VoxelConstants.InvVoxelSize);
            return (SampleGroundY(vx, vz) + 1) * VoxelConstants.VoxelSize;
        }

        Vector3[] barrels =
        [
            new Vector3(9.5f, GroundWorldY(9.5f, -3.5f), -3.5f),     // Inside Barn main bay
            new Vector3(9.5f, GroundWorldY(9.5f, 1.35f), 1.35f),     // Outside Barn double doors
            new Vector3(-1.5f, GroundWorldY(-1.5f, -9.2f), -9.2f),   // At base of Lookout Watchtower legs
            new Vector3(-6.2f, GroundWorldY(-6.2f, 8.2f), 8.2f),     // Beside Cabin porch
            new Vector3(2.4f, GroundWorldY(2.4f, 4.0f), 4.0f),       // Beside Stone Creek Footbridge
        ];

        return new PresetMapLayout
        {
            MapKind = SandboxMapKind.ForestValley,
            DisplayName = GetDisplayName(SandboxMapKind.ForestValley),
            TotalVoxelsStamped = grid.SolidVoxelCount - startCount,
            DefaultCameraTarget = new Vector3(0f, 2.2f, 0f),
            DefaultOrthoSize = 40.0f,
            StarterBarrelPositions = barrels,
            PrimaryLandmark = new Vector3(9.5f, 3.0f, -3.75f),       // Red Barn
            SecondaryLandmark = new Vector3(-9.1f, 2.8f, 4.4f),      // Homestead Cabin
            TertiaryLandmark = new Vector3(-1.5f, 4.5f, -10.75f),    // Lookout Watchtower
            HeroDropPoint = new Vector3(9.5f, 8.5f, -3.75f)
        };
    }

    // =========================================================================
    // MAP 3: GLASS SKYSCRAPER — 6-Story Curtain-Wall Tower for Stress X-Ray & Slow-Mo
    // =========================================================================

    public static PresetMapLayout StampGlassSkyscraper(IVoxelGridAccess grid)
    {
        int startCount = grid.SolidVoxelCount;

        // Crisp concrete urban plaza apron (vy = 0..1) around the skyscraper footprint
        for (int vz = -96; vz <= 95; vz++)
        {
            for (int vx = -96; vx <= 95; vx++)
            {
                bool isPlanterLeft = vx >= -86 && vx <= -62 && vz >= 44 && vz <= 68;
                bool isPlanterRight = vx >= 60 && vx <= 84 && vz >= 44 && vz <= 68;
                uint h = Hash3(vx, 0, vz, 511);

                for (int vy = 0; vy <= 1; vy++)
                {
                    VoxelMaterial mat;
                    byte cv;
                    if (isPlanterLeft || isPlanterRight)
                    {
                        bool rim = vx == -86 || vx == -62 || vx == 60 || vx == 84 || vz == 44 || vz == 68;
                        mat = rim ? VoxelMaterial.Stone : (vy == 1 ? VoxelMaterial.GrassTop : VoxelMaterial.DirtSoil);
                        cv = (byte)(90 + (h % 70));
                    }
                    else
                    {
                        bool tileSeam = ((vx & 15) == 0) || ((vz & 15) == 0);
                        mat = tileSeam ? VoxelMaterial.Stone : VoxelMaterial.Concrete;
                        cv = (byte)(tileSeam ? 115 : 85 + (h % 45));
                    }
                    grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(mat, 0, cv, buildingId: 40));
                }
            }
        }

        // Two ornamental plaza trees inside the stone planters (100% breakable!)
        StampOakTree(grid, -74, 56, groundY: 1, trunkHeight: 16, crownRadius: 8, seed: 401, buildingId: 41);
        StampOakTree(grid, 72, 56, groundY: 1, trunkHeight: 16, crownRadius: 8, seed: 402, buildingId: 42);

        // Main 6-Story Glass & Steel Skyscraper (vx = -40..+40, vz = -40..+40 -> 10.125m x 10.125m, height = 19.5m!)
        const int xMin = -40, xMax = 40;
        const int zMin = -40, zMax = 40;
        const int stories = 6;
        const int floorHeight = 24; // 3.0m per floor -> 18.0m roof + 1.5m parapet/skylight!
        const int baseFloorY = 2;

        int[] colX = [xMin, -14, 14, xMax];
        int[] colZ = [zMin, -14, 14, zMax];

        int roofSlabY = baseFloorY + stories * floorHeight;

        // 1. Heavy Concrete+Rebar Perimeter & Interior Structural Columns (4x4 voxels each, continuous from vy=0 to roof!)
        for (int ix = 0; ix < colX.Length; ix++)
        {
            for (int iz = 0; iz < colZ.Length; iz++)
            {
                bool isPerimeter = ix == 0 || ix == colX.Length - 1 || iz == 0 || iz == colZ.Length - 1;
                int cx = colX[ix];
                int cz = colZ[iz];
                int x0 = cx == xMin ? cx : (cx == xMax ? cx - 3 : cx - 1);
                int x1 = x0 + 3;
                int z0 = cz == zMin ? cz : (cz == zMax ? cz - 3 : cz - 1);
                int z1 = z0 + 3;

                for (int vy = 0; vy <= roofSlabY + 3; vy++)
                {
                    for (int vx = x0; vx <= x1; vx++)
                    {
                        for (int vz = z0; vz <= z1; vz++)
                        {
                            bool isRebarCore = (vx == x0 + 1 || vx == x1 - 1) && (vz == z0 + 1 || vz == z1 - 1);
                            VoxelMaterial mat = isPerimeter
                                ? (isRebarCore ? VoxelMaterial.StructuralSteel : VoxelMaterial.Concrete)
                                : (isRebarCore ? VoxelMaterial.RebarSteel : VoxelMaterial.Concrete);
                            byte cv = (byte)(95 + (Hash3(vx, vy, vz, 520) % 45));
                            grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(mat, 0, cv, buildingId: 43));
                        }
                    }
                }
            }
        }

        // 2. Central Reinforced-Concrete Elevator Core (hollow shaft with doorway on +Z each floor)
        for (int vy = 0; vy <= roofSlabY + 10; vy++)
        {
            for (int vx = -11; vx <= 11; vx++)
            {
                for (int vz = -11; vz <= 11; vz++)
                {
                    bool wall = vx <= -10 || vx >= 10 || vz <= -10 || vz >= 10;
                    if (!wall) continue;
                    int floorRelY = (vy - baseFloorY) % floorHeight;
                    bool doorOpen = vz >= 10 && vx >= -4 && vx <= 4 && vy >= baseFloorY && vy < roofSlabY && floorRelY >= 2 && floorRelY <= 16;
                    if (doorOpen) continue;

                    bool steelBand = (vy % 6 == 0) && (vx == -10 || vx == 10 || vz == -10 || vz == 10);
                    VoxelMaterial mat = steelBand ? VoxelMaterial.RebarSteel : VoxelMaterial.ConcreteInterior;
                    grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(mat, 0, (byte)(100 + (Hash3(vx, vy, vz, 530) % 40)), buildingId: 43));
                }
            }
        }

        // 3. Floor Slabs (2-voxel concrete+rebar deck) + Wrap-Around Connected Glass Curtain Walls + Spandrel Steel Beams
        for (int s = 0; s < stories; s++)
        {
            int yFloor = baseFloorY + s * floorHeight;
            int yNext = yFloor + floorHeight;

            // Floor slab (above ground lobby; story 0 rests on plaza)
            if (s > 0)
            {
                for (int vy = yFloor; vy <= yFloor + 1; vy++)
                {
                    for (int vx = xMin; vx <= xMax; vx++)
                    {
                        for (int vz = zMin; vz <= zMax; vz++)
                        {
                            // Keep central elevator shaft open inside core
                            if (vx >= -9 && vx <= 9 && vz >= -9 && vz <= 9) continue;

                            bool isPerimeterBeam = vx <= xMin + 2 || vx >= xMax - 2 || vz <= zMin + 2 || vz >= zMax - 2;
                            bool isRebar = vy == yFloor && ((vx & 7) == 0 || (vz & 7) == 0);
                            VoxelMaterial mat = isPerimeterBeam
                                ? VoxelMaterial.StructuralSteel
                                : (isRebar ? VoxelMaterial.RebarSteel : VoxelMaterial.Concrete);
                            grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(mat, 0, (byte)(95 + (Hash3(vx, vy, vz, 540) % 40)), buildingId: 43));
                        }
                    }
                }
            }

            // Cantilevered Architectural Sky-Balconies on Floors 2 & 4 (vivid amber-gold stress in Stress X-Ray!)
            if (s == 2 || s == 4)
            {
                int bx0 = xMax + 1, bx1 = xMax + 10; // 1.25m cantilevered concrete sky-balcony off +X facade
                int bz0 = -14, bz1 = 14;
                for (int vy = yFloor; vy <= yFloor + 1; vy++)
                {
                    for (int vx = bx0; vx <= bx1; vx++)
                    {
                        for (int vz = bz0; vz <= bz1; vz++)
                        {
                            grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.Concrete, 0, 110, buildingId: 43));
                        }
                    }
                }
                // Concrete parapet lip + glass safety balustrade framed by steel corner posts
                ushort balGlassUnit = grid.AllocateUnitId();
                for (int vy = yFloor + 2; vy <= yFloor + 6; vy++)
                {
                    bool lowCurb = vy == yFloor + 2;
                    for (int vz = bz0; vz <= bz1; vz++)
                    {
                        bool post = vz == bz0 || vz == bz1 || vz == 0;
                        VoxelMaterial bm = lowCurb ? VoxelMaterial.Concrete : (post ? VoxelMaterial.Concrete : VoxelMaterial.Glass);
                        grid.SetVoxel(new VoxelCoord(bx1, vy, vz), VoxelCell.Create(bm, bm == VoxelMaterial.Glass ? balGlassUnit : (ushort)0, 112, buildingId: 43));
                    }
                    for (int vx = bx0; vx < bx1; vx++)
                    {
                        VoxelMaterial bm = lowCurb ? VoxelMaterial.Concrete : VoxelMaterial.Glass;
                        grid.SetVoxel(new VoxelCoord(vx, vy, bz0), VoxelCell.Create(bm, bm == VoxelMaterial.Glass ? balGlassUnit : (ushort)0, 112, buildingId: 43));
                        grid.SetVoxel(new VoxelCoord(vx, vy, bz1), VoxelCell.Create(bm, bm == VoxelMaterial.Glass ? balGlassUnit : (ushort)0, 112, buildingId: 43));
                    }
                }
            }

            // Wrap-around Connected Glass Curtain Wall on all 4 facades with StructuralSteel mullions!
            ushort glassStoryUnit = grid.AllocateUnitId();
            int glassY0 = yFloor + 2;
            int glassY1 = yNext - 1;

            void StampCurtainFace(bool alongX, int fixedCoord, int aMin, int aMax)
            {
                for (int vy = glassY0; vy <= glassY1; vy++)
                {
                    bool isTransom = (vy == glassY0 + 10);
                    for (int a = aMin; a <= aMax; a++)
                    {
                        int vx = alongX ? a : fixedCoord;
                        int vz = alongX ? fixedCoord : a;

                        // Skip where structural columns already occupy the perimeter
                        if (grid.GetVoxel(new VoxelCoord(vx, vy, vz)).IsSolid)
                            continue;

                        // Ground-floor double-height lobby entrance portal on +Z with steel lintel header
                        if (s == 0 && alongX && fixedCoord == zMax && a >= -9 && a <= 9)
                        {
                            if (vy <= glassY0 + 14) continue;
                            if (vy == glassY0 + 15)
                            {
                                grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.StructuralSteel, 0, 215, buildingId: 43));
                                continue;
                            }
                        }

                        bool isMullion = ((a - aMin) % 8 == 0);
                        VoxelMaterial mat = (isTransom || isMullion) ? VoxelMaterial.StructuralSteel : VoxelMaterial.Glass;
                        byte cv = (mat == VoxelMaterial.StructuralSteel) ? (byte)220 : (byte)(95 + ((a + vy) & 31));
                        ushort uid = mat == VoxelMaterial.Glass ? glassStoryUnit : (ushort)0;
                        grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(mat, uid, cv, buildingId: 43));
                    }
                }
            }

            StampCurtainFace(true, zMax, xMin + 4, xMax - 4);
            StampCurtainFace(true, zMin, xMin + 4, xMax - 4);
            StampCurtainFace(false, xMax, zMin + 4, zMax - 4);
            StampCurtainFace(false, xMin, zMin + 4, zMax - 4);
        }

        // 4. Heavy Concrete Roof Slab + Parapet + Helipad Ring + Glass Rooftop Atrium Skylight
        for (int vy = roofSlabY; vy <= roofSlabY + 1; vy++)
        {
            for (int vx = xMin; vx <= xMax; vx++)
            {
                for (int vz = zMin; vz <= zMax; vz++)
                {
                    bool isSkylightWell = vx >= -9 && vx <= 9 && vz >= -9 && vz <= 9;
                    if (isSkylightWell) continue;
                    bool isSteelEdge = vx <= xMin + 2 || vx >= xMax - 2 || vz <= zMin + 2 || vz >= zMax - 2;
                    VoxelMaterial mat = isSteelEdge ? VoxelMaterial.StructuralSteel : VoxelMaterial.Concrete;
                    grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(mat, 0, 108, buildingId: 43));
                }
            }
        }

        // Parapet rim + rooftop glass skylight over elevator core
        ushort roofGlassUnit = grid.AllocateUnitId();
        for (int vy = roofSlabY + 2; vy <= roofSlabY + 5; vy++)
        {
            for (int vx = xMin; vx <= xMax; vx++)
            {
                grid.SetVoxel(new VoxelCoord(vx, vy, zMin), VoxelCell.Create(VoxelMaterial.Concrete, 0, 118, buildingId: 43));
                grid.SetVoxel(new VoxelCoord(vx, vy, zMax), VoxelCell.Create(VoxelMaterial.Concrete, 0, 118, buildingId: 43));
            }
            for (int vz = zMin + 1; vz < zMax; vz++)
            {
                grid.SetVoxel(new VoxelCoord(xMin, vy, vz), VoxelCell.Create(VoxelMaterial.Concrete, 0, 118, buildingId: 43));
                grid.SetVoxel(new VoxelCoord(xMax, vy, vz), VoxelCell.Create(VoxelMaterial.Concrete, 0, 118, buildingId: 43));
            }
        }

        // Core penthouse glass skylight roof with crisp steel mullion grid
        for (int vx = -10; vx <= 10; vx++)
        {
            for (int vz = -10; vz <= 10; vz++)
            {
                bool frame = vx == -10 || vx == 10 || vz == -10 || vz == 10 || vx == 0 || vz == 0 || vx == -5 || vx == 5 || vz == -5 || vz == 5;
                VoxelMaterial mat = frame ? VoxelMaterial.StructuralSteel : VoxelMaterial.Glass;
                grid.SetVoxel(new VoxelCoord(vx, roofSlabY + 10, vz), VoxelCell.Create(mat, mat == VoxelMaterial.Glass ? roofGlassUnit : (ushort)0, 120, buildingId: 43));
            }
        }

        // Rooftop HVAC mechanical units on -X/-Z quadrant
        FillBox(grid, -34, roofSlabY + 2, -34, -18, roofSlabY + 9, -20, VoxelMaterial.SheetMetal, 72, buildingId: 43);

        // 5. Flanking 2-Story Glass Lobby Pavilion on -X side (vx = -86..-50, vz = -28..+24)
        StampGlassPavilion(grid, xMin: -86, xMax: -52, zMin: -26, zMax: 22, baseY: 2, buildingId: 44);

        Vector3[] barrels =
        [
            new Vector3(5.65f, 0.25f, 5.65f),    // Right beside camera-facing +X/+Z corner column!
            new Vector3(1.80f, 0.25f, 5.65f),    // Beside front-right mid column
            new Vector3(-1.80f, 0.25f, 5.65f),   // Beside front-left mid column
            new Vector3(-5.65f, 0.25f, 5.65f),   // Beside +Z/-X corner column
            new Vector3(-8.50f, 0.25f, 3.60f),   // Beside Glass Lobby Pavilion
        ];

        return new PresetMapLayout
        {
            MapKind = SandboxMapKind.GlassSkyscraper,
            DisplayName = GetDisplayName(SandboxMapKind.GlassSkyscraper),
            TotalVoxelsStamped = grid.SolidVoxelCount - startCount,
            DefaultCameraTarget = new Vector3(-1.0f, 7.5f, 0.0f),
            DefaultOrthoSize = 44.0f,
            StarterBarrelPositions = barrels,
            PrimaryLandmark = new Vector3(0f, 9.5f, 0f),
            SecondaryLandmark = new Vector3(-8.6f, 3.0f, -0.25f),
            TertiaryLandmark = new Vector3(6.0f, 8.5f, 0f),
            HeroDropPoint = new Vector3(2.8f, 20.5f, 2.8f)
        };
    }

    // =========================================================================
    // MAP 4: STONE CASTLE — Breakable Medieval Fortress on Grassy Earth Plateau
    // =========================================================================

    public static PresetMapLayout StampStoneCastle(IVoxelGridAccess grid)
    {
        int startCount = grid.SolidVoxelCount;

        // 30m x 30m grassy hilltop earthworks (vx = -120..+119, vz = -120..+119, vy = 0..3)
        const int minX = -120, maxX = 119;
        const int minZ = -120, maxZ = 119;
        const int groundTopY = 3;

        for (int vz = minZ; vz <= maxZ; vz++)
        {
            for (int vx = minX; vx <= maxX; vx++)
            {
                bool isCourtyard = vx >= -66 && vx <= 66 && vz >= -66 && vz <= 66;
                bool isApproachRoad = vx >= -14 && vx <= 14 && vz >= 66 && vz <= maxZ;
                for (int vy = 0; vy <= groundTopY; vy++)
                {
                    uint h = Hash3(vx, vy, vz, 811);
                    VoxelMaterial mat;
                    byte cv;
                    if (vy == groundTopY)
                    {
                        if (isApproachRoad)
                        {
                            mat = (h % 3 == 0) ? VoxelMaterial.Stone : VoxelMaterial.DirtSoil;
                            cv = (byte)(65 + (h % 80));
                        }
                        else if (isCourtyard)
                        {
                            // Cobblestone courtyard with mossy cracks
                            mat = (h % 4 == 0) ? VoxelMaterial.MossyStone : VoxelMaterial.Stone;
                            cv = (byte)(80 + (h % 95));
                        }
                        else
                        {
                            mat = VoxelMaterial.GrassTop;
                            cv = (byte)(70 + (h % 95));
                        }
                    }
                    else if (vy == 0)
                    {
                        mat = (h % 4 == 0) ? VoxelMaterial.Stone : VoxelMaterial.DirtSoil;
                        cv = (byte)(140 + (h % 85));
                    }
                    else
                    {
                        mat = VoxelMaterial.DirtSoil;
                        cv = (byte)(95 + (h % 85));
                    }

                    grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(mat, 0, cv, buildingId: 50));
                }
            }
        }

        const int baseY = groundTopY + 1; // vy = 4

        // 1. Four Tall Crenelated Corner Towers (22x22 voxels = 2.75m square, 56 voxels = 7.0m tall above plateau!)
        (int Cx, int Cz)[] towerCenters =
        [
            (-72, -72), (72, -72),
            (-72,  72), (72,  72)
        ];

        for (int t = 0; t < towerCenters.Length; t++)
        {
            StampCastleTower(grid, towerCenters[t].Cx, towerCenters[t].Cz, halfSpan: 11, baseY: baseY, height: 54, buildingId: (byte)(51 + t));
        }

        // 2. Thick Crenelated Curtain Walls connecting all 4 towers (thickness 5 voxels, height 34 voxels + crenellations)
        StampCastleCurtainWall(grid, alongX: true, fixedCoord: -72, aMin: -61, aMax: 61, baseY: baseY, wallHeight: 34, hasGateOpening: false, buildingId: 55);
        StampCastleCurtainWall(grid, alongX: true, fixedCoord:  72, aMin: -61, aMax: 61, baseY: baseY, wallHeight: 34, hasGateOpening: true,  buildingId: 56);
        StampCastleCurtainWall(grid, alongX: false, fixedCoord: -72, aMin: -61, aMax: 61, baseY: baseY, wallHeight: 34, hasGateOpening: false, buildingId: 57);
        StampCastleCurtainWall(grid, alongX: false, fixedCoord:  72, aMin: -61, aMax: 61, baseY: baseY, wallHeight: 34, hasGateOpening: false, buildingId: 58);

        // 3. Fortified Gatehouse Arch + Steel Portcullis + Timber Drawbridge on +Z Wall
        StampCastleGatehouse(grid, baseY: baseY, wallZ: 72, buildingId: 59);

        // 4. Central 3-Story Stone Keep (vx = -26..+26, vz = -34..+14, height = 66 voxels -> towering medieval keep!)
        StampCastleKeep(grid, xMin: -26, xMax: 26, zMin: -34, zMax: 14, baseY: baseY, buildingId: 60);

        // 5. Timber Courtyard Stables along West Curtain Wall (vx = -62..-40, vz = 16..54)
        StampCourtyardStables(grid, xMin: -62, xMax: -40, zMin: 16, zMax: 54, baseY: baseY, buildingId: 61);

        // 6. Flanking Pine Trees outside the castle walls on the grassy hillside
        StampPineTree(grid, -102, -96, groundTopY, trunkHeight: 32, maxRadius: 10, seed: 601, buildingId: 62);
        StampPineTree(grid,  102, -96, groundTopY, trunkHeight: 34, maxRadius: 11, seed: 602, buildingId: 63);
        StampPineTree(grid, -104,  96, groundTopY, trunkHeight: 28, maxRadius: 9,  seed: 603, buildingId: 64);
        StampPineTree(grid,  104,  96, groundTopY, trunkHeight: 30, maxRadius: 10, seed: 604, buildingId: 65);

        float gy = baseY * VoxelConstants.VoxelSize;
        Vector3[] barrels =
        [
            new Vector3(0.0f,  gy, 10.6f),   // Right in front of Gatehouse & Drawbridge
            new Vector3(9.0f,  gy, 10.8f),   // Outside SE Corner Tower
            new Vector3(-6.2f, gy, 4.2f),    // Inside Courtyard beside Timber Stables
            new Vector3(0.0f,  gy, 2.6f),    // At entrance to Central Stone Keep
        ];

        return new PresetMapLayout
        {
            MapKind = SandboxMapKind.StoneCastle,
            DisplayName = GetDisplayName(SandboxMapKind.StoneCastle),
            TotalVoxelsStamped = grid.SolidVoxelCount - startCount,
            DefaultCameraTarget = new Vector3(0f, 4.2f, 0f),
            DefaultOrthoSize = 44.0f,
            StarterBarrelPositions = barrels,
            PrimaryLandmark = new Vector3(0f, 5.5f, -1.25f),         // Central Keep
            SecondaryLandmark = new Vector3(0f, 3.0f, 9.0f),         // Gatehouse
            TertiaryLandmark = new Vector3(9.0f, 4.5f, 9.0f),        // SE Corner Tower
            HeroDropPoint = new Vector3(0f, 10.5f, -1.25f)
        };
    }

    // =========================================================================
    // Forest Valley Building & Nature Helpers (100% Grounded, 100% Breakable)
    // =========================================================================

    private static void StampPineTree(
        IVoxelGridAccess grid,
        int cx,
        int cz,
        int groundY,
        int trunkHeight,
        int maxRadius,
        int seed,
        byte buildingId)
    {
        // Rooted 2x2 trunk extending 1 voxel INTO the ground so connectivity is rock-solid
        int baseVy = groundY;
        int topVy = baseVy + trunkHeight;

        for (int vy = baseVy; vy <= topVy; vy++)
        {
            int halfW = (vy < baseVy + 6) ? 1 : 0; // Flared root base (3x3), tapering to 2x2 sturdy trunk
            int x0 = cx - halfW;
            int x1 = cx + 1;
            int z0 = cz - halfW;
            int z1 = cz + 1;
            ushort barkUnit = grid.AllocateUnitId();

            for (int vx = x0; vx <= x1; vx++)
            {
                for (int vz = z0; vz <= z1; vz++)
                {
                    byte cv = (byte)(75 + (Hash3(vx, vy, vz, seed) % 105));
                    grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.TreeBark, barkUnit, cv, buildingId));
                }
            }
        }

        // Tiered evergreen conifer whorls (starts ~32% up the trunk, tapers cleanly to crisp apex!)
        int crownStartY = baseVy + (int)(trunkHeight * 0.30f);
        int crownEndY = topVy + 6;
        int crownH = Math.Max(8, crownEndY - crownStartY);

        for (int vy = crownStartY; vy <= crownEndY; vy++)
        {
            float t = (float)(vy - crownStartY) / crownH; // 0 = widest bottom boughs, 1 = tip
            // Layered scalloped bough tiers every 5 voxels so pines read unmistakably as conifers!
            float tierWave = 1.0f - ((vy - crownStartY) % 5) * 0.11f;
            float rad = MathF.Max(0.8f, (1.0f - t * 0.92f) * maxRadius * tierWave);
            int rInt = (int)MathF.Ceiling(rad);

            for (int dx = -rInt; dx <= rInt + 1; dx++)
            {
                for (int dz = -rInt; dz <= rInt + 1; dz++)
                {
                    float rx = dx - 0.5f;
                    float rz = dz - 0.5f;
                    float dist = MathF.Sqrt(rx * rx + rz * rz);
                    // Smooth angular bough undulation (never detaches isolated floating pixels!)
                    float ang = MathF.Atan2(rz, rx);
                    float boughWave = MathF.Sin(ang * 5.0f + vy * 0.45f + seed) * 0.45f;
                    if (dist > rad + boughWave) continue;

                    VoxelCoord vc = new(cx + dx, vy, cz + dz);
                    // Never overwrite the solid timber trunk core
                    if (grid.GetVoxel(vc).Material == VoxelMaterial.TreeBark) continue;

                    uint h = Hash3(cx + dx, vy, cz + dz, seed + 55);
                    byte cv = (byte)Math.Clamp(115 + (int)(t * -45f) + (int)(h % 85), 20, 240);
                    grid.SetVoxel(vc, VoxelCell.Create(VoxelMaterial.LeafFoliage, 0, cv, buildingId));
                }
            }
        }
    }

    private static void StampOakTree(
        IVoxelGridAccess grid,
        int cx,
        int cz,
        int groundY,
        int trunkHeight,
        int crownRadius,
        int seed,
        byte buildingId)
    {
        // Sturdy 3x3 oak trunk with buttress roots + 4 diagonal timber boughs supporting the wide leafy crown!
        int baseVy = groundY;
        int topTrunkY = baseVy + trunkHeight;

        for (int vy = baseVy; vy <= topTrunkY; vy++)
        {
            ushort barkUnit = grid.AllocateUnitId();
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    // Round off trunk corners slightly above root flare
                    if (vy > baseVy + 4 && Math.Abs(dx) == 1 && Math.Abs(dz) == 1 && (Hash3(dx, vy, dz, seed) % 3 == 0))
                        continue;
                    byte cv = (byte)(65 + (Hash3(cx + dx, vy, cz + dz, seed) % 110));
                    grid.SetVoxel(new VoxelCoord(cx + dx, vy, cz + dz), VoxelCell.Create(VoxelMaterial.TreeBark, barkUnit, cv, buildingId));
                }
            }
        }

        // 4 spreading oak limbs rising diagonally into the crown
        (int Dx, int Dz)[] limbDirs = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        int limbStartY = topTrunkY - 4;
        int limbLen = Math.Max(4, crownRadius / 2);
        for (int d = 0; d < limbDirs.Length; d++)
        {
            for (int s = 1; s <= limbLen; s++)
            {
                int lx = cx + limbDirs[d].Dx * s;
                int lz = cz + limbDirs[d].Dz * s;
                int ly = limbStartY + s;
                for (int oy = 0; oy <= 1; oy++)
                {
                    grid.SetVoxel(new VoxelCoord(lx, ly + oy, lz), VoxelCell.Create(VoxelMaterial.TreeBark, 0, (byte)(85 + (s * 11) % 80), buildingId));
                }
            }
        }

        // Multi-lobe billowing broadleaf canopy (overlapping spheres centered on trunk top + 4 limbs -> organic silhouette, 0 floating!)
        (int Ox, int Oy, int Oz, float Rad)[] lobes =
        [
            (0,  4,  0, crownRadius * 0.92f),
            ( (int)(crownRadius * 0.42f), 1,  0, crownRadius * 0.68f),
            (-(int)(crownRadius * 0.42f), 1,  0, crownRadius * 0.68f),
            (0,  1,  (int)(crownRadius * 0.42f), crownRadius * 0.68f),
            (0,  1, -(int)(crownRadius * 0.42f), crownRadius * 0.68f),
        ];

        int minDx = -crownRadius - 3, maxDx = crownRadius + 3;
        int minDy = -4, maxDy = crownRadius + 4;
        for (int dy = minDy; dy <= maxDy; dy++)
        {
            int vy = topTrunkY + dy;
            for (int dz = minDx; dz <= maxDx; dz++)
            {
                for (int dx = minDx; dx <= maxDx; dx++)
                {
                    bool inside = false;
                    for (int l = 0; l < lobes.Length; l++)
                    {
                        float rx = dx - lobes[l].Ox;
                        float ry = (dy - lobes[l].Oy) * 1.22f; // Slightly flattened spreading oak crown
                        float rz = dz - lobes[l].Oz;
                        float r = lobes[l].Rad;
                        if (rx * rx + ry * ry + rz * rz <= r * r)
                        {
                            inside = true;
                            break;
                        }
                    }

                    if (!inside) continue;

                    VoxelCoord vc = new(cx + dx, vy, cz + dz);
                    if (grid.GetVoxel(vc).Material == VoxelMaterial.TreeBark) continue;

                    uint h = Hash3(vc.X, vc.Y, vc.Z, seed + 91);
                    // Sunlit lighter greens on top, deeper forest greens underneath
                    byte cv = (byte)Math.Clamp(160 - dy * 7 + (int)(h % 55), 15, 240);
                    grid.SetVoxel(vc, VoxelCell.Create(VoxelMaterial.LeafFoliage, 0, cv, buildingId));
                }
            }
        }
    }

    private static void StampForestBarn(
        IVoxelGridAccess grid,
        int xMin, int xMax,
        int zMin, int zMax,
        int groundY,
        byte buildingId)
    {
        int baseY = groundY + 1;
        int wallTopY = baseY + 26; // 3.25m main walls
        int midX = (xMin + xMax) / 2;

        // 1. Cut/Mossy Stone Foundation Plinth (baseY..baseY+2) + Wood Plank Barn Floor
        for (int vz = zMin; vz <= zMax; vz++)
        {
            for (int vx = xMin; vx <= xMax; vx++)
            {
                bool perim = vx <= xMin + 1 || vx >= xMax - 1 || vz <= zMin + 1 || vz >= zMax - 1;
                if (perim)
                {
                    for (int vy = baseY; vy <= baseY + 2; vy++)
                    {
                        bool southDoor = vz >= zMax - 1 && Math.Abs(vx - midX) <= 8;
                        if (southDoor && vy > baseY) continue;
                        VoxelMaterial fm = (Hash3(vx, vy, vz, 730) % 3 == 0) ? VoxelMaterial.MossyStone : VoxelMaterial.Stone;
                        grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(fm, 0, (byte)(90 + (Hash3(vx, vy, vz, 731) % 70)), buildingId));
                    }
                }
                else
                {
                    grid.SetVoxel(new VoxelCoord(vx, baseY, vz), VoxelCell.Create(VoxelMaterial.WoodPlank, 0, (byte)(120 + (vx & 31)), buildingId));
                }
            }
        }

        // 2. Classic Red Barn Walls (vibrant red-terracotta Brick cladding + Timber corner posts & hayloft window)
        for (int vy = baseY + 3; vy <= wallTopY; vy++)
        {
            for (int vz = zMin; vz <= zMax; vz++)
            {
                for (int vx = xMin; vx <= xMax; vx++)
                {
                    bool perim = vx <= xMin + 1 || vx >= xMax - 1 || vz <= zMin + 1 || vz >= zMax - 1;
                    if (!perim) continue;

                    // Open wide double barn doorway on camera-facing +Z facade!
                    if (vz >= zMax - 1 && Math.Abs(vx - midX) <= 8 && vy <= baseY + 18)
                        continue;

                    // Side windows along +X and -X walls
                    bool sideWin = (vx <= xMin + 1 || vx >= xMax - 1) && vy >= baseY + 9 && vy <= baseY + 17 &&
                                   ((vz >= zMin + 12 && vz <= zMin + 20) || (vz >= zMax - 20 && vz <= zMax - 12));
                    if (sideWin)
                    {
                        bool mullion = vy == baseY + 13 || vz == zMin + 16 || vz == zMax - 16;
                        VoxelMaterial wm = mullion ? VoxelMaterial.WoodBeam : VoxelMaterial.Glass;
                        grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(wm, 0, 110, buildingId));
                        continue;
                    }

                    bool cornerPost = (vx <= xMin + 2 || vx >= xMax - 2) && (vz <= zMin + 2 || vz >= zMax - 2);
                    bool trimBand = vy == wallTopY || vy == baseY + 19;
                    VoxelMaterial mat = (cornerPost || trimBand) ? VoxelMaterial.WoodBeam : VoxelMaterial.Brick;
                    byte cv = mat == VoxelMaterial.Brick ? (byte)(25 + ((vx / 4 + vy) * 29) % 55) : (byte)85;
                    grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(mat, 0, cv, buildingId));
                }
            }
        }

        // Interior timber loft posts + partial hayloft deck along the back half (zMin+2 .. zMin+24)
        int loftY = baseY + 17;
        int[] postX = [xMin + 14, xMax - 14];
        foreach (int px in postX)
        {
            FillBox(grid, px, baseY + 1, zMin + 22, px + 1, loftY, zMin + 23, VoxelMaterial.WoodBeam, 95, buildingId);
        }
        FillBox(grid, xMin + 2, loftY, zMin + 2, xMax - 2, loftY + 1, zMin + 24, VoxelMaterial.WoodPlank, 115, buildingId);

        // 3. Steep Classic Gambrel Barn Roof (runs ridge along Z, stepped shingle slopes + gable end walls + hayloft opening!)
        int halfW = (xMax - xMin) / 2;
        int ridgeSteps = 18;
        for (int step = 0; step <= ridgeSteps; step++)
        {
            // Gambrel profile: steep lower slope (0..9 -> 1x inset per 1.5y), shallower upper slope (10..18 -> 2x inset per 1y)
            int inset = step <= 9 ? step : (9 + (step - 9) * 2);
            int rx0 = xMin - 1 + inset;
            int rx1 = xMax + 1 - inset;
            if (rx0 > rx1) break;
            int ry = wallTopY + 1 + step;

            for (int vz = zMin - 1; vz <= zMax + 1; vz++)
            {
                // Roof eaves & slopes (2 voxels thick for crisp water-tight silhouettes)
                for (int t = 0; t < 2; t++)
                {
                    int lx = rx0 + t;
                    int rx = rx1 - t;
                    if (lx <= rx)
                    {
                        grid.SetVoxel(new VoxelCoord(lx, ry, vz), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, (byte)(80 + (vz & 31)), buildingId));
                        grid.SetVoxel(new VoxelCoord(rx, ry, vz), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, (byte)(80 + (vz & 31)), buildingId));
                    }
                }
                if (rx1 - rx0 <= 4)
                {
                    for (int vx = rx0; vx <= rx1; vx++)
                        grid.SetVoxel(new VoxelCoord(vx, ry, vz), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, 70, buildingId));
                }

                // Gable end walls at zMin & zMax + internal WoodBeam roof trusses every 12 voxels!
                bool isTrussPlane = (vz == zMin || vz == zMax) || ((vz - zMin) % 12 == 0 && vz > zMin + 4 && vz < zMax - 4);
                if (vz == zMin || vz == zMax)
                {
                    for (int vx = rx0 + 2; vx <= rx1 - 2; vx++)
                    {
                        bool hayLoftOpen = vz == zMax && Math.Abs(vx - midX) <= 5 && step >= 2 && step <= 10;
                        if (hayLoftOpen) continue;
                        grid.SetVoxel(new VoxelCoord(vx, ry, vz), VoxelCell.Create(VoxelMaterial.Brick, 0, (byte)(30 + ((vx + step) * 19) % 50), buildingId));
                    }
                }
                else if (isTrussPlane)
                {
                    // Timber rafter + collar tie supporting the wide gambrel barn roof
                    int lx = rx0 + 2;
                    int rx = rx1 - 2;
                    if (lx <= rx)
                    {
                        grid.SetVoxel(new VoxelCoord(lx, ry, vz), VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 92, buildingId));
                        grid.SetVoxel(new VoxelCoord(rx, ry, vz), VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 92, buildingId));
                        if (step == 0 || step == 9)
                        {
                            for (int vx = lx; vx <= rx; vx++)
                                grid.SetVoxel(new VoxelCoord(vx, ry, vz), VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 96, buildingId));
                        }
                    }
                }
            }
        }
    }

    private static void StampForestCabin(
        IVoxelGridAccess grid,
        int xMin, int xMax,
        int zMin, int zMax,
        int groundY,
        byte buildingId)
    {
        int baseY = groundY + 1;
        int wallTopY = baseY + 20;
        int midX = (xMin + xMax) / 2;

        // Stone foundation + cedar plank floor
        for (int vz = zMin; vz <= zMax; vz++)
        {
            for (int vx = xMin; vx <= xMax; vx++)
            {
                bool perim = vx <= xMin + 1 || vx >= xMax - 1 || vz <= zMin + 1 || vz >= zMax - 1;
                VoxelMaterial mat = perim ? VoxelMaterial.MossyStone : VoxelMaterial.WoodPlank;
                grid.SetVoxel(new VoxelCoord(vx, baseY, vz), VoxelCell.Create(mat, 0, (byte)(95 + (Hash3(vx, baseY, vz, 740) % 60)), buildingId));
                if (perim)
                    grid.SetVoxel(new VoxelCoord(vx, baseY + 1, vz), VoxelCell.Create(VoxelMaterial.Stone, 0, 105, buildingId));
            }
        }

        // Cedar WoodPlank walls + timber corner posts + front door & glass windows
        ushort glassUnit = grid.AllocateUnitId();
        for (int vy = baseY + 2; vy <= wallTopY; vy++)
        {
            for (int vz = zMin; vz <= zMax; vz++)
            {
                for (int vx = xMin; vx <= xMax; vx++)
                {
                    bool perim = vx <= xMin + 1 || vx >= xMax - 1 || vz <= zMin + 1 || vz >= zMax - 1;
                    if (!perim) continue;

                    // Front door (+Z)
                    if (vz >= zMax - 1 && Math.Abs(vx - midX) <= 4 && vy <= baseY + 14) continue;

                    // Windows (+Z flanking, +X, -X)
                    bool winZ = vz >= zMax - 1 && vy >= baseY + 7 && vy <= baseY + 14 &&
                                ((vx >= xMin + 7 && vx <= xMin + 15) || (vx >= xMax - 15 && vx <= xMax - 7));
                    bool winSide = (vx <= xMin + 1 || vx >= xMax - 1) && vy >= baseY + 7 && vy <= baseY + 14 &&
                                   vz >= zMin + 14 && vz <= zMax - 14;
                    if (winZ || winSide)
                    {
                        grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.Glass, glassUnit, 115, buildingId));
                        continue;
                    }

                    bool corner = (vx <= xMin + 2 || vx >= xMax - 2) && (vz <= zMin + 2 || vz >= zMax - 2);
                    VoxelMaterial mat = corner ? VoxelMaterial.WoodBeam : VoxelMaterial.WoodPlank;
                    byte cv = (byte)(65 + ((vy / 2) * 23 + (vx + vz) * 5) % 90);
                    grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(mat, 0, cv, buildingId));
                }
            }
        }

        // Front timber porch deck + 2 porch posts (+Z overhang)
        FillBox(grid, xMin + 2, baseY, zMax + 1, xMax - 2, baseY + 1, zMax + 10, VoxelMaterial.WoodPlank, 110, buildingId);
        FillBox(grid, xMin + 4, baseY + 2, zMax + 8, xMin + 5, wallTopY, zMax + 9, VoxelMaterial.WoodBeam, 90, buildingId);
        FillBox(grid, xMax - 5, baseY + 2, zMax + 8, xMax - 4, wallTopY, zMax + 9, VoxelMaterial.WoodBeam, 90, buildingId);
        FillBox(grid, xMin + 2, wallTopY, zMax + 1, xMax - 2, wallTopY, zMax + 10, VoxelMaterial.WoodBeam, 95, buildingId);

        // Timber ceiling joists spanning the cabin attic so gable roof rafters rest solidly
        for (int vx = xMin + 2; vx <= xMax - 2; vx += 10)
            FillBox(grid, vx, wallTopY, zMin + 2, vx + 1, wallTopY, zMax - 2, VoxelMaterial.WoodBeam, 92, buildingId);

        // Pitched Gable Shingle Roof (ridge along X) with internal WoodBeam rafters!
        int roofZMin = zMin - 2;
        int roofZMax = zMax + 11;
        int halfZ = (roofZMax - roofZMin) / 2;
        for (int step = 0; step <= halfZ; step++)
        {
            int rz0 = roofZMin + step;
            int rz1 = roofZMax - step;
            int ry = wallTopY + 1 + (step * 2) / 3;
            for (int vx = xMin - 2; vx <= xMax + 2; vx++)
            {
                bool isRafter = vx >= xMin + 2 && vx <= xMax - 2 && ((vx - xMin) % 10 == 0);
                grid.SetVoxel(new VoxelCoord(vx, ry, rz0), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, (byte)(70 + (vx & 31)), buildingId));
                grid.SetVoxel(new VoxelCoord(vx, ry, rz1), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, (byte)(70 + (vx & 31)), buildingId));
                if (rz0 + 1 <= rz1 - 1)
                {
                    VoxelMaterial underMat = isRafter ? VoxelMaterial.WoodBeam : VoxelMaterial.RoofShingle;
                    grid.SetVoxel(new VoxelCoord(vx, ry, rz0 + 1), VoxelCell.Create(underMat, 0, 86, buildingId));
                    grid.SetVoxel(new VoxelCoord(vx, ry, rz1 - 1), VoxelCell.Create(underMat, 0, 86, buildingId));
                }

                // Gable end triangles on xMin & xMax
                if ((vx == xMin || vx == xMax) && rz0 + 2 <= rz1 - 2)
                {
                    for (int vz = Math.Max(zMin, rz0 + 2); vz <= Math.Min(zMax, rz1 - 2); vz++)
                        grid.SetVoxel(new VoxelCoord(vx, ry, vz), VoxelCell.Create(VoxelMaterial.WoodPlank, 0, 95, buildingId));
                }
            }
        }

        // Mossy Stone Chimney rising flush up the -X wall
        FillBox(grid, xMin - 4, baseY, zMin + 14, xMin - 1, wallTopY + 24, zMin + 21, VoxelMaterial.MossyStone, 105, buildingId);
    }

    private static void StampLookoutWatchtower(
        IVoxelGridAccess grid,
        int xMin, int xMax,
        int zMin, int zMax,
        int groundY,
        byte buildingId)
    {
        int baseY = groundY + 1;
        int deckY = baseY + 30; // 3.75m elevated timber platform!
        int roofY = deckY + 18;

        // 4 sturdy 3x3 Timber Legs on Stone Footings
        int[] lx = [xMin, xMax - 2];
        int[] lz = [zMin, zMax - 2];
        for (int ix = 0; ix < 2; ix++)
        {
            for (int iz = 0; iz < 2; iz++)
            {
                FillBox(grid, lx[ix], baseY, lz[iz], lx[ix] + 2, baseY + 2, lz[iz] + 2, VoxelMaterial.MossyStone, 100, buildingId);
                FillBox(grid, lx[ix], baseY + 3, lz[iz], lx[ix] + 2, deckY - 1, lz[iz] + 2, VoxelMaterial.WoodBeam, 95, buildingId);
            }
        }

        // Horizontal Cross-Girders & Diagonal Timber X-Bracing halfway up!
        int midY = baseY + 15;
        FillBox(grid, xMin, midY, zMin, xMax, midY + 1, zMin + 1, VoxelMaterial.WoodBeam, 105, buildingId);
        FillBox(grid, xMin, midY, zMax - 1, xMax, midY + 1, zMax, VoxelMaterial.WoodBeam, 105, buildingId);
        FillBox(grid, xMin, midY, zMin, xMin + 1, midY + 1, zMax, VoxelMaterial.WoodBeam, 105, buildingId);
        FillBox(grid, xMax - 1, midY, zMin, xMax, midY + 1, zMax, VoxelMaterial.WoodBeam, 105, buildingId);

        int span = xMax - xMin;
        for (int s = 0; s <= span; s++)
        {
            int byA = baseY + 4 + (s * 24) / Math.Max(1, span);
            int byB = deckY - 2 - (s * 24) / Math.Max(1, span);
            for (int oy = 0; oy <= 1; oy++)
            {
                grid.SetVoxel(new VoxelCoord(xMin + s, byA + oy, zMax), VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 115, buildingId));
                grid.SetVoxel(new VoxelCoord(xMin + s, Math.Max(baseY + 3, byB - oy), zMax), VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 115, buildingId));
                grid.SetVoxel(new VoxelCoord(xMax, byA + oy, zMin + s), VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 115, buildingId));
                grid.SetVoxel(new VoxelCoord(xMax, Math.Max(baseY + 3, byB - oy), zMin + s), VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 115, buildingId));
            }
        }

        // Elevated Observation Platform Deck (extends 2 voxels outward past legs)
        FillBox(grid, xMin - 2, deckY, zMin - 2, xMax + 2, deckY + 1, zMax + 2, VoxelMaterial.WoodPlank, 100, buildingId);

        // Cabin corner posts, waist-high timber walls, panoramic wrap-around Glass lookout windows, and pyramid roof!
        ushort glassUnit = grid.AllocateUnitId();
        for (int vy = deckY + 2; vy <= roofY; vy++)
        {
            for (int vz = zMin; vz <= zMax; vz++)
            {
                for (int vx = xMin; vx <= xMax; vx++)
                {
                    bool perim = vx == xMin || vx == xMax || vz == zMin || vz == zMax;
                    if (!perim) continue;

                    bool corner = (vx <= xMin + 1 || vx >= xMax - 1) && (vz <= zMin + 1 || vz >= zMax - 1);
                    if (corner || vy <= deckY + 6 || vy >= roofY - 1)
                    {
                        VoxelMaterial m = corner ? VoxelMaterial.WoodBeam : VoxelMaterial.WoodPlank;
                        grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(m, 0, 95, buildingId));
                    }
                    else
                    {
                        grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.Glass, glassUnit, 110, buildingId));
                    }
                }
            }
        }

        // Solid ceiling beam ring connecting roof eaves directly onto the cabin top walls
        FillBox(grid, xMin - 2, roofY, zMin - 2, xMax + 2, roofY, zMax + 2, VoxelMaterial.WoodBeam, 92, buildingId);

        // Pyramidal overhanging roof (2-voxel overlapping stepped rings -> 100% 6-neighbor face-connected!)
        for (int step = 0; step <= 14; step++)
        {
            int rx0 = xMin - 2 + step;
            int rx1 = xMax + 2 - step;
            int rz0 = zMin - 2 + step;
            int rz1 = zMax + 2 - step;
            if (rx0 > rx1 || rz0 > rz1) break;
            int ry = roofY + 1 + step / 2;
            for (int vx = rx0; vx <= rx1; vx++)
            {
                for (int t = 0; t <= 1 && rz0 + t <= rz1; t++)
                {
                    grid.SetVoxel(new VoxelCoord(vx, ry, rz0 + t), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, 82, buildingId));
                    grid.SetVoxel(new VoxelCoord(vx, ry, rz1 - t), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, 82, buildingId));
                }
            }
            for (int vz = rz0 + 1; vz < rz1; vz++)
            {
                for (int t = 0; t <= 1 && rx0 + t <= rx1; t++)
                {
                    grid.SetVoxel(new VoxelCoord(rx0 + t, ry, vz), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, 82, buildingId));
                    grid.SetVoxel(new VoxelCoord(rx1 - t, ry, vz), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, 82, buildingId));
                }
            }
        }
    }

    private static void StampStoneArchFootbridge(
        IVoxelGridAccess grid,
        int xMin, int xMax,
        int zMin, int zMax,
        Func<int, int, int> sampleGroundY,
        byte buildingId)
    {
        float midX = (xMin + xMax) * 0.5f;
        float halfSpan = MathF.Max(1f, (xMax - xMin) * 0.5f);

        for (int vx = xMin; vx <= xMax; vx++)
        {
            float norm = (vx - midX) / halfSpan; // -1 .. +1
            int archRise = (int)MathF.Round((1.0f - norm * norm) * 4.2f);
            int deckY = 5 + archRise;
            int underArchY = 2 + Math.Max(0, archRise - 1);

            for (int vz = zMin; vz <= zMax; vz++)
            {
                int gy = sampleGroundY(vx, vz);
                bool isParapet = vz == zMin || vz == zMax;
                bool isAbutment = MathF.Abs(norm) > 0.68f;

                int yStart = isAbutment ? gy : Math.Max(gy, underArchY);
                int yEnd = isParapet ? deckY + 4 : deckY;

                for (int vy = yStart; vy <= yEnd; vy++)
                {
                    uint h = Hash3(vx, vy, vz, 760);
                    VoxelMaterial mat = (h % 2 == 0) ? VoxelMaterial.MossyStone : VoxelMaterial.Stone;
                    grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(mat, 0, (byte)(85 + (h % 80)), buildingId));
                }
            }
        }
    }

    private static void StampMossyWell(IVoxelGridAccess grid, int cx, int cz, int groundY, byte buildingId)
    {
        int baseY = groundY + 1;
        // Circular mossy stone well wall (radius 5 voxels)
        for (int vy = baseY; vy <= baseY + 6; vy++)
        {
            for (int dz = -5; dz <= 5; dz++)
            {
                for (int dx = -5; dx <= 5; dx++)
                {
                    float d = MathF.Sqrt(dx * dx + dz * dz);
                    if (d < 3.4f || d > 5.2f) continue;
                    VoxelMaterial m = (Hash3(cx + dx, vy, cz + dz, 770) % 2 == 0) ? VoxelMaterial.MossyStone : VoxelMaterial.Stone;
                    grid.SetVoxel(new VoxelCoord(cx + dx, vy, cz + dz), VoxelCell.Create(m, 0, 105, buildingId));
                }
            }
        }
        // Two timber roof posts + horizontal tie-beam + face-connected pitched shingle canopy
        FillBox(grid, cx - 4, baseY + 7, cz, cx - 4, baseY + 15, cz, VoxelMaterial.WoodBeam, 95, buildingId);
        FillBox(grid, cx + 4, baseY + 7, cz, cx + 4, baseY + 15, cz, VoxelMaterial.WoodBeam, 95, buildingId);
        FillBox(grid, cx - 5, baseY + 15, cz - 4, cx + 5, baseY + 15, cz + 4, VoxelMaterial.WoodBeam, 92, buildingId);
        for (int step = 0; step <= 4; step++)
        {
            int ry = baseY + 16 + step;
            int zA = cz - 4 + step;
            int zB = cz + 4 - step;
            for (int dx = -6; dx <= 6; dx++)
            {
                grid.SetVoxel(new VoxelCoord(cx + dx, ry, zA), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, 80, buildingId));
                grid.SetVoxel(new VoxelCoord(cx + dx, ry, zB), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, 80, buildingId));
                if (zA + 1 <= zB)
                {
                    grid.SetVoxel(new VoxelCoord(cx + dx, ry, zA + 1), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, 86, buildingId));
                    grid.SetVoxel(new VoxelCoord(cx + dx, ry, zB - 1), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, 86, buildingId));
                }
            }
        }
    }

    private static void StampSplitRailFence(
        IVoxelGridAccess grid,
        int x0, int z0, int x1, int z1,
        Func<int, int, int> sampleGroundY,
        byte buildingId)
    {
        int dx = Math.Sign(x1 - x0);
        int dz = Math.Sign(z1 - z0);
        int steps = Math.Max(Math.Abs(x1 - x0), Math.Abs(z1 - z0));

        for (int i = 0; i <= steps; i++)
        {
            int vx = x0 + dx * i;
            int vz = z0 + dz * i;
            int gy = sampleGroundY(vx, vz);

            bool isPost = (i % 10 == 0) || i == steps;
            if (isPost)
            {
                for (int vy = gy + 1; vy <= gy + 7; vy++)
                    grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.WoodBeam, 0, 98, buildingId));
            }
            else
            {
                // Two horizontal split rails at +3 and +6 above terrain
                grid.SetVoxel(new VoxelCoord(vx, gy + 3, vz), VoxelCell.Create(VoxelMaterial.WoodPlank, 0, 112, buildingId));
                grid.SetVoxel(new VoxelCoord(vx, gy + 6, vz), VoxelCell.Create(VoxelMaterial.WoodPlank, 0, 112, buildingId));
            }
        }
    }

    private static void StampBoulder(
        IVoxelGridAccess grid,
        int cx, int cz, int groundY,
        int radX, int radY, int radZ,
        byte buildingId)
    {
        for (int dy = 0; dy <= radY; dy++)
        {
            for (int dz = -radZ; dz <= radZ; dz++)
            {
                for (int dx = -radX; dx <= radX; dx++)
                {
                    float nx = dx / (float)Math.Max(1, radX);
                    float ny = dy / (float)Math.Max(1, radY);
                    float nz = dz / (float)Math.Max(1, radZ);
                    uint h = Hash3(cx + dx, groundY + dy, cz + dz, 780);
                    float jitter = ((h & 15) / 15.0f - 0.5f) * 0.22f;
                    if (nx * nx + ny * ny + nz * nz <= 1.0f + jitter)
                    {
                        VoxelMaterial m = (dy >= radY - 1 || h % 3 == 0) ? VoxelMaterial.MossyStone : VoxelMaterial.Stone;
                        grid.SetVoxel(new VoxelCoord(cx + dx, groundY + dy, cz + dz), VoxelCell.Create(m, 0, (byte)(80 + (h % 80)), buildingId));
                    }
                }
            }
        }
    }

    private static void StampFirewoodStack(IVoxelGridAccess grid, int cx, int cz, int groundY, byte buildingId)
    {
        int baseY = groundY + 1;
        for (int row = 0; row < 4; row++)
        {
            int halfW = 5 - row;
            for (int dx = -halfW; dx <= halfW; dx++)
            {
                for (int dz = -2; dz <= 2; dz++)
                {
                    grid.SetVoxel(new VoxelCoord(cx + dx, baseY + row, cz + dz),
                        VoxelCell.Create(VoxelMaterial.TreeBark, 0, (byte)(75 + ((dx + row) * 23) % 90), buildingId));
                }
            }
        }
    }

    // =========================================================================
    // Glass Skyscraper & Stone Castle Helpers
    // =========================================================================

    private static void StampGlassPavilion(
        IVoxelGridAccess grid,
        int xMin, int xMax,
        int zMin, int zMax,
        int baseY,
        byte buildingId)
    {
        int topY = baseY + 34;
        int midY = baseY + 17;

        // 4 steel corner columns
        int[] cx = [xMin, xMax - 2];
        int[] cz = [zMin, zMax - 2];
        foreach (int x in cx)
            foreach (int z in cz)
                FillBox(grid, x, 0, z, x + 2, topY, z + 2, VoxelMaterial.StructuralSteel, 90, buildingId);

        // Mid floor & roof slabs
        FillBox(grid, xMin, midY, zMin, xMax, midY + 1, zMax, VoxelMaterial.Concrete, 108, buildingId);
        FillBox(grid, xMin, topY, zMin, xMax, topY + 1, zMax, VoxelMaterial.Concrete, 108, buildingId);

        // Full wrap-around connected glass facade with slender steel mullions
        ushort gUnit = grid.AllocateUnitId();
        for (int vy = baseY; vy < topY; vy++)
        {
            if (vy == midY || vy == midY + 1) continue;
            for (int vx = xMin + 3; vx <= xMax - 3; vx++)
            {
                int midX = (xMin + xMax) / 2;
                bool inDoorX = vx >= midX - 4 && vx <= midX + 4;
                bool door = vy <= baseY + 12 && inDoorX;
                bool doorHeader = vy == baseY + 13 && inDoorX;
                bool mullion = ((vx - xMin) % 8 == 0) || vx == midX - 5 || vx == midX + 5;
                VoxelMaterial fm = (mullion || doorHeader) ? VoxelMaterial.StructuralSteel : VoxelMaterial.Glass;
                if (!door)
                    grid.SetVoxel(new VoxelCoord(vx, vy, zMax), VoxelCell.Create(fm, fm == VoxelMaterial.Glass ? gUnit : (ushort)0, 110, buildingId));
                VoxelMaterial backMat = mullion ? VoxelMaterial.StructuralSteel : VoxelMaterial.Glass;
                grid.SetVoxel(new VoxelCoord(vx, vy, zMin), VoxelCell.Create(backMat, backMat == VoxelMaterial.Glass ? gUnit : (ushort)0, 110, buildingId));
            }
            for (int vz = zMin + 3; vz <= zMax - 3; vz++)
            {
                bool mullion = ((vz - zMin) % 10 == 0);
                VoxelMaterial fm = mullion ? VoxelMaterial.StructuralSteel : VoxelMaterial.Glass;
                grid.SetVoxel(new VoxelCoord(xMin, vy, vz), VoxelCell.Create(fm, fm == VoxelMaterial.Glass ? gUnit : (ushort)0, 110, buildingId));
                grid.SetVoxel(new VoxelCoord(xMax, vy, vz), VoxelCell.Create(fm, fm == VoxelMaterial.Glass ? gUnit : (ushort)0, 110, buildingId));
            }
        }
    }

    private static void StampCastleTower(
        IVoxelGridAccess grid,
        int cx, int cz,
        int halfSpan,
        int baseY,
        int height,
        byte buildingId)
    {
        int x0 = cx - halfSpan, x1 = cx + halfSpan;
        int z0 = cz - halfSpan, z1 = cz + halfSpan;
        int topY = baseY + height;

        // Thick 3-voxel ashlar stone/mossy-stone tower shell + internal timber floors
        for (int vy = baseY; vy <= topY; vy++)
        {
            for (int vz = z0; vz <= z1; vz++)
            {
                for (int vx = x0; vx <= x1; vx++)
                {
                    bool wall = vx <= x0 + 2 || vx >= x1 - 2 || vz <= z0 + 2 || vz >= z1 - 2;
                    if (wall)
                    {
                        // Tall narrow arrow slits on mid & upper stories
                        bool arrowSlit = ((vy >= baseY + 14 && vy <= baseY + 23) || (vy >= baseY + 34 && vy <= baseY + 43)) &&
                                         (Math.Abs(vx - cx) <= 1 || Math.Abs(vz - cz) <= 1);
                        if (arrowSlit) continue;

                        uint h = Hash3(vx / 3, vy / 2, vz / 3, 830);
                        VoxelMaterial m = (vy < baseY + 16 && h % 2 == 0) || (h % 4 == 0) ? VoxelMaterial.MossyStone : VoxelMaterial.Stone;
                        grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(m, 0, (byte)(80 + (h % 90)), buildingId));
                    }
                    else if (vy == baseY + 18 || vy == baseY + 36 || vy == topY)
                    {
                        VoxelMaterial fm = vy == topY ? VoxelMaterial.Stone : VoxelMaterial.WoodPlank;
                        grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(fm, 0, 105, buildingId));
                    }
                }
            }
        }

        // Protruding Crenelated Battlements (merlons & embrasures) around tower crown!
        int bx0 = x0 - 1, bx1 = x1 + 1;
        int bz0 = z0 - 1, bz1 = z1 + 1;
        for (int vy = topY - 1; vy <= topY + 6; vy++)
        {
            bool merlonBand = vy >= topY + 3;
            for (int vx = bx0; vx <= bx1; vx++)
            {
                bool gap = merlonBand && (((vx - bx0) / 4) % 2 == 1);
                if (!gap)
                {
                    grid.SetVoxel(new VoxelCoord(vx, vy, bz0), VoxelCell.Create(VoxelMaterial.Stone, 0, 96, buildingId));
                    grid.SetVoxel(new VoxelCoord(vx, vy, bz1), VoxelCell.Create(VoxelMaterial.Stone, 0, 96, buildingId));
                }
            }
            for (int vz = bz0 + 1; vz < bz1; vz++)
            {
                bool gap = merlonBand && (((vz - bz0) / 4) % 2 == 1);
                if (!gap)
                {
                    grid.SetVoxel(new VoxelCoord(bx0, vy, vz), VoxelCell.Create(VoxelMaterial.Stone, 0, 96, buildingId));
                    grid.SetVoxel(new VoxelCoord(bx1, vy, vz), VoxelCell.Create(VoxelMaterial.Stone, 0, 96, buildingId));
                }
            }
        }
    }

    private static void StampCastleCurtainWall(
        IVoxelGridAccess grid,
        bool alongX,
        int fixedCoord,
        int aMin, int aMax,
        int baseY,
        int wallHeight,
        bool hasGateOpening,
        byte buildingId)
    {
        int topY = baseY + wallHeight;

        for (int vy = baseY; vy <= topY + 5; vy++)
        {
            bool parapet = vy > topY;
            bool merlonBand = vy >= topY + 3;

            for (int a = aMin; a <= aMax; a++)
            {
                if (hasGateOpening && Math.Abs(a) <= 13 && vy <= baseY + 21)
                    continue;

                for (int t = -2; t <= 2; t++)
                {
                    // Outer parapet only on the exterior face (t == +-2)
                    if (parapet)
                    {
                        bool outerFace = fixedCoord >= 0 ? (t == 2) : (t == -2);
                        if (!outerFace) continue;
                        if (merlonBand && (((a - aMin) / 4) % 2 == 1)) continue;
                    }

                    int vx = alongX ? a : fixedCoord + t;
                    int vz = alongX ? fixedCoord + t : a;
                    uint h = Hash3(vx / 3, vy / 2, vz / 3, 845);
                    VoxelMaterial m = (vy < baseY + 12 && h % 2 == 0) || (h % 5 == 0) ? VoxelMaterial.MossyStone : VoxelMaterial.Stone;
                    grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(m, 0, (byte)(85 + (h % 85)), buildingId));
                }
            }
        }
    }

    private static void StampCastleGatehouse(IVoxelGridAccess grid, int baseY, int wallZ, byte buildingId)
    {
        // Twin flanking gatehouse barbican piers + arched lintel + iron portcullis + timber drawbridge!
        FillBox(grid, -20, baseY, wallZ - 4, -14, baseY + 42, wallZ + 5, VoxelMaterial.MossyStone, 95, buildingId);
        FillBox(grid,  14, baseY, wallZ - 4,  20, baseY + 42, wallZ + 5, VoxelMaterial.MossyStone, 95, buildingId);
        FillBox(grid, -20, baseY + 22, wallZ - 4, 20, baseY + 42, wallZ + 5, VoxelMaterial.Stone, 102, buildingId);

        // Raised iron portcullis bars across top half of gateway
        for (int vx = -12; vx <= 12; vx += 4)
            FillBox(grid, vx, baseY + 13, wallZ + 1, vx, baseY + 21, wallZ + 1, VoxelMaterial.StructuralSteel, 80, buildingId);
        FillBox(grid, -13, baseY + 15, wallZ + 1, 13, baseY + 15, wallZ + 1, VoxelMaterial.StructuralSteel, 80, buildingId);
        FillBox(grid, -13, baseY + 19, wallZ + 1, 13, baseY + 19, wallZ + 1, VoxelMaterial.StructuralSteel, 80, buildingId);

        // Timber Drawbridge extending cleanly out onto the approach road
        FillBox(grid, -12, baseY, wallZ - 2, 12, baseY + 1, wallZ + 22, VoxelMaterial.WoodPlank, 108, buildingId);
        FillBox(grid, -13, baseY, wallZ - 2, -13, baseY + 2, wallZ + 22, VoxelMaterial.WoodBeam, 90, buildingId);
        FillBox(grid,  13, baseY, wallZ - 2,  13, baseY + 2, wallZ + 22, VoxelMaterial.WoodBeam, 90, buildingId);
    }

    private static void StampCastleKeep(
        IVoxelGridAccess grid,
        int xMin, int xMax,
        int zMin, int zMax,
        int baseY,
        byte buildingId)
    {
        int topY = baseY + 60; // 7.5m tall central fortress keep!
        int midX = (xMin + xMax) / 2;
        ushort glassUnit = grid.AllocateUnitId();

        for (int vy = baseY; vy <= topY; vy++)
        {
            for (int vz = zMin; vz <= zMax; vz++)
            {
                for (int vx = xMin; vx <= xMax; vx++)
                {
                    bool wall = vx <= xMin + 2 || vx >= xMax - 2 || vz <= zMin + 2 || vz >= zMax - 2;
                    if (wall)
                    {
                        // Arched main keep doorway (+Z)
                        if (vz >= zMax - 2 && Math.Abs(vx - midX) <= 5 && vy <= baseY + 14) continue;

                        // Tall lancet stained/clear glass windows on stories 2 & 3
                        bool lancet = ((vy >= baseY + 22 && vy <= baseY + 34) || (vy >= baseY + 42 && vy <= baseY + 52)) &&
                                      ((vz >= zMax - 2 || vz <= zMin + 2) && (Math.Abs(vx - (xMin + 13)) <= 2 || Math.Abs(vx - (xMax - 13)) <= 2) ||
                                       (vx >= xMax - 2 || vx <= xMin + 2) && (Math.Abs(vz - (zMin + 14)) <= 2 || Math.Abs(vz - (zMax - 14)) <= 2));
                        if (lancet)
                        {
                            grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.Glass, glassUnit, 115, buildingId));
                            continue;
                        }

                        uint h = Hash3(vx / 3, vy / 2, vz / 3, 860);
                        VoxelMaterial m = (vy < baseY + 14 && h % 2 == 0) || (h % 4 == 0) ? VoxelMaterial.MossyStone : VoxelMaterial.Stone;
                        grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(m, 0, (byte)(82 + (h % 88)), buildingId));
                    }
                    else if (vy == baseY + 18 || vy == baseY + 38 || vy == topY)
                    {
                        VoxelMaterial fm = vy == topY ? VoxelMaterial.Stone : VoxelMaterial.WoodPlank;
                        grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(fm, 0, 108, buildingId));
                    }
                }
            }
        }

        // Keep battlements + pitched central slate roof inside battlements
        for (int vy = topY + 1; vy <= topY + 6; vy++)
        {
            bool merlon = vy >= topY + 3;
            for (int vx = xMin; vx <= xMax; vx++)
            {
                if (!merlon || ((vx - xMin) / 4) % 2 == 0)
                {
                    grid.SetVoxel(new VoxelCoord(vx, vy, zMin), VoxelCell.Create(VoxelMaterial.Stone, 0, 95, buildingId));
                    grid.SetVoxel(new VoxelCoord(vx, vy, zMax), VoxelCell.Create(VoxelMaterial.Stone, 0, 95, buildingId));
                }
            }
            for (int vz = zMin + 1; vz < zMax; vz++)
            {
                if (!merlon || ((vz - zMin) / 4) % 2 == 0)
                {
                    grid.SetVoxel(new VoxelCoord(xMin, vy, vz), VoxelCell.Create(VoxelMaterial.Stone, 0, 95, buildingId));
                    grid.SetVoxel(new VoxelCoord(xMax, vy, vz), VoxelCell.Create(VoxelMaterial.Stone, 0, 95, buildingId));
                }
            }
        }
    }

    private static void StampCourtyardStables(
        IVoxelGridAccess grid,
        int xMin, int xMax,
        int zMin, int zMax,
        int baseY,
        byte buildingId)
    {
        int topY = baseY + 16;
        // Back wall rises to full lean-to ridge height (topY + 6); side walls taper flush under the sloped roof!
        int width = xMax - xMin;
        FillBox(grid, xMin, baseY, zMin, xMin + 1, topY + 6, zMax, VoxelMaterial.WoodPlank, 100, buildingId);
        for (int dx = 0; dx <= width; dx++)
        {
            int wallH = topY + 6 - (dx * 6) / Math.Max(1, width);
            FillBox(grid, xMin + dx, baseY, zMin, xMin + dx, wallH, zMin + 1, VoxelMaterial.WoodPlank, 100, buildingId);
            FillBox(grid, xMin + dx, baseY, zMax - 1, xMin + dx, wallH, zMax, VoxelMaterial.WoodPlank, 100, buildingId);
        }

        // Timber stall posts along +X opening + front header beam
        for (int vz = zMin; vz <= zMax; vz += 12)
            FillBox(grid, xMax - 1, baseY, Math.Min(vz, zMax - 1), xMax, topY, Math.Min(vz + 1, zMax), VoxelMaterial.WoodBeam, 90, buildingId);
        FillBox(grid, xMax - 1, topY, zMin, xMax, topY, zMax, VoxelMaterial.WoodBeam, 92, buildingId);

        // Sloped lean-to shingle roof (2 voxels thick so every stepped course shares a face -> 0 floating!)
        for (int dx = 0; dx <= width + 2; dx++)
        {
            int ry = topY + 7 - (dx * 6) / Math.Max(1, width + 2);
            for (int vz = zMin - 1; vz <= zMax + 1; vz++)
            {
                bool isRafter = (vz == zMin || vz == zMax || (vz - zMin) % 12 == 0);
                grid.SetVoxel(new VoxelCoord(xMin + dx, ry, vz), VoxelCell.Create(VoxelMaterial.RoofShingle, 0, 84, buildingId));
                grid.SetVoxel(new VoxelCoord(xMin + dx, ry - 1, vz), VoxelCell.Create(isRafter ? VoxelMaterial.WoodBeam : VoxelMaterial.RoofShingle, 0, 88, buildingId));
            }
        }
    }

    // =========================================================================
    // Low-Level Deterministic Primitives
    // =========================================================================

    private static void FillBox(
        IVoxelGridAccess grid,
        int x0, int y0, int z0,
        int x1, int y1, int z1,
        VoxelMaterial mat,
        byte baseColorVar,
        byte buildingId)
    {
        for (int vz = z0; vz <= z1; vz++)
            for (int vy = y0; vy <= y1; vy++)
                for (int vx = x0; vx <= x1; vx++)
                {
                    byte cv = (byte)Math.Clamp(baseColorVar + (int)(Hash3(vx, vy, vz, 901) % 36) - 18, 10, 245);
                    grid.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(mat, 0, cv, buildingId));
                }
    }

    private static uint Hash3(int x, int y, int z, int salt)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393 + y * 668265263 + z * 2147483647 + salt * 1274126177);
            h = (h ^ (h >> 13)) * 1274126177u;
            return h ^ (h >> 16);
        }
    }
}
