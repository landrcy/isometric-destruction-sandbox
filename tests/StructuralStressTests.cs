using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Structural;

namespace DestructionSandbox.Tests;

public static class StructuralStressTests
{
    private const string Suite = "Structural Stress Graph";

    private static readonly string[] StarterBlueprints =
    [
        "office_tower.json",
        "truss_bridge.json",
        "timber_cottage.json",
        "brick_warehouse.json"
    ];

    public static void Register(TestRunner runner, string repoRoot)
    {
        Console.WriteLine();
        Console.WriteLine($"[{Suite}]");

        runner.Run(Suite, "Grounded pieces stay stable; unsupported floating overhangs detach immediately", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var graph = new StressGraphCore(cat);
            var detaches = new List<IslandDetachEvent>();

            // Grounded piece at y=0
            Assert.Equal(StabilityPreviewState.Stable, graph.PreviewPlacement(new GridPos(0, 0, 0), 0, "pillar", "concrete", out float pRatio), "Grounded preview");
            Assert.Less(pRatio, 0.5f, "Grounded single pillar low load ratio");
            Assert.Equal(0, graph.ActiveNodeCount, "PreviewPlacement must leave graph untouched");

            int gId = graph.PlacePiece(new GridPos(0, 0, 0), 0, "pillar", "concrete", runStressCheck: true, detaches);
            Assert.Greater(gId, 0, "Placed grounded pillar");
            Assert.Equal(0, detaches.Count, "Grounded piece must not detach");
            Assert.Equal(0, graph.PendingCollapseCount, "Grounded piece must not schedule collapse");
            Assert.True(graph.TryGetNode(gId, out var gNode), "Grounded node exists");
            Assert.True(gNode.IsGrounded, "IsGrounded == true");
            Assert.Less(gNode.LoadRatio, 1.0f, "Grounded load ratio < 1");

            // Blocked preview on occupied cell
            Assert.Equal(StabilityPreviewState.Blocked, graph.PreviewPlacement(new GridPos(0, 0, 0), 0, "wall", "wood", out _), "Occupied cell preview is Blocked");
            Assert.Equal(-1, graph.PlacePiece(new GridPos(0, 0, 0), 0, "wall", "wood"), "Duplicate placement blocked");

            // Floating unsupported piece at y=3
            Assert.Equal(StabilityPreviewState.WillCollapse, graph.PreviewPlacement(new GridPos(4, 3, 4), 0, "wall", "brick", out float fRatio), "Floating preview WillCollapse");
            Assert.Greater(fRatio, 1.0f, "Floating preview loadRatio > 1");

            detaches.Clear();
            graph.PlacePiece(new GridPos(4, 3, 4), 0, "wall", "brick", runStressCheck: true, detaches);
            Assert.Equal(1, detaches.Count, "Floating piece must immediately detach as island");
            Assert.Equal(1, detaches[0].NodeIds.Length, "Detached cluster contains floating piece");
            Assert.Equal(1, graph.ActiveNodeCount, "Only grounded pillar remains in static graph");

            // Verify zero leftover edges/nodes after PreviewPlacement on an existing structure
            int nodesBefore = graph.ActiveNodeCount;
            int edgesBefore = graph.ActiveEdgeCount;
            Assert.Equal(StabilityPreviewState.Stable, graph.PreviewPlacement(new GridPos(0, 1, 0), 0, "pillar", "concrete", out _), "Stack preview stable");
            Assert.Equal(nodesBefore, graph.ActiveNodeCount, "ActiveNodeCount unchanged after preview");
            Assert.Equal(edgesBefore, graph.ActiveEdgeCount, "ActiveEdgeCount unchanged after preview");

            return "grounded stable, floating detached immediately, zero-leak preview verified";
        });

        runner.Run(Suite, "Cantilever limits match material rules (brick=1, wood=2, concrete=2, steel=4) + beam/brace bonuses", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();

            // Helper builds a heavy grounded steel anchor column at x=0 (y=0..2), then extends horizontal pieces at y=2 along +X
            void VerifyCantileverLimit(string materialId, string pieceId, int expectedMaxSpan)
            {
                var g = new StressGraphCore(cat);
                var detaches = new List<IslandDetachEvent>();
                var breaks = new List<StructuralBreakEvent>();

                // Anchor column at x=0, y=0..2 (steel pillar so anchor itself never shears out first)
                for (int y = 0; y <= 2; y++)
                    g.PlacePiece(new GridPos(0, y, 0), 0, "pillar", "steel", runStressCheck: false);
                g.RunStressSolve(detaches, fullSolve: true);
                Assert.Equal(0, g.PendingCollapseCount, $"Anchor column stable for {materialId}/{pieceId}");

                // Extend 1..expectedMaxSpan -> every step must remain stable (LoadRatio <= 1.0, no collapse)
                for (int x = 1; x <= expectedMaxSpan; x++)
                {
                    var preview = g.PreviewPlacement(new GridPos(x, 2, 0), 0, pieceId, materialId, out float previewRatio);
                    Assert.NotEqual(StabilityPreviewState.WillCollapse, preview,
                        $"{materialId} {pieceId} at span={x} (limit={expectedMaxSpan}) preview should not collapse (ratio={previewRatio:F2})");

                    int nid = g.PlacePiece(new GridPos(x, 2, 0), 0, pieceId, materialId, runStressCheck: true, detaches);
                    Assert.Greater(nid, 0, $"Placed {materialId} {pieceId} at x={x}");
                    Assert.Equal(0, detaches.Count, $"No detach at span={x} for {materialId} {pieceId}");
                    Assert.Equal(0, g.PendingCollapseCount, $"No overload collapse at span={x} for {materialId} {pieceId}");
                    Assert.True(g.TryGetNode(nid, out var node), "Node active");
                    Assert.Equal(x, node.CantileverDist, $"CantileverDist at x={x}");
                    Assert.LessOrEqual(node.LoadRatio, 1.0f, $"LoadRatio <= 1 at span={x} for {materialId} {pieceId}");
                }

                // Extend one cell BEYOND expectedMaxSpan -> MUST predict WillCollapse and trigger staggered collapse!
                int overX = expectedMaxSpan + 1;
                var overPreview = g.PreviewPlacement(new GridPos(overX, 2, 0), 0, pieceId, materialId, out float overRatio);
                Assert.Equal(StabilityPreviewState.WillCollapse, overPreview,
                    $"{materialId} {pieceId} at span={overX} (> limit {expectedMaxSpan}) must preview WillCollapse");
                Assert.Greater(overRatio, 1.0f, $"{materialId} {pieceId} over-span ratio > 1.0");

                g.PlacePiece(new GridPos(overX, 2, 0), 0, pieceId, materialId, runStressCheck: true, detaches);
                Assert.Greater(g.PendingCollapseCount, 0, $"{materialId} {pieceId} at span={overX} must queue collapse");

                // Step simulation 0.5s -> overloaded overhang breaks cleanly
                for (int step = 0; step < 25; step++)
                    g.Step(0.02f, breaks, detaches);
                Assert.Greater(breaks.Count, 0, $"{materialId} {pieceId} at span={overX} must break on Step");
            }

            // Base material rules with standard walls
            VerifyCantileverLimit("brick", "wall", 1);
            VerifyCantileverLimit("wood", "wall", 2);
            VerifyCantileverLimit("concrete", "wall", 2);
            VerifyCantileverLimit("steel", "wall", 4);

            // Beam SpanBonus (+1): wood beam = 3, steel beam = 5
            VerifyCantileverLimit("wood", "beam", 3);
            VerifyCantileverLimit("steel", "beam", 5);

            // TrussSpan SpanBonus (+2, plus +1 neighbor brace synergy since SupportBonus=0.42 >= 0.30):
            // wood truss_span = 2 + 2 + 1 = 5, steel truss_span = 4 + 2 + 1 = 7
            VerifyCantileverLimit("wood", "truss_span", 5);
            VerifyCantileverLimit("steel", "truss_span", 7);

            // Support Brace bonus: diagonal support_brace beneath/beside a wood wall grants +1 neighbor span & lowers stress!
            var braced = new StressGraphCore(cat);
            var bDet = new List<IslandDetachEvent>();
            for (int y = 0; y <= 2; y++)
                braced.PlacePiece(new GridPos(0, y, 0), 0, "pillar", "steel", runStressCheck: false);
            // Wood wall cantilever at x=1, x=2
            int w1 = braced.PlacePiece(new GridPos(1, 2, 0), 0, "wall", "wood", runStressCheck: false);
            int w2 = braced.PlacePiece(new GridPos(2, 2, 0), 0, "wall", "wood", runStressCheck: false);
            braced.RunStressSolve(bDet, fullSolve: true);
            float unbracedRatioW2 = braced.GetNodeRef(w2).LoadRatio;
            Assert.Equal(StabilityPreviewState.WillCollapse, braced.PreviewPlacement(new GridPos(3, 2, 0), 0, "wall", "wood", out _),
                "Unbraced wood wall fails at x=3");

            // Add wood support_brace at (1, 1, 0) + (2, 1, 0) / (2, 2, 1) adjacent to cantilever -> boosts w2 & allows x=3!
            braced.PlacePiece(new GridPos(1, 1, 0), 0, "support_brace", "steel", runStressCheck: false);
            braced.PlacePiece(new GridPos(2, 1, 0), 0, "support_brace", "steel", runStressCheck: false);
            braced.RunStressSolve(bDet, fullSolve: true);
            float bracedRatioW2 = braced.GetNodeRef(w2).LoadRatio;
            Assert.Less(bracedRatioW2, unbracedRatioW2, "Support brace must reduce LoadRatio on supported cantilever");

            // Now placing wood wall at x=3 adjacent to support_brace at (2, 2, 0) / (3, 1, 0) gets brace span bonus!
            var braceSpanGraph = new StressGraphCore(cat);
            for (int y = 0; y <= 2; y++)
                braceSpanGraph.PlacePiece(new GridPos(0, y, 0), 0, "pillar", "steel", runStressCheck: false);
            braceSpanGraph.PlacePiece(new GridPos(1, 2, 0), 0, "beam", "wood", runStressCheck: false);
            braceSpanGraph.PlacePiece(new GridPos(2, 2, 0), 0, "support_brace", "wood", runStressCheck: false);
            braceSpanGraph.RunStressSolve(bDet, fullSolve: true);
            // Wood wall at (3, 2, 0) is adjacent to wood support_brace at (2, 2, 0) with CantileverDist=2 <= 3 -> braceSpanBonus=+1 -> maxSpan=3!
            var bracedPreview = braceSpanGraph.PreviewPlacement(new GridPos(3, 2, 0), 0, "wall", "wood", out float brRatio);
            Assert.NotEqual(StabilityPreviewState.WillCollapse, bracedPreview,
                $"Wood wall adjacent to support_brace must survive span=3 (ratio={brRatio:F2})");

            return $"brick=1, wood=2, concrete=2, steel=4, beam+1, truss_span(wood=5,steel=7), brace {unbracedRatioW2:F2}->{bracedRatioW2:F2}";
        });

        runner.Run(Suite, "All 4 starter blueprints stamp with ZERO collapse & ZERO duplicate grid cells", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            string bpDir = Path.Combine(repoRoot, "data", "starter_blueprints");
            Assert.True(Directory.Exists(bpDir), $"Missing starter_blueprints dir: {bpDir}");

            var summaryParts = new List<string>();
            foreach (string fileName in StarterBlueprints)
            {
                string path = Path.Combine(bpDir, fileName);
                Assert.True(File.Exists(path), $"Missing starter blueprint: {path}");

                var doc = BlueprintIO.LoadFile(path);
                Assert.NotNull(doc, $"Failed to deserialize {fileName}");
                Assert.Greater(doc!.Pieces.Count, 10, $"{fileName} should have >10 pieces");

                // Check for duplicate grid coordinates & valid catalog IDs
                var seen = new HashSet<GridPos>();
                int groundedCount = 0;
                foreach (var p in doc.Pieces)
                {
                    Assert.Equal(3, p.Pos.Length, $"{fileName} piece pos length");
                    var gp = new GridPos(p.Pos[0], p.Pos[1], p.Pos[2]);
                    Assert.GreaterOrEqual(gp.Y, 0, $"{fileName} piece Y >= 0");
                    Assert.True(seen.Add(gp), $"{fileName} has DUPLICATE grid cell {gp}");
                    Assert.True(cat.Pieces.ContainsKey(p.Piece), $"{fileName} unknown piece ID '{p.Piece}'");
                    Assert.True(cat.Materials.ContainsKey(p.Mat), $"{fileName} unknown material ID '{p.Mat}'");
                    if (gp.Y == 0) groundedCount++;
                }
                Assert.Greater(groundedCount, 0, $"{fileName} must have grounded (y=0) pieces");

                foreach (var prop in doc.Props)
                {
                    Assert.True(cat.Props.ContainsKey(prop.Prop), $"{fileName} unknown prop ID '{prop.Prop}'");
                }

                // Stamp into StressGraphCore and run full solve + 1.0s of physics ticks
                var graph = new StressGraphCore(cat);
                var detaches = new List<IslandDetachEvent>();
                var breaks = new List<StructuralBreakEvent>();

                foreach (var p in doc.Pieces)
                {
                    int id = graph.PlacePiece(new GridPos(p.Pos[0], p.Pos[1], p.Pos[2]), p.RotY, p.Piece, p.Mat, runStressCheck: false);
                    Assert.Greater(id, 0, $"{fileName} failed to place piece at ({p.Pos[0]},{p.Pos[1]},{p.Pos[2]})");
                }

                graph.RunStressSolve(detaches, fullSolve: true);
                Assert.Equal(0, detaches.Count, $"{fileName} had {detaches.Count} unintended island detaches on stamp!");
                Assert.Equal(0, graph.PendingCollapseCount, $"{fileName} had {graph.PendingCollapseCount} overloaded pieces queued to collapse!");

                for (int step = 0; step < 25; step++)
                    graph.Step(0.04f, breaks, detaches);

                Assert.Equal(0, breaks.Count, $"{fileName} had {breaks.Count} unintended collapse breaks!");
                Assert.Equal(0, detaches.Count, $"{fileName} had unintended detaches after stepping!");
                Assert.Equal(doc.Pieces.Count, graph.ActiveNodeCount, $"{fileName} all pieces must remain standing");

                float maxRatio = 0f;
                foreach (int nid in graph.GetAllActiveNodeIds())
                    maxRatio = MathF.Max(maxRatio, graph.GetNodeRef(nid).LoadRatio);
                Assert.LessOrEqual(maxRatio, 1.0f, $"{fileName} max LoadRatio must be <= 1.0");

                summaryParts.Add($"{Path.GetFileNameWithoutExtension(fileName)}({doc.Pieces.Count}p,maxR={maxRatio:F2})");
            }

            return string.Join(", ", summaryParts);
        });

        runner.Run(Suite, "Removing ground pillars triggers load redistribution, staggered collapse wave & island detach", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            string bpDir = Path.Combine(repoRoot, "data", "starter_blueprints");

            // Part 1: Office Tower — remove corner & perimeter ground supports -> load redistributes & triggers staggered collapse
            var towerDoc = BlueprintIO.LoadFile(Path.Combine(bpDir, "office_tower.json"));
            Assert.NotNull(towerDoc, "Loaded office_tower.json");

            var towerGraph = new StressGraphCore(cat);
            var detaches = new List<IslandDetachEvent>();
            var breaks = new List<StructuralBreakEvent>();

            var groundNodeIds = new List<int>();
            foreach (var p in towerDoc!.Pieces)
            {
                int id = towerGraph.PlacePiece(new GridPos(p.Pos[0], p.Pos[1], p.Pos[2]), p.RotY, p.Piece, p.Mat, runStressCheck: false);
                if (p.Pos[1] == 0) groundNodeIds.Add(id);
            }
            towerGraph.RunStressSolve(detaches, fullSolve: true);
            Assert.Equal(0, detaches.Count, "Office tower intact initially");

            // Record initial loads of all ground nodes
            var initialGroundLoads = new Dictionary<int, float>();
            foreach (int gid in groundNodeIds)
                initialGroundLoads[gid] = towerGraph.GetNodeRef(gid).AccumulatedLoad;

            // Knock out one side of ground pillars/walls (e.g., all ground nodes with X <= 1) -> heavy redistribution!
            int removedGround = 0;
            foreach (int gid in groundNodeIds)
            {
                if (!towerGraph.IsValidNode(gid)) continue;
                var pos = towerGraph.GetNodeRef(gid).Pos;
                if (pos.X <= 1)
                {
                    towerGraph.RemovePiece(gid, runStressCheck: false);
                    removedGround++;
                }
            }
            Assert.Greater(removedGround, 0, "Removed ground supports on office tower");

            towerGraph.RunStressSolve(detaches, fullSolve: true);

            // Check load redistribution on surviving ground supports
            int loadIncreasedCount = 0;
            foreach (int gid in groundNodeIds)
            {
                if (!towerGraph.IsValidNode(gid)) continue;
                if (towerGraph.GetNodeRef(gid).AccumulatedLoad > initialGroundLoads[gid] + 0.05f)
                    loadIncreasedCount++;
            }
            Assert.Greater(loadIncreasedCount, 0, "Surviving ground supports must absorb redistributed load");

            // If half-ground knockout wasn't yet past overload, remove one more column row (X == 2) to force staggered collapse
            if (towerGraph.PendingCollapseCount == 0 && detaches.Count == 0)
            {
                foreach (int gid in groundNodeIds)
                {
                    if (!towerGraph.IsValidNode(gid)) continue;
                    var pos = towerGraph.GetNodeRef(gid).Pos;
                    if (pos.X == 2)
                        towerGraph.RemovePiece(gid, runStressCheck: false);
                }
                towerGraph.RunStressSolve(detaches, fullSolve: true);
            }

            // Advance in 20ms steps and track distinct wave ticks where breaks happen
            int waveTicksWithBreaks = 0;
            int totalBreaks = 0;
            int totalDetaches = detaches.Count;
            var stepBreaks = new List<StructuralBreakEvent>();
            var stepDetaches = new List<IslandDetachEvent>();
            for (int step = 0; step < 60; step++) // 1.2s
            {
                stepBreaks.Clear();
                stepDetaches.Clear();
                towerGraph.Step(0.02f, stepBreaks, stepDetaches);
                if (stepBreaks.Count > 0)
                {
                    waveTicksWithBreaks++;
                    totalBreaks += stepBreaks.Count;
                }
                totalDetaches += stepDetaches.Count;
            }

            Assert.Greater(totalBreaks, 0, "Office tower under-support removal must trigger collapse breaks");
            Assert.GreaterOrEqual(waveTicksWithBreaks, 2, "Collapse must be staggered across >=2 wave ticks (30-60ms spacing)");

            // Part 2: Truss Bridge — sever one abutment pier -> span collapses / detaches; sever both -> whole deck detaches as island!
            var bridgeDoc = BlueprintIO.LoadFile(Path.Combine(bpDir, "truss_bridge.json"));
            Assert.NotNull(bridgeDoc, "Loaded truss_bridge.json");
            var bridgeGraph = new StressGraphCore(cat);
            var bridgeDetaches = new List<IslandDetachEvent>();
            var bridgeBreaks = new List<StructuralBreakEvent>();

            int minX = int.MaxValue, maxX = int.MinValue;
            foreach (var p in bridgeDoc!.Pieces)
            {
                minX = Math.Min(minX, p.Pos[0]);
                maxX = Math.Max(maxX, p.Pos[0]);
                bridgeGraph.PlacePiece(new GridPos(p.Pos[0], p.Pos[1], p.Pos[2]), p.RotY, p.Piece, p.Mat, runStressCheck: false);
            }
            bridgeGraph.RunStressSolve(bridgeDetaches, fullSolve: true);
            Assert.Equal(0, bridgeDetaches.Count, "Truss bridge intact initially");

            // Remove all grounded pieces on the left abutment pier (x <= minX + 1, y == 0)
            var leftPierIds = new List<int>();
            foreach (int nid in bridgeGraph.GetAllActiveNodeIds())
            {
                var n = bridgeGraph.GetNodeRef(nid);
                if (n.Pos.Y == 0 && n.Pos.X <= minX + 1) leftPierIds.Add(nid);
            }
            Assert.Greater(leftPierIds.Count, 0, "Found left abutment ground nodes");
            foreach (int nid in leftPierIds) bridgeGraph.RemovePiece(nid, runStressCheck: false);
            bridgeGraph.RunStressSolve(bridgeDetaches, fullSolve: true);

            for (int step = 0; step < 50; step++)
                bridgeGraph.Step(0.02f, bridgeBreaks, bridgeDetaches);

            bool bridgeResponded = bridgeBreaks.Count > 0 || bridgeDetaches.Count > 0;
            Assert.True(bridgeResponded, "Removing Truss Bridge left abutment must trigger staggered collapse or island detach");

            // Sever ALL remaining grounded pieces on the bridge -> unanchored upper deck MUST detach as IslandDetachEvent!
            var remainingGround = new List<int>();
            foreach (int nid in bridgeGraph.GetAllActiveNodeIds())
                if (bridgeGraph.GetNodeRef(nid).IsGrounded) remainingGround.Add(nid);
            foreach (int nid in remainingGround) bridgeGraph.RemovePiece(nid, runStressCheck: false);
            bridgeGraph.RunStressSolve(bridgeDetaches, fullSolve: true);

            Assert.Greater(bridgeDetaches.Count, 0, "Removing all bridge ground piers must emit IslandDetachEvent");
            int detachedPieces = 0;
            foreach (var d in bridgeDetaches) detachedPieces += d.NodeIds.Length;
            Assert.Greater(detachedPieces, 5, "Detached unanchored bridge island contains multiple pieces");
            Assert.Equal(0, bridgeGraph.ActiveNodeCount, "No unanchored static nodes remain after full ground severance");

            return $"tower redistributed={loadIncreasedCount} supports, {totalBreaks} breaks in {waveTicksWithBreaks} waves; bridge detached {detachedPieces}p";
        });

        runner.Run(Suite, "OccupancyGrid rasterization & WindowWall / CurtainWall glass shatter opening", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var graph = new StressGraphCore(cat);

            int solidWall = graph.PlacePiece(new GridPos(0, 0, 0), 0, "wall", "concrete", runStressCheck: true);
            int winWall = graph.PlacePiece(new GridPos(1, 0, 0), 0, "window_wall", "concrete", runStressCheck: true);
            int curtainWall = graph.PlacePiece(new GridPos(2, 0, 0), 0, "curtain_wall", "steel", runStressCheck: true);
            Assert.Greater(solidWall, 0, "Solid wall placed");
            Assert.Greater(winWall, 0, "Window wall placed");
            Assert.Greater(curtainWall, 0, "Curtain wall placed");

            const int sx = 24, sy = 8, sz = 16;
            const float cellSize = 0.5f;
            var origin = new Vector3(-4f, 0f, -4f);
            var grid = new byte[sx * sy * sz];

            graph.GetOccupancyGrid(grid, sx, sy, sz, origin, cellSize);

            int CellIdx(Vector3 world)
            {
                int cx = (int)MathF.Floor((world.X - origin.X) / cellSize);
                int cy = (int)MathF.Floor((world.Y - origin.Y) / cellSize);
                int cz = (int)MathF.Floor((world.Z - origin.Z) / cellSize);
                return cx + cz * sx + cy * sx * sz;
            }

            // Solid wall center (0, 1.0, 0) -> value 1
            Assert.Equal((byte)1, grid[CellIdx(new Vector3(0.0f, 1.0f, 0.0f))], "Solid wall occupancy == 1");
            // Empty air (0, 1.0, 2.0) -> value 0
            Assert.Equal((byte)0, grid[CellIdx(new Vector3(0.0f, 1.0f, 2.0f))], "Empty air occupancy == 0");
            // Intact window pane center (2.0, 1.0, 0) -> value 2; upper corner (2.75, 1.75, 0) -> solid frame 1
            Assert.Equal((byte)2, grid[CellIdx(new Vector3(2.0f, 1.0f, 0.0f))], "Intact window pane occupancy == 2");
            Assert.Equal((byte)1, grid[CellIdx(new Vector3(2.75f, 1.75f, 0.0f))], "Window wall upper corner frame == 1");

            // Intact curtain_wall at (4.0, 0, 0) has wide floor-to-ceiling glazing (winMinY=0.26..1.94, halfSpan=0.94):
            // both center (4.25, 1.25, 0) and wide upper pane (4.75, 1.75, 0) write 2 (glass), while spandrel sill (4.25, 0.15, 0) is 1
            Assert.Equal((byte)2, grid[CellIdx(new Vector3(4.25f, 1.25f, 0.0f))], "Intact curtain_wall center glass == 2");
            Assert.Equal((byte)2, grid[CellIdx(new Vector3(4.75f, 1.75f, 0.0f))], "Intact curtain_wall wide upper glass == 2");
            Assert.Equal((byte)1, grid[CellIdx(new Vector3(4.25f, 0.15f, 0.0f))], "Intact curtain_wall lower spandrel sill == 1");

            // Shatter window_wall & curtain_wall panes -> glass cells open to 0 (water drains through!) while lower sills stay 1
            Assert.True(graph.TryShatterWindowGlass(winWall), "TryShatterWindowGlass succeeds on window_wall");
            Assert.True(graph.TryShatterWindowGlass(curtainWall), "TryShatterWindowGlass succeeds on curtain_wall");
            Assert.True(graph.OccupancyDirty, "OccupancyDirty flagged on shatter");
            graph.GetOccupancyGrid(grid, sx, sy, sz, origin, cellSize);
            Assert.Equal((byte)0, grid[CellIdx(new Vector3(2.0f, 1.0f, 0.0f))], "Shattered window opening == 0");
            Assert.Equal((byte)1, grid[CellIdx(new Vector3(2.0f, 0.15f, 0.0f))], "Window wall lower sill remains solid (1)");
            Assert.Equal((byte)0, grid[CellIdx(new Vector3(4.25f, 1.25f, 0.0f))], "Shattered curtain_wall center opens == 0");
            Assert.Equal((byte)0, grid[CellIdx(new Vector3(4.75f, 1.75f, 0.0f))], "Shattered curtain_wall wide upper opens == 0");
            Assert.Equal((byte)1, grid[CellIdx(new Vector3(4.25f, 0.15f, 0.0f))], "Curtain wall lower spandrel sill remains solid (1)");

            return "solid=1, window_wall & curtain_wall glass=2, shattered openings=0 verified";
        });

        runner.Run(Suite, "2,000-Piece Skyscraper Benchmark: average stress-graph solve < 5.0ms", () =>
        {
            var cat = SandboxDataCatalog.CreateDefaults();
            var graph = new StressGraphCore(cat, initialCapacity: 4096);
            var detaches = new List<IslandDetachEvent>();

            // Build a single connected, architecturally stable 2,000-piece skyscraper:
            // 20 wide (X: 0..19) x 10 deep (Z: 0..9) x 10 stories (Y: 0..9) = EXACTLY 2,000 connected nodes!
            // Vertical steel pillars & concrete shear walls carry every floor; wood slabs & steel beams span 1 cell.
            int placed = 0;
            for (int y = 0; y < 10; y++)
            {
                for (int z = 0; z < 10; z++)
                {
                    for (int x = 0; x < 20; x++)
                    {
                        bool isColumn = (x % 2 == 0) && (z % 2 == 0);
                        bool isPerimeter = (x == 0 || x == 19 || z == 0 || z == 9);

                        string pieceId;
                        string matId;
                        if (isColumn)
                        {
                            pieceId = "pillar";
                            matId = "steel";
                        }
                        else if (isPerimeter)
                        {
                            pieceId = (x + z) % 3 == 0 ? "window_wall" : "wall";
                            matId = "steel";
                        }
                        else if (x % 2 == 0 || z % 2 == 0)
                        {
                            pieceId = "beam";
                            matId = "steel";
                        }
                        else
                        {
                            pieceId = "floor_slab";
                            matId = "steel";
                        }

                        int id = graph.PlacePiece(new GridPos(x, y, z), 0, pieceId, matId, runStressCheck: false);
                        Assert.Greater(id, 0, $"Place skyscraper piece ({x},{y},{z})");
                        placed++;
                    }
                }
            }

            Assert.Equal(2000, placed, "Exactly 2,000 skyscraper pieces placed");
            Assert.Equal(2000, graph.ActiveNodeCount, "All 2,000 pieces active");

            // Warmup solves (JIT + cache warm)
            for (int w = 0; w < 5; w++)
            {
                detaches.Clear();
                graph.RunStressSolve(detaches, fullSolve: true);
                Assert.Equal(0, detaches.Count, "2,000-piece skyscraper must stay 100% anchored");
                Assert.Equal(0, graph.PendingCollapseCount, "2,000-piece skyscraper must stay 100% stable");
            }

            // Timed benchmark across 40 full connected-component solves
            const int iterations = 40;
            double minMs = double.MaxValue;
            double maxMs = 0;
            var swTotal = Stopwatch.StartNew();
            for (int iter = 0; iter < iterations; iter++)
            {
                var swOne = Stopwatch.StartNew();
                graph.RunStressSolve(detaches, fullSolve: true);
                swOne.Stop();
                double ms = swOne.Elapsed.TotalMilliseconds;
                if (ms < minMs) minMs = ms;
                if (ms > maxMs) maxMs = ms;
            }
            swTotal.Stop();

            double avgMs = swTotal.Elapsed.TotalMilliseconds / iterations;
            runner.RecordBenchmark("2,000-Piece Skyscraper", "Avg full stress solve", avgMs, "ms", "< 5.0 ms");
            runner.RecordBenchmark("2,000-Piece Skyscraper", "Min / Max solve", minMs, $"ms (max {maxMs:F3} ms)");

            Assert.Less(avgMs, 5.0, $"2,000-piece skyscraper average solve {avgMs:F3}ms exceeded 5.0ms budget!");
            return $"2,000 nodes ({graph.ActiveEdgeCount} edges): avg={avgMs:F3}ms, min={minMs:F3}ms, max={maxMs:F3}ms";
        });
    }
}
