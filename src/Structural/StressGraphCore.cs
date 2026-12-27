using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using DestructionSandbox.Core;
using DestructionSandbox.Data;

namespace DestructionSandbox.Structural;

/// <summary>
/// Flat pooled structural graph node stored in contiguous arrays (zero GC churn on solves).
/// Pure C# with no Godot dependency so it compiles inside standalone .NET 8 unit tests.
/// </summary>
public struct StructNode
{
    public bool Active;
    public int Id;
    public GridPos Pos;
    public int RotY;
    public string PieceId;
    public string MaterialId;

    public float Mass;
    public float Hp;
    public float MaxHp;
    public bool IsGrounded;

    public float AccumulatedLoad;
    public float LoadRatio;
    public int CantileverDist;
    public float EdgeIntegrity;
    public float CharAmount;
    public float SootAmount;
    public float Wetness;

    public bool HasGlassPane;
    public bool GlassIntact;

    // Cached material & piece structural properties (refreshed on catalog edits)
    public float CompressionLimit;
    public float TensionShearLimit;
    public int BaseMaxCantileverSpan;
    public float SupportBonus;
    public int SpanBonus;
    public bool IsVerticalSupport;
    public bool IsHorizontalBeam;
    public float FractureEnergyThreshold;

    public bool CollapseScheduled;

    // 6 cardinal edge IDs (0 = no edge) matching GridPos.CardinalNeighbors order:
    // 0:+X, 1:-X, 2:+Y, 3:-Y, 4:+Z, 5:-Z
    public int Edge0;
    public int Edge1;
    public int Edge2;
    public int Edge3;
    public int Edge4;
    public int Edge5;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int GetEdge(int dir) => dir switch
    {
        0 => Edge0,
        1 => Edge1,
        2 => Edge2,
        3 => Edge3,
        4 => Edge4,
        5 => Edge5,
        _ => 0
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetEdge(int dir, int edgeId)
    {
        switch (dir)
        {
            case 0: Edge0 = edgeId; break;
            case 1: Edge1 = edgeId; break;
            case 2: Edge2 = edgeId; break;
            case 3: Edge3 = edgeId; break;
            case 4: Edge4 = edgeId; break;
            case 5: Edge5 = edgeId; break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int CountActiveEdges()
    {
        int c = 0;
        if (Edge0 != 0) c++;
        if (Edge1 != 0) c++;
        if (Edge2 != 0) c++;
        if (Edge3 != 0) c++;
        if (Edge4 != 0) c++;
        if (Edge5 != 0) c++;
        return c;
    }
}

/// <summary>
/// Flat pooled undirected structural bond between two adjacent grid nodes.
/// </summary>
public struct StructEdge
{
    public bool Active;
    public int Id;
    public int NodeA;
    public int NodeB;
    public byte DirFromA;
    public float Integrity;
    public float BondStrength;
    public bool IsVertical;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int GetOther(int nodeId) => nodeId == NodeA ? NodeB : NodeA;
}

/// <summary>
/// Pending staggered collapse wave entry (30-60ms between stress waves).
/// </summary>
public struct PendingCollapseEntry
{
    public int NodeId;
    public float TriggerTime;
    public float Severity;
    public Vector3 LeanImpulse;
}

/// <summary>
/// Pure-C# Hybrid Structural Stress Graph Solver.
/// Manages flat pooled node/edge arrays, ground-anchor BFS, 0-1 cantilever span &amp; girder transfer,
/// top-down gravity load distribution, staggered 30-60ms collapse waves, zero-allocation placement previews,
/// blast/damage/rip queries, blueprint export, and 3D byte occupancy rasterization for GPU fluid collision.
/// </summary>
public sealed class StressGraphCore
{
    public const float DefaultGridSizeMeters = 2.0f;
    public const float NearLimitThreshold = 0.72f;
    public const float OverloadThreshold = 1.00f;
    public const float MinWaveDelaySec = 0.032f;
    public const float MaxWaveDelaySec = 0.056f;
    public const int MaxBreaksPerWave = 3;

    private readonly SandboxDataCatalog _catalog;
    public float GridSizeMeters { get; }

    // Flat pooled storage (slot 0 is reserved sentinel; valid IDs start at 1)
    private StructNode[] _nodes;
    private int[] _freeNodeIds;
    private int _freeNodeCount;
    private int _nextNodeId = 1;

    private StructEdge[] _edges;
    private int[] _freeEdgeIds;
    private int _freeEdgeCount;
    private int _nextEdgeId = 1;

    // Fast O(1) GridPos -> NodeId map (GridPos is a readonly record struct: zero boxing)
    private readonly Dictionary<GridPos, int> _gridToNode;

    // Pooled scratch buffers for zero-GC BFS, cantilever, girder transfer, and load solves
    private int[] _visitedStamp;
    private int _stampCounter = 1;
    private int[] _deque;
    private int[] _compNodes;
    private int[] _sortKeys;
    private int[] _sortNodes;
    private int[] _distBuf;
    private int[] _girderDistBuf;
    private int[] _girderSpanBuf;
    private int[] _maxSpanBuf;
    private float[] _loadBuf;
    private float[] _shearBuf;
    private float[] _ratioBuf;
    private float[] _supportBonusBuf;
    private int[] _dirtySeeds;
    private int _dirtySeedCount;
    private bool _fullGraphDirty;

    // Staggered collapse wave queue (flat array, zero allocation)
    private PendingCollapseEntry[] _collapseQueue;
    private int _collapseCount;
    private float _simClock;

    // Last-updated tracking so visual wrappers only touch changed nodes if desired
    private int[] _lastSolvedNodes;
    private int _lastSolvedCount;
    private readonly List<IslandDetachEvent> _pendingDetaches = new(16);

    public int ActiveNodeCount { get; private set; }
    public int ActiveEdgeCount { get; private set; }
    public int PendingCollapseCount => _collapseCount;
    public bool OccupancyDirty { get; set; } = true;

    /// <summary>
    /// Optional arena half-extent in grid cells for placement bounds checking.
    /// Leave &lt;= 0 for unbounded grid placement (default for unit tests).
    /// </summary>
    public int HalfGridExtent { get; set; } = 0;

    public StressGraphCore(SandboxDataCatalog catalog, float gridSizeMeters = DefaultGridSizeMeters, int initialCapacity = 4096)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        GridSizeMeters = gridSizeMeters > 0.01f ? gridSizeMeters : DefaultGridSizeMeters;

        int cap = Math.Max(256, initialCapacity);
        _nodes = new StructNode[cap];
        _freeNodeIds = new int[cap];

        int edgeCap = cap * 4;
        _edges = new StructEdge[edgeCap];
        _freeEdgeIds = new int[edgeCap];

        _gridToNode = new Dictionary<GridPos, int>(cap);

        _visitedStamp = new int[cap];
        _deque = new int[cap * 2];
        _compNodes = new int[cap];
        _sortKeys = new int[cap];
        _sortNodes = new int[cap];
        _distBuf = new int[cap];
        _girderDistBuf = new int[cap];
        _girderSpanBuf = new int[cap];
        _maxSpanBuf = new int[cap];
        _loadBuf = new float[cap];
        _shearBuf = new float[cap];
        _ratioBuf = new float[cap];
        _supportBonusBuf = new float[cap];
        _dirtySeeds = new int[cap];
        _lastSolvedNodes = new int[cap];
        _collapseQueue = new PendingCollapseEntry[512];
    }

    public ReadOnlySpan<int> LastSolvedNodeIds => _lastSolvedNodes.AsSpan(0, _lastSolvedCount);

    public IEnumerable<int> GetAllActiveNodeIds()
    {
        for (int i = 1; i < _nextNodeId; i++)
        {
            if (_nodes[i].Active) yield return i;
        }
    }

    public void FillActiveNodeIds(List<int> dst)
    {
        dst.Clear();
        for (int i = 1; i < _nextNodeId; i++)
        {
            if (_nodes[i].Active) dst.Add(i);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsValidNode(int nodeId) =>
        (uint)nodeId < (uint)_nextNodeId && nodeId > 0 && _nodes[nodeId].Active;

    public ref readonly StructNode GetNodeRef(int nodeId) => ref _nodes[nodeId];

    public bool TryGetNode(int nodeId, out StructNode node)
    {
        if (IsValidNode(nodeId))
        {
            node = _nodes[nodeId];
            return true;
        }
        node = default;
        return false;
    }

    public bool TryGetNodeAt(GridPos pos, out int nodeId) => _gridToNode.TryGetValue(pos, out nodeId);

    public bool TryGetNodeInfo(
        int nodeId,
        out GridPos pos,
        out int rotY,
        out string pieceId,
        out string materialId,
        out float loadRatio)
    {
        if (!IsValidNode(nodeId))
        {
            pos = default;
            rotY = 0;
            pieceId = string.Empty;
            materialId = string.Empty;
            loadRatio = 0f;
            return false;
        }

        ref readonly var n = ref _nodes[nodeId];
        pos = n.Pos;
        rotY = n.RotY;
        pieceId = n.PieceId;
        materialId = n.MaterialId;
        loadRatio = n.LoadRatio;
        return true;
    }

    public int FindNearestNode(Vector3 worldPos, float maxDistMeters)
    {
        float bestDistSq = maxDistMeters * maxDistMeters;
        int bestId = -1;

        // Fast neighborhood check first around quantized grid pos
        var centerGrid = GridPos.FromWorld(worldPos, GridSizeMeters);
        int cellRadius = Math.Max(1, (int)MathF.Ceiling(maxDistMeters / GridSizeMeters) + 1);
        if (cellRadius <= 3)
        {
            for (int dy = -cellRadius; dy <= cellRadius; dy++)
            {
                int y = centerGrid.Y + dy;
                if (y < 0) continue;
                for (int dz = -cellRadius; dz <= cellRadius; dz++)
                {
                    for (int dx = -cellRadius; dx <= cellRadius; dx++)
                    {
                        var gp = new GridPos(centerGrid.X + dx, y, centerGrid.Z + dz);
                        if (_gridToNode.TryGetValue(gp, out int nid))
                        {
                            var center = gp.ToWorldCenter(GridSizeMeters);
                            float dSq = Vector3.DistanceSquared(worldPos, center);
                            if (dSq < bestDistSq)
                            {
                                bestDistSq = dSq;
                                bestId = nid;
                            }
                        }
                    }
                }
            }
            return bestId;
        }

        for (int i = 1; i < _nextNodeId; i++)
        {
            if (!_nodes[i].Active) continue;
            var center = _nodes[i].Pos.ToWorldCenter(GridSizeMeters);
            float dSq = Vector3.DistanceSquared(worldPos, center);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestId = i;
            }
        }

        return bestId;
    }

    public void ClearAll()
    {
        Array.Clear(_nodes, 0, _nextNodeId);
        Array.Clear(_edges, 0, _nextEdgeId);
        _gridToNode.Clear();
        _nextNodeId = 1;
        _nextEdgeId = 1;
        _freeNodeCount = 0;
        _freeEdgeCount = 0;
        _dirtySeedCount = 0;
        _collapseCount = 0;
        _lastSolvedCount = 0;
        _fullGraphDirty = false;
        _pendingDetaches.Clear();
        ActiveNodeCount = 0;
        ActiveEdgeCount = 0;
        OccupancyDirty = true;
    }

    /// <summary>
    /// Refreshes cached structural properties from SandboxDataCatalog after live F1 Material Studio edits.
    /// </summary>
    public void RefreshFromCatalog(List<IslandDetachEvent>? outDetaches = null)
    {
        for (int i = 1; i < _nextNodeId; i++)
        {
            if (!_nodes[i].Active) continue;
            ref var n = ref _nodes[i];
            var mat = _catalog.GetMaterial(n.MaterialId);
            var piece = _catalog.GetPiece(n.PieceId);
            float hpFraction = n.MaxHp > 0.01f ? Math.Clamp(n.Hp / n.MaxHp, 0.05f, 1.0f) : 1.0f;
            PopulateNodeSpecFields(ref n, piece, mat, preserveHpFraction: hpFraction);
        }

        for (int e = 1; e < _nextEdgeId; e++)
        {
            if (!_edges[e].Active) continue;
            ref var edge = ref _edges[e];
            ref readonly var a = ref _nodes[edge.NodeA];
            ref readonly var b = ref _nodes[edge.NodeB];
            edge.BondStrength = ComputeEdgeBondStrength(in a, in b, edge.IsVertical);
        }

        _fullGraphDirty = true;
        SolveDirtyComponents(outDetaches, Vector3.Zero);
    }

    /// <summary>
    /// Places a structural piece on the grid. Returns the assigned nodeId, or -1 if blocked.
    /// If runStressCheck is true, immediately solves the connected component (detecting unanchored
    /// clusters in outDetaches and queuing overloaded nodes into the staggered collapse wave queue).
    /// </summary>
    public int PlacePiece(
        GridPos pos,
        int rotY,
        string pieceId,
        string materialId,
        bool runStressCheck = true,
        List<IslandDetachEvent>? outDetaches = null)
    {
        if (pos.Y < 0 || _gridToNode.ContainsKey(pos))
            return -1;

        if (HalfGridExtent > 0 && (Math.Abs(pos.X) > HalfGridExtent || Math.Abs(pos.Z) > HalfGridExtent))
            return -1;

        var piece = _catalog.GetPiece(pieceId);
        var mat = _catalog.GetMaterial(materialId);

        int nodeId = AllocateNodeId();
        ref var n = ref _nodes[nodeId];
        n = default;
        n.Active = true;
        n.Id = nodeId;
        n.Pos = pos;
        n.RotY = ((rotY % 4) + 4) % 4;
        n.PieceId = piece.Id;
        n.MaterialId = mat.Id;
        n.IsGrounded = pos.Y == 0;
        n.EdgeIntegrity = 1.0f;
        bool hasGlass = piece.HasGlassPane || piece.Id.Equals("door_wall", StringComparison.OrdinalIgnoreCase);
        n.HasGlassPane = hasGlass;
        n.GlassIntact = hasGlass;
        PopulateNodeSpecFields(ref n, piece, mat, preserveHpFraction: 1.0f);

        _gridToNode[pos] = nodeId;
        ActiveNodeCount++;
        OccupancyDirty = true;

        // Connect edges to existing cardinal neighbors
        for (int dir = 0; dir < 6; dir++)
        {
            var nbPos = pos + GridPos.CardinalNeighbors[dir];
            if (_gridToNode.TryGetValue(nbPos, out int nbId) && _nodes[nbId].Active)
            {
                ConnectNodes(nodeId, nbId, dir);
            }
        }

        MarkDirtySeed(nodeId);

        if (runStressCheck)
        {
            SolveDirtyComponents(outDetaches, Vector3.Zero);
        }

        return nodeId;
    }

    public bool RemovePieceAt(GridPos pos, bool runStressCheck = true, List<IslandDetachEvent>? outDetaches = null)
    {
        if (!_gridToNode.TryGetValue(pos, out int nodeId)) return false;
        return RemovePiece(nodeId, runStressCheck, outDetaches);
    }

    public bool RemovePiece(int nodeId, bool runStressCheck = true, List<IslandDetachEvent>? outDetaches = null)
    {
        if (!IsValidNode(nodeId)) return false;

        RemoveNodeInternal(nodeId, queueNeighborsDirty: true);
        OccupancyDirty = true;

        if (runStressCheck)
        {
            SolveDirtyComponents(outDetaches, Vector3.Zero);
        }

        return true;
    }

    /// <summary>
    /// Runs an explicit stress solve on all dirty components (or entire graph if fullSolve == true).
    /// Useful after batch-stamping a blueprint with runStressCheck: false, or in benchmarks.
    /// </summary>
    public void RunStressSolve(List<IslandDetachEvent>? outDetaches = null, bool fullSolve = false, Vector3 detachImpulse = default)
    {
        if (fullSolve) _fullGraphDirty = true;
        SolveDirtyComponents(outDetaches, detachImpulse);
    }

    /// <summary>
    /// Zero-allocation pre-placement stability check for live Build mode ghost hologram.
    /// Evaluates both the hypothetical piece's own LoadRatio and the worst LoadRatio induced on
    /// existing pieces in its connected component, then cleanly restores the graph without GC churn.
    /// </summary>
    public StabilityPreviewState PreviewPlacement(
        GridPos pos,
        int rotY,
        string pieceId,
        string materialId,
        out float loadRatio)
    {
        if (pos.Y < 0 || _gridToNode.ContainsKey(pos))
        {
            loadRatio = 0f;
            return StabilityPreviewState.Blocked;
        }

        if (HalfGridExtent > 0 && (Math.Abs(pos.X) > HalfGridExtent || Math.Abs(pos.Z) > HalfGridExtent))
        {
            loadRatio = 0f;
            return StabilityPreviewState.Blocked;
        }

        // Quick O(1) check: floating above Y=0 with zero cardinal neighbors will immediately fall
        Span<int> neighborIds = stackalloc int[6];
        int neighborCount = 0;
        for (int dir = 0; dir < 6; dir++)
        {
            var nbPos = pos + GridPos.CardinalNeighbors[dir];
            if (_gridToNode.TryGetValue(nbPos, out int nbId) && _nodes[nbId].Active)
            {
                neighborIds[dir] = nbId;
                neighborCount++;
            }
            else
            {
                neighborIds[dir] = 0;
            }
        }

        var piece = _catalog.GetPiece(pieceId);
        var mat = _catalog.GetMaterial(materialId);

        if (pos.Y > 0 && neighborCount == 0)
        {
            loadRatio = 2.0f;
            return StabilityPreviewState.WillCollapse;
        }

        // Fast O(1) case: isolated piece placed on Y=0 ground with no neighbors
        if (pos.Y == 0 && neighborCount == 0)
        {
            float mass = MathF.Max(0.05f, mat.MassMultiplier * piece.MassScale);
            float compLim = MathF.Max(0.25f, mat.CompressionLimit * (1f + piece.SupportBonus * 0.5f));
            loadRatio = mass / compLim;
            return ClassifyLoadRatio(loadRatio);
        }

        // Temporarily allocate a virtual node & edges (reverted before return, zero heap allocation)
        int tempNodeId = AllocateNodeId();
        ref var tempNode = ref _nodes[tempNodeId];
        tempNode = default;
        tempNode.Active = true;
        tempNode.Id = tempNodeId;
        tempNode.Pos = pos;
        tempNode.RotY = ((rotY % 4) + 4) % 4;
        tempNode.PieceId = piece.Id;
        tempNode.MaterialId = mat.Id;
        tempNode.IsGrounded = pos.Y == 0;
        tempNode.EdgeIntegrity = 1.0f;
        tempNode.HasGlassPane = piece.HasGlassPane;
        tempNode.GlassIntact = piece.HasGlassPane;
        PopulateNodeSpecFields(ref tempNode, piece, mat, preserveHpFraction: 1.0f);

        Span<int> tempEdges = stackalloc int[6];
        for (int dir = 0; dir < 6; dir++)
        {
            int nbId = neighborIds[dir];
            if (nbId != 0)
            {
                tempEdges[dir] = ConnectNodes(tempNodeId, nbId, dir);
            }
            else
            {
                tempEdges[dir] = 0;
            }
        }

        // Evaluate the connected component strictly in scratch buffers (never mutating real nodes!)
        bool anchored = CollectComponent(tempNodeId, out int compCount);
        float previewRatio;
        if (!anchored)
        {
            previewRatio = 2.0f;
        }
        else
        {
            EvaluateComponentInScratch(compCount);
            previewRatio = _ratioBuf[tempNodeId];

            // Also detect if placing this piece overloads an existing supporting piece below/beside it
            for (int i = 0; i < compCount; i++)
            {
                int nid = _compNodes[i];
                if (nid == tempNodeId) continue;
                float newRatio = _ratioBuf[nid];
                // Only flag existing nodes that were worsened by this placement (or pushed past near-limit/overload)
                if (newRatio > previewRatio && newRatio > _nodes[nid].LoadRatio + 0.005f)
                {
                    previewRatio = newRatio;
                }
            }
        }

        // Revert temporary edges and node slot cleanly
        for (int dir = 0; dir < 6; dir++)
        {
            int eid = tempEdges[dir];
            if (eid != 0)
            {
                DisconnectEdge(eid);
            }
        }
        _nodes[tempNodeId] = default;
        ReleaseNodeId(tempNodeId);

        loadRatio = previewRatio;
        return ClassifyLoadRatio(previewRatio);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static StabilityPreviewState ClassifyLoadRatio(float loadRatio)
    {
        if (loadRatio > OverloadThreshold) return StabilityPreviewState.WillCollapse;
        if (loadRatio >= NearLimitThreshold) return StabilityPreviewState.NearLimit;
        return StabilityPreviewState.Stable;
    }

    /// <summary>
    /// Advances staggered collapse waves (30-60ms per wave) so overloaded towers buckle, lean,
    /// and shear floor-by-floor instead of vanishing on a single frame.
    /// </summary>
    public void Step(float dt, List<StructuralBreakEvent> outBreaks, List<IslandDetachEvent> outDetaches)
    {
        if (dt <= 0f) return;
        _simClock += dt;

        // Drain any detaches queued from earlier calls if caller didn't capture them
        if (_pendingDetaches.Count > 0)
        {
            outDetaches.AddRange(_pendingDetaches);
            _pendingDetaches.Clear();
        }

        if (_collapseCount == 0 && _dirtySeedCount == 0 && !_fullGraphDirty)
            return;

        bool anyBroke = false;
        Vector3 aggregateLean = Vector3.Zero;
        int brokeThisStep = 0;

        // Pop all entries whose wave trigger time has arrived
        int writeIdx = 0;
        for (int i = 0; i < _collapseCount; i++)
        {
            var entry = _collapseQueue[i];
            if (!IsValidNode(entry.NodeId))
            {
                continue; // Already removed by blast/island detach
            }

            if (entry.TriggerTime <= _simClock)
            {
                ref readonly var n = ref _nodes[entry.NodeId];
                // Re-verify the node is still actually overloaded (an adjacent collapse may have relieved it!)
                if (n.LoadRatio <= OverloadThreshold)
                {
                    _nodes[entry.NodeId].CollapseScheduled = false;
                    continue;
                }

                outBreaks.Add(new StructuralBreakEvent(
                    n.Id,
                    n.Pos,
                    n.RotY,
                    n.PieceId,
                    n.MaterialId,
                    entry.LeanImpulse,
                    ShatterImmediately: true
                ));

                aggregateLean += entry.LeanImpulse;
                brokeThisStep++;
                anyBroke = true;

                RemoveNodeInternal(entry.NodeId, queueNeighborsDirty: true);
                OccupancyDirty = true;
            }
            else
            {
                _collapseQueue[writeIdx++] = entry;
            }
        }
        _collapseCount = writeIdx;

        if (anyBroke || _dirtySeedCount > 0 || _fullGraphDirty)
        {
            Vector3 avgLean = brokeThisStep > 0 ? aggregateLean / brokeThisStep : Vector3.Zero;
            SolveDirtyComponents(outDetaches, avgLean);
        }
    }

    /// <summary>
    /// Updates thermal charring, soot, and wetness on a node from Engine 3 (Fire).
    /// Charring weakens structural edge integrity and triggers live stress re-evaluation
    /// so burning wooden supports realistically creak and buckle after 15-25s.
    /// </summary>
    public bool SetNodeThermalState(int nodeId, float charAmount, float sootAmount, float wetness, List<IslandDetachEvent>? outDetaches = null)
    {
        if (!IsValidNode(nodeId)) return false;

        ref var n = ref _nodes[nodeId];
        float prevChar = n.CharAmount;
        n.CharAmount = Math.Clamp(charAmount, 0f, 1f);
        n.SootAmount = Math.Clamp(sootAmount, 0f, 1f);
        n.Wetness = Math.Clamp(wetness, 0f, 1f);

        if (MathF.Abs(n.CharAmount - prevChar) >= 0.04f)
        {
            UpdateIncidentEdgeIntegrity(nodeId);
            MarkDirtySeed(nodeId);
            SolveDirtyComponents(outDetaches, Vector3.Zero);
        }

        return true;
    }

    /// <summary>
    /// Applies direct impact or burn damage to a structural node.
    /// Returns true if the node broke (or glass shattered via out glassShattered).
    /// </summary>
    public bool ApplyDamage(
        int nodeId,
        float damage,
        Vector3 impactPos,
        Vector3 impactImpulse,
        out StructuralBreakEvent breakEvent,
        out bool glassShattered,
        List<IslandDetachEvent>? outDetaches = null)
    {
        breakEvent = default;
        glassShattered = false;

        if (!IsValidNode(nodeId) || damage <= 0f)
            return false;

        ref var n = ref _nodes[nodeId];

        // Window glass pane shatters easily before the structural frame fails
        if (n.HasGlassPane && n.GlassIntact && damage >= 10f)
        {
            n.GlassIntact = false;
            glassShattered = true;
            OccupancyDirty = true;
        }

        n.Hp -= damage;
        n.EdgeIntegrity = n.MaxHp > 0.01f ? Math.Clamp(n.Hp / n.MaxHp, 0.05f, 1.0f) : 0.05f;
        UpdateIncidentEdgeIntegrity(nodeId);

        if (n.Hp <= 0f)
        {
            breakEvent = new StructuralBreakEvent(
                n.Id,
                n.Pos,
                n.RotY,
                n.PieceId,
                n.MaterialId,
                impactImpulse,
                ShatterImmediately: true
            );
            RemoveNodeInternal(nodeId, queueNeighborsDirty: true);
            OccupancyDirty = true;
            SolveDirtyComponents(outDetaches, impactImpulse * 0.35f);
            return true;
        }

        MarkDirtySeed(nodeId);
        SolveDirtyComponents(outDetaches, Vector3.Zero);
        return false;
    }

    /// <summary>
    /// Shatters just the embedded glass pane of a window_wall (e.g. from Fire Hose water pressure).
    /// </summary>
    public bool TryShatterWindowGlass(int nodeId)
    {
        if (!IsValidNode(nodeId)) return false;
        ref var n = ref _nodes[nodeId];
        if (!n.HasGlassPane || !n.GlassIntact) return false;
        n.GlassIntact = false;
        OccupancyDirty = true;
        return true;
    }

    /// <summary>
    /// Restores a previously shattered window_wall glass pane (e.g. during Time Rewind).
    /// </summary>
    public bool RestoreWindowGlass(int nodeId)
    {
        if (!IsValidNode(nodeId)) return false;
        ref var n = ref _nodes[nodeId];
        if (!n.HasGlassPane || n.GlassIntact) return false;
        n.GlassIntact = true;
        OccupancyDirty = true;
        return true;
    }

    /// <summary>
    /// Clears stale future staggered collapse waves and re-solves the restored graph after Time Rewind commits.
    /// </summary>
    public void ClearPendingCollapsesAndResync(List<IslandDetachEvent>? outDetaches = null)
    {
        _collapseCount = 0;
        _pendingDetaches.Clear();
        _dirtySeedCount = 0;
        for (int i = 1; i < _nextNodeId; i++)
        {
            if (_nodes[i].Active)
            {
                _nodes[i].CollapseScheduled = false;
            }
        }
        _fullGraphDirty = true;
        OccupancyDirty = true;
        SolveDirtyComponents(outDetaches, Vector3.Zero);
    }

    /// <summary>
    /// Applies a radial explosion blast to all structural pieces within radius.
    /// Shatters destroyed pieces, blows out window glass panes even at outer shockwave radius,
    /// detaches unanchored upper clusters in a single clean BFS pass, and queues overloaded survivors.
    /// </summary>
    public void ApplyBlast(
        BlastEvent blast,
        List<StructuralBreakEvent> outBreaks,
        List<IslandDetachEvent> outDetaches,
        List<int>? outShatteredGlassNodes = null)
    {
        float effectiveRadius = MathF.Max(0.5f, blast.Radius + GridSizeMeters * 0.55f);
        float glassRadius = effectiveRadius * 1.35f;
        float glassRadiusSq = glassRadius * glassRadius;
        float effRadiusSq = effectiveRadius * effectiveRadius;

        Vector3 blastCenter = blast.WorldOrigin;
        Vector3 avgImpulse = Vector3.Zero;
        int damagedCount = 0;

        for (int i = 1; i < _nextNodeId; i++)
        {
            if (!_nodes[i].Active) continue;

            var nodeCenter = _nodes[i].Pos.ToWorldCenter(GridSizeMeters);
            var delta = nodeCenter - blastCenter;
            float distSq = delta.LengthSquared();
            if (distSq > glassRadiusSq) continue;

            float dist = MathF.Sqrt(distSq);
            Vector3 dir = dist > 0.001f ? delta / dist : Vector3.UnitY;
            // Subtle upward lift so blasts send masonry arcing dramatically
            dir = Vector3.Normalize(dir + new Vector3(0f, 0.28f, 0f));

            // Window glass shatters even from the outer shockwave
            if (_nodes[i].HasGlassPane && _nodes[i].GlassIntact)
            {
                float glassFalloff = Math.Clamp(1.0f - dist / glassRadius, 0f, 1f);
                if (blast.Impulse * glassFalloff >= 14f || blast.StructuralDamage * glassFalloff >= 10f)
                {
                    _nodes[i].GlassIntact = false;
                    outShatteredGlassNodes?.Add(i);
                    OccupancyDirty = true;
                }
            }

            if (distSq > effRadiusSq) continue;

            float normDist = Math.Clamp(dist / effectiveRadius, 0f, 1f);
            float falloff = MathF.Pow(1.0f - normDist, 1.30f);
            float dmg = blast.StructuralDamage * falloff;
            float impMag = (blast.Impulse / MathF.Max(0.5f, _nodes[i].Mass * 12f)) * falloff;
            Vector3 nodeImpulse = dir * Math.Clamp(impMag, 2.5f, 38f);

            // Glass material pieces shatter easily from blast wave
            if (_nodes[i].MaterialId.Equals("glass", StringComparison.OrdinalIgnoreCase))
            {
                dmg *= 2.2f;
            }

            ref var n = ref _nodes[i];
            n.Hp -= dmg;
            n.EdgeIntegrity = n.MaxHp > 0.01f ? Math.Clamp(n.Hp / n.MaxHp, 0.05f, 1.0f) : 0.05f;
            UpdateIncidentEdgeIntegrity(i);

            avgImpulse += nodeImpulse;
            damagedCount++;

            if (n.Hp <= 0f)
            {
                outBreaks.Add(new StructuralBreakEvent(
                    n.Id,
                    n.Pos,
                    n.RotY,
                    n.PieceId,
                    n.MaterialId,
                    nodeImpulse,
                    ShatterImmediately: true
                ));
                RemoveNodeInternal(i, queueNeighborsDirty: true);
                OccupancyDirty = true;
            }
            else
            {
                MarkDirtySeed(i);
            }
        }

        if (damagedCount > 0)
        {
            Vector3 detachImp = (avgImpulse / damagedCount) * 0.45f;
            SolveDirtyComponents(outDetaches, detachImp);
        }
    }

    /// <summary>
    /// Computes the God-Hand pull force required to rip a piece straight out of a standing structure.
    /// Calibrated against GodHandConfig.MaxPullForce (280f): glass rips effortlessly, wood quickly,
    /// brick/concrete require firm tension, anchored steel requires heavy pull or prior weakening.
    /// </summary>
    public float GetRipThreshold(int nodeId)
    {
        if (!IsValidNode(nodeId)) return float.MaxValue;

        ref readonly var n = ref _nodes[nodeId];
        int bonds = n.CountActiveEdges();
        float bondFactor = 0.60f + bonds * 0.16f;
        float groundFactor = n.IsGrounded ? 1.28f : 1.0f;
        float integrity = ComputeEffectiveIntegrity(in n);

        // Blend material shear capacity & HP into force units comparable to GodHandConfig.MaxPullForce (280)
        float baseForce = n.TensionShearLimit * 5.2f + n.MaxHp * 0.48f;
        float threshold = baseForce * bondFactor * groundFactor * integrity;

        // Heavily overloaded pieces rip out more easily (already near failure)
        if (n.LoadRatio > NearLimitThreshold)
        {
            float stressDiscount = Math.Clamp(1.0f - (n.LoadRatio - NearLimitThreshold) * 0.65f, 0.45f, 1.0f);
            threshold *= stressDiscount;
        }

        return MathF.Max(12f, threshold);
    }

    /// <summary>
    /// Rips a structural piece cleanly out of the standing structure (God-Hand interaction),
    /// returning the break event and any newly unanchored clusters above/beside it.
    /// </summary>
    public bool RipPiece(
        int nodeId,
        Vector3 pullImpulse,
        out StructuralBreakEvent breakEvent,
        List<IslandDetachEvent>? outDetaches = null)
    {
        breakEvent = default;
        if (!IsValidNode(nodeId)) return false;

        ref readonly var n = ref _nodes[nodeId];
        bool shatterImmediate = n.MaterialId.Equals("glass", StringComparison.OrdinalIgnoreCase);
        breakEvent = new StructuralBreakEvent(
            n.Id,
            n.Pos,
            n.RotY,
            n.PieceId,
            n.MaterialId,
            pullImpulse,
            ShatterImmediately: shatterImmediate
        );

        RemoveNodeInternal(nodeId, queueNeighborsDirty: true);
        OccupancyDirty = true;
        SolveDirtyComponents(outDetaches, pullImpulse * 0.25f);
        return true;
    }

    /// <summary>
    /// Exports all currently active static structural pieces to a BlueprintDocument.
    /// </summary>
    public BlueprintDocument ExportToBlueprint(string name, string type)
    {
        var doc = new BlueprintDocument
        {
            SchemaVersion = 1,
            Name = string.IsNullOrWhiteSpace(name) ? "untitled" : name,
            Type = string.IsNullOrWhiteSpace(type) ? "blueprint" : type,
            GridSizeMeters = GridSizeMeters
        };

        if (ActiveNodeCount == 0)
        {
            doc.Bounds = [1, 1, 1];
            return doc;
        }

        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;

        for (int i = 1; i < _nextNodeId; i++)
        {
            if (!_nodes[i].Active) continue;
            ref readonly var n = ref _nodes[i];
            if (n.Pos.X < minX) minX = n.Pos.X;
            if (n.Pos.Y < minY) minY = n.Pos.Y;
            if (n.Pos.Z < minZ) minZ = n.Pos.Z;
            if (n.Pos.X > maxX) maxX = n.Pos.X;
            if (n.Pos.Y > maxY) maxY = n.Pos.Y;
            if (n.Pos.Z > maxZ) maxZ = n.Pos.Z;

            doc.Pieces.Add(new BlueprintPieceEntry
            {
                Pos = [n.Pos.X, n.Pos.Y, n.Pos.Z],
                RotY = n.RotY,
                Piece = n.PieceId,
                Mat = n.MaterialId
            });
        }

        doc.Bounds = [maxX - minX + 1, maxY - minY + 1, maxZ - minZ + 1];
        return doc;
    }

    /// <summary>
    /// Rasterizes active static pieces into a 3D byte occupancy grid for GPU PBF fluid collision.
    /// Flat index layout: idx = x + z * sizeX + y * sizeX * sizeZ.
    /// Origin is world-space minimum corner of cell (0, 0, 0).
    /// Values: 0 = empty, 1 = solid structural piece, 2 = shatterable glass / window pane.
    /// </summary>
    public void GetOccupancyGrid(byte[] dst, int sizeX, int sizeY, int sizeZ, Vector3 origin, float cellSize)
    {
        int totalCells = sizeX * sizeY * sizeZ;
        if (dst == null || dst.Length < totalCells || sizeX <= 0 || sizeY <= 0 || sizeZ <= 0 || cellSize <= 0.001f)
            return;

        Array.Clear(dst, 0, totalCells);
        float invCell = 1.0f / cellSize;
        int strideY = sizeX * sizeZ;

        for (int i = 1; i < _nextNodeId; i++)
        {
            if (!_nodes[i].Active) continue;
            ref readonly var n = ref _nodes[i];
            var piece = _catalog.GetPiece(n.PieceId);

            // Piece physical size rotated by 90-degree Y steps
            float sx = piece.SizeMeters.Length > 0 ? piece.SizeMeters[0] : GridSizeMeters;
            float sy = piece.SizeMeters.Length > 1 ? piece.SizeMeters[1] : GridSizeMeters;
            float sz = piece.SizeMeters.Length > 2 ? piece.SizeMeters[2] : GridSizeMeters;

            if ((n.RotY & 1) == 1)
            {
                (sx, sz) = (sz, sx);
            }

            // Ensure thin walls/slabs are at least 1 cell thick so fluid particles don't tunnel through
            float halfX = MathF.Max(sx * 0.5f, cellSize * 0.45f);
            float halfZ = MathF.Max(sz * 0.5f, cellSize * 0.45f);
            float heightY = MathF.Max(sy, cellSize * 0.45f);

            // Piece base center in world space (origin at bottom-center (0, 0, 0))
            Vector3 worldBase = n.Pos.ToWorldBase(GridSizeMeters);
            float minWX = worldBase.X - halfX;
            float maxWX = worldBase.X + halfX;
            float minWY = worldBase.Y;
            float maxWY = worldBase.Y + heightY;
            float minWZ = worldBase.Z - halfZ;
            float maxWZ = worldBase.Z + halfZ;

            // Match StructuralEngine's automatic flush wall-to-pillar / 90-degree corner seam-joiners
            // so fluid water never leaks through the 0.81m span beside corner columns!
            if (IsWallLikePieceId(n.PieceId))
            {
                if ((n.RotY & 1) == 0)
                {
                    if (NeedsOccupancySeamWing(n.Pos + new GridPos(1, 0, 0), n.RotY)) maxWX += 0.85f;
                    if (NeedsOccupancySeamWing(n.Pos + new GridPos(-1, 0, 0), n.RotY)) minWX -= 0.85f;
                }
                else
                {
                    if (NeedsOccupancySeamWing(n.Pos + new GridPos(0, 0, 1), n.RotY)) maxWZ += 0.85f;
                    if (NeedsOccupancySeamWing(n.Pos + new GridPos(0, 0, -1), n.RotY)) minWZ -= 0.85f;
                }
            }

            int cx0 = Math.Clamp((int)MathF.Floor((minWX - origin.X) * invCell), 0, sizeX - 1);
            int cx1 = Math.Clamp((int)MathF.Floor((maxWX - origin.X) * invCell), 0, sizeX - 1);
            int cy0 = Math.Clamp((int)MathF.Floor((minWY - origin.Y) * invCell), 0, sizeY - 1);
            int cy1 = Math.Clamp((int)MathF.Floor((maxWY - origin.Y) * invCell), 0, sizeY - 1);
            int cz0 = Math.Clamp((int)MathF.Floor((minWZ - origin.Z) * invCell), 0, sizeZ - 1);
            int cz1 = Math.Clamp((int)MathF.Floor((maxWZ - origin.Z) * invCell), 0, sizeZ - 1);

            if (maxWX < origin.X || minWX > origin.X + sizeX * cellSize ||
                maxWY < origin.Y || minWY > origin.Y + sizeY * cellSize ||
                maxWZ < origin.Z || minWZ > origin.Z + sizeZ * cellSize)
            {
                continue;
            }

            bool isPureGlass = n.MaterialId.Equals("glass", StringComparison.OrdinalIgnoreCase);
            bool isGlassBearing = n.HasGlassPane;

            // Glass opening bounds tailored per glazed architectural piece:
            // curtain_wall = 85% floor-to-ceiling glazing, door_wall = upper transom, window_wall = center window
            float winMinY, winMaxY, winHalfSpan;
            if (n.PieceId.Equals("curtain_wall", StringComparison.OrdinalIgnoreCase))
            {
                winMinY = worldBase.Y + 0.26f;
                winMaxY = worldBase.Y + 1.94f;
                winHalfSpan = 0.94f;
            }
            else if (n.PieceId.Equals("door_wall", StringComparison.OrdinalIgnoreCase))
            {
                winMinY = worldBase.Y + 1.56f;
                winMaxY = worldBase.Y + 1.90f;
                winHalfSpan = 0.56f;
            }
            else
            {
                winMinY = worldBase.Y + 0.42f;
                winMaxY = worldBase.Y + 1.58f;
                winHalfSpan = 0.58f;
            }

            for (int y = cy0; y <= cy1; y++)
            {
                float cellCenterY = origin.Y + (y + 0.5f) * cellSize;
                int yOffset = y * strideY;

                for (int z = cz0; z <= cz1; z++)
                {
                    float cellCenterZ = origin.Z + (z + 0.5f) * cellSize;
                    int yzOffset = yOffset + z * sizeX;

                    for (int x = cx0; x <= cx1; x++)
                    {
                        byte val = isPureGlass ? (byte)2 : (byte)1;

                        if (isGlassBearing)
                        {
                            float cellCenterX = origin.X + (x + 0.5f) * cellSize;
                            bool inWindowY = cellCenterY >= winMinY && cellCenterY <= winMaxY;
                            bool inWindowHoriz = (n.RotY & 1) == 0
                                ? MathF.Abs(cellCenterX - worldBase.X) <= winHalfSpan
                                : MathF.Abs(cellCenterZ - worldBase.Z) <= winHalfSpan;

                            if (inWindowY && inWindowHoriz)
                            {
                                // Intact pane writes 2 (shatterable by water hose); shattered pane stays 0 (water drains through!)
                                if (!n.GlassIntact)
                                    continue;
                                val = 2;
                            }
                        }

                        int idx = yzOffset + x;
                        // Solid (1) takes precedence over glass (2) if overlapping cell edge
                        if (dst[idx] == 0 || (dst[idx] == 2 && val == 1))
                        {
                            dst[idx] = val;
                        }
                    }
                }
            }
        }
    }

    private static bool IsWallLikePieceId(string pieceId) =>
        pieceId is "wall" or "window_wall" or "curtain_wall" or "door_wall";

    private bool NeedsOccupancySeamWing(GridPos nbPos, int wallRotY)
    {
        if (!_gridToNode.TryGetValue(nbPos, out int nbId) || !_nodes[nbId].Active)
            return false;
        ref readonly var nb = ref _nodes[nbId];
        if (nb.PieceId is "pillar" or "truss_span") return true;
        return IsWallLikePieceId(nb.PieceId) && ((nb.RotY & 1) != (wallRotY & 1));
    }

    // -------------------------------------------------------------------------
    // Internal Solver Implementation (Zero-GC Pooled Struct Array Passes)
    // -------------------------------------------------------------------------

    private void PopulateNodeSpecFields(ref StructNode n, PieceSpec piece, MaterialSpec mat, float preserveHpFraction)
    {
        n.Mass = MathF.Max(0.05f, mat.MassMultiplier * piece.MassScale);
        n.MaxHp = MathF.Max(1f, mat.BaseHp * (0.65f + 0.35f * piece.MassScale));
        n.Hp = Math.Clamp(n.MaxHp * preserveHpFraction, 0.1f, n.MaxHp);
        n.EdgeIntegrity = Math.Clamp(n.Hp / n.MaxHp, 0.05f, 1.0f);
        n.CompressionLimit = MathF.Max(0.25f, mat.CompressionLimit);
        n.TensionShearLimit = MathF.Max(0.25f, mat.TensionShearLimit);
        n.BaseMaxCantileverSpan = Math.Max(1, mat.MaxCantileverSpan);
        n.SupportBonus = MathF.Max(0f, piece.SupportBonus);
        n.SpanBonus = Math.Max(0, piece.SpanBonus);
        n.IsVerticalSupport = piece.IsVerticalSupport;
        n.IsHorizontalBeam = piece.IsHorizontalBeam;
        n.FractureEnergyThreshold = MathF.Max(1f, mat.FractureEnergyThreshold);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ComputeEffectiveIntegrity(in StructNode n) =>
        MathF.Max(0.10f, n.EdgeIntegrity * (1.0f - 0.65f * n.CharAmount));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ComputeEdgeBondStrength(in StructNode a, in StructNode b, bool isVertical)
    {
        float limA = isVertical ? a.CompressionLimit : a.TensionShearLimit;
        float limB = isVertical ? b.CompressionLimit : b.TensionShearLimit;
        return MathF.Min(limA, limB);
    }

    private void UpdateIncidentEdgeIntegrity(int nodeId)
    {
        ref readonly var n = ref _nodes[nodeId];
        float myInt = ComputeEffectiveIntegrity(in n);
        for (int dir = 0; dir < 6; dir++)
        {
            int eid = n.GetEdge(dir);
            if (eid == 0 || !_edges[eid].Active) continue;
            int otherId = _edges[eid].GetOther(nodeId);
            float otherInt = ComputeEffectiveIntegrity(in _nodes[otherId]);
            _edges[eid].Integrity = MathF.Min(myInt, otherInt);
        }
    }

    private int ConnectNodes(int nodeA, int nodeB, int dirFromA)
    {
        int edgeId = AllocateEdgeId();
        ref var e = ref _edges[edgeId];
        e.Active = true;
        e.Id = edgeId;
        e.NodeA = nodeA;
        e.NodeB = nodeB;
        e.DirFromA = (byte)dirFromA;
        e.IsVertical = dirFromA == 2 || dirFromA == 3;
        e.Integrity = MathF.Min(ComputeEffectiveIntegrity(in _nodes[nodeA]), ComputeEffectiveIntegrity(in _nodes[nodeB]));
        e.BondStrength = ComputeEdgeBondStrength(in _nodes[nodeA], in _nodes[nodeB], e.IsVertical);

        _nodes[nodeA].SetEdge(dirFromA, edgeId);
        _nodes[nodeB].SetEdge(dirFromA ^ 1, edgeId);
        ActiveEdgeCount++;
        return edgeId;
    }

    private void DisconnectEdge(int edgeId)
    {
        if (edgeId <= 0 || edgeId >= _nextEdgeId || !_edges[edgeId].Active) return;

        ref var e = ref _edges[edgeId];
        int a = e.NodeA;
        int b = e.NodeB;
        int dirA = e.DirFromA;

        if ((uint)a < (uint)_nextNodeId && _nodes[a].GetEdge(dirA) == edgeId)
            _nodes[a].SetEdge(dirA, 0);
        if ((uint)b < (uint)_nextNodeId && _nodes[b].GetEdge(dirA ^ 1) == edgeId)
            _nodes[b].SetEdge(dirA ^ 1, 0);

        e = default;
        ReleaseEdgeId(edgeId);
        ActiveEdgeCount--;
    }

    private void RemoveNodeInternal(int nodeId, bool queueNeighborsDirty)
    {
        ref var n = ref _nodes[nodeId];
        if (!n.Active) return;

        _gridToNode.Remove(n.Pos);

        // Copy edge IDs before disconnecting so we can mark former neighbors dirty
        for (int dir = 0; dir < 6; dir++)
        {
            int eid = n.GetEdge(dir);
            if (eid != 0 && _edges[eid].Active)
            {
                int nbId = _edges[eid].GetOther(nodeId);
                DisconnectEdge(eid);
                if (queueNeighborsDirty && IsValidNode(nbId))
                {
                    MarkDirtySeed(nbId);
                }
            }
        }

        n = default;
        ReleaseNodeId(nodeId);
        ActiveNodeCount--;
    }

    private void MarkDirtySeed(int nodeId)
    {
        if (_fullGraphDirty) return;
        if (_dirtySeedCount >= _dirtySeeds.Length)
        {
            Array.Resize(ref _dirtySeeds, _dirtySeeds.Length * 2);
        }
        _dirtySeeds[_dirtySeedCount++] = nodeId;
    }

    private void SolveDirtyComponents(List<IslandDetachEvent>? outDetaches, Vector3 detachImpulse)
    {
        _lastSolvedCount = 0;

        if (ActiveNodeCount == 0)
        {
            _dirtySeedCount = 0;
            _fullGraphDirty = false;
            return;
        }

        int solveStamp = NextStamp();

        if (_fullGraphDirty)
        {
            _fullGraphDirty = false;
            _dirtySeedCount = 0;

            for (int i = 1; i < _nextNodeId; i++)
            {
                if (!_nodes[i].Active || _visitedStamp[i] == solveStamp) continue;
                ProcessComponentFromSeed(i, solveStamp, outDetaches, detachImpulse);
            }
        }
        else
        {
            int seedCount = _dirtySeedCount;
            _dirtySeedCount = 0;

            for (int s = 0; s < seedCount; s++)
            {
                int seed = _dirtySeeds[s];
                if (!IsValidNode(seed) || _visitedStamp[seed] == solveStamp) continue;
                ProcessComponentFromSeed(seed, solveStamp, outDetaches, detachImpulse);
            }
        }
    }

    private void ProcessComponentFromSeed(
        int seedId,
        int componentGuardStamp,
        List<IslandDetachEvent>? outDetaches,
        Vector3 detachImpulse)
    {
        // Step 1: Ground-Anchor BFS across connected component
        bool anchored = CollectComponentWithGuard(seedId, componentGuardStamp, out int compCount);
        if (compCount == 0) return;

        if (!anchored)
        {
            // Entire connected component has no grounded node -> detach as compound Jolt RigidBody3D island!
            var nodeIds = new int[compCount];
            var positions = new GridPos[compCount];
            var rotations = new int[compCount];
            var pieceIds = new string[compCount];
            var matIds = new string[compCount];

            for (int i = 0; i < compCount; i++)
            {
                int nid = _compNodes[i];
                ref readonly var n = ref _nodes[nid];
                nodeIds[i] = nid;
                positions[i] = n.Pos;
                rotations[i] = n.RotY;
                pieceIds[i] = n.PieceId;
                matIds[i] = n.MaterialId;
            }

            // Remove detached island nodes from static graph
            for (int i = 0; i < compCount; i++)
            {
                RemoveNodeInternal(nodeIds[i], queueNeighborsDirty: false);
            }
            OccupancyDirty = true;

            var evt = new IslandDetachEvent(nodeIds, positions, rotations, pieceIds, matIds, detachImpulse);
            if (outDetaches != null)
                outDetaches.Add(evt);
            else
                _pendingDetaches.Add(evt);
            return;
        }

        // Step 2: Run 0-1 Cantilever Span BFS, Girder Transfer BFS, and Top-Down Gravity Load Pass
        EvaluateComponentInScratch(compCount);

        // Step 3: Commit solved fields back to StructNode[] and detect newly overloaded nodes
        int overloadedCount = 0;
        for (int i = 0; i < compCount; i++)
        {
            int nid = _compNodes[i];
            ref var n = ref _nodes[nid];
            n.CantileverDist = _distBuf[nid];
            n.AccumulatedLoad = _loadBuf[nid];
            n.LoadRatio = _ratioBuf[nid];

            if (_lastSolvedCount < _lastSolvedNodes.Length)
            {
                _lastSolvedNodes[_lastSolvedCount++] = nid;
            }

            if (n.LoadRatio > OverloadThreshold && !n.CollapseScheduled)
            {
                // Reuse _sortNodes / _sortKeys to rank overloaded nodes for staggered waves
                _sortNodes[overloadedCount] = nid;
                // Negative key because Array.Sort sorts ascending; want highest LoadRatio first,
                // tie-broken by lowest Y (base buckles first) and highest CantileverDist.
                int ratioFixed = (int)(Math.Clamp(n.LoadRatio, 0f, 100f) * 1000f);
                int yBias = Math.Clamp(64 - n.Pos.Y, 0, 64);
                _sortKeys[overloadedCount] = -((ratioFixed << 7) | yBias);
                overloadedCount++;
            }
        }

        // Step 4: Schedule overloaded nodes into staggered 30-60ms collapse waves
        if (overloadedCount > 0)
        {
            Array.Sort(_sortKeys, _sortNodes, 0, overloadedCount);

            for (int rank = 0; rank < overloadedCount; rank++)
            {
                int nid = _sortNodes[rank];
                ref var n = ref _nodes[nid];
                n.CollapseScheduled = true;

                int waveIdx = rank / MaxBreaksPerWave;
                // Deterministic pseudo-variation within 32-56ms per wave for natural organic buckling
                float jitter = ((nid * 73856093 ^ n.Pos.X * 19349663 ^ n.Pos.Z * 83492791) & 0xFF) / 255.0f;
                float stepDelay = MinWaveDelaySec + (MaxWaveDelaySec - MinWaveDelaySec) * jitter;
                float triggerTime = _simClock + MinWaveDelaySec + waveIdx * stepDelay;

                Vector3 leanImpulse = ComputeBuckleImpulse(in n);
                EnqueueCollapse(new PendingCollapseEntry
                {
                    NodeId = nid,
                    TriggerTime = triggerTime,
                    Severity = n.LoadRatio,
                    LeanImpulse = leanImpulse
                });
            }
        }
    }

    private Vector3 ComputeBuckleImpulse(in StructNode n)
    {
        // Push outward away from remaining connected supports so towers lean & shear cleanly
        Vector3 awayFromSupport = Vector3.Zero;
        for (int dir = 0; dir < 6; dir++)
        {
            if (dir == 2 || dir == 3) continue; // Horizontal neighbors determine lean axis
            int eid = n.GetEdge(dir);
            if (eid == 0 || !_edges[eid].Active) continue;
            var offset = GridPos.CardinalNeighbors[dir];
            awayFromSupport -= new Vector3(offset.X, 0f, offset.Z);
        }

        if (awayFromSupport.LengthSquared() < 0.01f)
        {
            // Symmetric column buckling: deterministic radial kick based on grid coords
            float angle = ((n.Pos.X * 37 + n.Pos.Z * 91 + n.Id * 17) & 31) * (MathF.PI * 2f / 32f);
            awayFromSupport = new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle));
        }
        else
        {
            awayFromSupport = Vector3.Normalize(awayFromSupport);
        }

        float strength = Math.Clamp((n.LoadRatio - 0.85f) * 3.8f, 1.2f, 9.0f);
        return awayFromSupport * strength + new Vector3(0f, -0.8f, 0f);
    }

    private void EnqueueCollapse(PendingCollapseEntry entry)
    {
        if (_collapseCount >= _collapseQueue.Length)
        {
            Array.Resize(ref _collapseQueue, _collapseQueue.Length * 2);
        }
        _collapseQueue[_collapseCount++] = entry;
    }

    private bool CollectComponent(int seedId, out int compCount)
    {
        int stamp = NextStamp();
        return CollectComponentWithGuard(seedId, stamp, out compCount);
    }

    private bool CollectComponentWithGuard(int seedId, int stamp, out int compCount)
    {
        compCount = 0;
        bool anchored = false;
        int head = 0;
        int tail = 0;

        _visitedStamp[seedId] = stamp;
        _deque[tail++] = seedId;

        while (head < tail)
        {
            int cur = _deque[head++];
            _compNodes[compCount++] = cur;

            ref readonly var n = ref _nodes[cur];
            if (n.IsGrounded) anchored = true;

            for (int dir = 0; dir < 6; dir++)
            {
                int eid = n.GetEdge(dir);
                if (eid == 0 || !_edges[eid].Active || _edges[eid].Integrity <= 0.001f) continue;

                int nb = _edges[eid].GetOther(cur);
                if (_visitedStamp[nb] != stamp && _nodes[nb].Active)
                {
                    _visitedStamp[nb] = stamp;
                    _deque[tail++] = nb;
                }
            }
        }

        return anchored;
    }

    /// <summary>
    /// Core stress physics pass operating strictly in pooled scratch buffers:
    /// 1. 0-1 BFS from grounded nodes (Y == 0) computing exact CantileverDist (cost 0 going UP, cost 1 horizontal/DOWN).
    /// 2. Neighbor SupportBonus &amp; EffectiveMaxSpan calculation.
    /// 3. Multi-source Girder Transfer BFS so concrete/wood decks resting on or spanning 1-2 cells from valid
    ///    steel/wood girders evaluate their local span from the girder while transferring load into it.
    /// 4. Topological (CantileverDist DESC, Y DESC) top-down gravity load propagation &amp; shear/compression check.
    /// </summary>
    private void EvaluateComponentInScratch(int compCount)
    {
        const int INF = 1_000_000;
        int dequeCap = _deque.Length;
        int dHead = dequeCap / 2;
        int dTail = dHead;

        // Pass 1: Initialize buffers and seed 0-1 BFS with grounded nodes (Pos.Y == 0)
        for (int i = 0; i < compCount; i++)
        {
            int nid = _compNodes[i];
            ref readonly var n = ref _nodes[nid];
            _loadBuf[nid] = n.Mass;
            _shearBuf[nid] = 0f;
            _ratioBuf[nid] = 0f;
            _girderDistBuf[nid] = INF;
            _girderSpanBuf[nid] = 0;

            if (n.IsGrounded)
            {
                _distBuf[nid] = 0;
                _deque[dTail++] = nid;
            }
            else
            {
                _distBuf[nid] = INF;
            }
        }

        // 0-1 BFS: moving UP (+Y, dir == 2) costs 0; moving horizontal or DOWN costs +1
        while (dHead != dTail)
        {
            int u = _deque[dHead];
            dHead++;
            if (dHead == dequeCap) dHead = 0;

            int du = _distBuf[u];
            ref readonly var nu = ref _nodes[u];

            for (int dir = 0; dir < 6; dir++)
            {
                int eid = nu.GetEdge(dir);
                if (eid == 0 || !_edges[eid].Active || _edges[eid].Integrity <= 0.001f) continue;

                int v = _edges[eid].GetOther(u);
                if (!_nodes[v].Active) continue;

                int stepCost = dir == 2 ? 0 : 1; // +Y vertical column support has 0 cantilever cost
                int cand = du + stepCost;
                if (cand < _distBuf[v])
                {
                    _distBuf[v] = cand;
                    if (stepCost == 0)
                    {
                        dHead--;
                        if (dHead < 0) dHead = dequeCap - 1;
                        _deque[dHead] = v;
                    }
                    else
                    {
                        _deque[dTail] = v;
                        dTail++;
                        if (dTail == dequeCap) dTail = 0;
                    }
                }
            }
        }

        // Pass 2: Neighbor SupportBonus + EffectiveMaxSpan calculation
        int gHead = 0;
        int gTail = 0;
        for (int i = 0; i < compCount; i++)
        {
            int nid = _compNodes[i];
            ref readonly var n = ref _nodes[nid];

            // Own SupportBonus helps piece itself moderately + adjacent neighbors' SupportBonus boosts limits
            float bonus = n.SupportBonus * 0.50f;
            int braceSpanBonus = 0;

            for (int dir = 0; dir < 6; dir++)
            {
                int eid = n.GetEdge(dir);
                if (eid == 0 || !_edges[eid].Active) continue;
                int nbId = _edges[eid].GetOther(nid);
                ref readonly var nb = ref _nodes[nbId];
                if (!nb.Active) continue;

                if (nb.SupportBonus > 0f)
                {
                    bonus += nb.SupportBonus;
                }
                if (nb.SupportBonus >= 0.30f && nb.SpanBonus > 0 && _distBuf[nbId] <= _distBuf[nid])
                {
                    braceSpanBonus = 1;
                }
            }

            _supportBonusBuf[nid] = Math.Clamp(bonus, 0f, 0.85f);
            int maxSpan = n.BaseMaxCantileverSpan + n.SpanBonus + braceSpanBonus;
            _maxSpanBuf[nid] = maxSpan;

            // Valid higher-capacity girders (beams, trusses, steel horizontals within their own span limit)
            // serve as secondary span anchors for strictly lower-span deck pieces (e.g. concrete slab on steel bridge girder)
            if (_distBuf[nid] > 0 && _distBuf[nid] <= maxSpan &&
                (n.SpanBonus > 0 || (n.IsHorizontalBeam && maxSpan >= 4)))
            {
                _girderDistBuf[nid] = 0;
                _girderSpanBuf[nid] = maxSpan;
                _deque[gTail++] = nid;
            }
        }

        // Pass 3: O(N) Multi-source Girder Transfer BFS (only propagates into nodes with strictly lower maxSpan)
        while (gHead < gTail)
        {
            int u = _deque[gHead++];
            int gDist = _girderDistBuf[u];
            int srcSpan = _girderSpanBuf[u];
            ref readonly var nu = ref _nodes[u];

            for (int dir = 0; dir < 6; dir++)
            {
                int eid = nu.GetEdge(dir);
                if (eid == 0 || !_edges[eid].Active || _edges[eid].Integrity <= 0.001f) continue;

                int v = _edges[eid].GetOther(u);
                if (!_nodes[v].Active) continue;
                if (_distBuf[v] == 0) continue;

                // Strictly lower maxSpan prevents same-material pieces from bootstrapping infinite spans!
                if (_maxSpanBuf[v] >= srcSpan) continue;

                int stepCost = dir == 2 ? 0 : 1; // Resting on top of girder = 0 local span; beside girder = 1
                int nextDist = gDist + stepCost;
                if (nextDist < _girderDistBuf[v] && nextDist <= _maxSpanBuf[v])
                {
                    _girderDistBuf[v] = nextDist;
                    _girderSpanBuf[v] = srcSpan;
                    _deque[gTail++] = v;
                }
            }
        }

        // Pass 4: Sort component nodes in strict DAG order: (CantileverDist DESC, Y DESC, MaxSpan ASC)
        // Ensures weaker-span deck slabs transfer load into parallel higher-span steel/wood girders before girders solve.
        for (int i = 0; i < compCount; i++)
        {
            int nid = _compNodes[i];
            int dist = Math.Clamp(_distBuf[nid], 0, 511);
            int y = Math.Clamp(_nodes[nid].Pos.Y, 0, 511);
            int spanInv = Math.Clamp(63 - _maxSpanBuf[nid], 0, 63);
            _sortNodes[i] = nid;
            _sortKeys[i] = -((dist << 15) | (y << 6) | spanInv);
        }
        Array.Sort(_sortKeys, _sortNodes, 0, compCount);

        // Pass 5: Top-down gravity load propagation & structural stress evaluation
        Span<int> targetIds = stackalloc int[6];
        Span<float> targetWeights = stackalloc float[6];

        for (int i = 0; i < compCount; i++)
        {
            int nid = _sortNodes[i];
            ref readonly var n = ref _nodes[nid];
            int myDist = _distBuf[nid];
            int myY = n.Pos.Y;
            int myMaxSpan = _maxSpanBuf[nid];
            float totalLoad = _loadBuf[nid];
            float integrity = ComputeEffectiveIntegrity(in n);
            float boost = 1.0f + _supportBonusBuf[nid];

            float effCompLimit = MathF.Max(0.20f, n.CompressionLimit * boost * integrity);
            float effShearLimit = MathF.Max(0.20f, n.TensionShearLimit * boost * integrity);

            // Check if resting directly on a supporting piece below (same or smaller CantileverDist)
            int belowEdge = n.Edge3; // dir 3 = -Y
            int belowId = (belowEdge != 0 && _edges[belowEdge].Active) ? _edges[belowEdge].GetOther(nid) : 0;
            bool hasDirectBelowSupport = belowId != 0 && _nodes[belowId].Active && _distBuf[belowId] <= myDist;

            // Count distinct horizontal support paths (2+ supports form a bridged/arch/two-way plate -> 1.5x shear bonus)
            int horizSupportCount = 0;
            int targetCount = 0;
            float weightSum = 0f;

            if (!n.IsGrounded)
            {
                if (hasDirectBelowSupport)
                {
                    // Direct vertical compression path is stiffest
                    float wBelow = MathF.Max(1.0f, _nodes[belowId].CompressionLimit) * MathF.Max(0.2f, _edges[belowEdge].Integrity);
                    targetIds[targetCount] = belowId;
                    targetWeights[targetCount] = wBelow;
                    targetCount++;
                    weightSum += wBelow;

                    // Also share partial load laterally if connected to strictly lower-dist or stiffer parallel girders
                    for (int dir = 0; dir < 6; dir++)
                    {
                        if (dir == 2 || dir == 3) continue;
                        int eid = n.GetEdge(dir);
                        if (eid == 0 || !_edges[eid].Active) continue;
                        int nbId = _edges[eid].GetOther(nid);
                        if (!_nodes[nbId].Active) continue;

                        int nbDist = _distBuf[nbId];
                        bool isValidDownstream = nbDist < myDist ||
                            (nbDist == myDist && _maxSpanBuf[nbId] > myMaxSpan && _girderDistBuf[nbId] == 0);
                        if (isValidDownstream)
                        {
                            horizSupportCount++;
                            float w = 0.35f * MathF.Max(1.0f, _nodes[nbId].TensionShearLimit) * MathF.Max(0.2f, _edges[eid].Integrity);
                            targetIds[targetCount] = nbId;
                            targetWeights[targetCount] = w;
                            targetCount++;
                            weightSum += w;
                        }
                    }
                }
                else
                {
                    // Cantilevered or bridged: stiffness-proportional transfer to downstream DAG neighbors
                    for (int dir = 0; dir < 6; dir++)
                    {
                        int eid = n.GetEdge(dir);
                        if (eid == 0 || !_edges[eid].Active) continue;
                        int nbId = _edges[eid].GetOther(nid);
                        if (!_nodes[nbId].Active) continue;

                        int nbDist = _distBuf[nbId];
                        bool isHoriz = dir != 2 && dir != 3;
                        bool strictlyDownstream =
                            nbDist < myDist ||
                            (nbDist == myDist && _nodes[nbId].Pos.Y < myY) ||
                            (isHoriz && nbDist == myDist && _maxSpanBuf[nbId] > myMaxSpan && _girderDistBuf[nbId] == 0);

                        if (strictlyDownstream)
                        {
                            if (isHoriz) horizSupportCount++;

                            float dirWeight = isHoriz ? 1.0f : (dir == 3 ? 1.2f : 0.65f);
                            float stiffness = isHoriz
                                ? MathF.Max(1.0f, _nodes[nbId].TensionShearLimit)
                                : MathF.Max(1.0f, _nodes[nbId].CompressionLimit);
                            float w = dirWeight * stiffness * MathF.Max(0.2f, _edges[eid].Integrity);
                            targetIds[targetCount] = nbId;
                            targetWeights[targetCount] = w;
                            targetCount++;
                            weightSum += w;
                        }
                    }
                }

                // Propagate load downstream in the DAG
                if (targetCount > 0 && weightSum > 0.0001f)
                {
                    float invWeight = 1.0f / weightSum;
                    for (int t = 0; t < targetCount; t++)
                    {
                        int dstId = targetIds[t];
                        float share = totalLoad * (targetWeights[t] * invWeight);
                        _loadBuf[dstId] += share;

                        // Horizontal transfer also induces shear on receiving cantilever nodes
                        if (dstId != belowId)
                        {
                            _shearBuf[dstId] += share;
                        }
                    }
                }
            }

            // Compute final LoadRatio combining vertical compression, cantilever shear, and span limits
            float compressionRatio = totalLoad / effCompLimit;
            float loadRatio = compressionRatio;

            if (myDist > 0 && !hasDirectBelowSupport)
            {
                // Directly cantilevered / suspended piece
                int maxSpan = _maxSpanBuf[nid];
                int effectiveSpanDist = Math.Min(myDist, _girderDistBuf[nid]);
                float archBonus = horizSupportCount >= 2 ? 1.50f : 1.0f;

                float momentFactor = 1.0f + 0.25f * Math.Max(0, effectiveSpanDist - 1);
                // Heavy multi-story stack hanging off a single side connection suffers strong eccentric bending torque
                if (horizSupportCount == 1 && totalLoad > n.Mass * 2.4f)
                {
                    momentFactor *= 1.45f;
                }
                float shearDemand = totalLoad * momentFactor;
                float shearRatio = shearDemand / (effShearLimit * archBonus);

                float spanRatio;
                if (effectiveSpanDist > maxSpan)
                {
                    spanRatio = 1.0f + 0.35f * (effectiveSpanDist - maxSpan);
                }
                else
                {
                    // Approaching max cantilever span shows progressive structural warning without false collapse
                    spanRatio = ((float)effectiveSpanDist / MathF.Max(1f, maxSpan)) * 0.68f;
                }

                loadRatio = MathF.Max(loadRatio, MathF.Max(shearRatio, spanRatio));
            }
            else if (_shearBuf[nid] > 0.01f && myDist == 0)
            {
                // Grounded/column anchor holding heavy cantilevered wings experiences overturning anchor shear
                float shearScale = _shearBuf[nid] > n.Mass * 2.5f ? 0.85f : 0.65f;
                float anchorShearRatio = (_shearBuf[nid] * shearScale) / (effShearLimit * 1.35f);
                loadRatio = MathF.Max(loadRatio, anchorShearRatio);
            }

            _ratioBuf[nid] = loadRatio;
        }
    }

    // -------------------------------------------------------------------------
    // Flat Array Pool Allocation Helpers
    // -------------------------------------------------------------------------

    private int NextStamp()
    {
        _stampCounter++;
        if (_stampCounter == int.MaxValue)
        {
            Array.Clear(_visitedStamp, 0, _visitedStamp.Length);
            _stampCounter = 1;
        }
        return _stampCounter;
    }

    private int AllocateNodeId()
    {
        if (_freeNodeCount > 0)
        {
            return _freeNodeIds[--_freeNodeCount];
        }

        int id = _nextNodeId++;
        if (id >= _nodes.Length)
        {
            GrowNodeBuffers(_nodes.Length * 2);
        }
        return id;
    }

    private void ReleaseNodeId(int nodeId)
    {
        if (_freeNodeCount >= _freeNodeIds.Length)
        {
            Array.Resize(ref _freeNodeIds, _freeNodeIds.Length * 2);
        }
        _freeNodeIds[_freeNodeCount++] = nodeId;
    }

    private int AllocateEdgeId()
    {
        if (_freeEdgeCount > 0)
        {
            return _freeEdgeIds[--_freeEdgeCount];
        }

        int id = _nextEdgeId++;
        if (id >= _edges.Length)
        {
            Array.Resize(ref _edges, _edges.Length * 2);
        }
        return id;
    }

    private void ReleaseEdgeId(int edgeId)
    {
        if (_freeEdgeCount >= _freeEdgeIds.Length)
        {
            Array.Resize(ref _freeEdgeIds, _freeEdgeIds.Length * 2);
        }
        _freeEdgeIds[_freeEdgeCount++] = edgeId;
    }

    private void GrowNodeBuffers(int newCapacity)
    {
        Array.Resize(ref _nodes, newCapacity);
        Array.Resize(ref _freeNodeIds, newCapacity);
        Array.Resize(ref _visitedStamp, newCapacity);
        Array.Resize(ref _deque, newCapacity * 2);
        Array.Resize(ref _compNodes, newCapacity);
        Array.Resize(ref _sortKeys, newCapacity);
        Array.Resize(ref _sortNodes, newCapacity);
        Array.Resize(ref _distBuf, newCapacity);
        Array.Resize(ref _girderDistBuf, newCapacity);
        Array.Resize(ref _girderSpanBuf, newCapacity);
        Array.Resize(ref _maxSpanBuf, newCapacity);
        Array.Resize(ref _loadBuf, newCapacity);
        Array.Resize(ref _shearBuf, newCapacity);
        Array.Resize(ref _ratioBuf, newCapacity);
        Array.Resize(ref _supportBonusBuf, newCapacity);
        Array.Resize(ref _lastSolvedNodes, newCapacity);
    }
}
