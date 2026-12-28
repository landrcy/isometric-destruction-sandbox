using System;
using System.Collections.Generic;
using System.Numerics;
using DestructionSandbox.Data;
using DestructionSandbox.Structural;

namespace DestructionSandbox.Tests;

public static class RecursiveFractureTests
{
    private const string Suite = "Recursive Shatter-to-Pure-Dust";

    public static void Register(TestRunner runner)
    {
        Console.WriteLine();
        Console.WriteLine($"[{Suite}]");

        runner.Run(Suite, "Progressive breakdown Stage 0 -> Stage 1 -> Stage 2 -> Stage 3 -> Pure Dust (0 solid left)", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();

            // Stage 0 -> Stage 1: Break an intact brick wall in StressGraphCore
            var graph = new StressGraphCore(cat);
            int wallNode = graph.PlacePiece(new GridPos(0, 0, 0), 0, "wall", "brick", runStressCheck: true);
            Assert.Greater(wallNode, 0, "Intact brick wall placed (Stage 0)");
            bool brokeIntact = graph.ApplyDamage(
                wallNode,
                damage: 500f,
                impactPos: new Vector3(0f, 1f, 0f),
                impactImpulse: new Vector3(4f, 1f, 0f),
                out var breakEvt,
                out _
            );
            Assert.True(brokeIntact, "Intact Stage 0 wall broke into Stage 1 chunks");
            Assert.Equal("brick", breakEvt.MaterialId, "Break event preserves material ID");

            // Stage 1: Register primary brick chunk in RecursiveFractureCore
            var core = new RecursiveFractureCore(cat);
            int stage1Id = core.RegisterPrimaryChunk(
                worldPos: new Vector3(0f, 0.8f, 0f),
                radius: 0.45f,
                materialId: breakEvt.MaterialId,
                simTime: 1.0f
            );
            Assert.Equal(1, core.ActiveCount, "1 active Stage 1 chunk");
            Assert.Equal(0, core.ActivePulverizedCount, "0 pulverized initially");
            Assert.True(core.TryGetRecord(stage1Id, out var s1Rec), "Stage 1 record exists");
            Assert.Equal(DebrisBreakStage.PrimaryChunk, s1Rec.Stage, "Initial stage is PrimaryChunk (1)");

            var children = new List<SubShardSpawnEvent>();
            var dust = new List<PulverizeDustEvent>();

            // Sub-lethal hit stays Damaged at Stage 1
            var partialOutcome = core.ApplyDamage(stage1Id, s1Rec.MaxHp * 0.35f, s1Rec.WorldPos, simTime: 1.5f, false, children, dust);
            Assert.Equal(DebrisOutcomeKind.Damaged, partialOutcome, "Sub-lethal hit stays Damaged");
            Assert.Equal(0, children.Count, "No children spawned on partial hit");
            Assert.Equal(0, dust.Count, "No dust emitted on partial hit");
            Assert.Equal(1, core.ActiveCount, "Stage 1 chunk still active");

            // Stage 1 -> Stage 2 (SecondaryShard, 2-3 smaller sub-shards)
            var s1Break = core.ApplyDamage(stage1Id, s1Rec.MaxHp * 0.80f, s1Rec.WorldPos, simTime: 2.0f, false, children, dust);
            Assert.Equal(DebrisOutcomeKind.SplitToNextStage, s1Break, "Stage 1 splits cleanly to Stage 2");
            Assert.InRange(children.Count, 2, 3, "Stage 1 spawns 2-3 Stage 2 sub-shards");
            Assert.Equal(1, dust.Count, "Stage 1 split emits secondary dust puff");
            Assert.Equal("brick", dust[0].MaterialId, "Stage 1 dust puff preserves material ID");
            Assert.False(dust[0].WasPurePulverize, "Stage 1 split is not pure pulverize");
            Assert.Equal(children.Count, core.ActiveCount, "ActiveCount equals Stage 2 child count");
            Assert.True(core.TryGetRecord(stage1Id, out var s1Retired) && !s1Retired.Active && !s1Retired.WasPulverized, "Stage 1 parent retired");

            var stage2Ids = new List<int>();
            foreach (var c in children)
            {
                Assert.Equal(DebrisBreakStage.SecondaryShard, c.Stage, "Child is Stage 2 SecondaryShard");
                Assert.Equal("brick", c.MaterialId, "Stage 2 inherits exact material ID");
                Assert.InRange(c.ScaleFactor, 0.50, 0.63, "Stage 2 scale 0.52-0.62x");
                stage2Ids.Add(c.ChildId);
            }

            // Stage 2 -> Stage 3 (MicroCrumb, 2-3 tiny crumbling chips per Stage 2 shard)
            var stage3Ids = new List<int>();
            foreach (int s2Id in stage2Ids)
            {
                children.Clear();
                dust.Clear();
                Assert.True(core.TryGetRecord(s2Id, out var s2Rec), "Stage 2 record exists");
                var s2Break = core.ApplyDamage(s2Id, s2Rec.MaxHp * 1.1f, s2Rec.WorldPos, simTime: 3.0f, false, children, dust);
                Assert.Equal(DebrisOutcomeKind.SplitToNextStage, s2Break, "Stage 2 splits cleanly to Stage 3");
                Assert.InRange(children.Count, 2, 3, "Stage 2 spawns 2-3 Stage 3 micro-crumbs");
                Assert.Equal(1, dust.Count, "Stage 2 split emits dust puff");
                Assert.Equal("brick", dust[0].MaterialId, "Stage 2 dust preserves material ID");

                foreach (var c in children)
                {
                    Assert.Equal(DebrisBreakStage.MicroCrumb, c.Stage, "Child is Stage 3 MicroCrumb");
                    Assert.Equal("brick", c.MaterialId, "Stage 3 inherits exact material ID");
                    Assert.Less(c.ScaleFactor, s2Rec.ScaleFactor, "Stage 3 strictly smaller than Stage 2");
                    stage3Ids.Add(c.ChildId);
                }
            }
            Assert.Equal(stage3Ids.Count, core.ActiveCount, "ActiveCount matches Stage 3 MicroCrumb count");
            Assert.Equal(0, core.ActivePulverizedCount, "Still 0 pulverized before Stage 3 breaks");

            // Stage 3 -> Stage 4 Pulverized (NOTHING SOLID LEFT + billowing brick dust cloud!)
            int pureDustCount = 0;
            foreach (int s3Id in stage3Ids)
            {
                children.Clear();
                dust.Clear();
                Assert.True(core.TryGetRecord(s3Id, out var s3Rec), "Stage 3 record exists");
                var s3Break = core.ApplyDamage(s3Id, s3Rec.MaxHp * 1.1f, s3Rec.WorldPos, simTime: 4.0f, false, children, dust);
                Assert.Equal(DebrisOutcomeKind.PulverizedToDust, s3Break, "Stage 3 pulverizes to pure dust");
                Assert.Equal(0, children.Count, "Pulverize spawns ZERO solid pieces");
                Assert.Equal(1, dust.Count, "Pulverize emits pure dust cloud event");
                Assert.True(dust[0].WasPurePulverize, "Dust event marked WasPurePulverize");
                Assert.Equal("brick", dust[0].MaterialId, "Pure dust event matches exact material ID");
                Assert.Equal(DebrisBreakStage.MicroCrumb, dust[0].FromStage, "Dust originated from MicroCrumb");
                Assert.GreaterOrEqual(dust[0].Intensity, 1.3f, "Billowing pure dust intensity >= 1.3");
                pureDustCount++;
            }

            Assert.Equal(0, core.ActiveCount, "ZERO solid pieces left after Stage 3 pulverization");
            Assert.Equal(stage3Ids.Count, core.ActivePulverizedCount, "ActivePulverizedCount matches pulverized crumb count");
            Assert.Equal(stage3Ids.Count, pureDustCount, "Every crumb emitted pure brick dust");

            return $"brick 1 -> {stage2Ids.Count} shards -> {stage3Ids.Count} crumbs -> 0 solid ({pureDustCount} pure dust clouds)";
        });

        runner.Run(Suite, "Overwhelming lethal blast fast-tracks Stage 1 straight to pure dust", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var core = new RecursiveFractureCore(cat);

            int concreteId = core.RegisterPrimaryChunk(new Vector3(0f, 1.0f, 0f), 0.48f, "concrete", simTime: 1.0f);
            int brickId = core.RegisterPrimaryChunk(new Vector3(1.2f, 1.0f, 0f), 0.42f, "brick", simTime: 1.0f);
            int glassId = core.RegisterPrimaryChunk(new Vector3(-1.1f, 1.0f, 0f), 0.36f, "glass", simTime: 1.0f);
            Assert.Equal(3, core.ActiveCount, "3 Stage 1 chunks registered");

            var children = new List<SubShardSpawnEvent>();
            var dust = new List<PulverizeDustEvent>();

            // Direct overwhelming hit (>= 2.4x MaxHp) on concrete Stage 1 skips Stages 2 & 3 straight to pure dust!
            Assert.True(core.TryGetRecord(concreteId, out var cRec), "Concrete record exists");
            float lethalDamage = cRec.MaxHp * (RecursiveFractureCore.OverwhelmingBlastMultiplier + 0.25f);
            var outcome = core.ApplyDamage(concreteId, lethalDamage, cRec.WorldPos, simTime: 2.0f, allowInstantPulverize: false, children, dust);

            Assert.Equal(DebrisOutcomeKind.PulverizedToDust, outcome, "Overwhelming blast fast-tracks Stage 1 to PulverizedToDust");
            Assert.Equal(0, children.Count, "Fast-track pulverize spawns ZERO sub-shards");
            Assert.Equal(1, dust.Count, "Fast-track emits 1 pure dust cloud");
            Assert.True(dust[0].WasPurePulverize, "Dust event marked WasPurePulverize");
            Assert.Equal("concrete", dust[0].MaterialId, "Concrete material ID preserved");
            Assert.Equal(DebrisBreakStage.PrimaryChunk, dust[0].FromStage, "Pulverized directly from PrimaryChunk");
            Assert.GreaterOrEqual(dust[0].Intensity, 1.4f, "Overwhelming blast dust intensity boosted");
            Assert.True(core.TryGetRecord(concreteId, out var cAfter) && !cAfter.Active && cAfter.WasPulverized, "Concrete marked pulverized");

            // Radius blast with allowInstantPulverize: true fast-tracks remaining brick & glass Stage 1 chunks to dust
            children.Clear();
            dust.Clear();
            int broken = core.ApplyRadiusDamage(
                center: new Vector3(0f, 1.0f, 0f),
                radius: 4.0f,
                damage: 80f,
                simTime: 2.5f,
                allowInstantPulverize: true,
                outChildren: children,
                outDust: dust
            );
            Assert.Equal(2, broken, "Both remaining Stage 1 chunks pulverized in blast radius");
            Assert.Equal(0, children.Count, "Instant-pulverize radius blast spawns 0 sub-shards");
            Assert.Equal(2, dust.Count, "Emitted dust events for brick & glass");
            Assert.Equal(0, core.ActiveCount, "ZERO solid debris left after overwhelming blasts");
            Assert.Equal(3, core.ActivePulverizedCount, "All 3 Stage 1 chunks counted as pulverized");

            bool sawBrick = false, sawGlass = false;
            foreach (var d in dust)
            {
                Assert.True(d.WasPurePulverize, "Radius blast dust marked WasPurePulverize");
                if (d.MaterialId == "brick") sawBrick = true;
                if (d.MaterialId == "glass") sawGlass = true;
            }
            Assert.True(sawBrick && sawGlass, "Dust events preserved both brick and glass material IDs");

            return "concrete (2.65x MaxHp) & brick/glass (radius fast-track) -> 0 solid, 3 pure dust clouds";
        });

        runner.Run(Suite, "Flammable wood shards burn down to ash/dust while concrete & brick resist fire", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var core = new RecursiveFractureCore(cat);

            var fireCenter = new Vector3(0f, 0.5f, 0f);
            int woodId = core.RegisterPrimaryChunk(fireCenter + new Vector3(0.3f, 0f, 0f), 0.42f, "wood", simTime: 0.0f);
            int concreteId = core.RegisterPrimaryChunk(fireCenter + new Vector3(-0.3f, 0f, 0f), 0.42f, "concrete", simTime: 0.0f);
            int brickId = core.RegisterPrimaryChunk(fireCenter + new Vector3(0f, 0f, 0.3f), 0.42f, "brick", simTime: 0.0f);

            Assert.True(core.TryGetRecord(woodId, out var wInit) && wInit.IsFlammable, "Wood shard is flammable");
            Assert.True(core.TryGetRecord(concreteId, out var cInit) && !cInit.IsFlammable, "Concrete shard is non-flammable");
            Assert.True(core.TryGetRecord(brickId, out var bInit) && !bInit.IsFlammable, "Brick shard is non-flammable");

            var children = new List<SubShardSpawnEvent>();
            var dust = new List<PulverizeDustEvent>();
            int woodSplits = 0;
            int woodAshEvents = 0;
            float simTime = 0f;
            float burnCompleteTime = -1f;

            for (int step = 0; step < 120; step++) // up to 30s
            {
                simTime += 0.25f;
                children.Clear();
                dust.Clear();
                core.ApplyThermalBurn(fireCenter, radius: 3.0f, heatAmount: 1.35f, dt: 0.25f, simTime: simTime, children, dust);

                woodSplits += children.Count;
                foreach (var d in dust)
                {
                    Assert.Equal("wood", d.MaterialId, "Only flammable wood should emit fire burn dust/ash");
                    if (d.WasPurePulverize) woodAshEvents++;
                }

                // Stop once only the 2 non-flammable shards remain active
                if (core.ActiveCount == 2 && woodAshEvents > 0 && burnCompleteTime < 0f)
                {
                    burnCompleteTime = simTime;
                    break;
                }
            }

            Assert.Greater(burnCompleteTime, 0f, "Wood shard burned all the way down to ash/dust within 30s");
            Assert.Greater(woodSplits, 0, "Wood shard broke down progressively through sub-stages before ash");
            Assert.Greater(woodAshEvents, 0, "Wood crumbs pulverized into ash/dust clouds");
            Assert.Equal(2, core.ActiveCount, "Exactly concrete & brick remain active (0 wood left)");
            Assert.Equal(woodAshEvents, core.ActivePulverizedCount, "Pulverized count equals wood ash events");

            Assert.True(core.TryGetRecord(concreteId, out var cAfter), "Concrete record exists");
            Assert.True(cAfter.Active && cAfter.Stage == DebrisBreakStage.PrimaryChunk, "Concrete resists fire completely");
            Assert.Near(cInit.MaxHp, cAfter.Hp, 1e-4f, "Concrete HP completely untouched by fire");

            Assert.True(core.TryGetRecord(brickId, out var bAfter), "Brick record exists");
            Assert.True(bAfter.Active && bAfter.Stage == DebrisBreakStage.PrimaryChunk, "Brick resists fire completely");
            Assert.Near(bInit.MaxHp, bAfter.Hp, 1e-4f, "Brick HP completely untouched by fire");

            return $"wood burned to ash in {burnCompleteTime:F2}s ({woodAshEvents} ash clouds); concrete & brick 100% intact";
        });

        runner.Run(Suite, "15s Time Rewind restores dust -> Stage 3 -> Stage 2 -> Stage 1 & expires cleanly past 15s", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var core = new RecursiveFractureCore(cat);
            Assert.Near(15.0f, core.RewindRetentionSec, 1e-4f, "Default 15s rewind retention");

            // Build complete 4-stage timeline across t = 1s, 3s, 6s, 9s
            int stage1Id = core.RegisterPrimaryChunk(new Vector3(2f, 1f, 0f), 0.45f, "brick", simTime: 1.0f);
            Assert.True(core.TryGetRecord(stage1Id, out var s1), "Stage 1 registered");

            var s2Spawns = new List<SubShardSpawnEvent>();
            var dust = new List<PulverizeDustEvent>();
            Assert.Equal(DebrisOutcomeKind.SplitToNextStage,
                core.ApplyDamage(stage1Id, s1.MaxHp * 1.1f, s1.WorldPos, simTime: 3.0f, false, s2Spawns, dust),
                "Split Stage 1 -> 2 at t=3s");

            var s3Spawns = new List<SubShardSpawnEvent>();
            foreach (var c2 in s2Spawns)
            {
                Assert.True(core.TryGetRecord(c2.ChildId, out var r2), "Stage 2 record exists before split");
                Assert.Equal(DebrisOutcomeKind.SplitToNextStage,
                    core.ApplyDamage(c2.ChildId, r2.MaxHp * 1.1f, r2.WorldPos, simTime: 6.0f, false, s3Spawns, dust),
                    "Split Stage 2 -> 3 at t=6s");
            }

            foreach (var c3 in s3Spawns)
            {
                Assert.True(core.TryGetRecord(c3.ChildId, out var r3), "Stage 3 record exists before pulverize");
                Assert.Equal(DebrisOutcomeKind.PulverizedToDust,
                    core.ApplyDamage(c3.ChildId, r3.MaxHp * 1.1f, r3.WorldPos, simTime: 9.0f, false, null, dust),
                    "Pulverize Stage 3 -> Dust at t=9s");
            }

            Assert.Equal(0, core.ActiveCount, "0 active solids after t=9s pulverization");
            Assert.Equal(s3Spawns.Count, core.ActivePulverizedCount, "All Stage 3 crumbs pulverized at t=9s");

            var restored = new List<int>();
            var hiddenUnborn = new List<int>();

            // Step 1: Rewind to t=7.5s -> un-pulverize dust back into Stage 3 MicroCrumbs!
            core.RewindToTime(7.5f, restored, hiddenUnborn);
            Assert.Equal(s3Spawns.Count, restored.Count, "All Stage 3 crumbs restored from dust at t=7.5s");
            Assert.Equal(0, hiddenUnborn.Count, "No unborn records at t=7.5s");
            Assert.Equal(s3Spawns.Count, core.ActiveCount, "ActiveCount == Stage 3 count");
            Assert.Equal(0, core.ActivePulverizedCount, "ActivePulverizedCount decremented back to 0");

            // Step 2: Rewind to t=4.5s -> hide Stage 3 unborn, restore Stage 2 SecondaryShards!
            restored.Clear();
            hiddenUnborn.Clear();
            core.RewindToTime(4.5f, restored, hiddenUnborn);
            Assert.Equal(s2Spawns.Count, restored.Count, "All Stage 2 shards restored at t=4.5s");
            Assert.Equal(s3Spawns.Count, hiddenUnborn.Count, "All Stage 3 crumbs hidden as unborn at t=4.5s");
            Assert.Equal(s2Spawns.Count, core.ActiveCount, "ActiveCount == Stage 2 count");

            // Step 3: Rewind to t=2.0s -> hide Stage 2 & 3 unborn, restore original Stage 1 PrimaryChunk!
            restored.Clear();
            hiddenUnborn.Clear();
            core.RewindToTime(2.0f, restored, hiddenUnborn);
            Assert.Equal(1, restored.Count, "Original Stage 1 chunk restored at t=2.0s");
            Assert.Equal(stage1Id, restored[0], "Restored ID is original Stage 1 ID");
            Assert.Equal(s2Spawns.Count + s3Spawns.Count, hiddenUnborn.Count, "All Stage 2 & 3 children hidden");
            Assert.Equal(1, core.ActiveCount, "ActiveCount == 1");
            Assert.True(core.TryGetRecord(stage1Id, out var s1Restored) && s1Restored.Active && s1Restored.Stage == DebrisBreakStage.PrimaryChunk,
                "Stage 1 chunk active and live again");

            // Commit rewind at t=2.0s -> permanently truncates unborn Stage 2 & 3 future history!
            var deletedFuture = new List<int>();
            core.CommitAtTime(2.0f, deletedFuture);
            Assert.Equal(s2Spawns.Count + s3Spawns.Count, deletedFuture.Count, "Future Stage 2 & 3 records committed/deleted");
            Assert.Equal(1, core.TotalTrackedCount, "Only Stage 1 record remains tracked after commit");
            Assert.Equal(1, core.ActiveCount, "Stage 1 remains active after commit");

            // 15s History Retention & Expiration: pulverize stage1Id at t=5.0s -> retained at 19.5s (<15s), expired at 20.5s (>15s)!
            Assert.Equal(DebrisOutcomeKind.PulverizedToDust,
                core.ApplyDamage(stage1Id, 999f, s1Restored.WorldPos, simTime: 5.0f, allowInstantPulverize: true),
                "Re-pulverize Stage 1 at t=5.0s");
            Assert.Equal(0, core.ActiveCount, "0 active after re-pulverize");

            var expired = new List<int>();
            Assert.Equal(0, core.PruneExpiredHistory(19.5f, expired), "Retained within 15s grace window (age=14.5s)");
            Assert.True(core.TryGetRecord(stage1Id, out _), "Record still retrievable at age 14.5s");

            Assert.Equal(1, core.PruneExpiredHistory(20.5f, expired), "Expired cleanly once age > 15s (age=15.5s)");
            Assert.Equal(1, expired.Count, "Expired list contains 1 ID");
            Assert.Equal(stage1Id, expired[0], "Expired ID matches stage1Id");
            Assert.Equal(0, core.TotalTrackedCount, "No leaked records past 15s retention");

            return $"restored dust->{s3Spawns.Count}->{s2Spawns.Count}->1, committed -{deletedFuture.Count} future, pruned @15.5s";
        });

        runner.Run(Suite, "Non-pulverizing mode (allowPulverizeToDust: false) keeps debris solid on heavy blasts & impacts", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var core = new RecursiveFractureCore(cat);

            int s1Id = core.RegisterPrimaryChunk(new Vector3(0f, 1.0f, 0f), 0.45f, "brick", simTime: 1.0f);
            var children = new List<SubShardSpawnEvent>();
            var dust = new List<PulverizeDustEvent>();

            // Huge blast damage with allowPulverizeToDust: false splits Stage 1 -> Stage 2 instead of vaporizing to dust
            var out1 = core.ApplyDamage(s1Id, 9999f, new Vector3(0f, 1f, 0f), simTime: 2.0f, allowInstantPulverize: true, children, dust, allowPulverizeToDust: false);
            Assert.Equal(DebrisOutcomeKind.SplitToNextStage, out1, "Heavy blast splits Stage 1 -> Stage 2 solidly");
            Assert.InRange(children.Count, 2, 3, "Stage 2 solid children spawned");
            Assert.Equal(0, core.ActivePulverizedCount, "Zero instant pulverizations");

            // Break Stage 2 -> Stage 3 solidly
            int s2Id = children[0].ChildId;
            children.Clear();
            dust.Clear();
            var out2 = core.ApplyDamage(s2Id, 9999f, new Vector3(0f, 1f, 0f), simTime: 3.0f, allowInstantPulverize: true, children, dust, allowPulverizeToDust: false);
            Assert.Equal(DebrisOutcomeKind.SplitToNextStage, out2, "Heavy blast splits Stage 2 -> Stage 3 solidly");
            Assert.InRange(children.Count, 2, 3, "Stage 3 solid crumbs spawned");
            Assert.Equal(0, core.ActivePulverizedCount, "Still zero instant pulverizations");

            // Hit Stage 3 MicroCrumb with huge damage -> stays solid (never vaporizes on hit!)
            int s3Id = children[0].ChildId;
            int activeBefore = core.ActiveCount;
            children.Clear();
            dust.Clear();
            var out3 = core.ApplyDamage(s3Id, 9999f, new Vector3(0f, 1f, 0f), simTime: 4.0f, allowInstantPulverize: true, children, dust, allowPulverizeToDust: false);
            Assert.Equal(DebrisOutcomeKind.Damaged, out3, "Stage 3 MicroCrumb stays solid on hit");
            Assert.Equal(0, children.Count, "No extra children from Stage 3");
            Assert.Equal(0, dust.Count, "No instant dust cloud emitted from Stage 3 hit");
            Assert.Equal(activeBefore, core.ActiveCount, "Active solid count unchanged");
            Assert.Equal(0, core.ActivePulverizedCount, "Zero pulverized on impact");

            return $"brick stayed solid across 9999dmg blasts through Stage 3 ({core.ActiveCount} solid pieces, 0 instant dust)";
        });
    }
}
