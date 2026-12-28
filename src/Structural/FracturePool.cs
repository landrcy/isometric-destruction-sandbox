using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Structural;

/// <summary>
/// Pre-warmed Voronoi shard RigidBody3D pool, persistent static rubble manager, and
/// 3-Stage Recursive Shatter-To-Pure-Dust runtime engine (driven by pure-C# RecursiveFractureCore).
/// Enforces QualityPreset.MaxActiveShards (200/350/500/800) and MaxStaticRubble (400/700/1000/1500),
/// accelerated shrink-cull under the 33ms Emergency Frame Governor, strict Golden Rule shrink-cull
/// (disable collision + freeze first, scale ONLY child MeshInstance3D), void-fall parking below Y = -40m
/// for 15s Hold-Ctrl+Z rewind (including dust -> crumbs -> sub-shards -> primary chunks un-pulverization!),
/// hologram frontier digitize bursts, and throttled impact/crumble audio.
/// </summary>
public partial class FracturePool : Node3D
{
    public const float VoidParkY = -40.0f;
    public const float VoidUnparkY = -38.0f;
    private const int PrewarmShardCount = 160;
    private const float ImpactVelocityThreshold = 2.8f;
    private const float CrushImpactVelocityThreshold = 11.5f;
    private const float ShardAudioCooldownSec = 0.16f;
    private const float TinyShardRadiusThreshold = 0.42f;
    private const float PruneIntervalSec = 0.50f;

    private enum ShardState
    {
        Pooled = 0,
        Active = 1,
        Shrinking = 2,
        VoidParked = 3,
        RetiredForRewind = 4
    }

    private sealed class ShardSlot
    {
        public RigidBody3D Body = null!;
        public MeshInstance3D MeshNode = null!;
        public CollisionShape3D ShapeNode = null!;

        public ShardState State;
        public int RewindBodyId;
        public int DebrisId;
        public DebrisBreakStage BreakStage = DebrisBreakStage.PrimaryChunk;
        public bool RegisteredWithRewind;
        public string MaterialId = "concrete";
        public string AudioBankId = "concrete";
        public bool IsGlassPane;
        public SurfaceSlotRole[] SurfaceRoles = [SurfaceSlotRole.OuterFacade];
        public Color DustTint = new(0.76f, 0.75f, 0.72f, 1.0f);
        public float DustIntensityScale = 1.0f;
        public float RelativeMass = 0.5f;
        public float BoundingRadius = 0.25f;
        public Vector3 LocalOffset;
        public float CharAmount;
        public float SootAmount;
        public float Wetness;

        public float AgeSec;
        public float SettleTimer;
        public float ShrinkTimer;
        public float ShrinkDuration = 0.35f;
        public float AudioCooldown;
        public bool TriggeredEdgeDigitize;
        public float EdgeDigitizeCooldown;
        public int EdgeDigitizePulses;
        public Vector3 PrevVelocity;
        // Gravity realism: how many times this piece was nudged off an unstable upright pose,
        // and how many times it was revived from static rubble after losing its support.
        public int TipAttempts;
        public int ReviveCount;
    }

    private sealed class RubbleSlot
    {
        public MeshInstance3D MeshNode = null!;
        public int DebrisId;
        public DebrisBreakStage BreakStage = DebrisBreakStage.PrimaryChunk;
        public string MaterialId = "concrete";
        public bool IsGlassPane;
        public SurfaceSlotRole[] SurfaceRoles = [SurfaceSlotRole.OuterFacade];
        public Vector3 LocalOffset;
        public float CharAmount;
        public float SootAmount;
        public float Wetness;
        public float BoundingRadius;
        public float AgeSinceConvertSec;
        public Vector3 BasePosition;
        public float DustFadeDelaySec = 7.5f;
        public bool DissolvingToDust;
        public bool RetiredByDissolve;
        public float AgeSinceDissolveSec;
        public bool EmittedDissolveDust;
        public bool EmittedDissolveDustMid;
        public bool HiddenForRewind;
        public bool RetiredByBreak;
        public bool Shrinking;
        public float ShrinkTimer;
        public float ShrinkDuration = 0.35f;

        // Physical snapshot retained so unsupported rubble can be revived into a falling Jolt body
        // (e.g. a window frame chunk resting on a timber beam that later burns to ash).
        public Shape3D? Shape;
        public string AudioBankId = "concrete";
        public Color DustTint = new(0.76f, 0.75f, 0.72f, 1.0f);
        public float DustIntensityScale = 1.0f;
        public float RelativeMass = 0.2f;
        public float BodyMass = 4.0f;
        public float LinearDamp = 0.10f;
        public float AngularDamp = 0.14f;
        public bool NeedsSupportCheck;
        public int ReviveCount;
    }

    private readonly struct PendingCrushHit
    {
        public readonly int DebrisId;
        public readonly Vector3 HitPos;
        public readonly float Damage;
        public readonly float Impulse;

        public PendingCrushHit(int debrisId, Vector3 hitPos, float damage, float impulse)
        {
            DebrisId = debrisId;
            HitPos = hitPos;
            Damage = damage;
            Impulse = impulse;
        }
    }

    private StructuralMeshFactory _meshFactory = null!;
    private SandboxDataCatalog _catalog = null!;
    private RecursiveFractureCore _recursiveCore = null!;
    private Node3D _activeRoot = null!;
    private Node3D _rubbleRoot = null!;

    private readonly Stack<ShardSlot> _freePool = new(256);
    private readonly List<ShardSlot> _activeShards = new(512);
    private readonly List<ShardSlot> _shrinkingShards = new(128);
    private readonly List<ShardSlot> _voidParkedShards = new(128);
    private readonly List<ShardSlot> _retiredRewindShards = new(128);
    private readonly List<RubbleSlot> _staticRubble = new(1024);

    // O(1) lookup tables for recursive hit routing & 15s rewind restoration
    private readonly Dictionary<int, ShardSlot> _debrisToShard = new(512);
    private readonly Dictionary<int, RubbleSlot> _debrisToRubble = new(512);
    private readonly Dictionary<ulong, ShardSlot> _bodyIdToShard = new(512);

    // Pre-allocated scratch buffers (zero per-frame allocations)
    private readonly List<SubShardSpawnEvent> _childSpawnScratch = new(64);
    private readonly List<PulverizeDustEvent> _dustScratch = new(64);
    private readonly List<int> _restoredIdScratch = new(64);
    private readonly List<int> _unbornIdScratch = new(64);
    private readonly List<int> _expiredIdScratch = new(64);
    private readonly List<PendingCrushHit> _pendingCrushScratch = new(16);

    // Gravity realism: static rubble has no collider, so we periodically verify every resting piece
    // still has something under it (ground, structure, island, shard, prop or other rubble) and revive
    // orphaned pieces into falling Jolt bodies when their support burns away or shatters.
    private const uint RubbleSupportMask = StructuralLayers.Baseplate | StructuralLayers.StaticStructure
        | StructuralLayers.CompoundIsland | StructuralLayers.VoronoiShard | StructuralLayers.InteractiveProp;
    private const int RubbleSupportFlaggedPerTick = 64;
    private const int RubbleSupportRoundRobinPerTick = 24;
    private const int MaxRevivalsForRoundRobin = 3;
    private readonly List<RubbleSlot> _reviveScratch = new(32);
    private PhysicsShapeQueryParameters3D? _supportShapeQuery;
    private PhysicsRayQueryParameters3D? _supportRayQuery;
    private int _rubbleSupportCursor;

    private int _maxActiveShards = 500;
    private int _maxStaticRubble = 1000;
    private bool _governorThrottled;
    private int _variantCounter;
    private int _nextShardBodyId = 200_000;
    private float _simTime;
    private float _pruneTimer;
    private float _prevRewindBufferedSec;
    private int _dissolvedRubbleCount;
    private readonly Random _rng = new(1337);

    public int ActiveShardCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _activeShards.Count; i++)
            {
                var b = _activeShards[i].Body;
                if (GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion() && b.Visible)
                    count++;
            }
            return count;
        }
    }

    public int StaticRubbleCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _staticRubble.Count; i++)
            {
                var rub = _staticRubble[i];
                if (!rub.HiddenForRewind && !rub.RetiredByBreak && !rub.RetiredByDissolve && GodotObject.IsInstanceValid(rub.MeshNode) && rub.MeshNode.Visible)
                    count++;
            }
            return count;
        }
    }

    public int ActivePulverizedCount => (_recursiveCore?.ActivePulverizedCount ?? 0) + _dissolvedRubbleCount;
    public int MaxActiveShards => _maxActiveShards;
    public int MaxStaticRubble => _maxStaticRubble;
    public RecursiveFractureCore RecursiveCore => EnsureRecursiveCore();

    public void Initialize(StructuralMeshFactory meshFactory, SandboxDataCatalog? catalog = null)
    {
        _meshFactory = meshFactory;
        _catalog = catalog ?? SandboxServices.Instance?.Catalog ?? SandboxDataCatalog.CreateDefaults();
        _recursiveCore = new RecursiveFractureCore(_catalog);
    }

    private RecursiveFractureCore EnsureRecursiveCore()
    {
        _catalog ??= SandboxServices.Instance?.Catalog ?? SandboxDataCatalog.CreateDefaults();
        _recursiveCore ??= new RecursiveFractureCore(_catalog);
        return _recursiveCore;
    }

    public override void _Ready()
    {
        _meshFactory ??= new StructuralMeshFactory();
        EnsureRecursiveCore();

        _activeRoot = new Node3D { Name = "ActiveVoronoiShards" };
        _rubbleRoot = new Node3D { Name = "PersistentStaticRubble" };
        AddChild(_activeRoot);
        AddChild(_rubbleRoot);

        PrewarmPool(PrewarmShardCount);
    }

    public void ApplyQualityPreset(QualityPreset preset, bool governorThrottled)
    {
        _maxActiveShards = Math.Max(40, preset.MaxActiveShards);
        _maxStaticRubble = Math.Max(80, preset.MaxStaticRubble);
        _governorThrottled = governorThrottled;

        EnforceActiveBudget(0);
        EnforceRubbleBudget();
    }

    /// <summary>
    /// Spawns Stage 1 texture-aligned Voronoi fracture chunks for a shattered architectural piece.
    /// </summary>
    public void SpawnPieceFracture(
        PieceSpec piece,
        MaterialSpec mat,
        Transform3D pieceWorldXform,
        Vector3 baseLinearVel,
        Vector3 baseAngularVel,
        Vector3 breakImpulse,
        float charAmount,
        float sootAmount,
        float wetness,
        List<int>? outSpawnedBodyIds = null)
    {
        var chunks = _meshFactory.GetFractureTemplates(piece, mat, _variantCounter++);
        if (chunks.Length == 0) return;

        float pieceTotalMassKg = Mathf.Max(8f, mat.MassMultiplier * piece.MassScale * 120f);
        float pieceRelMass = Mathf.Max(0.15f, mat.MassMultiplier * piece.MassScale);

        SpawnChunksInternal(
            chunks,
            mat,
            isGlassPane: false,
            pieceWorldXform,
            pieceTotalMassKg,
            pieceRelMass,
            baseLinearVel,
            baseAngularVel,
            breakImpulse,
            charAmount,
            sootAmount,
            wetness,
            outSpawnedBodyIds
        );
    }

    /// <summary>
    /// Spawns sparkling triangular glass daggers from a shattered window_wall, curtain_wall, or door_wall transom pane.
    /// </summary>
    public void SpawnGlassPaneFracture(
        MaterialSpec glassMat,
        Transform3D pieceWorldXform,
        Vector3 impactImpulse,
        List<int>? outSpawnedBodyIds = null,
        Aabb? glassBounds = null)
    {
        var chunks = _meshFactory.GetGlassPaneFractureTemplates(_variantCounter++);
        if (chunks.Length == 0) return;

        SpawnChunksInternal(
            chunks,
            glassMat,
            isGlassPane: true,
            pieceWorldXform,
            pieceTotalMassKg: 28f,
            pieceRelMass: 0.35f,
            baseLinearVel: Vector3.Zero,
            baseAngularVel: Vector3.Zero,
            breakImpulse: impactImpulse,
            charAmount: 0f,
            sootAmount: 0f,
            wetness: 0f,
            outSpawnedBodyIds,
            glassBounds
        );
    }

    // -------------------------------------------------------------------------
    // Wave 9 Recursive Shatter-To-Pure-Dust API (Stage 1 -> 2 -> 3 -> Pure Dust!)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Directly damages a specific active Voronoi shard RigidBody3D hit by a raycast / tool impact.
    /// Splits Stage 1 -> Stage 2 -> Stage 3 -> Pulverized Pure Dust (0 solid pieces left!).
    /// </summary>
    public bool ApplyDamageToShardBody(Node hitBody, Vector3 hitWorldPos, float damage, float impulseForce)
    {
        if (hitBody == null || damage <= 0f) return false;
        EnsureRecursiveCore();

        ShardSlot? slot = ResolveShardFromNode(hitBody);
        if (slot == null || slot.State != ShardState.Active || slot.DebrisId <= 0)
            return false;

        if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            return false;

        Vector3 shardPos = slot.Body.GlobalPosition;
        _recursiveCore.UpdatePosition(slot.DebrisId, StructuralMeshFactory.ToNum(shardPos));

        _childSpawnScratch.Clear();
        _dustScratch.Clear();

        var outcome = _recursiveCore.ApplyDamage(
            slot.DebrisId,
            damage,
            StructuralMeshFactory.ToNum(hitWorldPos),
            _simTime,
            allowInstantPulverize: false,
            _childSpawnScratch,
            _dustScratch,
            allowPulverizeToDust: false
        );

        if (outcome == DebrisOutcomeKind.Damaged)
        {
            // Survived hit: deepen texture-aligned crack mask & kick shard physically
            if (_recursiveCore.TryGetRecord(slot.DebrisId, out var rec) && rec.MaxHp > 0.01f)
            {
                float dmgRatio = Mathf.Clamp(1.0f - rec.Hp / rec.MaxHp, 0.35f, 1.0f);
                slot.MeshNode.SetInstanceShaderParameter("u_damage_ratio", dmgRatio);
            }

            if (impulseForce > 0.01f && !slot.Body.Freeze)
            {
                Vector3 dir = shardPos - hitWorldPos;
                dir = dir.LengthSquared() > 0.001f ? dir.Normalized() : Vector3.Up;
                dir = (dir + new Vector3(0f, 0.25f, 0f)).Normalized();
                slot.Body.Sleeping = false;
                slot.Body.ApplyCentralImpulse(dir * Mathf.Min(impulseForce * 0.45f, slot.Body.Mass * 26f));
                slot.SettleTimer = 0f;
            }
            return false;
        }

        // Parent split to Stage+1 OR pulverized cleanly to pure dust!
        RetireShardForBreak(slot);
        EmitSubShardsAndDust(hitWorldPos, impulseForce);
        return true;
    }

    /// <summary>
    /// Applies damage across all active shards AND settled static rubble within radius.
    /// Splits Stage 1 -> Stage 2 -> Stage 3 -> Pure Dust (0 solid pieces left!).
    /// Low-impulse small ticks (impulseForce <= 0.001f && damage < 18f) act as thermal fire burn
    /// targeting only flammable wood shards so wood splinters burn completely to ash/dust.
    /// </summary>
    public int ApplyDamageToDebrisAt(
        Vector3 worldPos,
        float radius,
        float damage,
        float impulseForce,
        bool allowInstantPulverize = false)
    {
        if (radius <= 0.01f || damage <= 0f) return 0;
        EnsureRecursiveCore();

        // Keep live Jolt positions synced in RecursiveFractureCore before radius query
        SyncActiveShardPositionsToCore();

        _childSpawnScratch.Clear();
        _dustScratch.Clear();

        bool isThermalFireTick = !allowInstantPulverize && impulseForce <= 0.001f;
        int brokenCount;

        if (isThermalFireTick)
        {
            brokenCount = _recursiveCore.ApplyThermalBurn(
                StructuralMeshFactory.ToNum(worldPos),
                radius,
                heatAmount: Mathf.Clamp(damage * 0.28f, 0.45f, 4.0f),
                dt: 0.35f,
                _simTime,
                _childSpawnScratch,
                _dustScratch
            );

            // Visually char flammable wood shards & rubble caught inside fire heat
            float rSq = radius * radius;
            for (int i = 0; i < _activeShards.Count; i++)
            {
                var s = _activeShards[i];
                if (s.State != ShardState.Active || !GodotObject.IsInstanceValid(s.Body)) continue;
                if (s.Body.GlobalPosition.DistanceSquaredTo(worldPos) > rSq) continue;
                var m = _catalog.GetMaterial(s.MaterialId);
                if (m.Flammability > 0.05f)
                {
                    s.CharAmount = Mathf.Clamp(s.CharAmount + 0.14f, 0f, 1f);
                    s.MeshNode.SetInstanceShaderParameter("u_char", s.CharAmount);
                }
            }
        }
        else
        {
            brokenCount = _recursiveCore.ApplyRadiusDamage(
                StructuralMeshFactory.ToNum(worldPos),
                radius,
                damage,
                _simTime,
                allowInstantPulverize: false,
                _childSpawnScratch,
                _dustScratch,
                allowPulverizeToDust: false
            );
        }

        // Retire any active shards or settled static rubble whose RecursiveFractureCore record just broke
        if (_dustScratch.Count > 0)
        {
            for (int i = 0; i < _dustScratch.Count; i++)
            {
                int brokenId = _dustScratch[i].DebrisId;
                if (_debrisToShard.TryGetValue(brokenId, out var shardSlot) && shardSlot.State == ShardState.Active)
                {
                    RetireShardForBreak(shardSlot);
                }
                else if (_debrisToRubble.TryGetValue(brokenId, out var rubSlot) && !rubSlot.RetiredByBreak && !rubSlot.RetiredByDissolve)
                {
                    RetireRubbleForBreak(rubSlot);
                    if (GodotObject.IsInstanceValid(rubSlot.MeshNode))
                        WakeDebrisNear(rubSlot.MeshNode.GlobalPosition, Mathf.Max(1.2f, rubSlot.BoundingRadius * 2.0f + 0.8f));
                }
            }

            EmitSubShardsAndDust(worldPos, impulseForce);
        }

        // Push surviving active shards outward & update their visual pre-crack mask
        if (!isThermalFireTick)
        {
            float rSq = radius * radius;
            for (int i = 0; i < _activeShards.Count; i++)
            {
                var slot = _activeShards[i];
                if (slot.State != ShardState.Active || !GodotObject.IsInstanceValid(slot.Body) || slot.Body.Freeze)
                    continue;

                Vector3 delta = slot.Body.GlobalPosition - worldPos;
                float distSq = delta.LengthSquared();
                if (distSq > rSq) continue;

                if (slot.DebrisId > 0 && _recursiveCore.TryGetRecord(slot.DebrisId, out var rec) && rec.Active && rec.MaxHp > 0.01f)
                {
                    float dmgRatio = Mathf.Clamp(1.0f - rec.Hp / rec.MaxHp, 0.35f, 1.0f);
                    slot.MeshNode.SetInstanceShaderParameter("u_damage_ratio", dmgRatio);
                }

                if (impulseForce > 0.01f)
                {
                    float dist = Mathf.Sqrt(distSq);
                    float falloff = Mathf.Clamp(1.0f - dist / radius, 0.15f, 1f);
                    Vector3 dir = dist > 0.01f ? delta / dist : Vector3.Up;
                    dir = (dir + new Vector3(0f, 0.32f, 0f)).Normalized();
                    slot.Body.Sleeping = false;
                    slot.Body.ApplyCentralImpulse(dir * Mathf.Min(impulseForce * falloff * 0.45f, slot.Body.Mass * 28f));
                    slot.SettleTimer = 0f;
                }
            }
        }

        return brokenCount;
    }

    private ShardSlot? ResolveShardFromNode(Node node)
    {
        Node? cur = node;
        for (int depth = 0; depth < 3 && cur != null; depth++)
        {
            if (cur is RigidBody3D rb && _bodyIdToShard.TryGetValue(rb.GetInstanceId(), out var slot))
                return slot;
            if (cur.HasMeta("debris_id"))
            {
                int did = cur.GetMeta("debris_id").AsInt32();
                if (_debrisToShard.TryGetValue(did, out var byId))
                    return byId;
            }
            cur = cur.GetParent();
        }
        return null;
    }

    private void SyncActiveShardPositionsToCore()
    {
        for (int i = 0; i < _activeShards.Count; i++)
        {
            var slot = _activeShards[i];
            if (slot.DebrisId > 0 && slot.State == ShardState.Active && GodotObject.IsInstanceValid(slot.Body))
            {
                _recursiveCore.UpdatePosition(slot.DebrisId, StructuralMeshFactory.ToNum(slot.Body.GlobalPosition));
            }
        }
    }

    private void RetireShardForBreak(ShardSlot slot)
    {
        if (slot.State != ShardState.Active) return;

        _activeShards.Remove(slot);

        if (GodotObject.IsInstanceValid(slot.Body) && !slot.Body.IsQueuedForDeletion())
        {
            Vector3 retiredPos = slot.Body.GlobalPosition;
            slot.Body.CollisionLayer = 0;
            slot.Body.CollisionMask = 0;
            slot.Body.FreezeMode = RigidBody3D.FreezeModeEnum.Kinematic;
            slot.Body.Freeze = true;
            slot.Body.LinearVelocity = Vector3.Zero;
            slot.Body.AngularVelocity = Vector3.Zero;
            slot.Body.Sleeping = true;
            slot.Body.Visible = false;

            // Anything that was sleeping on (or leaning against) this piece must now fall.
            WakeDebrisNear(retiredPos, Mathf.Max(1.2f, slot.BoundingRadius * 2.0f + 0.8f));
        }

        slot.State = ShardState.RetiredForRewind;
        _retiredRewindShards.Add(slot);
    }

    /// <summary>
    /// Optional callback invoked when debris/rubble support disappears so StructuralEngine can also wake
    /// nearby sleeping CompoundIslandBody clusters resting on burned wood splinters.
    /// </summary>
    public Action<Vector3, float>? OnDebrisSupportRemoved;

    /// <summary>
    /// Gravity realism: wakes sleeping Jolt shards and flags resting static rubble for a support re-check
    /// within <paramref name="radius"/> of <paramref name="center"/>. Called whenever something that could be
    /// holding debris up disappears (a shard shatters/burns to ash, rubble dissolves to dust, or a static
    /// structure piece is destroyed), so window frames, shingles and splinters drop instead of floating.
    /// </summary>
    public void WakeDebrisNear(Vector3 center, float radius)
    {
        if (radius <= 0.01f) return;

        float rSq = radius * radius;
        for (int i = 0; i < _activeShards.Count; i++)
        {
            var s = _activeShards[i];
            if (s.State != ShardState.Active || !GodotObject.IsInstanceValid(s.Body) || s.Body.Freeze)
                continue;
            if (s.Body.GlobalPosition.DistanceSquaredTo(center) > rSq) continue;
            s.Body.Sleeping = false;
            s.SettleTimer = 0f;
        }

        for (int i = 0; i < _staticRubble.Count; i++)
        {
            var rub = _staticRubble[i];
            if (rub.Shrinking || rub.RetiredByBreak || rub.RetiredByDissolve || rub.HiddenForRewind || !GodotObject.IsInstanceValid(rub.MeshNode))
                continue;
            float reach = radius + rub.BoundingRadius;
            if (rub.MeshNode.GlobalPosition.DistanceSquaredTo(center) > reach * reach) continue;
            rub.NeedsSupportCheck = true;
        }

        OnDebrisSupportRemoved?.Invoke(center, radius);
    }

    private static void RetireRubbleForBreak(RubbleSlot rub)
    {
        rub.RetiredByBreak = true;
        if (GodotObject.IsInstanceValid(rub.MeshNode))
        {
            rub.MeshNode.Visible = false;
        }
    }

    private void EmitSubShardsAndDust(Vector3 sourceWorldPos, float impulseForce)
    {
        // 1. Spawn Stage 2 & Stage 3 smaller sub-shards (unit-scale Jolt-safe meshes!)
        if (_childSpawnScratch.Count > 0)
        {
            // Under heavy throttling, cap recursive burst cleanly to keep >= 30 FPS
            int maxSpawn = _governorThrottled ? Math.Min(_childSpawnScratch.Count, 24) : Math.Min(_childSpawnScratch.Count, 72);
            EnforceActiveBudget(maxSpawn);

            ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
            bool rewinding = rewind is { IsRewinding: true };

            for (int i = 0; i < maxSpawn; i++)
            {
                var child = _childSpawnScratch[i];
                SpawnRecursiveSubShard(child, sourceWorldPos, impulseForce, rewind, rewinding);
            }
        }

        // 2. Emit subtle fracture-dust wisps & crumble audio (pieces stay solid on impact; dust dissolution happens later!)
        if (_dustScratch.Count > 0)
        {
            IElementalFireEngine? fire = SandboxServices.Instance?.ElementalFire;
            IAudioEngine? audio = SandboxServices.Instance?.Audio;

            int dustStride = Math.Max(2, _dustScratch.Count / 5);
            int audioCap = 3;

            for (int i = 0; i < _dustScratch.Count; i++)
            {
                var d = _dustScratch[i];
                bool emitDust = d.WasPurePulverize ? (i % Math.Max(1, _dustScratch.Count / 8) == 0) : (i % dustStride == 0);
                Vector3 dPos = StructuralMeshFactory.ToGodot(d.WorldPos);

                if (emitDust && fire != null)
                {
                    float wispRadius = d.WasPurePulverize ? d.Radius * 0.85f : d.Radius * 0.72f;
                    float wispIntensity = d.WasPurePulverize ? d.Intensity * 0.50f : d.Intensity * 0.36f;
                    fire.InjectPulverizeDust(dPos, wispRadius, d.MaterialId, wispIntensity);
                }

                if (audioCap > 0 && audio != null)
                {
                    var mat = _catalog.GetMaterial(d.MaterialId);
                    audio.PlayImpact(new ImpactAudioEvent(
                        mat.AudioBankId,
                        d.WorldPos,
                        d.WasPurePulverize ? 18.0f : 12.5f,
                        IsShatter: true
                    ));
                    audioCap--;
                }
            }
        }
    }

    private void SpawnRecursiveSubShard(
        SubShardSpawnEvent child,
        Vector3 sourceWorldPos,
        float impulseForce,
        ITimeRewindEngine? rewind,
        bool rewinding)
    {
        var mat = _catalog.GetMaterial(child.MaterialId);
        bool isGlass = mat.Id.Equals("glass", StringComparison.OrdinalIgnoreCase);
        var templates = _meshFactory.GetSubShardTemplates(mat, child.Stage);
        if (templates.Length == 0) return;

        var tmpl = templates[(child.ChildId + child.ChildIndex) % templates.Length];
        ShardSlot slot = AcquireShardSlot();
        if (slot == null) return;

        // Inherit thermal charring/soot/wetness and local triplanar offset from parent if available
        float charAmt = 0f, sootAmt = 0f, wetness = 0f;
        Vector3 parentVel = Vector3.Zero;
        Vector3 triplanarOffset = new(
            ((child.ChildId * 37) % 100) * 0.015f,
            ((child.ChildId * 53) % 100) * 0.015f,
            ((child.ChildId * 19) % 100) * 0.015f
        );

        if (_debrisToShard.TryGetValue(child.ParentId, out var parentShard))
        {
            charAmt = parentShard.CharAmount;
            sootAmt = parentShard.SootAmount;
            wetness = parentShard.Wetness;
            parentVel = parentShard.PrevVelocity * 0.55f;
            triplanarOffset = parentShard.LocalOffset + new Vector3(
                (child.ChildIndex - 1) * 0.14f,
                (child.ChildIndex % 2) * 0.09f,
                0f
            );
        }
        else if (_debrisToRubble.TryGetValue(child.ParentId, out var parentRub))
        {
            charAmt = parentRub.CharAmount;
            sootAmt = parentRub.SootAmount;
            wetness = parentRub.Wetness;
            triplanarOffset = parentRub.LocalOffset + new Vector3((child.ChildIndex - 1) * 0.14f, 0.06f, 0f);
        }

        Vector3 spawnPos = StructuralMeshFactory.ToGodot(child.WorldPos);
        Basis randBasis = Basis.FromEuler(new Vector3(
            ((float)_rng.NextDouble() - 0.5f) * Mathf.Pi * 1.4f,
            ((float)_rng.NextDouble() - 0.5f) * Mathf.Pi * 2.0f,
            ((float)_rng.NextDouble() - 0.5f) * Mathf.Pi * 1.4f
        ));

        slot.State = ShardState.Active;
        slot.RewindBodyId = _nextShardBodyId++;
        slot.DebrisId = child.ChildId;
        slot.BreakStage = child.Stage;
        slot.MaterialId = mat.Id;
        slot.AudioBankId = isGlass ? "glass" : mat.AudioBankId;
        slot.IsGlassPane = isGlass;
        slot.SurfaceRoles = tmpl.SurfaceRoles;
        slot.DustTint = StructuralMeshFactory.GetMaterialDustTint(mat);
        slot.DustIntensityScale = StructuralMeshFactory.GetMaterialDustIntensityScale(mat);
        slot.RelativeMass = Mathf.Max(0.03f, child.Stage == DebrisBreakStage.MicroCrumb ? 0.08f : 0.22f);
        slot.BoundingRadius = Mathf.Max(0.05f, tmpl.BoundingRadius);
        slot.LocalOffset = triplanarOffset;
        slot.CharAmount = charAmt;
        slot.SootAmount = sootAmt;
        slot.Wetness = wetness;
        slot.AgeSec = 0f;
        slot.SettleTimer = 0f;
        slot.ShrinkTimer = 0f;
        slot.AudioCooldown = 0.10f;
        slot.TriggeredEdgeDigitize = false;
        slot.EdgeDigitizeCooldown = 0f;
        slot.EdgeDigitizePulses = 0;

        slot.MeshNode.Mesh = tmpl.ChunkMesh;
        StructuralMeshFactory.ApplySurfaceMaterials(slot.MeshNode, tmpl.SurfaceRoles, mat, isGlass);
        slot.MeshNode.Scale = Vector3.One;
        StructuralMeshFactory.ApplyInstanceThermalStress(
            slot.MeshNode,
            charAmt,
            sootAmt,
            wetness,
            stressRatio: 0f,
            localTriplanar: true,
            damageRatio: child.Stage == DebrisBreakStage.MicroCrumb ? 0.80f : 0.55f,
            localTriplanarOffset: triplanarOffset
        );

        slot.ShapeNode.Shape = tmpl.ChunkShape;
        slot.ShapeNode.Scale = Vector3.One;

        float massKg = child.Stage == DebrisBreakStage.MicroCrumb ? 1.2f : 4.2f;
        slot.Body.Mass = Mathf.Max(0.8f, massKg * Mathf.Clamp(mat.MassMultiplier, 0.35f, 3.0f));
        slot.Body.LinearDamp = child.Stage == DebrisBreakStage.MicroCrumb ? 0.16f : 0.10f;
        slot.Body.AngularDamp = child.Stage == DebrisBreakStage.MicroCrumb ? 0.22f : 0.14f;
        slot.Body.GlobalTransform = new Transform3D(randBasis, spawnPos);
        slot.Body.Scale = Vector3.One;
        slot.Body.ResetPhysicsInterpolation();
        slot.Body.CollisionLayer = StructuralLayers.VoronoiShard;
        slot.Body.CollisionMask = StructuralLayers.ShardMask;
        slot.Body.Freeze = false;
        slot.Body.Sleeping = false;
        slot.Body.Visible = true;
        slot.Body.SetMeta("material_id", mat.Id);
        slot.Body.SetMeta("is_voronoi_shard", true);
        slot.Body.SetMeta("debris_id", slot.DebrisId);
        slot.Body.SetMeta("break_stage", (int)slot.BreakStage);

        // Brisk outward scatter + modest upward pop so crumbling piles visibly shower into sub-shards & crumbs!
        Vector3 radialOut = spawnPos - sourceWorldPos;
        if (radialOut.LengthSquared() < 0.002f)
        {
            radialOut = new Vector3((float)_rng.NextDouble() - 0.5f, 0.45f, (float)_rng.NextDouble() - 0.5f);
        }
        radialOut = (radialOut.Normalized() + new Vector3(0f, 0.42f, 0f)).Normalized();

        float kickMag = Mathf.Clamp(1.8f + impulseForce * 0.022f + (float)_rng.NextDouble() * 2.2f, 1.8f, 16.0f);
        Vector3 finalVel = parentVel + radialOut * kickMag;
        if (finalVel.Length() > 38f) finalVel = finalVel.Normalized() * 38f;

        float spinMag = child.Stage == DebrisBreakStage.MicroCrumb ? 14.0f : 10.5f;
        Vector3 angSpin = new(
            ((float)_rng.NextDouble() - 0.5f) * spinMag,
            ((float)_rng.NextDouble() - 0.5f) * spinMag,
            ((float)_rng.NextDouble() - 0.5f) * spinMag
        );

        slot.Body.LinearVelocity = finalVel;
        slot.Body.AngularVelocity = angSpin;
        slot.PrevVelocity = finalVel;

        _debrisToShard[slot.DebrisId] = slot;
        _bodyIdToShard[slot.Body.GetInstanceId()] = slot;

        if (rewind != null && !rewinding)
        {
            rewind.RegisterTrackedBody(slot.RewindBodyId, slot.Body, child.Stage == DebrisBreakStage.MicroCrumb ? "crumb" : "sub_shard");
            slot.RegisteredWithRewind = true;
        }
        else
        {
            slot.RegisteredWithRewind = false;
        }

        _activeShards.Add(slot);
    }

    private void SpawnChunksInternal(
        FractureChunkTemplate[] chunks,
        MaterialSpec mat,
        bool isGlassPane,
        Transform3D pieceWorldXform,
        float pieceTotalMassKg,
        float pieceRelMass,
        Vector3 baseLinearVel,
        Vector3 baseAngularVel,
        Vector3 breakImpulse,
        float charAmount,
        float sootAmount,
        float wetness,
        List<int>? outSpawnedBodyIds,
        Aabb? glassBounds = null)
    {
        EnsureRecursiveCore();

        // Under heavy governor throttling, spawn slightly fewer tiny chunks per shatter to preserve 30+ FPS
        int step = _governorThrottled && chunks.Length > 6 ? 2 : 1;
        int spawnCount = (chunks.Length + step - 1) / step;
        EnforceActiveBudget(spawnCount);

        Vector3 pieceCenterLocal = glassBounds.HasValue ? glassBounds.Value.GetCenter() : new Vector3(0f, 1.0f, 0f);
        Vector3 pieceCenterWorld = pieceWorldXform * pieceCenterLocal;
        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
        bool rewinding = rewind is { IsRewinding: true };
        Color dustTint = StructuralMeshFactory.GetMaterialDustTint(mat);
        float dustScale = StructuralMeshFactory.GetMaterialDustIntensityScale(mat);

        // If glassBounds differs from the default 1.16x1.16m window_wall pane (e.g. giant curtain_wall or
        // upper door_wall transom), remap shard local offsets smoothly to fill the exact glazing footprint!
        Vector3 glassOffsetDelta = Vector3.Zero;
        Vector3 glassSpanScale = Vector3.One;
        if (isGlassPane && glassBounds.HasValue)
        {
            var gb = glassBounds.Value;
            glassOffsetDelta = gb.GetCenter() - new Vector3(0f, 1.0f, 0f);
            glassSpanScale = new Vector3(
                Mathf.Clamp(gb.Size.X / 1.16f, 0.35f, 1.75f),
                Mathf.Clamp(gb.Size.Y / 1.16f, 0.22f, 1.55f),
                1.0f
            );
        }

        for (int i = 0; i < chunks.Length; i += step)
        {
            var tmpl = chunks[i];
            ShardSlot slot = AcquireShardSlot();
            if (slot == null) break;

            Vector3 localPos = tmpl.LocalOffset;
            if (isGlassPane && glassBounds.HasValue)
            {
                Vector3 rel = localPos - new Vector3(0f, 1.0f, 0f);
                localPos = new Vector3(rel.X * glassSpanScale.X, rel.Y * glassSpanScale.Y, rel.Z)
                    + new Vector3(0f, 1.0f, 0f) + glassOffsetDelta;
            }

            Vector3 worldPos = pieceWorldXform * localPos;
            Basis worldBasis = pieceWorldXform.Basis.Orthonormalized();

            int debrisId = _recursiveCore.RegisterPrimaryChunk(
                StructuralMeshFactory.ToNum(worldPos),
                tmpl.BoundingRadius,
                isGlassPane ? "glass" : mat.Id,
                _simTime
            );

            slot.State = ShardState.Active;
            slot.RewindBodyId = _nextShardBodyId++;
            slot.DebrisId = debrisId;
            slot.BreakStage = DebrisBreakStage.PrimaryChunk;
            slot.MaterialId = isGlassPane ? "glass" : mat.Id;
            slot.AudioBankId = isGlassPane ? "glass" : mat.AudioBankId;
            slot.IsGlassPane = isGlassPane;
            slot.SurfaceRoles = tmpl.SurfaceRoles;
            slot.DustTint = dustTint;
            slot.DustIntensityScale = dustScale;
            slot.RelativeMass = Mathf.Max(0.05f, pieceRelMass * tmpl.MassFraction);
            slot.BoundingRadius = tmpl.BoundingRadius;
            slot.LocalOffset = tmpl.LocalOffset;
            slot.CharAmount = charAmount;
            slot.SootAmount = sootAmount;
            slot.Wetness = wetness;
            slot.AgeSec = 0f;
            slot.SettleTimer = 0f;
            slot.ShrinkTimer = 0f;
            slot.AudioCooldown = 0.08f; // Brief grace so spawn contact doesn't immediately double-play shatter sound
            slot.TriggeredEdgeDigitize = false;
            slot.EdgeDigitizeCooldown = 0f;
            slot.EdgeDigitizePulses = 0;

            // Configure multi-surface geometry & shape cleanly (Body & Shape scale always remain 1.0!)
            slot.MeshNode.Mesh = tmpl.ChunkMesh;
            StructuralMeshFactory.ApplySurfaceMaterials(slot.MeshNode, tmpl.SurfaceRoles, mat, isGlassPane);
            slot.MeshNode.Scale = Vector3.One;
            StructuralMeshFactory.ApplyInstanceThermalStress(
                slot.MeshNode,
                charAmount,
                sootAmount,
                wetness,
                stressRatio: 0f,
                localTriplanar: true,
                damageRatio: isGlassPane ? 0.55f : 0.35f,
                localTriplanarOffset: tmpl.LocalOffset
            );

            slot.ShapeNode.Shape = tmpl.ChunkShape;
            slot.ShapeNode.Scale = Vector3.One;

            // Material-authentic physics damping & rotational characteristics
            FractureArchetype style = isGlassPane ? FractureArchetype.GlassShatter : mat.FractureStyle;
            float linDamp, angDamp, scatterBase, scatterJitter, spinRange, breakScale;
            switch (style)
            {
                case FractureArchetype.Masonry: // Brick: crisp masonry tumble; loose small bricks pop slightly brisker
                {
                    bool isLooseBrick = tmpl.BoundingRadius < 0.24f;
                    linDamp = 0.09f;
                    angDamp = 0.16f;
                    scatterBase = isLooseBrick ? 1.55f : 1.05f;
                    scatterJitter = isLooseBrick ? 1.50f : 1.15f;
                    spinRange = isLooseBrick ? 9.5f : 5.8f;
                    breakScale = isLooseBrick ? 1.18f : 0.94f;
                    break;
                }
                case FractureArchetype.Splinter: // Wood: lightweight high-spin fibrous splinters flying along grain
                {
                    linDamp = 0.11f;
                    angDamp = 0.12f;
                    scatterBase = 1.65f;
                    scatterJitter = 1.85f;
                    spinRange = 12.5f;
                    breakScale = 1.15f;
                    break;
                }
                case FractureArchetype.MetalBend: // Steel: heavy sheared/bent plates with high rotational inertia
                {
                    linDamp = 0.05f;
                    angDamp = 0.24f;
                    scatterBase = 0.78f;
                    scatterJitter = 0.95f;
                    spinRange = 3.6f;
                    breakScale = 0.85f;
                    break;
                }
                case FractureArchetype.GlassShatter: // Glass: high-velocity glittering radial dagger burst
                {
                    linDamp = 0.06f;
                    angDamp = 0.08f;
                    scatterBase = 2.85f;
                    scatterJitter = 2.55f;
                    spinRange = 15.5f;
                    breakScale = 1.28f;
                    break;
                }
                case FractureArchetype.Slab: // Concrete: heavy angular rebar-slab chunks with grounded momentum
                default:
                {
                    linDamp = 0.06f;
                    angDamp = 0.20f;
                    scatterBase = 0.92f;
                    scatterJitter = 1.15f;
                    spinRange = 4.6f;
                    breakScale = 0.92f;
                    break;
                }
            }

            slot.Body.Mass = Mathf.Max(1.5f, pieceTotalMassKg * tmpl.MassFraction);
            slot.Body.LinearDamp = linDamp;
            slot.Body.AngularDamp = angDamp;
            slot.Body.GlobalTransform = new Transform3D(worldBasis, worldPos);
            slot.Body.Scale = Vector3.One;
            slot.Body.ResetPhysicsInterpolation();
            slot.Body.CollisionLayer = StructuralLayers.VoronoiShard;
            slot.Body.CollisionMask = StructuralLayers.ShardMask;
            slot.Body.Freeze = false;
            slot.Body.Sleeping = false;
            slot.Body.Visible = true;
            slot.Body.SetMeta("material_id", slot.MaterialId);
            slot.Body.SetMeta("is_voronoi_shard", true);
            slot.Body.SetMeta("debris_id", slot.DebrisId);
            slot.Body.SetMeta("break_stage", (int)slot.BreakStage);

            // Compute physically authentic shard velocity: base body velocity + angular lever arm + material break scatter
            Vector3 radialOut = worldPos - pieceCenterWorld;
            if (radialOut.LengthSquared() < 0.001f)
            {
                radialOut = new Vector3((float)_rng.NextDouble() - 0.5f, 0.35f, (float)_rng.NextDouble() - 0.5f);
            }
            radialOut = radialOut.Normalized();

            // Wood splinters favor lateral grain trajectory slightly along piece local X
            if (style == FractureArchetype.Splinter)
            {
                Vector3 grainAxis = worldBasis.X * (((float)_rng.NextDouble() - 0.5f) * 0.75f);
                radialOut = (radialOut + grainAxis).Normalized();
            }

            float scatterMag = scatterBase + (float)_rng.NextDouble() * scatterJitter;
            Vector3 rotVel = baseAngularVel.Cross(worldPos - pieceWorldXform.Origin);
            Vector3 finalVel = baseLinearVel + rotVel + breakImpulse * breakScale + radialOut * scatterMag;
            if (finalVel.Length() > 55f)
            {
                finalVel = finalVel.Normalized() * 55f;
            }

            Vector3 angSpin = baseAngularVel + new Vector3(
                ((float)_rng.NextDouble() - 0.5f) * spinRange,
                ((float)_rng.NextDouble() - 0.5f) * spinRange,
                ((float)_rng.NextDouble() - 0.5f) * spinRange
            );

            slot.Body.LinearVelocity = finalVel;
            slot.Body.AngularVelocity = angSpin;
            slot.PrevVelocity = finalVel;

            _debrisToShard[slot.DebrisId] = slot;
            _bodyIdToShard[slot.Body.GetInstanceId()] = slot;

            if (rewind != null && !rewinding)
            {
                rewind.RegisterTrackedBody(slot.RewindBodyId, slot.Body, isGlassPane ? "glass_shard" : "shard");
                slot.RegisteredWithRewind = true;
            }
            else
            {
                slot.RegisteredWithRewind = false;
            }

            outSpawnedBodyIds?.Add(slot.RewindBodyId);
            _activeShards.Add(slot);
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        if (dt <= 0f) return;
        EnsureRecursiveCore();

        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
        bool isRewinding = rewind is { IsRewinding: true };
        float curBuffered = rewind?.BufferedSeconds ?? 0f;
        float rewindDelta = isRewinding
            ? Mathf.Max(0f, _prevRewindBufferedSec - curBuffered)
            : 0f;
        _prevRewindBufferedSec = curBuffered;

        if (isRewinding)
        {
            _simTime = Mathf.Max(0f, _simTime - rewindDelta);
            ApplyRecursiveRewindStep();
        }
        else
        {
            _simTime += dt;
            _pruneTimer += dt;
            if (_pruneTimer >= PruneIntervalSec)
            {
                _pruneTimer = 0f;
                PruneExpiredRetiredDebris();
            }
        }

        UpdateActiveShards(dt, isRewinding);
        UpdateVoidParkedShards(isRewinding);
        UpdateShrinkingShards(dt);
        UpdateStaticRubble(dt, isRewinding, rewindDelta);
    }

    private void ApplyRecursiveRewindStep()
    {
        _restoredIdScratch.Clear();
        _unbornIdScratch.Clear();
        _recursiveCore.RewindToTime(_simTime, _restoredIdScratch, _unbornIdScratch);

        // Hide sub-shards that haven't been born yet at _simTime
        for (int i = 0; i < _unbornIdScratch.Count; i++)
        {
            int did = _unbornIdScratch[i];
            if (_debrisToShard.TryGetValue(did, out var slot) && GodotObject.IsInstanceValid(slot.Body))
            {
                slot.Body.Visible = false;
                slot.Body.CollisionLayer = 0;
                slot.Body.CollisionMask = 0;
                slot.Body.Freeze = true;
            }
            else if (_debrisToRubble.TryGetValue(did, out var rub) && GodotObject.IsInstanceValid(rub.MeshNode))
            {
                rub.HiddenForRewind = true;
                rub.MeshNode.Visible = false;
            }
        }

        // Restore parent chunks that were split or pulverized AFTER _simTime (dust -> crumbs -> sub-shards -> primary!)
        for (int i = 0; i < _restoredIdScratch.Count; i++)
        {
            int did = _restoredIdScratch[i];
            if (_debrisToShard.TryGetValue(did, out var slot) && slot.State == ShardState.RetiredForRewind)
            {
                _retiredRewindShards.Remove(slot);
                slot.State = ShardState.Active;
                if (GodotObject.IsInstanceValid(slot.Body))
                {
                    slot.Body.Visible = true;
                }
                _activeShards.Add(slot);
            }
            else if (_debrisToRubble.TryGetValue(did, out var rub) && rub.RetiredByBreak)
            {
                rub.RetiredByBreak = false;
                if (!rub.HiddenForRewind && GodotObject.IsInstanceValid(rub.MeshNode))
                {
                    rub.MeshNode.Visible = true;
                }
            }
        }
    }

    private void PruneExpiredRetiredDebris()
    {
        _expiredIdScratch.Clear();
        int expired = _recursiveCore.PruneExpiredHistory(_simTime, _expiredIdScratch);
        if (expired <= 0) return;

        for (int i = 0; i < _expiredIdScratch.Count; i++)
        {
            int did = _expiredIdScratch[i];
            if (_debrisToShard.Remove(did, out var slot) && slot.State == ShardState.RetiredForRewind)
            {
                _retiredRewindShards.Remove(slot);
                ReturnSlotToPool(slot);
            }
            else if (_debrisToRubble.Remove(did, out var rub) && rub.RetiredByBreak)
            {
                _staticRubble.Remove(rub);
                if (GodotObject.IsInstanceValid(rub.MeshNode))
                {
                    rub.MeshNode.QueueFree();
                }
            }
        }
    }

    /// <summary>
    /// Called by StructuralEngine when Hold-Ctrl+Z releases so unborn shards/rubble are pruned immediately
    /// and surviving/un-pulverized active shards resume Jolt physics with clean velocity/audio state.
    /// </summary>
    public void OnRewindCommitted()
    {
        EnsureRecursiveCore();
        _expiredIdScratch.Clear();
        _recursiveCore.CommitAtTime(_simTime, _expiredIdScratch);

        for (int i = 0; i < _expiredIdScratch.Count; i++)
        {
            int did = _expiredIdScratch[i];
            if (_debrisToShard.Remove(did, out var unbornSlot))
            {
                _activeShards.Remove(unbornSlot);
                _retiredRewindShards.Remove(unbornSlot);
                ReturnSlotToPool(unbornSlot);
            }
            else if (_debrisToRubble.Remove(did, out var unbornRub))
            {
                _staticRubble.Remove(unbornRub);
                if (GodotObject.IsInstanceValid(unbornRub.MeshNode))
                    unbornRub.MeshNode.QueueFree();
            }
        }

        for (int i = _activeShards.Count - 1; i >= 0; i--)
        {
            var slot = _activeShards[i];
            if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            {
                _activeShards.RemoveAt(i);
                continue;
            }

            if (!slot.Body.Visible)
            {
                _activeShards.RemoveAt(i);
                ReturnSlotToPool(slot);
                continue;
            }

            slot.Body.CollisionLayer = StructuralLayers.VoronoiShard;
            slot.Body.CollisionMask = StructuralLayers.ShardMask;
            slot.Body.Freeze = false;
            slot.Body.Sleeping = false;
            slot.PrevVelocity = slot.Body.LinearVelocity;
            slot.AudioCooldown = 0.14f;
            slot.SettleTimer = 0f;
        }

        for (int i = _staticRubble.Count - 1; i >= 0; i--)
        {
            var rub = _staticRubble[i];
            if (!GodotObject.IsInstanceValid(rub.MeshNode))
            {
                if (rub.DebrisId > 0) _debrisToRubble.Remove(rub.DebrisId);
                _staticRubble.RemoveAt(i);
                continue;
            }

            if (rub.HiddenForRewind || rub.AgeSinceConvertSec < 0f)
            {
                if (rub.RetiredByDissolve)
                {
                    _dissolvedRubbleCount = Math.Max(0, _dissolvedRubbleCount - 1);
                    rub.RetiredByDissolve = false;
                }
                if (rub.DebrisId > 0)
                {
                    _debrisToRubble.Remove(rub.DebrisId);
                    _recursiveCore.UnregisterPermanent(rub.DebrisId);
                }
                rub.MeshNode.QueueFree();
                _staticRubble.RemoveAt(i);
            }
        }
    }

    private void UpdateActiveShards(float dt, bool isRewinding)
    {
        bool nearBudget = _activeShards.Count >= (int)(_maxActiveShards * 0.85f);
        float settleRequiredSec = (_governorThrottled && nearBudget) ? 0.45f : 0.85f;
        float minAgeBeforeRubble = nearBudget ? 0.8f : 1.6f;
        IAudioEngine? audio = SandboxServices.Instance?.Audio;
        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
        IElementalFireEngine? fire = SandboxServices.Instance?.ElementalFire;
        ITestbedPlate? plate = SandboxServices.Instance?.TestbedPlate;
        float halfCore = StructuralMeshFactory.GetSolidCoreHalfExtent();
        int dustBudgetThisTick = 2;
        int digitizeBudgetThisTick = 3;

        _pendingCrushScratch.Clear();

        for (int i = _activeShards.Count - 1; i >= 0; i--)
        {
            var slot = _activeShards[i];
            if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            {
                _activeShards.RemoveAt(i);
                continue;
            }

            if (isRewinding)
            {
                slot.PrevVelocity = slot.Body.LinearVelocity;
                continue;
            }

            slot.AgeSec += dt;
            if (slot.AudioCooldown > 0f) slot.AudioCooldown -= dt;
            if (slot.EdgeDigitizeCooldown > 0f) slot.EdgeDigitizeCooldown -= dt;

            Vector3 shardPos = slot.Body.GlobalPosition;

            // Crisp hologram edge digitize bursts as tumbling shards cross past the solid concrete core frontier!
            if (plate != null && digitizeBudgetThisTick > 0
                && shardPos.Y > VoidParkY && shardPos.Y <= 12.0f
                && StructuralMeshFactory.IsPastHologramFrontier(shardPos, halfCore))
            {
                bool shouldEmit = !slot.TriggeredEdgeDigitize
                    || (slot.EdgeDigitizePulses < 2 && slot.EdgeDigitizeCooldown <= 0f && shardPos.Y < -1.2f);
                if (shouldEmit)
                {
                    slot.TriggeredEdgeDigitize = true;
                    slot.EdgeDigitizePulses++;
                    slot.EdgeDigitizeCooldown = 0.48f;
                    float fxScale = Mathf.Clamp(slot.BoundingRadius * 1.45f, 0.45f, 1.35f);
                    plate.SpawnDigitizeEffect(shardPos, fxScale);
                    digitizeBudgetThisTick--;
                }
            }

            // Void-fall parking below Y = -40m (retains body for 15s Hold-Ctrl+Z rewind!)
            if (shardPos.Y < VoidParkY)
            {
                _activeShards.RemoveAt(i);
                if (rewind != null)
                {
                    if (!slot.RegisteredWithRewind)
                    {
                        rewind.RegisterTrackedBody(slot.RewindBodyId, slot.Body, "shard");
                        slot.RegisteredWithRewind = true;
                    }
                    rewind.ParkVoidBody(slot.RewindBodyId, slot.Body);
                    slot.State = ShardState.VoidParked;
                    _voidParkedShards.Add(slot);
                }
                else
                {
                    ReturnSlotToPool(slot);
                }
                continue;
            }

            // Detect significant shard collision impact for throttled foley audio, subtle bounce dust & high-speed crush breaks!
            Vector3 curVel = slot.Body.LinearVelocity;
            if (slot.Body.GetContactCount() > 0)
            {
                float dv = (slot.PrevVelocity - curVel).Length();
                if (slot.AgeSec >= 0.22f && dv >= CrushImpactVelocityThreshold && slot.DebrisId > 0 && _pendingCrushScratch.Count < 8)
                {
                    float crushDmg = (dv - 9.5f) * 4.2f * Mathf.Max(0.45f, slot.RelativeMass * 2.4f);
                    _pendingCrushScratch.Add(new PendingCrushHit(slot.DebrisId, shardPos, crushDmg, dv * 0.55f));
                }

                if (slot.AudioCooldown <= 0f && dv >= ImpactVelocityThreshold)
                {
                    float energy = 0.5f * slot.RelativeMass * dv * dv;
                    if (energy >= 2.2f)
                    {
                        audio?.PlayImpact(new ImpactAudioEvent(
                            slot.AudioBankId,
                            StructuralMeshFactory.ToNum(shardPos),
                            energy,
                            IsShatter: false
                        ));
                        slot.AudioCooldown = ShardAudioCooldownSec;

                        if (fire != null && dustBudgetThisTick > 0 && dv >= 8.2f && energy >= 16.0f)
                        {
                            float dustIntensity = Mathf.Clamp(energy * 0.020f, 0.18f, 0.52f) * slot.DustIntensityScale;
                            if (dustIntensity >= 0.20f)
                            {
                                fire.SpawnDustPlume(
                                    shardPos + new Vector3(0f, 0.22f, 0f),
                                    Mathf.Clamp(0.85f + slot.BoundingRadius * 1.15f, 0.9f, 1.85f),
                                    dustIntensity,
                                    slot.DustTint
                                );
                                dustBudgetThisTick--;
                            }
                        }
                    }
                }
            }
            slot.PrevVelocity = curVel;

            // Convert settled shards into lightweight persistent static rubble (still recursively breakable via DebrisId!)
            if (!slot.Body.Freeze && shardPos.Y > -4.0f)
            {
                bool slowEnough = slot.Body.Sleeping ||
                                  (curVel.LengthSquared() < 0.12f && slot.Body.AngularVelocity.LengthSquared() < 0.24f);
                bool agedInPile = slot.AgeSec >= 5.5f && curVel.LengthSquared() < 0.75f;
                if (slowEnough || agedInPile)
                {
                    slot.SettleTimer += dt;

                    // Gravity realism: long splinters/frame bars that fell asleep balanced on end get a
                    // gentle topple so they lie down like real debris instead of standing bolt upright.
                    if (slot.TipAttempts < 2 && slot.SettleTimer >= 0.45f && IsBalancedUpright(slot))
                    {
                        ToppleUprightShard(slot);
                        continue;
                    }

                    if (agedInPile || (slot.SettleTimer >= settleRequiredSec && slot.AgeSec >= minAgeBeforeRubble))
                    {
                        _activeShards.RemoveAt(i);
                        ConvertShardToStaticRubble(slot);
                        continue;
                    }
                }
                else
                {
                    slot.SettleTimer = 0f;
                }
            }
        }

        // Flush deferred high-velocity crush breaks cleanly outside the active shard loop!
        if (!isRewinding && _pendingCrushScratch.Count > 0)
        {
            for (int c = 0; c < _pendingCrushScratch.Count; c++)
            {
                var hit = _pendingCrushScratch[c];
                if (_debrisToShard.TryGetValue(hit.DebrisId, out var slot) && slot.State == ShardState.Active)
                {
                    ApplyDamageToShardBody(slot.Body, hit.HitPos, hit.Damage, hit.Impulse);
                }
            }
            _pendingCrushScratch.Clear();
        }
    }

    private void UpdateVoidParkedShards(bool isRewinding)
    {
        for (int i = _voidParkedShards.Count - 1; i >= 0; i--)
        {
            var slot = _voidParkedShards[i];
            if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            {
                _voidParkedShards.RemoveAt(i);
                continue;
            }

            if (!isRewinding && slot.Body.Visible && !slot.Body.Freeze && slot.Body.GlobalPosition.Y > VoidUnparkY)
            {
                _voidParkedShards.RemoveAt(i);
                slot.State = ShardState.Active;
                slot.SettleTimer = 0f;
                slot.PrevVelocity = slot.Body.LinearVelocity;
                _activeShards.Add(slot);
            }
        }
    }

    private void UpdateShrinkingShards(float dt)
    {
        for (int i = _shrinkingShards.Count - 1; i >= 0; i--)
        {
            var slot = _shrinkingShards[i];
            if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            {
                _shrinkingShards.RemoveAt(i);
                continue;
            }

            slot.ShrinkTimer += dt;
            float remaining = 1.0f - slot.ShrinkTimer / Mathf.Max(0.02f, slot.ShrinkDuration);
            if (remaining <= 0.02f)
            {
                _shrinkingShards.RemoveAt(i);
                ReturnSlotToPool(slot);
            }
            else
            {
                // GOLDEN RULE: ONLY scale child MeshInstance3D, NEVER RigidBody3D or CollisionShape3D!
                slot.MeshNode.Scale = Vector3.One * remaining;
            }
        }
    }

    private void UpdateStaticRubble(float dt, bool isRewinding, float rewindDelta)
    {
        IElementalFireEngine? fire = isRewinding ? null : SandboxServices.Instance?.ElementalFire;
        int dissolveDustBudgetThisTick = 3;

        for (int i = _staticRubble.Count - 1; i >= 0; i--)
        {
            var rub = _staticRubble[i];
            if (!GodotObject.IsInstanceValid(rub.MeshNode))
            {
                if (rub.RetiredByDissolve) _dissolvedRubbleCount = Math.Max(0, _dissolvedRubbleCount - 1);
                if (rub.DebrisId > 0) _debrisToRubble.Remove(rub.DebrisId);
                _staticRubble.RemoveAt(i);
                continue;
            }

            if (isRewinding)
            {
                rub.AgeSinceConvertSec -= rewindDelta;
                if (rub.AgeSinceConvertSec < 0f)
                {
                    if (rub.RetiredByDissolve)
                    {
                        rub.RetiredByDissolve = false;
                        _dissolvedRubbleCount = Math.Max(0, _dissolvedRubbleCount - 1);
                    }
                    rub.HiddenForRewind = true;
                    rub.MeshNode.Visible = false;
                    continue;
                }

                // Reverse delayed dust dissolution cleanly so faded debris re-materializes during Time Rewind!
                if (rub.RetiredByDissolve)
                {
                    rub.AgeSinceDissolveSec -= rewindDelta;
                    if (rub.AgeSinceDissolveSec <= 0f)
                    {
                        float overshoot = -rub.AgeSinceDissolveSec;
                        rub.AgeSinceDissolveSec = 0f;
                        rub.RetiredByDissolve = false;
                        _dissolvedRubbleCount = Math.Max(0, _dissolvedRubbleCount - 1);
                        rub.DissolvingToDust = true;
                        rub.Shrinking = true;
                        rub.ShrinkTimer = Mathf.Max(0f, rub.ShrinkDuration - overshoot);
                        if (!rub.RetiredByBreak && !rub.HiddenForRewind)
                        {
                            rub.MeshNode.Visible = true;
                        }
                    }
                }

                if (rub.Shrinking && rub.DissolvingToDust)
                {
                    rub.ShrinkTimer -= rewindDelta;
                    if (rub.ShrinkTimer <= 0f)
                    {
                        rub.ShrinkTimer = 0f;
                        rub.Shrinking = false;
                        rub.DissolvingToDust = false;
                        rub.EmittedDissolveDust = false;
                        rub.EmittedDissolveDustMid = false;
                        rub.MeshNode.Scale = Vector3.One;
                        rub.MeshNode.GlobalPosition = rub.BasePosition;
                        rub.MeshNode.SetInstanceShaderParameter("u_damage_ratio", rub.IsGlassPane ? 0.55f : 0.35f);
                        rub.MeshNode.SetInstanceShaderParameter("u_soot", rub.SootAmount);
                    }
                    else
                    {
                        float p = Mathf.Clamp(rub.ShrinkTimer / Mathf.Max(0.05f, rub.ShrinkDuration), 0f, 1f);
                        float ease = p * p * (3f - 2f * p);
                        float remain = Mathf.Clamp(1.0f - ease, 0.02f, 1f);
                        rub.MeshNode.Scale = new Vector3(remain, remain * (1.0f - 0.35f * ease), remain);
                        rub.MeshNode.GlobalPosition = new Vector3(
                            rub.BasePosition.X,
                            rub.BasePosition.Y - rub.BoundingRadius * 0.35f * ease,
                            rub.BasePosition.Z
                        );
                    }
                }
                continue;
            }

            if (rub.RetiredByBreak) continue;

            if (rub.RetiredByDissolve)
            {
                rub.AgeSinceDissolveSec += dt;
                if (rub.AgeSinceDissolveSec >= 16.0f)
                {
                    _dissolvedRubbleCount = Math.Max(0, _dissolvedRubbleCount - 1);
                    if (rub.DebrisId > 0)
                    {
                        _debrisToRubble.Remove(rub.DebrisId);
                        _recursiveCore.UnregisterPermanent(rub.DebrisId);
                    }
                    rub.MeshNode.QueueFree();
                    _staticRubble.RemoveAt(i);
                }
                continue;
            }

            rub.AgeSinceConvertSec += dt;

            // After sitting on the ground for a while, settled debris organically turns into soft rising dust and fades out!
            if (!rub.Shrinking && !rub.HiddenForRewind && rub.AgeSinceConvertSec >= rub.DustFadeDelaySec)
            {
                rub.DissolvingToDust = true;
                rub.Shrinking = true;
                rub.ShrinkTimer = 0f;
                rub.ShrinkDuration = 1.80f;
                rub.EmittedDissolveDust = false;
                rub.EmittedDissolveDustMid = false;
            }

            if (!rub.Shrinking) continue;

            rub.ShrinkTimer += dt;
            if (rub.DissolvingToDust)
            {
                float p = Mathf.Clamp(rub.ShrinkTimer / Mathf.Max(0.05f, rub.ShrinkDuration), 0f, 1f);
                float ease = p * p * (3f - 2f * p);

                if (fire != null && dissolveDustBudgetThisTick > 0)
                {
                    if (!rub.EmittedDissolveDust && p >= 0.06f)
                    {
                        rub.EmittedDissolveDust = true;
                        float wispRad = Mathf.Clamp(rub.BoundingRadius * 1.55f, 0.65f, 1.55f);
                        fire.InjectPulverizeDust(rub.BasePosition + new Vector3(0f, 0.12f, 0f), wispRad, rub.MaterialId, intensity: 0.42f);
                        dissolveDustBudgetThisTick--;
                    }
                    else if (!rub.EmittedDissolveDustMid && p >= 0.52f && rub.BoundingRadius >= 0.16f)
                    {
                        rub.EmittedDissolveDustMid = true;
                        float wispRad = Mathf.Clamp(rub.BoundingRadius * 1.25f, 0.60f, 1.25f);
                        fire.InjectPulverizeDust(rub.BasePosition + new Vector3(0f, 0.16f, 0f), wispRad, rub.MaterialId, intensity: 0.28f);
                        dissolveDustBudgetThisTick--;
                    }
                }

                if (p >= 0.99f)
                {
                    rub.Shrinking = false;
                    rub.RetiredByDissolve = true;
                    rub.AgeSinceDissolveSec = 0f;
                    rub.MeshNode.Visible = false;
                    _dissolvedRubbleCount++;
                    WakeDebrisNear(rub.BasePosition, Mathf.Max(1.0f, rub.BoundingRadius * 2.0f + 0.6f));
                }
                else
                {
                    float remain = Mathf.Clamp(1.0f - ease, 0.02f, 1f);
                    rub.MeshNode.Scale = new Vector3(remain, remain * (1.0f - 0.35f * ease), remain);
                    rub.MeshNode.GlobalPosition = new Vector3(
                        rub.BasePosition.X,
                        rub.BasePosition.Y - rub.BoundingRadius * 0.35f * ease,
                        rub.BasePosition.Z
                    );
                    rub.MeshNode.SetInstanceShaderParameter("u_damage_ratio", Mathf.Lerp(rub.IsGlassPane ? 0.55f : 0.35f, 1.0f, ease));
                    rub.MeshNode.SetInstanceShaderParameter("u_soot", Mathf.Min(1.0f, rub.SootAmount + 0.25f * ease));
                }
                continue;
            }

            float remaining = 1.0f - rub.ShrinkTimer / Mathf.Max(0.02f, rub.ShrinkDuration);
            if (remaining <= 0.02f)
            {
                if (rub.DebrisId > 0)
                {
                    _debrisToRubble.Remove(rub.DebrisId);
                    _recursiveCore.UnregisterPermanent(rub.DebrisId);
                }
                Vector3 culledPos = rub.MeshNode.GlobalPosition;
                float culledRadius = rub.BoundingRadius;
                rub.MeshNode.QueueFree();
                _staticRubble.RemoveAt(i);
                WakeDebrisNear(culledPos, Mathf.Max(1.0f, culledRadius * 2.0f + 0.6f));
            }
            else
            {
                rub.MeshNode.Scale = Vector3.One * remaining;
            }
        }

        if (!isRewinding)
        {
            CheckStaticRubbleSupport();
        }
    }

    private static float ComputeRubbleDustDelaySec(DebrisBreakStage stage, int debrisId, Vector3 worldPos)
    {
        uint h = (uint)(debrisId * 73856093) ^ (uint)(Mathf.RoundToInt(worldPos.X * 19f) * 19349663) ^ (uint)(Mathf.RoundToInt(worldPos.Z * 19f) * 83492791);
        float jitter = (h % 1000u) / 1000.0f; // deterministic [0..1)
        return stage switch
        {
            DebrisBreakStage.MicroCrumb => 2.0f + jitter * 1.5f,     // 2.0 - 3.5s after settling (~4.5 - 6.5s total)
            DebrisBreakStage.SecondaryShard => 3.0f + jitter * 1.8f, // 3.0 - 4.8s after settling (~5.5 - 7.5s total)
            _ => 3.8f + jitter * 2.4f                                // 3.8 - 6.2s after settling (~6.5 - 9.0s total)
        };
    }

    private void ConvertShardToStaticRubble(ShardSlot slot)
    {
        int transferredDebrisId = slot.DebrisId;
        if (GodotObject.IsInstanceValid(slot.Body) && slot.MeshNode.Mesh != null)
        {
            Vector3 worldPos = slot.Body.GlobalPosition;
            var rubbleMesh = new MeshInstance3D
            {
                Mesh = slot.MeshNode.Mesh,
                GlobalTransform = slot.Body.GlobalTransform,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On
            };
            int surfCount = slot.MeshNode.Mesh.GetSurfaceCount();
            for (int s = 0; s < surfCount; s++)
            {
                rubbleMesh.SetSurfaceOverrideMaterial(s, slot.MeshNode.GetSurfaceOverrideMaterial(s));
            }
            _rubbleRoot.AddChild(rubbleMesh);
            StructuralMeshFactory.ApplyInstanceThermalStress(
                rubbleMesh,
                slot.CharAmount,
                slot.SootAmount,
                slot.Wetness,
                stressRatio: 0f,
                localTriplanar: true,
                damageRatio: slot.IsGlassPane ? 0.55f : 0.35f,
                localTriplanarOffset: slot.LocalOffset
            );

            var rub = new RubbleSlot
            {
                MeshNode = rubbleMesh,
                DebrisId = transferredDebrisId,
                BreakStage = slot.BreakStage,
                MaterialId = slot.MaterialId,
                IsGlassPane = slot.IsGlassPane,
                SurfaceRoles = slot.SurfaceRoles,
                LocalOffset = slot.LocalOffset,
                CharAmount = slot.CharAmount,
                SootAmount = slot.SootAmount,
                Wetness = slot.Wetness,
                BoundingRadius = slot.BoundingRadius,
                BasePosition = worldPos,
                DustFadeDelaySec = ComputeRubbleDustDelaySec(slot.BreakStage, transferredDebrisId, worldPos),
                DissolvingToDust = false,
                RetiredByDissolve = false,
                AgeSinceDissolveSec = 0f,
                EmittedDissolveDust = false,
                EmittedDissolveDustMid = false,
                Shape = slot.ShapeNode.Shape,
                AudioBankId = slot.AudioBankId,
                DustTint = slot.DustTint,
                DustIntensityScale = slot.DustIntensityScale,
                RelativeMass = slot.RelativeMass,
                BodyMass = slot.Body.Mass,
                LinearDamp = slot.Body.LinearDamp,
                AngularDamp = slot.Body.AngularDamp,
                ReviveCount = slot.ReviveCount,
                NeedsSupportCheck = true,
                AgeSinceConvertSec = 0f,
                HiddenForRewind = false,
                RetiredByBreak = false
            };
            _staticRubble.Add(rub);

            // Transfer DebrisId ownership from active shard to resting rubble so explosions & tools can still shatter it!
            if (transferredDebrisId > 0)
            {
                _debrisToShard.Remove(transferredDebrisId);
                _debrisToRubble[transferredDebrisId] = rub;
                _recursiveCore.UpdatePosition(transferredDebrisId, StructuralMeshFactory.ToNum(worldPos));
                slot.DebrisId = 0;
            }

            EnforceRubbleBudget();
        }

        ReturnSlotToPool(slot);
    }

    // -------------------------------------------------------------------------
    // Gravity realism: support re-validation for static rubble & upright toppling
    // -------------------------------------------------------------------------

    private void CheckStaticRubbleSupport()
    {
        int n = _staticRubble.Count;
        if (n == 0) return;

        PhysicsDirectSpaceState3D? space = GetWorld3D()?.DirectSpaceState;
        if (space == null) return;

        _reviveScratch.Clear();

        // 1. Pieces explicitly flagged because something near them vanished (burned, shattered, destroyed).
        int flaggedBudget = RubbleSupportFlaggedPerTick;
        for (int i = 0; i < n && flaggedBudget > 0; i++)
        {
            var rub = _staticRubble[i];
            if (!rub.NeedsSupportCheck) continue;
            rub.NeedsSupportCheck = false;
            flaggedBudget--;
            if (!IsRubbleSupported(space, rub)) _reviveScratch.Add(rub);
        }

        // 2. Slow round-robin sweep catches supports that disappeared through any other path
        //    (islands sliding away, props knocked out, structure removed by tools, etc.).
        int sweep = Math.Min(RubbleSupportRoundRobinPerTick, n);
        for (int k = 0; k < sweep; k++)
        {
            if (_rubbleSupportCursor >= n) _rubbleSupportCursor = 0;
            var rub = _staticRubble[_rubbleSupportCursor++];
            if (rub.ReviveCount >= MaxRevivalsForRoundRobin) continue;
            if (_reviveScratch.Contains(rub)) continue;
            if (!IsRubbleSupported(space, rub)) _reviveScratch.Add(rub);
        }

        for (int i = 0; i < _reviveScratch.Count; i++)
        {
            ReviveRubbleAsShard(_reviveScratch[i]);
        }
        _reviveScratch.Clear();
    }

    private bool IsRubbleSupported(PhysicsDirectSpaceState3D space, RubbleSlot rub)
    {
        // Pieces mid-shrink, retired, dissolved, hidden for rewind or just converted are left alone.
        if (rub.Shrinking || rub.RetiredByBreak || rub.RetiredByDissolve || rub.HiddenForRewind || !GodotObject.IsInstanceValid(rub.MeshNode))
            return true;
        if (!rub.MeshNode.Visible) return true;

        Transform3D xf = rub.MeshNode.GlobalTransform;
        Vector3 center = xf.Origin;
        if (center.Y < -4.0f) return true; // already in the void-fall zone; nothing to do

        // A. Exact test: sweep the piece's own convex collision shape a few cm downward.
        if (rub.Shape != null)
        {
            _supportShapeQuery ??= new PhysicsShapeQueryParameters3D
            {
                CollideWithAreas = false,
                CollideWithBodies = true,
                Margin = 0.02f
            };
            _supportShapeQuery.Shape = rub.Shape;
            _supportShapeQuery.Transform = new Transform3D(xf.Basis, center + new Vector3(0f, -0.07f, 0f));
            _supportShapeQuery.CollisionMask = RubbleSupportMask;
            var hits = space.IntersectShape(_supportShapeQuery, 1);
            if (hits.Count > 0) return true;
        }

        // B. Cheap fallback / supplement: a downward ray just past the piece's extent.
        _supportRayQuery ??= new PhysicsRayQueryParameters3D
        {
            CollideWithAreas = false,
            CollideWithBodies = true,
            HitFromInside = true
        };
        _supportRayQuery.From = center + new Vector3(0f, 0.05f, 0f);
        _supportRayQuery.To = center - new Vector3(0f, rub.BoundingRadius + 0.30f, 0f);
        _supportRayQuery.CollisionMask = RubbleSupportMask;
        var ray = space.IntersectRay(_supportRayQuery);
        if (ray.Count > 0) return true;

        // C. Rubble has no collider, so explicitly accept "resting on another settled rubble piece".
        for (int i = 0; i < _staticRubble.Count; i++)
        {
            var other = _staticRubble[i];
            if (ReferenceEquals(other, rub) || other.Shrinking || other.RetiredByBreak || other.RetiredByDissolve || other.HiddenForRewind) continue;
            if (!GodotObject.IsInstanceValid(other.MeshNode) || !other.MeshNode.Visible) continue;

            Vector3 op = other.MeshNode.GlobalPosition;
            float dy = center.Y - op.Y;
            float reach = rub.BoundingRadius + other.BoundingRadius;
            if (dy <= 0.02f || dy > reach + 0.15f) continue;
            float dx = center.X - op.X;
            float dz = center.Z - op.Z;
            float horizLimit = Mathf.Max(0.25f, reach * 0.75f);
            if (dx * dx + dz * dz < horizLimit * horizLimit) return true;
        }

        return false;
    }

    /// <summary>
    /// Turns an orphaned static rubble mesh back into a live Jolt rigid body (same mesh, shape, materials,
    /// thermal char state and DebrisId) so it drops under gravity and can settle again further down.
    /// </summary>
    private void ReviveRubbleAsShard(RubbleSlot rub)
    {
        if (!GodotObject.IsInstanceValid(rub.MeshNode) || rub.MeshNode.Mesh == null) return;
        int idx = _staticRubble.IndexOf(rub);
        if (idx < 0) return;

        EnforceActiveBudget(1);
        ShardSlot slot = AcquireShardSlot();
        if (slot == null) return;

        Transform3D rawXf = rub.MeshNode.GlobalTransform;
        Transform3D xf = new(rawXf.Basis.Orthonormalized(), rawXf.Origin);
        var mat = _catalog.GetMaterial(rub.MaterialId);

        slot.State = ShardState.Active;
        slot.RewindBodyId = _nextShardBodyId++;
        slot.DebrisId = rub.DebrisId;
        slot.BreakStage = rub.BreakStage;
        slot.MaterialId = rub.MaterialId;
        slot.AudioBankId = rub.AudioBankId;
        slot.IsGlassPane = rub.IsGlassPane;
        slot.SurfaceRoles = rub.SurfaceRoles;
        slot.DustTint = rub.DustTint;
        slot.DustIntensityScale = rub.DustIntensityScale;
        slot.RelativeMass = rub.RelativeMass;
        slot.BoundingRadius = Mathf.Max(0.05f, rub.BoundingRadius);
        slot.LocalOffset = rub.LocalOffset;
        slot.CharAmount = rub.CharAmount;
        slot.SootAmount = rub.SootAmount;
        slot.Wetness = rub.Wetness;
        slot.AgeSec = 0f;
        slot.SettleTimer = 0f;
        slot.ShrinkTimer = 0f;
        slot.AudioCooldown = 0.10f;
        slot.TriggeredEdgeDigitize = false;
        slot.EdgeDigitizeCooldown = 0f;
        slot.EdgeDigitizePulses = 0;
        slot.TipAttempts = 0;
        slot.ReviveCount = rub.ReviveCount + 1;

        slot.MeshNode.Mesh = rub.MeshNode.Mesh;
        int surfCount = rub.MeshNode.Mesh.GetSurfaceCount();
        for (int s = 0; s < surfCount; s++)
        {
            slot.MeshNode.SetSurfaceOverrideMaterial(s, rub.MeshNode.GetSurfaceOverrideMaterial(s));
        }
        slot.MeshNode.Scale = Vector3.One;
        StructuralMeshFactory.ApplyInstanceThermalStress(
            slot.MeshNode,
            rub.CharAmount,
            rub.SootAmount,
            rub.Wetness,
            stressRatio: 0f,
            localTriplanar: true,
            damageRatio: rub.IsGlassPane ? 0.55f : 0.35f,
            localTriplanarOffset: rub.LocalOffset
        );

        // GOLDEN RULE: never scale bodies/shapes. Fall back to a unit box sized from the bounding radius.
        Shape3D? shape = rub.Shape;
        if (shape == null)
        {
            float e = Mathf.Clamp(rub.BoundingRadius * 1.1f, 0.08f, 1.6f);
            shape = new BoxShape3D { Size = new Vector3(e, e * 0.6f, e) };
        }
        slot.ShapeNode.Shape = shape;
        slot.ShapeNode.Scale = Vector3.One;

        slot.Body.Mass = Mathf.Max(0.8f, rub.BodyMass);
        slot.Body.LinearDamp = rub.LinearDamp;
        slot.Body.AngularDamp = rub.AngularDamp;
        slot.Body.GlobalTransform = xf;
        slot.Body.Scale = Vector3.One;
        slot.Body.ResetPhysicsInterpolation();
        slot.Body.CollisionLayer = StructuralLayers.VoronoiShard;
        slot.Body.CollisionMask = StructuralLayers.ShardMask;
        slot.Body.Freeze = false;
        slot.Body.Sleeping = false;
        slot.Body.Visible = true;
        slot.Body.SetMeta("material_id", mat.Id);
        slot.Body.SetMeta("is_voronoi_shard", true);
        slot.Body.SetMeta("debris_id", slot.DebrisId);
        slot.Body.SetMeta("break_stage", (int)slot.BreakStage);

        // Tiny downward nudge + slight tumble so the drop reads as gravity, not teleporting.
        Vector3 startVel = new(0f, -0.6f, 0f);
        slot.Body.LinearVelocity = startVel;
        slot.Body.AngularVelocity = new Vector3(
            ((float)_rng.NextDouble() - 0.5f) * 1.6f,
            ((float)_rng.NextDouble() - 0.5f) * 0.8f,
            ((float)_rng.NextDouble() - 0.5f) * 1.6f
        );
        slot.PrevVelocity = startVel;

        if (slot.DebrisId > 0)
        {
            _debrisToRubble.Remove(slot.DebrisId);
            _debrisToShard[slot.DebrisId] = slot;
        }
        _bodyIdToShard[slot.Body.GetInstanceId()] = slot;

        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind != null && !rewind.IsRewinding)
        {
            rewind.RegisterTrackedBody(slot.RewindBodyId, slot.Body, "sub_shard");
            slot.RegisteredWithRewind = true;
        }
        else
        {
            slot.RegisteredWithRewind = false;
        }

        _activeShards.Add(slot);

        rub.MeshNode.QueueFree();
        _staticRubble.RemoveAt(idx);

        // Anything stacked on this piece loses its support too.
        WakeDebrisNear(xf.Origin, Mathf.Max(1.0f, rub.BoundingRadius * 2.0f + 0.6f));
    }

    private static bool IsBalancedUpright(ShardSlot slot)
    {
        if (slot.MeshNode.Mesh == null || slot.BoundingRadius < 0.12f) return false;

        Vector3 size = slot.MeshNode.Mesh.GetAabb().Size;
        int longAxis = 0;
        if (size.Y > size[longAxis]) longAxis = 1;
        if (size.Z > size[longAxis]) longAxis = 2;
        float longest = size[longAxis];
        float second = 0f;
        for (int a = 0; a < 3; a++)
        {
            if (a != longAxis) second = Mathf.Max(second, size[a]);
        }
        if (longest < 0.25f || longest < second * 1.8f) return false;

        Vector3 axisWorld = slot.Body.GlobalTransform.Basis[longAxis].Normalized();
        return Mathf.Abs(axisWorld.Dot(Vector3.Up)) > 0.82f;
    }

    private void ToppleUprightShard(ShardSlot slot)
    {
        slot.TipAttempts++;
        slot.SettleTimer = 0f;

        Vector3 size = slot.MeshNode.Mesh!.GetAabb().Size;
        float halfLen = Mathf.Max(size.X, Mathf.Max(size.Y, size.Z)) * 0.5f;
        float ang = (float)_rng.NextDouble() * Mathf.Tau;
        Vector3 pushDir = new(Mathf.Cos(ang), 0f, Mathf.Sin(ang));

        slot.Body.Sleeping = false;
        // Push sideways at the top of the piece so it rotates over its base like a falling plank.
        slot.Body.ApplyImpulse(pushDir * slot.Body.Mass * 0.9f, new Vector3(0f, halfLen * 0.9f, 0f));
    }

    private void BeginShardShrinkCull(ShardSlot slot, bool accelerated)
    {
        if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            return;

        WakeDebrisNear(slot.Body.GlobalPosition, Mathf.Max(1.0f, slot.BoundingRadius * 2.0f + 0.6f));

        UnregisterRewindIfNeeded(slot);

        if (slot.DebrisId > 0)
        {
            _debrisToShard.Remove(slot.DebrisId);
            _recursiveCore.UnregisterPermanent(slot.DebrisId);
            slot.DebrisId = 0;
        }
        _bodyIdToShard.Remove(slot.Body.GetInstanceId());

        // GOLDEN RULE: disable collision layer/mask + freeze FIRST, then shrink ONLY child MeshInstance3D!
        slot.Body.CollisionLayer = 0;
        slot.Body.CollisionMask = 0;
        slot.Body.FreezeMode = RigidBody3D.FreezeModeEnum.Kinematic;
        slot.Body.Freeze = true;
        slot.Body.LinearVelocity = Vector3.Zero;
        slot.Body.AngularVelocity = Vector3.Zero;
        slot.Body.Sleeping = true;

        slot.State = ShardState.Shrinking;
        slot.ShrinkTimer = 0f;
        slot.ShrinkDuration = (accelerated || _governorThrottled) ? 0.12f : 0.35f;
        _shrinkingShards.Add(slot);
    }

    private void EnforceActiveBudget(int incomingCount)
    {
        int overflow = (_activeShards.Count + incomingCount) - _maxActiveShards;
        if (overflow <= 0) return;

        int toCull = Math.Min(overflow, _activeShards.Count);
        for (int i = 0; i < toCull; i++)
        {
            var oldest = _activeShards[0];
            _activeShards.RemoveAt(0);
            BeginShardShrinkCull(oldest, accelerated: _governorThrottled);
        }
    }

    private void EnforceRubbleBudget()
    {
        int nonShrinking = 0;
        for (int i = 0; i < _staticRubble.Count; i++)
        {
            if (!_staticRubble[i].Shrinking && !_staticRubble[i].RetiredByBreak && !_staticRubble[i].RetiredByDissolve) nonShrinking++;
        }

        int overflow = nonShrinking - _maxStaticRubble;
        if (overflow <= 0) return;

        for (int i = 0; i < _staticRubble.Count && overflow > 0; i++)
        {
            var rub = _staticRubble[i];
            if (!rub.Shrinking && !rub.RetiredByBreak && !rub.RetiredByDissolve)
            {
                rub.Shrinking = true;
                rub.ShrinkTimer = 0f;
                rub.ShrinkDuration = _governorThrottled ? 0.14f : 0.35f;
                overflow--;
            }
        }
    }

    public void ApplyBlastImpulse(BlastEvent blast)
    {
        Vector3 origin = StructuralMeshFactory.ToGodot(blast.WorldOrigin);
        float radius = Mathf.Max(0.5f, blast.Radius * 1.25f);

        // First recursively break existing rubble & chunks inside the blast wave into smaller solid shards!
        if (blast.StructuralDamage > 1.0f)
        {
            ApplyDamageToDebrisAt(
                origin,
                blast.Radius * 1.15f,
                blast.StructuralDamage * 0.65f,
                blast.Impulse * 0.45f,
                allowInstantPulverize: false
            );
        }

        float radiusSq = radius * radius;
        for (int i = 0; i < _activeShards.Count; i++)
        {
            var slot = _activeShards[i];
            if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.Freeze) continue;

            Vector3 delta = slot.Body.GlobalPosition - origin;
            float distSq = delta.LengthSquared();
            if (distSq > radiusSq) continue;

            float dist = Mathf.Sqrt(distSq);
            float falloff = Mathf.Clamp(1.0f - dist / radius, 0f, 1f);
            Vector3 dir = dist > 0.01f ? delta / dist : Vector3.Up;
            dir = (dir + new Vector3(0f, 0.35f, 0f)).Normalized();

            float impulseMag = blast.Impulse * falloff * 0.45f;
            slot.Body.Sleeping = false;
            slot.Body.ApplyCentralImpulse(dir * Mathf.Min(impulseMag, slot.Body.Mass * 32f));
            slot.SettleTimer = 0f;
        }
    }

    public void ApplyFluidImpulseAt(Vector3 worldPos, Vector3 velocity, float strength)
    {
        const float radiusSq = 2.6f * 2.6f;
        Vector3 pushDir = velocity.LengthSquared() > 0.01f ? velocity.Normalized() : Vector3.Forward;

        for (int i = 0; i < _activeShards.Count; i++)
        {
            var slot = _activeShards[i];
            if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.Freeze) continue;

            float distSq = slot.Body.GlobalPosition.DistanceSquaredTo(worldPos);
            if (distSq > radiusSq) continue;

            float falloff = 1.0f - Mathf.Sqrt(distSq) / 2.6f;
            float force = Mathf.Min(strength * falloff * 0.35f, slot.Body.Mass * 14f);
            slot.Body.Sleeping = false;
            slot.Body.ApplyCentralImpulse((pushDir + new Vector3(0f, 0.12f, 0f)) * force);
            slot.SettleTimer = 0f;
        }
    }

    public void ClearTinyShards()
    {
        for (int i = _activeShards.Count - 1; i >= 0; i--)
        {
            var slot = _activeShards[i];
            if (slot.BoundingRadius <= TinyShardRadiusThreshold || slot.SettleTimer > 0.25f)
            {
                _activeShards.RemoveAt(i);
                BeginShardShrinkCull(slot, accelerated: true);
            }
        }

        for (int i = 0; i < _staticRubble.Count; i++)
        {
            var rub = _staticRubble[i];
            if (!rub.Shrinking && !rub.RetiredByDissolve && !rub.RetiredByBreak)
            {
                rub.Shrinking = true;
                rub.ShrinkTimer = 0f;
                rub.ShrinkDuration = 0.18f;
            }
        }
    }

    public void ClearAll(bool clearRubble = true)
    {
        for (int i = _activeShards.Count - 1; i >= 0; i--)
        {
            ReturnSlotToPool(_activeShards[i]);
        }
        _activeShards.Clear();

        for (int i = _shrinkingShards.Count - 1; i >= 0; i--)
        {
            ReturnSlotToPool(_shrinkingShards[i]);
        }
        _shrinkingShards.Clear();

        for (int i = _voidParkedShards.Count - 1; i >= 0; i--)
        {
            ReturnSlotToPool(_voidParkedShards[i]);
        }
        _voidParkedShards.Clear();

        for (int i = _retiredRewindShards.Count - 1; i >= 0; i--)
        {
            ReturnSlotToPool(_retiredRewindShards[i]);
        }
        _retiredRewindShards.Clear();

        _debrisToShard.Clear();
        _bodyIdToShard.Clear();

        if (clearRubble)
        {
            for (int i = 0; i < _staticRubble.Count; i++)
            {
                if (GodotObject.IsInstanceValid(_staticRubble[i].MeshNode))
                {
                    _staticRubble[i].MeshNode.QueueFree();
                }
            }
            _staticRubble.Clear();
            _debrisToRubble.Clear();
            _dissolvedRubbleCount = 0;
            _recursiveCore?.ClearAll();
            _simTime = 0f;
        }
    }

    public void RefreshMaterials(SandboxDataCatalog catalog)
    {
        _catalog = catalog;

        for (int i = 0; i < _activeShards.Count; i++)
        {
            var slot = _activeShards[i];
            if (!GodotObject.IsInstanceValid(slot.MeshNode)) continue;
            var spec = catalog.GetMaterial(slot.MaterialId);
            StructuralMeshFactory.ApplySurfaceMaterials(slot.MeshNode, slot.SurfaceRoles, spec, slot.IsGlassPane);
        }

        for (int i = 0; i < _staticRubble.Count; i++)
        {
            var rub = _staticRubble[i];
            if (!GodotObject.IsInstanceValid(rub.MeshNode)) continue;
            var spec = catalog.GetMaterial(rub.MaterialId);
            StructuralMeshFactory.ApplySurfaceMaterials(rub.MeshNode, rub.SurfaceRoles, spec, rub.IsGlassPane);
        }
    }

    // -------------------------------------------------------------------------
    // Pool Slot Management
    // -------------------------------------------------------------------------

    private void PrewarmPool(int count)
    {
        for (int i = 0; i < count; i++)
        {
            _freePool.Push(CreatePooledShardSlot());
        }
    }

    private ShardSlot AcquireShardSlot()
    {
        while (_freePool.Count > 0)
        {
            var slot = _freePool.Pop();
            if (GodotObject.IsInstanceValid(slot.Body) && !slot.Body.IsQueuedForDeletion())
            {
                slot.TipAttempts = 0;
                slot.ReviveCount = 0;
                return slot;
            }
        }

        return CreatePooledShardSlot();
    }

    private ShardSlot CreatePooledShardSlot()
    {
        var body = new RigidBody3D
        {
            Name = "VoronoiShard",
            CollisionLayer = 0,
            CollisionMask = 0,
            FreezeMode = RigidBody3D.FreezeModeEnum.Kinematic,
            Freeze = true,
            Visible = false,
            ContactMonitor = true,
            MaxContactsReported = 2,
            LinearDamp = 0.10f,
            AngularDamp = 0.16f,
            PhysicsMaterialOverride = new PhysicsMaterial
            {
                Friction = 0.88f,
                Bounce = 0.04f
            },
            CanSleep = true
        };
        body.AddToGroup("voronoi_shard");

        var meshNode = new MeshInstance3D
        {
            Name = "ShardMesh",
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        var shapeNode = new CollisionShape3D
        {
            Name = "ShardShape"
        };

        body.AddChild(meshNode);
        body.AddChild(shapeNode);
        _activeRoot.AddChild(body);

        return new ShardSlot
        {
            Body = body,
            MeshNode = meshNode,
            ShapeNode = shapeNode,
            State = ShardState.Pooled
        };
    }

    private void ReturnSlotToPool(ShardSlot slot)
    {
        UnregisterRewindIfNeeded(slot);

        if (slot.DebrisId > 0)
        {
            _debrisToShard.Remove(slot.DebrisId);
            slot.DebrisId = 0;
        }

        if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            return;

        _bodyIdToShard.Remove(slot.Body.GetInstanceId());

        slot.Body.CollisionLayer = 0;
        slot.Body.CollisionMask = 0;
        slot.Body.FreezeMode = RigidBody3D.FreezeModeEnum.Kinematic;
        slot.Body.Freeze = true;
        slot.Body.LinearVelocity = Vector3.Zero;
        slot.Body.AngularVelocity = Vector3.Zero;
        slot.Body.Sleeping = true;
        slot.Body.Visible = false;

        // Restore child mesh scale to 1.0 (Body and Shape were never scaled!)
        slot.MeshNode.Scale = Vector3.One;
        slot.MeshNode.Mesh = null;
        slot.ShapeNode.Shape = null;

        slot.State = ShardState.Pooled;
        _freePool.Push(slot);
    }

    private static void UnregisterRewindIfNeeded(ShardSlot slot)
    {
        if (slot.RegisteredWithRewind)
        {
            SandboxServices.Instance?.TimeRewind?.UnregisterTrackedBody(slot.RewindBodyId);
            slot.RegisteredWithRewind = false;
        }
    }
}
