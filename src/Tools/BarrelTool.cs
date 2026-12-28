using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Focused Tool 1: Place Explosive Barrel (hotkey 1).
/// - Left-click places a physical explosive_barrel prop cleanly atop any voxel surface,
///   roof, floor, interior, or stacked onto another barrel (never clipping into walls or floating).
/// - Right-click ignites a clicked/nearby barrel or all placed barrels for chain-reaction booms.
/// - Global G key calls DetonateBarrels() to trigger staggered chain-reaction detonations.
/// - Projects a crisp GizmoCanvas hologram barrel cylinder + placement footprint + blast radius ring.
/// </summary>
public partial class BarrelTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.ExplosiveBarrel;

    private const float PlaceCooldownSec = 0.08f;
    private const float RightClickSearchRadiusMeters = 7.5f;
    private const float SurfaceNormalOffsetMeters = 0.54f;

    private readonly List<ExplosiveBarrelBody> _placedBarrels = new();
    private GizmoCanvas _gizmo = null!;
    private bool _isActive;
    private float _placeCooldown;
    private float _pulseTime;
    private float _nextYawDeg;

    public int PlacedBarrelCount
    {
        get
        {
            PrunePlacedBarrels();
            return _placedBarrels.Count;
        }
    }

    public event Action<int>? PlacedBarrelCountChanged;

    public override void _Ready()
    {
        Name = "BarrelTool";
        _gizmo = new GizmoCanvas("BarrelToolGizmo");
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
        _placedBarrels.Clear();
        _gizmo.Clear();
        NotifyCountChanged();
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || pointerOverUi) return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
                return;

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (_placeCooldown > 0f) return;
                if (TryPlaceBarrelAtCursor(camera, mb.Position) != null)
                {
                    _placeCooldown = PlaceCooldownSec;
                }
            }
            else if (mb.ButtonIndex == MouseButton.Right)
            {
                TryDetonateNearCursorOrAll(camera, mb.Position);
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        _pulseTime += dt;
        if (_placeCooldown > 0f)
            _placeCooldown = MathF.Max(0f, _placeCooldown - dt);

        if (pointerOverUi)
        {
            _gizmo.Clear();
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 hitPos, out Vector3 hitNormal, out GodotObject? collider))
        {
            _gizmo.Clear();
            return;
        }

        PropSpec spec = GetBarrelSpec();
        ComputePlacementPositions(hitPos, hitNormal, spec, out Vector3 baseBottomPos, out Vector3 centerPos);
        bool hoveringBarrel = collider is ExplosiveBarrelBody;
        DrawBarrelHologramGizmo(baseBottomPos, centerPos, hitPos, hitNormal, spec, hoveringBarrel);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    /// <summary>
    /// Spawns a physical explosive_barrel prop at the requested world hit point &amp; surface normal,
    /// tracking it for global DetonateBarrels() triggers.
    /// </summary>
    public ExplosiveBarrelBody? PlaceBarrelAt(Vector3 hitPos, Vector3 hitNormal, float? rotDeg = null)
    {
        var services = SandboxServices.Instance;
        if (services?.Props == null)
            return null;

        PropSpec spec = GetBarrelSpec();
        ComputePlacementPositions(hitPos, hitNormal, spec, out Vector3 spawnBasePos, out _);

        float yaw = rotDeg ?? _nextYawDeg;
        _nextYawDeg = (_nextYawDeg + 37.5f) % 360f;

        Node3D spawned = services.Props.SpawnProp("explosive_barrel", spawnBasePos, yaw);
        services.Audio?.PlayUiClick(0.96f);

        if (spawned is ExplosiveBarrelBody barrel)
        {
            _placedBarrels.Add(barrel);
            NotifyCountChanged();
            return barrel;
        }

        return null;
    }

    /// <summary>
    /// Global detonation trigger (invoked by G key or HUD button): ignites all player-placed
    /// explosive barrels (or any live explosive barrels in PropManager if none were placed via this tool)
    /// with crisp staggered cook-off timers for dramatic chain-reaction blasts!
    /// </summary>
    public int DetonateBarrels()
    {
        PrunePlacedBarrels();

        List<ExplosiveBarrelBody> targets = CollectActiveBarrels(preferPlacedFirst: true);
        if (targets.Count == 0)
            return 0;

        int ignited = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            var barrel = targets[i];
            if (!GodotObject.IsInstanceValid(barrel) || barrel.IsDetonated || barrel.IsParkedInVoid)
                continue;

            float staggerSec = Math.Clamp(0.12f + ignited * 0.08f, 0.12f, 0.85f);
            barrel.TriggerCookOff(staggerSec);
            ignited++;
        }

        if (ignited > 0)
        {
            SandboxServices.Instance?.Audio?.PlayUiClick(1.34f);
            NotifyCountChanged();
        }

        return ignited;
    }

    /// <summary>
    /// Ignites live explosive barrels within <paramref name="radiusMeters"/> of <paramref name="worldCenter"/>
    /// with distance-ordered stagger. Returns the number of barrels ignited.
    /// </summary>
    public int DetonateBarrelsNear(Vector3 worldCenter, float radiusMeters = RightClickSearchRadiusMeters)
    {
        PrunePlacedBarrels();
        List<ExplosiveBarrelBody> allLive = CollectActiveBarrels(preferPlacedFirst: false);
        if (allLive.Count == 0)
            return 0;

        var nearby = new List<(ExplosiveBarrelBody barrel, float dist)>();
        foreach (var b in allLive)
        {
            float dist = b.GlobalPosition.DistanceTo(worldCenter);
            if (dist <= radiusMeters)
                nearby.Add((b, dist));
        }

        if (nearby.Count == 0)
            return 0;

        nearby.Sort((a, b) => a.dist.CompareTo(b.dist));

        int ignited = 0;
        for (int i = 0; i < nearby.Count; i++)
        {
            var (barrel, dist) = nearby[i];
            float stagger = Math.Clamp(0.12f + dist * 0.04f + i * 0.04f, 0.12f, 0.70f);
            barrel.TriggerCookOff(stagger);
            ignited++;
        }

        if (ignited > 0)
        {
            SandboxServices.Instance?.Audio?.PlayUiClick(1.30f);
            NotifyCountChanged();
        }

        return ignited;
    }

    private ExplosiveBarrelBody? TryPlaceBarrelAtCursor(Camera3D camera, Vector2 screenPos)
    {
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out Vector3 hitPos, out Vector3 hitNormal, out _))
            return null;

        return PlaceBarrelAt(hitPos, hitNormal);
    }

    private void TryDetonateNearCursorOrAll(Camera3D camera, Vector2 screenPos)
    {
        if (ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out _, out GodotObject? collider))
        {
            // Direct right-click on a barrel ignites it first so chain reactions radiate from that exact barrel
            if (collider is ExplosiveBarrelBody directBarrel && !directBarrel.IsDetonated && !directBarrel.IsParkedInVoid)
            {
                directBarrel.TriggerCookOff(0.14f);
                SandboxServices.Instance?.Audio?.PlayUiClick(1.36f);
                NotifyCountChanged();
                return;
            }

            if (DetonateBarrelsNear(aimPos, RightClickSearchRadiusMeters) > 0)
                return;
        }

        // If no barrels were close to cursor, detonate all placed barrels
        DetonateBarrels();
    }

    private List<ExplosiveBarrelBody> CollectActiveBarrels(bool preferPlacedFirst)
    {
        var result = new List<ExplosiveBarrelBody>();
        var seen = new HashSet<ulong>();

        foreach (var b in _placedBarrels)
        {
            if (b != null && GodotObject.IsInstanceValid(b) && !b.IsDetonated && !b.IsParkedInVoid)
            {
                if (seen.Add(b.GetInstanceId()))
                    result.Add(b);
            }
        }

        // Also include any scene/blueprint barrels in PropManager if scanning broadly or if placed list is empty
        if (!preferPlacedFirst || result.Count == 0)
        {
            if (SandboxServices.Instance?.Props is Node propsNode && GodotObject.IsInstanceValid(propsNode))
            {
                foreach (Node child in propsNode.GetChildren())
                {
                    if (child is ExplosiveBarrelBody b && !b.IsDetonated && !b.IsParkedInVoid)
                    {
                        if (seen.Add(b.GetInstanceId()))
                            result.Add(b);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Offsets the barrel cleanly by hitNormal * 0.54m so it never clips into walls/slopes,
    /// then compensates for InteractivePropBody.Initialize's +halfHeight Y lift so barrels
    /// placed on horizontal roofs, floors, or atop other barrels rest flush without floating.
    /// </summary>
    private static void ComputePlacementPositions(
        Vector3 hitPos,
        Vector3 hitNormal,
        PropSpec spec,
        out Vector3 spawnBasePos,
        out Vector3 centerPos)
    {
        float halfHeightLift = spec.Height * 0.5f + 0.015f;
        float normalOffset = MathF.Max(SurfaceNormalOffsetMeters, halfHeightLift);
        Vector3 n = hitNormal.LengthSquared() > 0.001f ? hitNormal.Normalized() : Vector3.Up;

        centerPos = hitPos + n * normalOffset;
        if (n.Y > 0.05f)
            centerPos.Y = MathF.Max(centerPos.Y, hitPos.Y + halfHeightLift);

        spawnBasePos = centerPos - new Vector3(0f, halfHeightLift, 0f);
    }

    private static PropSpec GetBarrelSpec()
    {
        return SandboxServices.Instance?.Catalog?.GetProp("explosive_barrel") ?? new PropSpec();
    }

    private void DrawBarrelHologramGizmo(
        Vector3 baseBottomPos,
        Vector3 centerPos,
        Vector3 hitPos,
        Vector3 hitNormal,
        PropSpec spec,
        bool hoveringBarrel)
    {
        float radius = MathF.Max(0.28f, spec.Radius);
        float height = MathF.Max(0.75f, spec.Height);
        float blastRadius = MathF.Max(3.0f, spec.BlastRadius);
        float pulse = 0.86f + 0.14f * MathF.Sin(_pulseTime * 5.2f);

        Color redHolo = new(0.95f, 0.28f, 0.20f, 0.92f * pulse);
        Color redFill = new(0.92f, 0.24f, 0.18f, 0.22f);
        Color stripeGold = new(0.98f, 0.78f, 0.18f, 0.90f);
        Color blastOuter = new(0.98f, 0.42f, 0.18f, 0.48f);
        Color blastInner = new(0.98f, 0.62f, 0.22f, 0.28f);

        Vector3 topPos = baseBottomPos + Vector3.Up * height;

        // 1. Exact barrel base placement footprint disc + crisp vermilion perimeter ring
        _gizmo.AddFilledDisc(baseBottomPos, Vector3.Up, radius, 20, redFill, 0.025f);
        _gizmo.AddRing(baseBottomPos, Vector3.Up, radius, 24, redHolo, 0.03f);

        // 2. Crisp 3D hologram barrel wireframe (bottom chime, center hazard band, top chime + 6 vertical ribs)
        _gizmo.AddRing(centerPos, Vector3.Up, radius * 1.01f, 24, stripeGold, 0f);
        _gizmo.AddRing(topPos, Vector3.Up, radius, 24, redHolo, 0f);

        const int ribCount = 6;
        for (int i = 0; i < ribCount; i++)
        {
            float ang = (MathF.Tau * i) / ribCount;
            Vector3 radial = new(MathF.Cos(ang) * radius, 0f, MathF.Sin(ang) * radius);
            _gizmo.AddLine(baseBottomPos + radial, topPos + radial, redHolo);
        }

        // 3. Blast radius preview ring + inner shockwave ring + architectural cardinal ticks
        Vector3 ringNormal = hitNormal.Y > 0.55f ? hitNormal : Vector3.Up;
        _gizmo.AddRing(hitPos, ringNormal, blastRadius, 48, blastOuter, 0.045f);
        _gizmo.AddRing(hitPos, ringNormal, blastRadius * 0.5f, 32, blastInner, 0.04f);

        Basis b = ToolRaycastUtil.BuildBasisFromUpNormal(ringNormal);
        Vector3 ringCenter = hitPos + b.Y * 0.048f;
        for (int i = 0; i < 4; i++)
        {
            float ang = i * (MathF.PI * 0.5f);
            Vector3 dir = b.X * MathF.Cos(ang) + b.Z * MathF.Sin(ang);
            _gizmo.AddLine(ringCenter + dir * (blastRadius - 0.35f), ringCenter + dir * (blastRadius + 0.25f), stripeGold);
        }

        // 4. Subtle highlight ring when stacking directly onto an existing explosive barrel
        if (hoveringBarrel)
        {
            _gizmo.AddRing(baseBottomPos, Vector3.Up, radius * 1.28f, 24, stripeGold, 0.035f);
        }

        _gizmo.Commit();
    }

    private void PrunePlacedBarrels()
    {
        for (int i = _placedBarrels.Count - 1; i >= 0; i--)
        {
            var b = _placedBarrels[i];
            if (b == null || !GodotObject.IsInstanceValid(b) || b.IsQueuedForDeletion() || b.IsDetonated || b.IsParkedInVoid)
                _placedBarrels.RemoveAt(i);
        }
    }

    private void NotifyCountChanged()
    {
        PlacedBarrelCountChanged?.Invoke(PlacedBarrelCount);
    }
}
