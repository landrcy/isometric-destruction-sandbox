using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool 6: Throwable Dynamite (hotkey 6).
/// - Left-click throws a physical lit dynamite bundle (RigidBody3D with Jolt swept CCD, bouncing
///   collisions, tumbling spin, and visibly burning 2.0-second sparking cord fuse) directly along a
///   dynamic parabolic arc toward your cursor.
/// - Right-click tosses a gentler close-range lob onto ledges, roofs, or column bases.
/// - Detonates after 2.0s in a compact surgical explosion (2.15m radius) that pops bricks, cascades
///   connected glass bays, and chain-detonates nearby barrels or dynamite sticks.
/// </summary>
public partial class DynamiteTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Dynamite;

    private const float ThrowCooldownSec = 0.16f;
    private const int MaxLiveSticks = 24;

    private GizmoCanvas _gizmo = null!;
    private Node3D _sticksContainer = null!;
    private readonly List<DynamiteBody> _sticks = new(24);
    private readonly Random _rng = new();

    private bool _isActive;
    private float _throwCooldown;
    private float _simClock;
    private float _pulseTime;
    private bool _scriptedAimActive;
    private Vector3 _scriptedAimOrigin;
    private Vector3 _scriptedAimTarget;
    private Vector3 _scriptedAimNormal = Vector3.Up;
    private bool _scriptedAimShortLob;

    public bool IsScriptedOverride => _scriptedAimActive;

    public int ActiveDynamiteCount
    {
        get
        {
            PruneSticks();
            int live = 0;
            for (int i = 0; i < _sticks.Count; i++)
            {
                if (_sticks[i].IsActiveInWorld)
                    live++;
            }
            return live;
        }
    }

    public override void _Ready()
    {
        Name = "DynamiteTool";

        _gizmo = new GizmoCanvas("DynamiteAimGizmo");
        AddChild(_gizmo.Instance);

        _sticksContainer = new Node3D { Name = "ActiveDynamiteSticks" };
        AddChild(_sticksContainer);

        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.BlastTriggered += OnBlastTriggered;
            SandboxServices.Instance.AntimatterTriggered += OnAntimatterTriggered;
            SandboxServices.Instance.AntimatterPullTicked += OnAntimatterPullTicked;
        }
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.BlastTriggered -= OnBlastTriggered;
            SandboxServices.Instance.AntimatterTriggered -= OnAntimatterTriggered;
            SandboxServices.Instance.AntimatterPullTicked -= OnAntimatterPullTicked;
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind?.IsRewinding ?? false)
        {
            float mult = (rewind as DestructionSandbox.Rewind.TimeRewindEngine)?.RewindSpeedMultiplier ?? 1.8f;
            _simClock = MathF.Max(0f, _simClock - dt * mult);
        }
        else
        {
            _simClock += dt;
        }
    }

    public void OnActivated()
    {
        _isActive = true;
        _gizmo.Clear();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _scriptedAimActive = false;
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
        PruneSticks();
        // Keep active sticks ticking in the world (e.g. if user hides HUD with H); only clear gizmo!
    }

    public void ClearAllSticks()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
        for (int i = 0; i < _sticks.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_sticks[i]))
                _sticks[i].QueueFree();
        }
        _sticks.Clear();
    }

    public void SetScriptedAimPreview(Vector3 origin, Vector3 target, Vector3 surfaceNormal, bool shortLob = false)
    {
        _scriptedAimActive = true;
        _scriptedAimOrigin = origin;
        _scriptedAimTarget = target;
        _scriptedAimNormal = surfaceNormal.LengthSquared() > 1e-4f ? surfaceNormal.Normalized() : Vector3.Up;
        _scriptedAimShortLob = shortLob;
        DrawThrowPreviewArc(_scriptedAimOrigin, _scriptedAimTarget, _scriptedAimNormal, _scriptedAimShortLob);
    }

    public void ClearScriptedAimPreview()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || pointerOverUi) return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
                return;

            if (mb.ButtonIndex == MouseButton.Left || mb.ButtonIndex == MouseButton.Right)
            {
                if (_throwCooldown > 0f) return;
                bool shortLob = mb.ButtonIndex == MouseButton.Right;
                if (TryThrowAtCursor(camera, mb.Position, shortLob) != null)
                {
                    _throwCooldown = ThrowCooldownSec;
                    GetViewport().SetInputAsHandled();
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        _pulseTime += dt;
        if (_throwCooldown > 0f)
            _throwCooldown = MathF.Max(0f, _throwCooldown - dt);

        if (_scriptedAimActive)
        {
            DrawThrowPreviewArc(_scriptedAimOrigin, _scriptedAimTarget, _scriptedAimNormal, _scriptedAimShortLob);
            return;
        }

        if (pointerOverUi)
        {
            _gizmo.Clear();
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out Vector3 aimNormal, out _))
        {
            _gizmo.Clear();
            return;
        }

        DrawThrowPreviewGizmo(camera, aimPos, aimNormal);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    public DynamiteBody? TryThrowAtCursor(Camera3D camera, Vector2 screenPos, bool shortLob = false)
    {
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out Vector3 aimNormal, out _))
            return null;

        // Slight surface offset so aiming at a vertical wall hits cleanly right in front of the wall face
        Vector3 target = aimPos + aimNormal * 0.14f;
        Vector3 origin = ToGd(DynamiteThrowMath.ComputeThrowOrigin(ToNum(target), ToNum(camera.GlobalPosition), shortLob));
        return ThrowDynamite(origin, target, shortLob);
    }

    /// <summary>
    /// Spawns and launches a live physical 2.0-second DynamiteBody from <paramref name="origin"/>
    /// along an exact parabolic arc toward <paramref name="target"/>.
    /// </summary>
    public DynamiteBody? ThrowDynamite(
        Vector3 origin,
        Vector3 target,
        bool shortLob = false,
        float fuseDurationSec = DynamiteThrowMath.DefaultFuseDurationSec)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return null;

        PruneSticks();
        EnforceLiveCap();

        Vector3 vel = ToGd(DynamiteThrowMath.SolveBallisticThrow(ToNum(origin), ToNum(target), shortLob, out _));

        // Lively end-over-end tumble spin so the burning fuse visibly trails sparks through the air!
        Vector3 throwRight = vel.Cross(Vector3.Up);
        throwRight = throwRight.LengthSquared() > 1e-4f ? throwRight.Normalized() : Vector3.Right;
        Vector3 spin = throwRight * (shortLob ? 5.2f : 8.4f)
            + new Vector3(
                ((float)_rng.NextDouble() * 2f - 1f) * 2.4f,
                ((float)_rng.NextDouble() * 2f - 1f) * 3.0f,
                ((float)_rng.NextDouble() * 2f - 1f) * 2.4f);

        int bodyId = PropPhysicsUtil.AllocatePropBodyId();
        var stick = new DynamiteBody();
        _sticksContainer.AddChild(stick);
        stick.Initialize(bodyId, origin, vel, spin, _simClock, fuseDurationSec);
        _sticks.Add(stick);

        SandboxServices.Instance?.Audio?.PlayUiClick(shortLob ? 1.18f : 1.38f);
        return stick;
    }

    private void OnBlastTriggered(BlastEvent blast)
    {
        PruneSticks();
        var snapshot = _sticks.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            DynamiteBody s = snapshot[i];
            if (GodotObject.IsInstanceValid(s) && s.IsActiveInWorld)
                s.ApplyNearbyBlast(blast);
        }
    }

    private void OnAntimatterTriggered(Vector3 origin, float radius)
    {
        PruneSticks();
        float reach = radius + 0.45f;
        var snapshot = _sticks.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            DynamiteBody s = snapshot[i];
            if (GodotObject.IsInstanceValid(s) && s.IsActiveInWorld && s.GlobalPosition.DistanceTo(origin) <= reach)
                s.AnnihilateSilently();
        }
    }

    private void OnAntimatterPullTicked(Vector3 origin, float eatRadius, float pullRadius, float pullStrength, float dt)
    {
        if (dt <= 0f) return;
        PruneSticks();
        var originSys = ToNum(origin);
        var snapshot = _sticks.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            DynamiteBody s = snapshot[i];
            if (!GodotObject.IsInstanceValid(s) || !s.IsActiveInWorld)
                continue;

            float dist = s.GlobalPosition.DistanceTo(origin);
            if (eatRadius > 0.08f && dist <= eatRadius + 0.35f)
            {
                s.AnnihilateSilently();
                continue;
            }

            if (pullStrength <= 0.01f || dist > pullRadius)
                continue;

            NumVec3 accelSys = AntimatterMath.ComputeGravityPullAcceleration(
                ToNum(s.GlobalPosition), originSys, pullRadius, pullStrength, maxAccelMps2: 68.0f);
            if (accelSys.LengthSquared() <= 1e-4f)
                continue;

            s.Sleeping = false;
            s.ApplyCentralImpulse(ToGd(accelSys) * s.Mass * dt);
        }
    }

    private void DrawThrowPreviewGizmo(Camera3D camera, Vector3 aimPos, Vector3 aimNormal)
    {
        Vector3 target = aimPos + aimNormal * 0.14f;
        Vector3 origin = ToGd(DynamiteThrowMath.ComputeThrowOrigin(ToNum(target), ToNum(camera.GlobalPosition), shortLob: false));
        DrawThrowPreviewArc(origin, aimPos, aimNormal, shortLob: false);
    }

    private void DrawThrowPreviewArc(Vector3 origin, Vector3 aimPos, Vector3 aimNormal, bool shortLob)
    {
        Vector3 target = aimPos + aimNormal * 0.14f;
        NumVec3 velNum = DynamiteThrowMath.SolveBallisticThrow(ToNum(origin), ToNum(target), shortLob, out float flightTime);

        float pulse = 0.85f + 0.15f * MathF.Sin(_pulseTime * 7.0f);
        Color arcCol = new(1.0f, 0.44f, 0.14f, 0.86f);
        Color coreCol = new(0.96f, 0.22f, 0.14f, 0.94f);
        Color blastRingCol = new(1.0f, 0.56f, 0.18f, 0.34f);

        // Clean dashed parabolic throw arc so aiming onto ledges & through windows feels effortless
        const int steps = 16;
        for (int i = 0; i < steps; i += 2)
        {
            float t0 = (i / (float)steps) * flightTime;
            float t1 = (Math.Min(steps, i + 1) / (float)steps) * flightTime;
            Vector3 p0 = ToGd(DynamiteThrowMath.SampleArcPoint(ToNum(origin), velNum, t0));
            Vector3 p1 = ToGd(DynamiteThrowMath.SampleArcPoint(ToNum(origin), velNum, t1));
            _gizmo.AddLine(p0, p1, arcCol);
        }

        // Compact target ring + crosshair + subtle 2.15m small-blast preview footprint
        _gizmo.AddRing(aimPos, aimNormal, 0.36f * pulse, 20, coreCol, 0.04f);
        _gizmo.AddCrosshair(aimPos, aimNormal, 0.24f, coreCol, 0.04f);
        _gizmo.AddRing(aimPos, aimNormal, DynamiteThrowMath.BlastRadiusMeters, 32, blastRingCol, 0.03f);
        _gizmo.Commit();
    }

    private void EnforceLiveCap()
    {
        int live = 0;
        for (int i = 0; i < _sticks.Count; i++)
        {
            if (_sticks[i].IsActiveInWorld)
                live++;
        }

        if (live < MaxLiveSticks)
            return;

        for (int i = 0; i < _sticks.Count && live >= MaxLiveSticks; i++)
        {
            if (_sticks[i].IsActiveInWorld)
            {
                _sticks[i].QueueFree();
                _sticks.RemoveAt(i);
                i--;
                live--;
            }
        }
    }

    private void PruneSticks()
    {
        for (int i = _sticks.Count - 1; i >= 0; i--)
        {
            DynamiteBody s = _sticks[i];
            if (s == null || !GodotObject.IsInstanceValid(s) || s.IsQueuedForDeletion())
                _sticks.RemoveAt(i);
        }
    }

    private static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToGd(NumVec3 v) => new(v.X, v.Y, v.Z);
}
