using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool 9: Molotov Cocktail (hotkey 9).
/// - Left-click throws a blazing glass Molotov Cocktail bottle along a dynamic parabolic arc
///   toward your cursor, shattering instantly on impact to splash persistent burning gasoline.
/// - Right-click tosses a gentle close-range lob onto walls, rooftops, or through windows.
/// - Ignites flammable wood/timber/shingles voxel-by-voxel, drips burning fuel down tall walls,
///   shatters fragile glass on direct hit, scorches masonry, and cooks off nearby explosive barrels.
/// </summary>
public partial class MolotovTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Molotov;

    private const float ThrowCooldownSec = 0.16f;
    private const int MaxLiveBottles = 24;

    private GizmoCanvas _gizmo = null!;
    private Node3D _bottlesContainer = null!;
    private readonly List<MolotovBody> _bottles = new(24);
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

    public int ActiveMolotovCount
    {
        get
        {
            PruneBottles();
            int live = 0;
            for (int i = 0; i < _bottles.Count; i++)
            {
                if (_bottles[i].IsActiveInWorld)
                    live++;
            }
            return live;
        }
    }

    public override void _Ready()
    {
        Name = "MolotovTool";

        _gizmo = new GizmoCanvas("MolotovAimGizmo");
        AddChild(_gizmo.Instance);

        _bottlesContainer = new Node3D { Name = "ActiveMolotovBottles" };
        AddChild(_bottlesContainer);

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
        PruneBottles();
    }

    public void ClearAllBottles()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
        for (int i = 0; i < _bottles.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_bottles[i]))
                _bottles[i].QueueFree();
        }
        _bottles.Clear();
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

        Vector3 target = aimPos + aimNormal * 0.10f;
        Vector3 origin = ToGd(MolotovMath.ComputeThrowOrigin(ToNum(target), ToNum(camera.GlobalPosition), shortLob: false));
        DrawThrowPreviewArc(origin, target, aimNormal, shortLob: false);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    public MolotovBody? TryThrowAtCursor(Camera3D camera, Vector2 screenPos, bool shortLob = false)
    {
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out Vector3 aimNormal, out _))
            return null;

        Vector3 target = aimPos + aimNormal * 0.10f;
        Vector3 origin = ToGd(MolotovMath.ComputeThrowOrigin(ToNum(target), ToNum(camera.GlobalPosition), shortLob));
        return ThrowMolotov(origin, target, shortLob);
    }

    /// <summary>
    /// Spawns and throws a live flaming MolotovBody from <paramref name="origin"/> along
    /// an exact parabolic arc toward <paramref name="target"/>.
    /// </summary>
    public MolotovBody? ThrowMolotov(Vector3 origin, Vector3 target, bool shortLob = false)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return null;

        PruneBottles();
        EnforceLiveCap();

        Vector3 vel = ToGd(MolotovMath.SolveBallisticThrow(ToNum(origin), ToNum(target), shortLob, out _));

        // Brisk end-over-end bottle spin so the burning rag wick loops glowing fire arcs through the air!
        Vector3 throwRight = vel.Cross(Vector3.Up);
        throwRight = throwRight.LengthSquared() > 1e-4f ? throwRight.Normalized() : Vector3.Right;
        Vector3 spin = throwRight * (shortLob ? 6.2f : 9.6f)
            + new Vector3(
                ((float)_rng.NextDouble() * 2f - 1f) * 2.2f,
                ((float)_rng.NextDouble() * 2f - 1f) * 2.5f,
                ((float)_rng.NextDouble() * 2f - 1f) * 2.2f);

        int bodyId = PropPhysicsUtil.AllocatePropBodyId();
        var bottle = new MolotovBody();
        _bottlesContainer.AddChild(bottle);
        bottle.Initialize(bodyId, origin, vel, spin, _simClock);
        _bottles.Add(bottle);

        SandboxServices.Instance?.Audio?.PlayUiClick(shortLob ? 1.24f : 1.46f);
        return bottle;
    }

    private void OnBlastTriggered(BlastEvent blast)
    {
        PruneBottles();
        var snapshot = _bottles.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            MolotovBody b = snapshot[i];
            if (GodotObject.IsInstanceValid(b) && b.IsActiveInWorld)
                b.ApplyNearbyBlast(blast);
        }
    }

    private void OnAntimatterTriggered(Vector3 origin, float radius)
    {
        PruneBottles();
        var snapshot = _bottles.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            MolotovBody b = snapshot[i];
            if (GodotObject.IsInstanceValid(b) && b.IsActiveInWorld && b.GlobalPosition.DistanceTo(origin) <= radius + 0.25f)
                b.AnnihilateSilently();
        }
    }

    private void OnAntimatterPullTicked(Vector3 origin, float eatRadius, float pullRadius, float pullStrength, float dt)
    {
        PruneBottles();
        var snapshot = _bottles.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            MolotovBody b = snapshot[i];
            if (!GodotObject.IsInstanceValid(b) || !b.IsActiveInWorld)
                continue;
            float dist = b.GlobalPosition.DistanceTo(origin);
            if (dist <= eatRadius + 0.20f)
                b.AnnihilateSilently();
        }
    }

    private void DrawThrowPreviewArc(Vector3 origin, Vector3 target, Vector3 surfaceNormal, bool shortLob)
    {
        NumVec3 nOrigin = ToNum(origin);
        NumVec3 nTarget = ToNum(target);
        NumVec3 nVel = MolotovMath.SolveBallisticThrow(nOrigin, nTarget, shortLob, out float flightTime);

        float shimmer = 0.5f + 0.5f * MathF.Sin(_pulseTime * 9.0f);
        Color flameStart = new(1.0f, 0.78f, 0.22f, 0.92f);
        Color flameEnd = new(1.0f, 0.36f, 0.06f, 0.98f);
        Color splashRing = new(1.0f, 0.52f, 0.10f, 0.85f + 0.12f * shimmer);
        Color splashFill = new(1.0f, 0.44f, 0.08f, 0.18f + 0.06f * shimmer);

        const int segs = 22;
        for (int i = 0; i < segs; i++)
        {
            float t0 = (i / (float)segs) * flightTime;
            float t1 = ((i + 1) / (float)segs) * flightTime;
            Vector3 p0 = ToGd(MolotovMath.SampleArcPoint(nOrigin, nVel, t0));
            Vector3 p1 = ToGd(MolotovMath.SampleArcPoint(nOrigin, nVel, t1));
            Color c0 = flameStart.Lerp(flameEnd, i / (float)segs);
            Color c1 = flameStart.Lerp(flameEnd, (i + 1) / (float)segs);
            _gizmo.AddGradientLine(p0, p1, c0, c1);
        }

        _gizmo.AddFilledDisc(target, surfaceNormal, MolotovMath.FuelSplashRadiusMeters, 28, splashFill, 0.025f);
        _gizmo.AddRing(target, surfaceNormal, MolotovMath.FuelSplashRadiusMeters, 32, splashRing, 0.045f);
        _gizmo.AddRing(target, surfaceNormal, MolotovMath.FuelSplashRadiusMeters * 0.42f, 20, flameStart, 0.048f);
        _gizmo.AddCrosshair(target, surfaceNormal, 0.55f, flameStart, 0.05f);
        _gizmo.Commit();
    }

    private void PruneBottles()
    {
        for (int i = _bottles.Count - 1; i >= 0; i--)
        {
            MolotovBody b = _bottles[i];
            if (b == null || !GodotObject.IsInstanceValid(b) || b.IsQueuedForDeletion())
                _bottles.RemoveAt(i);
        }
    }

    private void EnforceLiveCap()
    {
        int live = 0;
        for (int i = 0; i < _bottles.Count; i++)
            if (_bottles[i].IsActiveInWorld) live++;

        for (int i = 0; i < _bottles.Count && live >= MaxLiveBottles; i++)
        {
            if (_bottles[i].IsActiveInWorld)
            {
                _bottles[i].AnnihilateSilently();
                live--;
            }
        }
    }

    private static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToGd(NumVec3 v) => new(v.X, v.Y, v.Z);
}
