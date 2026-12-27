using System;
using System.Diagnostics;
using System.Numerics;
using DestructionSandbox.Data;
using DestructionSandbox.Fluid;
using DestructionSandbox.Structural;

namespace DestructionSandbox.Tests;

public static class FluidSpatialTests
{
    private const string Suite = "Fluid PBF Spatial-Hash Core";

    public static void Register(TestRunner runner)
    {
        Console.WriteLine();
        Console.WriteLine($"[{Suite}]");

        runner.Run(Suite, "PBF particle density stabilization & incompressibility without NaN/explosion", () =>
        {
            var fluid = new FluidSpatialCore(maxCapacity: 8000);
            fluid.ConfigureBaseplateSize(64);
            fluid.SolverIterations = 1;

            // Spawn tightly packed 384-particle block above baseplate center (0.17m spacing -> over-compressed)
            for (int y = 0; y < 6; y++)
            {
                for (int z = 0; z < 8; z++)
                {
                    for (int x = 0; x < 8; x++)
                    {
                        var pos = new Vector3(-0.60f + x * 0.17f, 0.25f + y * 0.17f, -0.60f + z * 0.17f);
                        fluid.SpawnParticle(pos, Vector3.Zero);
                    }
                }
            }

            Assert.Equal(384, fluid.ActiveCount, "384 particles spawned");

            // Step once with 1 iteration to capture initial over-compressed density
            fluid.Step(1f / 60f);
            float initialDensity = fluid.ComputeAverageDensity();
            Assert.Greater(initialDensity, fluid.RestDensity, "Tight cluster starts compressed above RestDensity");

            // Switch to High-tier 3 iterations and step 90 frames (1.5s) -> PBF relaxes & stabilizes density
            fluid.SolverIterations = 3;
            for (int f = 0; f < 90; f++)
                fluid.Step(1f / 60f);

            float settledDensity = fluid.ComputeAverageDensity();
            Assert.Equal(384, fluid.ActiveCount, "All 384 particles stay on baseplate");

            var positions = fluid.Positions;
            var velocities = fluid.Velocities;
            float maxExtent = 0f;
            float minYOnPlate = float.MaxValue;
            float maxSpeed = 0f;
            for (int i = 0; i < positions.Length; i++)
            {
                Vector3 p = positions[i];
                Vector3 v = velocities[i];
                Assert.False(float.IsNaN(p.X) || float.IsNaN(p.Y) || float.IsNaN(p.Z), "Finite position");
                Assert.False(float.IsNaN(v.X) || float.IsNaN(v.Y) || float.IsNaN(v.Z), "Finite velocity");
                maxExtent = MathF.Max(maxExtent, MathF.Max(MathF.Abs(p.X), MathF.Abs(p.Z)));
                if (MathF.Abs(p.X) <= fluid.BaseplateHalfSize && MathF.Abs(p.Z) <= fluid.BaseplateHalfSize)
                    minYOnPlate = MathF.Min(minYOnPlate, p.Y);
                maxSpeed = MathF.Max(maxSpeed, v.Length());
            }

            Assert.Less(settledDensity, initialDensity, "PBF solver must relax initial over-compression");
            Assert.LessOrEqual(settledDensity, fluid.RestDensity * 1.45f, "Settled density stabilizes near/below RestDensity");
            Assert.Greater(maxExtent, 1.3f, "Incompressibility spreads cluster laterally across slab");
            Assert.Less(maxExtent, fluid.BaseplateHalfSize, "Relaxed puddle stays on 64m slab without exploding");
            Assert.GreaterOrEqual(minYOnPlate, FluidSpatialCore.ParticleCollisionRadius - 0.02f, "Baseplate floor holds particles >= collision radius");
            Assert.LessOrEqual(maxSpeed, fluid.MaxSpeed + 0.01f, "Speeds stay clamped within MaxSpeed");

            return $"density {initialDensity:F1} -> {settledDensity:F1} (rho0={fluid.RestDensity:F1}), spreadR={maxExtent:F2}m";
        });

        runner.Run(Suite, "Baseplate edge spillover into void (|x| > halfPlate) & deep-void culling", () =>
        {
            var fluid = new FluidSpatialCore(maxCapacity: 4000);
            fluid.ConfigureBaseplateSize(32); // halfPlate = 16.0m
            Assert.Near(16.0f, fluid.BaseplateHalfSize, 1e-4f, "Half-plate == 16m");

            // Group A: safe center pool on slab
            var centerPool = new FluidSpatialCore(maxCapacity: 2000);
            centerPool.ConfigureBaseplateSize(32);
            centerPool.EmitFloodBurst(new Vector3(0f, 2.0f, 0f), 200, radius: 1.5f);
            for (int f = 0; f < 90; f++) centerPool.Step(1f / 60f);
            Assert.Equal(0, centerPool.CountParticlesBelowY(-0.5f), "Center pool stays supported above baseplate");

            // Group B: continuous hose stream aimed over +X edge of the floating baseplate (X = +16m)
            for (int f = 0; f < 15; f++)
            {
                fluid.EmitHoseStream(
                    origin: new Vector3(fluid.BaseplateHalfSize - 1.5f, 1.5f, 0f),
                    velocity: new Vector3(12.0f, 0.5f, 0f),
                    count: 16
                );
                fluid.Step(1f / 60f);
            }
            int emitted = fluid.ActiveCount;
            Assert.Equal(240, emitted, "240 continuous edge stream particles emitted");

            // Step 1.25s -> particles cross |x| > halfPlate and cascade down into the void below Y = -2m
            for (int f = 0; f < 75; f++)
                fluid.Step(1f / 60f);

            int spilledOverEdge = 0;
            var pos = fluid.Positions;
            for (int i = 0; i < pos.Length; i++)
            {
                if (MathF.Abs(pos[i].X) > fluid.BaseplateHalfSize && pos[i].Y < -1.0f)
                    spilledOverEdge++;
            }
            int belowVoid = fluid.CountParticlesBelowY(-2.0f);
            Assert.Greater(spilledOverEdge, 180, $"Majority of edge stream must pour over |x| > halfPlate into void (got {spilledOverEdge}/{emitted})");
            Assert.Greater(belowVoid, 180, $"Spilled water falls below Y = -2m (got {belowVoid}/{emitted})");

            // Step another 3.0s -> particles falling past VoidCullY (-42m) get culled cleanly
            for (int f = 0; f < 180; f++)
                fluid.Step(1f / 60f);
            Assert.Less(fluid.ActiveCount, 20, "Void-falling water past Y=-42m recycles cleanly");

            return $"spilledOverEdge={spilledOverEdge}/{emitted}, belowVoid={belowVoid}, remainingAfterCull={fluid.ActiveCount}";
        });

        runner.Run(Suite, "Structural occupancy grid containment (pools inside walled room, drains through breached wall)", () =>
        {
            var fluid = new FluidSpatialCore(maxCapacity: 8000);
            fluid.ConfigureBaseplateSize(64);
            fluid.SolverIterations = 3;

            // Build an enclosed 4m x 4m walled tank room centered at origin (6m tall walls):
            // Walls occupy X=[-3,-2], X=[2,3], Z=[-3,-2], Z=[2,3], Y=[0,6].
            // Interior open chamber is X in [-2, 2], Z in [-2, 2] -> deep pooling with real hydrostatic head!
            fluid.ClearOccupancyGrid();
            fluid.SetOccupancyBoxWorld(new Vector3(-3f, 0f, -3f), new Vector3(-2f, 6f, 3f), 1); // -X wall
            fluid.SetOccupancyBoxWorld(new Vector3(2f, 0f, -3f), new Vector3(3f, 6f, 3f), 1);  // +X wall
            fluid.SetOccupancyBoxWorld(new Vector3(-3f, 0f, -3f), new Vector3(3f, 6f, -2f), 1); // -Z wall
            fluid.SetOccupancyBoxWorld(new Vector3(-3f, 0f, 2f), new Vector3(3f, 6f, 3f), 1);  // +Z wall

            // Emit 750 water particles inside the walled chamber
            fluid.EmitFloodBurst(new Vector3(0f, 1.5f, 0f), 750, radius: 1.35f);
            Assert.Equal(750, fluid.ActiveCount, "750 flood particles emitted in room");

            // Step 75 frames (1.25s): water splashes against walls and MUST pool inside!
            for (int f = 0; f < 75; f++)
                fluid.Step(1f / 60f);

            var roomMin = new Vector3(-2.1f, 0f, -2.1f);
            var roomMax = new Vector3(2.1f, 8.0f, 2.1f);
            int insideIntact = fluid.CountParticlesInBounds(roomMin, roomMax);
            double containmentRatio = (double)insideIntact / fluid.ActiveCount;
            Assert.GreaterOrEqual(containmentRatio, 0.95,
                $"Walled room must retain >=95% of water, retained {insideIntact}/{fluid.ActiveCount} ({containmentRatio:P1})");

            // Now blast open a missing wall doorway along +X wall: X=[2,3], Z=[-1,1], Y=[0,4] -> 0
            fluid.SetOccupancyBoxWorld(new Vector3(2f, 0f, -1f), new Vector3(3f, 4f, 1f), 0);

            // Step 120 more frames (2.0s): hydrostatic head drains water cleanly through the breach into X > 3.0!
            for (int f = 0; f < 120; f++)
                fluid.Step(1f / 60f);

            int drainedOutside = fluid.CountParticlesInBounds(
                new Vector3(3.0f, 0f, -16f),
                new Vector3(32f, 6.0f, 16f)
            );
            int insideAfterBreach = fluid.CountParticlesInBounds(roomMin, roomMax);
            Assert.Greater(drainedOutside, 80, $"Water must drain out breached +X wall (only {drainedOutside} drained)");
            Assert.Less(insideAfterBreach, insideIntact - 80, "Interior water level drops as room drains");

            return $"walled containment={insideIntact}/750 ({containmentRatio:P1}), drained out breach={drainedOutside}";
        });

        runner.Run(Suite, "Cross-engine StressGraph -> OccupancyGrid -> Hose Glass Coupling & Rewind Evaporation", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var graph = new StressGraphCore(cat);
            var fluid = new FluidSpatialCore(maxCapacity: 8000);
            fluid.ConfigureBaseplateSize(64);

            // Place a window_wall at (0, 0, 0) in StressGraphCore and sync occupancy directly to FluidSpatialCore
            int winId = graph.PlacePiece(new GridPos(0, 0, 0), 0, "window_wall", "concrete", runStressCheck: true);
            Assert.Greater(winId, 0, "Window wall placed");

            graph.GetOccupancyGrid(
                fluid.OccupancyGrid,
                FluidSpatialCore.GridX,
                FluidSpatialCore.GridY,
                FluidSpatialCore.GridZ,
                fluid.GridOrigin,
                fluid.CellSize
            );

            // Verify glass occupancy cell (2) is present right where the window_wall sits
            byte sampled = fluid.SampleOccupancyWorld(new Vector3(0.0f, 1.0f, 0.0f));
            Assert.Equal((byte)2, sampled, "Window pane rasterized as glass (2) in FluidSpatialCore");

            // Fire high-pressure hose stream at the window from Z = -1.2m toward +Z
            fluid.EmitHoseStream(new Vector3(0f, 1.0f, -1.1f), new Vector3(0f, 0f, 24f), count: 80, nozzleRadius: 0.12f);
            Span<FluidCouplingSample> coupling = stackalloc FluidCouplingSample[32];
            int sampleCount = fluid.CollectCouplingSamples(coupling);
            Assert.Greater(sampleCount, 0, "Coupling samples generated");

            bool glassHitDetected = false;
            for (int i = 0; i < sampleCount; i++)
            {
                if (coupling[i].TouchedGlass && coupling[i].MaxSpeed > 15f)
                    glassHitDetected = true;
            }
            Assert.True(glassHitDetected, "High-pressure Fire Hose must detect TouchedGlass coupling on window_wall");

            // Rewind evaporation: 0.5s mist-out clears all active particles cleanly (stepped at 60 Hz)
            fluid.BeginRewindEvaporation(0.5f);
            Assert.True(fluid.IsEvaporating, "IsEvaporating active");
            for (int f = 0; f < 15; f++) fluid.Step(1f / 60f); // 0.25s elapsed
            Assert.InRange(fluid.EvaporationAlpha, 0.45, 0.55, "Halfway through 0.5s evaporation");
            for (int f = 0; f < 20; f++) fluid.Step(1f / 60f); // past 0.5s total
            Assert.Equal(0, fluid.ActiveCount, "All water evaporated cleanly during rewind");
            Assert.False(fluid.IsEvaporating, "Evaporation completed");

            // Quality tier cap check (Low tier = 5,000 max water particles)
            fluid.ApplyQualityPreset(cat.QualityPresets[QualityTier.Low]);
            fluid.EmitFloodBurst(new Vector3(0f, 2.0f, 0f), 6000, radius: 4.0f);
            Assert.Equal(5000, fluid.ActiveCount, "Low quality preset strictly caps active particles at 5,000");

            return "StressGraph->Occupancy glass hit detected, 0.5s rewind evap & 5k cap verified";
        });

        runner.Run(Suite, "FluidSpatialCore PBF Benchmark: 500 & 1,500 active particles CPU fallback timings", () =>
        {
            double RunBench(int particleCount, int iterations, int steps)
            {
                var fluid = new FluidSpatialCore(maxCapacity: Math.Max(4000, particleCount));
                fluid.ConfigureBaseplateSize(64);
                fluid.SolverIterations = iterations;
                fluid.EmitFloodBurst(new Vector3(0f, 2.2f, 0f), particleCount, radius: 3.0f);

                // Warmup
                for (int w = 0; w < 5; w++) fluid.Step(1f / 60f);

                var sw = Stopwatch.StartNew();
                for (int s = 0; s < steps; s++) fluid.Step(1f / 60f);
                sw.Stop();
                return sw.Elapsed.TotalMilliseconds / steps;
            }

            double avg500 = RunBench(particleCount: 500, iterations: 3, steps: 20);
            double avg1500 = RunBench(particleCount: 1500, iterations: 3, steps: 15);

#if DEBUG
            const double limit500Ms = 55.0;
            const double limit1500Ms = 180.0;
#else
            const double limit500Ms = 25.0;
            const double limit1500Ms = 85.0;
#endif

            runner.RecordBenchmark("FluidSpatialCore (500p, 3 iter)", "Avg CPU PBF step", avg500, "ms", $"< {limit500Ms:F1} ms");
            runner.RecordBenchmark("FluidSpatialCore (1,500p, 3 iter)", "Avg CPU PBF step", avg1500, "ms", $"< {limit1500Ms:F1} ms");

            Assert.Less(avg500, limit500Ms, $"500p CPU PBF step took {avg500:F2}ms");
            Assert.Less(avg1500, limit1500Ms, $"1,500p CPU PBF step took {avg1500:F2}ms");

            return $"500p(3-iter)={avg500:F2}ms/step, 1,500p(3-iter)={avg1500:F2}ms/step";
        });
    }
}
