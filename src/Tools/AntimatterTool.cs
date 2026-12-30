using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool 7: Antimatter Bomb (hotkey 7) — WorldBox-inspired total matter deletion.
/// - Left-click drops an Antimatter Bomb warhead from overhead directly onto your cursor,
///   detonating on impact in a super-black violet swirling vortex with rapidly shrinking black particles.
/// - Right-click triggers an instant Antimatter Singularity right at your cursor.
/// - R key cycles annihilation radius: Compact (2.6m) -> Standard (4.25m) -> Singularity (6.2m).
/// - Unconditionally deletes ALL voxels (including Structural Steel &amp; Concrete), debris islands,
///   props, dynamite, and fire inside the sphere with ZERO rubble/smoke/fire and 100% lossless rewind.
/// </summary>
public partial class AntimatterTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.AntimatterBomb;

    private const float DropCooldownSec = 0.22f;

    private GizmoCanvas _gizmo = null!;
    private Node3D _activeContainer = null!;
    private bool _isActive;
    private float _cooldown;
    private float _pulseTime;
    private int _selectedTierIndex = AntimatterMath.DefaultTierIndex;

    private bool _scriptedAimActive;
    private Vector3 _scriptedAimPos;
    private Vector3 _scriptedAimNormal = Vector3.Up;

    public bool IsScriptedOverride => _scriptedAimActive;
    public int SelectedTierIndex => _selectedTierIndex;
    public float SelectedRadiusMeters => AntimatterMath.RadiusTiers[_selectedTierIndex];
    public string SelectedTierLabel => AntimatterMath.RadiusTierLabels[_selectedTierIndex];

    public override void _Ready()
    {
        Name = "AntimatterTool";

        _gizmo = new GizmoCanvas("AntimatterAimGizmo");
        AddChild(_gizmo.Instance);

        _activeContainer = new Node3D { Name = "ActiveAntimatterEntities" };
        AddChild(_activeContainer);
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

    public void ClearAllActive()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
        if (_activeContainer != null)
        {
            foreach (Node child in _activeContainer.GetChildren())
                child.QueueFree();
        }
    }

    public void CycleRadiusTier()
    {
        SetRadiusTier((_selectedTierIndex + 1) % AntimatterMath.RadiusTiers.Length);
    }

    public void SetRadiusTier(int tierIndex)
    {
        int len = AntimatterMath.RadiusTiers.Length;
        _selectedTierIndex = ((tierIndex % len) + len) % len;
        float pitch = _selectedTierIndex switch
        {
            0 => 1.25f,
            1 => 0.95f,
            _ => 0.68f
        };
        SandboxServices.Instance?.Audio?.PlayUiClick(pitch);
    }

    public void SetScriptedAimPreview(Vector3 worldPos, Vector3 surfaceNormal)
    {
        _scriptedAimActive = true;
        _scriptedAimPos = worldPos;
        _scriptedAimNormal = surfaceNormal.LengthSquared() > 1e-4f ? surfaceNormal.Normalized() : Vector3.Up;
        DrawAimGizmo(_scriptedAimPos, _scriptedAimNormal);
    }

    public void ClearScriptedAimPreview()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        // R cycles annihilation radius (2.6m -> 4.25m -> 6.2m)
        if (@event.IsActionPressed("piece_rotate") ||
            (@event is InputEventKey key && key.Pressed && !key.Echo && !key.CtrlPressed && !key.AltPressed && !key.MetaPressed && key.Keycode == Key.R))
        {
            CycleRadiusTier();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (pointerOverUi) return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
                return;
            if (_cooldown > 0f)
                return;

            if (mb.ButtonIndex == MouseButton.Left || mb.ButtonIndex == MouseButton.Right)
            {
                if (!ToolRaycastUtil.TryAimWorldPoint(camera, mb.Position, PhysicsLayers.SolidWorld, out Vector3 hitPos, out _, out _))
                    return;

                if (mb.ButtonIndex == MouseButton.Left)
                    DropAntimatterBombAt(hitPos, SelectedRadiusMeters);
                else
                    TriggerInstantSingularityAt(hitPos, SelectedRadiusMeters);

                _cooldown = DropCooldownSec;
                GetViewport().SetInputAsHandled();
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        _pulseTime += dt;
        if (_cooldown > 0f)
            _cooldown = MathF.Max(0f, _cooldown - dt);

        if (_scriptedAimActive)
        {
            DrawAimGizmo(_scriptedAimPos, _scriptedAimNormal);
            return;
        }

        if (pointerOverUi)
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

        DrawAimGizmo(hitPos, hitNormal);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    /// <summary>
    /// Drops a WorldBox-style Antimatter Bomb warhead from overhead straight onto <paramref name="targetWorldPos"/>.
    /// </summary>
    public AntimatterBombBody? DropAntimatterBombAt(Vector3 targetWorldPos, float? radiusOverride = null)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return null;

        float radius = radiusOverride ?? SelectedRadiusMeters;
        float dropY = AntimatterMath.ComputeDropAltitude(targetWorldPos.Y);
        Vector3 spawnPos = new(targetWorldPos.X, dropY, targetWorldPos.Z);

        var bomb = new AntimatterBombBody();
        _activeContainer.AddChild(bomb);
        bomb.Initialize(spawnPos, targetWorldPos.Y, radius);

        SandboxServices.Instance?.Audio?.PlayUiClick(0.72f);
        return bomb;
    }

    /// <summary>
    /// Immediately ignites a growing-then-collapsing Antimatter Singularity right at <paramref name="worldOrigin"/>.
    /// </summary>
    public AntimatterVortexVfx? TriggerInstantSingularityAt(Vector3 worldOrigin, float? radiusOverride = null)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return null;

        float radius = radiusOverride ?? SelectedRadiusMeters;

        var vortex = new AntimatterVortexVfx();
        _activeContainer.AddChild(vortex);
        vortex.Initialize(worldOrigin, radius, liveProgressiveMode: true);

        SandboxServices.Instance?.PlayAntimatterImpactFeedback(worldOrigin, radius);
        return vortex;
    }

    private void DrawAimGizmo(Vector3 aimPos, Vector3 aimNormal)
    {
        float r = SelectedRadiusMeters;
        float pulse = 0.90f + 0.10f * MathF.Sin(_pulseTime * 6.5f);
        float dropY = AntimatterMath.ComputeDropAltitude(aimPos.Y);

        Color voidBlack = new(0.06f, 0.02f, 0.12f, 0.78f);
        Color electricViolet = new(0.76f, 0.28f, 1.0f, 0.92f);
        Color softViolet = new(0.56f, 0.16f, 0.96f, 0.42f);

        // Crisp circular annihilation footprint showing the exact matter-deletion radius
        _gizmo.AddRing(aimPos, Vector3.Up, r, 40, electricViolet, 0.05f);
        _gizmo.AddRing(aimPos, Vector3.Up, r * 0.92f, 36, voidBlack, 0.045f);
        _gizmo.AddRing(aimPos, aimNormal, 0.42f * pulse, 20, electricViolet, 0.05f);
        _gizmo.AddCrosshair(aimPos, aimNormal, 0.30f, electricViolet, 0.055f);

        // Subtle overhead drop plumb line so the player sees the falling bomb corridor
        Vector3 topPos = new(aimPos.X, dropY, aimPos.Z);
        _gizmo.AddDashedLine(aimPos + Vector3.Up * 0.2f, topPos, 0.55f, 0.45f, softViolet);
        _gizmo.AddRing(topPos, Vector3.Up, 0.45f, 16, electricViolet, 0f);
        _gizmo.Commit();
    }
}
