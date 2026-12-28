using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Focused Tool 2: Spawn Fire (hotkey 2).
/// - Left-click or hold-drag spawns intense voxel fire directly onto the cursor point:
///   * IVoxelSandboxEngine.IgniteVoxelsAt(hitPos, radius: 1.65f, heatIntensity: 2.6f)
///   * ElementalFire.IgniteAt(hitPos, radius: 2.4f, heatAmount: 2.2f)
///   * ElementalFire.SpawnBurningFuelPuddle(hitPos, radius: 1.55f, durationSec: 12.0f) (neatly throttled on drag)
///   * Props.ApplyHeatToProps(hitPos, radius: 3.2f, heat: 2.8f) so barrels cook off into chain reactions!
/// - Displays a crisp warm-amber animated flame ring gizmo under the cursor.
/// </summary>
public partial class FireTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.SpawnFire;

    public const float VoxelIgniteRadiusMeters = 1.65f;
    public const float VoxelHeatIntensity = 2.6f;
    public const float FireIgniteRadiusMeters = 2.4f;
    public const float FireHeatAmount = 2.2f;
    public const float FuelPuddleRadiusMeters = 1.55f;
    public const float FuelPuddleDurationSec = 12.0f;
    public const float PropHeatRadiusMeters = 3.2f;
    public const float PropHeatAmount = 2.8f;

    private const float DragIgniteIntervalSec = 0.09f;
    private const float DragMoveMinIntervalSec = 0.045f;
    private const float DragMoveTriggerDistMeters = 0.72f;
    private const float PuddleThrottleSec = 0.42f;
    private const float PuddleMinSpacingMeters = 1.25f;
    private const float StationaryPuddleRefreshSec = 1.35f;

    private GizmoCanvas _gizmo = null!;
    private bool _isActive;
    private bool _isIgnitingHeld;
    private float _igniteTimer;
    private float _timeSinceLastPuddle;
    private float _pulseTime;
    private Vector3 _lastIgnitePos;
    private Vector3 _lastPuddlePos;
    private bool _hasLastIgnitePos;
    private bool _hasLastPuddlePos;

    public bool IsIgniting => _isIgnitingHeld;

    public override void _Ready()
    {
        Name = "FireTool";
        _gizmo = new GizmoCanvas("FireToolGizmo");
        AddChild(_gizmo.Instance);
    }

    public void OnActivated()
    {
        _isActive = true;
        _isIgnitingHeld = false;
        _igniteTimer = 0f;
        _timeSinceLastPuddle = PuddleThrottleSec;
        _hasLastIgnitePos = false;
        _hasLastPuddlePos = false;
        _gizmo.Clear();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _isIgnitingHeld = false;
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _isIgnitingHeld = false;
        _igniteTimer = 0f;
        _timeSinceLastPuddle = PuddleThrottleSec;
        _hasLastIgnitePos = false;
        _hasLastPuddlePos = false;
        _gizmo.Clear();
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (@event is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Pressed)
            {
                if (pointerOverUi) return;
                if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false) return;

                _isIgnitingHeld = true;
                if (ToolRaycastUtil.TryAimWorldPoint(camera, mb.Position, PhysicsLayers.SolidWorld, out Vector3 hitPos, out _, out _))
                {
                    SpawnFireAt(hitPos, spawnFuelPuddle: true);
                    _lastIgnitePos = hitPos;
                    _lastPuddlePos = hitPos;
                    _hasLastIgnitePos = true;
                    _hasLastPuddlePos = true;
                    _igniteTimer = DragIgniteIntervalSec;
                    _timeSinceLastPuddle = 0f;
                    SandboxServices.Instance?.Audio?.PlayUiClick(1.16f);
                }
            }
            else
            {
                // Always release drag even if cursor moved over UI
                _isIgnitingHeld = false;
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        _pulseTime += dt;

        if (pointerOverUi && !_isIgnitingHeld)
        {
            _gizmo.Clear();
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 hitPos, out Vector3 hitNormal, out _))
        {
            _gizmo.Clear();
            return;
        }

        DrawFlameRingGizmo(hitPos, hitNormal, _isIgnitingHeld);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (_igniteTimer > 0f)
            _igniteTimer = MathF.Max(0f, _igniteTimer - dt);
        _timeSinceLastPuddle = MathF.Min(StationaryPuddleRefreshSec + 1.0f, _timeSinceLastPuddle + dt);

        if (!_isIgnitingHeld) return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false) return;

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 hitPos, out _, out _))
            return;

        float movedSinceIgnite = _hasLastIgnitePos ? hitPos.DistanceTo(_lastIgnitePos) : float.MaxValue;
        bool shouldIgnite = _igniteTimer <= 0f ||
                            (movedSinceIgnite >= DragMoveTriggerDistMeters && _igniteTimer <= DragIgniteIntervalSec - DragMoveMinIntervalSec);

        if (!shouldIgnite)
            return;

        float movedSincePuddle = _hasLastPuddlePos ? hitPos.DistanceTo(_lastPuddlePos) : float.MaxValue;
        bool shouldSpawnPuddle =
            (_timeSinceLastPuddle >= PuddleThrottleSec && (movedSincePuddle >= PuddleMinSpacingMeters || !_hasLastPuddlePos)) ||
            _timeSinceLastPuddle >= StationaryPuddleRefreshSec;

        SpawnFireAt(hitPos, spawnFuelPuddle: shouldSpawnPuddle);
        _lastIgnitePos = hitPos;
        _hasLastIgnitePos = true;
        _igniteTimer = DragIgniteIntervalSec;

        if (shouldSpawnPuddle)
        {
            _lastPuddlePos = hitPos;
            _hasLastPuddlePos = true;
            _timeSinceLastPuddle = 0f;
        }
    }

    /// <summary>
    /// Spawns intense voxel fire, volumetric pyro flames, optional burning fuel puddle,
    /// and prop heat (cooking off nearby explosive barrels) directly at <paramref name="worldPos"/>.
    /// </summary>
    public void SpawnFireAt(Vector3 worldPos, bool spawnFuelPuddle = true)
    {
        var services = SandboxServices.Instance;
        if (services == null) return;

        if (services.Structural is IVoxelSandboxEngine voxelEngine)
        {
            voxelEngine.IgniteVoxelsAt(worldPos, VoxelIgniteRadiusMeters, VoxelHeatIntensity);
        }

        services.ElementalFire?.IgniteAt(worldPos, FireIgniteRadiusMeters, FireHeatAmount);

        if (spawnFuelPuddle)
        {
            services.ElementalFire?.SpawnBurningFuelPuddle(worldPos, FuelPuddleRadiusMeters, FuelPuddleDurationSec);
        }

        services.Props?.ApplyHeatToProps(worldPos, PropHeatRadiusMeters, PropHeatAmount);
    }

    private void DrawFlameRingGizmo(Vector3 hitPos, Vector3 hitNormal, bool active)
    {
        float speed = active ? 11.5f : 4.8f;
        float shimmer = 0.5f + 0.5f * MathF.Sin(_pulseTime * speed);
        float outerRadius = VoxelIgniteRadiusMeters * (active ? 1.04f + 0.05f * shimmer : 1.0f);
        float innerRadius = outerRadius * 0.48f;

        Color amberOuter = active
            ? new Color(1.0f, 0.54f, 0.10f, 0.96f)
            : new Color(0.98f, 0.52f, 0.14f, 0.86f);
        Color goldCore = active
            ? new Color(1.0f, 0.86f, 0.34f, 0.96f)
            : new Color(1.0f, 0.76f, 0.28f, 0.80f);
        Color heatFill = active
            ? new Color(1.0f, 0.44f, 0.08f, 0.26f)
            : new Color(1.0f, 0.48f, 0.10f, 0.15f);
        Color emberTip = new(1.0f, 0.92f, 0.48f, active ? 0.92f : 0.65f);

        // Warm-amber ignition footprint disc + crisp concentric flame rings
        _gizmo.AddFilledDisc(hitPos, hitNormal, outerRadius, 28, heatFill, 0.025f);
        _gizmo.AddRing(hitPos, hitNormal, outerRadius, 32, amberOuter, 0.045f);
        _gizmo.AddRing(hitPos, hitNormal, innerRadius, 20, goldCore, 0.048f);
        _gizmo.AddCrosshair(hitPos, hitNormal, innerRadius * 0.68f, goldCore, 0.05f);

        // Crisp subtle vertical flame-lick indicator lines rising off the inner ring
        Basis basis = ToolRaycastUtil.BuildBasisFromUpNormal(hitNormal);
        Vector3 baseCenter = hitPos + basis.Y * 0.05f;
        const int licks = 6;
        for (int i = 0; i < licks; i++)
        {
            float ang = (MathF.Tau * i) / licks + _pulseTime * (active ? 1.4f : 0.45f);
            float localPulse = 0.55f + 0.45f * MathF.Sin(_pulseTime * (active ? 14f : 6f) + i * 1.37f);
            float lickHeight = (active ? 0.95f : 0.55f) * localPulse;
            Vector3 radial = (basis.X * MathF.Cos(ang) + basis.Z * MathF.Sin(ang)) * innerRadius;
            Vector3 start = baseCenter + radial;
            Vector3 tip = start + Vector3.Up * lickHeight - radial * 0.18f;
            _gizmo.AddGradientLine(start, tip, amberOuter, emberTip);
        }

        _gizmo.Commit();
    }
}
