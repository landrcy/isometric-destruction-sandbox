using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace DestructionSandbox.Rewind;

/// <summary>
/// Compact per-body kinematic snapshot stored inside <see cref="TimeRewindCore"/>'s
/// pre-allocated circular ring buffer (60 bytes per sample, zero heap references).
/// </summary>
public readonly record struct BodySample(
    int BodyId,
    Vector3 Pos,
    Quaternion Rot,
    Vector3 LinVel,
    Vector3 AngVel,
    bool WasParkedInVoid
);

/// <summary>
/// Timestamped discrete simulation event (piece placed/removed/fractured, island detached,
/// prop spawned/exploded, fire ignited/extinguished) kept in lockstep with the 15s rewind window.
/// Uses raw <see cref="int"/> for <see cref="EventKind"/> so this file remains 100% pure C#
/// with zero Godot dependencies.
/// </summary>
public readonly record struct RewindDiscreteEvent(
    float Time,
    int EventKind,
    int TargetId,
    string PayloadJson
);

/// <summary>
/// Tracks a rigid body that fell below the void-park threshold (<c>Y &lt; -40m</c>) and is held
/// frozen/hidden in the 15-second grace queue instead of being immediately destroyed.
/// </summary>
public readonly record struct ParkedVoidEntry(
    int BodyId,
    float ParkedAtTime,
    Vector3 LastPosition,
    Quaternion LastRotation,
    Vector3 LastLinearVelocity,
    Vector3 LastAngularVelocity
);

/// <summary>
/// Result returned by <see cref="TimeRewindCore.CommitRewindCursor"/> when the player releases
/// Hold Ctrl+Z mid-collapse, providing exact restored body velocities and un-parked void bodies.
/// </summary>
public readonly record struct RewindCommitResult(
    float CommittedTime,
    int TruncatedFrameCount,
    int TruncatedEventCount,
    IReadOnlyList<BodySample> RestoredBodies,
    IReadOnlyList<int> UnparkedBodyIds
);

/// <summary>
/// Engine 4 Pure-C# Core: 15-second continuous 20 Hz circular ring buffer (300 keyframes),
/// pooled zero-churn body sampling, smooth Lerp/Slerp rewind interpolation, discrete event log
/// with automatic 15s aging, void-fall parking grace queue, and clean mid-collapse cursor commit.
/// </summary>
public sealed class TimeRewindCore
{
    public const int DefaultCapacityFrames = 300;
    public const float DefaultSampleRateHz = 20.0f;
    public const float DefaultVoidParkThresholdY = -40.0f;
    public const float DefaultVoidUnparkThresholdY = -38.0f;
    public const float DefaultVoidGraceSeconds = 15.0f;

    private sealed class KeyframeSlot
    {
        public float Timestamp;
        public int Count;
        public BodySample[] Samples;

        public KeyframeSlot(int initialCapacity)
        {
            Samples = new BodySample[Math.Max(16, initialCapacity)];
        }

        public void CopyFrom(float timestamp, ReadOnlySpan<BodySample> source)
        {
            Timestamp = timestamp;
            Count = source.Length;
            if (source.Length > Samples.Length)
            {
                int newLen = Samples.Length;
                while (newLen < source.Length) newLen *= 2;
                Samples = new BodySample[newLen];
            }
            if (source.Length > 0)
            {
                source.CopyTo(Samples.AsSpan(0, source.Length));
            }
        }

        public void CopyFrom(float timestamp, IReadOnlyList<BodySample> source)
        {
            Timestamp = timestamp;
            int count = source.Count;
            Count = count;
            if (count > Samples.Length)
            {
                int newLen = Samples.Length;
                while (newLen < count) newLen *= 2;
                Samples = new BodySample[newLen];
            }
            for (int i = 0; i < count; i++)
            {
                Samples[i] = source[i];
            }
        }
    }

    private readonly KeyframeSlot[] _slots;
    private int _oldestSlot;
    private int _frameCount;
    private float _cursorTime;
    private int _nextUndoEventIndex;

    private readonly List<RewindDiscreteEvent> _events = new(512);
    private readonly Dictionary<int, ParkedVoidEntry> _parkedBodies = new(256);
    private readonly List<int> _pendingExpiredVoidBodies = new(128);

    // Pre-allocated scratch buffers to keep recording, sampling, pruning, and commits allocation-free.
    private readonly Dictionary<int, int> _lookupA;
    private bool[] _matchedA;
    private readonly List<int> _expireScanScratch = new(64);
    private readonly List<BodySample> _commitSamples;
    private readonly List<int> _commitUnparkedIds = new(64);
    private readonly List<int> _commitParkedCleanupScratch = new(64);

    public int CapacityFrames { get; }
    public float SampleRateHz { get; }
    public float SampleIntervalSec { get; }
    public float MaxDurationSeconds { get; }

    public float VoidParkThresholdY { get; set; } = DefaultVoidParkThresholdY;
    public float VoidUnparkThresholdY { get; set; } = DefaultVoidUnparkThresholdY;
    public float VoidGraceSeconds { get; set; } = DefaultVoidGraceSeconds;
    public float RewindSpeedMultiplier { get; set; } = 1.0f;

    public bool IsRewinding { get; private set; }
    public int BufferedFrameCount => _frameCount;
    public int DiscreteEventCount => _events.Count;
    public int ParkedVoidBodyCount => _parkedBodies.Count;
    public int PendingExpiredVoidBodyCount => _pendingExpiredVoidBodies.Count;

    public float OldestTimestamp => _frameCount > 0 ? _slots[_oldestSlot].Timestamp : 0f;
    public float NewestTimestamp => _frameCount > 0 ? _slots[GetSlotIndex(_frameCount - 1)].Timestamp : 0f;
    public float CurrentCursorTime => _cursorTime;

    public float TotalBufferedSpanSeconds =>
        _frameCount >= 2 ? MathF.Max(0f, NewestTimestamp - OldestTimestamp) : 0f;

    /// <summary>
    /// During live play returns the total rewindable time span in seconds; during rewind returns
    /// remaining rewindable seconds behind <see cref="CurrentCursorTime"/> (draining smoothly to 0.0s).
    /// </summary>
    public float BufferedSeconds =>
        _frameCount < 2
            ? 0f
            : IsRewinding
                ? MathF.Max(0f, _cursorTime - OldestTimestamp)
                : MathF.Max(0f, NewestTimestamp - OldestTimestamp);

    public TimeRewindCore(
        int capacityFrames = DefaultCapacityFrames,
        float sampleRateHz = DefaultSampleRateHz,
        int initialBodyCapacity = 256)
    {
        CapacityFrames = Math.Max(2, capacityFrames);
        SampleRateHz = MathF.Max(1.0f, sampleRateHz);
        SampleIntervalSec = 1.0f / SampleRateHz;
        MaxDurationSeconds = CapacityFrames / SampleRateHz;
        VoidGraceSeconds = MaxDurationSeconds;

        int bodyCap = Math.Max(16, initialBodyCapacity);
        _slots = new KeyframeSlot[CapacityFrames];
        for (int i = 0; i < CapacityFrames; i++)
        {
            _slots[i] = new KeyframeSlot(bodyCap);
        }

        _lookupA = new Dictionary<int, int>(bodyCap);
        _matchedA = new bool[bodyCap];
        _commitSamples = new List<BodySample>(bodyCap);
    }

    /// <summary>
    /// Appends a 20 Hz keyframe snapshot into the pre-allocated circular ring buffer,
    /// trims aged discrete events beyond the 15-second window, and expires void-parked
    /// bodies whose 15-second grace timer has elapsed.
    /// </summary>
    public void RecordFrame(float timestamp, ReadOnlySpan<BodySample> samples)
    {
        if (IsRewinding) return;

        float safeTime = _frameCount > 0 ? MathF.Max(timestamp, NewestTimestamp) : timestamp;
        KeyframeSlot target = AcquireWriteSlot();
        target.CopyFrom(safeTime, samples);

        _cursorTime = safeTime;
        TrimExpiredEvents(safeTime);
        PruneExpiredVoidBodies(safeTime);
    }

    /// <summary>
    /// Overload accepting <see cref="IReadOnlyList{BodySample}"/> (e.g. a reusable <see cref="List{T}"/>).
    /// </summary>
    public void RecordFrame(float timestamp, IReadOnlyList<BodySample> samples)
    {
        if (IsRewinding) return;

        if (samples is List<BodySample> list)
        {
            RecordFrame(timestamp, CollectionsMarshal.AsSpan(list));
            return;
        }

        float safeTime = _frameCount > 0 ? MathF.Max(timestamp, NewestTimestamp) : timestamp;
        KeyframeSlot target = AcquireWriteSlot();
        target.CopyFrom(safeTime, samples);

        _cursorTime = safeTime;
        TrimExpiredEvents(safeTime);
        PruneExpiredVoidBodies(safeTime);
    }

    /// <summary>
    /// Records a timestamped discrete simulation event (ignored while rewinding to avoid feedback loops).
    /// </summary>
    public void RecordDiscreteEvent(float timestamp, int eventKind, int targetId, string payloadJson)
    {
        if (IsRewinding) return;

        var evt = new RewindDiscreteEvent(timestamp, eventKind, targetId, payloadJson ?? string.Empty);

        // Keep chronological order; fast-path O(1) append in the standard forward-time case.
        if (_events.Count == 0 || timestamp >= _events[_events.Count - 1].Time)
        {
            _events.Add(evt);
        }
        else
        {
            int insertIdx = _events.Count;
            while (insertIdx > 0 && _events[insertIdx - 1].Time > timestamp)
            {
                insertIdx--;
            }
            _events.Insert(insertIdx, evt);
        }

        if (_frameCount > 0)
        {
            TrimExpiredEvents(MathF.Max(NewestTimestamp, timestamp));
        }
    }

    /// <summary>
    /// Convenience overload stamping the event at <see cref="NewestTimestamp"/>.
    /// </summary>
    public void RecordDiscreteEvent(int eventKind, int targetId, string payloadJson) =>
        RecordDiscreteEvent(_frameCount > 0 ? NewestTimestamp : _cursorTime, eventKind, targetId, payloadJson);

    /// <summary>
    /// Registers a body into the 15-second void-fall parking grace queue instead of destroying it.
    /// Returns true if newly parked, false if already parked.
    /// </summary>
    public bool ParkVoidBody(
        int bodyId,
        float parkedAtTime,
        Vector3 lastPos,
        Quaternion lastRot,
        Vector3 lastLinVel,
        Vector3 lastAngVel)
    {
        if (_parkedBodies.ContainsKey(bodyId)) return false;

        _parkedBodies[bodyId] = new ParkedVoidEntry(
            bodyId,
            parkedAtTime,
            lastPos,
            NormalizeOrIdentity(lastRot),
            lastLinVel,
            lastAngVel
        );
        return true;
    }

    public bool ParkVoidBody(int bodyId, float parkedAtTime) =>
        ParkVoidBody(bodyId, parkedAtTime, new Vector3(0f, VoidParkThresholdY, 0f), Quaternion.Identity, Vector3.Zero, Vector3.Zero);

    public bool IsBodyParkedInVoid(int bodyId) => _parkedBodies.ContainsKey(bodyId);

    public bool TryGetParkedVoidEntry(int bodyId, out ParkedVoidEntry entry) =>
        _parkedBodies.TryGetValue(bodyId, out entry);

    public bool UnparkVoidBody(int bodyId) => _parkedBodies.Remove(bodyId);

    /// <summary>
    /// Expires void-parked bodies whose age (<c>currentTime - ParkedAtTime</c>) strictly exceeds
    /// <see cref="VoidGraceSeconds"/> (15.0s default). If <paramref name="expiredOut"/> is null,
    /// expired body IDs are queued internally for <see cref="DrainExpiredVoidBodies"/>.
    /// </summary>
    public int PruneExpiredVoidBodies(float currentTime, List<int>? expiredOut = null)
    {
        if (_parkedBodies.Count == 0) return 0;

        _expireScanScratch.Clear();
        foreach (var kvp in _parkedBodies)
        {
            if (currentTime - kvp.Value.ParkedAtTime > VoidGraceSeconds)
            {
                _expireScanScratch.Add(kvp.Key);
            }
        }

        int expiredCount = _expireScanScratch.Count;
        for (int i = 0; i < expiredCount; i++)
        {
            int id = _expireScanScratch[i];
            _parkedBodies.Remove(id);
            if (expiredOut != null)
            {
                expiredOut.Add(id);
            }
            else
            {
                _pendingExpiredVoidBodies.Add(id);
            }
        }

        return expiredCount;
    }

    /// <summary>
    /// Drains all void-parked body IDs that have aged past <see cref="VoidGraceSeconds"/> so the
    /// engine layer can safely dispose/free their Godot nodes.
    /// </summary>
    public int DrainExpiredVoidBodies(List<int> destination)
    {
        int count = _pendingExpiredVoidBodies.Count;
        if (count == 0) return 0;

        for (int i = 0; i < count; i++)
        {
            destination.Add(_pendingExpiredVoidBodies[i]);
        }
        _pendingExpiredVoidBodies.Clear();
        return count;
    }

    /// <summary>
    /// Enters continuous rewind mode anchored at <see cref="NewestTimestamp"/>.
    /// </summary>
    public bool BeginRewind()
    {
        if (_frameCount == 0) return false;
        if (IsRewinding) return true;

        IsRewinding = true;
        _cursorTime = NewestTimestamp;
        _nextUndoEventIndex = _events.Count;
        return true;
    }

    /// <summary>
    /// Steps the rewind cursor backwards by <c>deltaSec * speedMultiplier</c>, populates
    /// <paramref name="outSamples"/> with smoothly Lerped/Slerped body poses, and appends any
    /// crossed discrete events (in reverse chronological order) into <paramref name="outUndoneEvents"/>.
    /// Returns true while additional history remains behind the cursor.
    /// </summary>
    public bool StepRewind(
        float deltaSec,
        List<BodySample> outSamples,
        List<RewindDiscreteEvent>? outUndoneEvents = null,
        float? speedMultiplier = null)
    {
        if (_frameCount == 0)
        {
            outSamples.Clear();
            outUndoneEvents?.Clear();
            return false;
        }

        if (!IsRewinding)
        {
            BeginRewind();
        }

        float speed = MathF.Max(0.01f, speedMultiplier ?? RewindSpeedMultiplier);
        float dt = MathF.Max(0f, deltaSec) * speed;
        float targetTime = MathF.Max(OldestTimestamp, _cursorTime - dt);

        return SeekRewindCursor(targetTime, outSamples, outUndoneEvents);
    }

    /// <summary>
    /// Moves the active rewind cursor directly to <paramref name="targetTime"/> (clamped to buffered range),
    /// samples interpolated body states, and emits crossed discrete events in reverse chronological order.
    /// </summary>
    public bool SeekRewindCursor(
        float targetTime,
        List<BodySample> outSamples,
        List<RewindDiscreteEvent>? outUndoneEvents = null)
    {
        outUndoneEvents?.Clear();

        if (_frameCount == 0)
        {
            outSamples.Clear();
            return false;
        }

        if (!IsRewinding)
        {
            BeginRewind();
        }

        float clamped = Math.Clamp(targetTime, OldestTimestamp, NewestTimestamp);
        _cursorTime = clamped;

        SampleAt(_cursorTime, outSamples);

        while (_nextUndoEventIndex > 0 && _events[_nextUndoEventIndex - 1].Time > _cursorTime)
        {
            _nextUndoEventIndex--;
            outUndoneEvents?.Add(_events[_nextUndoEventIndex]);
        }

        return _cursorTime > OldestTimestamp + 1e-6f;
    }

    /// <summary>
    /// Samples smoothly interpolated body transforms and velocities at any timestamp inside the
    /// circular ring buffer using binary search + <see cref="Vector3.Lerp"/> + <see cref="Quaternion.Slerp"/>.
    /// Allocation-free when reusing <paramref name="outSamples"/>.
    /// </summary>
    public int SampleAt(float targetTime, List<BodySample> outSamples)
    {
        outSamples.Clear();
        if (_frameCount == 0) return 0;

        if (_frameCount == 1 || targetTime <= OldestTimestamp)
        {
            CopySlotToList(_slots[_oldestSlot], outSamples);
            return outSamples.Count;
        }

        int newestIdx = GetSlotIndex(_frameCount - 1);
        if (targetTime >= _slots[newestIdx].Timestamp)
        {
            CopySlotToList(_slots[newestIdx], outSamples);
            return outSamples.Count;
        }

        // Binary search for bracketing logical keyframes [lo, hi] where t(lo) <= targetTime <= t(hi).
        int lo = 0;
        int hi = _frameCount - 1;
        while (lo + 1 < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_slots[GetSlotIndex(mid)].Timestamp <= targetTime)
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        KeyframeSlot slotA = _slots[GetSlotIndex(lo)];
        KeyframeSlot slotB = _slots[GetSlotIndex(hi)];
        float span = slotB.Timestamp - slotA.Timestamp;
        float alpha = span > 1e-6f ? Math.Clamp((targetTime - slotA.Timestamp) / span, 0f, 1f) : 0f;

        if (alpha <= 1e-6f)
        {
            CopySlotToList(slotA, outSamples);
            return outSamples.Count;
        }

        if (alpha >= 1f - 1e-6f)
        {
            CopySlotToList(slotB, outSamples);
            return outSamples.Count;
        }

        // Build zero-allocation lookup for slotA samples.
        _lookupA.Clear();
        int countA = slotA.Count;
        if (_matchedA.Length < countA)
        {
            int newLen = _matchedA.Length;
            while (newLen < countA) newLen *= 2;
            _matchedA = new bool[newLen];
        }

        for (int i = 0; i < countA; i++)
        {
            _lookupA[slotA.Samples[i].BodyId] = i;
            _matchedA[i] = false;
        }

        // Interpolate bodies present in both keyframes, and preserve bodies newly spawned in slotB.
        int countB = slotB.Count;
        for (int j = 0; j < countB; j++)
        {
            BodySample b = slotB.Samples[j];
            if (_lookupA.TryGetValue(b.BodyId, out int idxA))
            {
                _matchedA[idxA] = true;
                BodySample a = slotA.Samples[idxA];

                outSamples.Add(new BodySample(
                    b.BodyId,
                    Vector3.Lerp(a.Pos, b.Pos, alpha),
                    SafeSlerp(a.Rot, b.Rot, alpha),
                    Vector3.Lerp(a.LinVel, b.LinVel, alpha),
                    Vector3.Lerp(a.AngVel, b.AngVel, alpha),
                    a.WasParkedInVoid && b.WasParkedInVoid
                ));
            }
            else
            {
                outSamples.Add(b);
            }
        }

        // Preserve bodies that existed at slotA and disappeared before slotB while alpha < 1.
        for (int i = 0; i < countA; i++)
        {
            if (!_matchedA[i])
            {
                outSamples.Add(slotA.Samples[i]);
            }
        }

        return outSamples.Count;
    }

    /// <summary>
    /// Finalizes a mid-collapse rewind resume: truncates all future keyframes and discrete events
    /// strictly beyond <see cref="CurrentCursorTime"/>, un-parks void bodies restored above
    /// <see cref="VoidUnparkThresholdY"/> (<c>-38m</c>), and returns exact restored velocities for every tracked body.
    /// </summary>
    public RewindCommitResult CommitRewindCursor()
    {
        _commitSamples.Clear();
        _commitUnparkedIds.Clear();

        if (_frameCount == 0)
        {
            IsRewinding = false;
            return new RewindCommitResult(0f, 0, 0, _commitSamples, _commitUnparkedIds);
        }

        float committedTime = IsRewinding
            ? Math.Clamp(_cursorTime, OldestTimestamp, NewestTimestamp)
            : NewestTimestamp;

        // 1. Sample exact interpolated transforms and velocities at the commit instant.
        SampleAt(committedTime, _commitSamples);

        // 2. Reconcile void-fall parked bodies against the -38m un-park hysteresis threshold.
        _commitParkedCleanupScratch.Clear();
        _lookupA.Clear();
        for (int i = 0; i < _commitSamples.Count; i++)
        {
            BodySample s = _commitSamples[i];
            _lookupA[s.BodyId] = i;

            if (_parkedBodies.TryGetValue(s.BodyId, out ParkedVoidEntry parked))
            {
                if (s.Pos.Y > VoidUnparkThresholdY)
                {
                    _parkedBodies.Remove(s.BodyId);
                    _commitUnparkedIds.Add(s.BodyId);
                    if (s.WasParkedInVoid)
                    {
                        _commitSamples[i] = s with { WasParkedInVoid = false };
                    }
                }
                else
                {
                    if (parked.ParkedAtTime > committedTime)
                    {
                        _parkedBodies[s.BodyId] = parked with { ParkedAtTime = committedTime };
                    }
                    if (!s.WasParkedInVoid)
                    {
                        _commitSamples[i] = s with { WasParkedInVoid = true };
                    }
                }
            }
        }

        // Any parked body whose park occurred strictly in the truncated future and is absent at committedTime
        // should no longer remain marked parked.
        foreach (var kvp in _parkedBodies)
        {
            if (!_lookupA.ContainsKey(kvp.Key) && kvp.Value.ParkedAtTime > committedTime)
            {
                _commitParkedCleanupScratch.Add(kvp.Key);
            }
        }
        for (int i = 0; i < _commitParkedCleanupScratch.Count; i++)
        {
            int id = _commitParkedCleanupScratch[i];
            _parkedBodies.Remove(id);
            _commitUnparkedIds.Add(id);
        }

        // 3. Truncate all future keyframes with Timestamp > committedTime.
        int keepFrames = 0;
        for (int i = 0; i < _frameCount; i++)
        {
            if (_slots[GetSlotIndex(i)].Timestamp <= committedTime + 1e-6f)
            {
                keepFrames = i + 1;
            }
            else
            {
                break;
            }
        }
        keepFrames = Math.Max(1, keepFrames);
        int truncatedFrames = _frameCount - keepFrames;

        // If committedTime falls strictly between two keyframes, store the exact committed snapshot
        // as the new newest frame so live recording resumes seamlessly from committedTime.
        float lastKeptTime = _slots[GetSlotIndex(keepFrames - 1)].Timestamp;
        if (committedTime > lastKeptTime + 1e-4f && keepFrames < CapacityFrames)
        {
            KeyframeSlot commitSlot = _slots[GetSlotIndex(keepFrames)];
            commitSlot.CopyFrom(committedTime, CollectionsMarshal.AsSpan(_commitSamples));
            _frameCount = keepFrames + 1;
        }
        else
        {
            _frameCount = keepFrames;
        }

        // 4. Truncate all future discrete events strictly after committedTime.
        int keepEvents = _events.Count;
        while (keepEvents > 0 && _events[keepEvents - 1].Time > committedTime + 1e-6f)
        {
            keepEvents--;
        }
        int truncatedEvents = _events.Count - keepEvents;
        if (truncatedEvents > 0)
        {
            _events.RemoveRange(keepEvents, truncatedEvents);
        }

        _cursorTime = committedTime;
        _nextUndoEventIndex = _events.Count;
        IsRewinding = false;

        return new RewindCommitResult(
            committedTime,
            truncatedFrames,
            truncatedEvents,
            _commitSamples,
            _commitUnparkedIds
        );
    }

    /// <summary>
    /// Resets ring buffer counters, discrete events, and parked void state while preserving
    /// pre-allocated frame sample arrays for zero GC churn on subsequent play.
    /// </summary>
    public void Clear()
    {
        _oldestSlot = 0;
        _frameCount = 0;
        _cursorTime = 0f;
        _nextUndoEventIndex = 0;
        IsRewinding = false;
        _events.Clear();
        _parkedBodies.Clear();
        _pendingExpiredVoidBodies.Clear();
        _commitSamples.Clear();
        _commitUnparkedIds.Clear();
    }

    public IReadOnlyList<RewindDiscreteEvent> GetEventsSnapshot() => _events;

    public bool TryGetFrameTimestamp(int logicalIndex, out float timestamp)
    {
        if (logicalIndex < 0 || logicalIndex >= _frameCount)
        {
            timestamp = 0f;
            return false;
        }
        timestamp = _slots[GetSlotIndex(logicalIndex)].Timestamp;
        return true;
    }

    private int GetSlotIndex(int logicalIndex) => (_oldestSlot + logicalIndex) % CapacityFrames;

    private KeyframeSlot AcquireWriteSlot()
    {
        if (_frameCount < CapacityFrames)
        {
            int idx = GetSlotIndex(_frameCount);
            _frameCount++;
            return _slots[idx];
        }

        int overwriteIdx = _oldestSlot;
        _oldestSlot = (_oldestSlot + 1) % CapacityFrames;
        return _slots[overwriteIdx];
    }

    private void TrimExpiredEvents(float currentTime)
    {
        if (_events.Count == 0) return;

        float cutoff = MathF.Max(OldestTimestamp, currentTime - MaxDurationSeconds);
        int expired = 0;
        while (expired < _events.Count && _events[expired].Time < cutoff - 1e-6f)
        {
            expired++;
        }

        if (expired > 0)
        {
            _events.RemoveRange(0, expired);
            _nextUndoEventIndex = Math.Max(0, _nextUndoEventIndex - expired);
        }
    }

    private static void CopySlotToList(KeyframeSlot slot, List<BodySample> dst)
    {
        int count = slot.Count;
        for (int i = 0; i < count; i++)
        {
            dst.Add(slot.Samples[i]);
        }
    }

    private static Quaternion NormalizeOrIdentity(Quaternion q)
    {
        float lenSq = q.LengthSquared();
        return lenSq > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }

    private static Quaternion SafeSlerp(Quaternion a, Quaternion b, float alpha)
    {
        Quaternion qa = NormalizeOrIdentity(a);
        Quaternion qb = NormalizeOrIdentity(b);
        return Quaternion.Normalize(Quaternion.Slerp(qa, qb, alpha));
    }
}
