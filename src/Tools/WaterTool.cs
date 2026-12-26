using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool 5: Multi-Mode Hydraulic Water Tool (synced directly with Catalog.Tools.Water.Mode).
/// - WaterMode.FireHose: sprays continuous high-pressure water stream while click-dragging
///   (FluidWater.EmitHoseStream) with a visible curved nozzle aim arc & splash reticle.
/// - WaterMode.FloodDump: projects a crisp cyan drop footprint ring & overhead deluge column,
///   unleashing a massive torrent (FluidWater.EmitFloodBurst) above the cursor!
/// - Right-click cleanly toggles between FireHose and FloodDump.
/// </summary>
public partial class WaterTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.WaterTool;

    private bool _isActive;
    private bool _isSprayingHose;
    private float _hoseParticleCarry;
    private float _floodCooldown;
    private GizmoCanvas _gizmo = null!;

    private const float GravityMag = 9.8f;
    private const float FloodDumpHeight = 9.0f;
    private const float FloodDumpRadius = 3.0f;

    public override void _Ready()
    {
        Name = "WaterTool";
        _gizmo = new GizmoCanvas("WaterToolGizmo");
        AddChild(_gizmo.Instance);
    }

    public void OnActivated()
    {
        _isActive = true;
        _isSprayingHose = false;
        _hoseParticleCarry = 0f;
        _gizmo.Clear();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _isSprayingHose = false;
        _hoseParticleCarry = 0f;
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _isSprayingHose = false;
        _hoseParticleCarry = 0f;
        _gizmo.Clear();
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Right && mb.Pressed && !pointerOverUi)
            {
                ToggleWaterMode();
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left)
            {
                var cfg = SandboxServices.Instance?.Catalog?.Tools?.Water ?? new WaterToolConfig();

                if (mb.Pressed)
                {
                    if (pointerOverUi) return;

                    if (cfg.Mode == WaterMode.FireHose)
                    {
                        _isSprayingHose = true;
                        _hoseParticleCarry = 0f;
                    }
                    else
                    {
                        TryTriggerFloodDump(camera, mb.Position, cfg);
                    }
                }
                else
                {
                    _isSprayingHose = false;
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (_floodCooldown > 0f)
            _floodCooldown = MathF.Max(0f, _floodCooldown - dt);

        var cfg = SandboxServices.Instance?.Catalog?.Tools?.Water ?? new WaterToolConfig();

        if (cfg.Mode != WaterMode.FireHose)
            _isSprayingHose = false;

        if (pointerOverUi && !_isSprayingHose)
        {
            _gizmo.Clear();
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 targetPos, out Vector3 targetNorm, out _))
        {
            _gizmo.Clear();
            return;
        }

        if (cfg.Mode == WaterMode.FireHose)
        {
            ComputeHoseNozzleAndVelocity(camera, targetPos, cfg.HosePressure, out Vector3 nozzleOrigin, out Vector3 launchVel);
            DrawFireHoseArc(nozzleOrigin, launchVel, targetPos, targetNorm, _isSprayingHose);
        }
        else
        {
            DrawFloodDumpFootprint(targetPos, targetNorm);
        }
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || !_isSprayingHose) return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false) return;

        var cfg = SandboxServices.Instance?.Catalog?.Tools?.Water ?? new WaterToolConfig();
        if (cfg.Mode != WaterMode.FireHose) return;

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 targetPos, out _, out _))
            return;

        ComputeHoseNozzleAndVelocity(camera, targetPos, cfg.HosePressure, out Vector3 nozzleOrigin, out Vector3 launchVel);

        _hoseParticleCarry += Math.Max(100, cfg.HoseParticlesPerSec) * dt;
        int emitCount = (int)_hoseParticleCarry;
        if (emitCount > 0)
        {
            _hoseParticleCarry -= emitCount;
            // Clamp per-tick burst cleanly so frame hitches never spike emission
            emitCount = Math.Min(emitCount, 240);
            SandboxServices.Instance?.FluidWater?.EmitHoseStream(nozzleOrigin, launchVel, emitCount);
        }
    }

    private void ToggleWaterMode()
    {
        var services = SandboxServices.Instance;
        if (services?.Catalog?.Tools?.Water == null) return;

        var waterCfg = services.Catalog.Tools.Water;
        waterCfg.Mode = waterCfg.Mode == WaterMode.FireHose ? WaterMode.FloodDump : WaterMode.FireHose;
        _isSprayingHose = false;

        services.NotifyCatalogEdited();
        services.Audio?.PlayUiClick(waterCfg.Mode == WaterMode.FireHose ? 1.15f : 0.90f);
    }

    private void TryTriggerFloodDump(Camera3D camera, Vector2 screenPos, WaterToolConfig cfg)
    {
        if (_floodCooldown > 0f) return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false) return;

        if (!ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out Vector3 targetPos, out _, out _))
            return;

        _floodCooldown = 0.35f;
        Vector3 dumpOrigin = targetPos + Vector3.Up * FloodDumpHeight;
        int burstCount = Math.Clamp(cfg.FloodBurstCount, 500, 30000);

        SandboxServices.Instance?.FluidWater?.EmitFloodBurst(dumpOrigin, burstCount, FloodDumpRadius);
        SandboxServices.Instance?.Camera?.AddTrauma(0.16f);
        SandboxServices.Instance?.Audio?.PlayUiClick(0.82f);
    }

    /// <summary>
    /// Computes an elevated isometric fire-hose nozzle origin angled cleanly from the camera side
    /// and solves the gravity-compensated launch velocity so the jet hits the exact cursor point.
    /// </summary>
    private static void ComputeHoseNozzleAndVelocity(
        Camera3D camera,
        Vector3 targetPos,
        float hosePressure,
        out Vector3 nozzleOrigin,
        out Vector3 launchVel)
    {
        Vector3 camBackXZ = camera.GlobalBasis.Z;
        camBackXZ.Y = 0f;
        camBackXZ = camBackXZ.LengthSquared() > 0.001f ? camBackXZ.Normalized() : new Vector3(0.707f, 0f, 0.707f);

        Vector3 camRightXZ = camera.GlobalBasis.X;
        camRightXZ.Y = 0f;
        camRightXZ = camRightXZ.LengthSquared() > 0.001f ? camRightXZ.Normalized() : Vector3.Right;

        // Place virtual nozzle slightly to the foreground-right of cursor so the jet reads crisply in isometric view
        nozzleOrigin = targetPos + camBackXZ * 8.2f + camRightXZ * 2.4f + Vector3.Up * 3.8f;

        Vector3 toTarget = targetPos - nozzleOrigin;
        float dist = MathF.Max(1.0f, toTarget.Length());
        float speed = Math.Clamp(hosePressure, 10.0f, 55.0f);
        float flightTime = dist / speed;

        // Gravity compensation so the center of the water stream strikes targetPos dead-on
        Vector3 aimPoint = targetPos + Vector3.Up * (0.5f * GravityMag * flightTime * flightTime);
        launchVel = (aimPoint - nozzleOrigin).Normalized() * speed;
    }

    private void DrawFireHoseArc(Vector3 origin, Vector3 velocity, Vector3 targetPos, Vector3 targetNorm, bool active)
    {
        Color jetCol = active
            ? new Color(0.32f, 0.88f, 1.0f, 0.95f)
            : new Color(0.24f, 0.78f, 0.96f, 0.74f);
        Color foamCol = new Color(0.84f, 0.96f, 1.0f, active ? 0.92f : 0.65f);

        // Nozzle indicator ring
        _gizmo.AddRing(origin, Vector3.Up, 0.34f, 14, foamCol, 0f);

        // Visible parabolic nozzle aim arc
        float totalTime = Math.Clamp(origin.DistanceTo(targetPos) / MathF.Max(8f, velocity.Length()), 0.15f, 1.5f);
        const int steps = 18;
        Vector3 prev = origin;
        for (int i = 1; i <= steps; i++)
        {
            float t = (totalTime * i) / steps;
            Vector3 next = origin + velocity * t + new Vector3(0f, -0.5f * GravityMag * t * t, 0f);
            if (active || (i & 1) == 1)
                _gizmo.AddGradientLine(prev, next, jetCol, foamCol);
            prev = next;
        }

        // Target splash ring
        _gizmo.AddRing(targetPos, targetNorm, active ? 0.82f : 0.65f, 24, jetCol, 0.05f);
        _gizmo.AddRing(targetPos, targetNorm, 0.32f, 16, foamCol, 0.05f);
        _gizmo.Commit();
    }

    private void DrawFloodDumpFootprint(Vector3 targetPos, Vector3 targetNorm)
    {
        Color outerCol = new Color(0.16f, 0.76f, 0.96f, 0.92f);
        Color innerCol = new Color(0.68f, 0.94f, 1.0f, 0.78f);
        Color fillCol  = new Color(0.14f, 0.68f, 0.92f, 0.20f);

        // Crisp cyan drop footprint disc + concentric wave rings
        _gizmo.AddFilledDisc(targetPos, targetNorm, FloodDumpRadius, 32, fillCol, 0.03f);
        _gizmo.AddRing(targetPos, targetNorm, FloodDumpRadius, 36, outerCol, 0.05f);
        _gizmo.AddRing(targetPos, targetNorm, FloodDumpRadius * 0.55f, 24, innerCol, 0.05f);
        _gizmo.AddCrosshair(targetPos, targetNorm, 0.75f, innerCol, 0.05f);

        // Overhead flood release ring & vertical deluge guidelines
        Vector3 topPos = targetPos + Vector3.Up * FloodDumpHeight;
        _gizmo.AddRing(topPos, Vector3.Up, FloodDumpRadius * 0.88f, 28, new Color(0.55f, 0.90f, 1.0f, 0.52f), 0f);
        for (int i = 0; i < 4; i++)
        {
            float ang = i * (MathF.PI * 0.5f) + 0.785f;
            Vector3 radial = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang)) * (FloodDumpRadius * 0.88f);
            _gizmo.AddDashedLine(targetPos + radial, topPos + radial, 0.65f, 0.45f, new Color(0.32f, 0.82f, 0.98f, 0.40f));
        }

        _gizmo.Commit();
    }
}
