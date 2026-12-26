using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using DestructionSandbox.Data;
using DestructionSandbox.Elemental;

namespace DestructionSandbox.Tests;

public static class ThermalHeatTests
{
    private const string Suite = "Thermal Fire / Wind / Water Cooling";

    public static void Register(TestRunner runner)
    {
        Console.WriteLine();
        Console.WriteLine($"[{Suite}]");

        runner.Run(Suite, "Wood burn-through pacing stays within 15-25s with char & edge weakening", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var core = new ThermalHeatCore(cat, solverHz: 6.0f);
            core.RegisterNode(1, new GridPos(0, 0, 0), "wood");

            // Idle check first: zero steps when nothing is hot
            var output = new ThermalStepOutput();
            Assert.True(core.IsIdle, "Core should be idle before ignition");
            Assert.Equal(0, core.Advance(0.5f, output), "Idle Advance must execute 0 steps");

            bool ignited = core.IgniteNode(1, 1.0f, output);
            Assert.True(ignited, "Wood node must ignite on 1.0 heat");
            Assert.Equal(1, core.BurningNodeCount, "BurningNodeCount == 1");
            Assert.False(core.IsIdle, "Core no longer idle");

            float elapsed = 0f;
            float dt = core.FixedStepSec;
            float burnThroughTime = -1f;
            float totalDamage = 0f;
            float midChar = 0f;
            float midIntegrity = 1f;

            for (int step = 0; step < 300; step++) // up to 50s
            {
                core.StepFixed(dt, output);
                elapsed += dt;

                if (MathF.Abs(elapsed - 10.0f) < dt * 0.6f && core.TryGetNodeState(1, out var mid))
                {
                    midChar = mid.CharAmount;
                    midIntegrity = mid.EdgeIntegrity;
                }

                foreach (var dmg in output.DamageCommands)
                {
                    if (dmg.NodeId == 1)
                    {
                        totalDamage += dmg.Damage;
                        if (dmg.IsBurnThrough && burnThroughTime < 0f)
                            burnThroughTime = elapsed;
                    }
                }

                if (burnThroughTime > 0f) break;
            }

            Assert.InRange(burnThroughTime, 15.0, 25.0, "Wood burn-through time (s)");
            Assert.InRange(midChar, 0.30, 0.78, "Mid-burn char progression (~10s)");
            Assert.InRange(midIntegrity, 0.25, 0.70, "Mid-burn edge integrity weakening (~10s)");
            Assert.Greater(totalDamage, cat.GetMaterial("wood").BaseHp, "Cumulative burn damage exceeds wood BaseHp");

            Assert.True(core.TryGetNodeState(1, out var finalState), "Final state exists");
            Assert.Near(1.0f, finalState.CharAmount, 0.02f, "Final CharAmount");
            Assert.Near(0.0f, finalState.EdgeIntegrity, 0.02f, "Final EdgeIntegrity");

            // Verify FireBurnSpeedScale = 2.0 doubles burn rate
            var fastCore = new ThermalHeatCore(cat, solverHz: 6.0f);
            fastCore.ApplyConfig(new ElementalConfig { FireBurnSpeedScale = 2.0f, WindSpeed = 5.5f, WindGustAmplitude = 0f });
            fastCore.RegisterNode(2, new GridPos(0, 0, 0), "wood");
            fastCore.IgniteNode(2, 1.0f);
            float fastElapsed = 0f;
            float fastBurnTime = -1f;
            for (int step = 0; step < 200; step++)
            {
                fastCore.StepFixed(dt, output);
                fastElapsed += dt;
                foreach (var dmg in output.DamageCommands)
                {
                    if (dmg.NodeId == 2 && dmg.IsBurnThrough)
                    {
                        fastBurnTime = fastElapsed;
                        break;
                    }
                }
                if (fastBurnTime > 0f) break;
            }
            Assert.InRange(fastBurnTime, 7.0, 13.0, "2x burn speed burn-through time");

            return $"burn-through={burnThroughTime:F2}s (2x={fastBurnTime:F2}s), midChar={midChar:F2}, dmg={totalDamage:F1}";
        });

        runner.Run(Suite, "Wind skews heat spread downwind vs. upwind and jumps gaps", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var core = new ThermalHeatCore(cat, solverHz: 6.0f);
            core.ApplyConfig(new ElementalConfig
            {
                WindDirectionDeg = 0f,     // Strictly +X
                WindSpeed = 9.0f,
                WindGustAmplitude = 0.0f,
                WindGustFreq = 0.35f,
                HeatSpreadRadius = 2.8f,
                WindHeatSkew = 0.45f,
                FireBurnSpeedScale = 1.0f
            });

            // Source at (0,0,0), symmetric close neighbors at +/-2m and gap neighbors at +/-4m
            core.RegisterNode(10, new Vector3(0f, 1f, 0f), "wood");
            core.RegisterNode(11, new Vector3(2.2f, 1f, 0f), "wood");  // downwind close
            core.RegisterNode(12, new Vector3(-2.2f, 1f, 0f), "wood"); // upwind close
            core.RegisterNode(13, new Vector3(4.2f, 1f, 0f), "wood");  // downwind gap
            core.RegisterNode(14, new Vector3(-4.2f, 1f, 0f), "wood"); // upwind gap

            core.IgniteNode(10, 1.2f);
            var output = new ThermalStepOutput();

            float downwindCloseIgniteAt = -1f;
            float upwindCloseIgniteAt = -1f;
            float downwindGapIgniteAt = -1f;
            float upwindGapIgniteAt = -1f;
            float elapsed = 0f;

            for (int step = 0; step < 90; step++) // 15 seconds
            {
                core.StepFixed(core.FixedStepSec, output);
                elapsed += core.FixedStepSec;

                if (downwindCloseIgniteAt < 0 && core.TryGetNodeState(11, out var s11) && s11.IsBurning)
                    downwindCloseIgniteAt = elapsed;
                if (upwindCloseIgniteAt < 0 && core.TryGetNodeState(12, out var s12) && s12.IsBurning)
                    upwindCloseIgniteAt = elapsed;
                if (downwindGapIgniteAt < 0 && core.TryGetNodeState(13, out var s13) && s13.IsBurning)
                    downwindGapIgniteAt = elapsed;
                if (upwindGapIgniteAt < 0 && core.TryGetNodeState(14, out var s14) && s14.IsBurning)
                    upwindGapIgniteAt = elapsed;
            }

            Assert.Greater(core.CurrentWind.X, 8.5f, "Wind vector should point along +X");
            Assert.Greater(downwindCloseIgniteAt, 0f, "Downwind close node must ignite");
            Assert.Greater(downwindGapIgniteAt, 0f, "Downwind gap node (4.2m) must ignite across gap");
            Assert.True(upwindGapIgniteAt < 0f, $"Upwind gap node (-4.2m) must NOT ignite, ignited at {upwindGapIgniteAt:F2}s");

            // Downwind close ignites faster than upwind close (or upwind doesn't ignite at all)
            if (upwindCloseIgniteAt > 0f)
                Assert.Less(downwindCloseIgniteAt, upwindCloseIgniteAt, "Downwind ignites faster than upwind");

            core.TryGetNodeState(11, out var dwState);
            core.TryGetNodeState(12, out var uwState);
            Assert.Greater(dwState.Heat, uwState.Heat, "Downwind heat exceeds upwind heat");

            return $"downwind close={downwindCloseIgniteAt:F2}s, downwind gap(4.2m)={downwindGapIgniteAt:F2}s, upwind gap=unignited";
        });

        runner.Run(Suite, "Soot accumulates on neighboring brick & concrete without igniting them", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var core = new ThermalHeatCore(cat, solverHz: 6.0f);
            core.ApplyConfig(new ElementalConfig
            {
                WindDirectionDeg = 0f,
                WindSpeed = 5.0f,
                WindGustAmplitude = 0f,
                HeatSpreadRadius = 2.8f,
                WindHeatSkew = 0.45f
            });

            core.RegisterNode(1, new GridPos(0, 0, 0), "wood");     // burning source
            core.RegisterNode(2, new GridPos(1, 0, 0), "brick");    // downwind brick wall
            core.RegisterNode(3, new GridPos(0, 1, 0), "concrete"); // concrete slab directly above
            core.RegisterNode(4, new GridPos(1, 1, 0), "steel");    // steel beam above + downwind

            core.IgniteNode(1, 1.2f);
            var output = new ThermalStepOutput();
            int sootVisualDeltas = 0;

            for (int step = 0; step < 60; step++) // 10s
            {
                core.StepFixed(core.FixedStepSec, output);
                foreach (var d in output.VisualDeltas)
                {
                    if ((d.NodeId == 2 || d.NodeId == 3) && d.SootAmount > 0.01f)
                        sootVisualDeltas++;
                }
            }

            Assert.True(core.TryGetNodeState(2, out var brick), "Brick tracked");
            Assert.True(core.TryGetNodeState(3, out var concrete), "Concrete tracked");
            Assert.True(core.TryGetNodeState(4, out var steel), "Steel tracked");

            Assert.False(brick.IsBurning, "Brick must NOT ignite");
            Assert.False(concrete.IsBurning, "Concrete must NOT ignite");
            Assert.False(steel.IsBurning, "Steel must NOT ignite");

            Assert.Equal(0f, brick.CharAmount, "Brick CharAmount == 0");
            Assert.Equal(0f, concrete.CharAmount, "Concrete CharAmount == 0");
            Assert.Greater(brick.SootAmount, 0.20f, "Brick soot accumulated");
            Assert.Greater(concrete.SootAmount, 0.20f, "Concrete soot accumulated");
            Assert.Greater(steel.SootAmount, 0.05f, "Steel soot accumulated");
            Assert.Greater(brick.SootAmount, steel.SootAmount, "Higher SootSusceptibility brick gets more soot than steel");
            Assert.Greater(sootVisualDeltas, 0, "VisualDeltas emitted for soot updates");

            return $"soot brick={brick.SootAmount:F2}, concrete={concrete.SootAmount:F2}, steel={steel.SootAmount:F2}";
        });

        runner.Run(Suite, "Water cooling raises wetness, extinguishes flames, emits steam, prevents immediate re-ignition", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var core = new ThermalHeatCore(cat, solverHz: 6.0f);
            var woodPos = new GridPos(0, 0, 0);
            var worldPos = woodPos.ToWorldCenter(2.0f);
            core.RegisterNode(1, woodPos, "wood");

            var output = new ThermalStepOutput();
            Assert.True(core.IgniteNode(1, 1.3f, output), "Initial ignition succeeds");
            core.StepFixed(core.FixedStepSec, output);
            Assert.Equal(1, core.BurningNodeCount, "1 burning node before water");

            // Spray water cooling onto burning wood
            output.Clear();
            int extinguished = core.ApplyWaterCooling(worldPos, radius: 3.0f, coolingStrength: 1.5f, output);
            Assert.Equal(1, extinguished, "Water cooling must extinguish burning wood");
            Assert.Equal(0, core.BurningNodeCount, "BurningNodeCount drops to 0");
            Assert.Greater(output.SteamBursts.Count, 0, "SteamBurst events must be emitted");
            Assert.Greater(output.TotalSteamActivity, 0.2f, "TotalSteamActivity > 0.2");
            Assert.Equal(1, output.NewlyExtinguishedNodes.Count, "NewlyExtinguishedNodes recorded");

            Assert.True(core.TryGetNodeState(1, out var wetState), "Node state exists");
            Assert.False(wetState.IsBurning, "Wood is extinguished");
            Assert.Greater(wetState.Wetness, 0.5f, "Wetness raised substantially by water");

            // Attempt immediate re-ignition with normal ignition heat -> MUST NOT re-ignite while wet!
            output.Clear();
            bool immediateReignite = core.IgniteNode(1, 0.85f, output);
            Assert.False(immediateReignite, "Wet wood must resist immediate re-ignition");
            Assert.Greater(output.SteamBursts.Count, 0, "Boiling off wetness must generate steam");

            core.TryGetNodeState(1, out var afterResist);
            Assert.Less(afterResist.Wetness, wetState.Wetness, "Incoming heat boiled away some wetness");
            Assert.False(afterResist.IsBurning, "Still not burning while wet");

            // Apply sustained heavy heat until wetness boils off -> CAN re-ignite once dry
            bool reignitedAfterDry = false;
            for (int i = 0; i < 6; i++)
            {
                if (core.IgniteNode(1, 0.9f, output))
                {
                    reignitedAfterDry = true;
                    break;
                }
            }
            Assert.True(reignitedAfterDry, "Wood should re-ignite once wetness boils off");

            return $"wetness={wetState.Wetness:F2}, steamBursts={output.SteamBursts.Count}, resisted immediate re-ignition";
        });

        runner.Run(Suite, "Burning fuel puddle longevity, upward ignition & firelight clustering", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var core = new ThermalHeatCore(cat, solverHz: 6.0f);
            core.ApplyConfig(new ElementalConfig { WindSpeed = 2.0f, WindGustAmplitude = 0f });

            // Overhead wood beam above puddle
            core.RegisterNode(100, new Vector3(0f, 3.0f, 0f), "wood");
            core.RegisterNode(101, new Vector3(1.5f, 3.0f, 0f), "wood");

            float puddleDur = cat.GetProp("fuel_tank").PuddleDurationSec; // 16.0s
            float puddleRad = cat.GetProp("fuel_tank").PuddleRadius;      // 4.6m
            int pid = core.SpawnBurningFuelPuddle(new Vector3(0f, 0.1f, 0f), puddleRad, puddleDur);
            Assert.Greater(pid, 0, "Valid puddle ID");
            Assert.Equal(1, core.ActivePuddleCount, "1 active puddle");

            var output = new ThermalStepOutput();
            float elapsed = 0f;
            bool overheadIgnited = false;
            int propHeatZonesSeen = 0;
            bool stillAliveAt14s = false;
            var lights = new List<FireLightCluster>();

            for (int step = 0; step < 120; step++) // 20s
            {
                core.StepFixed(core.FixedStepSec, output);
                elapsed += core.FixedStepSec;

                if (output.PropHeatZones.Count > 0) propHeatZonesSeen++;
                if (core.TryGetNodeState(100, out var s100) && s100.IsBurning)
                    overheadIgnited = true;

                if (MathF.Abs(elapsed - 14.0f) < core.FixedStepSec * 0.6f)
                {
                    stillAliveAt14s = core.ActivePuddleCount == 1;
                    core.ComputeFirelightClusters(maxLights: 4, shadowCastingLights: 2, lights);
                }
            }

            Assert.True(stillAliveAt14s, "16s fuel puddle should still be burning at 14s");
            Assert.Equal(0, core.ActivePuddleCount, "16s fuel puddle should expire by 20s");
            Assert.True(overheadIgnited, "Fuel puddle upward heat must ignite overhead wood");
            Assert.Greater(propHeatZonesSeen, 50, "Fuel puddle emits PropHeatZones throughout life");
            Assert.Greater(lights.Count, 0, "Firelight clusters generated");
            Assert.LessOrEqual(lights.Count, 4, "Firelight clusters respect maxLights cap");
            Assert.True(lights[0].CastShadows, "Brightest cluster casts shadows when shadowCastingLights >= 1");

            // Benchmark: 100 active burning/neighbor nodes step timing
            var benchCore = new ThermalHeatCore(cat, solverHz: 6.0f);
            int id = 1;
            for (int x = 0; x < 10; x++)
                for (int z = 0; z < 10; z++)
                    benchCore.RegisterNode(id++, new GridPos(x, 0, z), (x + z) % 2 == 0 ? "wood" : "brick");
            for (int i = 1; i <= 25; i += 2) benchCore.IgniteNode(i, 1.2f);
            benchCore.SpawnBurningFuelPuddle(new Vector3(8f, 0.1f, 8f), 4.6f, 16f);

            for (int w = 0; w < 5; w++)
                benchCore.StepFixed(benchCore.FixedStepSec, output);

            const int benchSteps = 60;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < benchSteps; i++)
                benchCore.StepFixed(benchCore.FixedStepSec, output);
            sw.Stop();
            double avgStepMs = sw.Elapsed.TotalMilliseconds / benchSteps;
            runner.RecordBenchmark("ThermalHeatCore (100 nodes)", "Avg 6Hz step", avgStepMs, "ms", "< 3.5 ms");
            Assert.Less(avgStepMs, 3.5, "Thermal 6Hz step should stay well under 3.5ms");

            return $"16s puddle alive@14s, expired@20s, overhead ignited, bench={avgStepMs:F3}ms/step";
        });
    }
}
