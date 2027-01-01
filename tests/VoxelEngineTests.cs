using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using DestructionSandbox.Voxel;

namespace DestructionSandbox.Tests;

public static class VoxelEngineTests
{
    private const string Suite = "Micro-Voxel Destruction, Structure, Fire, Mesher & Rewind";

    public static void Register(TestRunner runner)
    {
        Console.WriteLine();
        Console.WriteLine($"[{Suite}]");

        runner.Run(Suite, "VoxelChunk & VoxelWorldCore: O(1) bounds, cross-chunk dirty propagation, UnitId wrap & 3D DDA raycast", () =>
        {
            var world = new VoxelWorldCore();
            world.SetVoxel(new VoxelCoord(15, 0, 5), VoxelCell.Create(VoxelMaterial.Brick, 1));
            world.SetVoxel(new VoxelCoord(15, 9, 5), VoxelCell.Create(VoxelMaterial.Brick, 1));
            world.SetVoxel(new VoxelCoord(16, 0, 5), VoxelCell.Create(VoxelMaterial.Brick, 2));

            VoxelChunk c0 = world.Chunks[new ChunkCoord(0, 0, 0)];
            VoxelChunk c1 = world.Chunks[new ChunkCoord(1, 0, 0)];
            Assert.Equal(2, c0.SolidCount, "Chunk (0,0,0) SolidCount");
            Assert.Equal(0, c0.MinLocalY, "Chunk (0,0,0) MinLocalY");
            Assert.Equal(9, c0.MaxLocalY, "Chunk (0,0,0) MaxLocalY");

            // Remove top voxel -> MaxLocalY updates in O(1) to 0.
            world.SetVoxel(new VoxelCoord(15, 9, 5), VoxelCell.Air);
            Assert.Equal(0, c0.MaxLocalY, "MaxLocalY updated to 0 after removing top voxel");

            // Clear dirty flags and mutate boundary voxel (15,0,5) -> neighbor chunk (1,0,0) must become MeshDirty!
            world.DirtyChunks.Clear();
            c0.MarkClean();
            c1.MarkClean();

            world.SetVoxel(new VoxelCoord(15, 0, 5), VoxelCell.Air, recordMutation: true, simTime: 1.0f);
            Assert.True(world.DirtyChunks.Contains(new ChunkCoord(0, 0, 0)), "Chunk (0,0,0) marked dirty");
            Assert.True(world.DirtyChunks.Contains(new ChunkCoord(1, 0, 0)), "Neighbor chunk (1,0,0) marked dirty across seam");
            Assert.True(c1.MeshDirty, "Neighbor chunk MeshDirty = true for seamless cross-chunk faces & AO");
            Assert.Equal(1, world.SolidVoxelCount, "SolidVoxelCount == 1");

            // AllocateUnitId cycles 1..65535 without ever returning 0.
            world.ClearAll();
            ushort firstId = world.AllocateUnitId();
            Assert.Equal((ushort)1, firstId, "First allocated UnitId must be 1");
            for (int i = 0; i < 66000; i++)
            {
                Assert.NotEqual((ushort)0, world.AllocateUnitId(), "AllocateUnitId must never return 0");
            }

            // 3D DDA Raycast hits negative coordinates with exact face normal and misses empty air.
            world.ClearAll();
            var target = new VoxelCoord(-14, 5, -9);
            world.SetVoxel(target, VoxelCell.Create(VoxelMaterial.Concrete));
            Vector3 targetCenter = VoxelConstants.VoxelCenterToWorld(target);

            VoxelRaycastHit hit = world.Raycast(targetCenter + new Vector3(4.5f, 0f, 0f), new Vector3(-1f, 0f, 0f), 12f);
            Assert.True(hit.Hit, "DDA Raycast must hit target voxel");
            Assert.Equal(target, hit.Coord, "DDA hit voxel coordinate");
            Assert.Equal(new VoxelCoord(1, 0, 0), hit.Normal, "DDA hit face normal (+X)");
            Assert.Equal(VoxelMaterial.Concrete, hit.Cell.Material, "DDA hit cell material");

            VoxelRaycastHit miss = world.Raycast(targetCenter + new Vector3(4.5f, 2.0f, 0f), new Vector3(-1f, 0f, 0f), 12f);
            Assert.False(miss.Hit, "Ray passing above voxel must miss");

            return "boundary dirty + O(1) Y-bounds + 66k UnitId wrap + negative-coord DDA verified";
        });

        runner.Run(Suite, "Brick mortar-seam whole-brick separation (medium blast) vs. mid-brick fracture (heavy blast)", () =>
        {
            var world = new VoxelWorldCore();
            // Build a 12x6x2 running-bond wall of individual 3x1x2 bricks (each with unique UnitId).
            for (int y = 0; y < 6; y++)
            {
                int xOff = (y & 1) == 1 ? 1 : 0;
                for (int x = xOff; x < 12; x += 3)
                {
                    ushort uid = world.AllocateUnitId();
                    for (int dx = 0; dx < 3 && x + dx < 12; dx++)
                    {
                        for (int dz = 0; dz < 2; dz++)
                        {
                            world.SetVoxel(new VoxelCoord(x + dx, y, dz), VoxelCell.Create(VoxelMaterial.Brick, uid));
                        }
                    }
                }
            }

            // Add a Glass window pane outside solid blast radius (within 1.45x overpressure glass shatter ring).
            ushort glassUid = world.AllocateUnitId();
            for (int y = 0; y < 4; y++)
            {
                for (int x = 22; x < 26; x++)
                {
                    world.SetVoxel(new VoxelCoord(x, y, 0), VoxelCell.Create(VoxelMaterial.Glass, glassUid));
                }
            }

            int intactCount = world.SolidVoxelCount;
            Vector3 blastCenter = VoxelConstants.VoxelCenterToWorld(new VoxelCoord(6, 3, 1));
            var clusters = new List<DetachedVoxelCluster>();

            // Medium pressure (145 kPa: > 58 kPa MortarSeamThresholdKpa, < 215 kPa InternalFractureKpa).
            int medBroken = VoxelDestructionSolver.ApplyBlast(
                world, blastCenter, radiusMeters: 1.75f, peakPressureKpa: 145f, impulseStrength: 9f, simTime: 1.0f, clusters);

            int medEmitted = 0;
            int wholeBricks = 0;
            int internalBricks = 0;
            int glassShards = 0;
            foreach (var c in clusters)
            {
                medEmitted += c.Voxels.Length;
                if (c.IsWholeBrickUnit) wholeBricks++;
                if (c.FromInternalFracture && c.DominantMaterial == VoxelMaterial.Brick) internalBricks++;
                if (c.DominantMaterial == VoxelMaterial.Glass) glassShards++;
            }

            Assert.Greater(medBroken, 0, "Medium blast must dislodge bricks");
            Assert.Equal(intactCount - world.SolidVoxelCount, medBroken, "Removed voxel delta must match returned count");
            Assert.Equal(medBroken, medEmitted, "100% voxel conservation on medium blast");
            Assert.Greater(wholeBricks, 0, "Medium blast must pop whole bricks along mortar seams");
            Assert.Equal(0, internalBricks, "Medium blast (<215 kPa) must NOT mid-brick shatter intact bricks");
            Assert.Greater(glassShards, 0, "Wide-radius blast overpressure must shatter Glass pane");

            // Rewind to intact wall and apply HEAVY blast core (480 kPa >> 215 kPa InternalFractureKpa).
            world.RewindToTime(0.0f);
            Assert.Equal(intactCount, world.SolidVoxelCount, "Rewind restored intact wall before heavy blast");
            clusters.Clear();

            int heavyBroken = VoxelDestructionSolver.ApplyBlast(
                world, blastCenter, radiusMeters: 1.5f, peakPressureKpa: 480f, impulseStrength: 14f, simTime: 2.0f, clusters);

            int heavyEmitted = 0;
            int heavyInternal = 0;
            foreach (var c in clusters)
            {
                heavyEmitted += c.Voxels.Length;
                if (c.FromInternalFracture && c.DominantMaterial == VoxelMaterial.Brick) heavyInternal++;
            }

            Assert.Equal(intactCount - world.SolidVoxelCount, heavyBroken, "Heavy blast delta matches");
            Assert.Equal(heavyBroken, heavyEmitted, "100% voxel conservation on heavy blast");
            Assert.Greater(heavyInternal, 0, "Heavy blast core must shatter right through bricks mid-body");
            Assert.LessOrEqual(clusters.Count, VoxelDestructionSolver.MaxClustersPerBlast, "Cluster count stays within blast cap");

            return $"medium: {wholeBricks} whole bricks + {glassShards} glass shards; heavy: {heavyInternal} mid-brick shatter clusters (100% conserved)";
        });

        runner.Run(Suite, "Material durability hierarchy (Glass < WoodPlank < Brick < Concrete < StructuralSteel) under identical blast", () =>
        {
            int RunPanelBlast(VoxelMaterial mat, out int stressedRemaining)
            {
                var w = new VoxelWorldCore();
                const int width = 24;
                const int height = 12;
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        for (int z = 0; z < 2; z++)
                        {
                            ushort uid = (mat == VoxelMaterial.Brick || mat == VoxelMaterial.WoodPlank || mat == VoxelMaterial.Glass)
                                ? (ushort)(1 + (y * 8) + (x / 3))
                                : (ushort)0;
                            w.SetVoxel(new VoxelCoord(x, y, z), VoxelCell.Create(mat, uid));
                        }
                    }
                }

                var outCl = new List<DetachedVoxelCluster>();
                int broken = VoxelDestructionSolver.ApplyBlast(
                    w,
                    VoxelConstants.VoxelCenterToWorld(new VoxelCoord(width / 2, height / 2, 1)),
                    radiusMeters: 1.65f,
                    peakPressureKpa: 240f,
                    impulseStrength: 10f,
                    simTime: 1.0f,
                    outCl);

                int conserved = 0;
                for (int i = 0; i < outCl.Count; i++) conserved += outCl[i].Voxels.Length;
                Assert.Equal(broken, conserved, $"{mat} blast 100% voxel conservation");

                stressedRemaining = 0;
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        for (int z = 0; z < 2; z++)
                        {
                            VoxelCell c = w.GetVoxel(new VoxelCoord(x, y, z));
                            if (c.IsSolid && c.IsStressed) stressedRemaining++;
                        }
                    }
                }

                return broken;
            }

            int glassBroken = RunPanelBlast(VoxelMaterial.Glass, out _);
            int woodBroken = RunPanelBlast(VoxelMaterial.WoodPlank, out _);
            int brickBroken = RunPanelBlast(VoxelMaterial.Brick, out _);
            int concreteBroken = RunPanelBlast(VoxelMaterial.Concrete, out int concreteStressed);
            int steelBroken = RunPanelBlast(VoxelMaterial.StructuralSteel, out _);

            Assert.Greater(glassBroken, woodBroken, $"Glass ({glassBroken}) must break > WoodPlank ({woodBroken})");
            Assert.Greater(woodBroken, brickBroken, $"WoodPlank ({woodBroken}) must break > Brick ({brickBroken})");
            Assert.Greater(brickBroken, concreteBroken, $"Brick ({brickBroken}) must break > Concrete ({concreteBroken})");
            Assert.Greater(concreteBroken, steelBroken, $"Concrete ({concreteBroken}) must break > StructuralSteel ({steelBroken})");
            Assert.Equal(0, steelBroken, "StructuralSteel must resist a 240 kPa blast without breaking");

            return $"broken @240kPa (576-vox panel): Glass={glassBroken} > Wood={woodBroken} > Brick={brickBroken} > Concrete={concreteBroken} (+{concreteStressed} stressed) > Steel={steelBroken}";
        });

        runner.Run(Suite, "Intact 4-building Showcase City: 0 floating voxels, 0 overloaded macro-cells, 0 stressed voxels", () =>
        {
            var world = new VoxelWorldCore();
            VoxelShowcaseLayout layout = VoxelArchitectureBuilder.StampShowcaseCity(world);
            Assert.Greater(layout.TotalVoxelsStamped, 60000, "Showcase city should stamp substantial micro-voxel detail");
            Assert.Equal(layout.TotalVoxelsStamped, world.SolidVoxelCount, "Stamped voxel count must match world SolidVoxelCount");

            var detached = new List<DetachedVoxelCluster>();
            var swConn = Stopwatch.StartNew();
            int floating = VoxelStructuralSolver.SolveConnectivity(world, null, simTime: 0f, detached);
            swConn.Stop();

            Assert.Equal(0, floating, $"All 4 intact buildings must have 0 floating voxels (got {floating})");
            Assert.Equal(0, detached.Count, "No clusters should detach on intact city");

            var swWeight = Stopwatch.StartNew();
            int collapsed = VoxelStructuralSolver.SolveWeightAndPressure(
                world, Array.Empty<ExternalWeightLoad>(), simTime: 0f, detached, out int overloaded);
            swWeight.Stop();

            Assert.Equal(0, overloaded, $"Intact unloaded showcase city must have 0 overloaded macro-cells (got {overloaded})");
            Assert.Equal(0, collapsed, "Intact unloaded showcase city must have 0 collapsed voxels");

            int stressed = 0;
            foreach (VoxelChunk ch in world.Chunks.Values)
            {
                for (int i = 0; i < ch.Cells.Length; i++)
                {
                    if (ch.Cells[i].IsSolid && ch.Cells[i].IsStressed) stressed++;
                }
            }
            Assert.Equal(0, stressed, $"Intact unloaded showcase city must have 0 stressed voxels (got {stressed})");

            // Warm benchmark measurements
            swConn.Restart();
            VoxelStructuralSolver.SolveConnectivity(world, null, simTime: 0.1f, detached);
            swConn.Stop();
            runner.RecordBenchmark("VoxelStructural.Connectivity", $"{world.SolidVoxelCount} vox", swConn.Elapsed.TotalMilliseconds, "ms", "< 40 ms");

            swWeight.Restart();
            VoxelStructuralSolver.SolveWeightAndPressure(world, Array.Empty<ExternalWeightLoad>(), simTime: 0.1f, detached, out _);
            swWeight.Stop();
            runner.RecordBenchmark("VoxelStructural.WeightPressure", $"{world.ChunkCount} chunks", swWeight.Elapsed.TotalMilliseconds, "ms", "< 100 ms");

            return $"{layout.TotalVoxelsStamped} vox ({world.ChunkCount} chunks): 0 floating, 0 overloaded, 0 stressed (conn={swConn.Elapsed.TotalMilliseconds:F1}ms, weight={swWeight.Elapsed.TotalMilliseconds:F1}ms)";
        });

        runner.Run(Suite, "Weight & pressure collapse: 3.5t Anvil collapses Cabin/Warehouse roofs; Bridge holds 3.5t & buckles at 8t; Tower collapses on missing columns", () =>
        {
            var world = new VoxelWorldCore();
            VoxelShowcaseLayout layout = VoxelArchitectureBuilder.StampShowcaseCity(world);
            int intactVoxels = world.SolidVoxelCount;
            var detached = new List<DetachedVoxelCluster>();

            // 1. 3.5t Metal Anvil resting on Timber Cabin roof -> collapses!
            VoxelRaycastHit cabinHit = world.Raycast(new Vector3(layout.CabinCenter.X, 12f, layout.CabinCenter.Z), -Vector3.UnitY, 15f);
            Assert.True(cabinHit.Hit, "Raycast must find Timber Cabin roof");
            int cabinCollapsed = VoxelStructuralSolver.SolveWeightAndPressure(
                world,
                new[] { new ExternalWeightLoad(cabinHit.WorldPoint, 0.95f, 3500f * 9.81f) },
                simTime: 1.0f, detached, out int cabinOver);
            Assert.Greater(cabinOver, 0, "3.5t Anvil on Cabin roof must overload macro-cells");
            Assert.Greater(cabinCollapsed, 0, "3.5t Anvil on Cabin roof must collapse roof voxels");

            world.RewindToTime(0.0f);
            Assert.Equal(intactVoxels, world.SolidVoxelCount, "Rewind restored city after Cabin test");

            // 2. 3.5t Metal Anvil resting on Brick Warehouse roof -> collapses!
            detached.Clear();
            VoxelRaycastHit whHit = world.Raycast(new Vector3(layout.WarehouseRoofDropPoint.X, 12f, layout.WarehouseRoofDropPoint.Z), -Vector3.UnitY, 15f);
            Assert.True(whHit.Hit, "Raycast must find Brick Warehouse roof");
            int whCollapsed = VoxelStructuralSolver.SolveWeightAndPressure(
                world,
                new[] { new ExternalWeightLoad(whHit.WorldPoint, 0.95f, 3500f * 9.81f) },
                simTime: 2.0f, detached, out int whOver);
            Assert.Greater(whOver, 0, "3.5t Anvil on Warehouse roof must overload macro-cells");
            Assert.Greater(whCollapsed, 0, "3.5t Anvil on Warehouse roof must collapse roof voxels");

            world.RewindToTime(0.0f);

            // 3. Intact Steel Truss Bridge holds a gently resting 3.5t anvil, but buckles under an 8.0t mega-anvil!
            detached.Clear();
            VoxelRaycastHit bridgeDeckHit = world.Raycast(new Vector3(layout.BridgeMidspanDropPoint.X, 5.5f, layout.BridgeMidspanDropPoint.Z), -Vector3.UnitY, 6f);
            Assert.True(bridgeDeckHit.Hit, "Raycast must find Bridge road deck");
            int bridge35 = VoxelStructuralSolver.SolveWeightAndPressure(
                world,
                new[] { new ExternalWeightLoad(bridgeDeckHit.WorldPoint, 0.95f, 3500f * 9.81f) },
                simTime: 3.0f, detached, out int bridge35Over);
            Assert.Equal(0, bridge35Over, "Intact Steel Truss Bridge must hold resting 3.5t anvil");
            Assert.Equal(0, bridge35, "Zero collapse on intact bridge under 3.5t anvil");

            int bridge80 = VoxelStructuralSolver.SolveWeightAndPressure(
                world,
                new[] { new ExternalWeightLoad(bridgeDeckHit.WorldPoint, 0.95f, 8000f * 9.81f) },
                simTime: 3.5f, detached, out int bridge80Over);
            Assert.Greater(bridge80Over, 0, "8.0t Mega-Anvil mid-span must overload Steel Truss Bridge deck");
            Assert.Greater(bridge80, 0, "8.0t Mega-Anvil mid-span must buckle deck");

            world.RewindToTime(0.0f);

            // 4. Removing 2 adjacent ground-floor columns on 4-Story Office Tower triggers real structural collapse!
            detached.Clear();
            VoxelDestructionSolver.ApplyBlast(world, new Vector3(-10.5f, 1.5f, -2.5f), 2.8f, 950f, 12f, 4.0f, detached);
            VoxelDestructionSolver.ApplyBlast(world, new Vector3(-14.5f, 1.5f, -2.5f), 2.8f, 950f, 12f, 4.0f, detached);
            int towerCollapse = VoxelStructuralSolver.SolveWeightAndPressure(
                world, Array.Empty<ExternalWeightLoad>(), simTime: 4.1f, detached, out int towerOver);
            Assert.Greater(towerOver, 0, "Removing 2 Office Tower columns must overload remaining structure");
            Assert.Greater(towerCollapse, 0, "Overloaded Office Tower must shed/collapse unsupported concrete");

            world.RewindToTime(0.0f);

            // 5. Destroying the Steel Truss Bridge left stone pier MUST snap the unsupported 16m bridge span at its root hinge!
            detached.Clear();
            VoxelDestructionSolver.ApplyBlast(world, new Vector3(0.35f, 1.35f, -15.75f), 4.9f, 551.0f, 440f, 5.0f, detached);
            VoxelStructuralSolver.SolveConnectivity(world, null, simTime: 5.0f, detached, recentVoidCenter: new Vector3(0.35f, 1.35f, -15.75f));
            int pierCollapse = VoxelStructuralSolver.SolveWeightAndPressure(
                world, Array.Empty<ExternalWeightLoad>(), simTime: 5.1f, detached, out int pierOver);
            Assert.Greater(pierOver, 0, "Missing left pier must overload cantilevered bridge span");
            Assert.Greater(pierCollapse, 2500, $"Missing left pier must snap and drop overhanging steel bridge span (got -{pierCollapse} vox)");

            return $"Cabin(-{cabinCollapsed}), Warehouse(-{whCollapsed}), Bridge 3.5t(0)/8t(-{bridge80})/NoPier(-{pierCollapse}), Tower(-{towerCollapse})";
        });

        runner.Run(Suite, "Kinetic Metal Anvil floor-by-floor smash-through penetration with real energy deduction & 100% conservation", () =>
        {
            var world = new VoxelWorldCore();
            VoxelShowcaseLayout layout = VoxelArchitectureBuilder.StampShowcaseCity(world);
            int beforeCount = world.SolidVoxelCount;

            VoxelRaycastHit roofHit = world.Raycast(new Vector3(layout.TowerRoofDropPoint.X, 20f, layout.TowerRoofDropPoint.Z), -Vector3.UnitY, 25f);
            Assert.True(roofHit.Hit, "Raycast must find Office Tower roof");

            float anvilY = roofHit.WorldPoint.Y;
            float speed = 14.5f;
            float firstImpactSpeedBefore = speed;
            float firstImpactSpeedAfter = speed;
            bool sawDeceleration = false;
            int totalBroken = 0;
            int punchedSteps = 0;
            var clusters = new List<DetachedVoxelCluster>();

            for (int step = 0; step < 96 && anvilY > 0.2f; step++)
            {
                float speedIn = speed;
                bool punched = VoxelDestructionSolver.ApplyAnvilPenetration(
                    world,
                    new Vector3(layout.TowerRoofDropPoint.X, anvilY, layout.TowerRoofDropPoint.Z),
                    new Vector3(0.775f, 0.48f, 0.48f),
                    massKg: 3500f,
                    downwardSpeedMps: speedIn,
                    simTime: 1.0f + step * 0.02f,
                    clusters,
                    out float remSpeed,
                    out int broken);

                if (broken > 0)
                {
                    if (!sawDeceleration)
                    {
                        firstImpactSpeedBefore = speedIn;
                        firstImpactSpeedAfter = remSpeed;
                        sawDeceleration = remSpeed < speedIn;
                    }
                    totalBroken += broken;
                    speed = remSpeed;
                    if (punched) punchedSteps++;
                    if (!punched && remSpeed < 0.4f) break;
                }
                else
                {
                    speed = MathF.Sqrt(speed * speed + 2f * 9.81f * VoxelConstants.VoxelSize);
                }

                anvilY -= VoxelConstants.VoxelSize;
            }

            int emittedVox = 0;
            for (int i = 0; i < clusters.Count; i++) emittedVox += clusters[i].Voxels.Length;

            Assert.True(sawDeceleration, $"Anvil must lose kinetic energy on impact ({firstImpactSpeedBefore:F2} -> {firstImpactSpeedAfter:F2} m/s)");
            Assert.Greater(punchedSteps, 3, "3.5t Anvil must punch floor-by-floor through multiple slabs");
            Assert.Greater(totalBroken, 200, "Anvil must smash substantial concrete+rebar volume");
            Assert.Less(anvilY, 6.0f, $"Anvil must penetrate deep into lower stories (finalY={anvilY:F2}m)");
            Assert.Equal(beforeCount - world.SolidVoxelCount, totalBroken, "World voxel delta matches totalBroken");
            Assert.Equal(totalBroken, emittedVox, "100% voxel conservation on kinetic anvil penetration");

            // Verify slow anvil (2.0 m/s) is arrested by thick StructuralSteel without punching through!
            var steelWorld = new VoxelWorldCore();
            for (int x = -4; x <= 4; x++)
                for (int z = -4; z <= 4; z++)
                    for (int y = 0; y < 3; y++)
                        steelWorld.SetVoxel(new VoxelCoord(x, y, z), VoxelCell.Create(VoxelMaterial.StructuralSteel));

            var steelOut = new List<DetachedVoxelCluster>();
            bool punchedSteel = VoxelDestructionSolver.ApplyAnvilPenetration(
                steelWorld,
                new Vector3(0f, 0.375f, 0f),
                new Vector3(0.5f, 0.4f, 0.5f),
                massKg: 1500f,
                downwardSpeedMps: 2.0f,
                simTime: 5.0f,
                steelOut,
                out _,
                out int steelBroken);
            Assert.False(punchedSteel, "Slow 1.5t anvil at 2 m/s must NOT punch through StructuralSteel");
            Assert.Equal(0, steelBroken, "Zero StructuralSteel voxels broken at low 2 m/s impact");

            return $"3.5t anvil punched {punchedSteps} steps, {totalBroken} vox conserved, reached Y={anvilY:F2}m (slow steel arrest verified)";
        });

        runner.Run(Suite, "Dynamic island ground-slam secondary fracture (mortar-seam split vs. mid-brick shatter, 100% conservation)", () =>
        {
            var voxels = new List<(VoxelCoord WorldCoord, VoxelCell Cell)>();
            ushort uid = 1;
            for (int by = 0; by < 2; by++)
            {
                for (int bx = 0; bx < 2; bx++)
                {
                    for (int dx = 0; dx < 3; dx++)
                    {
                        for (int dz = 0; dz < 2; dz++)
                        {
                            voxels.Add((new VoxelCoord(bx * 3 + dx, by, dz), VoxelCell.Create(VoxelMaterial.Brick, uid)));
                        }
                    }
                    uid++;
                }
            }

            DetachedVoxelCluster wallChunk = VoxelDestructionSolver.BuildClusterFromVoxels(voxels, Vector3.Zero, Vector3.Zero);
            var subClusters = new List<DetachedVoxelCluster>();

            bool split = VoxelDestructionSolver.TryFractureDynamicIsland(
                wallChunk.Voxels, wallChunk.WorldOrigin, wallChunk.LocalComOffset, wallChunk.TotalMassKg,
                impactSpeedMps: 9.0f, impactNormal: Vector3.UnitY, subClusters);

            Assert.True(split, "4-brick chunk slamming at 9 m/s must split along mortar seams");
            Assert.Equal(4, subClusters.Count, "4-brick chunk must split cleanly into 4 whole bricks");
            int conserved = 0;
            foreach (var sub in subClusters)
            {
                conserved += sub.Voxels.Length;
                Assert.True(sub.IsWholeBrickUnit, "Each mortar-split brick must be flagged IsWholeBrickUnit");
            }
            Assert.Equal(24, conserved, "100% voxel conservation on mortar-seam island split");

            // Single brick survives moderate impact (8.5 m/s) but shatters mid-brick at extreme speed (18 m/s)!
            DetachedVoxelCluster singleBrick = subClusters[0];
            var medSub = new List<DetachedVoxelCluster>();
            Assert.False(VoxelDestructionSolver.TryFractureDynamicIsland(
                singleBrick.Voxels, singleBrick.WorldOrigin, singleBrick.LocalComOffset, singleBrick.TotalMassKg,
                impactSpeedMps: 8.5f, impactNormal: Vector3.UnitY, medSub),
                "Single whole brick must survive 8.5 m/s impact without splitting");

            var hardSub = new List<DetachedVoxelCluster>();
            bool hardSplit = VoxelDestructionSolver.TryFractureDynamicIsland(
                singleBrick.Voxels, singleBrick.WorldOrigin, singleBrick.LocalComOffset, singleBrick.TotalMassKg,
                impactSpeedMps: 18.0f, impactNormal: Vector3.UnitY, hardSub);
            int hardConserved = 0;
            foreach (var s in hardSub)
            {
                hardConserved += s.Voxels.Length;
                Assert.True(s.FromInternalFracture, "Mid-brick slam chips must be flagged FromInternalFracture");
            }
            Assert.True(hardSplit && hardSub.Count >= 2, "Single brick must shatter mid-brick at 18 m/s");
            Assert.Equal(singleBrick.Voxels.Length, hardConserved, "100% voxel conservation on mid-brick shatter");

            return $"4-brick mortar split -> 4 intact bricks (24/24); 18m/s single-brick shatter -> {hardSub.Count} chips ({hardConserved}/{singleBrick.Voxels.Length})";
        });

        runner.Run(Suite, "Voxel fire: wood charring to CharredWood, burn-out to Air, masonry soot (fireproof) & chimney drop", () =>
        {
            var world = new VoxelWorldCore();
            // Grounded wooden platform (y=0..3) carrying a heavy Cut Stone + Brick chimney cap (y=4..7) above it.
            for (int y = 0; y <= 3; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    for (int z = 0; z < 4; z++)
                    {
                        world.SetVoxel(new VoxelCoord(x, y, z), VoxelCell.Create(VoxelMaterial.WoodPlank, unitId: (ushort)(1 + y)));
                    }
                }
            }
            for (int y = 4; y <= 7; y++)
            {
                for (int x = 1; x <= 2; x++)
                {
                    for (int z = 1; z <= 2; z++)
                    {
                        VoxelMaterial m = y <= 5 ? VoxelMaterial.Brick : VoxelMaterial.Stone;
                        world.SetVoxel(new VoxelCoord(x, y, z), VoxelCell.Create(m, unitId: (ushort)(20 + y)));
                    }
                }
            }

            var fire = new VoxelFireSolver();
            int ignited = fire.IgniteArea(world, VoxelConstants.VoxelCenterToWorld(new VoxelCoord(1, 1, 1)), 0.75f, 2.4f, simTime: 1.0f);
            Assert.Greater(ignited, 0, "Fire must ignite wood platform");
            Assert.Greater(fire.BurningVoxelCount, 0, "BurningVoxelCount > 0");

            var burnedOut = new List<VoxelCoord>();
            var flames = new List<Vector3>();
            var smokes = new List<Vector3>();
            bool sawCharredWood = false;
            bool masonryEverIgnited = false;
            int maxMasonrySoot = 0;

            for (int step = 0; step < 300; step++) // 15s simulation
            {
                flames.Clear();
                smokes.Clear();
                fire.Step(world, dt: 0.05f, simTime: 1.05f + step * 0.05f, windDir: new Vector3(1f, 0f, 0f), windSpeed: 5.0f, burnedOut, flames, smokes);

                for (int y = 0; y <= 7; y++)
                {
                    for (int x = 0; x < 4; x++)
                    {
                        for (int z = 0; z < 4; z++)
                        {
                            VoxelCell c = world.GetVoxel(new VoxelCoord(x, y, z));
                            if (c.Material == VoxelMaterial.CharredWood) sawCharredWood = true;
                            if (c.Material == VoxelMaterial.Brick || c.Material == VoxelMaterial.Stone)
                            {
                                if (c.IsBurning) masonryEverIgnited = true;
                                if (c.SootLevel > maxMasonrySoot) maxMasonrySoot = c.SootLevel;
                            }
                        }
                    }
                }

                // Stop once all wood supports at y=0..3 have burned through.
                if (burnedOut.Count >= 64) break;
            }

            Assert.True(sawCharredWood, "Burning wood must convert to CharredWood past CharLevel >= 11");
            Assert.False(masonryEverIgnited, "Fireproof Brick/Stone masonry must NEVER ignite");
            Assert.Greater(maxMasonrySoot, 0, "Adjacent Brick/Stone masonry must accumulate soot (SootLevel >= 1)");
            Assert.Greater(burnedOut.Count, 40, $"Wood base must burn completely to Air (burnedOut={burnedOut.Count})");

            // Connectivity solver must now drop the unsupported Stone/Brick chimney!
            var dropped = new List<DetachedVoxelCluster>();
            int droppedVoxels = VoxelStructuralSolver.SolveConnectivity(world, null, simTime: 16.0f, dropped);
            Assert.GreaterOrEqual(droppedVoxels, 16, $"Unsupported 16-voxel Brick/Stone chimney must detach and drop (dropped={droppedVoxels})");

            return $"burnedOut={burnedOut.Count}, sawCharredWood=true, masonrySoot={maxMasonrySoot}, chimneyDropped={droppedVoxels} vox";
        });

        runner.Run(Suite, "VoxelGreedyMesher: cross-chunk seamless culling, corner AO [0.42..1.0], glass separation & <=24 box colliders", () =>
        {
            var world = new VoxelWorldCore();
            // 1. Cross-chunk seam: place two flush Brick voxels at (15,0,0) and (16,0,0).
            world.SetVoxel(new VoxelCoord(15, 0, 0), VoxelCell.Create(VoxelMaterial.Brick, 1, colorVar: 128));
            world.SetVoxel(new VoxelCoord(16, 0, 0), VoxelCell.Create(VoxelMaterial.Brick, 2, colorVar: 128));

            VoxelMeshData chunk0Mesh = VoxelGreedyMesher.BuildChunkMesh(world, new ChunkCoord(0, 0, 0), buildColliders: true);
            Assert.True(chunk0Mesh.HasOpaque, "Chunk 0 must emit opaque faces");

            // Must emit ZERO +X faces at x == 2.0m (seam between vx=15 and vx=16 is occluded!).
            int seamFaces = 0;
            for (int i = 0; i < chunk0Mesh.OpaqueNormals.Length; i++)
            {
                if (chunk0Mesh.OpaqueNormals[i].X > 0.5f && chunk0Mesh.OpaquePositions[i].X > 1.99f)
                {
                    seamFaces++;
                }
            }
            Assert.Equal(0, seamFaces, "Zero internal faces allowed on cross-chunk seam (+X at x=2.0m)");

            // 2. Baked 4-neighbor corner AO on a concave L-step + Glass surface separation!
            world.ClearAll();
            for (int x = 0; x < 4; x++)
                for (int z = 0; z < 4; z++)
                    world.SetVoxel(new VoxelCoord(x, 0, z), VoxelCell.Create(VoxelMaterial.Concrete, 0, colorVar: 128));
            // Vertical wall creating a concave inside corner on top of y=0 slab!
            for (int y = 1; y <= 3; y++)
                for (int z = 0; z < 4; z++)
                    world.SetVoxel(new VoxelCoord(0, y, z), VoxelCell.Create(VoxelMaterial.Concrete, 0, colorVar: 128));
            // Translucent Glass pane directly in front of the opaque concrete wall.
            for (int y = 1; y <= 2; y++)
                for (int z = 1; z <= 2; z++)
                    world.SetVoxel(new VoxelCoord(1, y, z), VoxelCell.Create(VoxelMaterial.Glass, 5));

            VoxelMeshData aoGlassMesh = VoxelGreedyMesher.BuildChunkMesh(world, new ChunkCoord(0, 0, 0), buildColliders: true);
            Assert.True(aoGlassMesh.HasOpaque && aoGlassMesh.HasGlass, "Both opaque and separate glass surfaces must be generated");

            float minAo = float.MaxValue;
            float maxAo = float.MinValue;
            for (int i = 0; i < aoGlassMesh.OpaqueColors.Length; i++)
            {
                float ao = aoGlassMesh.OpaqueColors[i].W;
                Assert.InRange(ao, 0.41f, 1.01f, "Vertex AO must stay strictly within [0.42..1.0]");
                if (ao < minAo) minAo = ao;
                if (ao > maxAo) maxAo = ao;
            }
            Assert.Less(minAo, 0.90f, $"Concave inside corner must produce darkened AO (<0.90, got {minAo:F2})");
            Assert.Near(1.0f, maxAo, 0.01f, "Unoccluded exterior corners must have AO == 1.0");

            // 3. Complex 3D checkerboard (> 100 disjoint voxels) must coalesce cleanly into <= 24 BoxColliders!
            world.ClearAll();
            for (int x = 0; x < 12; x += 2)
                for (int y = 0; y < 8; y += 2)
                    for (int z = 0; z < 12; z += 2)
                        world.SetVoxel(new VoxelCoord(x, y, z), VoxelCell.Create(VoxelMaterial.Brick));

            VoxelMeshData lacyMesh = VoxelGreedyMesher.BuildChunkMesh(world, new ChunkCoord(0, 0, 0), buildColliders: true);
            Assert.Greater(lacyMesh.ColliderBoxes.Length, 0, "Lacy chunk must produce collider boxes");
            Assert.LessOrEqual(lacyMesh.ColliderBoxes.Length, VoxelGreedyMesher.MaxColliderBoxes,
                $"Collider boxes must be capped <= {VoxelGreedyMesher.MaxColliderBoxes} (got {lacyMesh.ColliderBoxes.Length})");

            // 4. Local dynamic island mesh centers cleanly around localComOffset!
            var dynVox = new (VoxelCoord LocalCoord, VoxelCell Cell)[]
            {
                (new VoxelCoord(0, 0, 0), VoxelCell.Create(VoxelMaterial.Brick, 1)),
                (new VoxelCoord(1, 0, 0), VoxelCell.Create(VoxelMaterial.Brick, 1)),
            };
            Vector3 comOffset = new(VoxelConstants.VoxelSize, VoxelConstants.VoxelSize * 0.5f, VoxelConstants.VoxelSize * 0.5f);
            VoxelMeshData dynMesh = VoxelGreedyMesher.BuildLocalGridMesh(dynVox, new VoxelCoord(2, 1, 1), comOffset, buildColliders: true);
            Assert.True(dynMesh.HasOpaque && dynMesh.ColliderBoxes.Length == 1, "2-voxel brick merges to 1 exact collider box");
            Assert.Near(0f, dynMesh.ColliderBoxes[0].CenterLocal.X, 1e-4f, "Dynamic box collider centered at COM X=0");

            return $"0 seam faces, AO=[{minAo:F2}..{maxAo:F2}], glass={aoGlassMesh.GlassIndices.Length / 3} tris, lacy colliders={lacyMesh.ColliderBoxes.Length}/24";
        });

        runner.Run(Suite, "Lossless 15s Time Rewind: RewindToTime + CommitAtTime + Prune + Fire.RewindSync restore 100% exact cells", () =>
        {
            var world = new VoxelWorldCore();
            VoxelShowcaseLayout layout = VoxelArchitectureBuilder.StampShowcaseCity(world);
            int initialCount = world.SolidVoxelCount;
            var initialByBuilding = world.SnapshotSolidCountByBuilding();

            var fire = new VoxelFireSolver();
            var clusters = new List<DetachedVoxelCluster>();
            var burned = new List<VoxelCoord>();
            var flames = new List<Vector3>();
            var smokes = new List<Vector3>();

            // Sequence of multi-system destruction from t=2.0s .. t=12.0s:
            // (a) Heavy blast on Brick Warehouse wall at t=2.0s
            VoxelDestructionSolver.ApplyBlast(world, layout.WarehouseCenter + new Vector3(0f, 1.5f, 3.0f), 2.5f, 420f, 12f, simTime: 2.0f, clusters);
            VoxelStructuralSolver.SolveConnectivity(world, null, simTime: 2.1f, clusters);

            // (b) Kinetic Anvil smash into Office Tower roof at t=4.0s
            VoxelRaycastHit towerRoof = world.Raycast(new Vector3(layout.TowerRoofDropPoint.X, 20f, layout.TowerRoofDropPoint.Z), -Vector3.UnitY, 25f);
            VoxelDestructionSolver.ApplyAnvilPenetration(
                world, towerRoof.WorldPoint, new Vector3(0.775f, 0.48f, 0.48f), 8000f, 15.0f, simTime: 4.0f, clusters, out _, out _);

            // (c) Fire ignition & 6 seconds of burning on Timber Cabin (t=6.0s .. t=12.0s)
            VoxelRaycastHit cabinWall = world.Raycast(new Vector3(layout.CabinCenter.X, 1.5f, layout.CabinCenter.Z + 5.0f), -Vector3.UnitZ, 8f);
            fire.IgniteArea(world, cabinWall.WorldPoint, 1.65f, 2.6f, simTime: 6.0f);
            for (int s = 0; s < 120; s++)
            {
                flames.Clear();
                smokes.Clear();
                fire.Step(world, 0.05f, 6.05f + s * 0.05f, Vector3.UnitX, 5.0f, burned, flames, smokes);
            }

            int damagedCount = world.SolidVoxelCount;
            Assert.Less(damagedCount, initialCount - 400, $"Combined blast+anvil+fire must remove substantial voxels (delta={initialCount - damagedCount})");
            Assert.Greater(fire.BurningVoxelCount, 0, "Cabin must still be actively burning before rewind");

            // Partial rewind to t=3.0s -> restores Anvil & Fire, keeps Warehouse blast!
            world.RewindToTime(3.0f);
            fire.RewindSync(world);
            Assert.Equal(0, fire.BurningVoxelCount, "Partial rewind to t=3.0s extinguishes t=6.0s fire");
            Assert.Equal(0, fire.ActiveVoxelCount, "Partial rewind to t=3.0s clears heated voxels from t=6.0s");
            Assert.Greater(world.SolidVoxelCount, damagedCount, "Partial rewind restores Anvil & Fire voxels");
            Assert.Less(world.SolidVoxelCount, initialCount, "Partial rewind retains t=2.0s Warehouse blast");

            // Full rewind to t=0.5s + CommitAtTime -> restores 100.000% of original Showcase City!
            world.CommitAtTime(0.5f);
            fire.RewindSync(world);

            Assert.Equal(initialCount, world.SolidVoxelCount, $"Full rewind must restore 100% solid voxels ({world.SolidVoxelCount}/{initialCount})");
            Assert.Equal(0, world.MutationCount, "CommitAtTime(0.5f) must truncate all future mutations");
            Assert.Equal(0, fire.BurningVoxelCount, "Zero burning voxels after full rewind");
            Assert.Equal(0, fire.ActiveVoxelCount, "Zero active heated voxels after full rewind");

            var restoredByBuilding = world.SnapshotSolidCountByBuilding();
            foreach (var kvp in initialByBuilding)
            {
                Assert.True(restoredByBuilding.TryGetValue(kvp.Key, out int afterBldg), $"Building {kvp.Key} present after rewind");
                Assert.Equal(kvp.Value, afterBldg, $"Building {kvp.Key} exact voxel count restored");
            }

            // Verify PruneMutationsOlderThan keeps 15s sliding window bounded.
            world.SetVoxel(new VoxelCoord(0, 0, 0), VoxelCell.Create(VoxelMaterial.Brick), recordMutation: true, simTime: 1.0f);
            world.SetVoxel(new VoxelCoord(0, 0, 0), VoxelCell.Air, recordMutation: true, simTime: 18.0f);
            int pruned = world.PruneMutationsOlderThan(3.0f);
            Assert.Equal(1, pruned, "PruneMutationsOlderThan prunes aged mutation outside 15s window");
            Assert.Equal(1, world.MutationCount, "Recent mutation inside 15s window retained");

            return $"restored {initialCount - damagedCount} demolished+burned voxels -> 100% exact per-building match ({initialCount}/{initialCount})";
        });

        runner.Run(Suite, "Zero-air-bloat hollow room colliders + 3D multi-bay Office Tower collapse & 7.5 m/s slab fracture", () =>
        {
            // 1. Hollow 24x16x24 (3m x 2m x 3m) concrete office bay with recessed glass windows + jagged fracture edge
            var roomVoxels = new List<(VoxelCoord LocalCoord, VoxelCell Cell)>(1400);
            for (int x = 0; x < 24; x++)
            {
                for (int z = 0; z < 24; z++)
                {
                    // Floor slab (y = 0..1)
                    roomVoxels.Add((new VoxelCoord(x, 0, z), VoxelCell.Create(VoxelMaterial.Concrete, 1)));
                    roomVoxels.Add((new VoxelCoord(x, 1, z), VoxelCell.Create(VoxelMaterial.Concrete, 1)));

                    bool perimeter = x == 0 || x == 23 || z == 0 || z == 23;
                    if (!perimeter) continue;

                    for (int y = 2; y < 16; y++)
                    {
                        bool inWindowOpening = y >= 5 && y <= 12 &&
                                               ((x >= 6 && x <= 17 && (z == 0 || z == 23)) ||
                                                (z >= 6 && z <= 17 && (x == 0 || x == 23)));
                        if (inWindowOpening)
                        {
                            roomVoxels.Add((new VoxelCoord(x, y, z), VoxelCell.Create(VoxelMaterial.Glass, 2)));
                        }
                        else
                        {
                            // Jagged fracture teeth along the top edge (y=15) to force > 48 greedy boxes before coalescing
                            if (y == 15 && ((x + z) & 1) == 0) continue;
                            roomVoxels.Add((new VoxelCoord(x, y, z), VoxelCell.Create(VoxelMaterial.Concrete, 1)));
                        }
                    }
                }
            }

            DetachedVoxelCluster roomCluster = VoxelDestructionSolver.BuildClusterFromVoxels(roomVoxels, Vector3.Zero, Vector3.Zero);
            VoxelMeshData roomMesh = VoxelGreedyMesher.BuildLocalGridMesh(
                roomCluster.Voxels,
                new VoxelCoord(24, 16, 24),
                roomCluster.LocalComOffset,
                buildColliders: true);

            Assert.Greater(roomMesh.ColliderBoxes.Length, 3, "Hollow concrete bay must retain multiple distinct wall/floor colliders");
            Assert.LessOrEqual(roomMesh.ColliderBoxes.Length, VoxelGreedyMesher.MaxIslandColliderBoxes,
                $"Island colliders must stay <= {VoxelGreedyMesher.MaxIslandColliderBoxes} (got {roomMesh.ColliderBoxes.Length})");

            // Center of empty interior room (12, 8, 12) must NEVER lie inside any collider box!
            Vector3 roomCenterLocal = new Vector3(12.0f, 8.0f, 12.0f) * VoxelConstants.VoxelSize - roomCluster.LocalComOffset;
            // Center of front glass window opening (12, 8, 0.5) must NOT be blocked by fragile glass on an opaque concrete island!
            Vector3 windowCenterLocal = new Vector3(12.0f, 8.5f, 0.5f) * VoxelConstants.VoxelSize - roomCluster.LocalComOffset;

            for (int i = 0; i < roomMesh.ColliderBoxes.Length; i++)
            {
                VoxelColliderBox cb = roomMesh.ColliderBoxes[i];
                Vector3 half = cb.SizeMeters * 0.5f;
                bool hitsRoomCenter =
                    MathF.Abs(roomCenterLocal.X - cb.CenterLocal.X) < half.X - 0.01f &&
                    MathF.Abs(roomCenterLocal.Y - cb.CenterLocal.Y) < half.Y - 0.01f &&
                    MathF.Abs(roomCenterLocal.Z - cb.CenterLocal.Z) < half.Z - 0.01f;
                Assert.False(hitsRoomCenter, $"Collider box {i} bridged across empty room interior!");

                bool hitsWindowOpening =
                    MathF.Abs(windowCenterLocal.X - cb.CenterLocal.X) < half.X - 0.01f &&
                    MathF.Abs(windowCenterLocal.Y - cb.CenterLocal.Y) < half.Y - 0.01f &&
                    MathF.Abs(windowCenterLocal.Z - cb.CenterLocal.Z) < half.Z - 0.01f;
                Assert.False(hitsWindowOpening, $"Collider box {i} sealed glass window opening on opaque concrete island!");
            }

            // Pure glass shard still keeps exact glass colliders
            var glassOnly = new (VoxelCoord, VoxelCell)[]
            {
                (new VoxelCoord(0, 0, 0), VoxelCell.Create(VoxelMaterial.Glass, 7)),
                (new VoxelCoord(1, 0, 0), VoxelCell.Create(VoxelMaterial.Glass, 7)),
            };
            VoxelMeshData pureGlassMesh = VoxelGreedyMesher.BuildLocalGridMesh(
                glassOnly, new VoxelCoord(2, 1, 1), new Vector3(0.125f, 0.0625f, 0.0625f), buildColliders: true);
            Assert.Equal(1, pureGlassMesh.ColliderBoxes.Length, "Pure-glass shard must still generate exact collider box");

            // 2. Undercut entire 4-story Office Tower base -> splits into multiple 3D structural bays (not giant cages!)
            var world = new VoxelWorldCore();
            VoxelShowcaseLayout layout = VoxelArchitectureBuilder.StampShowcaseCity(world);
            int towerBefore = layout.OfficeTowerVoxels;

            var baseVoxelsToCut = new List<VoxelCoord>(2048);
            const byte towerBuildingId = 3;
            foreach (var kvp in world.Chunks)
            {
                ChunkCoord cc = kvp.Key;
                if (cc.Y != 0) continue;
                VoxelChunk chunk = kvp.Value;
                int baseX = cc.X * VoxelConstants.ChunkSize;
                int baseZ = cc.Z * VoxelConstants.ChunkSize;
                for (int ly = 0; ly <= 2; ly++)
                {
                    for (int lz = 0; lz < VoxelConstants.ChunkSize; lz++)
                    {
                        for (int lx = 0; lx < VoxelConstants.ChunkSize; lx++)
                        {
                            VoxelCell cell = chunk.Get(lx, ly, lz);
                            if (cell.IsSolid && cell.BuildingId == towerBuildingId)
                                baseVoxelsToCut.Add(new VoxelCoord(baseX + lx, ly, baseZ + lz));
                        }
                    }
                }
            }
            for (int i = 0; i < baseVoxelsToCut.Count; i++)
                world.SetVoxel(baseVoxelsToCut[i], VoxelCell.Air);

            var detachedBays = new List<DetachedVoxelCluster>(32);
            VoxelStructuralSolver.SolveConnectivity(world, null, simTime: 1.0f, detachedBays);

            int detachedSum = 0;
            int maxBayVoxels = 0;
            DetachedVoxelCluster? testConcreteBay = null;
            for (int i = 0; i < detachedBays.Count; i++)
            {
                int vc = detachedBays[i].Voxels.Length;
                detachedSum += vc;
                if (vc > maxBayVoxels) maxBayVoxels = vc;
                if (testConcreteBay == null && vc >= 240 && detachedBays[i].DominantMaterial == VoxelMaterial.Concrete)
                    testConcreteBay = detachedBays[i];
            }

            Assert.Equal(towerBefore - baseVoxelsToCut.Count, detachedSum, "100% voxel conservation on full Office Tower undercut collapse");
            Assert.GreaterOrEqual(detachedBays.Count, 8, $"Full 4-story Tower must split into >= 8 3D structural bays (got {detachedBays.Count})");
            Assert.NotNull(testConcreteBay, "Tower collapse must yield at least one hefty concrete bay (>= 240 vox)");

            // 3. Falling concrete bay slamming at real gravity speed (7.5 m/s) fractures cleanly into cohesive sub-slabs!
            var slamSubs = new List<DetachedVoxelCluster>(8);
            bool bayFractured = VoxelDestructionSolver.TryFractureDynamicIsland(
                testConcreteBay!.Voxels,
                testConcreteBay.WorldOrigin,
                testConcreteBay.LocalComOffset,
                testConcreteBay.TotalMassKg,
                impactSpeedMps: 7.5f,
                impactNormal: Vector3.UnitY,
                slamSubs);
            Assert.True(bayFractured && slamSubs.Count >= 2, $"Concrete tower bay ({testConcreteBay.Voxels.Length} vox) must fracture on 7.5 m/s slam (got {slamSubs.Count} subs)");
            int subSum = 0;
            foreach (var sub in slamSubs) subSum += sub.Voxels.Length;
            Assert.Equal(testConcreteBay.Voxels.Length, subSum, "100% voxel conservation on concrete bay slam fracture");

            return $"hollow room={roomMesh.ColliderBoxes.Length}/48 tight boxes (0 air-bloat), tower collapse={detachedBays.Count} bays (max={maxBayVoxels} vox), 7.5m/s bay slam -> {slamSubs.Count} slabs";
        });

        runner.Run(Suite, "Connected Glass Ripple Cascade: whole window bay & rooftop skylight mullion hops, concrete boundary stop & lossless rewind", () =>
        {
            var world = new VoxelWorldCore();
            VoxelArchitectureBuilder.StampShowcaseCity(world);
            int initialCount = world.SolidVoxelCount;

            // Locate an exact Floor 2 front (+Z) left curtain-wall glass voxel on the Office Tower (buildingId=3, vx in [-144..-119], vy in [28..42])
            VoxelCoord baySeed = default;
            bool foundBaySeed = false;
            int frontZ = int.MinValue;
            foreach (var kvp in world.Chunks)
            {
                ChunkCoord cc = kvp.Key;
                VoxelChunk chunk = kvp.Value;
                int bx = cc.X * VoxelConstants.ChunkSize;
                int by = cc.Y * VoxelConstants.ChunkSize;
                int bz = cc.Z * VoxelConstants.ChunkSize;
                for (int ly = 0; ly < VoxelConstants.ChunkSize; ly++)
                {
                    int vy = by + ly;
                    if (vy < 28 || vy > 42) continue;
                    for (int lx = 0; lx < VoxelConstants.ChunkSize; lx++)
                    {
                        int vx = bx + lx;
                        if (vx < -144 || vx > -119) continue;
                        for (int lz = 0; lz < VoxelConstants.ChunkSize; lz++)
                        {
                            VoxelCell cell = chunk.Get(lx, ly, lz);
                            if (cell.BuildingId == 3 && cell.Material == VoxelMaterial.Glass)
                            {
                                int vz = bz + lz;
                                if (vz > frontZ)
                                {
                                    frontZ = vz;
                                    baySeed = new VoxelCoord(vx, vy, vz);
                                    foundBaySeed = true;
                                }
                            }
                        }
                    }
                }
            }
            Assert.True(foundBaySeed, "Must find a Floor 2 front curtain-wall Glass voxel on Office Tower");

            // Break the single seed voxel at t=1.0s and collect connected cascade waves
            VoxelCell seedCell = world.GetVoxel(baySeed);
            ushort seedPaneId = seedCell.UnitId;
            world.SetVoxel(baySeed, VoxelCell.Air, recordMutation: true, simTime: 1.0f);

            var waves = new List<List<VoxelCoord>>(6);
            int bayCascadeCount = VoxelDestructionSolver.CollectConnectedGlassCascadeWaves(
                world,
                new[] { baySeed },
                waves,
                maxVoxels: 1024,
                maxWaves: 6);

            Assert.GreaterOrEqual(waves.Count, 2, $"Full 6-pane curtain bay must ripple across >= 2 ordered waves (got {waves.Count})");
            Assert.GreaterOrEqual(bayCascadeCount, 120, $"6-pane curtain bay must cascade >= 120 glass voxels (got {bayCascadeCount})");

            // Verify mullion-hop spanned all 6 panes AND strictly stopped at concrete columns (vx > -119) and floor slabs (vy > 44 or vy < 24)
            var bayUnitIds = new HashSet<ushort> { seedPaneId };
            int adjacentBayLeaks = 0;
            int otherFloorLeaks = 0;
            for (int w = 0; w < waves.Count; w++)
            {
                foreach (VoxelCoord c in waves[w])
                {
                    VoxelCell cell = world.GetVoxel(c);
                    Assert.Equal(VoxelMaterial.Glass, cell.Material, "Cascade wave must only target Glass voxels");
                    bayUnitIds.Add(cell.UnitId);
                    if (c.X > -119) adjacentBayLeaks++;
                    if (c.Y < 24 || c.Y > 44) otherFloorLeaks++;
                }
            }
            Assert.GreaterOrEqual(bayUnitIds.Count, 6, $"Mullion hop must cascade across all 6 curtain-wall panes (got {bayUnitIds.Count} panes)");
            Assert.Equal(0, adjacentBayLeaks, "Cascade must strictly stop at 4-voxel Concrete columns separating adjacent bays");
            Assert.Equal(0, otherFloorLeaks, "Cascade must strictly stop at 3-voxel Concrete floor slabs separating stories");

            // Telegraph stress ahead and shatter all waves sequentially with 100% voxel conservation
            var waveClusters = new List<DetachedVoxelCluster>(18);
            int totalWaveBroken = 0;
            for (int w = 0; w < waves.Count; w++)
            {
                if (w + 1 < waves.Count)
                {
                    foreach (VoxelCoord ahead in waves[w + 1])
                    {
                        VoxelCell sc = world.GetVoxel(ahead);
                        if (sc.Material == VoxelMaterial.Glass && !sc.IsStressed)
                        {
                            sc.IsStressed = true;
                            world.SetVoxel(ahead, sc, recordMutation: true, simTime: 1.0f + w * 0.025f);
                        }
                    }
                }

                totalWaveBroken += VoxelDestructionSolver.ShatterGlassWave(
                    world,
                    waves[w],
                    VoxelConstants.VoxelCenterToWorld(baySeed),
                    Vector3.UnitZ,
                    impulseSpeed: 5.5f,
                    simTime: 1.02f + w * 0.025f,
                    waveClusters);
            }

            Assert.Equal(bayCascadeCount, totalWaveBroken, "Every wave glass voxel must shatter cleanly");
            int shardVoxelSum = 0;
            foreach (var cl in waveClusters) shardVoxelSum += cl.Voxels.Length;
            Assert.Equal(totalWaveBroken, shardVoxelSum, "100% glass voxel conservation into flying shard clusters");

            // Also verify Office Tower 3x3 rooftop skylight (vy == 93) cascades across all 9 panes via 1-voxel SheetMetal bars!
            VoxelCoord skySeed = default;
            bool foundSky = false;
            foreach (var kvp in world.Chunks)
            {
                ChunkCoord cc = kvp.Key;
                int by = cc.Y * VoxelConstants.ChunkSize;
                if (93 < by || 93 >= by + VoxelConstants.ChunkSize) continue;
                VoxelChunk chunk = kvp.Value;
                int ly = 93 - by;
                int bx = cc.X * VoxelConstants.ChunkSize;
                int bz = cc.Z * VoxelConstants.ChunkSize;
                for (int lz = 0; lz < VoxelConstants.ChunkSize && !foundSky; lz++)
                {
                    for (int lx = 0; lx < VoxelConstants.ChunkSize && !foundSky; lx++)
                    {
                        VoxelCell c = chunk.Get(lx, ly, lz);
                        if (c.BuildingId == 3 && c.Material == VoxelMaterial.Glass)
                        {
                            skySeed = new VoxelCoord(bx + lx, 93, bz + lz);
                            foundSky = true;
                        }
                    }
                }
            }
            Assert.True(foundSky, "Must locate Office Tower rooftop skylight Glass voxel at vy=93");

            ushort skySeedPane = world.GetVoxel(skySeed).UnitId;
            world.SetVoxel(skySeed, VoxelCell.Air, recordMutation: true, simTime: 2.0f);
            var skyWaves = new List<List<VoxelCoord>>(6);
            int skyCascadeCount = VoxelDestructionSolver.CollectConnectedGlassCascadeWaves(world, new[] { skySeed }, skyWaves);

            var skyPanes = new HashSet<ushort> { skySeedPane };
            foreach (var sw in skyWaves)
            {
                foreach (VoxelCoord c in sw)
                {
                    Assert.Equal(93, c.Y, "Skylight cascade must stay on the rooftop skylight plane (vy=93)");
                    skyPanes.Add(world.GetVoxel(c).UnitId);
                }
            }
            Assert.Equal(9, skyPanes.Count, $"Rooftop 3x3 skylight cascade must shatter all 9 panes (got {skyPanes.Count})");
            Assert.GreaterOrEqual(skyCascadeCount, 300, $"Skylight cascade must include >= 300 glass voxels (got {skyCascadeCount})");

            // Full Time Rewind must restore 100% of glass cells with IsStressed == false
            world.CommitAtTime(0.5f);
            Assert.Equal(initialCount, world.SolidVoxelCount, $"Rewind must restore 100% voxels ({world.SolidVoxelCount}/{initialCount})");
            VoxelCell restoredSeed = world.GetVoxel(baySeed);
            Assert.Equal(VoxelMaterial.Glass, restoredSeed.Material, "Seed curtain-wall glass voxel restored by rewind");
            Assert.False(restoredSeed.IsStressed, "Restored glass voxel must have IsStressed cleared");
            VoxelCell restoredLast = world.GetVoxel(waves[^1][^1]);
            Assert.Equal(VoxelMaterial.Glass, restoredLast.Material, "Final ripple wave glass voxel restored by rewind");
            Assert.False(restoredLast.IsStressed, "Final ripple wave glass voxel IsStressed cleared by rewind");

            return $"curtain bay={bayCascadeCount} vox ({bayUnitIds.Count} panes, {waves.Count} waves, 0 concrete leaks), skylight={skyCascadeCount} vox (9/9 panes), 100% rewind";
        });

        runner.Run(Suite, "God Hand Voxel Rip: cohesive brick-bounded carry chunk, glass-frame cascade trigger & lossless rewind", () =>
        {
            var world = new VoxelWorldCore();
            VoxelShowcaseLayout layout = VoxelArchitectureBuilder.StampShowcaseCity(world);
            int initialCount = world.SolidVoxelCount;

            // 1. Rip a cohesive structural chunk out of the Brick Warehouse front wall
            VoxelRaycastHit wallHit = world.Raycast(
                new Vector3(layout.WarehouseCenter.X, 1.8f, layout.WarehouseCenter.Z + 8.0f),
                -Vector3.UnitZ,
                12.0f);
            Assert.True(wallHit.Hit, "Raycast must hit Brick Warehouse front wall");

            var rippedClusters = new List<DetachedVoxelCluster>(4);
            var brokenGlass = new List<VoxelCoord>(32);
            int rippedCount = VoxelDestructionSolver.RipVoxelCluster(
                world,
                wallHit.Coord,
                pullImpulse: new Vector3(0f, 3.5f, 10.0f),
                radiusMeters: 1.05f,
                simTime: 1.5f,
                rippedClusters,
                outBrokenGlassCoords: brokenGlass);

            Assert.InRange(rippedCount, 20, 220, $"God Hand wall rip must extract cohesive carryable chunk [20..220] vox (got {rippedCount})");
            Assert.Equal(1, rippedClusters.Count, "God Hand masonry rip must emit 1 unified carryable cluster");
            Assert.Equal(rippedCount, rippedClusters[0].Voxels.Length, "100% voxel conservation on God Hand wall rip");
            Assert.Equal(initialCount - rippedCount, world.SolidVoxelCount, "World solid voxel count matches ripped delta");

            // 2. Rip directly on a recessed Office Tower curtain-wall glass voxel -> shatters & triggers bay cascade!
            VoxelCoord towerGlass = default;
            bool foundTowerGlass = false;
            foreach (var kvp in world.Chunks)
            {
                ChunkCoord cc = kvp.Key;
                int bx = cc.X * VoxelConstants.ChunkSize;
                int by = cc.Y * VoxelConstants.ChunkSize;
                int bz = cc.Z * VoxelConstants.ChunkSize;
                VoxelChunk chunk = kvp.Value;
                for (int ly = 0; ly < VoxelConstants.ChunkSize && !foundTowerGlass; ly++)
                {
                    int vy = by + ly;
                    if (vy < 30 || vy > 40) continue;
                    for (int lx = 0; lx < VoxelConstants.ChunkSize && !foundTowerGlass; lx++)
                    {
                        int vx = bx + lx;
                        if (vx < -144 || vx > -119) continue;
                        for (int lz = 0; lz < VoxelConstants.ChunkSize && !foundTowerGlass; lz++)
                        {
                            VoxelCell cell = chunk.Get(lx, ly, lz);
                            if (cell.BuildingId == 3 && cell.Material == VoxelMaterial.Glass)
                            {
                                towerGlass = new VoxelCoord(vx, vy, bz + lz);
                                foundTowerGlass = true;
                            }
                        }
                    }
                }
            }
            Assert.True(foundTowerGlass, "Must locate Office Tower glass voxel for God Hand rip test");

            var glassClusters = new List<DetachedVoxelCluster>(4);
            var glassSeeds = new List<VoxelCoord>(64);
            int rippedGlass = VoxelDestructionSolver.RipVoxelCluster(
                world,
                towerGlass,
                pullImpulse: new Vector3(0f, 1.5f, 8.0f),
                radiusMeters: 0.9f,
                simTime: 2.0f,
                glassClusters,
                outBrokenGlassCoords: glassSeeds);

            Assert.Greater(rippedGlass, 0, "Ripping Glass must immediately shatter initial patch");
            Assert.Equal(rippedGlass, glassSeeds.Count, "Every ripped glass voxel must seed connected glass cascade");

            var followWaves = new List<List<VoxelCoord>>(6);
            int cascadeAfterRip = VoxelDestructionSolver.CollectConnectedGlassCascadeWaves(world, glassSeeds.ToArray(), followWaves);
            Assert.Greater(cascadeAfterRip, 60, $"Ripping window glass must trigger connected cascade across remaining bay ({cascadeAfterRip} vox)");

            // 3. Rewind restores 100% of ripped masonry + glass!
            world.CommitAtTime(0.5f);
            Assert.Equal(initialCount, world.SolidVoxelCount, "Rewind restores 100% of God Hand ripped voxels");

            return $"wall rip={rippedCount} vox ({rippedClusters[0].DominantMaterial}, {rippedClusters[0].TotalMassKg:F0} kg), glass rip={rippedGlass} -> cascade={cascadeAfterRip} vox, 100% rewind";
        });

        runner.Run(Suite, "Throwable Dynamite: exact ballistic throw arc, 2.0s fuse burn, compact wall breach (< barrel) & lossless rewind", () =>
        {
            // 1. Exact closed-form parabolic arc hits aimed target for both standard throw and right-click close lob
            Vector3 camPos = new(24f, 18f, 24f);
            Vector3 wallTarget = new(14.3f, 2.1f, 5.2f);

            foreach (bool shortLob in new[] { false, true })
            {
                Vector3 origin = DestructionSandbox.Tools.DynamiteThrowMath.ComputeThrowOrigin(wallTarget, camPos, shortLob);
                Vector3 vel = DestructionSandbox.Tools.DynamiteThrowMath.SolveBallisticThrow(origin, wallTarget, shortLob, out float flightT);
                Assert.InRange(flightT, 0.35f, 0.85f, $"Dynamite flight time must leave >1.15s of 2.0s fuse for bounce/roll (got {flightT:F2}s)");

                Vector3 landed = DestructionSandbox.Tools.DynamiteThrowMath.SampleArcPoint(origin, vel, flightT);
                float err = Vector3.Distance(landed, wallTarget);
                Assert.Less(err, 0.01f, $"Ballistic throw (shortLob={shortLob}) must reach aimed target cleanly (err={err:F4}m)");
            }

            // 2. Fuse burn fraction monotonically shrinks from 1.0 -> 0.5 -> 0.0 over 2.0s
            Assert.Near(1.0f, DestructionSandbox.Tools.DynamiteThrowMath.EvaluateFuseFraction(2.0f), 1e-4f, "Fresh fuse == 1.0");
            Assert.Near(0.5f, DestructionSandbox.Tools.DynamiteThrowMath.EvaluateFuseFraction(1.0f), 1e-4f, "Mid-fuse == 0.5");
            Assert.Near(0.0f, DestructionSandbox.Tools.DynamiteThrowMath.EvaluateFuseFraction(0.0f), 1e-4f, "Detonation fuse == 0.0");

            // 3. Compact 2x-punch dynamite explosion (exact 2.15m radius, 350 dmg / 310 impulse) punches deep through brick & concrete while staying strictly smaller than an Explosive Barrel (3.95m)!
            Assert.Near(2.15f, DestructionSandbox.Tools.DynamiteThrowMath.BlastRadiusMeters, 1e-4f, "Dynamite radius must remain compact at 2.15m");
            Assert.Near(350.0f, DestructionSandbox.Tools.DynamiteThrowMath.StructuralDamage, 1e-3f, "Dynamite structural damage should be 2x stronger (350)");
            Assert.Near(310.0f, DestructionSandbox.Tools.DynamiteThrowMath.BlastImpulse, 1e-3f, "Dynamite blast impulse should be 2x stronger (310)");

            var dynWorld = new VoxelWorldCore();
            VoxelShowcaseLayout layout = VoxelArchitectureBuilder.StampShowcaseCity(dynWorld);
            int initialCount = dynWorld.SolidVoxelCount;
            Vector3 blastPt = new(14.32f, 2.05f, 5.95f);

            var dynClusters = new List<DetachedVoxelCluster>(18);
            var dynGlass = new List<VoxelCoord>(64);
            int dynBroken = VoxelDestructionSolver.ApplyBlast(
                dynWorld,
                blastPt,
                DestructionSandbox.Tools.DynamiteThrowMath.BlastRadiusMeters,
                Math.Clamp(DestructionSandbox.Tools.DynamiteThrowMath.StructuralDamage * 1.45f, 80f, 560f),
                Math.Clamp(4.0f + DestructionSandbox.Tools.DynamiteThrowMath.BlastImpulse * 0.020f, 5f, 12.5f),
                simTime: 2.0f,
                dynClusters,
                outBrokenGlassCoords: dynGlass);

            Assert.Greater(dynBroken, 600, $"2x-stronger Dynamite must carve a deep compact brick breach (got {dynBroken} vox)");
            Assert.Greater(dynGlass.Count, 0, "Dynamite near East window must trigger connected glass cascade seeds");

            // Compare against full Explosive Barrel blast at the exact same spot
            var barrelWorld = new VoxelWorldCore();
            VoxelArchitectureBuilder.StampShowcaseCity(barrelWorld);
            var barrelClusters = new List<DetachedVoxelCluster>(18);
            int barrelBroken = VoxelDestructionSolver.ApplyBlast(
                barrelWorld, blastPt, 3.95f, 265f * 1.45f, 9.5f, simTime: 2.0f, barrelClusters);
            Assert.Less(dynBroken, barrelBroken, $"Dynamite breach ({dynBroken}) must remain strictly smaller than Explosive Barrel ({barrelBroken})");

            // 4. Lossless Time Rewind restores 100% of dynamite blast voxels
            dynWorld.CommitAtTime(0.5f);
            Assert.Equal(initialCount, dynWorld.SolidVoxelCount, "Rewind must restore 100% of Dynamite blast voxels");

            return $"arc err<0.01m, fuse=2.0s, r=2.15m (2x punch), compact breach={dynBroken} vox (< barrel {barrelBroken} vox), glass seeds={dynGlass.Count}, 100% rewind";
        });

        runner.Run(Suite, "Antimatter Bomb: small-start progressive contact erasure, collapse gravity pull, shrinking particles & lossless rewind", () =>
        {
            // 1. Overhead drop altitude & monotonic downward fall kinematics
            float dropY = DestructionSandbox.Tools.AntimatterMath.ComputeDropAltitude(2.0f);
            Assert.Greater(dropY, 12.0f, $"Antimatter drop altitude should be cleanly overhead (got {dropY:F2}m)");
            Vector3 p0 = DestructionSandbox.Tools.AntimatterMath.EvaluateDropPosition(new Vector3(5f, dropY, 3f), 0f);
            Vector3 pMid = DestructionSandbox.Tools.AntimatterMath.EvaluateDropPosition(new Vector3(5f, dropY, 3f), 0.35f);
            Vector3 pLate = DestructionSandbox.Tools.AntimatterMath.EvaluateDropPosition(new Vector3(5f, dropY, 3f), 0.70f);
            Assert.Greater(p0.Y, pMid.Y, "Bomb must fall downward");
            Assert.Greater(pMid.Y, pLate.Y, "Bomb must accelerate downward");

            // 2. Starts smallish (0.24R) -> expands smoothly to full coverage (>= 1.0R) -> collapses to 0 with strong inward gravity pull!
            float r = DestructionSandbox.Tools.AntimatterMath.DefaultRadiusMeters;
            float dur = DestructionSandbox.Tools.AntimatterMath.VortexDurationSec;
            float sStart = DestructionSandbox.Tools.AntimatterMath.EvaluateVortexCoreScale(0.0f, r, dur);
            float sPeak = DestructionSandbox.Tools.AntimatterMath.EvaluateVortexCoreScale(dur * DestructionSandbox.Tools.AntimatterMath.GrowthPeakNormalized, r, dur);
            float sMid = DestructionSandbox.Tools.AntimatterMath.EvaluateVortexCoreScale(dur * 0.65f, r, dur);
            float sEnd = DestructionSandbox.Tools.AntimatterMath.EvaluateVortexCoreScale(dur, r, dur);
            Assert.Less(sStart, r * 0.35f, $"Sphere must start smallish (got {sStart:F2}m vs R={r:F2}m)");
            Assert.Greater(sStart, r * 0.15f, "Starting sphere should be visibly smallish, not zero");
            Assert.Greater(sPeak, r * 1.00f, $"Sphere must expand to cover >= 100% of deletion radius (got {sPeak:F2}m)");
            Assert.Greater(sMid, r * 0.40f, "Sphere collapses progressively through mid-contraction");
            Assert.Near(0f, sEnd, 1e-4f, "Sphere must collapse completely to 0 at end");

            // Collapse gravity-pull curve is quiet during early growth and pulls forcefully inward toward voidCenter during collapse
            float pullEarly = DestructionSandbox.Tools.AntimatterMath.EvaluateCollapsePullStrength(dur * 0.15f, dur);
            float pullPeak = DestructionSandbox.Tools.AntimatterMath.EvaluateCollapsePullStrength(dur * 0.60f, dur);
            float pullEnd = DestructionSandbox.Tools.AntimatterMath.EvaluateCollapsePullStrength(dur, dur);
            Assert.Near(0f, pullEarly, 1e-4f, "No gravity suction during early growth");
            Assert.Greater(pullPeak, 0.80f, $"Strong inward pull force during collapse (got {pullPeak:F2})");
            Assert.Near(0f, pullEnd, 1e-4f, "Gravity pull ends cleanly at 0");

            Vector3 pullAccel = DestructionSandbox.Tools.AntimatterMath.ComputeGravityPullAcceleration(
                new Vector3(10f, 1f, 0f), new Vector3(4f, 2f, 0f), pullRadiusMeters: r * 3.25f, pullStrength: pullPeak);
            Assert.Less(pullAccel.X, -10.0f, $"Gravity pull must accelerate nearby bodies strongly INWARD toward void (got accel.X={pullAccel.X:F1})");

            float partEarly = DestructionSandbox.Tools.AntimatterMath.EvaluateShrinkingParticleScale(0.14f);
            float partMid = DestructionSandbox.Tools.AntimatterMath.EvaluateShrinkingParticleScale(0.55f);
            float partEnd = DestructionSandbox.Tools.AntimatterMath.EvaluateShrinkingParticleScale(1.0f);
            Assert.Near(1.0f, partEarly, 0.02f, "Black particles start full crisp size");
            Assert.Less(partMid, 0.45f, $"Black particles must quickly shrink (got {partMid:F2} at 55% age)");
            Assert.Near(0f, partEnd, 1e-4f, "Black particles must shrink to 0 and disappear");

            // 3. Progressive contact erasure: small sphere erases only core -> full sphere erases Steel+Concrete+Brick -> collapse rim pull detaches chunks INWARD!
            var world = new VoxelWorldCore();
            VoxelArchitectureBuilder.StampShowcaseCity(world);

            Vector3 steelCenter = new(0f, 3.0f, 0f);
            VoxelCoord c0 = VoxelConstants.WorldToVoxel(steelCenter);
            world.SetVoxel(c0, VoxelCell.Create(VoxelMaterial.StructuralSteel, 1), recordMutation: false, 0f);
            world.SetVoxel(new VoxelCoord(c0.X + 1, c0.Y, c0.Z), VoxelCell.Create(VoxelMaterial.Concrete, 2), recordMutation: false, 0f);
            world.SetVoxel(new VoxelCoord(c0.X, c0.Y + 1, c0.Z), VoxelCell.Create(VoxelMaterial.Brick, 3), recordMutation: false, 0f);
            int afterExtra = world.SolidVoxelCount;

            int erasedSteelTest = VoxelDestructionSolver.AnnihilateSphere(world, steelCenter, 2.0f, simTime: 1.0f);
            Assert.Greater(erasedSteelTest, 2, $"Antimatter must delete StructuralSteel + Concrete + Brick (erased={erasedSteelTest})");
            Assert.True(!world.GetVoxel(c0).IsSolid, "StructuralSteel voxel touched by black sphere must be deleted");

            // Progressive contact steps on Brick Warehouse: small start erases far fewer voxels than full expansion!
            Vector3 warehouseHit = new(13.8f, 2.2f, 5.4f);
            int erasedSmall = VoxelDestructionSolver.AnnihilateSphere(world, warehouseHit, r * 0.25f, simTime: 1.2f);
            int erasedRest = VoxelDestructionSolver.AnnihilateSphere(world, warehouseHit, r, simTime: 1.5f);
            Assert.Greater(erasedSmall, 20, $"Small starting sphere must erase touched core voxels (got {erasedSmall})");
            Assert.Greater(erasedRest, erasedSmall * 4, $"Expanding sphere must progressively erase more as it grows (small={erasedSmall}, rest={erasedRest})");

            // Collapse random clump suction:
            //   - Weak/medium materials (Brick, Wood, Glass, Shingle, SheetMetal, Interior) CAN be ripped in chunky clumps & sucked inside!
            //   - Strong structural materials (Concrete, Stone, StructuralSteel, RebarSteel, Asphalt) RESIST suction & are NEVER sucked in!
            Assert.True(VoxelDestructionSolver.CanAntimatterSuctionPullMaterial(VoxelMaterial.Brick), "Brick must be pullable by collapse suction");
            Assert.True(VoxelDestructionSolver.CanAntimatterSuctionPullMaterial(VoxelMaterial.WoodPlank), "WoodPlank must be pullable");
            Assert.True(VoxelDestructionSolver.CanAntimatterSuctionPullMaterial(VoxelMaterial.Glass), "Glass must be pullable");
            Assert.True(!VoxelDestructionSolver.CanAntimatterSuctionPullMaterial(VoxelMaterial.StructuralSteel), "StructuralSteel must resist suction");
            Assert.True(!VoxelDestructionSolver.CanAntimatterSuctionPullMaterial(VoxelMaterial.Concrete), "Concrete must resist suction");
            Assert.True(!VoxelDestructionSolver.CanAntimatterSuctionPullMaterial(VoxelMaterial.Stone), "Stone must resist suction");
            Assert.True(!VoxelDestructionSolver.CanAntimatterSuctionPullMaterial(VoxelMaterial.RebarSteel), "RebarSteel must resist suction");
            Assert.True(!VoxelDestructionSolver.CanAntimatterSuctionPullMaterial(VoxelMaterial.Asphalt), "Asphalt must resist suction");
            Assert.Near(0f, VoxelDestructionSolver.GetAntimatterSuctionPullMultiplier(VoxelMaterial.Concrete), 1e-4f, "Concrete dynamic chunks must resist inward suction");
            Assert.Near(0f, VoxelDestructionSolver.GetAntimatterSuctionPullMultiplier(VoxelMaterial.StructuralSteel), 1e-4f, "Steel dynamic chunks must resist inward suction");

            var rimClusters = new List<DetachedVoxelCluster>(12);
            int rimPulledVox = VoxelDestructionSolver.DetachAntimatterRimPull(
                world, warehouseHit, r + 0.10f, r + 2.10f, simTime: 1.8f, rimClusters, maxClusters: 6, randomSeed: 4242);
            Assert.Greater(rimClusters.Count, 0, "Collapse suction must tear loose random chunky non-strong clumps");
            Assert.Greater(rimPulledVox, rimClusters.Count * 16, $"Sucked clumps must be chunky multi-voxel clumps (got {rimPulledVox} vox across {rimClusters.Count} clumps)");
            for (int c = 0; c < rimClusters.Count; c++)
            {
                Assert.True(!VoxelDestructionSolver.IsStrongSuctionResistantMaterial(rimClusters[c].DominantMaterial),
                    $"Strong material {rimClusters[c].DominantMaterial} must NEVER be sucked in by collapse!");
            }
            Vector3 firstToVoid = warehouseHit - rimClusters[0].WorldOrigin;
            float inwardDot = Vector3.Dot(Vector3.Normalize(firstToVoid), Vector3.Normalize(rimClusters[0].InitialLinearVelocity));
            Assert.Greater(inwardDot, 0.55f, $"Pulled random clumps must fly INWARD toward collapsing center (dot={inwardDot:F2})");

            // Strong-only structure test (Steel Truss Bridge: StructuralSteel + Stone piers + Asphalt road deck -> 0 sucked in!)
            var bridgeClusters = new List<DetachedVoxelCluster>(8);
            int bridgePulledVox = VoxelDestructionSolver.DetachAntimatterRimPull(
                world, new Vector3(7.4f, 3.4f, -15.75f), 2.7f, 5.2f, simTime: 1.9f, bridgeClusters, maxClusters: 6, randomSeed: 7777);
            Assert.Equal(0, bridgePulledVox, $"Steel/Stone/Asphalt bridge must resist collapse suction completely (pulled={bridgePulledVox})");

            // 4. Lossless Time Rewind restores 100% of erased & sucked-in clump voxels
            world.CommitAtTime(0.25f);
            Assert.Equal(afterExtra, world.SolidVoxelCount, "Rewind must restore 100% of progressively erased & sucked-in Antimatter voxels");

            return $"start={sStart:F2}m->peak={sPeak:F2}m->0, pull={pullAccel.X:F1}m/s2, prog={erasedSmall}+{erasedRest} vox, clumps={rimClusters.Count} ({rimPulledVox} vox, dot={inwardDot:F2}), strongBridge=0, 100% rewind";
        });

        runner.Run(Suite, "All-Weapons Showcase Arena: 0 floating voxels & 0 overloaded macro-cells across all 5 wall materials + warehouse", () =>
        {
            var world = new VoxelWorldCore();
            WeaponShowcaseLayout layout = WeaponShowcaseArenaBuilder.StampWeaponShowcaseArena(world);
            Assert.Greater(layout.RangeWallVoxels, 15000, $"Weapon test range must stamp rich multi-material walls (got {layout.RangeWallVoxels})");
            Assert.Greater(layout.WarehouseVoxels, 15000, $"Hero brick warehouse must be stamped intact (got {layout.WarehouseVoxels})");

            var detached = new List<DetachedVoxelCluster>();
            int floating = VoxelStructuralSolver.SolveConnectivity(world, world.Chunks.Keys, simTime: 0f, detached);
            Assert.Equal(0, floating, $"Weapon showcase arena must have 0 floating voxels at startup (found {floating})");

            var weightClusters = new List<DetachedVoxelCluster>();
            VoxelStructuralSolver.SolveWeightAndPressure(
                world, Array.Empty<ExternalWeightLoad>(), simTime: 0f, weightClusters, out int overloaded);
            Assert.Equal(0, overloaded, $"Weapon showcase arena must have 0 overloaded macro-cells (found {overloaded})");
            return $"{layout.TotalVoxelsStamped:N0} vox (walls={layout.RangeWallVoxels:N0}, warehouse={layout.WarehouseVoxels:N0}): 0 floating, 0 overloaded";
        });

        runner.Run(Suite, "Remote C4: 2x TNT strength (Concrete + Steel breach), 15-charge cap, impact/force & sympathetic detonation, lossless rewind", () =>
        {
            // 1. Exact 2.0x TNT (Dynamite) strength invariants + C4Config defaults
            Assert.True(MathF.Abs(DestructionSandbox.Tools.DynamiteThrowMath.StructuralDamage * 2.0f - DestructionSandbox.Tools.C4DemolitionMath.StructuralDamage) < 0.01f, "C4 StructuralDamage must be exact 2x Dynamite");
            Assert.True(MathF.Abs(DestructionSandbox.Tools.DynamiteThrowMath.BlastImpulse * 2.0f - DestructionSandbox.Tools.C4DemolitionMath.BlastImpulse) < 0.01f, "C4 BlastImpulse must be exact 2x Dynamite");
            Assert.True(MathF.Abs(DestructionSandbox.Tools.DynamiteThrowMath.FireSplashRadius * 2.0f - DestructionSandbox.Tools.C4DemolitionMath.FireSplashRadius) < 0.01f, "C4 FireSplashRadius must be exact 2x Dynamite");
            var cfg = new DestructionSandbox.Data.C4Config();
            Assert.True(MathF.Abs(DestructionSandbox.Tools.C4DemolitionMath.StructuralDamage - cfg.StructuralDamage) < 0.01f, "C4Config.StructuralDamage matches 2x TNT");
            Assert.True(MathF.Abs(DestructionSandbox.Tools.C4DemolitionMath.BlastImpulse - cfg.BlastImpulse) < 0.01f, "C4Config.BlastImpulse matches 2x TNT");
            Assert.True(MathF.Abs(DestructionSandbox.Tools.C4DemolitionMath.BlastRadiusMeters - cfg.BlastRadius) < 0.01f, "C4Config.BlastRadius matches 3.40m");

            // 2. Hard 15-charge simultaneous placement cap
            Assert.Equal(15, DestructionSandbox.Tools.C4DemolitionMath.MaxPlacedCharges, "Max simultaneous C4 charges must be 15");
            for (int n = 0; n < 15; n++)
                Assert.True(DestructionSandbox.Tools.C4DemolitionMath.CanPlaceAnotherCharge(n), $"Placement #{n + 1} must be allowed");
            Assert.False(DestructionSandbox.Tools.C4DemolitionMath.CanPlaceAnotherCharge(15), "16th simultaneous C4 must be blocked");
            Assert.False(DestructionSandbox.Tools.C4DemolitionMath.CanPlaceAnotherCharge(16), "Excess simultaneous C4 must be blocked");

            // 3. Physical force / impact / host-shock / external impulse & sympathetic blast triggers
            Assert.False(DestructionSandbox.Tools.C4DemolitionMath.ShouldDetonateFromImpact(5.0f, 1.0f), "Gentle nudge must NOT falsely detonate C4");
            Assert.True(DestructionSandbox.Tools.C4DemolitionMath.ShouldDetonateFromImpact(12.0f, 4.2f), "Fast flying masonry chunk must detonate C4 on impact");
            Assert.True(DestructionSandbox.Tools.C4DemolitionMath.ShouldDetonateFromImpact(1500.0f, 1.5f), "Heavy Metal Anvil crush must detonate C4");
            Assert.True(DestructionSandbox.Tools.C4DemolitionMath.ShouldDetonateFromImpact(0f, 0f, hostDeltaSpeedMps: 5.5f), "Attached body slam jolt must detonate C4");
            Assert.True(DestructionSandbox.Tools.C4DemolitionMath.ShouldDetonateFromForceEvent(Vector3.Zero, 2.85f, 195f, new Vector3(1.1f, 0f, 0f)), "God Hand shockwave punch must detonate C4");
            Assert.False(DestructionSandbox.Tools.C4DemolitionMath.ShouldDetonateFromForceEvent(Vector3.Zero, 2.85f, 195f, new Vector3(4.5f, 0f, 0f)), "Far non-overlapping force must not detonate C4");

            Assert.False(DestructionSandbox.Tools.C4DemolitionMath.TryComputeSympatheticBlastDelay(Vector3.Zero, 3.4f, Vector3.Zero, out _), "Self-origin blast must not double-trigger");
            Assert.True(DestructionSandbox.Tools.C4DemolitionMath.TryComputeSympatheticBlastDelay(Vector3.Zero, 3.4f, new Vector3(2.5f, 0f, 0f), out float chainDelay), "Nearby blast must trigger sympathetic C4 chain");
            Assert.InRange(chainDelay, 0.05f, 0.14f, $"Sympathetic chain delay must be crisp [0.05..0.14]s (got {chainDelay:F3}s)");
            Assert.False(DestructionSandbox.Tools.C4DemolitionMath.TryComputeSympatheticBlastDelay(Vector3.Zero, 3.4f, new Vector3(6.5f, 0f, 0f), out _), "Blast beyond 1.35x reach must not chain-trigger");

            // 4. Head-to-head voxel demolition on identical Reinforced Concrete + Structural Steel wall: C4 vs. Dynamite
            var worldDyn = new VoxelWorldCore();
            var worldC4 = new VoxelWorldCore();
            WeaponShowcaseLayout layoutDyn = WeaponShowcaseArenaBuilder.StampWeaponShowcaseArena(worldDyn);
            WeaponShowcaseLayout layoutC4 = WeaponShowcaseArenaBuilder.StampWeaponShowcaseArena(worldC4);
            int initSolid = worldC4.SolidVoxelCount;

            // Concrete + Rebar wall center
            Vector3 concreteHit = layoutC4.DynamiteConcreteCenter + new Vector3(0f, 1.35f, 0.45f);
            float dynP = Math.Clamp(DestructionSandbox.Tools.DynamiteThrowMath.StructuralDamage * 1.45f, 80f, 1200f); // 507.5 kPa
            float c4P = Math.Clamp(DestructionSandbox.Tools.C4DemolitionMath.StructuralDamage * 1.45f, 80f, 1200f);    // 1015.0 kPa
            Assert.True(MathF.Abs(dynP * 2.0f - c4P) < 0.1f, "Effective C4 peak blast pressure must be exact 2.0x Dynamite");

            var dynClusters = new List<DetachedVoxelCluster>();
            int dynConcreteBroken = VoxelDestructionSolver.ApplyBlast(
                worldDyn, concreteHit, DestructionSandbox.Tools.DynamiteThrowMath.BlastRadiusMeters, dynP, 10.2f, simTime: 1.0f, dynClusters);

            var c4Clusters = new List<DetachedVoxelCluster>();
            int c4ConcreteBroken = VoxelDestructionSolver.ApplyBlast(
                worldC4, concreteHit, DestructionSandbox.Tools.C4DemolitionMath.BlastRadiusMeters, c4P, 16.4f, simTime: 1.0f, c4Clusters);

            Assert.Greater(c4ConcreteBroken, dynConcreteBroken * 2,
                $"C4 must demolish >2x more Reinforced Concrete than Dynamite (C4={c4ConcreteBroken} vs Dyn={dynConcreteBroken})");

            // Structural Steel wall test: Dynamite (507.5 kPa < 680 kPa steel) breaks 0; C4 (1015 kPa > 680 kPa) breaches steel!
            Vector3 steelHit = layoutC4.BarrelSteelCenter + new Vector3(0f, 1.35f, 0.35f);
            var dynSteelClusters = new List<DetachedVoxelCluster>();
            VoxelDestructionSolver.ApplyBlast(
                worldDyn, steelHit, DestructionSandbox.Tools.DynamiteThrowMath.BlastRadiusMeters, dynP, 10.2f, simTime: 1.5f, dynSteelClusters);
            int dynSteelOnly = 0;
            foreach (var cl in dynSteelClusters)
                foreach (var (_, cell) in cl.Voxels)
                    if (cell.Material == VoxelMaterial.StructuralSteel) dynSteelOnly++;

            var c4SteelClusters = new List<DetachedVoxelCluster>();
            VoxelDestructionSolver.ApplyBlast(
                worldC4, steelHit, DestructionSandbox.Tools.C4DemolitionMath.BlastRadiusMeters, c4P, 16.4f, simTime: 1.5f, c4SteelClusters);
            int c4SteelOnly = 0;
            foreach (var cl in c4SteelClusters)
                foreach (var (_, cell) in cl.Voxels)
                    if (cell.Material == VoxelMaterial.StructuralSteel) c4SteelOnly++;

            Assert.Equal(0, dynSteelOnly, $"Dynamite must not breach Structural Steel (got {dynSteelOnly})");
            Assert.Greater(c4SteelOnly, 20, $"2x-TNT C4 must breach Structural Steel at point-blank (got {c4SteelOnly} steel vox)");

            // 5. Lossless Time Rewind restores 100% of C4-demolished voxels
            worldC4.CommitAtTime(0.25f);
            Assert.Equal(initSolid, worldC4.SolidVoxelCount, "Rewind must restore 100% of C4-demolished voxels");

            return $"2x TNT (P={c4P:F0} vs {dynP:F0}kPa), Concrete={c4ConcreteBroken} vs {dynConcreteBroken} vox, Steel={c4SteelOnly} vs {dynSteelOnly} vox, cap=15, force+chain+rewind verified";
        });

        runner.Run(Suite, "Molotov & Single-Weapon Showcase Arena: 5 walls + 5 single-material mini-structures + Hero building (0 floating, 0 overloaded), arc, wall-drip splash, fire burnout & rewind", () =>
        {
            // 1. Standardized Single-Weapon Showcase Arena stability invariant
            var world = new VoxelWorldCore();
            SingleWeaponShowcaseLayout layout = WeaponShowcaseArenaBuilder.StampSingleWeaponShowcaseArena(world);
            Assert.Greater(layout.WallVoxels, 8000, $"Arena must stamp all 5 architectural walls (got {layout.WallVoxels})");
            Assert.Greater(layout.MiniStructureVoxels, 8000, $"Arena must stamp all 5 single-material mini structures (got {layout.MiniStructureVoxels})");
            Assert.Greater(layout.HeroBuildingVoxels, 25000, $"Arena must stamp full 2-story multi-material Hero building (got {layout.HeroBuildingVoxels})");

            var detached = new List<DetachedVoxelCluster>();
            int floating = VoxelStructuralSolver.SolveConnectivity(world, world.Chunks.Keys, simTime: 0f, detached);
            string floatInfo = floating == 0 ? "" : string.Join("; ", detached.ConvertAll(d => $"{d.DominantMaterial}({d.Voxels.Length}v)@{d.WorldOrigin:F1}"));
            Assert.Equal(0, floating, $"Single-weapon showcase arena must have 0 floating voxels at startup (found {floating}: {floatInfo})");

            var weightClusters = new List<DetachedVoxelCluster>();
            VoxelStructuralSolver.SolveWeightAndPressure(
                world, Array.Empty<ExternalWeightLoad>(), simTime: 0f, weightClusters, out int overloaded);
            Assert.Equal(0, overloaded, $"Single-weapon showcase arena must have 0 overloaded macro-cells at startup (found {overloaded})");

            // 2. Molotov ballistic throw arc accuracy
            Vector3 throwOrigin = new(0f, 3.0f, 20.0f);
            Vector3 woodTarget = layout.WoodWallCenter;
            Vector3 vel = DestructionSandbox.Tools.MolotovMath.SolveBallisticThrow(throwOrigin, woodTarget, shortLob: false, out float tFlight);
            Vector3 landed = DestructionSandbox.Tools.MolotovMath.SampleArcPoint(throwOrigin, vel, tFlight);
            Assert.True(Vector3.Distance(landed, woodTarget) < 0.02f, $"Molotov ballistic arc must land on target (err={Vector3.Distance(landed, woodTarget):F4}m)");

            // 3. Shatter threshold & vertical wall-drip splash pattern
            Assert.False(DestructionSandbox.Tools.MolotovMath.ShouldShatterOnImpact(10f, 0.01f), "Spawn-tick grace window must prevent instant self-shatter");
            Assert.True(DestructionSandbox.Tools.MolotovMath.ShouldShatterOnImpact(4.5f, 0.20f), "Bottle hitting wall above MinShatterSpeedMps must shatter");
            Assert.False(DestructionSandbox.Tools.MolotovMath.ShouldShatterOnImpact(1.2f, 0.12f), "Very slow brush early in flight must not prematurely shatter");

            DestructionSandbox.Tools.MolotovMath.ComputeSplashPattern(
                new Vector3(0f, 1.8f, 15.0f), new Vector3(0f, 0f, 1f),
                out Vector3 primaryWall, out Vector3 dripFloor, out bool hasWallDrip);
            Assert.True(hasWallDrip, "High impact against vertical wall must create a dripping floor puddle");
            Assert.True(dripFloor.Y < 0.2f && primaryWall.Y > 1.5f, "Wall splash must separate wall flame center and floor drip center");

            DestructionSandbox.Tools.MolotovMath.ComputeSplashPattern(
                new Vector3(0f, 0.1f, 15.0f), Vector3.UnitY,
                out _, out _, out bool hasFlatDrip);
            Assert.False(hasFlatDrip, "Flat ground shatter must not duplicate a separate wall-drip puddle");

            // 4. Molotov fire ignition & burnout on Mini Cedar Wood Cabin vs. non-flammable Mini Concrete Pavilion + lossless rewind
            int initSolid = world.SolidVoxelCount;
            var fireWood = new VoxelFireSolver();
            int ignitedWood = fireWood.IgniteArea(
                world, layout.MiniWoodCenter,
                DestructionSandbox.Tools.MolotovMath.VoxelIgniteRadiusMeters,
                DestructionSandbox.Tools.MolotovMath.VoxelHeatIntensity,
                simTime: 1.0f);
            Assert.Greater(ignitedWood, 25, $"Molotov splash on Mini Wood Cabin must ignite cedar voxels (got {ignitedWood})");

            var fireConcrete = new VoxelFireSolver();
            fireConcrete.IgniteArea(
                world, layout.MiniConcreteCenter,
                DestructionSandbox.Tools.MolotovMath.VoxelIgniteRadiusMeters,
                DestructionSandbox.Tools.MolotovMath.VoxelHeatIntensity,
                simTime: 1.0f);

            // Advance fire until wood voxels burn away while fireproof concrete loses 0 voxels
            var burnedList = new List<VoxelCoord>();
            var flameEmit = new List<Vector3>();
            var smokeEmit = new List<Vector3>();
            int burnedWood = 0;
            int burnedConcrete = 0;
            for (int step = 0; step < 60; step++)
            {
                float t = 1.25f + step * 0.25f;
                burnedList.Clear(); flameEmit.Clear(); smokeEmit.Clear();
                fireWood.Step(world, dt: 0.25f, simTime: t, Vector3.UnitX, 1.5f, burnedList, flameEmit, smokeEmit);
                burnedWood += burnedList.Count;

                burnedList.Clear(); flameEmit.Clear(); smokeEmit.Clear();
                fireConcrete.Step(world, dt: 0.25f, simTime: t, Vector3.UnitX, 1.5f, burnedList, flameEmit, smokeEmit);
                burnedConcrete += burnedList.Count;
            }
            Assert.Greater(burnedWood, 5, $"Sustained Molotov fire must char & burn through Cedar Wood mini-cabin (burned={burnedWood})");
            Assert.Equal(0, burnedConcrete, $"Non-flammable Pure Concrete mini pavilion must burn 0 voxels (burned={burnedConcrete})");

            // 5. Spreading burning oil puddle starts small (0.48m, 0.38x flame), expands smoothly EVERY 60fps frame (zero 6Hz choppiness),
            //    and keeps wall/roof/floor surfaces distinct via SurfaceNormal!
            var thermal = new DestructionSandbox.Elemental.ThermalHeatCore(DestructionSandbox.Data.SandboxDataCatalog.CreateDefaults());
            thermal.SpawnSpreadingFuelPuddle(
                Vector3.Zero,
                DestructionSandbox.Tools.MolotovMath.InitialOilRadiusMeters,
                DestructionSandbox.Tools.MolotovMath.TargetOilRadiusMeters,
                DestructionSandbox.Tools.MolotovMath.OilSpreadDurationSec,
                DestructionSandbox.Tools.MolotovMath.FuelPuddleDurationSec,
                surfaceNormal: Vector3.UnitY);
            // Vertical wall splash at same XZ must NOT merge with horizontal floor puddle
            thermal.SpawnSpreadingFuelPuddle(
                new Vector3(0f, 1.4f, 0.1f),
                0.38f, 1.45f, 2.4f, 14.0f,
                surfaceNormal: Vector3.UnitZ);
            // Elevated roof slick above same XZ must NOT merge with ground puddle
            thermal.SpawnSpreadingFuelPuddle(
                new Vector3(0f, 3.6f, 0f),
                0.42f, 1.85f, 2.8f, 14.0f,
                surfaceNormal: Vector3.UnitY);
            Assert.Equal(3, thermal.Puddles.Count, "Floor, vertical wall, and elevated roof fuel slicks must remain distinct");

            float r0 = thermal.Puddles[0].SmoothRadius;
            float g0 = thermal.Puddles[0].FireGrowthScale;
            Assert.True(r0 < 0.60f && g0 < 0.45f, $"Oil fire must start small (r0={r0:F2}m, growth={g0:F2})");
            var stepOut = new DestructionSandbox.Elemental.ThermalStepOutput();
            float prevSmooth = r0;
            // Step at 60fps (1/60s < 1/6s fixed step) and confirm SmoothRadius grows EVERY single frame!
            for (int f = 0; f < 10; f++)
            {
                thermal.Advance(1f / 60f, stepOut);
                float curSmooth = thermal.Puddles[0].SmoothRadius;
                Assert.True(curSmooth > prevSmooth + 0.001f, $"SmoothRadius must increase smoothly every 60fps frame (f={f}, prev={prevSmooth:F4}, cur={curSmooth:F4})");
                prevSmooth = curSmooth;
            }
            for (int i = 0; i < 24; i++)
                thermal.StepFixed(0.16f, stepOut);
            float rFull = thermal.Puddles[0].Radius;
            float gFull = thermal.Puddles[0].FireGrowthScale;
            Assert.True(rFull > 2.55f && gFull > 0.98f, $"Burning oil must spread & grow to full size (rFull={rFull:F2}m, growth={gFull:F2})");

            world.CommitAtTime(0.25f);
            Assert.Equal(initSolid, world.SolidVoxelCount, "Rewind must restore 100% of Molotov-burned voxels");

            return $"{layout.TotalVoxelsStamped:N0} vox (walls={layout.WallVoxels:N0}, minis={layout.MiniStructureVoxels:N0}, hero={layout.HeroBuildingVoxels:N0}): 0 floating, 0 overloaded; 3-surface oil={r0:F2}m->{rFull:F2}m (60fps smooth), woodBurned={burnedWood}, concreteBurned=0, 100% rewind";
        });

        // ---------------------------------------------------------------------
        // Test 50: All 4 Preset Maps (StudioCity, ForestValley, GlassSkyscraper, StoneCastle) —
        //          0 floating voxels, 0 overloaded macro-cells, breakable Grass/Dirt craters,
        //          tree trunk cut topple & foliage flammability, and 100% lossless rewind!
        // ---------------------------------------------------------------------
        runner.Run(Suite, "PresetMaps_All4Grounded_ForestGrassDirtCraters_TreeToppleAndBurn", () =>
        {
            var detached = new List<DetachedVoxelCluster>();
            int forestVoxels = 0, skyscraperVoxels = 0, castleVoxels = 0;

            foreach (SandboxMapKind map in new[]
            {
                SandboxMapKind.StudioCity,
                SandboxMapKind.ForestValley,
                SandboxMapKind.GlassSkyscraper,
                SandboxMapKind.StoneCastle
            })
            {
                var w = new VoxelWorldCore();
                PresetMapLayout layout = PresetMapBuilder.StampPresetMap(w, map);
                Assert.Greater(layout.TotalVoxelsStamped, 10_000, $"{map} must stamp rich micro-voxel geometry");

                detached.Clear();
                int floating = VoxelStructuralSolver.SolveConnectivity(w, null, 0f, detached);
                string floatInfo = floating == 0 ? "" : string.Join("; ", detached.ConvertAll(d => $"{d.DominantMaterial}({d.Voxels.Length}v)@{d.WorldOrigin:F1}"));
                Assert.Equal(0, floating, $"{map} must have 0 floating voxels at startup (found {floating}: {floatInfo})");

                detached.Clear();
                var diagStress = new Dictionary<VoxelCoord, float>(2048);
                VoxelStructuralSolver.SolveWeightAndPressure(w, Array.Empty<ExternalWeightLoad>(), 0f, detached, out int overloaded, outMacroStressMap: diagStress);
                string ovInfo = "";
                if (overloaded > 0)
                {
                    var hot = new List<string>();
                    foreach (var kv in diagStress)
                        if (kv.Value >= 0.999f && hot.Count < 8)
                            hot.Add($"({kv.Key.X * 0.5f:F1},{kv.Key.Y * 0.5f:F1},{kv.Key.Z * 0.5f:F1})={kv.Value:F2}");
                    ovInfo = " @ " + string.Join(", ", hot);
                }
                Assert.Equal(0, overloaded, $"{map} must have 0 overloaded macro-cells at startup (found {overloaded}{ovInfo})");

                if (map == SandboxMapKind.ForestValley) forestVoxels = layout.TotalVoxelsStamped;
                else if (map == SandboxMapKind.GlassSkyscraper) skyscraperVoxels = layout.TotalVoxelsStamped;
                else if (map == SandboxMapKind.StoneCastle) castleVoxels = layout.TotalVoxelsStamped;
            }

            // Verify Forest Valley grass & dirt floor actually craters on blast + tree topples when trunk is blasted + leaves burn!
            var forest = new VoxelWorldCore();
            PresetMapBuilder.StampPresetMap(forest, SandboxMapKind.ForestValley);
            int initForest = forest.SolidVoxelCount;

            // Open grass clearing at (vx = 0, vz = 48 -> world X = 0m, Z = 6.0m)
            Assert.Equal(VoxelMaterial.GrassTop, forest.GetVoxel(new VoxelCoord(0, 4, 48)).Material, "Forest clearing top must be GrassTop");
            Assert.Equal(VoxelMaterial.DirtSoil, forest.GetVoxel(new VoxelCoord(0, 2, 48)).Material, "Forest clearing subsoil must be DirtSoil");

            var blastClusters = new List<DetachedVoxelCluster>();
            int cratered = VoxelDestructionSolver.ApplyBlast(
                forest, new Vector3(0f, 0.75f, 6.0f), radiusMeters: 2.2f, peakPressureKpa: 320f, impulseStrength: 9.0f, simTime: 1.0f, blastClusters);
            Assert.Greater(cratered, 40, $"Blast on Forest Valley grass/dirt floor must carve real 3D crater (broken={cratered})");
            Assert.True(forest.GetVoxel(new VoxelCoord(0, 4, 48)).IsAir, "GrassTop at blast center must break away cleanly");
            Assert.True(forest.GetVoxel(new VoxelCoord(0, 3, 48)).IsAir, "DirtSoil beneath blast center must crater deeply");

            // Blast the base of the Oak tree trunk at (vx = -20, vz = 86 -> X = -2.5m, Z = 10.75m) -> entire leafy crown must detach via gravity!
            Vector3 oakBase = new(-2.5f, 0.9f, 10.75f);
            blastClusters.Clear();
            VoxelDestructionSolver.ApplyBlast(forest, oakBase, radiusMeters: 1.45f, peakPressureKpa: 280f, impulseStrength: 8.5f, simTime: 2.0f, blastClusters);
            detached.Clear();
            int toppledTreeVoxels = VoxelStructuralSolver.SolveConnectivity(forest, null, 2.0f, detached, recentVoidCenter: oakBase);
            Assert.Greater(toppledTreeVoxels, 200, $"Severing oak trunk base must topple entire unsupported tree crown (detached={toppledTreeVoxels})");

            // Ignite pine tree foliage at (vx = 84, vz = -96 -> X = 10.5m, Z = -12.0m, Y = 3.5m) -> must catch fire!
            var fire = new VoxelFireSolver();
            int ignitedTree = fire.IgniteArea(forest, new Vector3(10.5f, 3.2f, -12.0f), radiusMeters: 1.8f, heatIntensity: 2.2f, simTime: 3.0f);
            Assert.Greater(ignitedTree, 15, $"Forest Valley trees (TreeBark/LeafFoliage) must ignite cleanly (ignited={ignitedTree})");

            // Rewind restores 100% of grass/dirt crater, toppled tree, and fire!
            forest.CommitAtTime(0.5f);
            Assert.Equal(initForest, forest.SolidVoxelCount, "Rewind must restore 100% of Forest Valley terrain and trees");

            return $"Forest={forestVoxels:N0}, Skyscraper={skyscraperVoxels:N0}, Castle={castleVoxels:N0} (all 0 float, 0 overload); crater={cratered} vox, treeTopple={toppledTreeVoxels} vox, treeIgnited={ignitedTree}";
        });

        // ---------------------------------------------------------------------
        // Test 51: Continuous Structural Stress Heatmap & 5-Bit Natural Material UV2 Meshing
        // ---------------------------------------------------------------------
        runner.Run(Suite, "ContinuousStressHeatmap_And_NaturalMaterialUv2Meshing", () =>
        {
            var w = new VoxelWorldCore();
            PresetMapBuilder.StampPresetMap(w, SandboxMapKind.GlassSkyscraper);

            var stressMap = new Dictionary<VoxelCoord, float>(2048);
            var detached = new List<DetachedVoxelCluster>();
            VoxelStructuralSolver.SolveWeightAndPressure(
                w, Array.Empty<ExternalWeightLoad>(), 0f, detached, out int overloaded, outMacroStressMap: stressMap);
            Assert.Equal(0, overloaded, "Intact GlassSkyscraper must have 0 overloaded cells");
            Assert.Greater(stressMap.Count, 500, $"Continuous stress map must cover all macro-cells (got {stressMap.Count})");

            // Verify cantilevered balcony macro-cell (+X overhang on floor 2: vx = 44..51, vy = 50 -> mx = 12, my = 12, mz = 0)
            // carries higher visual stress than flat plaza ground (mx = 16, my = 0, mz = 16)!
            float plazaStress = stressMap.TryGetValue(new VoxelCoord(16, 0, 16), out float ps) ? ps : -1f;
            float balconyStress = stressMap.TryGetValue(new VoxelCoord(12, 12, 0), out float bs) ? bs : -1f;
            Assert.True(plazaStress >= 0f && plazaStress < 0.25f, $"Unloaded plaza ground must stay low stress (got {plazaStress:F3})");
            Assert.True(balconyStress > plazaStress + 0.15f, $"Cantilevered sky-balcony must register higher stress than ground (balcony={balconyStress:F3} vs plaza={plazaStress:F3})");

            // Verify 5-bit material ID (15..19) & continuous stressRatio round-trip cleanly into OpaqueUv2!
            var natWorld = new VoxelWorldCore();
            natWorld.SetVoxel(new VoxelCoord(0, 0, 0), VoxelCell.Create(VoxelMaterial.DirtSoil));
            natWorld.SetVoxel(new VoxelCoord(0, 1, 0), VoxelCell.Create(VoxelMaterial.GrassTop));
            natWorld.SetVoxel(new VoxelCoord(2, 0, 0), VoxelCell.Create(VoxelMaterial.TreeBark));
            natWorld.SetVoxel(new VoxelCoord(2, 1, 0), VoxelCell.Create(VoxelMaterial.LeafFoliage));
            natWorld.SetVoxel(new VoxelCoord(4, 0, 0), VoxelCell.Create(VoxelMaterial.MossyStone));

            VoxelMeshData mesh = VoxelGreedyMesher.BuildChunkMesh(
                natWorld, new ChunkCoord(0, 0, 0), buildColliders: false,
                macroStressLookup: (mx, my, mz) => mx == 0 ? 0.80f : 0.20f);
            Assert.Equal(mesh.OpaquePositions.Length, mesh.OpaqueUv2.Length, "OpaqueUv2 length must match OpaquePositions");

            var seenMats = new HashSet<int>();
            bool sawHighStress = false;
            bool sawLowStress = false;
            for (int i = 0; i < mesh.OpaqueUv2.Length; i++)
            {
                int matId = (int)MathF.Round(mesh.OpaqueUv2[i].X * 31.0f);
                seenMats.Add(matId);
                if (mesh.OpaqueUv2[i].Y >= 0.72f) sawHighStress = true;
                if (mesh.OpaqueUv2[i].Y <= 0.28f) sawLowStress = true;
            }
            Assert.True(seenMats.Contains((int)VoxelMaterial.GrassTop), "UV2 must preserve GrassTop ID (15)");
            Assert.True(seenMats.Contains((int)VoxelMaterial.DirtSoil), "UV2 must preserve DirtSoil ID (16)");
            Assert.True(seenMats.Contains((int)VoxelMaterial.TreeBark), "UV2 must preserve TreeBark ID (17)");
            Assert.True(seenMats.Contains((int)VoxelMaterial.LeafFoliage), "UV2 must preserve LeafFoliage ID (18)");
            Assert.True(seenMats.Contains((int)VoxelMaterial.MossyStone), "UV2 must preserve MossyStone ID (19)");
            Assert.True(sawHighStress && sawLowStress, "UV2.y must encode continuous low and high stress ratios");

            return $"stressCells={stressMap.Count:N0} (plaza={plazaStress:F2}, balcony={balconyStress:F2}), UV2 preserved all 5 natural materials (15..19) + stress buckets";
        });

        // ---------------------------------------------------------------------
        // Test 52: Plasma Saw — Material Hierarchy, Surgical Wall Split, Steel Sever, Wood Ignite, Glass Seeds & Rewind
        // ---------------------------------------------------------------------
        runner.Run(Suite, "PlasmaSaw_MaterialCutHierarchy_SteelSever_WoodIgnite_GlassSeeds_WallSplitAndRewind", () =>
        {
            // 1. Verify monotonic thermal resistance hierarchy
            float rGlass = DestructionSandbox.Tools.PlasmaSawMath.GetThermalCutResistance(VoxelMaterial.Glass);
            float rWood = DestructionSandbox.Tools.PlasmaSawMath.GetThermalCutResistance(VoxelMaterial.WoodPlank);
            float rBrick = DestructionSandbox.Tools.PlasmaSawMath.GetThermalCutResistance(VoxelMaterial.Brick);
            float rConc = DestructionSandbox.Tools.PlasmaSawMath.GetThermalCutResistance(VoxelMaterial.Concrete);
            float rSteel = DestructionSandbox.Tools.PlasmaSawMath.GetThermalCutResistance(VoxelMaterial.StructuralSteel);
            Assert.True(rGlass < rWood && rWood < rBrick && rBrick < rConc && rConc < rSteel,
                $"Thermal resistance must satisfy Glass < Wood < Brick < Concrete < Steel ({rGlass}, {rWood}, {rBrick}, {rConc}, {rSteel})");

            // 2. Slice horizontally straight through a 16x16x2 Brick wall at mid-height -> upper half must cleanly detach!
            var world = new VoxelWorldCore();
            for (int vy = 0; vy < 16; vy++)
                for (int vx = 0; vx < 16; vx++)
                    for (int vz = 0; vz < 2; vz++)
                        world.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.Brick));

            // Stamp flanking WoodPlank, Glass, and StructuralSteel test pillars
            for (int vy = 0; vy < 12; vy++)
            {
                for (int dx = 0; dx < 4; dx++)
                {
                    world.SetVoxel(new VoxelCoord(24 + dx, vy, 0), VoxelCell.Create(VoxelMaterial.WoodPlank));
                    world.SetVoxel(new VoxelCoord(24 + dx, vy, 1), VoxelCell.Create(VoxelMaterial.WoodPlank));
                    world.SetVoxel(new VoxelCoord(34 + dx, vy, 0), VoxelCell.Create(VoxelMaterial.Glass));
                    world.SetVoxel(new VoxelCoord(44 + dx, vy, 0), VoxelCell.Create(VoxelMaterial.StructuralSteel));
                    world.SetVoxel(new VoxelCoord(44 + dx, vy, 1), VoxelCell.Create(VoxelMaterial.StructuralSteel));
                }
            }

            int initSolid = world.SolidVoxelCount;
            var glassSeeds = new List<VoxelCoord>();
            var woodIgnited = new List<VoxelCoord>();

            // Sweep a horizontal plasma kerf across the Brick wall (vy = 7 -> y = 0.9375m)
            int brickCut = 0;
            int brickScorched = 0;
            for (int sx = 0; sx <= 16; sx += 2)
            {
                float wx = sx * VoxelConstants.VoxelSize;
                brickCut += VoxelDestructionSolver.ApplyPlasmaSawCut(
                    world,
                    new Vector3(wx, 0.94f, -0.25f),
                    new Vector3(wx, 0.94f, 0.75f),
                    DestructionSandbox.Tools.PlasmaSawMath.PrecisionKerfRadiusMeters,
                    plasmaEnergy: 260f,
                    simTime: 1.0f,
                    out _,
                    out int sc,
                    out _,
                    outBrokenGlassCoords: glassSeeds,
                    outIgnitedCoords: woodIgnited);
                brickScorched += sc;
            }
            Assert.Greater(brickCut, 60, $"Brick wall horizontal plasma kerf must vaporize a clean slot (got {brickCut})");
            Assert.Greater(brickScorched, 16, $"Brick kerf rim must be thermally scorched (got {brickScorched})");

            var detachedBrick = new List<DetachedVoxelCluster>();
            int detachedTopVoxels = VoxelStructuralSolver.SolveConnectivity(world, world.DirtyChunks, 1.0f, detachedBrick);
            Assert.Greater(detachedTopVoxels, 120, $"Upper half of sliced Brick wall must detach cleanly (got {detachedTopVoxels})");

            // Cut WoodPlank pillar -> must ignite surviving adjacent wood voxels!
            int woodCut = VoxelDestructionSolver.ApplyPlasmaSawCut(
                world,
                new Vector3(3.25f, 0.75f, -0.25f),
                new Vector3(3.25f, 0.75f, 0.75f),
                0.28f,
                plasmaEnergy: 240f,
                simTime: 1.5f,
                out VoxelMaterial woodDom,
                out _,
                out _,
                outIgnitedCoords: woodIgnited);
            Assert.Greater(woodCut, 8, "WoodPlank must slice fast");
            Assert.Equal(VoxelMaterial.WoodPlank, woodDom, "Dominant cut material on wood pillar");
            Assert.Greater(woodIgnited.Count, 4, $"Plasma cut must ignite bordering WoodPlank voxels (got {woodIgnited.Count})");

            // Touch Glass pillar -> must collect glass cascade seeds immediately!
            int glassCut = VoxelDestructionSolver.ApplyPlasmaSawCut(
                world,
                new Vector3(4.50f, 0.75f, -0.25f),
                new Vector3(4.50f, 0.75f, 0.75f),
                0.24f,
                plasmaEnergy: 120f,
                simTime: 2.0f,
                out _,
                out _,
                out _,
                outBrokenGlassCoords: glassSeeds);
            Assert.Greater(glassCut, 4, "Glass must vaporize instantaneously");
            Assert.Greater(glassSeeds.Count, 4, $"Plasma cut on glass must emit cascade seeds (got {glassSeeds.Count})");

            // Sustained plasma cut on StructuralSteel -> first low-energy pass weakens HP, sustained passes sever steel cleanly!
            int steelPass1 = VoxelDestructionSolver.ApplyPlasmaSawCut(
                world,
                new Vector3(5.75f, 0.75f, -0.25f),
                new Vector3(5.75f, 0.75f, 0.75f),
                0.30f,
                plasmaEnergy: 140f,
                simTime: 2.5f,
                out _,
                out _,
                out int steelDamaged);
            Assert.Greater(steelDamaged, 4, $"Single low-energy pass on StructuralSteel should weaken surviving steel voxels first (damaged={steelDamaged})");

            int steelSevered = steelPass1;
            for (int p = 0; p < 4; p++)
            {
                steelSevered += VoxelDestructionSolver.ApplyPlasmaSawCut(
                    world,
                    new Vector3(5.75f, 0.75f, -0.25f),
                    new Vector3(5.75f, 0.75f, 0.75f),
                    0.30f,
                    plasmaEnergy: 260f,
                    simTime: 2.6f + p * 0.1f,
                    out _,
                    out _,
                    out _);
            }
            Assert.Greater(steelSevered, 12, $"Sustained plasma heat must cleanly sever StructuralSteel (severed={steelSevered})");

            // Lossless Time Rewind restores every single sliced, scorched, and detached voxel!
            world.CommitAtTime(0.5f);
            Assert.Equal(initSolid, world.SolidVoxelCount, "Time Rewind must restore 100% of plasma-cut voxels");

            return $"brickCut={brickCut} (topDetached={detachedTopVoxels}, scorched={brickScorched}), woodIgnited={woodIgnited.Count}, glassSeeds={glassSeeds.Count}, steelDamaged={steelDamaged}->severed={steelSevered}, 100% rewind";
        });

        // 53. Superweapons: Orbital Ion Cannon, Cryo Freeze Ray/Bomb (glass-like CryoIce cascade), Guided Missile & Carpet Airstrike
        runner.Run(Suite, "SuperWeapons_OrbitalIon_CryoFreezeGlassCascade_GuidedMissileSteeringAndRewind", () =>
        {
            // Verify pure deterministic superweapon formulas
            Assert.True(DestructionSandbox.Tools.SuperWeaponMath.EvaluateIonChargeProgress(0.39f) > 0.45f, "Ion charge ramp halfway");
            Assert.True(DestructionSandbox.Tools.SuperWeaponMath.EvaluateIonBeamRadius(0.6f) >= 2.0f, "Ion beam peak radius");
            Assert.Equal(0f, DestructionSandbox.Tools.SuperWeaponMath.EvaluateIonBeamRadius(2.0f), "Ion beam cleanly extinguished after duration");

            Vector3 steered = DestructionSandbox.Tools.SuperWeaponMath.SteerMissileVelocity(
                new Vector3(0f, 20f, 0f),
                new Vector3(26.5f, 0f, 0f),
                new Vector3(0f, 0f, 0f),
                dt: 0.1f);
            Assert.True(steered.Y < -3.0f, $"Guided missile must curve downward toward ground target (vy={steered.Y:F2})");
            Vector3[] salvo = DestructionSandbox.Tools.SuperWeaponMath.ComputeAirstrikeSalvoTargets(Vector3.Zero, Vector3.UnitX);
            Assert.Equal(3, salvo.Length, "Carpet airstrike salvo launches 3 missiles");
            Assert.True(Vector3.Distance(salvo[0], salvo[2]) > 8.5f, "Carpet airstrike salvo spreads across strike corridor");
            Assert.Equal(DestructionSandbox.Tools.SuperWeaponMath.MissileBlastPressureKpa * 4.0f,
                DestructionSandbox.Tools.SuperWeaponMath.AirstrikeBlastPressureKpa,
                "Carpet airstrike warheads must be exactly 4x stronger than standard missile pressure");
            Assert.True(DestructionSandbox.Tools.SuperWeaponMath.AirstrikeBlastRadiusMeters > DestructionSandbox.Tools.SuperWeaponMath.MissileBlastRadiusMeters * 1.5f,
                "Carpet airstrike blast radius must be significantly larger than standard missile");
            Assert.True(DestructionSandbox.Tools.SuperWeaponMath.CryoPrecisionRadiusMeters < DestructionSandbox.Tools.SuperWeaponMath.CryoWideRadiusMeters,
                "Cryo laser precision beam must be narrower than wide beam");

            var world = new VoxelWorldCore();
            // Build a StructuralSteel + Concrete column at x=0..16, y=0..24, z=0..8 (unbreakable by normal light tools!)
            for (int vx = 0; vx < 16; vx++)
            {
                for (int vy = 0; vy < 24; vy++)
                {
                    for (int vz = 0; vz < 8; vz++)
                    {
                        VoxelMaterial m = (vy % 4 == 0) ? VoxelMaterial.StructuralSteel : VoxelMaterial.Concrete;
                        world.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(m, 0, 128, 1));
                    }
                }
            }
            // Build a Brick wall at x=40..56, y=0..14, z=0..2 for CryoFreeze -> brittle CryoIce glass-shatter cascade test
            for (int vx = 40; vx < 56; vx++)
            {
                for (int vy = 0; vy < 14; vy++)
                {
                    for (int vz = 0; vz < 2; vz++)
                    {
                        world.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.Brick, (ushort)(100 + vx / 4 + vy * 10), 120, 2));
                    }
                }
            }

            int initSolid = world.SolidVoxelCount;

            // 1) Orbital Ion Cannon vaporizes straight through StructuralSteel & Concrete down to y=0!
            int ionVaporized = VoxelDestructionSolver.ApplyOrbitalIonColumn(
                world,
                new Vector3(1.0f, 0f, 0.5f),
                coreRadiusMeters: 0.75f,
                simTime: 1.0f,
                out int rimScorched);
            Assert.Greater(ionVaporized, 800, $"Orbital Ion column must vaporize steel & concrete all the way down (got {ionVaporized})");
            Assert.Greater(rimScorched, 100, $"Orbital Ion rim must scorch surrounding column (got {rimScorched})");
            Assert.False(world.GetVoxel(new VoxelCoord(8, 0, 4)).IsSolid, "Orbital Ion beam must punch cleanly to ground level y=0");
            Assert.False(world.GetVoxel(new VoxelCoord(8, 20, 4)).IsSolid, "Orbital Ion beam must punch cleanly through roof y=20");

            // 2) Cryo Freeze converts tough Brick wall into brittle CryoIce that shatters in connected waves like Glass!
            int frozenCount = VoxelDestructionSolver.ApplyCryoFreeze(
                world,
                new Vector3(6.0f, 0.9f, 0.125f),
                radiusMeters: 1.45f,
                simTime: 1.5f,
                out _);
            Assert.Greater(frozenCount, 240, $"CryoFreeze must freeze brick wall into CryoIce (got {frozenCount})");
            Assert.Equal(VoxelMaterial.CryoIce, world.GetVoxel(new VoxelCoord(48, 7, 1)).Material, "Center voxel must be CryoIce");

            var blastClusters = new List<DetachedVoxelCluster>();
            var brokenIceSeeds = new List<VoxelCoord>();
            int cryoBroken = VoxelDestructionSolver.ApplyBlast(
                world,
                new Vector3(6.0f, 0.9f, 0.125f),
                radiusMeters: 0.55f,
                peakPressureKpa: 55f, // Gentle tap — would NEVER break normal Brick, but shatters CryoIce like Glass!
                impulseStrength: 6f,
                simTime: 2.0f,
                blastClusters,
                outBrokenGlassCoords: brokenIceSeeds);
            Assert.Greater(cryoBroken, 12, $"Gentle 55 kPa tap must shatter brittle CryoIce (got {cryoBroken})");
            Assert.Greater(brokenIceSeeds.Count, 8, $"Shattered CryoIce must emit connected glass/ice cascade seeds (got {brokenIceSeeds.Count})");

            var cascadeWaves = new List<List<VoxelCoord>>();
            int rippled = VoxelDestructionSolver.CollectConnectedGlassCascadeWaves(world, brokenIceSeeds.ToArray(), cascadeWaves, maxVoxels: 512, maxWaves: 5);
            Assert.Greater(rippled, 32, $"Connected CryoIce ripple cascade must propagate across the remaining frozen wall (got {rippled})");
            int waveShattered = 0;
            for (int w = 0; w < cascadeWaves.Count; w++)
                waveShattered += VoxelDestructionSolver.ShatterGlassWave(world, cascadeWaves[w], new Vector3(6.0f, 0.9f, 0.125f), Vector3.UnitZ, 6f, 2.1f + w * 0.05f, blastClusters);
            Assert.Equal(rippled, waveShattered, "Every rippled CryoIce voxel must shatter cleanly in ShatterGlassWave");
            Assert.Greater(cryoBroken + waveShattered, 220, $"Direct tap + ripple cascade must shatter the entire frozen CryoIce wall (total={cryoBroken + waveShattered})");

            // 3) Lossless Time Rewind restores 100% of Orbital Ion + CryoFreeze + Shattered CryoIce!
            world.CommitAtTime(0.5f);
            Assert.Equal(initSolid, world.SolidVoxelCount, "Time Rewind must restore 100% of Orbital Ion & CryoIce voxels");
            Assert.Equal(VoxelMaterial.Brick, world.GetVoxel(new VoxelCoord(48, 7, 1)).Material, "Rewind must revert CryoIce back to original Brick");

            return $"ionVaporized={ionVaporized} (rim={rimScorched}), cryoFrozen={frozenCount}, gentleTapBroken={cryoBroken}, iceCascade={waveShattered}, 100% rewind";
        });

        // 54. Breakable Voxel Vehicles (Sedan, Pickup, Fuel Tanker): 0 floating voxels, 45° diagonal wedge wheels, fuel cores & rewind
        runner.Run(Suite, "VoxelVehicles_SedanPickupFuelTanker_ZeroFloating_DiagonalWheelWedges_AndRewind", () =>
        {
            string[] kinds = ["sedan", "pickup", "tanker"];
            float[] yaws = [0f, 90f, 180f];
            var summary = new List<string>(3);

            for (int i = 0; i < kinds.Length; i++)
            {
                var world = new VoxelWorldCore();
                var res = VoxelVehicleBuilder.StampVehicle(world, kinds[i], new Vector3(0f, 0f, 0f), yawDeg: yaws[i], buildingId: (ushort)(910 + i));
                Assert.Greater(res.VoxelsPlaced, 1200, $"Vehicle '{kinds[i]}' must stamp detailed micro-voxel geometry");

                if (kinds[i] == "tanker")
                    Assert.Equal(2, res.EmbeddedFuelCoreWorldPositions.Length, "Fuel Tanker must expose 2 embedded explosive fuel tank cores");

                // 0 floating voxels! Every single voxel of every vehicle must be 6-neighbor grounded through its wheels!
                var floating = new List<DetachedVoxelCluster>();
                int detached = VoxelStructuralSolver.SolveConnectivity(world, world.DirtyChunks, 0f, floating);
                Assert.Equal(0, detached, $"Vehicle '{kinds[i]}' (yaw={yaws[i]}°) must have ZERO floating voxels (detached={detached}, clusters={floating.Count})");

                // Verify VoxelGreedyMesher emits true 45° diagonal wedge normals (non-axis-aligned!) on the vehicle wheels
                int diagonalWedgeTris = 0;
                int totalChunkVerts = 0;
                foreach (var kv in world.Chunks)
                {
                    VoxelMeshData mesh = VoxelGreedyMesher.BuildChunkMesh(world, kv.Key);
                    totalChunkVerts += mesh.OpaqueNormals.Length;
                    for (int n = 0; n < mesh.OpaqueNormals.Length; n++)
                    {
                        Vector3 nrm = mesh.OpaqueNormals[n];
                        float maxComp = MathF.Max(MathF.Abs(nrm.X), MathF.Max(MathF.Abs(nrm.Y), MathF.Abs(nrm.Z)));
                        if (maxComp < 0.90f) // 45-degree diagonal bevel slope normal (~0.707, 0.707, 0)!
                            diagonalWedgeTris++;
                    }
                }
                Assert.Greater(diagonalWedgeTris, 24, $"Vehicle '{kinds[i]}' wheels must emit true 45° diagonal wedge bevel faces (got {diagonalWedgeTris} bevel verts)");

                // Verify vehicle is 100% destructible & lossless rewind restores every single voxel!
                int beforeBlast = world.SolidVoxelCount;
                var blastOut = new List<DetachedVoxelCluster>();
                int blasted = VoxelDestructionSolver.ApplyBlast(world, new Vector3(0f, 0.8f, 0f), 2.2f, 520f, 16f, simTime: 1.0f, blastOut);
                Assert.Greater(blasted, 150, $"Vehicle '{kinds[i]}' must break apart under explosions (broken={blasted})");
                world.CommitAtTime(0.5f);
                Assert.Equal(beforeBlast, world.SolidVoxelCount, $"Time Rewind must restore 100% of '{kinds[i]}' voxels");

                summary.Add($"{kinds[i]}={res.VoxelsPlaced}vox(wedgeVerts={diagonalWedgeTris},float=0)");
            }

            return string.Join(", ", summary);
        });

        // 55. Tool [L] Laser Bomb: 12 radial spigots, stays completely still while firing (0 spin),
        //     160m effectively infinite range, strict solid occlusion, Red Plasma-Saw cuts, Freeze CryoIce & rewind!
        runner.Run(Suite, "LaserBomb_12Spigots_2sArm2sFire_RedPlasmaCut_FreezeCryoIce_AndRewind", () =>
        {
            // 1. Validate 12 radial unit spigot directions, zero spin, 160m infinite range & exact 2.0s arm + 2.0s fire
            Assert.Equal(12, DestructionSandbox.Tools.LaserBombMath.LocalSpigotDirections.Length, "Laser Bomb must have 12 protruding radial spigots");
            Assert.Equal(2.0f, DestructionSandbox.Tools.LaserBombMath.ArmDurationSec, "Arm duration must be exact 2.0s");
            Assert.Equal(2.0f, DestructionSandbox.Tools.LaserBombMath.FireDurationSec, "Fire duration must be exact 2.0s");
            Assert.Equal(0.0f, DestructionSandbox.Tools.LaserBombMath.FiringSpinYawRadPerSec, "Laser Bomb must stay still while firing (zero yaw spin)");
            Assert.Equal(0.0f, DestructionSandbox.Tools.LaserBombMath.FiringPitchWobbleAmpRad, "Laser Bomb must stay still while firing (zero pitch wobble)");
            Assert.Greater(DestructionSandbox.Tools.LaserBombMath.LaserRangeMeters, 150.0f, "Laser Bomb range must be >= 150m (10x longer / effectively infinite)");
            var (rotYaw, rotPitch) = DestructionSandbox.Tools.LaserBombMath.ComputeFiringRotation(1.25f);
            Assert.Equal(0.0f, rotYaw, "ComputeFiringRotation yaw must stay 0");
            Assert.Equal(0.0f, rotPitch, "ComputeFiringRotation pitch must stay 0");

            for (int i = 0; i < DestructionSandbox.Tools.LaserBombMath.SpigotCount; i++)
            {
                Vector3 d = DestructionSandbox.Tools.LaserBombMath.LocalSpigotDirections[i];
                Assert.True(MathF.Abs(d.Length() - 1.0f) < 0.002f, $"Spigot {i} must be unit length");
                for (int j = i + 1; j < DestructionSandbox.Tools.LaserBombMath.SpigotCount; j++)
                {
                    float dot = Vector3.Dot(d, DestructionSandbox.Tools.LaserBombMath.LocalSpigotDirections[j]);
                    Assert.True(dot < 0.92f, $"Spigots {i} and {j} must be cleanly separated on the sphere (dot={dot:F2})");
                }
            }

            Assert.Equal(DestructionSandbox.Tools.LaserBombPhase.Arming,
                DestructionSandbox.Tools.LaserBombMath.EvaluatePhase(0.0f, out _, out float b0));
            Assert.Equal(0.0f, b0, "Beams must be off during arming");
            Assert.Equal(DestructionSandbox.Tools.LaserBombPhase.Firing,
                DestructionSandbox.Tools.LaserBombMath.EvaluatePhase(2.05f, out _, out float bFire));
            Assert.Greater(bFire, 0.5f, "Beams must ignite right after 2.0s");
            Assert.Equal(DestructionSandbox.Tools.LaserBombPhase.Spent,
                DestructionSandbox.Tools.LaserBombMath.EvaluatePhase(4.35f, out _, out float bEnd));
            Assert.Equal(0.0f, bEnd, "Beams must be fully off once spent");

            // 2. Build a 4-walled room + a SECOND shielded concrete wall behind the East wall to verify solid blocking!
            var world = new VoxelWorldCore();
            for (int vy = 0; vy < 18; vy++)
            {
                for (int s = -16; s <= 16; s++)
                {
                    world.SetVoxel(new VoxelCoord(s, vy, -16), VoxelCell.Create(VoxelMaterial.Brick));
                    world.SetVoxel(new VoxelCoord(s, vy, -17), VoxelCell.Create(VoxelMaterial.Brick));
                    world.SetVoxel(new VoxelCoord(s, vy, 16), VoxelCell.Create(VoxelMaterial.WoodPlank));
                    world.SetVoxel(new VoxelCoord(s, vy, 17), VoxelCell.Create(VoxelMaterial.WoodPlank));
                    world.SetVoxel(new VoxelCoord(16, vy, s), VoxelCell.Create(VoxelMaterial.Concrete));
                    world.SetVoxel(new VoxelCoord(17, vy, s), VoxelCell.Create(VoxelMaterial.Concrete));
                    world.SetVoxel(new VoxelCoord(-16, vy, s), VoxelCell.Create(VoxelMaterial.StructuralSteel));
                    world.SetVoxel(new VoxelCoord(-17, vy, s), VoxelCell.Create(VoxelMaterial.StructuralSteel));
                }
            }
            // Shielded rear brick wall behind the solid East Concrete wall (at x = 32, 4.0m away)
            for (int vy = 0; vy < 18; vy++)
                for (int s = -10; s <= 10; s++)
                    world.SetVoxel(new VoxelCoord(32, vy, s), VoxelCell.Create(VoxelMaterial.Brick));

            int initialSolid = world.SolidVoxelCount;
            Vector3 bombCenter = new(0f, 0.92f, 0f);

            // 3. Simulate 2.0s STEADY Freeze Laser Bomb -> must stop on front solid walls & NEVER pass through to shielded wall at x=32!
            int frozenTotal = 0;
            for (int step = 0; step < 20; step++)
            {
                float fireT = step * 0.10f;
                for (int i = 0; i < DestructionSandbox.Tools.LaserBombMath.SpigotCount; i++)
                {
                    Vector3 dir = DestructionSandbox.Tools.LaserBombMath.LocalSpigotDirections[i];
                    Vector3 tip = bombCenter + dir * DestructionSandbox.Tools.LaserBombMath.SpigotTipRadiusMeters;
                    VoxelRaycastHit hit = world.Raycast(tip, dir, DestructionSandbox.Tools.LaserBombMath.LaserRangeMeters);
                    if (hit.Hit && hit.Cell.IsSolid)
                    {
                        frozenTotal += VoxelDestructionSolver.ApplyCryoFreeze(
                            world,
                            hit.WorldPoint,
                            DestructionSandbox.Tools.LaserBombMath.FreezeLaserRadiusMeters,
                            simTime: 2.0f + fireT,
                            out _);
                    }
                }
            }
            Assert.Greater(frozenTotal, 180, $"Steady Freeze Laser Bomb must flash-freeze hit wall zones into CryoIce (frozen={frozenTotal})");

            // Verify shielded rear wall behind solid East wall stayed 100% untouched (zero CryoIce!)
            int leakedBehindWall = 0;
            for (int vy = 0; vy < 18; vy++)
                for (int s = -10; s <= 10; s++)
                    if (world.GetVoxel(new VoxelCoord(32, vy, s)).Material == VoxelMaterial.CryoIce)
                        leakedBehindWall++;
            Assert.Equal(0, leakedBehindWall, "Freeze Laser must NOT pass through solid front wall to freeze shielded rear wall");

            world.CommitAtTime(0.5f);
            Assert.Equal(initialSolid, world.SolidVoxelCount, "Time Rewind must restore 100% of Freeze Laser Bomb CryoIce");

            // 4. Simulate 2.0s STEADY Red Laser Bomb -> must bore clean Plasma-Saw holes through surrounding walls!
            int redCutTotal = 0;
            for (int step = 0; step < 20; step++)
            {
                float fireT = step * 0.10f;
                for (int i = 0; i < DestructionSandbox.Tools.LaserBombMath.SpigotCount; i++)
                {
                    Vector3 dir = DestructionSandbox.Tools.LaserBombMath.LocalSpigotDirections[i];
                    Vector3 tip = bombCenter + dir * DestructionSandbox.Tools.LaserBombMath.SpigotTipRadiusMeters;
                    VoxelRaycastHit hit = world.Raycast(tip, dir, DestructionSandbox.Tools.LaserBombMath.LaserRangeMeters);
                    if (hit.Hit && hit.Cell.IsSolid)
                    {
                        redCutTotal += VoxelDestructionSolver.ApplyPlasmaSawCut(
                            world,
                            hit.WorldPoint - dir * 0.08f,
                            hit.WorldPoint + dir * DestructionSandbox.Tools.LaserBombMath.RedLaserPlungeDepthMeters,
                            DestructionSandbox.Tools.LaserBombMath.RedLaserKerfRadiusMeters,
                            DestructionSandbox.Tools.LaserBombMath.RedLaserPowerPerSec * 0.10f,
                            simTime: 2.0f + fireT,
                            out _, out _, out _);
                    }
                }
            }
            Assert.Greater(redCutTotal, 100, $"Steady Red Laser Bomb 2.0s burst must bore Plasma-Saw cuts through walls (cut={redCutTotal})");

            world.CommitAtTime(0.5f);
            Assert.Equal(initialSolid, world.SolidVoxelCount, "Time Rewind must restore 100% of Red Laser Bomb cuts");

            return $"spigots=12, spin=0, range=160m, solidBlock=0leak, redCut={redCutTotal}vox, cryoFrozen={frozenTotal}vox, 100% rewind";
        });

        // 56. Tool [K] Shockwave Grenade: zero-smoke pure kinetic concussion, outward radial launch velocity,
        //     supersonic wave expansion, wall fracture & 100% lossless rewind!
        runner.Run(Suite, "ShockwaveGrenade_ZeroSmoke_OutwardLaunchForce_WallShatter_AndRewind", () =>
        {
            Vector3 origin = new(0f, 0.5f, 0f);
            Vector3 nearVel = DestructionSandbox.Tools.ShockwaveGrenadeMath.ComputeOutwardLaunchVelocity(origin, new Vector3(1.5f, 0.5f, 0f));
            Vector3 midVel = DestructionSandbox.Tools.ShockwaveGrenadeMath.ComputeOutwardLaunchVelocity(origin, new Vector3(5.0f, 0.5f, 0f));
            Vector3 farVel = DestructionSandbox.Tools.ShockwaveGrenadeMath.ComputeOutwardLaunchVelocity(origin, new Vector3(11.0f, 0.5f, 0f));

            Assert.True(nearVel.X > 9.0f && nearVel.X < 18.0f, $"Near body must be forced cleanly outward without launching into orbit (got {nearVel.X:F2} m/s)");
            Assert.True(nearVel.Y > 1.5f && nearVel.Y < 5.0f, $"Shockwave launch must carry controlled upward lift bias (got {nearVel.Y:F2} m/s)");
            Assert.Greater(nearVel.Length(), midVel.Length(), "Near launch velocity must exceed mid-range velocity");
            Assert.Greater(midVel.Length(), 3.5f, $"Mid-range body inside 9.0m force radius must still be pushed outward (got {midVel.Length():F2} m/s)");
            Assert.Equal(0.0f, farVel.Length(), "Outside ForcePushRadiusMeters velocity must be 0");
            Assert.Greater(DestructionSandbox.Tools.ShockwaveGrenadeMath.DefaultFuseDurationSec, 1.2f, "Shockwave Grenade must use a visible timed-bomb fuse");

            float r0 = DestructionSandbox.Tools.ShockwaveGrenadeMath.EvaluateWaveRadius(0f);
            float rMid = DestructionSandbox.Tools.ShockwaveGrenadeMath.EvaluateWaveRadius(DestructionSandbox.Tools.ShockwaveGrenadeMath.WaveExpandDurationSec * 0.5f);
            float rEnd = DestructionSandbox.Tools.ShockwaveGrenadeMath.EvaluateWaveRadius(DestructionSandbox.Tools.ShockwaveGrenadeMath.WaveExpandDurationSec);
            Assert.True(r0 < rMid && rMid < rEnd && rEnd > 4.5f, $"Flash shimmer must expand smoothly from {r0:F2}m -> {rMid:F2}m -> {rEnd:F2}m");

            // Pure kinetic shockwave against a Brick + Glass + Wood test wall -> breaks & pushes clusters outward with ZERO fire!
            var world = new VoxelWorldCore();
            for (int vy = 0; vy < 14; vy++)
            {
                for (int vx = -10; vx <= 10; vx++)
                {
                    VoxelMaterial mat = Math.Abs(vx) <= 3 ? VoxelMaterial.Glass : (vx < 0 ? VoxelMaterial.WoodPlank : VoxelMaterial.Brick);
                    world.SetVoxel(new VoxelCoord(vx, vy, -8), VoxelCell.Create(mat));
                    world.SetVoxel(new VoxelCoord(vx, vy, -9), VoxelCell.Create(mat));
                }
            }
            int before = world.SolidVoxelCount;
            var clusters = new List<DetachedVoxelCluster>();
            int broken = VoxelDestructionSolver.ApplyBlast(
                world,
                new Vector3(0f, 0.7f, -0.35f),
                DestructionSandbox.Tools.ShockwaveGrenadeMath.StructuralBreakRadiusMeters,
                DestructionSandbox.Tools.ShockwaveGrenadeMath.StructuralPressureKpa,
                DestructionSandbox.Tools.ShockwaveGrenadeMath.PeakLaunchSpeedMps * 0.78f,
                simTime: 1.0f,
                clusters);
            Assert.Greater(broken, 100, $"Shockwave Grenade must shatter glass & fracture nearby wood/brick cleanly (broken={broken})");
            Assert.Greater(clusters.Count, 3, $"Shockwave must produce flying dynamic debris clusters (clusters={clusters.Count})");

            // Verify lossless 100% Time Rewind
            world.CommitAtTime(0.5f);
            Assert.Equal(before, world.SolidVoxelCount, "Time Rewind must restore 100% of Shockwave Grenade shattered voxels");

            return $"fuse={DestructionSandbox.Tools.ShockwaveGrenadeMath.DefaultFuseDurationSec:F1}s, nearLaunch={nearVel.Length():F1}m/s, midLaunch={midVel.Length():F1}m/s, flash={r0:F1}->{rEnd:F1}m, broken={broken}vox({clusters.Count} clusters), 100% rewind";
        });

        runner.Run(Suite, "Nuke_MushroomCloudKinematics_Vaporization_DecayToDust_AndRewind", () =>
        {
            // 1. Verify realistic mushroom cloud kinematics: cap rises & blooms, stem widens, incandescence cools naturally
            float alt0 = DestructionSandbox.Tools.NukeMath.EvaluateCapAltitude(0.1f);
            float alt5 = DestructionSandbox.Tools.NukeMath.EvaluateCapAltitude(5.0f);
            float capR0 = DestructionSandbox.Tools.NukeMath.EvaluateCapRadius(0.1f);
            float capR5 = DestructionSandbox.Tools.NukeMath.EvaluateCapRadius(5.0f);
            float inc0 = DestructionSandbox.Tools.NukeMath.EvaluateIncandescence(0.2f);
            float inc7 = DestructionSandbox.Tools.NukeMath.EvaluateIncandescence(7.0f);
            float shock0 = DestructionSandbox.Tools.NukeMath.EvaluateShockwaveRadius(0.05f);
            float shockEnd = DestructionSandbox.Tools.NukeMath.EvaluateShockwaveRadius(DestructionSandbox.Tools.NukeMath.ShockwaveSweepDurationSec);

            Assert.True(alt5 > alt0 + 10.0f, $"Mushroom cap must rise dramatically ({alt0:F1}m -> {alt5:F1}m)");
            Assert.True(capR5 > capR0 + 5.0f, $"Mushroom cap must bloom into wide anvil ({capR0:F1}m -> {capR5:F1}m)");
            Assert.True(inc0 > 0.95f && inc7 < 0.35f, $"Nuclear incandescence must cool from blazing {inc0:F2} -> cooled ash {inc7:F2}");
            Assert.True(shockEnd >= DestructionSandbox.Tools.NukeMath.ShockwaveMaxRadiusMeters - 0.1f && shockEnd > shock0, $"Mach shockwave must expand smoothly ({shock0:F1}m -> {shockEnd:F1}m)");

            // 2. Verify progressive decay-fade-to-dust timings (inner decays faster than outer, outside zone = 0)
            float decayNear = DestructionSandbox.Tools.NukeMath.ComputeNuclearDecayDurationSec(3.0f);
            float decayMid = DestructionSandbox.Tools.NukeMath.ComputeNuclearDecayDurationSec(11.0f);
            float decayFar = DestructionSandbox.Tools.NukeMath.ComputeNuclearDecayDurationSec(18.0f);
            Assert.True(decayNear > 0.8f && decayMid > decayNear && decayFar == 0f,
                $"Decay-to-dust durations must scale monotonically with distance (near={decayNear:F2}s, mid={decayMid:F2}s, far={decayFar:F2}s)");

            // 2b. Verify horizontal Mach-stem roof blow-off velocity on nearby houses (e.g. 14m & 20m) and 0 beyond 28m
            var roofNear = DestructionSandbox.Tools.NukeMath.ComputeRoofBlowOffVelocity(Vector3.Zero, new Vector3(0f, 5.2f, -14.0f));
            var roofHero = DestructionSandbox.Tools.NukeMath.ComputeRoofBlowOffVelocity(Vector3.Zero, new Vector3(0f, 5.4f, -20.25f));
            var roofFar = DestructionSandbox.Tools.NukeMath.ComputeRoofBlowOffVelocity(Vector3.Zero, new Vector3(0f, 5.2f, -31.0f));
            Assert.True(roofNear.Length() > 14.0f && roofNear.Y > 4.0f,
                $"Nearby house roof at 14m must blow off strongly sideways+upward (got {roofNear.Length():F1} m/s, Y={roofNear.Y:F1})");
            Assert.True(roofHero.Length() > 10.5f && roofHero.Y > 3.0f,
                $"2-story Hero house roof at 20.25m must still blow cleanly off (got {roofHero.Length():F1} m/s, Y={roofHero.Y:F1})");
            Assert.Equal(0.0f, roofFar.Length(), "Outside RoofBlowOffRadiusMeters velocity must be 0");

            // 3. Verify core vaporization & blast fracture across Concrete + Steel + Brick + Wood + Glass + 100% lossless rewind
            var world = new VoxelWorldCore();
            for (int vy = 0; vy < 12; vy++)
            {
                for (int vx = -12; vx <= 12; vx++)
                {
                    VoxelMaterial mat = Math.Abs(vx) <= 2 ? VoxelMaterial.StructuralSteel : (Math.Abs(vx) <= 6 ? VoxelMaterial.Concrete : VoxelMaterial.Brick);
                    world.SetVoxel(new VoxelCoord(vx, vy, -4), VoxelCell.Create(mat));
                    world.SetVoxel(new VoxelCoord(vx, vy, -5), VoxelCell.Create(mat));
                }
            }
            int before = world.SolidVoxelCount;
            var clusters = new List<DetachedVoxelCluster>();
            int broken = VoxelDestructionSolver.ApplyBlast(
                world,
                new Vector3(0f, 0.5f, 0f),
                DestructionSandbox.Tools.NukeMath.VaporizeCoreRadiusMeters,
                1850f,
                DestructionSandbox.Tools.NukeMath.PeakShockwavePushSpeedMps,
                simTime: 1.0f,
                clusters);
            Assert.Greater(broken, 200, $"Nuclear blast must shatter even steel & concrete near ground zero (broken={broken})");

            world.CommitAtTime(0.5f);
            Assert.Equal(before, world.SolidVoxelCount, "Time Rewind must restore 100% of nuclear-vaporized voxels");

            return $"capAlt={alt0:F1}->{alt5:F1}m, capR={capR0:F1}->{capR5:F1}m, cool={inc0:F2}->{inc7:F2}, roofV={roofNear.Length():F1}/{roofHero.Length():F1}m/s, decay={decayNear:F1}/{decayMid:F1}s, broken={broken}vox, 100% rewind";
        });

        runner.Run(Suite, "Earthquake_VoxelRavine_OpenDwellClose_TerrainRestore_AndRewind", () =>
        {
            float f0 = DestructionSandbox.Tools.EarthquakeMath.EvaluateOpenFraction(0.0f);
            float fMidOpen = DestructionSandbox.Tools.EarthquakeMath.EvaluateOpenFraction(0.65f);
            float fDwell = DestructionSandbox.Tools.EarthquakeMath.EvaluateOpenFraction(2.0f);
            float fClosing = DestructionSandbox.Tools.EarthquakeMath.EvaluateOpenFraction(3.8f);
            float fDone = DestructionSandbox.Tools.EarthquakeMath.EvaluateOpenFraction(DestructionSandbox.Tools.EarthquakeMath.TotalDurationSec + 0.1f);

            Assert.Equal(0.0f, f0, "Ravine must start closed at t=0");
            Assert.True(fMidOpen > 0.5f && fMidOpen < 1.0f, $"Ravine must open smoothly (got {fMidOpen:F2})");
            Assert.Equal(1.0f, fDwell, "Ravine must stay fully open during dwell phase");
            Assert.True(fClosing > 0.05f && fClosing < 0.95f, $"Ravine must close smoothly (got {fClosing:F2})");
            Assert.Equal(0.0f, fDone, "Ravine must fully close back to 0 at end of duration");

            // Verify quantized 0.125m corridor containment & terrain restoration
            var center2 = new System.Numerics.Vector2(0f, 0f);
            var dir2 = new System.Numerics.Vector2(1f, 0f);
            float zig0 = DestructionSandbox.Tools.EarthquakeMath.EvaluateZigzagOffset(0f, 1.5f);
            Assert.True(DestructionSandbox.Tools.EarthquakeMath.IsInsideRavineCorridor(
                new System.Numerics.Vector2(0f, zig0), center2, dir2, 9.5f, 1.75f, 1.5f),
                "Point on jagged fault centerline must lie inside ravine corridor");
            Assert.False(DestructionSandbox.Tools.EarthquakeMath.IsInsideRavineCorridor(
                new System.Numerics.Vector2(0f, zig0 + 4.0f), center2, dir2, 9.5f, 1.75f, 1.5f),
                "Point 4m outside fault centerline must lie outside ravine corridor");

            // Simulate voxel terrain carve + restoration on a Grass/Dirt slab + Brick wall on top
            var world = new VoxelWorldCore();
            for (int vx = -16; vx <= 16; vx++)
                for (int vz = -16; vz <= 16; vz++)
                    for (int vy = 0; vy <= 2; vy++)
                        world.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(vy == 2 ? VoxelMaterial.GrassTop : VoxelMaterial.DirtSoil));

            int terrainBefore = world.SolidVoxelCount;
            var saved = new Dictionary<VoxelCoord, VoxelCell>();
            for (int vx = -16; vx <= 16; vx++)
                for (int vz = -16; vz <= 16; vz++)
                {
                    var wp = new System.Numerics.Vector2((vx + 0.5f) * 0.125f, (vz + 0.5f) * 0.125f);
                    if (DestructionSandbox.Tools.EarthquakeMath.IsInsideRavineCorridor(wp, center2, dir2, 9.5f, 1.75f, 1.5f))
                    {
                        for (int vy = 0; vy <= 2; vy++)
                        {
                            var vc = new VoxelCoord(vx, vy, vz);
                            VoxelCell c = world.GetVoxel(vc);
                            if (c.IsSolid) { saved[vc] = c; world.SetVoxel(vc, VoxelCell.Air, recordMutation: true, simTime: 1.0f); }
                        }
                    }
                }
            Assert.Greater(saved.Count, 500, $"Ravine must carve a substantial voxel trench through terrain (carved={saved.Count})");
            foreach (var kv in saved)
                world.SetVoxel(kv.Key, kv.Value, recordMutation: true, simTime: 4.5f);
            Assert.Equal(terrainBefore, world.SolidVoxelCount, "Closing earthquake ravine must restore 100% of carved terrain voxels");

            return $"open={f0:F1}->{fDwell:F1}->{fDone:F1}, carvedAndRestored={saved.Count}vox (100% ground restored)";
        });

        runner.Run(Suite, "GravityWell_LiftVsCrush_Accelerations_AndEnvelope", () =>
        {
            var center = new Vector3(0f, 0.2f, 0f);
            var lowBody = new Vector3(1.5f, 1.2f, 0.5f);
            var farBody = new Vector3(12.0f, 1.2f, 0f);

            var liftAcc = DestructionSandbox.Tools.GravityWellMath.ComputeFieldAcceleration(center, lowBody, Vector3.Zero, DestructionSandbox.Tools.GravityWellMode.Lift);
            var crushAcc = DestructionSandbox.Tools.GravityWellMath.ComputeFieldAcceleration(center, lowBody, Vector3.Zero, DestructionSandbox.Tools.GravityWellMode.Crush);
            var farAcc = DestructionSandbox.Tools.GravityWellMath.ComputeFieldAcceleration(center, farBody, Vector3.Zero, DestructionSandbox.Tools.GravityWellMode.Lift);

            // Lift = net 2× gravity UP -> applied +3g (+29.43 m/s²) with ZERO sideways drift
            Assert.True(MathF.Abs(liftAcc.X) < 1e-4f && MathF.Abs(liftAcc.Z) < 1e-4f, "Lift mode must push purely straight UP (zero sideways X/Z)");
            Assert.True(MathF.Abs(liftAcc.Y - 29.43f) < 0.05f, $"Lift mode must apply +3g (+29.43 m/s2 -> net 2× UP, got {liftAcc.Y:F2})");

            // Crush = net 3× gravity DOWN -> applied -2g (-19.62 m/s²) on top of -1g Earth gravity, with ZERO sideways drift
            Assert.True(MathF.Abs(crushAcc.X) < 1e-4f && MathF.Abs(crushAcc.Z) < 1e-4f, "Crush mode must pull purely straight DOWN (zero sideways X/Z)");
            Assert.True(MathF.Abs(crushAcc.Y - (-19.62f)) < 0.05f, $"Crush mode must apply -2g (-19.62 m/s2 -> net 3× DOWN, got {crushAcc.Y:F2})");

            Assert.Equal(0.0f, farAcc.Length(), "Outside FieldRadiusMeters acceleration must be 0");

            return $"lift=+3g({liftAcc.Y:F2}->net 2x UP, XZ=0), crush=-2g({crushAcc.Y:F2}->net 3x DOWN, XZ=0), outside=0";
        });

        runner.Run(Suite, "Sledgehammer_SwingKinematics_MaterialBreak_AndRewind", () =>
        {
            float angWindup = DestructionSandbox.Tools.SledgeMath.EvaluateSwingAngleDeg(0.26f);
            float angImpact = DestructionSandbox.Tools.SledgeMath.EvaluateSwingAngleDeg(DestructionSandbox.Tools.SledgeMath.ImpactNormalizedTime);
            float angRest = DestructionSandbox.Tools.SledgeMath.EvaluateSwingAngleDeg(1.0f);
            Assert.True(angWindup < -45f && angImpact > 20f && MathF.Abs(angRest) < 0.1f,
                $"Sledge swing arc must wind up ({angWindup:F1}°) -> strike (+{angImpact:F1}°) -> recover ({angRest:F1}°)");

            var knockNormal = DestructionSandbox.Tools.SledgeMath.ComputeKnockbackVelocity(new Vector3(0f, 0f, -1f), isHeavy: false);
            var knockHeavy = DestructionSandbox.Tools.SledgeMath.ComputeKnockbackVelocity(new Vector3(0f, 0f, -1f), isHeavy: true);
            Assert.Greater(knockHeavy.Length(), knockNormal.Length() + 5.0f, "Heavy overhead sledge smash must deliver substantially stronger knockback");

            var world = new VoxelWorldCore();
            for (int vy = 0; vy < 12; vy++)
                for (int vx = -6; vx <= 6; vx++)
                {
                    world.SetVoxel(new VoxelCoord(vx, vy, -4), VoxelCell.Create(VoxelMaterial.Brick));
                    world.SetVoxel(new VoxelCoord(vx, vy, -5), VoxelCell.Create(VoxelMaterial.Brick));
                }
            int before = world.SolidVoxelCount;
            var clusters = new List<DetachedVoxelCluster>();
            int broken = VoxelDestructionSolver.ApplyBlast(
                world,
                new Vector3(0f, 0.75f, -0.55f),
                DestructionSandbox.Tools.SledgeMath.HeavyRadiusMeters,
                DestructionSandbox.Tools.SledgeMath.HeavyPressureKpa,
                knockHeavy.Length(),
                simTime: 1.0f,
                clusters);
            Assert.Greater(broken, 60, $"Heavy sledgehammer smash must breach brick wall cleanly (broken={broken})");

            world.CommitAtTime(0.5f);
            Assert.Equal(before, world.SolidVoxelCount, "Time Rewind must restore 100% of sledgehammer-broken voxels");

            return $"arc={angWindup:F0}°->{angImpact:F0}°->{angRest:F0}°, knock={knockNormal.Length():F1}/{knockHeavy.Length():F1}m/s, broken={broken}vox, 100% rewind";
        });

        runner.Run(Suite, "Earthquake_RealOpening_UnsupportedFallsIntact_SupportedBridges_ZeroDeleted", () =>
        {
            var world = new VoxelWorldCore();
            // 1. Small brick pillar sitting COMPLETELY inside the open ravine at Z = 0 (X = -0.25..+0.25, Z = -0.25..+0.25)
            int unsupportedCount = 0;
            for (int vy = 0; vy < 10; vy++)
            for (int vx = -2; vx <= 2; vx++)
            for (int vz = -2; vz <= 2; vz++)
            {
                world.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.Brick));
                unsupportedCount++;
            }

            // 2. Steel-reinforced arch/bridge at X = +3.0..+3.5 spanning ACROSS the ravine from Z = -3.0 (solid) to Z = +3.0 (solid)!
            int bridgeCount = 0;
            for (int vx = 24; vx <= 27; vx++)
            {
                // Grounded left & right piers outside the +-1.75m ravine opening (vz = -24..-20 -> -3.0..-2.5m; vz = +20..+24 -> +2.5..+3.0m)
                for (int vy = 0; vy < 12; vy++)
                {
                    for (int vz = -24; vz <= -20; vz++) { world.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.StructuralSteel)); bridgeCount++; }
                    for (int vz = 20; vz <= 24; vz++) { world.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.StructuralSteel)); bridgeCount++; }
                }
                // Top steel lintel spanning right over the open ravine (vy = 9..11, vz = -19..+19)
                for (int vy = 9; vy <= 11; vy++)
                    for (int vz = -19; vz <= 19; vz++)
                    {
                        world.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.StructuralSteel));
                        bridgeCount++;
                    }
            }

            int totalBefore = world.SolidVoxelCount;
            Assert.Equal(unsupportedCount + bridgeCount, totalBefore, "Total stamped voxels must match");

            // Open the real seismic ravine void along X at Z = 0 (halfWidth = 1.75m, ZERO building voxels deleted!)
            world.ActiveRavineVoid = new SeismicRavineVoid
            {
                Active = true,
                Center = Vector2.Zero,
                Dir = Vector2.UnitX,
                HalfLengthMeters = 9.5f,
                HalfWidthMeters = 1.75f,
                Seed = 0.0f
            };

            var detached = new List<DetachedVoxelCluster>();
            int detachedVox = VoxelStructuralSolver.SolveConnectivity(world, hintChunks: null, simTime: 1.0f, detached);

            // Unsupported pillar MUST detach 100% INTACT (zero disappearing voxels!), while the grounded steel bridge STAYS UP!
            Assert.Equal(unsupportedCount, detachedVox, $"Unsupported pillar must detach 100% intact ({unsupportedCount} vox, got {detachedVox})");
            Assert.Equal(bridgeCount, world.SolidVoxelCount, $"Supported steel bridge spanning the open ravine must stay 100% standing ({bridgeCount} vox, got {world.SolidVoxelCount})");

            // Verify zero overloaded cells on the supported steel bridge over the open ravine
            var extraDetached = new List<DetachedVoxelCluster>();
            VoxelStructuralSolver.SolveWeightAndPressure(world, Array.Empty<ExternalWeightLoad>(), simTime: 1.2f, extraDetached, out int overloaded);
            Assert.Equal(0, overloaded, $"Supported steel bridge over open ravine must hold with 0 overloaded macro-cells (got {overloaded})");
            Assert.Equal(bridgeCount, world.SolidVoxelCount, "Steel bridge must stay 100% intact under real weight/span solve");

            // Rewind restores 100% of voxels
            world.ActiveRavineVoid = default;
            world.CommitAtTime(0.5f);
            Assert.Equal(totalBefore, world.SolidVoxelCount, "Rewind must restore 100% of voxels");

            return $"unsupportedDetachedIntact={detachedVox}/{unsupportedCount}, supportedBridgeHeld={bridgeCount}/{bridgeCount} (0 overloaded), 0 deleted";
        });

        runner.Run(Suite, "InteractVehicle_Kinematics_F5ThirdPersonCamera_AndRamImpact", () =>
        {
            var sedanSpec = DestructionSandbox.Tools.VehicleDriveMath.GetSpec(DestructionSandbox.Data.VoxelVehicleKind.Sedan);
            var tankerSpec = DestructionSandbox.Tools.VehicleDriveMath.GetSpec(DestructionSandbox.Data.VoxelVehicleKind.FuelTanker);

            // 1. Accelerate Sedan forward along +X for 1.0s with W held -> reaches crisp forward speed with 0 lateral drift
            var vel = Vector3.Zero;
            float yaw = 0f;
            for (int step = 0; step < 60; step++)
            {
                var fwd = new Vector3(MathF.Cos(yaw), 0f, MathF.Sin(yaw));
                DestructionSandbox.Tools.VehicleDriveMath.StepPlanarDriveKinematics(
                    vel, fwd, throttleInput: 1.0f, steerInput: 0f, handbrake: false, dt: 1f / 60f, sedanSpec,
                    out vel, out float yawRate);
                yaw += yawRate / 60f;
            }
            Assert.Greater(vel.X, 14.0f, $"Sedan must accelerate smoothly forward under W (got {vel.X:F2} m/s)");
            Assert.True(MathF.Abs(vel.Z) < 0.05f, $"Straight throttle must keep zero sideways drift (got Z={vel.Z:F3})");

            // 2. Steer left (A = +1) while moving -> produces clean positive yaw rate & lateral tire grip
            DestructionSandbox.Tools.VehicleDriveMath.StepPlanarDriveKinematics(
                vel, Vector3.UnitX, throttleInput: 0.8f, steerInput: 1.0f, handbrake: false, dt: 1f / 60f, sedanSpec,
                out _, out float turnRate);
            Assert.Greater(turnRate, 1.2f, $"Steering left at speed must produce crisp yaw rate (got {turnRate:F2} rad/s)");

            // 3. Minecraft F5-style third-person camera sits cleanly behind rear bumper & above roof looking ahead
            var carPos = new Vector3(10f, 0.7f, 4f);
            DestructionSandbox.Tools.VehicleDriveMath.ComputeThirdPersonFollowPose(
                carPos, Vector3.UnitX, sedanSpec, out Vector3 camPos, out Vector3 lookTarget);
            Assert.True(camPos.X < carPos.X - 5.0f && camPos.Y > carPos.Y + 2.0f,
                $"F5 follow cam must trail behind rear bumper & above roof (cam={camPos}, car={carPos})");
            Assert.True(lookTarget.X > carPos.X + 2.0f,
                $"F5 follow cam must look ahead over the vehicle hood (look={lookTarget}, car={carPos})");

            // 4. Fuel Tanker ramming pressure substantially exceeds Sedan at equal speed & smashes brick wall
            float sedanP = DestructionSandbox.Tools.VehicleDriveMath.ComputeRamImpactPressureKpa(1550f, 14f, sedanSpec.RamPowerMultiplier);
            float tankerP = DestructionSandbox.Tools.VehicleDriveMath.ComputeRamImpactPressureKpa(5800f, 14f, tankerSpec.RamPowerMultiplier);
            Assert.Greater(tankerP, sedanP * 2.5f, $"Fuel Tanker ram pressure ({tankerP:F0}kPa) must far exceed Sedan ({sedanP:F0}kPa)");

            var world = new VoxelWorldCore();
            for (int vy = 0; vy < 12; vy++)
            for (int vz = -6; vz <= 6; vz++)
            {
                world.SetVoxel(new VoxelCoord(16, vy, vz), VoxelCell.Create(VoxelMaterial.Brick));
                world.SetVoxel(new VoxelCoord(17, vy, vz), VoxelCell.Create(VoxelMaterial.Brick));
            }
            var clusters = new List<DetachedVoxelCluster>();
            int ramBroken = VoxelDestructionSolver.ApplyBlast(
                world, new Vector3(2.05f, 0.75f, 0f), tankerSpec.FrontBumperHalfWidthMeters + 0.32f,
                tankerP, impulseStrength: 12f, simTime: 1.0f, clusters);
            Assert.Greater(ramBroken, 100, $"Fuel Tanker ramming must punch clean hole through brick wall (broken={ramBroken})");

            return $"sedan1s={vel.X:F1}m/s, steer={turnRate:F2}rad/s, F5cam=behind {carPos.X - camPos.X:F1}m/+Y {camPos.Y - carPos.Y:F1}m, ramP={sedanP:F0}/{tankerP:F0}kPa (broken={ramBroken}vox)";
        });

        runner.Run(Suite, "Earthquake_SeismicStressFatigue_SpikesStressHeatmap_AndCollapsesWeakenedSpan", () =>
        {
            var world = new VoxelWorldCore();
            world.CommitAtTime(0.0f);

            // Tall 2-story brick archway bridging across the fault zone (Z = -2.25m .. +2.25m)
            for (int vx = 0; vx <= 3; vx++)
            {
                for (int vy = 0; vy < 24; vy++)
                {
                    for (int vz = -20; vz <= -16; vz++) world.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.Brick));
                    for (int vz = 16; vz <= 20; vz++) world.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.Brick));
                }
                // Tall brick upper wall spanning across Z = -15..+15 (vy = 10..23)
                for (int vy = 10; vy < 24; vy++)
                    for (int vz = -15; vz <= 15; vz++)
                        world.SetVoxel(new VoxelCoord(vx, vy, vz), VoxelCell.Create(VoxelMaterial.Brick));
            }

            // 1. Baseline calm stress (no earthquake): check peak continuous macro stress
            var calmStressMap = new Dictionary<VoxelCoord, float>(512);
            var calmDetached = new List<DetachedVoxelCluster>();
            VoxelStructuralSolver.SolveWeightAndPressure(
                world, Array.Empty<ExternalWeightLoad>(), simTime: 0.5f, calmDetached, out _, outMacroStressMap: calmStressMap);
            float calmMaxStress = 0f;
            foreach (float r in calmStressMap.Values)
                if (r > calmMaxStress) calmMaxStress = r;

            // 2. Activate real Seismic Ravine with SeismicIntensity = 1.0f directly beneath the bridging masonry!
            world.ActiveRavineVoid = new SeismicRavineVoid
            {
                Active = true,
                Center = Vector2.Zero,
                Dir = Vector2.UnitX,
                HalfLengthMeters = 9.5f,
                HalfWidthMeters = 1.75f,
                Seed = 0.0f,
                SeismicIntensity = 1.0f
            };

            var quakeStressMap = new Dictionary<VoxelCoord, float>(512);
            var quakeDetached = new List<DetachedVoxelCluster>();
            VoxelStructuralSolver.SolveWeightAndPressure(
                world, Array.Empty<ExternalWeightLoad>(), simTime: 1.0f, quakeDetached, out int overloaded, outMacroStressMap: quakeStressMap);

            float quakeMaxStress = 0f;
            int highStressCells = 0;
            foreach (float r in quakeStressMap.Values)
            {
                if (r > quakeMaxStress) quakeMaxStress = r;
                if (r >= 0.45f) highStressCells++;
            }

            Assert.Greater(quakeMaxStress, calmMaxStress + 0.25f,
                $"Earthquake SeismicIntensity must sharply spike structural stress ratio (calm={calmMaxStress:F2}, quake={quakeMaxStress:F2})");
            Assert.True(highStressCells > 8 || overloaded > 0 || quakeDetached.Count > 0,
                $"Earthquake must visibly light up stress heatmap and/or crack overloaded masonry span (highStressCells={highStressCells}, overloaded={overloaded}, detached={quakeDetached.Count})");

            return $"calmMax={calmMaxStress:F2} -> quakeMax={quakeMaxStress:F2}, highStressCells={highStressCells}, overloaded={overloaded}, detachedClusters={quakeDetached.Count}";
        });

        runner.Run(Suite, "InteractVehicle_ClimbOverRubble_AndTurboBoost_GroundOnly", () =>
        {
            var pickupSpec = DestructionSandbox.Tools.VehicleDriveMath.GetSpec(DestructionSandbox.Data.VoxelVehicleKind.Pickup);

            // 1. Active rubble / curb step-up climbing when driving forward into a low obstacle
            float climbVy = DestructionSandbox.Tools.VehicleDriveMath.ComputeClimbStepUpSpeed(
                currentVelY: 0f, grounded: true, lowObstacleAhead: true, forwardThrottle: 1.0f, boostHeld: false);
            Assert.Greater(climbVy, 4.5f, $"Low rubble obstacle ahead must trigger upward climb lift (got {climbVy:F2} m/s)");

            // 2. Flat ground with no obstacle keeps vertical velocity at 0 (no flying cars!)
            float flatVy = DestructionSandbox.Tools.VehicleDriveMath.ComputeClimbStepUpSpeed(
                currentVelY: 0f, grounded: true, lowObstacleAhead: false, forwardThrottle: 1.0f, boostHeld: true);
            Assert.Equal(0f, flatVy, "Flat ground must never launch vehicles into the air (no flying cars)");

            // 3. SHIFT turbo boost reaches higher forward speed than standard driving while preserving Y=0
            var vel = Vector3.Zero;
            for (int step = 0; step < 90; step++)
            {
                DestructionSandbox.Tools.VehicleDriveMath.StepPlanarDriveKinematics(
                    vel, Vector3.UnitX, throttleInput: 1.0f, steerInput: 0f,
                    handbrake: false, boost: true, dt: 1f / 60f, pickupSpec,
                    out vel, out _);
            }
            Assert.Greater(vel.X, pickupSpec.MaxForwardSpeedMps * 1.15f,
                $"SHIFT turbo boost must exceed base top speed (got {vel.X:F2} vs base {pickupSpec.MaxForwardSpeedMps:F2})");
            Assert.Equal(0f, vel.Y, "Ground turbo boost must keep vertical Y=0");

            return $"climbVy={climbVy:F1}m/s, flatVy={flatVy:F1}m/s, boostSpd={vel.X:F1}m/s (ground-only)";
        });

        runner.Run(Suite, "RopeTool_LengthScaledVoxelLimbs_VerletCatenary_AndTwoWayTensionPull", () =>
        {
            // 1. Limb count scales directly with rope length between clicked Point A and Point B
            int shortLimbs = DestructionSandbox.Tools.RopeMath.ComputeLimbCount(1.8f);
            int medLimbs = DestructionSandbox.Tools.RopeMath.ComputeLimbCount(5.5f);
            int longLimbs = DestructionSandbox.Tools.RopeMath.ComputeLimbCount(11.0f);
            Assert.True(shortLimbs < medLimbs && medLimbs < longLimbs,
                $"Voxel rope limb count must scale monotonically with length (short={shortLimbs}, med={medLimbs}, long={longLimbs})");

            // 2. Multi-limb Verlet chain pinned at A & B sags naturally into a smooth catenary & conserves limb lengths
            var a = new Vector3(0f, 4.0f, 0f);
            var b = new Vector3(6.0f, 4.0f, 0f);
            var chain = new DestructionSandbox.Tools.RopeMath.VoxelRopeChain(a, b);
            Assert.Equal(DestructionSandbox.Tools.RopeMath.ComputeLimbCount(6.0f), chain.LimbCount, "Chain limb count must match length formula");

            for (int step = 0; step < 90; step++)
                chain.StepVerlet(1f / 60f, a, pinA: true, b, pinB: true, floorY: 0.09f);

            int midIdx = chain.Nodes.Length / 2;
            Assert.True(chain.Nodes[midIdx].Y < 3.75f && chain.Nodes[midIdx].Y > 1.0f,
                $"Suspended voxel rope midpoint must sag cleanly into catenary curve (midY={chain.Nodes[midIdx].Y:F2}m)");

            float maxLimbErr = 0f;
            for (int i = 0; i < chain.LimbCount; i++)
            {
                float segLen = Vector3.Distance(chain.Nodes[i], chain.Nodes[i + 1]);
                maxLimbErr = MathF.Max(maxLimbErr, MathF.Abs(segLen - chain.LimbLength));
            }
            Assert.True(maxLimbErr < 0.06f, $"Each voxel rope limb must preserve its rest length closely (maxErr={maxLimbErr:F4}m)");

            // 3. Taut endpoint separation generates crisp pulling tension; slack endpoints exert 0 pull
            float slackPull = DestructionSandbox.Tools.RopeMath.ComputeEndpointTensionPull(a, b, chain.TotalRestLength, out _, out _);
            float tautPull = DestructionSandbox.Tools.RopeMath.ComputeEndpointTensionPull(a, b + new Vector3(1.2f, 0f, 0f), chain.TotalRestLength, out Vector3 pullDir, out float stretch);
            Assert.Equal(0f, slackPull, "Slack rope must apply 0 endpoint pull");
            Assert.Greater(tautPull, 25f, $"Stretched rope must generate strong pulling force (got {tautPull:F1})");
            Assert.Greater(pullDir.X, 0.99f, "Tension pull direction must point straight from A toward B");

            return $"limbs(1.8/5.5/11m)={shortLimbs}/{medLimbs}/{longLimbs}, catenaryMidY={chain.Nodes[midIdx].Y:F2}m, limbErr={maxLimbErr:F4}m, tautPull={tautPull:F1} (stretch={stretch:F2}m)";
        });

        runner.Run(Suite, "RopeTool_SolidObstacleCollision_DrapesOverWallWithoutClipping", () =>
        {
            // String a 6m rope horizontally at Y=2.4m directly over a solid wall obstacle (X in [2.2, 3.8], Y <= 2.35m, Z in [-1, 1])
            var a = new Vector3(0f, 2.4f, 0f);
            var b = new Vector3(6.0f, 2.4f, 0f);
            var chain = new DestructionSandbox.Tools.RopeMath.VoxelRopeChain(a, b);
            const float wallMinX = 2.2f, wallMaxX = 3.8f, wallTopY = 2.35f;
            float r = DestructionSandbox.Tools.RopeMath.RopeRadiusMeters;

            Vector3 ResolveWall(Vector3 p)
            {
                if (p.X >= wallMinX - r && p.X <= wallMaxX + r && p.Y < wallTopY + r && MathF.Abs(p.Z) <= 1.0f + r)
                    p.Y = wallTopY + r;
                return p;
            }

            for (int step = 0; step < 120; step++)
                chain.StepVerlet(1f / 60f, a, pinA: true, b, pinB: true, floorY: r, resolveSolidCollision: ResolveWall);

            int drapedNodes = 0;
            float minYOverWall = float.MaxValue;
            foreach (Vector3 node in chain.Nodes)
            {
                if (node.X >= wallMinX && node.X <= wallMaxX)
                {
                    drapedNodes++;
                    if (node.Y < minYOverWall) minYOverWall = node.Y;
                    Assert.True(node.Y >= wallTopY + r - 0.01f,
                        $"Rope node over solid wall must rest on top without clipping through (nodeY={node.Y:F3}m, required>={wallTopY + r:F3}m)");
                }
            }
            Assert.Greater(drapedNodes, 2, $"Multiple rope nodes must drape across the wall top (count={drapedNodes})");
            return $"drapedNodes={drapedNodes}, minYOverWall={minYOverWall:F3}m (wallTop+r={wallTopY + r:F3}m)";
        });

        runner.Run(Suite, "BalloonTool_MultiColorPalette_BouquetSpread_AndUpwardBuoyancyLift", () =>
        {
            // 1. Verify 10 distinct vibrant colors in palette & non-overlapping staggered bouquet layout
            Assert.True(DestructionSandbox.Tools.BalloonMath.Palette.Length >= 10, "Balloon palette must offer >= 10 distinct colors");
            var seen = new HashSet<string>();
            for (int i = 0; i < DestructionSandbox.Tools.BalloonMath.Palette.Length; i++)
                seen.Add(DestructionSandbox.Tools.BalloonMath.GetColor(i).Name);
            Assert.Equal(DestructionSandbox.Tools.BalloonMath.Palette.Length, seen.Count, "All balloon palette color names must be unique");

            float len0 = DestructionSandbox.Tools.BalloonMath.ComputeStringLength(0);
            float len3 = DestructionSandbox.Tools.BalloonMath.ComputeStringLength(3);
            Assert.Greater(len3, len0 + 0.5f, $"Clustered balloons must stagger string lengths into a lush bouquet ({len0:F2}m vs {len3:F2}m)");

            // 2. Verify real upward buoyancy pull: 1 balloon lifts 120kg barrel; 4 balloons lift 1550kg Sedan cleanly!
            float barrelLift = DestructionSandbox.Tools.BalloonMath.ComputeUpwardLiftAccelMps2(1, 120f, currentAltMeters: 0.5f, currentVelY: 0f);
            float sedanLift4 = DestructionSandbox.Tools.BalloonMath.ComputeUpwardLiftAccelMps2(4, 1550f, currentAltMeters: 0.8f, currentVelY: 0f);
            Assert.Greater(barrelLift, 14.0f, $"1 balloon must easily lift a 120kg barrel past 9.81 gravity (got {barrelLift:F2} m/s^2)");
            Assert.Greater(sedanLift4, 15.0f, $"4 balloons must cleanly lift a 1550kg Red Sport Sedan past 9.81 gravity (got {sedanLift4:F2} m/s^2)");

            // 3. Soft hover ceiling & floating head tether constraint keep balloons gracefully within string length
            float ceilingLift = DestructionSandbox.Tools.BalloonMath.ComputeUpwardLiftAccelMps2(5, 500f, currentAltMeters: 23.0f, currentVelY: 2.0f);
            Assert.True(ceilingLift < 9.81f, $"Above hover ceiling, upward lift must ease below gravity so objects hover gently (got {ceilingLift:F2})");

            var anchor = new Vector3(2f, 1f, 3f);
            var head = anchor + new Vector3(0f, 1.5f, 0f);
            for (int step = 0; step < 60; step++)
                head = DestructionSandbox.Tools.BalloonMath.StepBalloonHeadPosition(head, anchor, new Vector3(0.4f, 0f, 0.2f), 3.2f, step / 60f, 1.1f, 1f / 60f);
            float tetherDist = Vector3.Distance(head, anchor);
            Assert.True(head.Y > anchor.Y + 2.5f && tetherDist <= 3.21f,
                $"Floating balloon head must pull straight up while staying strictly within string length (dY={head.Y - anchor.Y:F2}m, dist={tetherDist:F2}m)");

            return $"colors={seen.Count}, barrel1Lift={barrelLift:F1}m/s2, sedan4Lift={sedanLift4:F1}m/s2, ceilingLift={ceilingLift:F1}m/s2, tether={tetherDist:F2}/3.20m";
        });

        runner.Run(Suite, "BalloonTool_PureVoxelClassicSilhouette_TieKnotAndConnectedShape", () =>
        {
            bool[,,] grid = DestructionSandbox.Tools.BalloonMath.GenerateVoxelBalloonGrid(
                out int sx, out int sy, out int sz, out int solidCount);

            Assert.Greater(solidCount, 400, $"Pure voxel classic balloon must contain rich micro-voxel volume (got {solidCount})");

            int countLayer(int y)
            {
                int c = 0;
                for (int z = 0; z < sz; z++)
                    for (int x = 0; x < sx; x++)
                        if (grid[x, y, z]) c++;
                return c;
            }

            int knotCount = countLayer(0);
            int neckCount = countLayer(1);
            int bellyCount = countLayer(6);
            int crownCount = countLayer(sy - 1);

            Assert.True(knotCount > neckCount && bellyCount > knotCount * 8 && crownCount < bellyCount,
                $"Voxel balloon must form pinched tie-knot -> plump belly -> rounded crown (knot={knotCount}, neck={neckCount}, belly={bellyCount}, crown={crownCount})");

            // Verify 100% 6-connected voxel silhouette (0 floating sub-voxels)
            var visited = new bool[sx, sy, sz];
            var q = new Queue<(int X, int Y, int Z)>();
            int cx = sx / 2, cz = sz / 2;
            Assert.True(grid[cx, 0, cz], "Center tie-knot voxel must be solid");
            visited[cx, 0, cz] = true;
            q.Enqueue((cx, 0, cz));
            int reached = 0;
            (int dx, int dy, int dz)[] dirs = [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];
            while (q.Count > 0)
            {
                var (x, y, z) = q.Dequeue();
                reached++;
                foreach (var (dx, dy, dz) in dirs)
                {
                    int nx = x + dx, ny = y + dy, nz = z + dz;
                    if (nx >= 0 && nx < sx && ny >= 0 && ny < sy && nz >= 0 && nz < sz &&
                        grid[nx, ny, nz] && !visited[nx, ny, nz])
                    {
                        visited[nx, ny, nz] = true;
                        q.Enqueue((nx, ny, nz));
                    }
                }
            }
            Assert.Equal(solidCount, reached, $"Every voxel in classic balloon silhouette must be 6-connected ({reached}/{solidCount})");

            return $"voxels={solidCount} ({sx}x{sy}x{sz}), knot={knotCount}->neck={neckCount}->belly={bellyCount}->crown={crownCount}, 100% connected";
        });

        runner.Run(Suite, "PlaceMode_AllVoxelItems_StaticZeroFloating_DynamicClusters_AndRewind", () =>
        {
            var world = new VoxelWorldCore();
            var detached = new List<DetachedVoxelCluster>();
            int totalStamped = 0;

            DestructionSandbox.Data.PlaceableItemKind[] structItems =
            [
                DestructionSandbox.Data.PlaceableItemKind.Cube,
                DestructionSandbox.Data.PlaceableItemKind.Wall,
                DestructionSandbox.Data.PlaceableItemKind.Pillar,
                DestructionSandbox.Data.PlaceableItemKind.Beam,
                DestructionSandbox.Data.PlaceableItemKind.Slab,
                DestructionSandbox.Data.PlaceableItemKind.Ramp,
                DestructionSandbox.Data.PlaceableItemKind.MiniHouse
            ];

            for (int i = 0; i < structItems.Length; i++)
            {
                var pos = new Vector3(i * 5.0f, 0f, 0f);
                int n = DestructionSandbox.Tools.PlaceWeldMath.StampPlaceableIntoWorld(
                    world, structItems[i], VoxelMaterial.Brick, pos, rotY: i % 4, recordMutation: true, simTime: 1.0f);
                Assert.Greater(n, 200, $"{structItems[i]} must stamp rich micro-voxel geometry (got {n})");
                totalStamped += n;

                // Also verify dynamic cluster generation produces valid physics mass & voxel array
                DetachedVoxelCluster dyn = DestructionSandbox.Tools.PlaceWeldMath.CreateDynamicPlaceableCluster(
                    structItems[i], VoxelMaterial.StructuralSteel, pos + new Vector3(0f, 2f, 6f), rotY: i % 4);
                Assert.Equal(n, dyn.Voxels.Length, $"Dynamic cluster for {structItems[i]} must match static voxel count");
                Assert.Greater(dyn.TotalMassKg, 40f, $"Dynamic {structItems[i]} must have realistic steel mass (got {dyn.TotalMassKg:F1} kg)");
            }

            int floating = VoxelStructuralSolver.SolveConnectivity(world, null, 1.0f, detached);
            Assert.Equal(0, floating, $"All 7 ground-placed voxel items must have 0 floating voxels (found {floating})");

            // Rewind to t=0.5s removes 100% of placed static items cleanly
            world.CommitAtTime(0.5f);
            Assert.Equal(0, world.SolidVoxelCount, "Time Rewind must cleanly undo all static placed voxel items");

            return $"7 structural voxel items stamped={totalStamped:N0} vox (0 floating, all dynamic clusters valid, 100% rewind)";
        });

        runner.Run(Suite, "WeldTool_StaticVoxelSteelBridge_FusesSeparateStructures_AndRewind", () =>
        {
            var world = new VoxelWorldCore();

            // Left grounded brick pillar at X=0, Y=0..3m
            DestructionSandbox.Tools.PlaceWeldMath.StampPlaceableIntoWorld(
                world, DestructionSandbox.Data.PlaceableItemKind.Pillar, VoxelMaterial.Brick, new Vector3(0f, 0f, 0f), 0, false, 0f);

            // Right elevated floating cube at X=2.2m, Y=2.0..3.0m (disconnected until welded!)
            DestructionSandbox.Tools.PlaceWeldMath.StampPlaceableIntoWorld(
                world, DestructionSandbox.Data.PlaceableItemKind.Cube, VoxelMaterial.Brick, new Vector3(2.2f, 2.0f, 0f), 0, false, 0f);

            int baseVoxels = world.SolidVoxelCount;

            // Weld them together with a real StructuralSteel micro-voxel weld bridge!
            int weldVox = DestructionSandbox.Tools.PlaceWeldMath.StampStaticVoxelWeldBridge(
                world, new Vector3(0.25f, 2.4f, 0f), new Vector3(1.85f, 2.4f, 0f), simTime: 1.0f, recordMutation: true);
            Assert.Greater(weldVox, 40, $"Static voxel weld strut must stamp solid StructuralSteel micro-voxels (got {weldVox})");

            var detached = new List<DetachedVoxelCluster>();
            int floatingAfterWeld = VoxelStructuralSolver.SolveConnectivity(world, null, 1.0f, detached);
            Assert.Equal(0, floatingAfterWeld, $"Welded elevated cube must stay 100% supported via steel voxel weld strut (detached={floatingAfterWeld})");

            // Lossless rewind removes the weld strut cleanly
            world.CommitAtTime(0.5f);
            Assert.Equal(baseVoxels, world.SolidVoxelCount, "Rewind must cleanly remove the stamped steel weld strut");

            return $"weldStrut={weldVox} StructuralSteel vox, floatingAfterWeld=0, 100% rewind";
        });

        runner.Run(Suite, "Contraption_RocketThruster_DirectionalThrustAndSpeedCap", () =>
        {
            var idle = DestructionSandbox.Tools.ContraptionMath.ComputeThrusterForceVector(Vector3.UnitX, Vector3.Zero, isFiring: false);
            Assert.Equal(Vector3.Zero, idle, "Unfired rocket thruster must produce zero force");

            var full = DestructionSandbox.Tools.ContraptionMath.ComputeThrusterForceVector(Vector3.UnitX, Vector3.Zero, isFiring: true);
            Assert.Greater(full.X, 25_000f, $"Full-thrust rocket force must exceed 25kN (got {full.X:F0}N)");
            Assert.True(MathF.Abs(full.Y) < 1e-3f && MathF.Abs(full.Z) < 1e-3f, "Thrust must align purely with nozzle direction");

            var capped = DestructionSandbox.Tools.ContraptionMath.ComputeThrusterForceVector(
                Vector3.UnitX, new Vector3(DestructionSandbox.Tools.ContraptionMath.MaxThrusterSpeedMps + 4f, 0f, 0f), isFiring: true);
            Assert.True(capped.X > 0f && capped.X < full.X * 0.15f,
                $"Thrust must taper cleanly above speed cap to prevent tunneling (full={full.X:F0}N, capped={capped.X:F0}N)");

            return $"fullThrust={full.X:F0}N, cappedThrust={capped.X:F0}N, idle=0N";
        });

        runner.Run(Suite, "Contraption_SpinningMotor_BladeTipImpactPressure", () =>
        {
            float slowP = DestructionSandbox.Tools.ContraptionMath.ComputeMotorBladeImpactPressureKpa(2.0f, 1.8f, 180f);
            float fastP = DestructionSandbox.Tools.ContraptionMath.ComputeMotorBladeImpactPressureKpa(
                DestructionSandbox.Tools.ContraptionMath.DefaultMotorSpeedRadPerSec, 1.8f, 320f);
            float turboP = DestructionSandbox.Tools.ContraptionMath.ComputeMotorBladeImpactPressureKpa(
                DestructionSandbox.Tools.ContraptionMath.TurboMotorSpeedRadPerSec, 1.8f, 320f);

            Assert.Greater(fastP, slowP * 8.0f, $"Spinning demolition blade pressure must scale superlinearly with speed (slow={slowP:F0}, fast={fastP:F0} kPa)");
            Assert.Greater(turboP, fastP, $"Turbo motor speed must exceed normal motor blade pressure (turbo={turboP:F0}, fast={fastP:F0} kPa)");
            Assert.Greater(fastP, 500f, $"Default spinning 3.5m steel blade must easily exceed masonry breach pressure (got {fastP:F0} kPa)");

            return $"slow={slowP:F0}kPa, default={fastP:F0}kPa, turbo={turboP:F0}kPa";
        });

        runner.Run(Suite, "Contraption_HydraulicPiston_StrokeAndStepActuation", () =>
        {
            float stroke = DestructionSandbox.Tools.ContraptionMath.ComputePistonStrokeMeters(1.2f);
            Assert.True(stroke >= DestructionSandbox.Tools.ContraptionMath.MinPistonStrokeMeters &&
                        stroke <= DestructionSandbox.Tools.ContraptionMath.MaxPistonStrokeMeters,
                $"Piston stroke must stay within realistic industrial bounds (got {stroke:F2}m)");

            float ext = 0f;
            for (int i = 0; i < 60; i++)
                ext = DestructionSandbox.Tools.ContraptionMath.StepPistonExtension(ext, extendCommand: true, stroke, DestructionSandbox.Tools.ContraptionMath.DefaultPistonSpeedMps, 1f / 60f);
            Assert.True(MathF.Abs(ext - stroke) < 1e-3f, $"Piston must reach exact full stroke on extend (got {ext:F3} vs {stroke:F3})");

            for (int i = 0; i < 60; i++)
                ext = DestructionSandbox.Tools.ContraptionMath.StepPistonExtension(ext, extendCommand: false, stroke, DestructionSandbox.Tools.ContraptionMath.DefaultPistonSpeedMps, 1f / 60f);
            Assert.True(MathF.Abs(ext) < 1e-3f, $"Piston must retract cleanly back to 0 (got {ext:F3})");

            return $"stroke={stroke:F2}m, extended={stroke:F2}m, retracted={ext:F2}m";
        });

        runner.Run(Suite, "Contraption_ElasticSpring_HookesLawSlingshotAndHelicalCoils", () =>
        {
            // Stretched spring pulls A toward B and B toward A (Newton's 3rd Law!)
            DestructionSandbox.Tools.ContraptionMath.ComputeSpringForce(
                posA: Vector3.Zero, velA: Vector3.Zero,
                posB: new Vector3(5.0f, 0f, 0f), velB: Vector3.Zero,
                restLengthMeters: 2.0f,
                stiffnessNPerM: DestructionSandbox.Tools.ContraptionMath.DefaultSpringStiffnessNPerM,
                dampingNPerMps: DestructionSandbox.Tools.ContraptionMath.DefaultSpringDampingNPerMps,
                out Vector3 forceOnA, out Vector3 forceOnB, out float stretch);

            Assert.True(MathF.Abs(stretch - 3.0f) < 1e-3f, $"Spring stretch must be 3.0m (got {stretch:F3})");
            Assert.Greater(forceOnA.X, 25_000f, $"Stretched spring must pull A toward B strongly (got {forceOnA.X:F0}N)");
            Assert.True((forceOnA + forceOnB).Length() < 1e-2f, "Spring forces must satisfy Newton's 3rd Law (equal & opposite)");

            // Compressed spring pushes A and B gently apart
            DestructionSandbox.Tools.ContraptionMath.ComputeSpringForce(
                posA: Vector3.Zero, velA: Vector3.Zero,
                posB: new Vector3(1.0f, 0f, 0f), velB: Vector3.Zero,
                restLengthMeters: 2.5f,
                stiffnessNPerM: DestructionSandbox.Tools.ContraptionMath.DefaultSpringStiffnessNPerM,
                dampingNPerMps: DestructionSandbox.Tools.ContraptionMath.DefaultSpringDampingNPerMps,
                out Vector3 compA, out _, out float compStretch);
            Assert.True(compStretch < 0f && compA.X < -5000f, $"Compressed spring must push A away from B (stretch={compStretch:F2}, Fx={compA.X:F0}N)");

            // 3D Helical voxel coil waypoints connect A -> B cleanly with radial coil radius
            Vector3[] coils = DestructionSandbox.Tools.ContraptionMath.ComputeHelicalCoilPoints(Vector3.Zero, new Vector3(5.0f, 0f, 0f), coilTurns: 7, pointsPerTurn: 6);
            Assert.Equal(43, coils.Length, $"7 turns x 6 pts/turn must produce 43 coil waypoints (got {coils.Length})");
            Assert.True(Vector3.Distance(coils[0], Vector3.Zero) < 1e-3f && Vector3.Distance(coils[^1], new Vector3(5.0f, 0f, 0f)) < 1e-3f,
                "Helical coil must taper cleanly to exact endpoints A and B");
            float maxRadial = 0f;
            for (int i = 0; i < coils.Length; i++)
                maxRadial = MathF.Max(maxRadial, MathF.Sqrt(coils[i].Y * coils[i].Y + coils[i].Z * coils[i].Z));
            Assert.Greater(maxRadial, 0.12f, $"Helical coil must have visible 3D radial thickness (maxRadial={maxRadial:F3}m)");

            return $"pullA=+{forceOnA.X:F0}N, compA={compA.X:F0}N, coilPts={coils.Length}, maxRadial={maxRadial:F2}m";
        });

        runner.Run(Suite, "VoxelSculpt_AddCarvePaint_AndLosslessRewind", () =>
        {
            var world = new VoxelWorldCore();
            world.CommitAtTime(0.0f);

            // 1. ADD a rounded brick voxel mound at (0, 0.625, 0)
            int added = DestructionSandbox.Tools.ContraptionMath.ApplySculptAdd(
                world, new Vector3(0f, 0.625f, 0f), radiusMeters: 0.625f, VoxelMaterial.Brick, simTime: 1.0f, recordMutation: true);
            Assert.Greater(added, 350, $"Sculpt Add medium brush must add rich micro-voxel sphere (got {added})");
            Assert.Equal(added, world.SolidVoxelCount, "Solid voxel count must match added sculpt voxels");

            // 2. PAINT the top half into sparkling Glass without adding/deleting any voxels
            int painted = DestructionSandbox.Tools.ContraptionMath.ApplySculptPaint(
                world, new Vector3(0f, 0.90f, 0f), radiusMeters: 0.55f, VoxelMaterial.Glass, simTime: 2.0f, recordMutation: true);
            Assert.Greater(painted, 80, $"Sculpt Paint must re-material existing solid voxels (painted={painted})");
            Assert.Equal(added, world.SolidVoxelCount, "Sculpt Paint must never create or erase voxels");
            Assert.Equal(VoxelMaterial.Glass, world.GetVoxel(new VoxelCoord(0, 7, 0)).Material, "Painted top voxel must now be Glass");

            // 3. CARVE a clean cavity through the center
            int carved = DestructionSandbox.Tools.ContraptionMath.ApplySculptCarve(
                world, new Vector3(0f, 0.625f, 0f), radiusMeters: 0.375f, simTime: 3.0f, recordMutation: true);
            Assert.Greater(carved, 80, $"Sculpt Carve must chisel solid voxels to Air (carved={carved})");
            Assert.Equal(added - carved, world.SolidVoxelCount, "Solid count must drop by exact carved voxel count");

            // 4. Lossless Time Rewind step-by-step: back to t=1.5s (Brick only), then back to t=0.5s (empty!)
            world.CommitAtTime(1.5f);
            Assert.Equal(added, world.SolidVoxelCount, "Rewind to t=1.5s must restore carved voxels");
            Assert.Equal(VoxelMaterial.Brick, world.GetVoxel(new VoxelCoord(0, 7, 0)).Material, "Rewind to t=1.5s must restore Brick before Paint");

            world.CommitAtTime(0.5f);
            Assert.Equal(0, world.SolidVoxelCount, "Rewind to t=0.5s must remove all Sculpt Add voxels cleanly");

            return $"added={added}vox, painted={painted}vox->Glass, carved={carved}vox, 100% lossless rewind";
        });
    }
}



