using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool 6: Heavy 1400 kg Drop-Weight Spawner.
/// Projects a crisp dark orthographic ground drop-shadow square + architectural perimeter
/// + vertical drop-line directly under the cursor up to Y = 22m (DropWeightConfig.DropHeight).
/// Click spawns a 1400 kg Drop-Weight overhead to smash bridges, roofs, and towers!
/// </summary>
public partial class DropWeightTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.DropWeight;

    private bool _isActive;
    private float _spawnCooldown;
    private GizmoCanvas _gizmo = null!;

    public override void _Ready()
    {
        Name = "DropWeightTool";
        _gizmo = new GizmoCanvas("DropWeightGizmo");
        AddChild(_gizmo.Instance);
    }

    public void OnActivated()
    {
        _isActive = true;
        _gizmo.Clear();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _gizmo.Clear();
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || pointerOverUi) return;

        if (@event is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
        {
            if (_spawnCooldown > 0f) return;
            if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false) return;

            if (ToolRaycastUtil.TryAimWorldPoint(camera, mb.Position, PhysicsLayers.SolidWorld, out Vector3 hitPos, out _, out _))
            {
                var cfg = SandboxServices.Instance?.Catalog?.Tools?.DropWeight ?? new DropWeightConfig();
                float dropY = MathF.Max(hitPos.Y + 6.0f, cfg.DropHeight);
                Vector3 spawnPos = new Vector3(hitPos.X, dropY, hitPos.Z);

                SandboxServices.Instance?.Props?.SpawnProp("drop_weight", spawnPos, rotDeg: 0f);
                SandboxServices.Instance?.Audio?.PlayUiClick(0.74f);
                _spawnCooldown = 0.24f;
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (_spawnCooldown > 0f)
            _spawnCooldown = MathF.Max(0f, _spawnCooldown - dt);

        if (pointerOverUi)
        {
            _gizmo.Clear();
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 hitPos, out Vector3 hitNorm, out _))
        {
            _gizmo.Clear();
            return;
        }

        var cfg = SandboxServices.Instance?.Catalog?.Tools?.DropWeight ?? new DropWeightConfig();
        float halfW = Math.Clamp(cfg.WidthMeters, 1.0f, 5.0f) * 0.5f;
        float dropY = MathF.Max(hitPos.Y + 6.0f, cfg.DropHeight);
        Vector3 dropTop = new Vector3(hitPos.X, dropY, hitPos.Z);

        // 1. Crisp dark orthographic ground drop-shadow square + outer feathered rim
        Color darkShadow = new Color(0.05f, 0.06f, 0.08f, 0.58f);
        Color softRim    = new Color(0.05f, 0.06f, 0.08f, 0.24f);
        Color hazardLine = new Color(0.96f, 0.72f, 0.14f, 0.92f);
        Color plumbLine  = new Color(0.16f, 0.19f, 0.24f, 0.82f);

        _gizmo.AddFilledQuad(hitPos, Vector3.Up, halfW * 1.12f, halfW * 1.12f, softRim, 0.025f);
        _gizmo.AddFilledQuad(hitPos, Vector3.Up, halfW, halfW, darkShadow, 0.032f);
        _gizmo.AddSquareOutline(hitPos, Vector3.Up, halfW, halfW, hazardLine, 0.045f);
        _gizmo.AddCrosshair(hitPos, Vector3.Up, halfW * 0.55f, hazardLine, 0.048f);

        // 2. Crisp vertical plumb drop-line from target up to Y = 22m with height tick notches every 4m
        _gizmo.AddLine(hitPos + Vector3.Up * 0.05f, dropTop, plumbLine);
        for (float y = MathF.Ceiling(hitPos.Y / 4.0f) * 4.0f; y < dropY - 1.0f; y += 4.0f)
        {
            Vector3 tickPos = new Vector3(hitPos.X, y, hitPos.Z);
            _gizmo.AddCrosshair(tickPos, Vector3.Up, 0.24f, new Color(0.96f, 0.72f, 0.14f, 0.55f), 0f);
        }

        // 3. Overhead drop release silhouette square at Y = DropHeight
        _gizmo.AddSquareOutline(dropTop, Vector3.Up, halfW, halfW, new Color(0.96f, 0.72f, 0.14f, 0.60f), 0f);
        _gizmo.Commit();
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }
}
