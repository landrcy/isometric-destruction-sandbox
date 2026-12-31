using System;
using System.Collections.Generic;
using System.Numerics;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Pure-C# builder for 100% breakable, reference-replicated micro-voxel vehicles (0.125 m/voxel):
///   1. Red 4-Door Sport Sedan ("sedan") — 4.50m × 2.00m × 1.50m
///   2. Blue Crew-Cab Pickup Truck ("pickup") — 5.50m × 2.00m × 1.875m
///   3. White &amp; Red Chrome Fuel Tanker Semi-Truck ("tanker") — 11.00m × 2.25m × 3.00m
///
/// Every wheel is built with true 45-degree diagonal bevel wedges (VoxelMaterial.RubberTire with
/// ColorVar codes 241..244 for Z-axle wheels and 245..248 for X-axle wheels), meshed into crisp
/// 3D triangular prisms by VoxelGreedyMesher on BOTH static vehicles and detached tumbling wheels.
/// Every vehicle is strictly 6-neighbor grounded to groundY with zero floating voxels.
/// </summary>
public static class VoxelVehicleBuilder
{
    public readonly struct VehicleStampResult
    {
        public int VoxelsPlaced { get; init; }
        public Vector3[] EmbeddedFuelCoreWorldPositions { get; init; }
    }

    /// <summary>
    /// Stamps a reference-replicated voxel vehicle centered horizontally at <paramref name="centerWorld"/>,
    /// resting cleanly on top of voxel row <paramref name="groundVoxelY"/> (default 0 -> tires rest at vy = 1,
    /// or sits on top of elevated terrain voxel row).
    /// </summary>
    public static VehicleStampResult StampVehicle(
        VoxelWorldCore world,
        string vehicleKind,
        Vector3 centerWorld,
        float yawDeg,
        ushort buildingId = 900,
        bool recordMutation = false,
        float simTime = 0f)
    {
        int originVx = (int)MathF.Round(centerWorld.X * VoxelConstants.InvVoxelSize);
        int originVz = (int)MathF.Round(centerWorld.Z * VoxelConstants.InvVoxelSize);
        int groundVy = Math.Max(0, (int)MathF.Floor(centerWorld.Y * VoxelConstants.InvVoxelSize));

        // Snap to top of solid ground at center if terrain has grass/dirt height > 0
        int topSolidY = FindSurfaceVoxelY(world, originVx, originVz, groundVy);
        int baseVy = topSolidY + 1;

        int rotSteps = ((int)MathF.Round(yawDeg / 90f) % 4 + 4) % 4;
        string kind = (vehicleKind ?? "sedan").Trim().ToLowerInvariant();

        return kind switch
        {
            "pickup" or "vehicle_pickup" or "truck" => StampBluePickup(world, originVx, baseVy, originVz, rotSteps, buildingId, recordMutation, simTime),
            "tanker" or "fuel_tanker" or "vehicle_tanker" or "semi" => StampFuelTanker(world, originVx, baseVy, originVz, rotSteps, buildingId, recordMutation, simTime),
            _ => StampRedSedan(world, originVx, baseVy, originVz, rotSteps, buildingId, recordMutation, simTime)
        };
    }

    private static int FindSurfaceVoxelY(VoxelWorldCore world, int vx, int vz, int hintVy)
    {
        // Scan downward from hintVy + 4 down to 0 to find ground slab / terrain top
        for (int y = Math.Min(VoxelConstants.MaxVoxelY - 2, hintVy + 3); y >= 0; y--)
        {
            if (world.GetVoxel(new VoxelCoord(vx, y, vz)).IsSolid)
            {
                // Avoid stacking onto tall roofs when hintVy was 0
                if (y <= hintVy + 3)
                    return y;
            }
        }
        return -1; // y = 0 directly on baseplate
    }

    // =========================================================================
    // Coordinate Transform + 45° Diagonal Wedge Wheel Stamp Helper
    // =========================================================================

    private static VoxelCoord TransformLocal(int originVx, int baseVy, int originVz, int rotSteps, int lx, int ly, int lz)
    {
        return rotSteps switch
        {
            1 => new VoxelCoord(originVx - lz, baseVy + ly, originVz + lx),
            2 => new VoxelCoord(originVx - lx, baseVy + ly, originVz - lz),
            3 => new VoxelCoord(originVx + lz, baseVy + ly, originVz - lx),
            _ => new VoxelCoord(originVx + lx, baseVy + ly, originVz + lz)
        };
    }

    private static Vector3 TransformLocalWorld(int originVx, int baseVy, int originVz, int rotSteps, float lx, float ly, float lz)
    {
        float wx = rotSteps switch
        {
            1 => originVx - lz,
            2 => originVx - lx,
            3 => originVx + lz,
            _ => originVx + lx
        };
        float wz = rotSteps switch
        {
            1 => originVz + lx,
            2 => originVz - lz,
            3 => originVz - lx,
            _ => originVz + lz
        };
        return new Vector3(
            (wx + 0.5f) * VoxelConstants.VoxelSize,
            (baseVy + ly + 0.5f) * VoxelConstants.VoxelSize,
            (wz + 0.5f) * VoxelConstants.VoxelSize);
    }

    /// <summary>
    /// Maps a wheel corner bevel in local car coordinates (car facing +X, wheel disc in XY plane)
    /// into the correct world-space 45° diagonal wedge code (241..244 for Z-axle, 245..248 for X-axle)
    /// after applying the 90° yaw rotation <paramref name="rotSteps"/>.
    /// </summary>
    private static byte MapTireWedgeCode(int rotSteps, int localDx, int localDy)
    {
        // Local +X -> world vector:
        // rot 0: (+X, 0) -> worldDx = +localDx (Z-axle: 241..244)
        // rot 2: (-X, 0) -> worldDx = -localDx (Z-axle: 241..244)
        // rot 1: (0, +Z) -> worldDz = +localDx (X-axle: 245..248)
        // rot 3: (0, -Z) -> worldDz = -localDx (X-axle: 245..248)
        bool top = localDy > 0;
        if (rotSteps == 0 || rotSteps == 2)
        {
            bool posX = rotSteps == 0 ? (localDx > 0) : (localDx < 0);
            if (top) return posX ? (byte)241 : (byte)242;
            return posX ? (byte)243 : (byte)244;
        }
        else
        {
            bool posZ = rotSteps == 1 ? (localDx > 0) : (localDx < 0);
            if (top) return posZ ? (byte)245 : (byte)246;
            return posZ ? (byte)247 : (byte)248;
        }
    }

    private static int SetV(
        VoxelWorldCore world,
        int ox, int by, int oz, int rot,
        int lx, int ly, int lz,
        VoxelMaterial mat,
        byte colorVar,
        ushort buildingId,
        ushort unitId,
        bool recordMutation,
        float simTime)
    {
        VoxelCoord c = TransformLocal(ox, by, oz, rot, lx, ly, lz);
        if (c.X < VoxelConstants.MinVoxelX || c.X > VoxelConstants.MaxVoxelX ||
            c.Y < VoxelConstants.MinVoxelY || c.Y > VoxelConstants.MaxVoxelY ||
            c.Z < VoxelConstants.MinVoxelZ || c.Z > VoxelConstants.MaxVoxelZ)
        {
            return 0;
        }
        VoxelCell cell = VoxelCell.Create(mat, unitId, colorVar, (byte)(buildingId & 0xFF));
        world.SetVoxel(c, cell, recordMutation, simTime);
        return 1;
    }

    private static void ClearV(
        VoxelWorldCore world,
        int ox, int by, int oz, int rot,
        int lx, int ly, int lz,
        bool recordMutation,
        float simTime)
    {
        VoxelCoord c = TransformLocal(ox, by, oz, rot, lx, ly, lz);
        if (c.X < VoxelConstants.MinVoxelX || c.X > VoxelConstants.MaxVoxelX ||
            c.Y < VoxelConstants.MinVoxelY || c.Y > VoxelConstants.MaxVoxelY ||
            c.Z < VoxelConstants.MinVoxelZ || c.Z > VoxelConstants.MaxVoxelZ)
        {
            return;
        }
        world.SetVoxel(c, VoxelCell.Air, recordMutation, simTime);
    }

    /// <summary>
    /// Stamps a crisp 5×5 octagonal wheel with 45° diagonal bevel wedges on all 4 corners
    /// and a recessed bright silver multi-spoke alloy rim in the center!
    /// Grounded cleanly at ly = 0 (resting directly on baseVy).
    /// </summary>
    private static int StampOctagonalWheel5(
        VoxelWorldCore world,
        int ox, int by, int oz, int rot,
        int centerLx, int zMin, int zMax,
        ushort buildingId, bool recordMutation, float simTime)
    {
        int placed = 0;
        for (int lz = zMin; lz <= zMax; lz++)
        {
            bool outerFace = (zMax > 0 && lz == zMax) || (zMin < 0 && lz == zMin);
            for (int dy = -2; dy <= 2; dy++)
            {
                int ly = dy + 2; // 0..4
                for (int dx = -2; dx <= 2; dx++)
                {
                    int ax = Math.Abs(dx);
                    int ay = Math.Abs(dy);
                    if (ax == 2 && ay == 2) continue; // True octagonal silhouette corner cut!

                    int lx = centerLx + dx;
                    // 45° diagonal corner bevels at (|dx|=2, |dy|=1) or (|dx|=1, |dy|=2)?
                    // Wait: in a 5×5 grid with (±2,±2) empty, the 4 outer diagonal bevels sit at (±2,±1) and (±1,±2)
                    // OR keep (±2,0), (0,±2) square and put 45° diagonal wedges at (±2,±2) for a true 8-sided chamfered wheel!
                    // Using 45° wedges at (±1,±2) and (±2,±1)? Wait: putting 45° wedges at (±2,±1) leaves a step,
                    // whereas putting 45° wedges cleanly at (±2,±2) gives a PERFECT continuous 45° octagonal tire profile!
                    // Let's check geometry:
                    // Row y=4 (dy=+2): x = -1,0,+1 are full blocks; x = -2,+2 are 45° bevel wedges (top-left, top-right)!
                    // Row y=3 (dy=+1): x = -2..+2 full (tire wall + silver rim inside)
                    // Row y=2 (dy= 0): x = -2..+2 full (tire wall + hub center)
                    // Row y=1 (dy=-1): x = -2..+2 full (tire wall + silver rim inside)
                    // Row y=0 (dy=-2): x = -1,0,+1 are full blocks (flat road contact patch!); x = -2,+2 are 45° bevel wedges!
                    // THAT MAKES A RAZOR-CLEAN OCTAGONAL WHEEL WITH ZERO JAGGED STAIRCASES!
                    bool isRim = ax <= 1 && ay <= 1 && !(ax == 1 && ay == 1);
                    if (outerFace && isRim)
                    {
                        // Bright silver alloy wheel spokes + hub cap
                        byte rimShade = (ax == 0 && ay == 0) ? (byte)160 : (byte)235;
                        placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.CarPaintWhite, rimShade, buildingId, 0, recordMutation, simTime);
                    }
                    else if (outerFace && ax == 1 && ay == 1)
                    {
                        // Dark brake-rotor cavity between spokes
                        placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.StructuralSteel, 70, buildingId, 0, recordMutation, simTime);
                    }
                    else
                    {
                        byte treadVar = (byte)(92 + ((dx + dy + 8) & 1) * 18);
                        placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.RubberTire, treadVar, buildingId, 0, recordMutation, simTime);
                    }
                }
            }

            // Emit the 4 true 45° diagonal bevel wedges at (±2, ±2) -> seamless octagonal tire silhouette!
            int[] sx = { 2, -2, 2, -2 };
            int[] sy = { 2, 2, -2, -2 };
            for (int k = 0; k < 4; k++)
            {
                byte wCode = MapTireWedgeCode(rot, sx[k], sy[k]);
                placed += SetV(world, ox, by, oz, rot, centerLx + sx[k], sy[k] + 2, lz, VoxelMaterial.RubberTire, wCode, buildingId, 0, recordMutation, simTime);
            }
        }
        return placed;
    }

    /// <summary>
    /// Stamps a chunky 6×6 octagonal truck/pickup wheel with 45° diagonal bevel wedges on all 4 corners
    /// and a deep metallic 6-lug alloy/steel wheel hub! Grounded cleanly at ly = 0..5.
    /// </summary>
    private static int StampOctagonalWheel6(
        VoxelWorldCore world,
        int ox, int by, int oz, int rot,
        int centerLx, int zMin, int zMax,
        bool steelTruckRim,
        ushort buildingId, bool recordMutation, float simTime)
    {
        int placed = 0;
        // Local x spans centerLx - 2 .. centerLx + 3 (6 voxels); ly spans 0..5 (6 voxels).
        for (int lz = zMin; lz <= zMax; lz++)
        {
            bool outerFace = (zMax > 0 && lz == zMax) || (zMin < 0 && lz == zMin);
            for (int iy = 0; iy < 6; iy++)
            {
                for (int ix = 0; ix < 6; ix++)
                {
                    int lx = centerLx - 2 + ix;
                    bool isCorner = (ix == 0 || ix == 5) && (iy == 0 || iy == 5);
                    if (isCorner)
                    {
                        int sdx = ix == 5 ? 1 : -1;
                        int sdy = iy == 5 ? 1 : -1;
                        byte wCode = MapTireWedgeCode(rot, sdx, sdy);
                        placed += SetV(world, ox, by, oz, rot, lx, iy, lz, VoxelMaterial.RubberTire, wCode, buildingId, 0, recordMutation, simTime);
                        continue;
                    }

                    bool inInner4 = ix >= 1 && ix <= 4 && iy >= 1 && iy <= 4;
                    bool isHubCore = (ix == 2 || ix == 3) && (iy == 2 || iy == 3);
                    bool isSpoke = inInner4 && !((ix == 1 || ix == 4) && (iy == 1 || iy == 4));

                    if (outerFace && isHubCore)
                    {
                        VoxelMaterial hubMat = steelTruckRim ? VoxelMaterial.SheetMetal : VoxelMaterial.CarPaintWhite;
                        placed += SetV(world, ox, by, oz, rot, lx, iy, lz, hubMat, 210, buildingId, 0, recordMutation, simTime);
                    }
                    else if (outerFace && isSpoke)
                    {
                        placed += SetV(world, ox, by, oz, rot, lx, iy, lz, VoxelMaterial.CarPaintWhite, 238, buildingId, 0, recordMutation, simTime);
                    }
                    else if (outerFace && inInner4)
                    {
                        // Recessed lug-nut / rotor openings
                        placed += SetV(world, ox, by, oz, rot, lx, iy, lz, VoxelMaterial.StructuralSteel, 85, buildingId, 0, recordMutation, simTime);
                    }
                    else
                    {
                        byte treadVar = (byte)(86 + ((ix + iy) & 1) * 20);
                        placed += SetV(world, ox, by, oz, rot, lx, iy, lz, VoxelMaterial.RubberTire, treadVar, buildingId, 0, recordMutation, simTime);
                    }
                }
            }
        }
        return placed;
    }

    // =========================================================================
    // 1. RED 4-DOOR SPORT SEDAN (Ref: ref_voxel_vehicles_sedan_pickup)
    // =========================================================================

    public static VehicleStampResult StampRedSedan(
        VoxelWorldCore world,
        int ox, int by, int oz, int rot,
        ushort buildingId = 901,
        bool recordMutation = false,
        float simTime = 0f)
    {
        int placed = 0;

        // 1. Dark chassis underbody & floorpan (ly = 1..2, lx = -17..+17, lz = -6..+6)
        for (int lx = -17; lx <= 17; lx++)
        {
            for (int lz = -6; lz <= 6; lz++)
            {
                placed += SetV(world, ox, by, oz, rot, lx, 1, lz, VoxelMaterial.StructuralSteel, 70, buildingId, 0, recordMutation, simTime);
                if (Math.Abs(lz) <= 5)
                    placed += SetV(world, ox, by, oz, rot, lx, 2, lz, VoxelMaterial.StructuralSteel, 85, buildingId, 0, recordMutation, simTime);
            }
        }

        // 2. Main lower glossy crimson body shell (ly = 2..6, lx = -18..+18, lz = -7..+7)
        for (int lx = -18; lx <= 18; lx++)
        {
            // Slight aerodynamic taper at very nose (+18) and tail (-18)
            int halfW = (Math.Abs(lx) == 18) ? 6 : 7;
            int topY = lx switch
            {
                >= 17 => 4,
                >= 15 => 5,
                >= 7 => 6,
                >= -15 => 6,
                >= -17 => 6,
                _ => 5
            };
            for (int ly = 2; ly <= topY; ly++)
            {
                for (int lz = -halfW; lz <= halfW; lz++)
                {
                    bool isInterior = lx >= -9 && lx <= 5 && Math.Abs(lz) <= 5 && ly >= 3 && ly <= 5;
                    if (isInterior) continue; // Hollow interior cabin!

                    // Subtle glossy shading gradient along beltline
                    byte shade = (byte)(118 + (ly - 2) * 14);
                    placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.CarPaintRed, shade, buildingId, 0, recordMutation, simTime);
                }
            }
        }

        // Front hood gentle crown (lx = +7..+14, ly = 6, lz = -5..+5) + engine bay fill
        for (int lx = 6; lx <= 15; lx++)
        {
            for (int lz = -6; lz <= 6; lz++)
            {
                placed += SetV(world, ox, by, oz, rot, lx, 5, lz, VoxelMaterial.CarPaintRed, 155, buildingId, 0, recordMutation, simTime);
            }
        }

        // 3. Sculpted Greenhouse Cabin (lx = -11..+6, ly = 7..11)
        // Interior seats & dashboard (dark charcoal upholstery)
        for (int lz = -5; lz <= 5; lz++)
        {
            placed += SetV(world, ox, by, oz, rot, 4, 4, lz, VoxelMaterial.RubberTire, 95, buildingId, 0, recordMutation, simTime);  // Dash
            placed += SetV(world, ox, by, oz, rot, 4, 5, lz, VoxelMaterial.RubberTire, 95, buildingId, 0, recordMutation, simTime);
            if (Math.Abs(lz) >= 1 && Math.Abs(lz) <= 4)
            {
                // Front & rear seats
                for (int sy = 3; sy <= 6; sy++)
                {
                    placed += SetV(world, ox, by, oz, rot, -1, sy, lz, VoxelMaterial.RubberTire, 108, buildingId, 0, recordMutation, simTime);
                    placed += SetV(world, ox, by, oz, rot, -7, sy, lz, VoxelMaterial.RubberTire, 108, buildingId, 0, recordMutation, simTime);
                }
            }
        }

        // Sloped windshield (front Glass) + sloped rear window (rear Glass) + side windows + roof
        for (int ly = 7; ly <= 10; ly++)
        {
            int step = ly - 7; // 0..3
            int frontX = 6 - step;   // 6 -> 3
            int backX = -11 + step;  // -11 -> -8
            int halfW = 6;

            for (int lx = backX; lx <= frontX; lx++)
            {
                for (int lz = -halfW; lz <= halfW; lz++)
                {
                    bool onFront = lx == frontX;
                    bool onBack = lx == backX;
                    bool onSide = Math.Abs(lz) == halfW;
                    if (!onFront && !onBack && !onSide) continue;

                    // A-pillars, B-pillars, C-pillars
                    bool isAPillar = onFront && onSide;
                    bool isCPillar = onBack && onSide;
                    bool isBPillar = onSide && (lx == -2 || lx == -3);

                    if (isAPillar || isCPillar)
                    {
                        placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.CarPaintRed, 162, buildingId, 0, recordMutation, simTime);
                    }
                    else if (isBPillar)
                    {
                        placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.StructuralSteel, 68, buildingId, 0, recordMutation, simTime);
                    }
                    else
                    {
                        placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.Glass, 130, buildingId, 1, recordMutation, simTime);
                    }
                }
            }
        }

        // Sleek curved crimson roof (ly = 11, lx = -8..+3, lz = -5..+5) + roof side rails at ly = 10/11
        for (int lx = -8; lx <= 3; lx++)
        {
            for (int lz = -5; lz <= 5; lz++)
            {
                placed += SetV(world, ox, by, oz, rot, lx, 11, lz, VoxelMaterial.CarPaintRed, 175, buildingId, 0, recordMutation, simTime);
            }
            // Face-connect roof rails directly to side window tops at lz = ±6
            placed += SetV(world, ox, by, oz, rot, lx, 10, -5, VoxelMaterial.CarPaintRed, 160, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, lx, 10, 5, VoxelMaterial.CarPaintRed, 160, buildingId, 0, recordMutation, simTime);
        }
        // Shark-fin roof antenna (matching ref!)
        placed += SetV(world, ox, by, oz, rot, -6, 12, 0, VoxelMaterial.CarPaintRed, 165, buildingId, 0, recordMutation, simTime);

        // Chrome beltline trim directly under side windows (ly = 6, lx = -10..+5, lz = ±7)
        for (int lx = -10; lx <= 5; lx++)
        {
            placed += SetV(world, ox, by, oz, rot, lx, 6, -7, VoxelMaterial.CarPaintWhite, 228, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, lx, 6, 7, VoxelMaterial.CarPaintWhite, 228, buildingId, 0, recordMutation, simTime);
        }

        // Red side wing mirrors (lx = +4, ly = 7, lz = ±7..±8)
        for (int side = -1; side <= 1; side += 2)
        {
            placed += SetV(world, ox, by, oz, rot, 4, 7, side * 7, VoxelMaterial.CarPaintRed, 155, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, 4, 7, side * 8, VoxelMaterial.CarPaintRed, 155, buildingId, 0, recordMutation, simTime);
        }

        // 4. Front Grille, Headlights, Chin Splitter & Rear Taillights / Diffuser
        for (int lz = -4; lz <= 4; lz++)
        {
            // Dark intake grille with chrome horizontal bars
            VoxelMaterial gm = (Math.Abs(lz) == 4) ? VoxelMaterial.CarPaintWhite : VoxelMaterial.StructuralSteel;
            placed += SetV(world, ox, by, oz, rot, 18, 3, lz, gm, 110, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, 18, 4, lz, (lz % 2 == 0) ? VoxelMaterial.CarPaintWhite : VoxelMaterial.StructuralSteel, 180, buildingId, 0, recordMutation, simTime);
            // Lower black front lip
            placed += SetV(world, ox, by, oz, rot, 18, 2, lz, VoxelMaterial.RubberTire, 82, buildingId, 0, recordMutation, simTime);
        }
        // Sleek swept headlights
        for (int side = -1; side <= 1; side += 2)
        {
            placed += SetV(world, ox, by, oz, rot, 18, 4, side * 5, VoxelMaterial.CarPaintWhite, 248, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, 18, 4, side * 6, VoxelMaterial.Glass, 220, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, 17, 4, side * 7, VoxelMaterial.CarPaintWhite, 240, buildingId, 0, recordMutation, simTime);
            // Rear wraparound taillights (bright glowing crimson + white reverse lamp)
            placed += SetV(world, ox, by, oz, rot, -18, 5, side * 5, VoxelMaterial.CarPaintRed, 240, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, -18, 5, side * 6, VoxelMaterial.CarPaintRed, 245, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, -18, 4, side * 4, VoxelMaterial.CarPaintWhite, 235, buildingId, 0, recordMutation, simTime);
            // Twin chrome exhaust tips
            placed += SetV(world, ox, by, oz, rot, -18, 2, side * 4, VoxelMaterial.CarPaintWhite, 220, buildingId, 0, recordMutation, simTime);
        }
        // Rear dark diffuser
        for (int lz = -3; lz <= 3; lz++)
            placed += SetV(world, ox, by, oz, rot, -18, 2, lz, VoxelMaterial.RubberTire, 80, buildingId, 0, recordMutation, simTime);

        // 5. Carve clean wheel arches & stamp 4× 5×5 octagonal 45°-wedge wheels + solid steel axles!
        int[] axlesX = { 11, -11 };
        for (int a = 0; a < axlesX.Length; a++)
        {
            int ax = axlesX[a];
            // Carve wheel arch cavity in outer fenders (ly = 0..4, lx = ax-3..ax+3, lz = ±6..±7)
            for (int side = -1; side <= 1; side += 2)
            {
                for (int dx = -3; dx <= 3; dx++)
                {
                    for (int ly = 0; ly <= 4; ly++)
                    {
                        if (Math.Abs(dx) == 3 && ly >= 4) continue; // Keep upper fender arch curve intact!
                        ClearV(world, ox, by, oz, rot, ax + dx, ly, side * 6, recordMutation, simTime);
                        ClearV(world, ox, by, oz, rot, ax + dx, ly, side * 7, recordMutation, simTime);
                    }
                }
            }
            // Solid steel axle connecting left and right wheels at ly = 2 (guarantees 100% 6-neighbor connectivity!)
            for (int lz = -6; lz <= 6; lz++)
                placed += SetV(world, ox, by, oz, rot, ax, 2, lz, VoxelMaterial.StructuralSteel, 78, buildingId, 0, recordMutation, simTime);

            placed += StampOctagonalWheel5(world, ox, by, oz, rot, ax, -7, -6, buildingId, recordMutation, simTime);
            placed += StampOctagonalWheel5(world, ox, by, oz, rot, ax, 6, 7, buildingId, recordMutation, simTime);
        }

        return new VehicleStampResult
        {
            VoxelsPlaced = placed,
            EmbeddedFuelCoreWorldPositions = Array.Empty<Vector3>()
        };
    }

    // =========================================================================
    // 2. BLUE CREW-CAB PICKUP TRUCK (Ref: ref_voxel_vehicles_sedan_pickup)
    // =========================================================================

    public static VehicleStampResult StampBluePickup(
        VoxelWorldCore world,
        int ox, int by, int oz, int rot,
        ushort buildingId = 902,
        bool recordMutation = false,
        float simTime = 0f)
    {
        int placed = 0;

        // 1. Heavy ladder frame steel chassis rails (ly = 2..3, lx = -21..+21, lz = -5..+5)
        for (int lx = -21; lx <= 21; lx++)
        {
            for (int lz = -5; lz <= 5; lz++)
            {
                if (Math.Abs(lz) >= 3 || lx % 4 == 0)
                    placed += SetV(world, ox, by, oz, rot, lx, 2, lz, VoxelMaterial.StructuralSteel, 72, buildingId, 0, recordMutation, simTime);
                placed += SetV(world, ox, by, oz, rot, lx, 3, lz, VoxelMaterial.StructuralSteel, 80, buildingId, 0, recordMutation, simTime);
            }
        }

        // 2. Metallic Royal-Blue lower body + open cargo bed + tall front hood (lx = -21..+21, lz = -7..+7)
        for (int lx = -21; lx <= 21; lx++)
        {
            for (int ly = 4; ly <= 8; ly++)
            {
                for (int lz = -7; lz <= 7; lz++)
                {
                    bool inCargoBed = lx >= -20 && lx <= -6 && Math.Abs(lz) <= 5 && ly >= 5;
                    bool inCabInterior = lx >= -4 && lx <= 8 && Math.Abs(lz) <= 5 && ly >= 5 && ly <= 8;
                    if (inCargoBed || inCabInterior) continue;

                    // Hood slopes down slightly at very nose (+21)
                    if (lx == 21 && ly == 8) continue;

                    byte shade = (byte)(118 + (ly - 4) * 14);
                    placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.CarPaintBlue, shade, buildingId, 0, recordMutation, simTime);
                }
            }
        }

        // Dark ribbed pickup bedliner floor + inner bed wall caps
        for (int lx = -20; lx <= -6; lx++)
        {
            for (int lz = -5; lz <= 5; lz++)
            {
                byte rib = (byte)(86 + (Math.Abs(lz) & 1) * 16);
                placed += SetV(world, ox, by, oz, rot, lx, 4, lz, VoxelMaterial.RubberTire, rib, buildingId, 0, recordMutation, simTime);
            }
            // Bed rail black top caps
            placed += SetV(world, ox, by, oz, rot, lx, 9, -6, VoxelMaterial.RubberTire, 84, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, lx, 9, 6, VoxelMaterial.RubberTire, 84, buildingId, 0, recordMutation, simTime);
        }
        // Tailgate top cap + dark handle
        for (int lz = -6; lz <= 6; lz++)
            placed += SetV(world, ox, by, oz, rot, -21, 9, lz, VoxelMaterial.CarPaintBlue, 165, buildingId, 0, recordMutation, simTime);
        placed += SetV(world, ox, by, oz, rot, -21, 8, 0, VoxelMaterial.RubberTire, 78, buildingId, 0, recordMutation, simTime);

        // Raised pickup power-dome center hood (lx = +10..+19, ly = 9, lz = -4..+4)
        for (int lx = 10; lx <= 19; lx++)
        {
            for (int lz = -4; lz <= 4; lz++)
                placed += SetV(world, ox, by, oz, rot, lx, 9, lz, VoxelMaterial.CarPaintBlue, 174, buildingId, 0, recordMutation, simTime);
        }

        // 3. 4-Door Crew Cab Greenhouse (lx = -5..+9, ly = 9..13, roof at ly = 14)
        // Cab interior seats & dash
        for (int lz = -5; lz <= 5; lz++)
        {
            placed += SetV(world, ox, by, oz, rot, 7, 5, lz, VoxelMaterial.RubberTire, 95, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, 7, 6, lz, VoxelMaterial.RubberTire, 95, buildingId, 0, recordMutation, simTime);
            if (Math.Abs(lz) >= 1 && Math.Abs(lz) <= 4)
            {
                for (int sy = 5; sy <= 8; sy++)
                {
                    placed += SetV(world, ox, by, oz, rot, 2, sy, lz, VoxelMaterial.RubberTire, 108, buildingId, 0, recordMutation, simTime);
                    placed += SetV(world, ox, by, oz, rot, -3, sy, lz, VoxelMaterial.RubberTire, 108, buildingId, 0, recordMutation, simTime);
                }
            }
        }

        for (int ly = 9; ly <= 13; ly++)
        {
            int frontSlope = (ly - 9) / 2; // Crisp truck windshield rake
            int frontX = 9 - frontSlope;
            int backX = -5;
            int halfW = (ly == 13) ? 6 : 7;

            for (int lx = backX; lx <= frontX; lx++)
            {
                for (int lz = -halfW; lz <= halfW; lz++)
                {
                    bool onFront = lx == frontX;
                    bool onBack = lx == backX;
                    bool onSide = Math.Abs(lz) == halfW;
                    if (!onFront && !onBack && !onSide) continue;

                    bool isAPillar = onFront && onSide;
                    bool isRearPillar = onBack && (Math.Abs(lz) >= halfW - 1);
                    bool isBPillar = onSide && (lx == 1 || lx == 2);

                    if (isAPillar || isRearPillar)
                        placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.CarPaintBlue, 162, buildingId, 0, recordMutation, simTime);
                    else if (isBPillar)
                        placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.StructuralSteel, 68, buildingId, 0, recordMutation, simTime);
                    else
                        placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.Glass, 132, buildingId, 2, recordMutation, simTime);
                }
            }
        }

        // Solid Crew-Cab Roof (ly = 14, lx = -5..+7, lz = -6..+6)
        for (int lx = -5; lx <= 7; lx++)
        {
            for (int lz = -6; lz <= 6; lz++)
                placed += SetV(world, ox, by, oz, rot, lx, 14, lz, VoxelMaterial.CarPaintBlue, 180, buildingId, 0, recordMutation, simTime);
        }

        // Chrome Side Running Boards beneath Crew Cab doors (matching ref!) + black towing mirrors & door handles
        for (int side = -1; side <= 1; side += 2)
        {
            for (int lx = -5; lx <= 8; lx++)
            {
                placed += SetV(world, ox, by, oz, rot, lx, 3, side * 7, VoxelMaterial.CarPaintWhite, 226, buildingId, 0, recordMutation, simTime);
                placed += SetV(world, ox, by, oz, rot, lx, 3, side * 8, VoxelMaterial.CarPaintWhite, 232, buildingId, 0, recordMutation, simTime);
            }
            // Black side towing mirrors
            placed += SetV(world, ox, by, oz, rot, 7, 9, side * 8, VoxelMaterial.RubberTire, 84, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, 7, 10, side * 9, VoxelMaterial.RubberTire, 84, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, 7, 9, side * 9, VoxelMaterial.RubberTire, 84, buildingId, 0, recordMutation, simTime);
            // Black door handles
            placed += SetV(world, ox, by, oz, rot, 3, 7, side * 7, VoxelMaterial.RubberTire, 78, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, -2, 7, side * 7, VoxelMaterial.RubberTire, 78, buildingId, 0, recordMutation, simTime);
        }

        // 4. Signature Ram-Style Chrome Cross-Hair Grille, Chrome Front/Rear Bumpers & Headlights/Taillights
        for (int lz = -7; lz <= 7; lz++)
        {
            // Thick chrome front bumper (lx = +21..+22, ly = 3..4)
            placed += SetV(world, ox, by, oz, rot, 21, 3, lz, VoxelMaterial.CarPaintWhite, 235, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, 22, 3, lz, VoxelMaterial.CarPaintWhite, 238, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, 22, 4, lz, VoxelMaterial.CarPaintWhite, 240, buildingId, 0, recordMutation, simTime);
            // Chrome rear step bumper (lx = -22, ly = 3..4)
            placed += SetV(world, ox, by, oz, rot, -22, 3, lz, VoxelMaterial.CarPaintWhite, 232, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, -22, 4, lz, VoxelMaterial.CarPaintWhite, 236, buildingId, 0, recordMutation, simTime);
        }
        // Chrome cross-hair grille (lx = +21, ly = 5..7, lz = -4..+4)
        for (int ly = 5; ly <= 7; ly++)
        {
            for (int lz = -4; lz <= 4; lz++)
            {
                bool chromeBar = (ly == 6) || (lz == 0) || (Math.Abs(lz) == 4) || (ly == 7);
                VoxelMaterial gm = chromeBar ? VoxelMaterial.CarPaintWhite : VoxelMaterial.StructuralSteel;
                placed += SetV(world, ox, by, oz, rot, 21, ly, lz, gm, chromeBar ? (byte)238 : (byte)64, buildingId, 0, recordMutation, simTime);
            }
        }
        // Chunky headlights & vertical red taillights
        for (int side = -1; side <= 1; side += 2)
        {
            for (int lz = 5; lz <= 7; lz++)
            {
                placed += SetV(world, ox, by, oz, rot, 21, 5, side * lz, VoxelMaterial.CarPaintWhite, 248, buildingId, 0, recordMutation, simTime);
                placed += SetV(world, ox, by, oz, rot, 21, 6, side * lz, VoxelMaterial.Glass, 228, buildingId, 0, recordMutation, simTime);
            }
            for (int ly = 5; ly <= 8; ly++)
                placed += SetV(world, ox, by, oz, rot, -21, ly, side * 7, VoxelMaterial.CarPaintRed, 238, buildingId, 0, recordMutation, simTime);
        }

        // 5. Carve flared pickup wheel wells & stamp 4× chunky 6×6 octagonal 45°-wedge off-road wheels!
        int[] axlesX = { 14, -13 };
        for (int a = 0; a < axlesX.Length; a++)
        {
            int ax = axlesX[a];
            for (int side = -1; side <= 1; side += 2)
            {
                for (int dx = -3; dx <= 4; dx++)
                {
                    for (int ly = 0; ly <= 6; ly++)
                    {
                        if ((dx == -3 || dx == 4) && ly >= 5) continue;
                        ClearV(world, ox, by, oz, rot, ax + dx, ly, side * 6, recordMutation, simTime);
                        ClearV(world, ox, by, oz, rot, ax + dx, ly, side * 7, recordMutation, simTime);
                    }
                }
            }
            // Heavy steel axle + suspension tie-in at ly = 2..3 (100% 6-neighbor grounded!)
            for (int lz = -6; lz <= 6; lz++)
            {
                placed += SetV(world, ox, by, oz, rot, ax, 2, lz, VoxelMaterial.StructuralSteel, 75, buildingId, 0, recordMutation, simTime);
                placed += SetV(world, ox, by, oz, rot, ax + 1, 2, lz, VoxelMaterial.StructuralSteel, 75, buildingId, 0, recordMutation, simTime);
            }

            placed += StampOctagonalWheel6(world, ox, by, oz, rot, ax, -8, -6, steelTruckRim: false, buildingId, recordMutation, simTime);
            placed += StampOctagonalWheel6(world, ox, by, oz, rot, ax, 6, 8, steelTruckRim: false, buildingId, recordMutation, simTime);
        }

        return new VehicleStampResult
        {
            VoxelsPlaced = placed,
            EmbeddedFuelCoreWorldPositions = Array.Empty<Vector3>()
        };
    }

    // =========================================================================
    // 3. WHITE & RED CHROME FUEL TANKER SEMI-TRUCK (Ref: ref_voxel_fuel_tanker_truck)
    // =========================================================================

    public static VehicleStampResult StampFuelTanker(
        VoxelWorldCore world,
        int ox, int by, int oz, int rot,
        ushort buildingId = 903,
        bool recordMutation = false,
        float simTime = 0f)
    {
        int placed = 0;

        // 1. Continuous Heavy Steel Semi-Truck Chassis Frame Rails (lx = -42..+42, ly = 4..6)
        for (int lx = -42; lx <= 42; lx++)
        {
            for (int lz = -5; lz <= 5; lz++)
            {
                bool rail = Math.Abs(lz) == 4 || Math.Abs(lz) == 5 || (lx % 6 == 0);
                if (rail)
                {
                    placed += SetV(world, ox, by, oz, rot, lx, 4, lz, VoxelMaterial.StructuralSteel, 74, buildingId, 0, recordMutation, simTime);
                    placed += SetV(world, ox, by, oz, rot, lx, 5, lz, VoxelMaterial.StructuralSteel, 82, buildingId, 0, recordMutation, simTime);
                }
            }
            // Fifth-wheel coupling deck & trailer underside beam (ly = 6..7)
            if (lx >= -41 && lx <= 12)
            {
                for (int lz = -5; lz <= 5; lz++)
                    placed += SetV(world, ox, by, oz, rot, lx, 6, lz, VoxelMaterial.StructuralSteel, 86, buildingId, 0, recordMutation, simTime);
            }
        }
        // Heavy steel trailer rear bumper + mudflaps & mid-trailer equipment cabinet + landing gear
        for (int lz = -7; lz <= 7; lz++)
            placed += SetV(world, ox, by, oz, rot, -42, 4, lz, VoxelMaterial.SheetMetal, 175, buildingId, 0, recordMutation, simTime);
        for (int lx = -24; lx <= -17; lx++)
        {
            for (int ly = 3; ly <= 5; ly++)
            {
                for (int lz = -7; lz <= 7; lz++)
                    placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.SheetMetal, 165, buildingId, 0, recordMutation, simTime);
            }
        }

        // 2. LONG-NOSE WHITE & RED TRACTOR CAB (lx = +16..+42)
        // Massive polished chrome front bumper (lx = +42..+43, ly = 3..5, lz = -8..+8)
        for (int lz = -8; lz <= 8; lz++)
        {
            for (int ly = 3; ly <= 5; ly++)
            {
                placed += SetV(world, ox, by, oz, rot, 42, ly, lz, VoxelMaterial.CarPaintWhite, 232, buildingId, 0, recordMutation, simTime);
                placed += SetV(world, ox, by, oz, rot, 43, ly, lz, VoxelMaterial.CarPaintWhite, 240, buildingId, 0, recordMutation, simTime);
            }
        }

        // Long sculpted white hood (lx = +29..+41, ly = 6..12, lz = -5..+5) with bold red side safety stripes!
        for (int lx = 29; lx <= 41; lx++)
        {
            for (int ly = 6; ly <= 12; ly++)
            {
                for (int lz = -5; lz <= 5; lz++)
                {
                    if (lx == 41 && ly == 12) continue;
                    // Bold diagonal-forward red stripe along hood flanks (matching ref!)
                    bool redStripe = Math.Abs(lz) == 5 && (ly == 9 || (ly == 10 && lx <= 36) || (ly == 8 && lx >= 35));
                    VoxelMaterial m = redStripe ? VoxelMaterial.CarPaintRed : VoxelMaterial.CarPaintWhite;
                    byte v = redStripe ? (byte)165 : (byte)(188 + (ly - 6) * 8);
                    placed += SetV(world, ox, by, oz, rot, lx, ly, lz, m, v, buildingId, 0, recordMutation, simTime);
                }
            }
        }
        // Tall vertical chrome Peterbilt radiator grille (lx = +41, ly = 6..11, lz = -4..+4)
        for (int ly = 6; ly <= 11; ly++)
        {
            for (int lz = -4; lz <= 4; lz++)
            {
                bool chrome = Math.Abs(lz) == 4 || ly == 11 || ly == 6 || ((lz & 1) == 0);
                VoxelMaterial gm = chrome ? VoxelMaterial.CarPaintWhite : VoxelMaterial.StructuralSteel;
                placed += SetV(world, ox, by, oz, rot, 41, ly, lz, gm, chrome ? (byte)242 : (byte)65, buildingId, 0, recordMutation, simTime);
            }
        }
        // Sweeping front fenders + chrome/red headlight pods (lx = +31..+41, lz = ±6..±8)
        for (int side = -1; side <= 1; side += 2)
        {
            for (int lx = 31; lx <= 41; lx++)
            {
                for (int az = 6; az <= 8; az++)
                {
                    int topY = (lx >= 38) ? 7 : 8;
                    for (int ly = 6; ly <= topY; ly++)
                    {
                        bool redAccent = lx >= 39 && ly == 6;
                        placed += SetV(world, ox, by, oz, rot, lx, ly, side * az,
                            redAccent ? VoxelMaterial.CarPaintRed : VoxelMaterial.CarPaintWhite,
                            redAccent ? (byte)175 : (byte)208, buildingId, 0, recordMutation, simTime);
                    }
                }
            }
            // Dual rectangular headlights on fenders
            placed += SetV(world, ox, by, oz, rot, 41, 7, side * 7, VoxelMaterial.Glass, 235, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, 41, 7, side * 8, VoxelMaterial.CarPaintWhite, 248, buildingId, 0, recordMutation, simTime);
        }

        // Day Cab + Sleeper Cab (lx = +16..+28, ly = 6..18, lz = -7..+7)
        for (int lx = 16; lx <= 28; lx++)
        {
            int topY = (lx <= 21) ? 18 : 17; // Slightly taller sleeper box behind day cab (exact ref match!)
            for (int ly = 6; ly <= topY; ly++)
            {
                for (int lz = -7; lz <= 7; lz++)
                {
                    bool interior = lx >= 18 && lx <= 27 && ly >= 8 && ly <= topY - 1 && Math.Abs(lz) <= 5;
                    if (interior) continue;

                    bool frontWindshield = lx == 28 && ly >= 13 && ly <= 15 && Math.Abs(lz) <= 5 && lz != 0;
                    bool sideWindow = Math.Abs(lz) == 7 && lx >= 23 && lx <= 27 && ly >= 13 && ly <= 15;
                    bool redBand = (Math.Abs(lz) == 7 || lx == 16) && (ly == 10 || ly == 11);

                    if (frontWindshield || sideWindow)
                    {
                        placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.Glass, 130, buildingId, 3, recordMutation, simTime);
                    }
                    else if (redBand)
                    {
                        placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.CarPaintRed, 168, buildingId, 0, recordMutation, simTime);
                    }
                    else
                    {
                        byte shade = (byte)(192 + (ly - 6) * 4);
                        placed += SetV(world, ox, by, oz, rot, lx, ly, lz, VoxelMaterial.CarPaintWhite, shade, buildingId, 0, recordMutation, simTime);
                    }
                }
            }
        }
        // Amber/Red cab roof marker lights + sun visor
        for (int lz = -5; lz <= 5; lz += 2)
            placed += SetV(world, ox, by, oz, rot, 29, 16, lz, VoxelMaterial.CarPaintWhite, 232, buildingId, 0, recordMutation, simTime);
        for (int lz = -4; lz <= 4; lz += 2)
            placed += SetV(world, ox, by, oz, rot, 28, 18, lz, VoxelMaterial.CarPaintRed, 235, buildingId, 0, recordMutation, simTime);

        // Twin Towering Vertical Chrome Exhaust Smokestacks + Under-Cab Cylindrical Fuel Tanks + Chrome Mirrors!
        for (int side = -1; side <= 1; side += 2)
        {
            // Under-cab polished chrome step fuel tanks (lx = +18..+26, ly = 3..5, lz = ±6..±8)
            for (int lx = 18; lx <= 26; lx++)
            {
                for (int ly = 3; ly <= 5; ly++)
                {
                    placed += SetV(world, ox, by, oz, rot, lx, ly, side * 6, VoxelMaterial.SheetMetal, 200, buildingId, 0, recordMutation, simTime);
                    placed += SetV(world, ox, by, oz, rot, lx, ly, side * 7, VoxelMaterial.CarPaintWhite, 224, buildingId, 0, recordMutation, simTime);
                    if (ly == 4)
                        placed += SetV(world, ox, by, oz, rot, lx, ly, side * 8, VoxelMaterial.CarPaintWhite, 235, buildingId, 0, recordMutation, simTime);
                }
            }

            // Twin tall vertical chrome smokestacks behind day cab (lx = +21..+22, ly = 6..23, lz = ±8)
            for (int ly = 6; ly <= 22; ly++)
            {
                placed += SetV(world, ox, by, oz, rot, 21, ly, side * 8, VoxelMaterial.CarPaintWhite, 238, buildingId, 0, recordMutation, simTime);
                if (ly <= 14) // Thicker perforated chrome heat shield on lower stack
                    placed += SetV(world, ox, by, oz, rot, 22, ly, side * 8, VoxelMaterial.SheetMetal, 210, buildingId, 0, recordMutation, simTime);
            }
            // Angled top exhaust tip curving slightly rearward (strictly face-connected!)
            placed += SetV(world, ox, by, oz, rot, 21, 23, side * 8, VoxelMaterial.CarPaintWhite, 242, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, 20, 23, side * 8, VoxelMaterial.CarPaintWhite, 245, buildingId, 0, recordMutation, simTime);

            // Tall chrome West-Coast side mirrors (lx = +27, ly = 12..15, lz = ±9)
            placed += SetV(world, ox, by, oz, rot, 27, 12, side * 8, VoxelMaterial.CarPaintWhite, 230, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, 27, 15, side * 8, VoxelMaterial.CarPaintWhite, 230, buildingId, 0, recordMutation, simTime);
            for (int ly = 12; ly <= 15; ly++)
                placed += SetV(world, ox, by, oz, rot, 27, ly, side * 9, VoxelMaterial.CarPaintWhite, 240, buildingId, 0, recordMutation, simTime);
        }

        // 3. POLISHED STAINLESS-STEEL CYLINDRICAL FUEL TANKER TRAILER (lx = -41..+12, ly = 7..20)
        // Cross-section center at (ly = 13.5, lz = 0), radius ~ 6.7 voxels (rounded stainless cylinder!)
        int[] redBandXs = { -35, -24, -13, -2, 8 };
        for (int lx = -41; lx <= 12; lx++)
        {
            bool isEndCap = lx == -41 || lx == 12;
            bool isNearCap = lx == -40 || lx == 11;
            float capShrink = isEndCap ? 1.55f : (isNearCap ? 0.55f : 0f);

            bool isRedBand = false;
            for (int b = 0; b < redBandXs.Length; b++)
            {
                if (Math.Abs(lx - redBandXs[b]) <= 0)
                {
                    isRedBand = true;
                    break;
                }
            }

            for (int ly = 7; ly <= 20; ly++)
            {
                float dy = ly - 13.5f;
                for (int lz = -7; lz <= 7; lz++)
                {
                    float dz = lz;
                    float dist = MathF.Sqrt(dy * dy + dz * dz);
                    float outerR = 7.15f - capShrink;
                    float innerR = 5.45f - capShrink;

                    if (dist > outerR) continue;
                    // Hollow pressurized fuel chamber inside the cylinder (leaves clean room for embedded FuelTank cores!)
                    if (!isEndCap && dist < innerR) continue;

                    VoxelMaterial mat;
                    byte shade;
                    if (isRedBand && !isEndCap)
                    {
                        mat = VoxelMaterial.CarPaintRed;
                        shade = (byte)(172 + (int)((ly - 7) * 5));
                    }
                    else if (ly >= 18 || (ly >= 15 && Math.Abs(lz) <= 3))
                    {
                        // Bright specular polished stainless-steel crown highlight!
                        mat = VoxelMaterial.CarPaintWhite;
                        shade = (byte)(222 + (ly - 15) * 5);
                    }
                    else
                    {
                        // Brushed stainless-steel barrel body
                        mat = VoxelMaterial.SheetMetal;
                        shade = (byte)(175 + (int)Math.Clamp((ly - 7) * 5, 0, 60));
                    }

                    placed += SetV(world, ox, by, oz, rot, lx, ly, lz, mat, shade, buildingId, 0, recordMutation, simTime);
                }
            }
        }

        // Top Safety Catwalk Rails + 3 Fill-Hatch Domes along the spine of the stainless tank (ly = 21..22)
        // At ly = 20, tank crown spans lz = -2..+2 (sqrt(6.5^2 + 2^2) = 6.80 <= 7.15), so rails at lz = ±2 sit 100% flush!
        for (int lx = -38; lx <= 10; lx++)
        {
            placed += SetV(world, ox, by, oz, rot, lx, 21, -2, VoxelMaterial.CarPaintWhite, 228, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, lx, 21, 2, VoxelMaterial.CarPaintWhite, 228, buildingId, 0, recordMutation, simTime);
            if (lx % 6 == 0)
            {
                placed += SetV(world, ox, by, oz, rot, lx, 22, -2, VoxelMaterial.SheetMetal, 200, buildingId, 0, recordMutation, simTime);
                placed += SetV(world, ox, by, oz, rot, lx, 22, 2, VoxelMaterial.SheetMetal, 200, buildingId, 0, recordMutation, simTime);
            }
        }
        int[] hatchXs = { -30, -14, 2 };
        for (int h = 0; h < hatchXs.Length; h++)
        {
            int hx = hatchXs[h];
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                    placed += SetV(world, ox, by, oz, rot, hx + dx, 21, dz, VoxelMaterial.CarPaintWhite, 236, buildingId, 0, recordMutation, simTime);
            }
        }

        // Side & Rear Stainless Access Ladders (matching reference!)
        for (int ly = 6; ly <= 20; ly++)
        {
            bool rung = (ly % 2 == 0);
            // Side ladder at lx = -16..-13, lz = +8
            placed += SetV(world, ox, by, oz, rot, -16, ly, 8, VoxelMaterial.CarPaintWhite, 228, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, -13, ly, 8, VoxelMaterial.CarPaintWhite, 228, buildingId, 0, recordMutation, simTime);
            if (rung)
            {
                placed += SetV(world, ox, by, oz, rot, -15, ly, 8, VoxelMaterial.SheetMetal, 205, buildingId, 0, recordMutation, simTime);
                placed += SetV(world, ox, by, oz, rot, -14, ly, 8, VoxelMaterial.SheetMetal, 205, buildingId, 0, recordMutation, simTime);
            }
            // Rear ladder at lx = -42, lz = -1..+1
            placed += SetV(world, ox, by, oz, rot, -42, ly, -1, VoxelMaterial.CarPaintWhite, 226, buildingId, 0, recordMutation, simTime);
            placed += SetV(world, ox, by, oz, rot, -42, ly, 1, VoxelMaterial.CarPaintWhite, 226, buildingId, 0, recordMutation, simTime);
            if (rung)
                placed += SetV(world, ox, by, oz, rot, -42, ly, 0, VoxelMaterial.SheetMetal, 205, buildingId, 0, recordMutation, simTime);
        }

        // 4. Stamp 10× Heavy 6×6 Octagonal 45°-Wedge Semi-Truck Wheels (Front Steer + Tandem Drive + Tandem Trailer!)
        // Steer axle: lx = +36 (single wide tires)
        // Drive tandem axles: lx = +11, +4 (dual heavy tires)
        // Trailer tandem axles: lx = -29, -36 (dual heavy tires)
        int[] wheelAxles = { 36, 11, 4, -29, -36 };
        for (int a = 0; a < wheelAxles.Length; a++)
        {
            int ax = wheelAxles[a];
            bool dual = a > 0;
            int innerZ = dual ? 5 : 6;
            int outerZ = 8;

            // Connect heavy steel axle directly across frame rails at ly = 3..4 (100% 6-neighbor grounded!)
            for (int lz = -outerZ + 1; lz <= outerZ - 1; lz++)
            {
                placed += SetV(world, ox, by, oz, rot, ax, 3, lz, VoxelMaterial.StructuralSteel, 72, buildingId, 0, recordMutation, simTime);
                placed += SetV(world, ox, by, oz, rot, ax + 1, 3, lz, VoxelMaterial.StructuralSteel, 72, buildingId, 0, recordMutation, simTime);
                if (Math.Abs(lz) <= 5)
                    placed += SetV(world, ox, by, oz, rot, ax, 4, lz, VoxelMaterial.StructuralSteel, 78, buildingId, 0, recordMutation, simTime);
            }

            placed += StampOctagonalWheel6(world, ox, by, oz, rot, ax, -outerZ, -innerZ, steelTruckRim: true, buildingId, recordMutation, simTime);
            placed += StampOctagonalWheel6(world, ox, by, oz, rot, ax, innerZ, outerZ, steelTruckRim: true, buildingId, recordMutation, simTime);
        }

        // Embedded pressurized explosive fuel cores inside the hollow cylindrical tank!
        Vector3 coreFront = TransformLocalWorld(ox, by, oz, rot, -4f, 13.0f, 0f);
        Vector3 coreRear = TransformLocalWorld(ox, by, oz, rot, -25f, 13.0f, 0f);

        return new VehicleStampResult
        {
            VoxelsPlaced = placed,
            EmbeddedFuelCoreWorldPositions = new[] { coreFront, coreRear }
        };
    }
}
