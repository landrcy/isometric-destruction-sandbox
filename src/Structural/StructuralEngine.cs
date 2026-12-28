using System;
using System.Collections.Generic;
using System.Text.Json;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Render;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Structural;

/// <summary>
/// Engine 1 (Godot 4.6 + Built-in Jolt Physics): Hybrid Structural Stress Graph,
/// Compound Unanchored RigidBody3D Islands, Window Glass Shattering, and Voronoi Fracture Pool.
/// </summary>
public partial class StructuralEngine : Node3D, IStructuralEngine
{
    private sealed class SeamWingVisual
    {
        public int CachedKey;
        public MeshInstance3D? MainMesh;
        public SurfaceSlotRole[]? SurfaceRoles;
        public MeshInstance3D? GlassMesh;
        public CollisionShape3D? ShapeNode;
    }

    private sealed class StaticPieceVisual
    {
        public int NodeId;
        public GridPos Pos;
        public int RotY;
        public string PieceId = "wall";
        public string MaterialId = "concrete";
        public StaticBody3D Body = null!;
        public MeshInstance3D MainMesh = null!;
        public CollisionShape3D MainShape = null!;
        public MeshInstance3D? GlassMesh;
        public StaticBody3D? GlassBody;

        public float CharAmount;
        public float SootAmount;
        public float Wetness;
        public float DamageRatio;
        public bool HasGlassPane;
        public bool GlassIntact;
        public float AgeSinceGlassShatterSec;
        public SurfaceSlotRole[] MainSurfaceRoles = [SurfaceSlotRole.OuterFacade];
        public Transform3D BaseMeshTransform;
        public Transform3D BaseGlassTransform;
        public bool IsSagging;
        public int CachedSlabTrimKey;

        public SeamWingVisual? SeamNeg;
        public SeamWingVisual? SeamPos;
    }

    public StressGraphCore Core { get; private set; } = null!;
    public FracturePool FracturePool { get; private set; } = null!;

    private SandboxDataCatalog _catalog = null!;
    private StructuralMeshFactory _meshFactory = null!;
    private Node3D _staticRoot = null!;
    private Node3D _islandsRoot = null!;

    private readonly Dictionary<int, StaticPieceVisual> _staticVisuals = new(1024);
    private readonly List<CompoundIslandBody> _activeIslands = new(32);
    private readonly List<int> _shatteredGlassNodeIds = new(32);

    // Pre-allocated event scratch lists (zero per-frame allocations)
    private readonly List<StructuralBreakEvent> _breakScratch = new(64);
    private readonly List<IslandDetachEvent> _detachScratch = new(16);
    private readonly List<int> _glassShatterScratch = new(32);
    private readonly List<int> _spawnedShardIdsScratch = new(16);
    private readonly List<int> _nearbyIdsScratch = new(16);

    private const int MaxActiveIslands = 44;
    private readonly List<(Vector3 Pos, float AgeSec)> _recentSupportVoids = new(24);
    private int _nextIslandBodyId = 50_000;
    private bool _stressOverlayEnabled;
    private bool _suppressRewindEvents;
    private bool _wasRewinding;
    private float _prevRewindBufferedSec;

    public bool OccupancyDirty
    {
        get => Core?.OccupancyDirty ?? false;
        set
        {
            if (Core != null) Core.OccupancyDirty = value;
        }
    }

    public int StaticPieceCount => Core?.ActiveNodeCount ?? 0;
    public int ActiveShardCount => FracturePool?.ActiveShardCount ?? 0;
    public int StaticRubbleCount => FracturePool?.StaticRubbleCount ?? 0;
    public int ActivePulverizedCount => FracturePool?.ActivePulverizedCount ?? 0;

    public override void _Ready()
    {
        _catalog = SandboxServices.Instance?.Catalog ?? SandboxDataCatalog.CreateDefaults();
        Core = new StressGraphCore(_catalog, StressGraphCore.DefaultGridSizeMeters, initialCapacity: 4096);
        _meshFactory = new StructuralMeshFactory();

        _staticRoot = new Node3D { Name = "StaticArchitecture" };
        _islandsRoot = new Node3D { Name = "CompoundIslands" };
        AddChild(_staticRoot);
        AddChild(_islandsRoot);

        FracturePool = new FracturePool { Name = "VoronoiFracturePool" };
        FracturePool.Initialize(_meshFactory, _catalog);
        FracturePool.OnDebrisSupportRemoved = WakeIslandsNear;
        AddChild(FracturePool);

        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.Structural = this;
            var quality = SandboxServices.Instance.GetCurrentEffectiveQuality();
            ApplyQualityPreset(quality, SandboxServices.Instance.Governor.IsThrottling);
        }
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance?.Structural == this)
        {
            SandboxServices.Instance.Structural = null;
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        if (Core == null) return;

        float dt = (float)delta;
        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
        bool isRewinding = rewind is { IsRewinding: true };
        float curBuffered = rewind?.BufferedSeconds ?? 0f;
        float rewindDelta = isRewinding
            ? Mathf.Max(0f, _prevRewindBufferedSec - curBuffered)
            : 0f;
        _prevRewindBufferedSec = curBuffered;

        if (isRewinding)
        {
            _wasRewinding = true;
            _recentSupportVoids.Clear();
            UpdateShatteredWindowGlassRewind(rewindDelta);
            return;
        }

        if (_wasRewinding)
        {
            _wasRewinding = false;
            HandleRewindCommitted();
        }

        for (int i = _recentSupportVoids.Count - 1; i >= 0; i--)
        {
            float nextAge = _recentSupportVoids[i].AgeSec + dt;
            if (nextAge > 2.5f)
                _recentSupportVoids.RemoveAt(i);
            else
                _recentSupportVoids[i] = (_recentSupportVoids[i].Pos, nextAge);
        }

        if (_shatteredGlassNodeIds.Count > 0)
        {
            for (int i = _shatteredGlassNodeIds.Count - 1; i >= 0; i--)
            {
                int nid = _shatteredGlassNodeIds[i];
                if (_staticVisuals.TryGetValue(nid, out var vis) && !vis.GlassIntact)
                {
                    vis.AgeSinceGlassShatterSec += dt;
                }
                else
                {
                    _shatteredGlassNodeIds.RemoveAt(i);
                }
            }
        }

        _breakScratch.Clear();
        _detachScratch.Clear();

        Core.Step(dt, _breakScratch, _detachScratch);

        if (_breakScratch.Count > 0 || _detachScratch.Count > 0)
        {
            ProcessBreakEvents(_breakScratch);
            ProcessDetachEvents(_detachScratch);
            SyncLastSolvedStressVisuals();
        }
    }

    private void UpdateShatteredWindowGlassRewind(float rewindDelta)
    {
        for (int i = _shatteredGlassNodeIds.Count - 1; i >= 0; i--)
        {
            int nid = _shatteredGlassNodeIds[i];
            if (!_staticVisuals.TryGetValue(nid, out var vis) || vis.GlassIntact)
            {
                _shatteredGlassNodeIds.RemoveAt(i);
                continue;
            }

            vis.AgeSinceGlassShatterSec -= rewindDelta;
            if (vis.AgeSinceGlassShatterSec < 0f)
            {
                vis.GlassIntact = true;
                vis.AgeSinceGlassShatterSec = 0f;
                Core.RestoreWindowGlass(nid);
                if (vis.GlassMesh != null && GodotObject.IsInstanceValid(vis.GlassMesh))
                    vis.GlassMesh.Visible = true;
                if (vis.SeamNeg?.GlassMesh != null && GodotObject.IsInstanceValid(vis.SeamNeg.GlassMesh))
                    vis.SeamNeg.GlassMesh.Visible = true;
                if (vis.SeamPos?.GlassMesh != null && GodotObject.IsInstanceValid(vis.SeamPos.GlassMesh))
                    vis.SeamPos.GlassMesh.Visible = true;
                if (vis.GlassBody != null && GodotObject.IsInstanceValid(vis.GlassBody))
                    vis.GlassBody.CollisionLayer = StructuralLayers.StaticStructure;
                _shatteredGlassNodeIds.RemoveAt(i);
            }
        }
    }

    private void HandleRewindCommitted()
    {
        // Clear any stale future collapse waves and re-solve restored buildings cleanly
        _detachScratch.Clear();
        Core.ClearPendingCollapsesAndResync(_detachScratch);
        if (_detachScratch.Count > 0)
        {
            ProcessDetachEvents(_detachScratch);
        }
        SyncAllWallSeamJoiners();
        SyncAllStressVisuals();
        OccupancyDirty = true;

        FracturePool?.OnRewindCommitted();

        for (int i = _activeIslands.Count - 1; i >= 0; i--)
        {
            var island = _activeIslands[i];
            if (!GodotObject.IsInstanceValid(island) || island.IsQueuedForDeletion())
            {
                _activeIslands.RemoveAt(i);
                continue;
            }
            island.OnRewindCommitted();
        }
    }

    // -------------------------------------------------------------------------
    // IStructuralEngine Implementation
    // -------------------------------------------------------------------------

    public int PlacePiece(GridPos pos, int rotY, string pieceId, string materialId, bool runStressCheck = true)
    {
        EnsureInitialized();
        _detachScratch.Clear();

        int nodeId = Core.PlacePiece(pos, rotY, pieceId, materialId, runStressCheck, _detachScratch);
        if (nodeId < 0) return -1;

        // If the piece was placed completely unanchored with runStressCheck == true, Core detached it immediately
        if (Core.IsValidNode(nodeId))
        {
            SpawnStaticPieceVisual(nodeId);
            SyncWallSeamJoinersAround(pos);
            RecordPiecePlacedEvent(nodeId, pos);
            SyncLastSolvedStressVisuals();
        }

        if (_detachScratch.Count > 0)
        {
            ProcessDetachEvents(_detachScratch);
            SyncLastSolvedStressVisuals();
        }

        return nodeId;
    }

    public bool RemovePiece(int nodeId, bool runStressCheck = true)
    {
        EnsureInitialized();
        if (!Core.TryGetNode(nodeId, out StructNode snapshot))
            return false;

        _detachScratch.Clear();
        bool removed = Core.RemovePiece(nodeId, runStressCheck, _detachScratch);
        if (!removed) return false;

        DestroyStaticPieceVisual(nodeId);
        SyncWallSeamJoinersAround(snapshot.Pos);
        RecordPieceRemovedEvent(snapshot);

        if (_detachScratch.Count > 0)
        {
            ProcessDetachEvents(_detachScratch);
        }
        SyncLastSolvedStressVisuals();
        return true;
    }

    public bool RemovePieceAt(GridPos pos, bool runStressCheck = true)
    {
        EnsureInitialized();
        if (!Core.TryGetNodeAt(pos, out int nodeId)) return false;
        return RemovePiece(nodeId, runStressCheck);
    }

    public StabilityPreviewState PreviewPlacement(GridPos pos, int rotY, string pieceId, string materialId, out float loadRatio)
    {
        EnsureInitialized();
        return Core.PreviewPlacement(pos, rotY, pieceId, materialId, out loadRatio);
    }

    public bool TryGetNodeAt(GridPos pos, out int nodeId)
    {
        EnsureInitialized();
        return Core.TryGetNodeAt(pos, out nodeId);
    }

    public bool TryGetNodeInfo(
        int nodeId,
        out GridPos pos,
        out int rotY,
        out string pieceId,
        out string materialId,
        out float loadRatio)
    {
        EnsureInitialized();
        return Core.TryGetNodeInfo(nodeId, out pos, out rotY, out pieceId, out materialId, out loadRatio);
    }

    public int FindNearestNode(Vector3 worldPos, float maxDistMeters)
    {
        EnsureInitialized();
        return Core.FindNearestNode(StructuralMeshFactory.ToNum(worldPos), maxDistMeters);
    }

    public float GetPieceRipThreshold(int nodeId)
    {
        EnsureInitialized();
        return Core.GetRipThreshold(nodeId);
    }

    public bool RipPiece(int nodeId, Vector3 pullImpulse)
    {
        EnsureInitialized();
        if (!_staticVisuals.TryGetValue(nodeId, out var vis))
        {
            if (!Core.IsValidNode(nodeId)) return false;
        }

        float charAmt = vis?.CharAmount ?? 0f;
        float sootAmt = vis?.SootAmount ?? 0f;
        float wetness = vis?.Wetness ?? 0f;
        bool glassIntact = vis?.GlassIntact ?? false;

        _detachScratch.Clear();
        bool ripped = Core.RipPiece(
            nodeId,
            StructuralMeshFactory.ToNum(pullImpulse),
            out StructuralBreakEvent breakEvt,
            _detachScratch
        );
        if (!ripped) return false;

        DestroyStaticPieceVisual(nodeId);
        SyncWallSeamJoinersAround(breakEvt.GridPos);

        if (breakEvt.ShatterImmediately)
        {
            ShatterBreakEvent(breakEvt, charAmt, sootAmt, wetness, glassIntact);
        }
        else
        {
            // Spawn ripped piece as a single-piece dynamic Jolt CompoundIslandBody so God-Hand can fling it intact!
            var singlePiece = new IslandPieceInit
            {
                GridPos = breakEvt.GridPos,
                RotY = breakEvt.RotY,
                PieceId = breakEvt.PieceId,
                MaterialId = breakEvt.MaterialId,
                CharAmount = charAmt,
                SootAmount = sootAmt,
                Wetness = wetness,
                GlassIntact = glassIntact
            };

            SpawnCompoundIsland(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref singlePiece, 1), pullImpulse);

            var mat = _catalog.GetMaterial(breakEvt.MaterialId);
            SandboxServices.Instance?.Audio?.PlayImpact(new ImpactAudioEvent(
                mat.AudioBankId,
                breakEvt.GridPos.ToWorldCenter(Core.GridSizeMeters),
                28f,
                IsShatter: false
            ));
        }

        if (_detachScratch.Count > 0)
        {
            ProcessDetachEvents(_detachScratch);
        }
        SyncLastSolvedStressVisuals();
        return true;
    }

    public void ApplyDamage(int nodeId, float damage, Vector3 impactPos, Vector3 impactImpulse)
    {
        EnsureInitialized();
        if (!Core.IsValidNode(nodeId) || damage <= 0f) return;

        _staticVisuals.TryGetValue(nodeId, out var vis);
        float charAmt = vis?.CharAmount ?? 0f;
        float sootAmt = vis?.SootAmount ?? 0f;
        float wetness = vis?.Wetness ?? 0f;
        bool hadGlass = vis?.GlassIntact ?? false;

        _detachScratch.Clear();
        bool broke = Core.ApplyDamage(
            nodeId,
            damage,
            StructuralMeshFactory.ToNum(impactPos),
            StructuralMeshFactory.ToNum(impactImpulse),
            out StructuralBreakEvent breakEvt,
            out bool glassShattered,
            _detachScratch
        );

        if (glassShattered && !broke)
        {
            ShatterWindowGlassVisual(nodeId, impactImpulse);
        }

        if (broke)
        {
            DestroyStaticPieceVisual(nodeId);
            SyncWallSeamJoinersAround(breakEvt.GridPos);
            ShatterBreakEvent(breakEvt, charAmt, sootAmt, wetness, hadGlass);
        }
        else if (Core.TryGetNode(nodeId, out var aliveNode))
        {
            if (vis != null)
            {
                vis.DamageRatio = ComputeVisualDamageRatio(in aliveNode);
                SetVisualStressAndDamage(vis, aliveNode.LoadRatio, vis.DamageRatio);
            }

            if (damage >= 10f)
            {
                var mat = _catalog.GetMaterial(aliveNode.MaterialId);
                SandboxServices.Instance?.Audio?.PlayImpact(new ImpactAudioEvent(
                    mat.AudioBankId,
                    StructuralMeshFactory.ToNum(impactPos),
                    Mathf.Clamp(damage * 0.45f, 4f, 45f),
                    IsShatter: false
                ));
            }
        }

        if (_detachScratch.Count > 0)
        {
            ProcessDetachEvents(_detachScratch);
        }
        SyncLastSolvedStressVisuals();
    }

    public int ApplyDamageToDebrisAt(
        Vector3 worldPos,
        float radius,
        float damage,
        float impulseForce,
        bool allowInstantPulverize = false)
    {
        EnsureInitialized();
        if (FracturePool == null) return 0;
        return FracturePool.ApplyDamageToDebrisAt(worldPos, radius, damage, impulseForce, allowInstantPulverize);
    }

    public bool ApplyDamageToShardBody(Node hitBody, Vector3 hitWorldPos, float damage, float impulseForce)
    {
        EnsureInitialized();
        if (FracturePool == null) return false;
        return FracturePool.ApplyDamageToShardBody(hitBody, hitWorldPos, damage, impulseForce);
    }

    public void ApplyBlast(BlastEvent blast)
    {
        EnsureInitialized();

        _breakScratch.Clear();
        _detachScratch.Clear();
        _glassShatterScratch.Clear();

        Core.ApplyBlast(blast, _breakScratch, _detachScratch, _glassShatterScratch);

        Vector3 blastPos = StructuralMeshFactory.ToGodot(blast.WorldOrigin);
        RecordSupportVoid(blastPos);

        // Shatter outer-radius window glass panes whose frames survived
        for (int i = 0; i < _glassShatterScratch.Count; i++)
        {
            int nid = _glassShatterScratch[i];
            if (_staticVisuals.TryGetValue(nid, out var vis) && vis.GlassIntact)
            {
                Vector3 dir = (vis.Body.GlobalPosition + Vector3.Up - blastPos).Normalized();
                ShatterWindowGlassVisual(nid, dir * Mathf.Clamp(blast.Impulse * 0.03f, 4f, 16f));
            }
        }

        ProcessBreakEvents(_breakScratch);
        ProcessDetachEvents(_detachScratch);
        SyncLastSolvedStressVisuals();

        // Sync pre-break texture-aligned cracks (u_damage_ratio) on surviving facades around the blast crater
        FindNearbyStaticNodes(blastPos, blast.Radius + 2.5f, _nearbyIdsScratch);
        for (int i = 0; i < _nearbyIdsScratch.Count; i++)
        {
            int nid = _nearbyIdsScratch[i];
            if (_staticVisuals.TryGetValue(nid, out var vis) && Core.TryGetNode(nid, out var node))
            {
                vis.DamageRatio = ComputeVisualDamageRatio(in node);
                SetVisualStressAndDamage(vis, node.LoadRatio, vis.DamageRatio);
            }
        }

        // Forward blast forces to active compound islands and loose Voronoi shards
        for (int i = _activeIslands.Count - 1; i >= 0; i--)
        {
            if (GodotObject.IsInstanceValid(_activeIslands[i]))
            {
                _activeIslands[i].ApplyBlast(blast);
            }
        }

        FracturePool.ApplyBlastImpulse(blast);
    }

    public void ApplyFluidImpulseAt(Vector3 worldPos, Vector3 velocity, float strength)
    {
        EnsureInitialized();
        if (strength <= 0.1f) return;

        float glassThresh = _catalog.Tools.Water.GlassShatterImpulse;

        // High-pressure Fire Hose shatters Window Wall glass panes and fragile pure-glass pieces!
        if (strength >= glassThresh * 0.75f)
        {
            FindNearbyStaticNodes(worldPos, 2.35f, _nearbyIdsScratch);
            Vector3 pushVel = velocity.LengthSquared() > 0.01f
                ? velocity.Normalized() * Mathf.Clamp(strength * 0.28f, 3.5f, 15f)
                : new Vector3(0f, 1.5f, 0f);

            for (int i = 0; i < _nearbyIdsScratch.Count; i++)
            {
                int nid = _nearbyIdsScratch[i];
                if (!Core.TryGetNode(nid, out var node)) continue;

                if (node.HasGlassPane && node.GlassIntact && strength >= glassThresh)
                {
                    if (Core.TryShatterWindowGlass(nid))
                    {
                        ShatterWindowGlassVisual(nid, pushVel);
                    }
                }
                else if (node.MaterialId.Equals("glass", StringComparison.OrdinalIgnoreCase) &&
                         strength >= glassThresh * 1.15f)
                {
                    ApplyDamage(nid, node.Hp + 5f, worldPos, pushVel);
                }
            }
        }

        // Sweep active shards and compound islands with water torrents
        FracturePool.ApplyFluidImpulseAt(worldPos, velocity, strength);
        for (int i = _activeIslands.Count - 1; i >= 0; i--)
        {
            if (GodotObject.IsInstanceValid(_activeIslands[i]))
            {
                _activeIslands[i].ApplyFluidImpulseAt(worldPos, velocity, strength);
            }
        }
    }

    public void SetNodeThermalVisuals(int nodeId, float charAmount, float sootAmount, float wetness)
    {
        EnsureInitialized();
        _detachScratch.Clear();

        if (!Core.SetNodeThermalState(nodeId, charAmount, sootAmount, wetness, _detachScratch))
            return;

        if (_staticVisuals.TryGetValue(nodeId, out var vis))
        {
            vis.CharAmount = Mathf.Clamp(charAmount, 0f, 1f);
            vis.SootAmount = Mathf.Clamp(sootAmount, 0f, 1f);
            vis.Wetness = Mathf.Clamp(wetness, 0f, 1f);

            float stressRatio = 0f;
            if (Core.TryGetNode(nodeId, out var n))
            {
                stressRatio = n.LoadRatio;
                vis.DamageRatio = ComputeVisualDamageRatio(in n);
            }
            ApplyThermalStressToVisual(vis, stressRatio);
        }

        if (_detachScratch.Count > 0)
        {
            ProcessDetachEvents(_detachScratch);
        }
        SyncLastSolvedStressVisuals();
    }

    public void UpdateStressOverlay(bool enabled)
    {
        _stressOverlayEnabled = enabled;
        SyncAllStressVisuals();
    }

    public void RefreshMaterialVisuals()
    {
        EnsureInitialized();

        try
        {
            PbrMaterialFactory.RefreshAll(_catalog);
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[StructuralEngine] PbrMaterialFactory.RefreshAll skipped: {ex.Message}");
        }

        // Re-apply shared multi-surface PBR materials across all standing pieces and their seam-joiners
        foreach (var kv in _staticVisuals)
        {
            var vis = kv.Value;
            var spec = _catalog.GetMaterial(vis.MaterialId);
            if (GodotObject.IsInstanceValid(vis.MainMesh))
            {
                StructuralMeshFactory.ApplySurfaceMaterials(vis.MainMesh, vis.MainSurfaceRoles, spec, isGlassPane: false);
            }
            if (vis.GlassMesh != null && GodotObject.IsInstanceValid(vis.GlassMesh))
            {
                StructuralMeshFactory.ApplySurfaceMaterials(vis.GlassMesh, null, spec, isGlassPane: true);
            }
            RefreshSeamWingMaterials(vis.SeamNeg, spec);
            RefreshSeamWingMaterials(vis.SeamPos, spec);
        }

        for (int i = 0; i < _activeIslands.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_activeIslands[i]))
            {
                _activeIslands[i].RefreshMaterials(_catalog);
            }
        }

        FracturePool.RefreshMaterials(_catalog);

        // Live Material & Stress Studio edits immediately re-evaluate structural limits!
        _detachScratch.Clear();
        Core.RefreshFromCatalog(_detachScratch);
        if (_detachScratch.Count > 0)
        {
            ProcessDetachEvents(_detachScratch);
        }
        SyncAllStressVisuals();
    }

    public BlueprintDocument ExportToBlueprint(string name, string type)
    {
        EnsureInitialized();
        return Core.ExportToBlueprint(name, type);
    }

    public void StampBlueprint(BlueprintDocument doc, GridPos originOffset, int rotY = 0, bool clearFirst = false)
    {
        EnsureInitialized();
        if (doc == null) return;

        if (clearFirst)
        {
            ClearAll(clearRubble: true);
        }

        int normRot = ((rotY % 4) + 4) % 4;
        bool prevSuppress = _suppressRewindEvents;
        _suppressRewindEvents = clearFirst;

        try
        {
            for (int i = 0; i < doc.Pieces.Count; i++)
            {
                var entry = doc.Pieces[i];
                if (entry.Pos == null || entry.Pos.Length < 3) continue;

                var local = new GridPos(entry.Pos[0], entry.Pos[1], entry.Pos[2]);
                var rotated = BlueprintIO.RotateGridOffset(local, normRot);
                var worldGrid = rotated + originOffset;
                int finalRot = (entry.RotY + normRot) & 3;

                int nid = Core.PlacePiece(worldGrid, finalRot, entry.Piece, entry.Mat, runStressCheck: false);
                if (nid > 0)
                {
                    SpawnStaticPieceVisual(nid);
                    if (!_suppressRewindEvents)
                    {
                        RecordPiecePlacedEvent(nid, worldGrid);
                    }
                }
            }
        }
        finally
        {
            _suppressRewindEvents = prevSuppress;
        }

        // Single clean stress solve + flush seam-joiner weld across the whole stamped structure
        _detachScratch.Clear();
        Core.RunStressSolve(_detachScratch, fullSolve: true);
        if (_detachScratch.Count > 0)
        {
            ProcessDetachEvents(_detachScratch);
        }
        SyncAllWallSeamJoiners();
        SyncAllStressVisuals();
        OccupancyDirty = true;
    }

    public void ClearAll(bool clearRubble = true)
    {
        EnsureInitialized();

        foreach (var kv in _staticVisuals)
        {
            if (GodotObject.IsInstanceValid(kv.Value.Body))
            {
                kv.Value.Body.QueueFree();
            }
        }
        _staticVisuals.Clear();
        _shatteredGlassNodeIds.Clear();

        for (int i = _activeIslands.Count - 1; i >= 0; i--)
        {
            if (GodotObject.IsInstanceValid(_activeIslands[i]))
            {
                _activeIslands[i].ForceCleanup();
            }
        }
        _activeIslands.Clear();

        Core.ClearAll();
        FracturePool.ClearAll(clearRubble);
        OccupancyDirty = true;
    }

    public void ClearTinyShards()
    {
        FracturePool?.ClearTinyShards();
    }

    public void ApplyQualityPreset(QualityPreset preset, bool governorThrottled)
    {
        FracturePool?.ApplyQualityPreset(preset, governorThrottled);
    }

    public void GetOccupancyGrid(byte[] dst, int sizeX, int sizeY, int sizeZ, Vector3 origin, float cellSize)
    {
        EnsureInitialized();
        Core.GetOccupancyGrid(dst, sizeX, sizeY, sizeZ, StructuralMeshFactory.ToNum(origin), cellSize);
    }

    public IEnumerable<int> GetAllActiveNodeIds()
    {
        EnsureInitialized();
        return Core.GetAllActiveNodeIds();
    }

    // -------------------------------------------------------------------------
    // Visual Assembly & Event Processing
    // -------------------------------------------------------------------------

    private void EnsureInitialized()
    {
        if (Core != null) return;
        _catalog = SandboxServices.Instance?.Catalog ?? SandboxDataCatalog.CreateDefaults();
        Core = new StressGraphCore(_catalog, StressGraphCore.DefaultGridSizeMeters);
        _meshFactory ??= new StructuralMeshFactory();
    }

    private void SpawnStaticPieceVisual(int nodeId)
    {
        if (!Core.TryGetNode(nodeId, out StructNode n)) return;

        var pieceSpec = _catalog.GetPiece(n.PieceId);
        var matSpec = _catalog.GetMaterial(n.MaterialId);
        var tmpl = _meshFactory.GetIntactTemplate(pieceSpec);

        Vector3 baseWorld = StructuralMeshFactory.ToGodot(n.Pos.ToWorldBase(Core.GridSizeMeters));
        float yawRad = StructuralMeshFactory.RotYToRadians(n.RotY);

        var body = new StaticBody3D
        {
            Name = $"Piece_{nodeId}_{n.PieceId}",
            CollisionLayer = StructuralLayers.StaticStructure,
            CollisionMask = 0,
            Transform = new Transform3D(Basis.FromEuler(new Vector3(0f, yawRad, 0f)), baseWorld)
        };
        body.AddToGroup("structural_static");
        body.SetMeta("node_id", nodeId);
        body.SetMeta("piece_id", n.PieceId);
        body.SetMeta("material_id", n.MaterialId);

        float initialDamage = ComputeVisualDamageRatio(in n);
        var mainMesh = new MeshInstance3D
        {
            Name = "MainMesh",
            Mesh = tmpl.MainMesh,
            Transform = tmpl.MainTransform,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        StructuralMeshFactory.ApplySurfaceMaterials(mainMesh, tmpl.MainSurfaceRoles, matSpec, isGlassPane: false);
        body.AddChild(mainMesh);
        StructuralMeshFactory.ApplyInstanceThermalStress(
            mainMesh, n.CharAmount, n.SootAmount, n.Wetness, n.LoadRatio, localTriplanar: false, damageRatio: initialDamage);

        var mainShape = new CollisionShape3D
        {
            Name = "MainShape",
            Shape = tmpl.CollisionShape,
            Transform = tmpl.ShapeTransform
        };
        body.AddChild(mainShape);

        MeshInstance3D? glassMesh = null;
        StaticBody3D? glassBody = null;

        bool pieceHasGlass = (n.HasGlassPane || tmpl.GlassPaneMesh != null) && tmpl.GlassPaneMesh != null;
        if (pieceHasGlass && n.GlassIntact)
        {
            glassMesh = new MeshInstance3D
            {
                Name = "GlassPane",
                Mesh = tmpl.GlassPaneMesh,
                Transform = tmpl.GlassTransform,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            StructuralMeshFactory.ApplySurfaceMaterials(glassMesh, null, matSpec, isGlassPane: true);
            body.AddChild(glassMesh);
            StructuralMeshFactory.ApplyInstanceThermalStress(glassMesh, 0f, n.SootAmount * 0.5f, n.Wetness, 0f);

            if (tmpl.GlassCollisionShape != null)
            {
                glassBody = new StaticBody3D
                {
                    Name = "GlassPaneBody",
                    CollisionLayer = StructuralLayers.StaticStructure,
                    CollisionMask = 0
                };
                glassBody.AddToGroup("structural_glass_pane");
                glassBody.SetMeta("node_id", nodeId);
                glassBody.SetMeta("is_glass_pane", true);

                var glassShape = new CollisionShape3D
                {
                    Name = "GlassShape",
                    Shape = tmpl.GlassCollisionShape,
                    Transform = tmpl.GlassShapeTransform
                };
                glassBody.AddChild(glassShape);
                body.AddChild(glassBody);
            }
        }

        _staticRoot.AddChild(body);
        body.ResetPhysicsInterpolation();

        _staticVisuals[nodeId] = new StaticPieceVisual
        {
            NodeId = nodeId,
            Pos = n.Pos,
            RotY = n.RotY,
            PieceId = n.PieceId,
            MaterialId = n.MaterialId,
            Body = body,
            MainMesh = mainMesh,
            MainShape = mainShape,
            GlassMesh = glassMesh,
            GlassBody = glassBody,
            CharAmount = n.CharAmount,
            SootAmount = n.SootAmount,
            Wetness = n.Wetness,
            DamageRatio = initialDamage,
            HasGlassPane = pieceHasGlass,
            GlassIntact = pieceHasGlass && n.GlassIntact,
            MainSurfaceRoles = tmpl.MainSurfaceRoles,
            BaseMeshTransform = tmpl.MainTransform,
            BaseGlassTransform = tmpl.GlassTransform
        };
    }

    private StaticPieceVisual? DestroyStaticPieceVisual(int nodeId)
    {
        if (!_staticVisuals.Remove(nodeId, out var vis))
            return null;

        if (GodotObject.IsInstanceValid(vis.Body))
        {
            vis.Body.QueueFree();
        }

        WakeSupportedNeighbors(StructuralMeshFactory.ToGodot(vis.Pos.ToWorldCenter(Core.GridSizeMeters)));
        return vis;
    }

    /// <summary>
    /// Gravity realism: when a static structure piece disappears (burned to ash, shattered, detached),
    /// anything that was resting on it — sleeping compound islands, sleeping Voronoi shards and
    /// collider-less static rubble such as window-frame bars or shingle chunks — must be woken / re-checked
    /// so it drops to the ground instead of hovering where the timber used to be.
    /// </summary>
    private void WakeSupportedNeighbors(Vector3 centerWorld)
    {
        float gridM = Mathf.Max(0.5f, Core.GridSizeMeters);
        float islandReach = Mathf.Max(4.5f, gridM * 3.0f);
        FracturePool?.WakeDebrisNear(centerWorld, Mathf.Max(2.8f, gridM * 1.9f));
        WakeIslandsNear(centerWorld, islandReach);
    }

    private void WakeIslandsNear(Vector3 centerWorld, float radius)
    {
        float reach = Mathf.Max(2.5f, radius);
        float reachSq = reach * reach;
        for (int i = 0; i < _activeIslands.Count; i++)
        {
            var island = _activeIslands[i];
            if (!GodotObject.IsInstanceValid(island) || island.Freeze || island.IsVoidParked) continue;
            if (island.GlobalPosition.DistanceSquaredTo(centerWorld) > reachSq) continue;
            island.Sleeping = false;
        }
    }

    private void ShatterWindowGlassVisual(int nodeId, Vector3 impactImpulse)
    {
        if (!_staticVisuals.TryGetValue(nodeId, out var vis) || !vis.GlassIntact)
            return;

        vis.GlassIntact = false;
        vis.AgeSinceGlassShatterSec = 0f;
        _shatteredGlassNodeIds.Add(nodeId);

        Transform3D worldXform = GodotObject.IsInstanceValid(vis.Body)
            ? vis.Body.GlobalTransform
            : new Transform3D(
                Basis.FromEuler(new Vector3(0f, StructuralMeshFactory.RotYToRadians(vis.RotY), 0f)),
                StructuralMeshFactory.ToGodot(vis.Pos.ToWorldBase(Core.GridSizeMeters)));

        if (vis.GlassMesh != null && GodotObject.IsInstanceValid(vis.GlassMesh))
        {
            vis.GlassMesh.Visible = false;
        }
        if (vis.SeamNeg?.GlassMesh != null && GodotObject.IsInstanceValid(vis.SeamNeg.GlassMesh))
        {
            vis.SeamNeg.GlassMesh.Visible = false;
        }
        if (vis.SeamPos?.GlassMesh != null && GodotObject.IsInstanceValid(vis.SeamPos.GlassMesh))
        {
            vis.SeamPos.GlassMesh.Visible = false;
        }
        if (vis.GlassBody != null && GodotObject.IsInstanceValid(vis.GlassBody))
        {
            vis.GlassBody.CollisionLayer = 0;
        }

        var glassMat = _catalog.GetMaterial("glass");
        var tmpl = _meshFactory.GetIntactTemplate(_catalog.GetPiece(vis.PieceId));
        FracturePool.SpawnGlassPaneFracture(glassMat, worldXform, impactImpulse, outSpawnedBodyIds: null, glassBounds: tmpl.GlassAabb);

        Vector3 centerWorld = StructuralMeshFactory.ToGodot(vis.Pos.ToWorldCenter(Core.GridSizeMeters));
        SandboxServices.Instance?.ElementalFire?.SpawnDustPlume(
            centerWorld,
            1.15f,
            0.28f,
            StructuralMeshFactory.GetMaterialDustTint(glassMat)
        );

        SandboxServices.Instance?.Audio?.PlayImpact(new ImpactAudioEvent(
            "glass",
            vis.Pos.ToWorldCenter(Core.GridSizeMeters),
            Mathf.Max(14f, impactImpulse.Length() * 3.0f),
            IsShatter: true
        ));
    }

    private void ProcessBreakEvents(List<StructuralBreakEvent> breaks)
    {
        // Cap per-batch dust plume calls cleanly so massive blast waves inject crisp localized
        // mineral dust without creating an opaque smog wall over shattered triangular rebar debris.
        int dustStride = Math.Max(1, breaks.Count / 4);
        for (int i = 0; i < breaks.Count; i++)
        {
            var evt = breaks[i];
            var vis = DestroyStaticPieceVisual(evt.NodeId);
            float charAmt = vis?.CharAmount ?? 0f;
            float sootAmt = vis?.SootAmount ?? 0f;
            float wetness = vis?.Wetness ?? 0f;
            bool glassIntact = vis?.GlassIntact ?? false;

            bool emitDust = (i % dustStride) == 0;
            float dustBoost = breaks.Count >= 6 ? 1.15f : 0.95f;
            RecordSupportVoid(StructuralMeshFactory.ToGodot(evt.GridPos.ToWorldCenter(Core.GridSizeMeters)));
            ShatterBreakEvent(evt, charAmt, sootAmt, wetness, glassIntact, emitDust, dustBoost);
        }

        for (int i = 0; i < breaks.Count; i++)
        {
            SyncWallSeamJoinersAround(breaks[i].GridPos);
        }
    }

    private void ShatterBreakEvent(
        StructuralBreakEvent evt,
        float charAmount,
        float sootAmount,
        float wetness,
        bool glassIntact,
        bool emitDustPlume = true,
        float dustBoost = 1.0f)
    {
        var pieceSpec = _catalog.GetPiece(evt.PieceId);
        var matSpec = _catalog.GetMaterial(evt.MaterialId);
        var intactTmpl = _meshFactory.GetIntactTemplate(pieceSpec);

        Vector3 baseWorld = StructuralMeshFactory.ToGodot(evt.GridPos.ToWorldBase(Core.GridSizeMeters));
        Basis rotBasis = Basis.FromEuler(new Vector3(0f, StructuralMeshFactory.RotYToRadians(evt.RotY), 0f));
        Transform3D pieceXform = new(rotBasis, baseWorld);
        Vector3 breakImp = StructuralMeshFactory.ToGodot(evt.BreakImpulse);

        _spawnedShardIdsScratch.Clear();
        FracturePool.SpawnPieceFracture(
            pieceSpec,
            matSpec,
            pieceXform,
            Vector3.Zero,
            Vector3.Zero,
            breakImp,
            charAmount,
            sootAmount,
            wetness,
            _spawnedShardIdsScratch
        );

        if ((pieceSpec.HasGlassPane || intactTmpl.GlassPaneMesh != null) && glassIntact)
        {
            FracturePool.SpawnGlassPaneFracture(
                _catalog.GetMaterial("glass"),
                pieceXform,
                breakImp * 1.2f,
                _spawnedShardIdsScratch,
                intactTmpl.GlassAabb
            );
        }

        RecordPieceFracturedEvent(evt, _spawnedShardIdsScratch);

        Vector3 centerWorld = StructuralMeshFactory.ToGodot(evt.GridPos.ToWorldCenter(Core.GridSizeMeters));
        if (emitDustPlume && SandboxServices.Instance?.ElementalFire is { } fire)
        {
            float matScale = StructuralMeshFactory.GetMaterialDustIntensityScale(matSpec);
            float dustIntensity = Mathf.Clamp(0.55f * matScale * dustBoost, 0.20f, 1.05f);
            float dustRadius = Mathf.Clamp(1.55f * (dustBoost > 1.05f ? 1.30f : 1.0f), 1.3f, 2.6f);
            fire.SpawnDustPlume(
                centerWorld,
                dustRadius,
                dustIntensity,
                StructuralMeshFactory.GetMaterialDustTint(matSpec)
            );
        }

        float energy = Mathf.Clamp(matSpec.FractureEnergyThreshold * 0.75f + breakImp.Length() * 3.5f, 16f, 140f);
        SandboxServices.Instance?.Audio?.PlayImpact(new ImpactAudioEvent(
            matSpec.AudioBankId,
            evt.GridPos.ToWorldCenter(Core.GridSizeMeters),
            energy,
            IsShatter: true
        ));
    }

    private void RecordSupportVoid(Vector3 worldPos)
    {
        if (_recentSupportVoids.Count >= 32)
            _recentSupportVoids.RemoveAt(0);
        _recentSupportVoids.Add((worldPos, 0f));
    }

    private Vector3? FindNearestSupportVoid(Vector3 islandCom)
    {
        Vector3 accum = Vector3.Zero;
        float weightSum = 0f;
        const float maxDistSq = 18.0f * 18.0f;

        for (int i = 0; i < _recentSupportVoids.Count; i++)
        {
            var entry = _recentSupportVoids[i];
            if (entry.AgeSec > 2.2f) continue;
            Vector3 d = entry.Pos - islandCom;
            float horizDistSq = d.X * d.X + d.Z * d.Z;
            if (horizDistSq > maxDistSq || horizDistSq < 0.04f) continue;

            float w = 1.0f / (1.0f + horizDistSq * 0.08f + entry.AgeSec * 0.8f);
            accum += entry.Pos * w;
            weightSum += w;
        }

        return weightSum > 0.001f ? accum / weightSum : null;
    }

    private void ProcessDetachEvents(List<IslandDetachEvent> detaches)
    {
        for (int i = 0; i < detaches.Count; i++)
        {
            var evt = detaches[i];
            int count = evt.NodeIds.Length;
            if (count == 0) continue;

            var initArr = new IslandPieceInit[count];
            Vector3 comSum = Vector3.Zero;
            for (int k = 0; k < count; k++)
            {
                int nid = evt.NodeIds[k];
                var vis = DestroyStaticPieceVisual(nid);
                var pieceSpec = _catalog.GetPiece(evt.PieceIds[k]);
                var tmpl = _meshFactory.GetIntactTemplate(pieceSpec);
                comSum += StructuralMeshFactory.ToGodot(evt.Positions[k].ToWorldCenter(Core.GridSizeMeters));

                initArr[k] = new IslandPieceInit
                {
                    GridPos = evt.Positions[k],
                    RotY = evt.Rotations[k],
                    PieceId = evt.PieceIds[k],
                    MaterialId = evt.MaterialIds[k],
                    CharAmount = vis?.CharAmount ?? 0f,
                    SootAmount = vis?.SootAmount ?? 0f,
                    Wetness = vis?.Wetness ?? 0f,
                    GlassIntact = vis != null ? vis.GlassIntact : (pieceSpec.HasGlassPane || tmpl.GlassPaneMesh != null)
                };
            }

            Vector3 islandCom = comSum / count;
            Vector3? supportVoid = FindNearestSupportVoid(islandCom);
            SpawnCompoundIsland(initArr, StructuralMeshFactory.ToGodot(evt.InitialImpulse), supportVoid);

            for (int k = 0; k < count; k++)
            {
                SyncWallSeamJoinersAround(evt.Positions[k]);
            }
        }
    }

    private void SpawnCompoundIsland(
        ReadOnlySpan<IslandPieceInit> pieces,
        Vector3 initialImpulse,
        Vector3? supportVoidWorldPos = null)
    {
        if (pieces.Length == 0) return;

        int islandId = _nextIslandBodyId++;
        var island = new CompoundIslandBody();
        _islandsRoot.AddChild(island);
        island.Initialize(
            islandId,
            pieces,
            initialImpulse,
            Core.GridSizeMeters,
            _catalog,
            _meshFactory,
            FracturePool,
            supportVoidWorldPos
        );
        island.SpawnSplitSubIsland = HandleSpawnSplitSubIsland;
        island.IslandDisposed += OnIslandDisposed;
        _activeIslands.Add(island);

        RecordIslandDetachedEvent(islandId, pieces);
    }

    private CompoundIslandBody? HandleSpawnSplitSubIsland(
        CompoundIslandBody parent,
        List<SplitPieceTransfer> transfers,
        Transform3D worldTransform,
        Vector3 linearVel,
        Vector3 angularVel)
    {
        if (transfers.Count == 0 || _activeIslands.Count >= MaxActiveIslands)
            return null;

        Vector3 subComSum = Vector3.Zero;
        float subMass = 0f;
        for (int i = 0; i < transfers.Count; i++)
        {
            subComSum += transfers[i].ParentLocalCenterOffset * transfers[i].MassKg;
            subMass += transfers[i].MassKg;
        }
        Vector3 parentLocalSubCom = subMass > 0.01f ? subComSum / subMass : Vector3.Zero;

        int childId = _nextIslandBodyId++;
        var child = new CompoundIslandBody();
        _islandsRoot.AddChild(child);
        child.InitializeFromSplit(
            childId,
            parent.SplitDepth + 1,
            transfers,
            worldTransform,
            parentLocalSubCom,
            linearVel,
            angularVel,
            _catalog,
            _meshFactory,
            FracturePool
        );
        child.SpawnSplitSubIsland = HandleSpawnSplitSubIsland;
        child.IslandDisposed += OnIslandDisposed;
        _activeIslands.Add(child);

        // Record empty-piece IslandDetached event so Time Rewind hides the split child cleanly
        // while the parent island re-enables its original constituent pieces at the exact same timestamp!
        RecordIslandDetachedEvent(childId, ReadOnlySpan<IslandPieceInit>.Empty);
        return child;
    }

    private void OnIslandDisposed(CompoundIslandBody island)
    {
        island.IslandDisposed -= OnIslandDisposed;
        island.SpawnSplitSubIsland = null;
        _activeIslands.Remove(island);
    }

    // -------------------------------------------------------------------------
    // Automatic Flush Wall-to-Pillar / Corner Seam-Joiners & Roof Slab Trim
    // -------------------------------------------------------------------------

    private static bool IsWallLikePiece(string pieceId) =>
        pieceId is "wall" or "window_wall" or "curtain_wall" or "door_wall";

    private static bool IsVerticalSupportPiece(string pieceId) =>
        pieceId is "wall" or "window_wall" or "curtain_wall" or "door_wall" or "pillar" or "truss_span" or "support_brace";

    private void SyncAllWallSeamJoiners()
    {
        foreach (var kv in _staticVisuals)
        {
            var vis = kv.Value;
            if (IsWallLikePiece(vis.PieceId))
            {
                SyncWallSeamJoinersForVisual(vis);
            }
            else if (vis.PieceId.Equals("floor_slab", StringComparison.OrdinalIgnoreCase))
            {
                SyncFloorSlabPerimeterTrimForVisual(vis);
            }
            else if (vis.PieceId.Equals("sloped_roof", StringComparison.OrdinalIgnoreCase))
            {
                SyncSlopedRoofPairSpanForVisual(vis);
            }
        }
    }

    private void SyncWallSeamJoinersAround(GridPos center)
    {
        SyncArchitecturalSeamAt(center);
        SyncArchitecturalSeamAt(new GridPos(center.X + 1, center.Y, center.Z));
        SyncArchitecturalSeamAt(new GridPos(center.X - 1, center.Y, center.Z));
        SyncArchitecturalSeamAt(new GridPos(center.X, center.Y, center.Z + 1));
        SyncArchitecturalSeamAt(new GridPos(center.X, center.Y, center.Z - 1));
        // Opposing sloped_roof rows sit 2 cells apart across the empty attic cell
        SyncSlopedRoofPairSpanAt(new GridPos(center.X + 2, center.Y, center.Z));
        SyncSlopedRoofPairSpanAt(new GridPos(center.X - 2, center.Y, center.Z));
        SyncSlopedRoofPairSpanAt(new GridPos(center.X, center.Y, center.Z + 2));
        SyncSlopedRoofPairSpanAt(new GridPos(center.X, center.Y, center.Z - 2));
        // Vertical neighbors affect roof/floor slab perimeter trimming and parapet eligibility
        SyncFloorSlabPerimeterTrimAt(new GridPos(center.X, center.Y + 1, center.Z));
        if (center.Y > 0)
        {
            SyncFloorSlabPerimeterTrimAt(new GridPos(center.X, center.Y - 1, center.Z));
        }
    }

    private void SyncArchitecturalSeamAt(GridPos pos)
    {
        if (!Core.TryGetNodeAt(pos, out int nid)) return;
        if (!_staticVisuals.TryGetValue(nid, out var vis)) return;
        if (IsWallLikePiece(vis.PieceId))
        {
            SyncWallSeamJoinersForVisual(vis);
        }
        else if (vis.PieceId.Equals("floor_slab", StringComparison.OrdinalIgnoreCase))
        {
            SyncFloorSlabPerimeterTrimForVisual(vis);
        }
        else if (vis.PieceId.Equals("sloped_roof", StringComparison.OrdinalIgnoreCase))
        {
            SyncSlopedRoofPairSpanForVisual(vis);
        }
    }

    private void SyncSlopedRoofPairSpanAt(GridPos pos)
    {
        if (!Core.TryGetNodeAt(pos, out int nid)) return;
        if (!_staticVisuals.TryGetValue(nid, out var vis)) return;
        if (vis.PieceId.Equals("sloped_roof", StringComparison.OrdinalIgnoreCase))
        {
            SyncSlopedRoofPairSpanForVisual(vis);
        }
    }

    private bool HasSlopedRoofAt(GridPos pos)
    {
        if (!Core.TryGetNodeAt(pos, out int nid) || !Core.TryGetNode(nid, out StructNode n))
            return false;
        return n.PieceId.Equals("sloped_roof", StringComparison.OrdinalIgnoreCase);
    }

    private void SyncSlopedRoofPairSpanForVisual(StaticPieceVisual vis)
    {
        if (!GodotObject.IsInstanceValid(vis.Body) || !GodotObject.IsInstanceValid(vis.MainMesh))
            return;

        // Detect opposing sloped_roof 2 cells behind across an empty center attic cell!
        GridPos localBack = BlueprintIO.RotateGridOffset(new GridPos(0, 0, -1), vis.RotY);
        GridPos atticPos = vis.Pos + localBack;
        GridPos oppositePos = atticPos + localBack;

        bool isSpannedPair = false;
        if (!Core.TryGetNodeAt(atticPos, out _)
            && Core.TryGetNodeAt(oppositePos, out int oppId)
            && Core.TryGetNode(oppId, out StructNode opp)
            && opp.PieceId.Equals("sloped_roof", StringComparison.OrdinalIgnoreCase)
            && (((opp.RotY + 2) & 3) == (vis.RotY & 3)))
        {
            isSpannedPair = true;
        }

        int targetKey = 0;
        bool trimNegX = false;
        bool trimPosX = false;
        if (isSpannedPair)
        {
            GridPos localNegX = BlueprintIO.RotateGridOffset(new GridPos(-1, 0, 0), vis.RotY);
            GridPos localPosX = BlueprintIO.RotateGridOffset(new GridPos(+1, 0, 0), vis.RotY);
            trimNegX = !HasSlopedRoofAt(vis.Pos + localNegX);
            trimPosX = !HasSlopedRoofAt(vis.Pos + localPosX);
            targetKey = 0x100 | (trimNegX ? 1 : 0) | (trimPosX ? 2 : 0);
        }

        if (vis.CachedSlabTrimKey == targetKey)
            return;

        vis.CachedSlabTrimKey = targetKey;
        var matSpec = _catalog.GetMaterial(vis.MaterialId);
        float stressRatio = 0f;
        if (Core.TryGetNode(vis.NodeId, out var node))
        {
            stressRatio = node.LoadRatio;
            vis.DamageRatio = ComputeVisualDamageRatio(in node);
        }

        if (targetKey == 0)
        {
            var intactTmpl = _meshFactory.GetIntactTemplate(_catalog.GetPiece(vis.PieceId));
            vis.MainMesh.Mesh = intactTmpl.MainMesh;
            vis.MainMesh.Transform = intactTmpl.MainTransform;
            vis.MainSurfaceRoles = intactTmpl.MainSurfaceRoles;
            if (GodotObject.IsInstanceValid(vis.MainShape))
            {
                vis.MainShape.Shape = intactTmpl.CollisionShape;
                vis.MainShape.Transform = intactTmpl.ShapeTransform;
            }
        }
        else
        {
            var spanned = _meshFactory.GetSpannedSlopedRoofTemplate(trimNegX, trimPosX);
            vis.MainMesh.Mesh = spanned.MainMesh;
            vis.MainMesh.Transform = Transform3D.Identity;
            vis.MainSurfaceRoles = spanned.SurfaceRoles;
            if (GodotObject.IsInstanceValid(vis.MainShape))
            {
                vis.MainShape.Shape = spanned.CollisionShape;
                vis.MainShape.Transform = spanned.ShapeTransform;
            }
        }

        StructuralMeshFactory.ApplySurfaceMaterials(vis.MainMesh, vis.MainSurfaceRoles, matSpec, isGlassPane: false);
        ApplyThermalStressToVisual(vis, stressRatio);
    }

    private void SyncFloorSlabPerimeterTrimAt(GridPos pos)
    {
        if (!Core.TryGetNodeAt(pos, out int nid)) return;
        if (!_staticVisuals.TryGetValue(nid, out var vis)) return;
        if (vis.PieceId.Equals("floor_slab", StringComparison.OrdinalIgnoreCase))
        {
            SyncFloorSlabPerimeterTrimForVisual(vis);
        }
    }

    private bool HasVerticalSupportAt(GridPos pos)
    {
        if (pos.Y < 0) return false;
        if (!Core.TryGetNodeAt(pos, out int nid) || !Core.TryGetNode(nid, out StructNode n))
            return false;
        return IsVerticalSupportPiece(n.PieceId);
    }

    private void SyncFloorSlabPerimeterTrimForVisual(StaticPieceVisual vis)
    {
        if (!GodotObject.IsInstanceValid(vis.Body) || !GodotObject.IsInstanceValid(vis.MainMesh))
            return;

        // Keep glass skylights untouched (and keep free-floating balconies with no wall/pillar beneath untouched)
        int trimMask = 0;
        bool addParapet = false;

        if (!vis.MaterialId.Equals("glass", StringComparison.OrdinalIgnoreCase)
            && HasVerticalSupportAt(new GridPos(vis.Pos.X, vis.Pos.Y - 1, vis.Pos.Z)))
        {
            // Check each of the 4 slab-local cardinal edges via BlueprintIO.RotateGridOffset (100% rotY-safe!)
            GridPos negXNb = vis.Pos + BlueprintIO.RotateGridOffset(new GridPos(-1, 0, 0), vis.RotY);
            GridPos posXNb = vis.Pos + BlueprintIO.RotateGridOffset(new GridPos(+1, 0, 0), vis.RotY);
            GridPos negZNb = vis.Pos + BlueprintIO.RotateGridOffset(new GridPos(0, 0, -1), vis.RotY);
            GridPos posZNb = vis.Pos + BlueprintIO.RotateGridOffset(new GridPos(0, 0, +1), vis.RotY);

            if (!Core.TryGetNodeAt(negXNb, out _)) trimMask |= 1;
            if (!Core.TryGetNodeAt(posXNb, out _)) trimMask |= 2;
            if (!Core.TryGetNodeAt(negZNb, out _)) trimMask |= 4;
            if (!Core.TryGetNodeAt(posZNb, out _)) trimMask |= 8;

            // Add raised 0.14m cast-concrete roof parapet coping ONLY on exposed rooftops (no wall/pillar above)
            addParapet = !HasVerticalSupportAt(new GridPos(vis.Pos.X, vis.Pos.Y + 1, vis.Pos.Z));
        }

        int targetKey = trimMask == 0 ? 0 : ((trimMask << 1) | (addParapet ? 1 : 0));
        if (vis.CachedSlabTrimKey == targetKey)
            return;

        vis.CachedSlabTrimKey = targetKey;
        var matSpec = _catalog.GetMaterial(vis.MaterialId);
        float stressRatio = Core.TryGetNode(vis.NodeId, out var node) ? node.LoadRatio : 0f;

        if (targetKey == 0)
        {
            var intactTmpl = _meshFactory.GetIntactTemplate(_catalog.GetPiece(vis.PieceId));
            vis.MainMesh.Mesh = intactTmpl.MainMesh;
            vis.MainMesh.Transform = intactTmpl.MainTransform;
            vis.MainSurfaceRoles = intactTmpl.MainSurfaceRoles;
            if (GodotObject.IsInstanceValid(vis.MainShape))
            {
                vis.MainShape.Shape = intactTmpl.CollisionShape;
                vis.MainShape.Transform = intactTmpl.ShapeTransform;
            }
        }
        else
        {
            var trimmed = _meshFactory.GetTrimmedFloorSlabTemplate(trimMask, addParapet);
            vis.MainMesh.Mesh = trimmed.MainMesh;
            vis.MainMesh.Transform = Transform3D.Identity;
            vis.MainSurfaceRoles = trimmed.SurfaceRoles;
            if (GodotObject.IsInstanceValid(vis.MainShape))
            {
                vis.MainShape.Shape = trimmed.CollisionShape;
                vis.MainShape.Transform = trimmed.ShapeTransform;
            }
        }

        StructuralMeshFactory.ApplySurfaceMaterials(vis.MainMesh, vis.MainSurfaceRoles, matSpec, isGlassPane: false);
        ApplyThermalStressToVisual(vis, stressRatio);
    }

    private void SyncWallSeamJoinersForVisual(StaticPieceVisual vis)
    {
        if (!GodotObject.IsInstanceValid(vis.Body)) return;
        SyncSingleSeamWing(vis, ref vis.SeamNeg, positiveX: false);
        SyncSingleSeamWing(vis, ref vis.SeamPos, positiveX: true);
    }

    private bool ResolveSeamJoinSpec(StaticPieceVisual wallVis, bool positiveX, out SeamJoinKind kind, out bool toPerpWall)
    {
        kind = SeamJoinKind.None;
        toPerpWall = false;
        if (!IsWallLikePiece(wallVis.PieceId)) return false;

        GridPos step = BlueprintIO.RotateGridOffset(new GridPos(positiveX ? 1 : -1, 0, 0), wallVis.RotY);
        GridPos nbPos = wallVis.Pos + step;
        if (!Core.TryGetNodeAt(nbPos, out int nbId) || !Core.TryGetNode(nbId, out StructNode nb))
            return false;

        if (nb.PieceId is "pillar" or "truss_span")
        {
            toPerpWall = false;
            kind = wallVis.PieceId.Equals("curtain_wall", StringComparison.OrdinalIgnoreCase)
                ? SeamJoinKind.CurtainWall
                : SeamJoinKind.SolidWall;
            return true;
        }

        if (IsWallLikePiece(nb.PieceId) && ((nb.RotY & 1) != (wallVis.RotY & 1)))
        {
            toPerpWall = true;
            kind = wallVis.PieceId.Equals("curtain_wall", StringComparison.OrdinalIgnoreCase)
                ? SeamJoinKind.CurtainWall
                : SeamJoinKind.SolidWall;
            return true;
        }

        return false;
    }

    private void SyncSingleSeamWing(StaticPieceVisual vis, ref SeamWingVisual? wing, bool positiveX)
    {
        bool needsWing = ResolveSeamJoinSpec(vis, positiveX, out SeamJoinKind kind, out bool toPerp);
        int targetKey = needsWing ? (((int)kind << 2) | (positiveX ? 2 : 0) | (toPerp ? 1 : 0)) : 0;

        if (wing != null && wing.CachedKey == targetKey)
            return;

        if (wing != null)
        {
            if (wing.MainMesh != null && GodotObject.IsInstanceValid(wing.MainMesh)) wing.MainMesh.QueueFree();
            if (wing.GlassMesh != null && GodotObject.IsInstanceValid(wing.GlassMesh)) wing.GlassMesh.QueueFree();
            if (wing.ShapeNode != null && GodotObject.IsInstanceValid(wing.ShapeNode)) wing.ShapeNode.QueueFree();
            wing = null;
        }

        if (targetKey == 0) return;

        var tmpl = _meshFactory.GetSeamJoinerTemplate(kind, positiveX, toPerp);
        var matSpec = _catalog.GetMaterial(vis.MaterialId);
        float stressRatio = 0f;
        if (Core.TryGetNode(vis.NodeId, out var node))
        {
            stressRatio = node.LoadRatio;
            vis.DamageRatio = ComputeVisualDamageRatio(in node);
        }
        string suffix = positiveX ? "Pos" : "Neg";

        var mainMesh = new MeshInstance3D
        {
            Name = $"SeamWing_{suffix}",
            Mesh = tmpl.MainMesh,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        StructuralMeshFactory.ApplySurfaceMaterials(mainMesh, tmpl.SurfaceRoles, matSpec, isGlassPane: false);
        vis.Body.AddChild(mainMesh);
        mainMesh.ResetPhysicsInterpolation();
        StructuralMeshFactory.ApplyInstanceThermalStress(
            mainMesh, vis.CharAmount, vis.SootAmount, vis.Wetness, stressRatio, localTriplanar: false, damageRatio: vis.DamageRatio);

        MeshInstance3D? glassMesh = null;
        if (tmpl.GlassPaneMesh != null)
        {
            glassMesh = new MeshInstance3D
            {
                Name = $"SeamGlass_{suffix}",
                Mesh = tmpl.GlassPaneMesh,
                Visible = vis.GlassIntact,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            StructuralMeshFactory.ApplySurfaceMaterials(glassMesh, null, matSpec, isGlassPane: true);
            vis.Body.AddChild(glassMesh);
            glassMesh.ResetPhysicsInterpolation();
            StructuralMeshFactory.ApplyInstanceThermalStress(glassMesh, 0f, vis.SootAmount * 0.5f, vis.Wetness, 0f);
        }

        var shapeNode = new CollisionShape3D
        {
            Name = $"SeamShape_{suffix}",
            Shape = tmpl.CollisionShape,
            Transform = tmpl.ShapeTransform
        };
        vis.Body.AddChild(shapeNode);

        wing = new SeamWingVisual
        {
            CachedKey = targetKey,
            MainMesh = mainMesh,
            SurfaceRoles = tmpl.SurfaceRoles,
            GlassMesh = glassMesh,
            ShapeNode = shapeNode
        };
    }

    private static float ComputeVisualDamageRatio(in StructNode n)
    {
        float hpDamage = n.MaxHp > 0.01f ? Mathf.Clamp(1.0f - n.Hp / n.MaxHp, 0f, 1f) : 0f;
        float fireWeaken = Mathf.Clamp((1.0f - n.EdgeIntegrity) * 0.85f, 0f, 1f);
        float stressPreCrack = n.LoadRatio > 0.65f
            ? Mathf.Clamp((n.LoadRatio - 0.65f) / 0.35f, 0f, 1f) * 0.78f
            : 0f;
        return Mathf.Clamp(Mathf.Max(hpDamage, Mathf.Max(fireWeaken, stressPreCrack)), 0f, 1f);
    }

    private static void ApplyThermalStressToVisual(StaticPieceVisual vis, float stressRatio)
    {
        if (GodotObject.IsInstanceValid(vis.MainMesh))
        {
            StructuralMeshFactory.ApplyInstanceThermalStress(
                vis.MainMesh, vis.CharAmount, vis.SootAmount, vis.Wetness, stressRatio, localTriplanar: false, damageRatio: vis.DamageRatio);
        }
        if (vis.GlassMesh != null && GodotObject.IsInstanceValid(vis.GlassMesh))
        {
            StructuralMeshFactory.ApplyInstanceThermalStress(
                vis.GlassMesh, 0f, vis.SootAmount * 0.5f, vis.Wetness, 0f);
        }

        ApplyThermalStressToSeamWing(vis.SeamNeg, vis, stressRatio);
        ApplyThermalStressToSeamWing(vis.SeamPos, vis, stressRatio);
    }

    private static void ApplyThermalStressToSeamWing(SeamWingVisual? wing, StaticPieceVisual vis, float stressRatio)
    {
        if (wing == null) return;
        if (wing.MainMesh != null && GodotObject.IsInstanceValid(wing.MainMesh))
        {
            StructuralMeshFactory.ApplyInstanceThermalStress(
                wing.MainMesh, vis.CharAmount, vis.SootAmount, vis.Wetness, stressRatio, localTriplanar: false, damageRatio: vis.DamageRatio);
        }
        if (wing.GlassMesh != null && GodotObject.IsInstanceValid(wing.GlassMesh))
        {
            StructuralMeshFactory.ApplyInstanceThermalStress(
                wing.GlassMesh, 0f, vis.SootAmount * 0.5f, vis.Wetness, 0f);
        }
    }

    private static void RefreshSeamWingMaterials(SeamWingVisual? wing, MaterialSpec spec)
    {
        if (wing == null) return;
        if (wing.MainMesh != null && GodotObject.IsInstanceValid(wing.MainMesh))
        {
            StructuralMeshFactory.ApplySurfaceMaterials(wing.MainMesh, wing.SurfaceRoles, spec, isGlassPane: false);
        }
        if (wing.GlassMesh != null && GodotObject.IsInstanceValid(wing.GlassMesh))
        {
            StructuralMeshFactory.ApplySurfaceMaterials(wing.GlassMesh, null, spec, isGlassPane: true);
        }
    }

    private void SetVisualStressAndDamage(StaticPieceVisual vis, float stressRatio, float damageRatio)
    {
        float clampedStress = Mathf.Clamp(stressRatio, 0f, 1.5f);
        float clampedDamage = Mathf.Clamp(damageRatio, 0f, 1f);
        if (GodotObject.IsInstanceValid(vis.MainMesh))
        {
            vis.MainMesh.SetInstanceShaderParameter("u_stress_ratio", clampedStress);
            vis.MainMesh.SetInstanceShaderParameter("u_damage_ratio", clampedDamage);
        }
        if (vis.SeamNeg?.MainMesh != null && GodotObject.IsInstanceValid(vis.SeamNeg.MainMesh))
        {
            vis.SeamNeg.MainMesh.SetInstanceShaderParameter("u_stress_ratio", clampedStress);
            vis.SeamNeg.MainMesh.SetInstanceShaderParameter("u_damage_ratio", clampedDamage);
        }
        if (vis.SeamPos?.MainMesh != null && GodotObject.IsInstanceValid(vis.SeamPos.MainMesh))
        {
            vis.SeamPos.MainMesh.SetInstanceShaderParameter("u_stress_ratio", clampedStress);
            vis.SeamPos.MainMesh.SetInstanceShaderParameter("u_damage_ratio", clampedDamage);
        }

        // Subtle pre-collapse structural groan/sag strictly above LoadRatio 0.88 (zero sag on intact blueprints!)
        if (stressRatio > 0.88f && GodotObject.IsInstanceValid(vis.MainMesh) && GodotObject.IsInstanceValid(vis.Body))
        {
            float overload = Mathf.Clamp((stressRatio - 0.88f) / 0.42f, 0f, 1f);
            float sagY = -0.075f * overload * overload;
            float tiltRad = Mathf.DegToRad(2.8f) * overload;

            Vector3 pieceWorld = vis.Body.GlobalPosition + Vector3.Up;
            Vector3? voidPos = FindNearestSupportVoid(pieceWorld);
            Vector3 localLeanDir;
            if (voidPos.HasValue)
            {
                Vector3 toVoid = new(voidPos.Value.X - pieceWorld.X, 0f, voidPos.Value.Z - pieceWorld.Z);
                Vector3 worldDir = toVoid.LengthSquared() > 0.04f ? toVoid.Normalized() : Vector3.Right;
                localLeanDir = (vis.Body.GlobalTransform.Basis.Inverse() * worldDir).Normalized();
            }
            else
            {
                float hashAng = (vis.NodeId * 1.61803f) % Mathf.Tau;
                localLeanDir = new Vector3(Mathf.Cos(hashAng), 0f, Mathf.Sin(hashAng));
            }

            Vector3 tiltAxis = Vector3.Up.Cross(localLeanDir);
            Basis tiltBasis = tiltAxis.LengthSquared() > 0.001f
                ? new Basis(tiltAxis.Normalized(), tiltRad)
                : Basis.Identity;
            Transform3D sagXform = new(tiltBasis, new Vector3(0f, sagY, 0f));

            vis.MainMesh.Transform = sagXform * vis.BaseMeshTransform;
            if (vis.GlassMesh != null && GodotObject.IsInstanceValid(vis.GlassMesh))
            {
                vis.GlassMesh.Transform = sagXform * vis.BaseGlassTransform;
            }
            vis.IsSagging = true;
        }
        else if (vis.IsSagging)
        {
            if (GodotObject.IsInstanceValid(vis.MainMesh))
                vis.MainMesh.Transform = vis.BaseMeshTransform;
            if (vis.GlassMesh != null && GodotObject.IsInstanceValid(vis.GlassMesh))
                vis.GlassMesh.Transform = vis.BaseGlassTransform;
            vis.IsSagging = false;
        }
    }

    private void SyncLastSolvedStressVisuals()
    {
        var solved = Core.LastSolvedNodeIds;
        for (int i = 0; i < solved.Length; i++)
        {
            int nid = solved[i];
            if (_staticVisuals.TryGetValue(nid, out var vis) && Core.TryGetNode(nid, out var node))
            {
                vis.DamageRatio = ComputeVisualDamageRatio(in node);
                SetVisualStressAndDamage(vis, node.LoadRatio, vis.DamageRatio);
            }
        }
    }

    private void SyncAllStressVisuals()
    {
        foreach (var kv in _staticVisuals)
        {
            var vis = kv.Value;
            if (Core.TryGetNode(kv.Key, out var n))
            {
                vis.DamageRatio = ComputeVisualDamageRatio(in n);
                SetVisualStressAndDamage(vis, n.LoadRatio, vis.DamageRatio);
            }
            else
            {
                vis.DamageRatio = 0f;
                SetVisualStressAndDamage(vis, 0f, 0f);
            }
        }
    }

    private void FindNearbyStaticNodes(Vector3 worldPos, float maxRadius, List<int> dst)
    {
        dst.Clear();
        float rSq = maxRadius * maxRadius;
        GridPos center = GridPos.FromWorld(StructuralMeshFactory.ToNum(worldPos), Core.GridSizeMeters);
        int cellRad = Math.Max(1, (int)MathF.Ceiling(maxRadius / Core.GridSizeMeters));

        for (int dy = -cellRad; dy <= cellRad; dy++)
        {
            int y = center.Y + dy;
            if (y < 0) continue;
            for (int dz = -cellRad; dz <= cellRad; dz++)
            {
                for (int dx = -cellRad; dx <= cellRad; dx++)
                {
                    var gp = new GridPos(center.X + dx, y, center.Z + dz);
                    if (Core.TryGetNodeAt(gp, out int nid))
                    {
                        Vector3 pCenter = StructuralMeshFactory.ToGodot(gp.ToWorldCenter(Core.GridSizeMeters));
                        if (pCenter.DistanceSquaredTo(worldPos) <= rSq)
                        {
                            dst.Add(nid);
                        }
                    }
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // TimeRewind Discrete Event Recording (Matches TimeRewindEngine JSON Schema)
    // -------------------------------------------------------------------------

    private void RecordPiecePlacedEvent(int nodeId, GridPos pos)
    {
        if (_suppressRewindEvents) return;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind == null || rewind.IsRewinding) return;

        string json = $"{{\"pos\":[{pos.X},{pos.Y},{pos.Z}]}}";
        rewind.RecordDiscreteEvent(RewindEventKind.PiecePlaced, nodeId, json);
    }

    private void RecordPieceRemovedEvent(in StructNode n)
    {
        if (_suppressRewindEvents) return;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind == null || rewind.IsRewinding) return;

        string json = JsonSerializer.Serialize(new
        {
            pos = new[] { n.Pos.X, n.Pos.Y, n.Pos.Z },
            rot_y = n.RotY,
            piece_id = n.PieceId,
            material_id = n.MaterialId
        });
        rewind.RecordDiscreteEvent(RewindEventKind.PieceRemoved, n.Id, json);
    }

    private void RecordPieceFracturedEvent(in StructuralBreakEvent evt, List<int> shardBodyIds)
    {
        if (_suppressRewindEvents) return;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind == null || rewind.IsRewinding) return;

        string json = JsonSerializer.Serialize(new
        {
            node_id = evt.NodeId,
            x = evt.GridPos.X,
            y = evt.GridPos.Y,
            z = evt.GridPos.Z,
            pos = new[] { evt.GridPos.X, evt.GridPos.Y, evt.GridPos.Z },
            rot_y = evt.RotY,
            piece_id = evt.PieceId,
            material_id = evt.MaterialId,
            shard_body_ids = shardBodyIds
        });
        rewind.RecordDiscreteEvent(RewindEventKind.PieceFractured, evt.NodeId, json);
    }

    private void RecordIslandDetachedEvent(int islandBodyId, ReadOnlySpan<IslandPieceInit> pieces)
    {
        if (_suppressRewindEvents) return;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind == null || rewind.IsRewinding) return;

        var pieceList = new object[pieces.Length];
        for (int i = 0; i < pieces.Length; i++)
        {
            var p = pieces[i];
            pieceList[i] = new
            {
                x = p.GridPos.X,
                y = p.GridPos.Y,
                z = p.GridPos.Z,
                pos = new[] { p.GridPos.X, p.GridPos.Y, p.GridPos.Z },
                rot_y = p.RotY,
                piece_id = p.PieceId,
                material_id = p.MaterialId
            };
        }

        string json = JsonSerializer.Serialize(new
        {
            body_id = islandBodyId,
            pieces = pieceList
        });
        rewind.RecordDiscreteEvent(RewindEventKind.IslandDetached, islandBodyId, json);
    }
}
