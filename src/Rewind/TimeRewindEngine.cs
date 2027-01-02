using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;
using GQuat = Godot.Quaternion;
using GVec3 = Godot.Vector3;
using NumQuat = System.Numerics.Quaternion;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Rewind;

/// <summary>
/// Engine 4 (Godot 4.6 + Jolt Physics): 15-Second Continuous Hold-Ctrl+Z Time Rewind
/// with Void-Fall Parking (<c>Y &lt; -40m</c> parked for 15s, restored above <c>Y &gt; -38m</c>),
/// GPU water rewind evaporation hook, inverse discrete event playback, and seamless mid-collapse
/// physics resume with exact restored linear and angular velocities.
/// </summary>
public partial class TimeRewindEngine : Node3D, ITimeRewindEngine
{
    [Export] public float RewindSpeedMultiplier { get; set; } = 1.8f;
    [Export] public float VoidParkThresholdY { get; set; } = TimeRewindCore.DefaultVoidParkThresholdY;
    [Export] public float VoidUnparkThresholdY { get; set; } = TimeRewindCore.DefaultVoidUnparkThresholdY;
    [Export] public float VoidGraceSeconds { get; set; } = TimeRewindCore.DefaultVoidGraceSeconds;

    private sealed class TrackedBodyRecord
    {
        public int BodyId;
        public RigidBody3D Body = null!;
        public string KindTag = string.Empty;
        public uint SavedCollisionLayer;
        public uint SavedCollisionMask;
        public bool SavedFreeze;
        public RigidBody3D.FreezeModeEnum SavedFreezeMode;
        public bool SavedVisible;
        public bool WasFrozenByRewind;
        public bool IsParkedInVoid;
        public bool HiddenForUnbornState;
        public bool WasHiddenAtRewindStart;
        public bool HasCachedSample;
        public BodySample LastSample;
    }

    public TimeRewindCore Core { get; } = new();

    /// <summary>
    /// Optional hook raised whenever a discrete event is crossed backwards during rewind,
    /// allowing peer engines to attach custom inverse handlers alongside the built-in ones.
    /// </summary>
    public event Action<RewindDiscreteEvent>? InverseEventTriggered;

    public bool IsRewinding => Core.IsRewinding;
    public int BufferedFrameCount => Core.BufferedFrameCount;
    public float BufferedSeconds => Math.Clamp(Core.BufferedSeconds, 0f, Core.MaxDurationSeconds);

    /// <summary>
    /// Authoritative simulation timestamp on the rewind timeline (tracks exact 1.8x cursor time
    /// while rewinding, and live physics clock during forward play).
    /// </summary>
    public float CurrentRewindTime => Core.IsRewinding ? Core.CurrentCursorTime : _rewindClock;

    private readonly Dictionary<int, TrackedBodyRecord> _trackedBodies = new(256);

    // Pre-allocated scratch collections for zero-churn 20 Hz recording and 60 Hz rewind interpolation.
    private readonly List<BodySample> _recordScratch = new(256);
    private readonly List<BodySample> _sampleScratch = new(256);
    private readonly List<RewindDiscreteEvent> _undoneEventsScratch = new(64);
    private readonly List<int> _expiredIdsScratch = new(64);
    private readonly List<int> _deadIdsScratch = new(64);
    private readonly List<int> _voidCheckScratch = new(64);
    private readonly HashSet<int> _seenIdsScratch = new(256);
    private readonly Dictionary<int, BodySample> _commitLookupScratch = new(256);

    // Active rewind-session maps preventing undone shards from re-appearing on bracketing intervals
    // and remapping re-placed static node IDs & respawned prop IDs cleanly.
    private readonly HashSet<int> _undoneSpawnedBodyIds = new(512);
    private readonly Dictionary<int, int> _remappedLiveBodyByHistoricId = new(64);
    private readonly Dictionary<int, int> _restoredNodeIdByOldId = new(256);
    private readonly Dictionary<int, GridPos> _restoredNodePosByOldId = new(256);

    private bool _externalRewindHeld;
    private bool _prevKeyboardRewindHeld;
    private float _rewindClock;
    private float _sampleAccum;
    private bool _hasRecordedInitialFrame;
    private int _lastRegisteredBodyId = -1;

    public override void _Ready()
    {
        SyncCoreConfig();
        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.TimeRewind = this;
        }
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance?.TimeRewind == this)
        {
            SandboxServices.Instance.TimeRewind = null;
        }
    }

    public void SetRewindHeld(bool held)
    {
        _externalRewindHeld = held;
        UpdateRewindState(held || PollKeyboardRewindHeld());
    }

    public void RegisterTrackedBody(int bodyId, RigidBody3D body, string kindTag)
    {
        if (body == null || !GodotObject.IsInstanceValid(body)) return;

        _lastRegisteredBodyId = bodyId;

        if (_trackedBodies.TryGetValue(bodyId, out TrackedBodyRecord? existing))
        {
            existing.Body = body;
            existing.KindTag = kindTag ?? string.Empty;
            existing.HiddenForUnbornState = false;
            if (!existing.IsParkedInVoid && !existing.WasFrozenByRewind)
            {
                CaptureLiveBodyFlags(existing, body);
            }
            return;
        }

        var rec = new TrackedBodyRecord
        {
            BodyId = bodyId,
            Body = body,
            KindTag = kindTag ?? string.Empty
        };
        CaptureLiveBodyFlags(rec, body);
        _trackedBodies[bodyId] = rec;

        // If a body spawns while actively rewinding (e.g. an un-exploded prop restored by inverse event),
        // freeze it cleanly until rewind finishes so Jolt does not simulate it prematurely.
        if (Core.IsRewinding)
        {
            FreezeBodyForRewind(rec);
        }
    }

    public void UnregisterTrackedBody(int bodyId)
    {
        _trackedBodies.Remove(bodyId);
        Core.UnparkVoidBody(bodyId);
    }

    public void RecordDiscreteEvent(RewindEventKind kind, int targetId, string payloadJson)
    {
        // Suppress event logging during rewind so inverse restoration never pollutes history.
        if (Core.IsRewinding) return;
        Core.RecordDiscreteEvent(_rewindClock, (int)kind, targetId, payloadJson ?? string.Empty);
    }

    /// <summary>
    /// Void-Fall Parking: instead of immediately freeing debris falling below <c>Y = -40m</c>,
    /// freezes, hides, and disables collisions on it for a 15-second grace period so Hold Ctrl+Z
    /// can smoothly pull tumbling rubble back UP out of the void onto the floating baseplate.
    /// </summary>
    public void ParkVoidBody(int bodyId, RigidBody3D body)
    {
        if (body == null || !GodotObject.IsInstanceValid(body)) return;

        if (!_trackedBodies.TryGetValue(bodyId, out TrackedBodyRecord? rec))
        {
            RegisterTrackedBody(bodyId, body, "void_debris");
            rec = _trackedBodies[bodyId];
        }
        else
        {
            rec.Body = body;
        }

        if (rec.IsParkedInVoid) return;

        if (!rec.WasFrozenByRewind)
        {
            CaptureLiveBodyFlags(rec, body, preserveExistingCollisionIfZero: true);
        }

        NumVec3 pos = ToNumVec3(body.GlobalPosition);
        NumQuat rot = ToNumQuat(body.GlobalTransform.Basis.Orthonormalized().GetRotationQuaternion());
        NumVec3 linVel = ToNumVec3(body.LinearVelocity);
        NumVec3 angVel = ToNumVec3(body.AngularVelocity);

        Core.ParkVoidBody(bodyId, _rewindClock, pos, rot, linVel, angVel);

        body.LinearVelocity = GVec3.Zero;
        body.AngularVelocity = GVec3.Zero;
        body.CollisionLayer = 0;
        body.CollisionMask = 0;
        body.FreezeMode = RigidBody3D.FreezeModeEnum.Kinematic;
        body.Freeze = true;
        body.Sleeping = true;
        body.Visible = false;

        rec.IsParkedInVoid = true;
        rec.HiddenForUnbornState = false;
        rec.HasCachedSample = false;
    }

    public void ClearHistory()
    {
        bool wasRewinding = Core.IsRewinding;
        _externalRewindHeld = false;

        // Dispose any hidden void-parked bodies waiting in the grace queue so arena resets never leak nodes.
        _deadIdsScratch.Clear();
        foreach (var kvp in _trackedBodies)
        {
            TrackedBodyRecord rec = kvp.Value;
            if (!GodotObject.IsInstanceValid(rec.Body))
            {
                _deadIdsScratch.Add(kvp.Key);
                continue;
            }

            if (rec.IsParkedInVoid || rec.HiddenForUnbornState)
            {
                _deadIdsScratch.Add(kvp.Key);
                if (!rec.Body.IsQueuedForDeletion())
                {
                    rec.Body.QueueFree();
                }
            }
            else if (wasRewinding && rec.WasFrozenByRewind)
            {
                RestoreBodyCollisionAndFreeze(rec, unfreezeForLivePlay: !rec.SavedFreeze);
            }
        }

        for (int i = 0; i < _deadIdsScratch.Count; i++)
        {
            _trackedBodies.Remove(_deadIdsScratch[i]);
        }

        Core.Clear();
        ClearRewindSessionMaps();
        _sampleAccum = 0f;
        _hasRecordedInitialFrame = false;
    }

    public override void _PhysicsProcess(double delta)
    {
        SyncCoreConfig();

        bool keyboardHeld = PollKeyboardRewindHeld();
        // Falling edge on physical Ctrl+Z clears any HUD-forwarded hold so releasing Ctrl before Z never sticks.
        if (_prevKeyboardRewindHeld && !keyboardHeld)
        {
            _externalRewindHeld = false;
        }
        _prevKeyboardRewindHeld = keyboardHeld;

        bool wantsRewind = _externalRewindHeld || keyboardHeld;
        UpdateRewindState(wantsRewind);

        float physicsDt = (float)delta;

        if (Core.IsRewinding)
        {
            // Keep rewind smooth at configured reverse playback speed (1.8x default) even during 0.25x Slow-Mo.
            float unscaledDt = Engine.TimeScale > 0.01 ? (float)(delta / Engine.TimeScale) : physicsDt;
            float clampedDt = Math.Clamp(unscaledDt, 0f, 0.1f);
            StepRewindFrame(clampedDt);
        }
        else
        {
            StepLiveRecording(physicsDt);
        }
    }

    private void SyncCoreConfig()
    {
        Core.RewindSpeedMultiplier = MathF.Max(0.25f, RewindSpeedMultiplier);
        Core.VoidParkThresholdY = VoidParkThresholdY;
        Core.VoidUnparkThresholdY = VoidUnparkThresholdY;
        Core.VoidGraceSeconds = MathF.Max(1.0f, VoidGraceSeconds);
    }

    private void ClearRewindSessionMaps()
    {
        _undoneSpawnedBodyIds.Clear();
        _remappedLiveBodyByHistoricId.Clear();
        _restoredNodeIdByOldId.Clear();
        _restoredNodePosByOldId.Clear();
    }

    private bool PollKeyboardRewindHeld()
    {
        // Do not hijack Ctrl+Z while typing inside a UI text field (e.g. blueprint save name).
        Control? focusOwner = GetViewport()?.GuiGetFocusOwner();
        if (focusOwner is LineEdit or TextEdit) return false;

        return Input.IsKeyPressed(Key.Z) && (Input.IsKeyPressed(Key.Ctrl) || Input.IsKeyPressed(Key.Meta));
    }

    private void UpdateRewindState(bool wantsRewind)
    {
        if (wantsRewind && !Core.IsRewinding)
        {
            StartRewind();
        }
        else if (!wantsRewind && Core.IsRewinding)
        {
            StopRewindAndCommit();
        }
    }

    private void StartRewind()
    {
        if (Core.BufferedFrameCount == 0) return;

        // Capture the immediate pre-rewind instant when time has advanced past the last 20 Hz keyframe.
        if (_rewindClock > Core.NewestTimestamp + 1e-4f)
        {
            CaptureFrameToCore();
        }

        if (!Core.BeginRewind()) return;

        ClearRewindSessionMaps();

        // Smoothly evaporate GPU water into mist instead of consuming VRAM particle history.
        SandboxServices.Instance?.FluidWater?.BeginRewindEvaporation();

        _deadIdsScratch.Clear();
        foreach (var kvp in _trackedBodies)
        {
            TrackedBodyRecord rec = kvp.Value;
            if (!GodotObject.IsInstanceValid(rec.Body))
            {
                _deadIdsScratch.Add(kvp.Key);
                continue;
            }

            if (!rec.IsParkedInVoid)
            {
                CaptureLiveBodyFlags(rec, rec.Body);
            }
            rec.WasHiddenAtRewindStart = !rec.Body.Visible && !rec.IsParkedInVoid;
            FreezeBodyForRewind(rec);
        }

        for (int i = 0; i < _deadIdsScratch.Count; i++)
        {
            _trackedBodies.Remove(_deadIdsScratch[i]);
        }
    }

    private void StepRewindFrame(float dt)
    {
        Core.StepRewind(dt, _sampleScratch, _undoneEventsScratch, Core.RewindSpeedMultiplier);
        _rewindClock = Core.CurrentCursorTime;

        _seenIdsScratch.Clear();
        int sampleCount = _sampleScratch.Count;
        for (int i = 0; i < sampleCount; i++)
        {
            BodySample sample = _sampleScratch[i];
            int liveBodyId = sample.BodyId;

            if (!_trackedBodies.TryGetValue(liveBodyId, out TrackedBodyRecord? rec))
            {
                if (_remappedLiveBodyByHistoricId.TryGetValue(sample.BodyId, out int remappedId)
                    && _trackedBodies.TryGetValue(remappedId, out rec))
                {
                    liveBodyId = remappedId;
                }
                else
                {
                    continue;
                }
            }

            if (!GodotObject.IsInstanceValid(rec.Body)) continue;

            // Keep bodies whose creation event was already undone strictly hidden even across bracketing intervals.
            if (_undoneSpawnedBodyIds.Contains(sample.BodyId) || _undoneSpawnedBodyIds.Contains(liveBodyId))
            {
                rec.Body.Visible = false;
                rec.HiddenForUnbornState = true;
                continue;
            }

            _seenIdsScratch.Add(liveBodyId);

            bool wasVisible = rec.Body.Visible;
            rec.Body.GlobalTransform = new Transform3D(
                new Basis(ToGodotQuat(sample.Rot)),
                ToGodotVec3(sample.Pos)
            );

            bool keepHiddenInVoid = sample.WasParkedInVoid && sample.Pos.Y <= VoidUnparkThresholdY;
            rec.Body.Visible = !keepHiddenInVoid;
            rec.HiddenForUnbornState = false;
            if (!wasVisible && rec.Body.Visible)
            {
                rec.Body.ResetPhysicsInterpolation();
            }
        }

        // Hide bodies that did not yet exist at the rewound timestamp (e.g. shards from a future fracture).
        _deadIdsScratch.Clear();
        foreach (var kvp in _trackedBodies)
        {
            TrackedBodyRecord rec = kvp.Value;
            if (!GodotObject.IsInstanceValid(rec.Body))
            {
                _deadIdsScratch.Add(kvp.Key);
                continue;
            }

            if (!_seenIdsScratch.Contains(kvp.Key))
            {
                rec.Body.Visible = false;
                rec.HiddenForUnbornState = true;
            }
        }
        for (int i = 0; i < _deadIdsScratch.Count; i++)
        {
            _trackedBodies.Remove(_deadIdsScratch[i]);
        }

        // Dispatch inverse discrete event handlers in strict reverse chronological order.
        bool structuralMutated = false;
        int undoneCount = _undoneEventsScratch.Count;
        for (int i = 0; i < undoneCount; i++)
        {
            RewindDiscreteEvent evt = _undoneEventsScratch[i];
            if (evt.EventKind is (int)RewindEventKind.PiecePlaced
                or (int)RewindEventKind.PieceRemoved
                or (int)RewindEventKind.PieceFractured
                or (int)RewindEventKind.IslandDetached)
            {
                structuralMutated = true;
            }
            HandleInverseEvent(evt);
            InverseEventTriggered?.Invoke(evt);
        }

        if (structuralMutated && SandboxServices.Instance?.Structural != null)
        {
            SandboxServices.Instance.Structural.OccupancyDirty = true;
        }
    }

    private void StopRewindAndCommit()
    {
        RewindCommitResult result = Core.CommitRewindCursor();
        _rewindClock = result.CommittedTime;
        _sampleAccum = 0f;

        _commitLookupScratch.Clear();
        int restoredCount = result.RestoredBodies.Count;
        for (int i = 0; i < restoredCount; i++)
        {
            BodySample s = result.RestoredBodies[i];
            _commitLookupScratch[s.BodyId] = s;
            if (_remappedLiveBodyByHistoricId.TryGetValue(s.BodyId, out int remappedLiveId))
            {
                _commitLookupScratch[remappedLiveId] = s with { BodyId = remappedLiveId };
            }
        }

        _deadIdsScratch.Clear();
        foreach (var kvp in _trackedBodies)
        {
            int bodyId = kvp.Key;
            TrackedBodyRecord rec = kvp.Value;
            if (!GodotObject.IsInstanceValid(rec.Body))
            {
                _deadIdsScratch.Add(bodyId);
                continue;
            }

            // Bodies whose creation/fracture/detach event was undone must NEVER be unfrozen inside restored pieces.
            if (_undoneSpawnedBodyIds.Contains(bodyId))
            {
                DisposeUnbornBody(bodyId, rec);
                continue;
            }

            if (_commitLookupScratch.TryGetValue(bodyId, out BodySample sample))
            {
                rec.HasCachedSample = false;
                bool wasVisible = rec.Body.Visible;
                rec.Body.GlobalTransform = new Transform3D(
                    new Basis(ToGodotQuat(sample.Rot)),
                    ToGodotVec3(sample.Pos)
                );

                bool remainParked = Core.IsBodyParkedInVoid(bodyId)
                    || (sample.WasParkedInVoid && sample.Pos.Y <= VoidUnparkThresholdY);

                if (remainParked)
                {
                    rec.IsParkedInVoid = true;
                    rec.HiddenForUnbornState = false;
                    rec.WasFrozenByRewind = false;
                    rec.Body.LinearVelocity = GVec3.Zero;
                    rec.Body.AngularVelocity = GVec3.Zero;
                    rec.Body.CollisionLayer = 0;
                    rec.Body.CollisionMask = 0;
                    rec.Body.FreezeMode = RigidBody3D.FreezeModeEnum.Kinematic;
                    rec.Body.Freeze = true;
                    rec.Body.Sleeping = true;
                    rec.Body.Visible = false;
                }
                else
                {
                    // Active body OR void-parked body restored above Y = -38m:
                    // un-park, unfreeze, restore original collision layers, and inject exact velocities!
                    rec.IsParkedInVoid = false;
                    rec.HiddenForUnbornState = false;
                    RestoreBodyCollisionAndFreeze(rec, unfreezeForLivePlay: true);
                    rec.Body.Visible = true;
                    if (!wasVisible)
                    {
                        rec.Body.ResetPhysicsInterpolation();
                    }
                    rec.Body.LinearVelocity = ToGodotVec3(sample.LinVel);
                    rec.Body.AngularVelocity = ToGodotVec3(sample.AngVel);
                    rec.Body.Sleeping = false;
                }
            }
            else if (rec.HiddenForUnbornState)
            {
                if (rec.WasHiddenAtRewindStart)
                {
                    rec.HiddenForUnbornState = false;
                    rec.WasFrozenByRewind = false;
                    rec.Body.Visible = false;
                }
                else
                {
                    DisposeUnbornBody(bodyId, rec);
                }
            }
            else if (rec.WasFrozenByRewind)
            {
                RestoreBodyCollisionAndFreeze(rec, unfreezeForLivePlay: !rec.SavedFreeze);
                rec.Body.Visible = rec.SavedVisible;
            }
        }

        for (int i = 0; i < _deadIdsScratch.Count; i++)
        {
            _trackedBodies.Remove(_deadIdsScratch[i]);
        }

        ClearRewindSessionMaps();

        if (SandboxServices.Instance?.Structural != null)
        {
            SandboxServices.Instance.Structural.OccupancyDirty = true;
        }
    }

    private void DisposeUnbornBody(int bodyId, TrackedBodyRecord rec)
    {
        _deadIdsScratch.Add(bodyId);
        Core.UnparkVoidBody(bodyId);
        rec.Body.Visible = false;
        rec.Body.CollisionLayer = 0;
        rec.Body.CollisionMask = 0;
        rec.Body.Freeze = true;
        if (!rec.Body.IsQueuedForDeletion())
        {
            rec.Body.QueueFree();
        }
    }

    private void StepLiveRecording(float dt)
    {
        _rewindClock += dt;

        _sampleAccum += dt;
        if (!_hasRecordedInitialFrame || _sampleAccum >= Core.SampleIntervalSec)
        {
            _hasRecordedInitialFrame = true;
            _sampleAccum = _sampleAccum >= Core.SampleIntervalSec
                ? MathF.Min(_sampleAccum - Core.SampleIntervalSec, Core.SampleIntervalSec)
                : 0f;

            // Auto-park any awake tracked body that falls below Y = -40m at 20 Hz cadence (zero 60 Hz interop!)
            _voidCheckScratch.Clear();
            _deadIdsScratch.Clear();
            foreach (var kvp in _trackedBodies)
            {
                TrackedBodyRecord rec = kvp.Value;
                if (!GodotObject.IsInstanceValid(rec.Body))
                {
                    _deadIdsScratch.Add(kvp.Key);
                    continue;
                }

                if (!rec.IsParkedInVoid && !rec.Body.Sleeping && rec.Body.GlobalPosition.Y < VoidParkThresholdY)
                {
                    _voidCheckScratch.Add(kvp.Key);
                }
            }

            for (int i = 0; i < _deadIdsScratch.Count; i++)
            {
                int deadId = _deadIdsScratch[i];
                _trackedBodies.Remove(deadId);
                Core.UnparkVoidBody(deadId);
            }

            for (int i = 0; i < _voidCheckScratch.Count; i++)
            {
                int parkId = _voidCheckScratch[i];
                if (_trackedBodies.TryGetValue(parkId, out TrackedBodyRecord? rec) && GodotObject.IsInstanceValid(rec.Body))
                {
                    ParkVoidBody(parkId, rec.Body);
                }
            }

            CaptureFrameToCore();
            DisposeExpiredVoidBodies();
        }
    }

    private void CaptureFrameToCore()
    {
        _recordScratch.Clear();
        _deadIdsScratch.Clear();

        foreach (var kvp in _trackedBodies)
        {
            TrackedBodyRecord rec = kvp.Value;
            if (!GodotObject.IsInstanceValid(rec.Body))
            {
                _deadIdsScratch.Add(kvp.Key);
                continue;
            }

            RigidBody3D body = rec.Body;
            // Skip hidden retired/pulverized shards & emptied islands so rewind keeps them hidden
            // until the cursor actually crosses back to when they were still solid & visible.
            if (!body.Visible && !rec.IsParkedInVoid)
            {
                rec.HasCachedSample = false;
                continue;
            }

            // Fast zero-math reuse for sleeping settled rubble chunks (exact lossless rewind preserved!)
            if (body.Sleeping && rec.HasCachedSample && !rec.IsParkedInVoid)
            {
                _recordScratch.Add(rec.LastSample);
                continue;
            }

            Transform3D xf = body.GlobalTransform;
            NumVec3 pos = ToNumVec3(xf.Origin);
            NumQuat rot = ToNumQuat(xf.Basis.Orthonormalized().GetRotationQuaternion());
            NumVec3 linVel = (rec.IsParkedInVoid || body.Sleeping) ? NumVec3.Zero : ToNumVec3(body.LinearVelocity);
            NumVec3 angVel = (rec.IsParkedInVoid || body.Sleeping) ? NumVec3.Zero : ToNumVec3(body.AngularVelocity);

            var sample = new BodySample(
                rec.BodyId,
                pos,
                rot,
                linVel,
                angVel,
                rec.IsParkedInVoid
            );
            rec.LastSample = sample;
            rec.HasCachedSample = !rec.IsParkedInVoid;
            _recordScratch.Add(sample);
        }

        for (int i = 0; i < _deadIdsScratch.Count; i++)
        {
            int deadId = _deadIdsScratch[i];
            _trackedBodies.Remove(deadId);
            Core.UnparkVoidBody(deadId);
        }

        Core.RecordFrame(_rewindClock, CollectionsMarshal.AsSpan(_recordScratch));
    }

    private void DisposeExpiredVoidBodies()
    {
        _expiredIdsScratch.Clear();
        int expiredCount = Core.DrainExpiredVoidBodies(_expiredIdsScratch);
        for (int i = 0; i < expiredCount; i++)
        {
            int bodyId = _expiredIdsScratch[i];
            if (_trackedBodies.TryGetValue(bodyId, out TrackedBodyRecord? rec))
            {
                _trackedBodies.Remove(bodyId);
                if (GodotObject.IsInstanceValid(rec.Body) && !rec.Body.IsQueuedForDeletion())
                {
                    rec.Body.QueueFree();
                }
            }
        }
    }

    private static void CaptureLiveBodyFlags(TrackedBodyRecord rec, RigidBody3D body, bool preserveExistingCollisionIfZero = false)
    {
        if (!preserveExistingCollisionIfZero || body.CollisionLayer != 0 || rec.SavedCollisionLayer == 0)
        {
            rec.SavedCollisionLayer = body.CollisionLayer;
        }
        if (!preserveExistingCollisionIfZero || body.CollisionMask != 0 || rec.SavedCollisionMask == 0)
        {
            rec.SavedCollisionMask = body.CollisionMask;
        }
        rec.SavedFreeze = body.Freeze;
        rec.SavedFreezeMode = body.FreezeMode;
        rec.SavedVisible = body.Visible;
    }

    private static void FreezeBodyForRewind(TrackedBodyRecord rec)
    {
        rec.Body.FreezeMode = RigidBody3D.FreezeModeEnum.Kinematic;
        rec.Body.Freeze = true;
        rec.Body.CollisionLayer = 0;
        rec.Body.CollisionMask = 0;
        rec.WasFrozenByRewind = true;
    }

    private static void RestoreBodyCollisionAndFreeze(TrackedBodyRecord rec, bool unfreezeForLivePlay)
    {
        rec.Body.CollisionLayer = rec.SavedCollisionLayer;
        rec.Body.CollisionMask = rec.SavedCollisionMask;
        rec.Body.FreezeMode = rec.SavedFreezeMode;
        rec.Body.Freeze = !unfreezeForLivePlay;
        rec.WasFrozenByRewind = false;
    }

    private void HandleInverseEvent(RewindDiscreteEvent evt)
    {
        SandboxServices? services = SandboxServices.Instance;
        if (services == null) return;

        var kind = (RewindEventKind)evt.EventKind;
        try
        {
            switch (kind)
            {
                case RewindEventKind.PiecePlaced:
                    UndoPiecePlaced(services, evt);
                    break;

                case RewindEventKind.PieceRemoved:
                    UndoPieceRemovedOrFractured(services, evt);
                    break;

                case RewindEventKind.PieceFractured:
                    UndoPieceRemovedOrFractured(services, evt);
                    break;

                case RewindEventKind.IslandDetached:
                    UndoIslandDetached(services, evt);
                    break;

                case RewindEventKind.PropSpawned:
                    UndoPropSpawned(evt);
                    break;

                case RewindEventKind.PropExploded:
                    UndoPropExploded(services, evt);
                    break;

                case RewindEventKind.FireIgnited:
                    UndoFireIgnited(services, evt);
                    break;

                case RewindEventKind.FireExtinguished:
                    UndoFireExtinguished(services, evt);
                    break;
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[TimeRewindEngine] Non-fatal inverse event error ({kind}, target={evt.TargetId}): {ex.Message}");
        }
    }

    private static void UndoPiecePlaced(SandboxServices services, RewindDiscreteEvent evt)
    {
        IStructuralEngine? structural = services.Structural;
        if (structural == null) return;

        if (TryParseJson(evt.PayloadJson, out JsonDocument? doc) && doc != null)
        {
            using (doc)
            {
                if (TryReadGridPos(doc.RootElement, out GridPos gpos))
                {
                    if (structural.RemovePieceAt(gpos, runStressCheck: false))
                    {
                        return;
                    }
                }
            }
        }

        if (evt.TargetId >= 0)
        {
            structural.RemovePiece(evt.TargetId, runStressCheck: false);
        }
    }

    private void UndoPieceRemovedOrFractured(SandboxServices services, RewindDiscreteEvent evt)
    {
        IStructuralEngine? structural = services.Structural;
        if (structural == null) return;
        if (!TryParseJson(evt.PayloadJson, out JsonDocument? doc) || doc == null) return;

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (TryReadGridPos(root, out GridPos gpos))
            {
                int rotY = ReadInt(root, 0, "rot_y", "rotY", "RotY", "rot");
                string pieceId = ReadString(root, "wall", "piece_id", "pieceId", "PieceId", "piece", "Piece");
                string materialId = ReadString(root, "concrete", "material_id", "materialId", "MaterialId", "mat", "Mat");

                int restoredNodeId;
                if (!structural.TryGetNodeAt(gpos, out restoredNodeId))
                {
                    restoredNodeId = structural.PlacePiece(gpos, rotY, pieceId, materialId, runStressCheck: false);
                }

                if (evt.TargetId >= 0)
                {
                    _restoredNodePosByOldId[evt.TargetId] = gpos;
                    if (restoredNodeId >= 0)
                    {
                        _restoredNodeIdByOldId[evt.TargetId] = restoredNodeId;
                    }
                }
            }

            if (TryGetProperty(root, out JsonElement shardArr, "shard_body_ids", "shardBodyIds", "ShardBodyIds")
                && shardArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement elem in shardArr.EnumerateArray())
                {
                    if (elem.TryGetInt32(out int shardId))
                    {
                        HideTrackedBodyAsUnborn(shardId);
                    }
                }
            }
        }
    }

    private void UndoIslandDetached(SandboxServices services, RewindDiscreteEvent evt)
    {
        if (evt.TargetId >= 0)
        {
            HideTrackedBodyAsUnborn(evt.TargetId);
        }

        IStructuralEngine? structural = services.Structural;
        if (structural == null) return;
        if (!TryParseJson(evt.PayloadJson, out JsonDocument? doc) || doc == null) return;

        using (doc)
        {
            JsonElement root = doc.RootElement;

            if (TryReadInt(root, out int bodyId, "body_id", "bodyId", "BodyId"))
            {
                HideTrackedBodyAsUnborn(bodyId);
            }

            // Format A: array of piece objects ({ pos/grid_pos, rot_y, piece_id/piece, material_id/mat }).
            if (TryGetProperty(root, out JsonElement piecesElem, "pieces", "Pieces")
                && piecesElem.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in piecesElem.EnumerateArray())
                {
                    if (!TryReadGridPos(item, out GridPos gpos)) continue;
                    int rotY = ReadInt(item, 0, "rot_y", "rotY", "RotY", "rot");
                    string pieceId = ReadString(item, "wall", "piece_id", "pieceId", "PieceId", "piece", "Piece");
                    string matId = ReadString(item, "concrete", "material_id", "materialId", "MaterialId", "mat", "Mat");
                    if (!structural.TryGetNodeAt(gpos, out _))
                    {
                        structural.PlacePiece(gpos, rotY, pieceId, matId, runStressCheck: false);
                    }
                }
                return;
            }

            // Format B: parallel arrays matching IslandDetachEvent (positions, rotations, piece_ids, material_ids).
            if (TryGetProperty(root, out JsonElement posArr, "positions", "Positions")
                && posArr.ValueKind == JsonValueKind.Array)
            {
                TryGetProperty(root, out JsonElement rotArr, "rotations", "Rotations");
                TryGetProperty(root, out JsonElement pieceArr, "piece_ids", "pieceIds", "PieceIds");
                TryGetProperty(root, out JsonElement matArr, "material_ids", "materialIds", "MaterialIds");

                int count = posArr.GetArrayLength();
                for (int i = 0; i < count; i++)
                {
                    if (!TryParseGridPosElement(posArr[i], out GridPos gpos)) continue;
                    int rotY = rotArr.ValueKind == JsonValueKind.Array && i < rotArr.GetArrayLength()
                        ? rotArr[i].GetInt32()
                        : 0;
                    string pieceId = pieceArr.ValueKind == JsonValueKind.Array && i < pieceArr.GetArrayLength()
                        ? (pieceArr[i].GetString() ?? "wall")
                        : "wall";
                    string matId = matArr.ValueKind == JsonValueKind.Array && i < matArr.GetArrayLength()
                        ? (matArr[i].GetString() ?? "concrete")
                        : "concrete";

                    if (!structural.TryGetNodeAt(gpos, out _))
                    {
                        structural.PlacePiece(gpos, rotY, pieceId, matId, runStressCheck: false);
                    }
                }
            }
        }
    }

    private void UndoPropSpawned(RewindDiscreteEvent evt)
    {
        if (evt.TargetId >= 0)
        {
            HideTrackedBodyAsUnborn(evt.TargetId);
            if (_remappedLiveBodyByHistoricId.TryGetValue(evt.TargetId, out int remappedId))
            {
                HideTrackedBodyAsUnborn(remappedId);
            }
        }
    }

    private void UndoPropExploded(SandboxServices services, RewindDiscreteEvent evt)
    {
        if (evt.TargetId >= 0 && _trackedBodies.TryGetValue(evt.TargetId, out TrackedBodyRecord? rec)
            && GodotObject.IsInstanceValid(rec.Body))
        {
            _undoneSpawnedBodyIds.Remove(evt.TargetId);
            rec.HiddenForUnbornState = false;
            rec.Body.Visible = true;
            return;
        }

        IPropManager? props = services.Props;
        if (props == null) return;
        if (!TryParseJson(evt.PayloadJson, out JsonDocument? doc) || doc == null) return;

        using (doc)
        {
            JsonElement root = doc.RootElement;
            string propId = ReadString(root, "explosive_barrel", "prop_id", "propId", "PropId", "prop", "Prop");
            float rotDeg = ReadFloat(root, 0f, "rot_deg", "rotDeg", "RotDeg");
            if (TryReadWorldVec3(root, out GVec3 worldPos))
            {
                _lastRegisteredBodyId = -1;
                Node3D? spawned = props.SpawnProp(propId, worldPos, rotDeg);
                if (spawned != null && evt.TargetId >= 0 && _lastRegisteredBodyId >= 0)
                {
                    // Remap historical prop ID -> freshly respawned prop body so historical samples drive it smoothly in reverse!
                    _remappedLiveBodyByHistoricId[evt.TargetId] = _lastRegisteredBodyId;
                    _undoneSpawnedBodyIds.Remove(evt.TargetId);
                    _undoneSpawnedBodyIds.Remove(_lastRegisteredBodyId);
                }
            }
        }
    }

    private void UndoFireIgnited(SandboxServices services, RewindDiscreteEvent evt)
    {
        IElementalFireEngine? fire = services.ElementalFire;
        IStructuralEngine? structural = services.Structural;

        float radius = 2.6f;
        float prevChar = 0f;
        float prevSoot = 0f;
        float prevWet = 0f;
        bool hasWorldPos = false;
        GVec3 worldPos = GVec3.Zero;

        if (TryParseJson(evt.PayloadJson, out JsonDocument? doc) && doc != null)
        {
            using (doc)
            {
                JsonElement root = doc.RootElement;
                radius = ReadFloat(root, radius, "radius", "Radius");
                prevChar = ReadFloat(root, 0f, "prev_char", "prevChar", "char_amount", "charAmount", "char");
                prevSoot = ReadFloat(root, 0f, "prev_soot", "prevSoot", "soot_amount", "sootAmount", "soot");
                prevWet = ReadFloat(root, 0f, "prev_wetness", "prevWetness", "wetness", "Wetness");
                hasWorldPos = TryReadWorldVec3(root, out worldPos);
            }
        }

        if (evt.TargetId >= 0 && structural != null)
        {
            int resolvedNodeId = _restoredNodeIdByOldId.TryGetValue(evt.TargetId, out int remappedNode)
                ? remappedNode
                : evt.TargetId;

            structural.SetNodeThermalVisuals(resolvedNodeId, prevChar, prevSoot, prevWet);
            if (!hasWorldPos)
            {
                if (structural.TryGetNodeInfo(resolvedNodeId, out GridPos gpos, out _, out _, out _, out _))
                {
                    worldPos = ToGodotVec3(gpos.ToWorldCenter());
                    hasWorldPos = true;
                }
                else if (_restoredNodePosByOldId.TryGetValue(evt.TargetId, out GridPos restoredPos))
                {
                    worldPos = ToGodotVec3(restoredPos.ToWorldCenter());
                    hasWorldPos = true;
                }
            }
        }

        if (fire != null && hasWorldPos)
        {
            fire.ApplyWaterCooling(worldPos, radius, 12.0f);
        }
    }

    private void UndoFireExtinguished(SandboxServices services, RewindDiscreteEvent evt)
    {
        IElementalFireEngine? fire = services.ElementalFire;
        if (fire == null) return;

        float heat = 1.0f;
        float radius = 2.2f;
        bool hasWorldPos = false;
        GVec3 worldPos = GVec3.Zero;

        if (TryParseJson(evt.PayloadJson, out JsonDocument? doc) && doc != null)
        {
            using (doc)
            {
                JsonElement root = doc.RootElement;
                heat = ReadFloat(root, 1.0f, "heat", "Heat", "heat_amount", "heatAmount");
                radius = ReadFloat(root, 2.2f, "radius", "Radius");
                hasWorldPos = TryReadWorldVec3(root, out worldPos);
            }
        }

        if (evt.TargetId >= 0)
        {
            int resolvedNodeId = _restoredNodeIdByOldId.TryGetValue(evt.TargetId, out int remappedNode)
                ? remappedNode
                : evt.TargetId;
            fire.IgniteNode(resolvedNodeId, heat);
        }
        else if (hasWorldPos)
        {
            fire.IgniteAt(worldPos, radius, heat);
        }
    }

    private void HideTrackedBodyAsUnborn(int bodyId)
    {
        _undoneSpawnedBodyIds.Add(bodyId);
        if (_trackedBodies.TryGetValue(bodyId, out TrackedBodyRecord? rec) && GodotObject.IsInstanceValid(rec.Body))
        {
            rec.HiddenForUnbornState = true;
            rec.Body.Visible = false;
        }
    }

    private static NumVec3 ToNumVec3(GVec3 v) => new(v.X, v.Y, v.Z);
    private static GVec3 ToGodotVec3(NumVec3 v) => new(v.X, v.Y, v.Z);
    private static NumQuat ToNumQuat(GQuat q) => new(q.X, q.Y, q.Z, q.W);
    private static GQuat ToGodotQuat(NumQuat q)
    {
        float lenSq = q.LengthSquared();
        if (lenSq <= 1e-8f) return GQuat.Identity;
        NumQuat n = NumQuat.Normalize(q);
        return new GQuat(n.X, n.Y, n.Z, n.W);
    }

    private static bool TryParseJson(string? json, out JsonDocument? doc)
    {
        doc = null;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetProperty(JsonElement obj, out JsonElement value, params string[] names)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (obj.TryGetProperty(names[i], out value)) return true;
            }
        }
        value = default;
        return false;
    }

    private static bool TryReadInt(JsonElement obj, out int value, params string[] names)
    {
        if (TryGetProperty(obj, out JsonElement prop, names) && prop.TryGetInt32(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    private static int ReadInt(JsonElement obj, int fallback, params string[] names) =>
        TryReadInt(obj, out int v, names) ? v : fallback;

    private static float ReadFloat(JsonElement obj, float fallback, params string[] names)
    {
        if (TryGetProperty(obj, out JsonElement prop, names) && prop.TryGetSingle(out float v))
        {
            return v;
        }
        return fallback;
    }

    private static string ReadString(JsonElement obj, string fallback, params string[] names)
    {
        if (TryGetProperty(obj, out JsonElement prop, names) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString() ?? fallback;
        }
        return fallback;
    }

    private static bool TryReadGridPos(JsonElement root, out GridPos gpos)
    {
        if (TryGetProperty(root, out JsonElement posElem, "grid_pos", "gridPos", "GridPos", "pos", "Pos"))
        {
            return TryParseGridPosElement(posElem, out gpos);
        }

        if (TryReadInt(root, out int x, "x", "X")
            && TryReadInt(root, out int y, "y", "Y")
            && TryReadInt(root, out int z, "z", "Z"))
        {
            gpos = new GridPos(x, y, z);
            return true;
        }

        gpos = default;
        return false;
    }

    private static bool TryParseGridPosElement(JsonElement elem, out GridPos gpos)
    {
        if (elem.ValueKind == JsonValueKind.Array && elem.GetArrayLength() >= 3)
        {
            if (elem[0].TryGetInt32(out int x) && elem[1].TryGetInt32(out int y) && elem[2].TryGetInt32(out int z))
            {
                gpos = new GridPos(x, y, z);
                return true;
            }
        }
        else if (elem.ValueKind == JsonValueKind.Object)
        {
            if (TryReadInt(elem, out int x, "x", "X")
                && TryReadInt(elem, out int y, "y", "Y")
                && TryReadInt(elem, out int z, "z", "Z"))
            {
                gpos = new GridPos(x, y, z);
                return true;
            }
        }

        gpos = default;
        return false;
    }

    private static bool TryReadWorldVec3(JsonElement root, out GVec3 vec)
    {
        if (TryGetProperty(root, out JsonElement posElem, "world_pos", "worldPos", "WorldPos", "pos", "Pos"))
        {
            if (posElem.ValueKind == JsonValueKind.Array && posElem.GetArrayLength() >= 3)
            {
                if (posElem[0].TryGetSingle(out float x)
                    && posElem[1].TryGetSingle(out float y)
                    && posElem[2].TryGetSingle(out float z))
                {
                    vec = new GVec3(x, y, z);
                    return true;
                }
            }
            else if (posElem.ValueKind == JsonValueKind.Object)
            {
                if (TryGetProperty(posElem, out JsonElement px, "x", "X") && px.TryGetSingle(out float x)
                    && TryGetProperty(posElem, out JsonElement py, "y", "Y") && py.TryGetSingle(out float y)
                    && TryGetProperty(posElem, out JsonElement pz, "z", "Z") && pz.TryGetSingle(out float z))
                {
                    vec = new GVec3(x, y, z);
                    return true;
                }
            }
        }

        if (TryGetProperty(root, out JsonElement rx, "x", "X") && rx.TryGetSingle(out float fx)
            && TryGetProperty(root, out JsonElement ry, "y", "Y") && ry.TryGetSingle(out float fy)
            && TryGetProperty(root, out JsonElement rz, "z", "Z") && rz.TryGetSingle(out float fz))
        {
            vec = new GVec3(fx, fy, fz);
            return true;
        }

        vec = GVec3.Zero;
        return false;
    }
}
