using System;
using System.Collections.Generic;
using System.Numerics;
using DestructionSandbox.Data;

namespace DestructionSandbox.Structural;

public enum DebrisBreakStage : byte
{
    PrimaryChunk = 1,    // Stage 1: Texture-aligned fracture chunk from broken intact building piece
    SecondaryShard = 2,  // Stage 2: Half-bricks, short splinters, broken concrete chunks (0.52-0.62x)
    MicroCrumb = 3,      // Stage 3: Tiny crumbling chips/gravel fragments (0.40-0.50x)
    Pulverized = 4       // Stage 4: NOTHING SOLID LEFT — dissolved into billowing material dust cloud!
}

public enum DebrisOutcomeKind : byte
{
    Damaged = 0,          // Still alive at current stage (reduced HP)
    SplitToNextStage = 1, // Retired parent, spawned 2-3 smaller sub-shards at Stage+1
    PulverizedToDust = 2  // Retired/vanished completely — ZERO solid pieces left, pure dust!
}

public readonly record struct PulverizeDustEvent(
    int DebrisId,
    Vector3 WorldPos,
    float Radius,
    string MaterialId,
    float Intensity,
    DebrisBreakStage FromStage,
    bool WasPurePulverize
);

public readonly record struct SubShardSpawnEvent(
    int ParentId,
    int ChildId,
    DebrisBreakStage Stage,
    string MaterialId,
    Vector3 WorldPos,
    float ScaleFactor,
    float Radius,
    float MaxHp,
    int ChildIndex,
    int ChildCount
);

public struct DebrisRecord
{
    public int Id;
    public int ParentId;
    public DebrisBreakStage Stage;
    public string MaterialId;
    public Vector3 WorldPos;
    public float Radius;
    public float ScaleFactor;
    public float Hp;
    public float MaxHp;
    public bool IsFlammable;
    public float BurnDamageRate;
    public float BornAtTime;
    public float RetiredAtTime; // < 0 while alive; >= 0 when split or pulverized (retained for 15s rewind)
    public bool WasPulverized;
    public bool Active;
}

/// <summary>
/// Pure C# (zero Godot dependency) multi-stage recursive fracture &amp; pulverization state core.
/// Drives progressive breakdown:
///   Stage 1 (PrimaryChunk) -> Stage 2 (SecondaryShard, 2-3x) -> Stage 3 (MicroCrumb, 2-3x) -> Stage 4 (Pulverized Dust, 0 solid left!)
/// Supports overwhelming blast fast-track to pure dust, flammable wood shard burn-down to ash/dust,
/// and lossless 15-second continuous Time Rewind restoration (dust -> crumbs -> sub-shards -> primary chunks).
/// </summary>
public sealed class RecursiveFractureCore
{
    public const float DefaultRewindRetentionSec = 15.0f;
    public const float OverwhelmingBlastMultiplier = 2.4f;

    private readonly SandboxDataCatalog _catalog;
    private readonly Dictionary<int, DebrisRecord> _records = new(512);
    private readonly List<int> _idScratch = new(128);
    private readonly List<int> _pruneScratch = new(64);
    private int _nextDebrisId = 1;

    public float RewindRetentionSec { get; set; } = DefaultRewindRetentionSec;
    public int ActiveCount { get; private set; }
    public int ActivePulverizedCount { get; private set; }
    public int TotalTrackedCount => _records.Count;

    public RecursiveFractureCore(SandboxDataCatalog catalog)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    public void ClearAll()
    {
        _records.Clear();
        _idScratch.Clear();
        _pruneScratch.Clear();
        _nextDebrisId = 1;
        ActiveCount = 0;
        ActivePulverizedCount = 0;
    }

    public bool TryGetRecord(int debrisId, out DebrisRecord record) =>
        _records.TryGetValue(debrisId, out record);

    public int RegisterPrimaryChunk(
        Vector3 worldPos,
        float radius,
        string materialId,
        float simTime,
        float? customMaxHp = null)
    {
        var mat = _catalog.GetMaterial(materialId);
        float safeRadius = MathF.Max(0.06f, radius);
        float maxHp = customMaxHp ?? ComputeStageMaxHp(mat, DebrisBreakStage.PrimaryChunk, safeRadius);
        int id = _nextDebrisId++;

        _records[id] = new DebrisRecord
        {
            Id = id,
            ParentId = 0,
            Stage = DebrisBreakStage.PrimaryChunk,
            MaterialId = mat.Id,
            WorldPos = worldPos,
            Radius = safeRadius,
            ScaleFactor = 1.0f,
            Hp = maxHp,
            MaxHp = maxHp,
            IsFlammable = mat.Flammability > 0.05f,
            BurnDamageRate = ComputeBurnDamageRate(mat, maxHp),
            BornAtTime = simTime,
            RetiredAtTime = -1f,
            WasPulverized = false,
            Active = true
        };

        ActiveCount++;
        return id;
    }

    public void UpdatePosition(int debrisId, Vector3 worldPos)
    {
        if (_records.TryGetValue(debrisId, out var rec) && rec.Active)
        {
            rec.WorldPos = worldPos;
            _records[debrisId] = rec;
        }
    }

    public void UnregisterPermanent(int debrisId)
    {
        if (_records.Remove(debrisId, out var rec) && rec.Active)
        {
            ActiveCount = Math.Max(0, ActiveCount - 1);
        }
    }

    public DebrisOutcomeKind ApplyDamage(
        int debrisId,
        float damage,
        Vector3 hitPos,
        float simTime,
        bool allowInstantPulverize = false,
        List<SubShardSpawnEvent>? outChildren = null,
        List<PulverizeDustEvent>? outDust = null,
        bool allowPulverizeToDust = true)
    {
        if (damage <= 0f || !_records.TryGetValue(debrisId, out var rec) || !rec.Active)
            return DebrisOutcomeKind.Damaged;

        bool overwhelming = allowPulverizeToDust
            && (allowInstantPulverize || damage >= rec.MaxHp * OverwhelmingBlastMultiplier);
        rec.Hp -= damage;

        if (rec.Hp > 0f && !overwhelming)
        {
            _records[debrisId] = rec;
            return DebrisOutcomeKind.Damaged;
        }

        // When instant hit-pulverization is disabled, Stage 3 MicroCrumbs stay solid physical pieces
        // on impact/blast and only dissolve into dust and fade out later after aging.
        if (!allowPulverizeToDust && rec.Stage >= DebrisBreakStage.MicroCrumb)
        {
            rec.Hp = MathF.Max(rec.MaxHp * 0.15f, 1.0f);
            _records[debrisId] = rec;
            return DebrisOutcomeKind.Damaged;
        }

        // Retire parent cleanly (retained in history for 15s Time Rewind!)
        rec.Hp = 0f;
        rec.Active = false;
        rec.RetiredAtTime = simTime;
        ActiveCount = Math.Max(0, ActiveCount - 1);

        Vector3 breakPos = rec.WorldPos;
        if (float.IsNaN(breakPos.X) || float.IsNaN(breakPos.Y) || float.IsNaN(breakPos.Z))
        {
            breakPos = hitPos;
        }

        if (allowPulverizeToDust && (overwhelming || rec.Stage >= DebrisBreakStage.MicroCrumb))
        {
            rec.WasPulverized = true;
            _records[debrisId] = rec;
            ActivePulverizedCount++;

            outDust?.Add(new PulverizeDustEvent(
                DebrisId: rec.Id,
                WorldPos: breakPos,
                Radius: MathF.Max(0.55f, rec.Radius * 1.45f),
                MaterialId: rec.MaterialId,
                Intensity: overwhelming ? 1.45f : 1.35f,
                FromStage: rec.Stage,
                WasPurePulverize: true
            ));
            return DebrisOutcomeKind.PulverizedToDust;
        }

        // Split cleanly into 2-3 smaller sub-shards at Stage + 1
        rec.WasPulverized = false;
        _records[debrisId] = rec;

        outDust?.Add(new PulverizeDustEvent(
            DebrisId: rec.Id,
            WorldPos: breakPos,
            Radius: MathF.Max(0.42f, rec.Radius * 1.15f),
            MaterialId: rec.MaterialId,
            Intensity: 0.68f,
            FromStage: rec.Stage,
            WasPurePulverize: false
        ));

        DebrisBreakStage nextStage = rec.Stage == DebrisBreakStage.PrimaryChunk
            ? DebrisBreakStage.SecondaryShard
            : DebrisBreakStage.MicroCrumb;

        var mat = _catalog.GetMaterial(rec.MaterialId);
        int childCount = ComputeSubShardCount(mat, nextStage, rec.Id);
        float baseScale = nextStage == DebrisBreakStage.SecondaryShard ? 0.56f : 0.44f;

        for (int c = 0; c < childCount; c++)
        {
            float scaleJitter = (((rec.Id * 73 + c * 31) % 11) - 5) * 0.01f; // +-0.05
            float childRelScale = Math.Clamp(baseScale + scaleJitter, 0.40f, 0.62f);
            float childWorldScale = rec.ScaleFactor * childRelScale;
            float childRadius = MathF.Max(0.05f, rec.Radius * childRelScale);
            float childMaxHp = ComputeStageMaxHp(mat, nextStage, childRadius);

            float angle = (c / (float)childCount) * MathF.PI * 2f + ((rec.Id * 1.618f) % 6.283f);
            float offsetDist = MathF.Max(0.05f, rec.Radius * 0.42f);
            Vector3 childPos = breakPos + new Vector3(
                MathF.Cos(angle) * offsetDist,
                0.04f + (c % 2) * 0.05f,
                MathF.Sin(angle) * offsetDist
            );

            int childId = _nextDebrisId++;
            _records[childId] = new DebrisRecord
            {
                Id = childId,
                ParentId = rec.Id,
                Stage = nextStage,
                MaterialId = mat.Id,
                WorldPos = childPos,
                Radius = childRadius,
                ScaleFactor = childWorldScale,
                Hp = childMaxHp,
                MaxHp = childMaxHp,
                IsFlammable = mat.Flammability > 0.05f,
                BurnDamageRate = ComputeBurnDamageRate(mat, childMaxHp),
                BornAtTime = simTime,
                RetiredAtTime = -1f,
                WasPulverized = false,
                Active = true
            };
            ActiveCount++;

            outChildren?.Add(new SubShardSpawnEvent(
                ParentId: rec.Id,
                ChildId: childId,
                Stage: nextStage,
                MaterialId: mat.Id,
                WorldPos: childPos,
                ScaleFactor: childWorldScale,
                Radius: childRadius,
                MaxHp: childMaxHp,
                ChildIndex: c,
                ChildCount: childCount
            ));
        }

        return DebrisOutcomeKind.SplitToNextStage;
    }

    public int ApplyRadiusDamage(
        Vector3 center,
        float radius,
        float damage,
        float simTime,
        bool allowInstantPulverize = false,
        List<SubShardSpawnEvent>? outChildren = null,
        List<PulverizeDustEvent>? outDust = null,
        bool allowPulverizeToDust = true)
    {
        if (radius <= 0.01f || damage <= 0f) return 0;

        float rSq = radius * radius;
        _idScratch.Clear();
        foreach (var kv in _records)
        {
            var rec = kv.Value;
            if (!rec.Active) continue;
            if (Vector3.DistanceSquared(rec.WorldPos, center) <= rSq)
            {
                _idScratch.Add(kv.Key);
            }
        }

        int brokenCount = 0;
        for (int i = 0; i < _idScratch.Count; i++)
        {
            int id = _idScratch[i];
            if (!_records.TryGetValue(id, out var rec) || !rec.Active) continue;

            float dist = Vector3.Distance(rec.WorldPos, center);
            float falloff = Math.Clamp(1.0f - 0.55f * (dist / radius), 0.35f, 1.0f);
            float scaledDamage = damage * falloff;

            var outcome = ApplyDamage(
                id,
                scaledDamage,
                center,
                simTime,
                allowInstantPulverize,
                outChildren,
                outDust,
                allowPulverizeToDust
            );
            if (outcome != DebrisOutcomeKind.Damaged)
            {
                brokenCount++;
            }
        }

        return brokenCount;
    }

    /// <summary>
    /// Applies fire heat to nearby shards so flammable wood splinters/chips burn down cleanly
    /// through stages to pure ash/dust while non-flammable brick/concrete/steel resist fire pulverization.
    /// </summary>
    public int ApplyThermalBurn(
        Vector3 fireCenter,
        float radius,
        float heatAmount,
        float dt,
        float simTime,
        List<SubShardSpawnEvent>? outChildren = null,
        List<PulverizeDustEvent>? outDust = null)
    {
        if (radius <= 0.01f || heatAmount <= 0f || dt <= 0f) return 0;

        float rSq = radius * radius;
        _idScratch.Clear();
        foreach (var kv in _records)
        {
            var rec = kv.Value;
            if (!rec.Active || !rec.IsFlammable) continue;
            if (Vector3.DistanceSquared(rec.WorldPos, fireCenter) <= rSq)
            {
                _idScratch.Add(kv.Key);
            }
        }

        int brokenCount = 0;
        for (int i = 0; i < _idScratch.Count; i++)
        {
            int id = _idScratch[i];
            if (!_records.TryGetValue(id, out var rec) || !rec.Active || !rec.IsFlammable) continue;

            float dist = Vector3.Distance(rec.WorldPos, fireCenter);
            float falloff = Math.Clamp(1.0f - 0.50f * (dist / radius), 0.35f, 1.0f);
            float burnDmg = heatAmount * rec.BurnDamageRate * falloff * dt;

            // Fire burns wood chips progressively (or directly into ash on Stage 3 MicroCrumbs)
            var outcome = ApplyDamage(
                id,
                burnDmg,
                fireCenter,
                simTime,
                allowInstantPulverize: false,
                outChildren,
                outDust
            );
            if (outcome != DebrisOutcomeKind.Damaged)
            {
                brokenCount++;
            }
        }

        return brokenCount;
    }

    /// <summary>
    /// Rewinds debris fracture/pulverization history cleanly to targetSimTime:
    ///   - Sub-shards born AFTER targetSimTime are deactivated (returned in outHiddenUnbornIds).
    ///   - Parent chunks split/pulverized AFTER targetSimTime are restored active (returned in outRestoredIds),
    ///     un-pulverizing dust -> Stage 3 crumbs -> Stage 2 sub-shards -> Stage 1 primary chunks!
    /// </summary>
    public void RewindToTime(
        float targetSimTime,
        List<int>? outRestoredIds = null,
        List<int>? outHiddenUnbornIds = null)
    {
        _idScratch.Clear();
        foreach (int id in _records.Keys)
        {
            _idScratch.Add(id);
        }

        for (int i = 0; i < _idScratch.Count; i++)
        {
            int id = _idScratch[i];
            var rec = _records[id];

            if (rec.BornAtTime > targetSimTime)
            {
                bool changed = false;
                if (rec.Active)
                {
                    rec.Active = false;
                    ActiveCount = Math.Max(0, ActiveCount - 1);
                    changed = true;
                }
                if (rec.WasPulverized)
                {
                    rec.WasPulverized = false;
                    ActivePulverizedCount = Math.Max(0, ActivePulverizedCount - 1);
                    changed = true;
                }
                if (rec.RetiredAtTime >= 0f)
                {
                    rec.RetiredAtTime = -1f;
                    changed = true;
                }
                if (changed)
                {
                    _records[id] = rec;
                }
                outHiddenUnbornIds?.Add(id);
            }
            else if (!rec.Active && rec.RetiredAtTime >= 0f && rec.RetiredAtTime > targetSimTime)
            {
                // Chunk was split or pulverized in the future relative to targetSimTime -> restore it live!
                if (rec.WasPulverized)
                {
                    rec.WasPulverized = false;
                    ActivePulverizedCount = Math.Max(0, ActivePulverizedCount - 1);
                }
                rec.RetiredAtTime = -1f;
                rec.Hp = MathF.Max(rec.MaxHp * 0.65f, 1f);
                rec.Active = true;
                ActiveCount++;
                _records[id] = rec;
                outRestoredIds?.Add(id);
            }
        }
    }

    /// <summary>
    /// Permanently trims future-born debris records when Hold-Ctrl+Z is released at commitSimTime.
    /// </summary>
    public void CommitAtTime(float commitSimTime, List<int>? outDeletedFutureIds = null)
    {
        _pruneScratch.Clear();
        foreach (var kv in _records)
        {
            if (kv.Value.BornAtTime > commitSimTime)
            {
                _pruneScratch.Add(kv.Key);
            }
        }

        for (int i = 0; i < _pruneScratch.Count; i++)
        {
            int id = _pruneScratch[i];
            if (_records.Remove(id, out var rec))
            {
                if (rec.Active) ActiveCount = Math.Max(0, ActiveCount - 1);
                if (rec.WasPulverized) ActivePulverizedCount = Math.Max(0, ActivePulverizedCount - 1);
                outDeletedFutureIds?.Add(id);
            }
        }
    }

    /// <summary>
    /// Expires retired split/pulverized debris records older than RewindRetentionSec (15.0s)
    /// so memory stays bounded while guaranteeing full 15s continuous Time Rewind restoration.
    /// </summary>
    public int PruneExpiredHistory(float currentSimTime, List<int>? outExpiredIds = null)
    {
        _pruneScratch.Clear();
        foreach (var kv in _records)
        {
            var rec = kv.Value;
            if (!rec.Active && rec.RetiredAtTime >= 0f && (currentSimTime - rec.RetiredAtTime) > RewindRetentionSec)
            {
                _pruneScratch.Add(kv.Key);
            }
        }

        for (int i = 0; i < _pruneScratch.Count; i++)
        {
            int id = _pruneScratch[i];
            _records.Remove(id);
            outExpiredIds?.Add(id);
        }

        return _pruneScratch.Count;
    }

    private static float ComputeStageMaxHp(MaterialSpec mat, DebrisBreakStage stage, float radius)
    {
        float sizeScale = Math.Clamp(radius / 0.35f, 0.50f, 1.65f);
        return stage switch
        {
            DebrisBreakStage.PrimaryChunk => MathF.Max(14f, mat.BaseHp * 0.34f * sizeScale),
            DebrisBreakStage.SecondaryShard => MathF.Max(8f, mat.BaseHp * 0.16f),
            DebrisBreakStage.MicroCrumb => MathF.Max(4f, mat.BaseHp * 0.07f),
            _ => 1f
        };
    }

    private static float ComputeBurnDamageRate(MaterialSpec mat, float stageMaxHp)
    {
        if (mat.Flammability <= 0.05f) return 0f;
        // Smaller wood shards burn through noticeably faster than thick 2m beams (~3-6s per stage at heat=1.0)
        float burnDuration = MathF.Max(2.2f, mat.BurnDurationSec * 0.24f);
        return (stageMaxHp / burnDuration) * Math.Clamp(mat.Flammability * 1.4f, 0.6f, 2.5f);
    }

    private static int ComputeSubShardCount(MaterialSpec mat, DebrisBreakStage nextStage, int seed)
    {
        if (nextStage == DebrisBreakStage.MicroCrumb)
        {
            return (seed & 1) == 0 ? 2 : 3;
        }

        return mat.FractureStyle switch
        {
            FractureArchetype.Masonry => 3,      // Brick breaks into crisp half-bricks & mortar chunks
            FractureArchetype.GlassShatter => 3, // Glass splits into fine sharp shards
            FractureArchetype.Slab => 3,         // Concrete splits into jagged aggregate chunks
            FractureArchetype.Splinter => (seed & 1) == 0 ? 3 : 2,
            FractureArchetype.MetalBend => 2,
            _ => 2
        };
    }
}
