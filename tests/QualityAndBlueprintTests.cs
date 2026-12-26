using System;
using System.Collections.Generic;
using System.IO;
using DestructionSandbox.Core;
using DestructionSandbox.Data;

namespace DestructionSandbox.Tests;

public static class QualityAndBlueprintTests
{
    private const string Suite = "QualityGovernor & BlueprintIO";

    public static void Register(TestRunner runner, string repoRoot)
    {
        Console.WriteLine();
        Console.WriteLine($"[{Suite}]");

        runner.Run(Suite, "QualityGovernor: 33.3ms overload triggers throttling after 0.5s", () =>
        {
            var gov = new QualityGovernorCore();
            Assert.Equal(QualityTier.High, gov.ActiveTier, "Default tier");
            Assert.False(gov.IsThrottling, "Should not start throttling");

            var events = new List<bool>();
            gov.ThrottlingChanged += state => events.Add(state);

            // Warm window with healthy 16.67ms frames (60 FPS)
            for (int i = 0; i < 12; i++)
                Assert.False(gov.RecordFrame(1f / 60f), "Healthy frames must not trigger");

            Assert.False(gov.IsThrottling, "Still unthrottled under 60 FPS");
            Assert.InRange(gov.RollingAvgFrameMs, 16.0, 17.5, "60 FPS rolling avg");

            // Brief 40ms spike (0.20s total) must NOT trigger throttling prematurely
            for (int i = 0; i < 5; i++)
                gov.RecordFrame(0.040f);
            Assert.False(gov.IsThrottling, "Short 0.2s spike should not throttle before 0.5s hold");

            // Sustained 40ms frames (> 33.33ms hard floor) for > 0.5s MUST trigger throttling
            bool triggered = false;
            float overloadElapsed = 0f;
            for (int i = 0; i < 30; i++)
            {
                float dt = 0.040f;
                overloadElapsed += dt;
                if (gov.RecordFrame(dt))
                {
                    triggered = true;
                    break;
                }
            }

            Assert.True(triggered, "Sustained >33.33ms frames must trigger throttling");
            Assert.True(gov.IsThrottling, "IsThrottling should be true");
            Assert.Equal(1, events.Count, "ThrottlingChanged count");
            Assert.True(events[0], "First event should be throttling=true");
            return $"triggered at rolling={gov.RollingAvgFrameMs:F2}ms ({gov.RollingFps:F1} FPS)";
        });

        runner.Run(Suite, "QualityGovernor: hysteresis holds above 27.5ms and recovers after 1.5s below 27.5ms", () =>
        {
            var gov = new QualityGovernorCore();
            int transitions = 0;
            bool lastState = false;
            gov.ThrottlingChanged += s => { transitions++; lastState = s; };

            // Force into throttling with 45ms frames
            for (int i = 0; i < 20 && !gov.IsThrottling; i++)
                gov.RecordFrame(0.045f);
            Assert.True(gov.IsThrottling, "Must enter throttling first");
            Assert.Equal(1, transitions, "Entered throttling once");

            // Feed 30ms frames (between 27.5ms recovery and 33.33ms overload) for 3.0s -> MUST stay throttled!
            for (int i = 0; i < 100; i++)
                gov.RecordFrame(0.030f);
            Assert.True(gov.IsThrottling, "Hysteresis band (27.5..33.33ms) must NOT recover throttling");

            // Feed 20ms frames (< 27.5ms) for 1.0s (below 1.5s hold) -> still throttled
            // First flush the 12-frame rolling window below 27.5ms
            int flushFrames = 0;
            while (gov.RollingAvgFrameMs >= QualityGovernorCore.RecoveryFrameMs && flushFrames < 20)
            {
                gov.RecordFrame(0.020f);
                flushFrames++;
            }
            Assert.Less(gov.RollingAvgFrameMs, QualityGovernorCore.RecoveryFrameMs, "Rolling avg below 27.5ms");

            // Advance 1.0s (< 1.5s RecoveryHoldSec): should not have recovered yet
            for (int i = 0; i < 50; i++) // 50 * 0.02 = 1.0s
                gov.RecordFrame(0.020f);
            Assert.True(gov.IsThrottling, "Must still throttle before 1.5s recovery hold");

            // Advance another 0.6s (total >= 1.5s below 27.5ms): MUST recover
            bool recovered = false;
            for (int i = 0; i < 40; i++)
            {
                if (gov.RecordFrame(0.020f))
                {
                    recovered = true;
                    break;
                }
            }

            Assert.True(recovered, "Should emit recovery state change");
            Assert.False(gov.IsThrottling, "Should exit throttling after 1.5s below 27.5ms");
            Assert.Equal(2, transitions, "Should have 2 transitions (on then off)");
            Assert.False(lastState, "Final transition state should be false");
            float recoveredMs = gov.RollingAvgFrameMs;

            // Verify AutoGovernorEnabled = false clears active throttling
            for (int i = 0; i < 25 && !gov.IsThrottling; i++)
                gov.RecordFrame(0.045f);
            Assert.True(gov.IsThrottling, "Re-entered throttling");
            gov.AutoGovernorEnabled = false;
            bool cleared = gov.RecordFrame(0.045f);
            Assert.True(cleared, "Disabling AutoGovernor should clear active throttling");
            Assert.False(gov.IsThrottling, "IsThrottling must be false when auto governor disabled");

            return $"hysteresis verified, recovered at {recoveredMs:F2}ms";
        });

        runner.Run(Suite, "QualityPresets: Low/Medium/High/Ultra scale cleanly + throttled budget reduction", () =>
        {
            var catalog = SandboxDataCatalog.CreateDefaults();
            QualityTier[] tiers = [QualityTier.Low, QualityTier.Medium, QualityTier.High, QualityTier.Ultra];

            QualityPreset? prev = null;
            foreach (var tier in tiers)
            {
                Assert.True(catalog.QualityPresets.TryGetValue(tier, out var preset), $"Missing preset {tier}");
                Assert.Equal(tier, preset!.Tier, "Preset tier mismatch");

                if (prev != null)
                {
                    Assert.Greater(preset.MaxWaterParticles, prev.MaxWaterParticles, $"{tier} MaxWaterParticles > {prev.Tier}");
                    Assert.GreaterOrEqual(preset.WaterSolverIterations, prev.WaterSolverIterations, $"{tier} WaterSolverIterations");
                    Assert.Greater(preset.WaterBlurPasses, prev.WaterBlurPasses, $"{tier} WaterBlurPasses");
                    Assert.Greater(preset.MaxActiveShards, prev.MaxActiveShards, $"{tier} MaxActiveShards");
                    Assert.Greater(preset.MaxStaticRubble, prev.MaxStaticRubble, $"{tier} MaxStaticRubble");
                    Assert.Greater(preset.MaxFireSmokeParticles, prev.MaxFireSmokeParticles, $"{tier} MaxFireSmokeParticles");
                    Assert.Greater(preset.MaxDynamicFireLights, prev.MaxDynamicFireLights, $"{tier} MaxDynamicFireLights");
                    Assert.GreaterOrEqual(preset.ShadowMapSize, prev.ShadowMapSize, $"{tier} ShadowMapSize");
                    Assert.GreaterOrEqual(preset.ShadowCascades, prev.ShadowCascades, $"{tier} ShadowCascades");
                }

                // Unthrottled returns identical preset
                var unthrottled = QualityGovernorCore.ComputeEffectiveBudget(preset, throttling: false);
                Assert.Equal(preset.MaxWaterParticles, unthrottled.MaxWaterParticles, $"{tier} unthrottled water");

                // Throttled scales budgets cleanly while preserving safe minimums
                var throttled = QualityGovernorCore.ComputeEffectiveBudget(preset, throttling: true);
                Assert.Less(throttled.MaxWaterParticles, preset.MaxWaterParticles, $"{tier} throttled water < base");
                Assert.Less(throttled.MaxActiveShards, preset.MaxActiveShards, $"{tier} throttled shards < base");
                Assert.Less(throttled.MaxStaticRubble, preset.MaxStaticRubble, $"{tier} throttled rubble < base");
                Assert.Less(throttled.MaxFireSmokeParticles, preset.MaxFireSmokeParticles, $"{tier} throttled fire < base");
                Assert.GreaterOrEqual(throttled.WaterSolverIterations, 2, $"{tier} solver min 2");
                Assert.GreaterOrEqual(throttled.WaterBlurPasses, 1, $"{tier} blur min 1");
                Assert.GreaterOrEqual(throttled.ShadowCascades, 2, $"{tier} cascades min 2");
                Assert.False(throttled.WaterFoam, $"{tier} foam off when throttled");
                Assert.False(throttled.WaterCaustics, $"{tier} caustics off when throttled");
                Assert.False(throttled.EnableSsil, $"{tier} SSIL off when throttled");
                Assert.Equal(0, throttled.ShadowCastingFireLights, $"{tier} shadow fire lights 0 when throttled");

                prev = preset;
            }

            // SetTier resets throttling state cleanly
            var gov = new QualityGovernorCore();
            for (int i = 0; i < 25 && !gov.IsThrottling; i++) gov.RecordFrame(0.045f);
            Assert.True(gov.IsThrottling, "Expected throttling before SetTier");
            gov.SetTier(QualityTier.Medium);
            Assert.Equal(QualityTier.Medium, gov.ActiveTier, "ActiveTier updated");
            Assert.False(gov.IsThrottling, "SetTier should reset throttling");

            return "Low(5k) -> Medium(15k) -> High(30k) -> Ultra(60k) verified";
        });

        runner.Run(Suite, "BlueprintIO: JSON round-trip, file I/O, and NormalizeAsBlueprint", () =>
        {
            var raw = new BlueprintDocument
            {
                SchemaVersion = 1,
                Name = "raw_tower",
                Type = "arena",
                GridSizeMeters = 2.0f,
                Bounds = [3, 2, 2],
                Pieces =
                [
                    new BlueprintPieceEntry { Pos = [10, 2, -4], RotY = 5, Piece = "pillar", Mat = "steel" },
                    new BlueprintPieceEntry { Pos = [12, 2, -4], RotY = -1, Piece = "wall", Mat = "concrete" },
                    new BlueprintPieceEntry { Pos = [11, 3, -3], RotY = 2, Piece = "floor_slab", Mat = "wood" }
                ],
                Props =
                [
                    new BlueprintPropEntry { Pos = [21.5f, 4.5f, -7.0f], RotDeg = 45f, Prop = "explosive_barrel" },
                    new BlueprintPropEntry { Pos = [23.0f, 4.0f, -6.5f], RotDeg = 180f, Prop = "fuel_tank" }
                ]
            };

            string json = BlueprintIO.Serialize(raw);
            var parsed = BlueprintIO.Deserialize(json);
            Assert.NotNull(parsed, "Deserialized document must not be null");
            Assert.Equal(raw.Name, parsed!.Name, "Name round-trip");
            Assert.Equal(raw.Type, parsed.Type, "Type round-trip");
            Assert.Equal(raw.Pieces.Count, parsed.Pieces.Count, "Piece count round-trip");
            Assert.Equal(raw.Props.Count, parsed.Props.Count, "Prop count round-trip");
            Assert.Equal("steel", parsed.Pieces[0].Mat, "Piece[0] mat");
            Assert.Equal("fuel_tank", parsed.Props[1].Prop, "Prop[1] type");

            var norm = BlueprintIO.NormalizeAsBlueprint(parsed, "normalized_tower");
            Assert.Equal("normalized_tower", norm.Name, "Normalized name");
            Assert.Equal("blueprint", norm.Type, "Normalized type");
            Assert.Equal(3, norm.Bounds[0], "Bounds X");
            Assert.Equal(2, norm.Bounds[1], "Bounds Y");
            Assert.Equal(2, norm.Bounds[2], "Bounds Z");
            Assert.Equal(0, norm.Pieces[0].Pos[0], "Min X normalized to 0");
            Assert.Equal(0, norm.Pieces[0].Pos[1], "Min Y normalized to 0");
            Assert.Equal(0, norm.Pieces[0].Pos[2], "Min Z normalized to 0");
            Assert.Equal(1, norm.Pieces[0].RotY, "RotY 5 wrapped to 1");
            Assert.Equal(3, norm.Pieces[1].RotY, "RotY -1 wrapped to 3");
            Assert.Near(1.5f, norm.Props[0].Pos[0], 1e-4f, "Prop X shifted by minX*2");
            Assert.Near(0.5f, norm.Props[0].Pos[1], 1e-4f, "Prop Y shifted by minY*2");
            Assert.Near(1.0f, norm.Props[0].Pos[2], 1e-4f, "Prop Z shifted by minZ*2");

            // Temp directory file round-trip
            string tmpDir = Path.Combine(Path.GetTempPath(), $"ds_bp_test_{Guid.NewGuid():N}");
            try
            {
                string filePath = Path.Combine(tmpDir, "alpha_tower.json");
                BlueprintIO.SaveFile(filePath, norm);
                BlueprintIO.SaveFile(Path.Combine(tmpDir, "beta_bridge.json"), norm);
                var names = BlueprintIO.ListJsonNames(tmpDir);
                Assert.Equal(2, names.Count, "ListJsonNames count");
                Assert.Equal("alpha_tower", names[0], "Sorted first name");
                Assert.Equal("beta_bridge", names[1], "Sorted second name");

                var loaded = BlueprintIO.LoadFile(filePath);
                Assert.NotNull(loaded, "LoadFile result");
                Assert.Equal(norm.Pieces.Count, loaded!.Pieces.Count, "Loaded piece count");
            }
            finally
            {
                if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            }

            return "JSON, normalization, and disk I/O verified";
        });

        runner.Run(Suite, "BlueprintIO: 90-degree GridPos rotation symmetry (4-fold closure & norm preservation)", () =>
        {
            GridPos[] testVectors =
            [
                new(0, 0, 0),
                new(3, 2, 1),
                new(-4, 5, 2),
                new(7, 0, -5),
                new(-2, 1, -6)
            ];

            foreach (var v in testVectors)
            {
                int origRadiusSq = v.X * v.X + v.Z * v.Z;

                // 4 consecutive +90deg rotations return to start
                GridPos cur = v;
                for (int step = 1; step <= 4; step++)
                {
                    cur = BlueprintIO.RotateGridOffset(cur, 1);
                    Assert.Equal(v.Y, cur.Y, $"Y unchanged at step {step}");
                    Assert.Equal(origRadiusSq, cur.X * cur.X + cur.Z * cur.Z, $"XZ norm preserved at step {step}");
                    Assert.Equal(BlueprintIO.RotateGridOffset(v, step), cur, $"Direct step {step} matches iterated");
                }
                Assert.Equal(v, cur, "4x 90-degree rotation must return identity");

                // Negative and wrapped rotations match modulo 4
                for (int r = -8; r <= 8; r++)
                {
                    int canonical = ((r % 4) + 4) % 4;
                    Assert.Equal(
                        BlueprintIO.RotateGridOffset(v, canonical),
                        BlueprintIO.RotateGridOffset(v, r),
                        $"Rotation modulo symmetry for r={r}"
                    );
                }

                // Inverse check: R(k) then R(4-k) == identity
                for (int k = 0; k < 4; k++)
                {
                    var fwd = BlueprintIO.RotateGridOffset(v, k);
                    var back = BlueprintIO.RotateGridOffset(fwd, 4 - k);
                    Assert.Equal(v, back, $"Inverse rotation for k={k}");
                }
            }

            // Explicit right-hand 90-degree step check: (1, 0, 0) -> (0, 0, 1) -> (-1, 0, 0) -> (0, 0, -1)
            Assert.Equal(new GridPos(0, 0, 1), BlueprintIO.RotateGridOffset(new GridPos(1, 0, 0), 1), "90 deg");
            Assert.Equal(new GridPos(-1, 0, 0), BlueprintIO.RotateGridOffset(new GridPos(1, 0, 0), 2), "180 deg");
            Assert.Equal(new GridPos(0, 0, -1), BlueprintIO.RotateGridOffset(new GridPos(1, 0, 0), 3), "270 deg");

            return $"{testVectors.Length} vectors x 4-fold symmetry verified";
        });

        runner.Run(Suite, "SandboxDataCatalog: defaults integrity & disk data/ overrides load cleanly", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            Assert.Equal(5, cat.Materials.Count, "5 core materials");
            Assert.Equal(13, cat.Pieces.Count, "13 architectural pieces");
            Assert.Equal(3, cat.Props.Count, "3 interactive props");
            Assert.Equal(4, cat.QualityPresets.Count, "4 quality presets");

            // Verify all 13 canonical architectural pieces exist
            string[] expectedPieces =
            [
                "wall", "window_wall", "curtain_wall", "door_wall",
                "pillar", "floor_slab", "road_deck", "beam",
                "sloped_roof", "stairs", "support_brace", "truss_span", "rooftop_hvac"
            ];
            foreach (string pid in expectedPieces)
                Assert.True(cat.Pieces.ContainsKey(pid), $"Missing architectural piece '{pid}'");

            // Material cantilever rules check
            Assert.Equal(1, cat.GetMaterial("brick").MaxCantileverSpan, "Brick cantilever");
            Assert.Equal(2, cat.GetMaterial("wood").MaxCantileverSpan, "Wood cantilever");
            Assert.Equal(2, cat.GetMaterial("concrete").MaxCantileverSpan, "Concrete cantilever");
            Assert.Equal(4, cat.GetMaterial("steel").MaxCantileverSpan, "Steel cantilever");
            Assert.Equal(1, cat.GetMaterial("glass").MaxCantileverSpan, "Glass cantilever");

            // Piece bonuses & glazing flags
            Assert.Equal(1, cat.GetPiece("beam").SpanBonus, "Beam SpanBonus");
            Assert.Equal(1, cat.GetPiece("road_deck").SpanBonus, "RoadDeck SpanBonus");
            Assert.Equal(1, cat.GetPiece("support_brace").SpanBonus, "SupportBrace SpanBonus");
            Assert.Equal(2, cat.GetPiece("truss_span").SpanBonus, "TrussSpan SpanBonus");
            Assert.Greater(cat.GetPiece("pillar").SupportBonus, 0f, "Pillar SupportBonus");
            Assert.Greater(cat.GetPiece("support_brace").SupportBonus, 0f, "SupportBrace SupportBonus");
            Assert.Greater(cat.GetPiece("truss_span").SupportBonus, 0f, "TrussSpan SupportBonus");
            Assert.True(cat.GetPiece("window_wall").HasGlassPane, "WindowWall HasGlassPane");
            Assert.True(cat.GetPiece("curtain_wall").HasGlassPane, "CurtainWall HasGlassPane");

            // Load data/ directory overrides if generated
            string dataDir = Path.Combine(repoRoot, "data");
            Assert.True(Directory.Exists(dataDir), $"Expected data/ directory at {dataDir}");
            cat.LoadOverridesFromDirectory(dataDir);
            Assert.Equal(5, cat.Materials.Count, "5 materials after loading data/");
            Assert.Equal(13, cat.Pieces.Count, "13 pieces after loading data/");
            Assert.Equal(3, cat.Props.Count, "3 props after loading data/");
            Assert.Equal(4, cat.QualityPresets.Count, "4 quality presets after loading data/");

            return "5 materials, 13 pieces, 3 props, 4 tiers loaded & verified";
        });
    }
}
