using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.VFX;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Seismic Earthquake Voxel Ravine tool:
/// - Left-Click: tears open a jagged 0.125m-stepped voxel chasm straight down through the floor &amp; buildings
///   (collapsing walls, glass &amp; debris down into the 5.25m-deep ravine), then tectonically slides BACK SHUT,
///   crushing trapped rubble and restoring the ground surface!
/// - Right-Click: rotates the fault direction 45° (X-axis, diagonal, Z-axis).
/// </summary>
public partial class EarthquakeTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Earthquake;

    private sealed class ActiveQuake
    {
        public Vector3 Center;
        public Vector3 FaultDir;
        public float HalfLen;
        public float MaxHalfWidth;
        public float Seed;
        public float AgeSec;
        public float BornSimTime;
        public float LastCarvedHalfWidth;
        public float CloseTickAccum;
        public EarthquakeRavineNode Visual = null!;
        public readonly Dictionary<VoxelCoord, VoxelCell> SavedTerrain = new();
    }

    private GizmoCanvas _gizmo = null!;
    private Node3D _ravinesContainer = null!;
    private ActiveQuake? _activeQuake;

    private bool _isActive;
    private float _faultYawDeg;
    private float _simClock;
    private float _pulseTime;
    private int _quakeCounter;

    private bool _scriptedAimActive;
    private Vector3 _scriptedAimTarget;
    private float _scriptedFaultYawDeg;

    public bool IsScriptedOverride => _scriptedAimActive;
    public bool HasActiveQuake => _activeQuake != null;

    public override void _Ready()
    {
        Name = "EarthquakeTool";
        _gizmo = new GizmoCanvas("EarthquakeFaultGizmo");
        AddChild(_gizmo.Instance);

        _ravinesContainer = new Node3D { Name = "ActiveEarthquakeRavines" };
        AddChild(_ravinesContainer);
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind?.IsRewinding ?? false)
        {
            float mult = (rewind as DestructionSandbox.Rewind.TimeRewindEngine)?.RewindSpeedMultiplier ?? 1.8f;
            _simClock = MathF.Max(0f, _simClock - dt * mult);
            SyncRewindCleanup(_simClock);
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
    }

    public void ClearAllQuakes()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
        if (_activeQuake != null)
        {
            RestorePlateAndDispose(_activeQuake, restoreTerrain: false);
            _activeQuake = null;
        }
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || pointerOverUi) return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
                return;

            if (mb.ButtonIndex == MouseButton.Right)
            {
                _faultYawDeg = (_faultYawDeg + 45f) % 180f;
                SandboxServices.Instance?.NotifyStatusToast($"Earthquake Fault Angle: {_faultYawDeg:F0}°");
                SandboxServices.Instance?.Audio?.PlayUiClick(1.22f);
                GetViewport().SetInputAsHandled();
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (ToolRaycastUtil.TryAimWorldPoint(camera, mb.Position, PhysicsLayers.SolidWorld, out Vector3 aimPos, out _, out _))
                {
                    TriggerEarthquake(aimPos, _faultYawDeg);
                    GetViewport().SetInputAsHandled();
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (_scriptedAimActive)
        {
            DrawFaultPreview(_scriptedAimTarget, _scriptedFaultYawDeg);
            return;
        }

        bool suppressHover = SandboxServices.Instance?.SuppressToolHoverPreviews ?? false;
        if (pointerOverUi || suppressHover)
        {
            _gizmo.Clear();
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out _, out _))
        {
            _gizmo.Clear();
            return;
        }

        DrawFaultPreview(aimPos, _faultYawDeg);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    public void TickActiveQuakes(float dt)
    {
        float simDt = MathF.Min(dt, 1.0f / 24.0f);
        _pulseTime += simDt;

        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        if (_activeQuake == null)
            return;

        ActiveQuake q = _activeQuake;
        q.AgeSec += simDt;

        float openFrac = EarthquakeMath.EvaluateOpenFraction(q.AgeSec);
        float closeProg = EarthquakeMath.EvaluateCloseProgress(q.AgeSec);
        bool isClosing = closeProg > 0f;
        float currentHalfW = openFrac * q.MaxHalfWidth;

        // 1. Sync baseplate visual cutout + 4-slab Jolt collider + 3D voxel-terraced chasm walls!
        bool keepOpen = q.AgeSec < EarthquakeMath.TotalDurationSec && openFrac > 0.01f;
        SandboxServices.Instance?.TestbedPlate?.SetSeismicRavineCutout(
            q.Center, q.FaultDir, q.HalfLen, currentHalfW, q.Seed, active: keepOpen);

        if (GodotObject.IsInstanceValid(q.Visual))
            q.Visual.SetOpenFraction(openFrac, isClosing);

        // 2. While opening: progressively carve jagged voxel fault through terrain & buildings + seismic shake!
        if (!isClosing && currentHalfW >= q.LastCarvedHalfWidth + 0.24f)
        {
            q.LastCarvedHalfWidth = currentHalfW;
            if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel)
            {
                voxel.ApplyEarthquakeRavineCarve(
                    q.Center, q.FaultDir, q.HalfLen, currentHalfW, q.Seed, q.SavedTerrain, out _);
            }
            SandboxServices.Instance?.Camera?.AddTrauma(0.32f);
        }

        // 3. Ongoing seismic rumble camera shake while opening & closing
        if (!isClosing && q.AgeSec < EarthquakeMath.OpenDurationSec)
        {
            SandboxServices.Instance?.Camera?.AddTrauma(simDt * 0.42f);
        }
        else if (isClosing)
        {
            SandboxServices.Instance?.Camera?.AddTrauma(simDt * 0.34f);
            q.CloseTickAccum += simDt;
            if (q.CloseTickAccum >= 0.08f || closeProg >= 0.96f)
            {
                q.CloseTickAccum = 0f;
                if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel)
                {
                    voxel.ApplyEarthquakeRavineClose(
                        q.Center, q.FaultDir, q.HalfLen, currentHalfW, q.Seed, q.SavedTerrain, closeProg, out _);
                }
            }
        }

        // 4. Final tectonic closure & full terrain/floor restoration!
        if (q.AgeSec >= EarthquakeMath.TotalDurationSec)
        {
            RestorePlateAndDispose(q, restoreTerrain: true);
            _activeQuake = null;
            SandboxServices.Instance?.Camera?.AddTrauma(0.28f);
            SandboxServices.Instance?.Audio?.PlayBlast(q.Center, 8.5f);
        }
    }

    // =========================================================================
    // Public / Scripted Showcase API
    // =========================================================================

    public void SetScriptedAimPreview(Vector3 targetPos, float yawDeg = 0f)
    {
        _scriptedAimActive = true;
        _scriptedAimTarget = targetPos;
        _scriptedFaultYawDeg = yawDeg;
        DrawFaultPreview(targetPos, yawDeg);
    }

    public void ClearScriptedAimPreview()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
    }

    public void TriggerEarthquake(
        Vector3 worldCenter,
        float faultYawDeg = 0f,
        float customHalfLen = EarthquakeMath.RavineHalfLengthMeters,
        float customMaxHalfWidth = EarthquakeMath.RavineMaxHalfWidthMeters)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        // Cleanly finish & restore any previous active ravine before opening a new one
        if (_activeQuake != null)
        {
            RestorePlateAndDispose(_activeQuake, restoreTerrain: true);
            _activeQuake = null;
        }

        _quakeCounter++;
        float rad = Mathf.DegToRad(faultYawDeg);
        Vector3 faultDir = new Vector3(MathF.Cos(rad), 0f, MathF.Sin(rad)).Normalized();
        Vector3 groundCenter = new(worldCenter.X, 0f, worldCenter.Z);
        float seed = _quakeCounter * 2.13f + 0.75f;

        var visual = new EarthquakeRavineNode();
        _ravinesContainer.AddChild(visual);
        visual.Initialize(groundCenter, faultDir, customHalfLen, customMaxHalfWidth, seed);

        _activeQuake = new ActiveQuake
        {
            Center = groundCenter,
            FaultDir = faultDir,
            HalfLen = customHalfLen,
            MaxHalfWidth = customMaxHalfWidth,
            Seed = seed,
            AgeSec = 0f,
            BornSimTime = _simClock,
            LastCarvedHalfWidth = 0f,
            CloseTickAccum = 0f,
            Visual = visual
        };

        SandboxServices.Instance?.Camera?.AddTrauma(0.58f);
        SandboxServices.Instance?.Audio?.PlayBlast(groundCenter, 14.0f);
    }

    private void RestorePlateAndDispose(ActiveQuake q, bool restoreTerrain)
    {
        if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel)
        {
            if (!restoreTerrain)
                q.SavedTerrain.Clear();
            voxel.ApplyEarthquakeRavineClose(
                q.Center, q.FaultDir, q.HalfLen, 0f, q.Seed, q.SavedTerrain, 1.0f, out _);
        }

        SandboxServices.Instance?.TestbedPlate?.SetSeismicRavineCutout(
            q.Center, q.FaultDir, q.HalfLen, 0f, q.Seed, active: false);

        if (GodotObject.IsInstanceValid(q.Visual))
            q.Visual.QueueFree();
    }

    private void DrawFaultPreview(Vector3 target, float yawDeg)
    {
        _gizmo.Clear();
        float rad = Mathf.DegToRad(yawDeg);
        Vector3 dir = new(MathF.Cos(rad), 0f, MathF.Sin(rad));
        Vector3 perp = new(-dir.Z, 0f, dir.X);
        float pulse = 0.85f + 0.15f * MathF.Sin(_pulseTime * 8.0f);

        Color faultCol = new(0.96f, 0.56f, 0.18f, 0.92f);
        Color rimCol = new(0.96f, 0.72f, 0.34f, 0.45f);
        float halfLen = EarthquakeMath.RavineHalfLengthMeters;
        float previewSeed = (_quakeCounter + 1) * 2.13f + 0.75f;

        Vector3? prevMid = null;
        for (float a = -halfLen; a <= halfLen; a += 0.75f)
        {
            float zig = EarthquakeMath.EvaluateZigzagOffset(a, previewSeed);
            float hw = EarthquakeMath.EvaluateHalfWidthAt(a, halfLen, EarthquakeMath.RavineMaxHalfWidthMeters) * pulse;
            Vector3 pMid = new Vector3(target.X, 0.10f, target.Z) + dir * a + perp * zig;
            if (prevMid.HasValue)
            {
                _gizmo.AddLine(prevMid.Value, pMid, faultCol);
                _gizmo.AddLine(prevMid.Value + perp * hw, pMid + perp * hw, rimCol);
                _gizmo.AddLine(prevMid.Value - perp * hw, pMid - perp * hw, rimCol);
            }
            prevMid = pMid;
        }
        _gizmo.Commit();
    }

    private void SyncRewindCleanup(float cursorSimTime)
    {
        if (_activeQuake != null && cursorSimTime < _activeQuake.BornSimTime - 0.02f)
        {
            RestorePlateAndDispose(_activeQuake, restoreTerrain: false);
            _activeQuake = null;
        }
    }
}
