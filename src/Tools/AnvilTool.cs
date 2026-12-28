using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Focused Tool 3: Drop Metal Anvil (hotkey 3).
/// - Weight tiers cycled with R key or Right-Click:
///   * Tier 0: 1,500 kg (Standard Cast-Iron Anvil)
///   * Tier 1: 3,500 kg (Heavy Forged Anvil — DEFAULT)
///   * Tier 2: 8,000 kg (Mega Industrial Drop-Anvil)
/// - Left-click drops a VoxelAnvilBody from Y = max(hitPos.Y + 9.0f, 22.0f) so it accelerates
///   under gravity and smashes straight down through roofs and multi-story concrete slabs.
/// - Projects a crisp orthographic ground target shadow square, vertical plumb drop-line with
///   height notches, and an overhead 3D anvil release outline via GizmoCanvas.
/// </summary>
public partial class AnvilTool : Node3D, IDemolitionTool
{
    public readonly record struct AnvilWeightTier(string Label, string ShortLabel, float MassKg);

    public static readonly AnvilWeightTier[] WeightTiers =
    [
        new("Standard Cast-Iron Anvil", "1,500 kg", 1500f),
        new("Heavy Forged Anvil", "3,500 kg", 3500f),
        new("Mega Industrial Drop-Anvil", "8,000 kg", 8000f)
    ];

    public const int DefaultTierIndex = 1; // 3,500 kg Heavy Forged Anvil
    public const float MinDropClearanceMeters = 9.0f;
    public const float MinDropAltitudeMeters = 22.0f;

    private const float DropCooldownSec = 0.24f;

    public ToolKind Kind => ToolKind.MetalAnvil;

    private GizmoCanvas _gizmo = null!;
    private bool _isActive;
    private float _dropCooldown;
    private int _selectedTierIndex = DefaultTierIndex;

    public int SelectedTierIndex => _selectedTierIndex;
    public AnvilWeightTier SelectedTier => WeightTiers[_selectedTierIndex];
    public float SelectedMassKg => WeightTiers[_selectedTierIndex].MassKg;
    public string SelectedTierLabel => WeightTiers[_selectedTierIndex].Label;

    public event Action<int, float, string>? WeightTierChanged;

    public override void _Ready()
    {
        Name = "AnvilTool";
        _gizmo = new GizmoCanvas("AnvilToolGizmo");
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

    public void CycleWeightTier()
    {
        SetWeightTier((_selectedTierIndex + 1) % WeightTiers.Length);
    }

    public void SetWeightTier(int tierIndex)
    {
        int clamped = ((tierIndex % WeightTiers.Length) + WeightTiers.Length) % WeightTiers.Length;
        _selectedTierIndex = clamped;

        var tier = WeightTiers[_selectedTierIndex];
        float clickPitch = _selectedTierIndex switch
        {
            0 => 1.12f,
            1 => 0.94f,
            _ => 0.74f
        };
        SandboxServices.Instance?.Audio?.PlayUiClick(clickPitch);
        WeightTierChanged?.Invoke(_selectedTierIndex, tier.MassKg, tier.Label);
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        // R key cycles anvil mass tier (1,500 kg -> 3,500 kg -> 8,000 kg)
        if (@event.IsActionPressed("piece_rotate") ||
            (@event is InputEventKey key && key.Pressed && !key.Echo && !key.CtrlPressed && !key.AltPressed && !key.MetaPressed && key.Keycode == Key.R))
        {
            CycleWeightTier();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (pointerOverUi) return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (mb.ButtonIndex == MouseButton.Right)
            {
                CycleWeightTier();
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (_dropCooldown > 0f) return;
                if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false) return;

                if (ToolRaycastUtil.TryAimWorldPoint(camera, mb.Position, PhysicsLayers.SolidWorld, out Vector3 hitPos, out _, out _))
                {
                    DropAnvilAt(hitPos);
                    _dropCooldown = DropCooldownSec;
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (_dropCooldown > 0f)
            _dropCooldown = MathF.Max(0f, _dropCooldown - dt);

        if (pointerOverUi)
        {
            _gizmo.Clear();
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 hitPos, out _, out _))
        {
            _gizmo.Clear();
            return;
        }

        DrawAnvilDropGizmo(hitPos);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    /// <summary>
    /// Drops a configured Metal Anvil directly above <paramref name="targetWorldPos"/>
    /// at Y = max(targetWorldPos.Y + 9.0m, 22.0m) using the currently selected weight tier (or explicit override).
    /// </summary>
    public Node3D? DropAnvilAt(Vector3 targetWorldPos, float? massKgOverride = null)
    {
        var services = SandboxServices.Instance;
        if (services?.Props == null)
            return null;

        float massKg = massKgOverride ?? SelectedMassKg;
        float dropY = ComputeDropAltitude(targetWorldPos.Y);
        Vector3 spawnPos = new(targetWorldPos.X, dropY, targetWorldPos.Z);

        Node3D spawned = services.Props.SpawnProp("drop_weight", spawnPos, rotDeg: 0f);
        if (spawned is VoxelAnvilBody anvil)
        {
            anvil.ConfigureAnvilMass(massKg);
        }
        else if (spawned is RigidBody3D rb)
        {
            rb.Mass = MathF.Max(200f, massKg);
        }

        float releasePitch = massKg >= 6000f ? 0.62f : (massKg >= 3000f ? 0.74f : 0.88f);
        services.Audio?.PlayUiClick(releasePitch);
        return spawned;
    }

    public static float ComputeDropAltitude(float targetY)
    {
        return MathF.Max(targetY + MinDropClearanceMeters, MinDropAltitudeMeters);
    }

    private void DrawAnvilDropGizmo(Vector3 hitPos)
    {
        Vector3 size = VoxelAnvilBody.ComputeAnvilSize(SelectedMassKg);
        float halfX = size.X * 0.5f;
        float halfY = size.Y * 0.5f;
        float halfZ = size.Z * 0.5f;

        float dropY = ComputeDropAltitude(hitPos.Y);
        Vector3 dropCenter = new(hitPos.X, dropY + halfY, hitPos.Z);

        Color tierAccent = _selectedTierIndex switch
        {
            0 => new Color(0.78f, 0.84f, 0.90f, 0.92f), // 1,500 kg crisp brushed steel
            1 => new Color(0.96f, 0.72f, 0.16f, 0.95f), // 3,500 kg forged amber gold (default)
            _ => new Color(1.00f, 0.38f, 0.18f, 0.96f)  // 8,000 kg mega industrial vermilion
        };

        Color darkShadow = new(0.05f, 0.06f, 0.08f, 0.58f);
        Color softRim = new(0.05f, 0.06f, 0.08f, 0.24f);
        Color plumbLine = new(0.18f, 0.22f, 0.28f, 0.82f);
        Color notchCol = new(tierAccent.R, tierAccent.G, tierAccent.B, 0.62f);
        Color outlineCol = new(tierAccent.R, tierAccent.G, tierAccent.B, 0.72f);

        // 1. Crisp orthographic target shadow square + feathered rim + anvil footprint outline
        float shadowHalf = MathF.Max(halfX, halfZ);
        _gizmo.AddFilledQuad(hitPos, Vector3.Up, shadowHalf * 1.12f, shadowHalf * 1.12f, softRim, 0.025f);
        _gizmo.AddFilledQuad(hitPos, Vector3.Up, halfX, halfZ, darkShadow, 0.032f);
        _gizmo.AddSquareOutline(hitPos, Vector3.Up, halfX, halfZ, tierAccent, 0.044f);
        _gizmo.AddCrosshair(hitPos, Vector3.Up, halfZ * 0.60f, tierAccent, 0.048f);

        // Horn direction indicator chevron on +X of ground shadow
        Vector3 hornTipGround = hitPos + new Vector3(halfX * 1.18f, 0.048f, 0f);
        Vector3 hornBasePosZ = hitPos + new Vector3(halfX * 0.78f, 0.048f, halfZ * 0.36f);
        Vector3 hornBaseNegZ = hitPos + new Vector3(halfX * 0.78f, 0.048f, -halfZ * 0.36f);
        _gizmo.AddLine(hornBasePosZ, hornTipGround, tierAccent);
        _gizmo.AddLine(hornBaseNegZ, hornTipGround, tierAccent);

        // 2. Vertical plumb drop-line from impact target up to overhead anvil base with height notches every 3m
        Vector3 dropFoot = new(hitPos.X, dropY, hitPos.Z);
        _gizmo.AddLine(hitPos + Vector3.Up * 0.05f, dropFoot, plumbLine);

        float firstTickY = MathF.Ceiling((hitPos.Y + 0.5f) / 3.0f) * 3.0f;
        for (float y = firstTickY; y < dropY - 0.8f; y += 3.0f)
        {
            Vector3 tickPos = new(hitPos.X, y, hitPos.Z);
            _gizmo.AddCrosshair(tickPos, Vector3.Up, 0.24f, notchCol, 0f);
        }

        // 3. Overhead 3D wireframe anvil release outline (base foot + pinched waist + top working face + pointed horn)
        DrawOverheadAnvilSilhouette(dropCenter, halfX, halfY, halfZ, outlineCol);

        _gizmo.Commit();
    }

    private void DrawOverheadAnvilSilhouette(Vector3 center, float halfX, float halfY, float halfZ, Color col)
    {
        float footY = center.Y - halfY;
        float waistY = center.Y - halfY * 0.10f;
        float faceY = center.Y + halfY;

        float footHalfX = halfX * 0.70f;
        float footHalfZ = halfZ * 0.90f;
        float waistHalfX = halfX * 0.38f;
        float waistHalfZ = halfZ * 0.48f;
        float faceMinX = -halfX * 0.96f;
        float faceMaxX = halfX * 0.46f;
        float faceHalfZ = halfZ * 0.80f;

        // Base foot rectangle
        _gizmo.AddSquareOutline(new Vector3(center.X - halfX * 0.04f, footY, center.Z), Vector3.Up, footHalfX, footHalfZ, col, 0f);

        // Pinched waist rectangle
        _gizmo.AddSquareOutline(new Vector3(center.X - halfX * 0.04f, waistY, center.Z), Vector3.Up, waistHalfX, waistHalfZ, col, 0f);

        // Top working face rectangle (heel to table front)
        Vector3 f0 = new(center.X + faceMinX, faceY, center.Z - faceHalfZ);
        Vector3 f1 = new(center.X + faceMaxX, faceY, center.Z - faceHalfZ);
        Vector3 f2 = new(center.X + faceMaxX, faceY, center.Z + faceHalfZ);
        Vector3 f3 = new(center.X + faceMinX, faceY, center.Z + faceHalfZ);
        _gizmo.AddLine(f0, f1, col);
        _gizmo.AddLine(f1, f2, col);
        _gizmo.AddLine(f2, f3, col);
        _gizmo.AddLine(f3, f0, col);

        // Pointed +X horn triangle extending from top working face
        Vector3 hornTip = new(center.X + halfX, faceY - halfY * 0.18f, center.Z);
        Vector3 hornMidUnder = new(center.X + faceMaxX, center.Y + halfY * 0.45f, center.Z);
        _gizmo.AddLine(f1, hornTip, col);
        _gizmo.AddLine(f2, hornTip, col);
        _gizmo.AddLine(hornMidUnder, hornTip, col);

        // Corner vertical struts linking base foot -> waist -> top working face
        float baseCenterX = center.X - halfX * 0.04f;
        Vector3[] footCorners =
        [
            new(baseCenterX - footHalfX, footY, center.Z - footHalfZ),
            new(baseCenterX + footHalfX, footY, center.Z - footHalfZ),
            new(baseCenterX + footHalfX, footY, center.Z + footHalfZ),
            new(baseCenterX - footHalfX, footY, center.Z + footHalfZ)
        ];
        Vector3[] waistCorners =
        [
            new(baseCenterX - waistHalfX, waistY, center.Z - waistHalfZ),
            new(baseCenterX + waistHalfX, waistY, center.Z - waistHalfZ),
            new(baseCenterX + waistHalfX, waistY, center.Z + waistHalfZ),
            new(baseCenterX - waistHalfX, waistY, center.Z + waistHalfZ)
        ];
        Vector3[] faceCorners = [f0, f1, f2, f3];

        for (int i = 0; i < 4; i++)
        {
            _gizmo.AddLine(footCorners[i], waistCorners[i], col);
            _gizmo.AddLine(waistCorners[i], faceCorners[i], col);
        }
    }
}
