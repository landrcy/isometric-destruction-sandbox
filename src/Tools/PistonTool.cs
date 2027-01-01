using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Structural;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Detailed 100% Voxel Hydraulic Piston / Actuator Contraption Tool:
/// - Left-click any surface (ground, wall, car roof, dynamic block) to mount a heavy industrial yellow/steel
///   voxel hydraulic cylinder pointing outward along the surface normal with a live telescoping Jolt steel ram head!
/// - OR Left-click Base -> Left-click Dynamic Body to couple a hydraulic piston directly between two objects!
/// - Right-click (or X key) toggles ALL pistons EXTEND / RETRACT with high-force linear hydraulic thrust,
///   telescoping silver voxel ram rod, pressurized air hiss SFX, and wall/car launching power!
/// </summary>
public partial class PistonTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Piston;

    private const uint RayMask =
        PhysicsLayers.Baseplate |
        PhysicsLayers.StaticStructure |
        PhysicsLayers.CompoundIsland |
        PhysicsLayers.InteractiveProp;

    private const int MaxPistons = 24;

    private sealed class ActivePiston
    {
        public required Node3D Root;
        public RigidBody3D? BaseBody;     // null when mounted on static world/wall
        public RigidBody3D? CoupledBody;  // optional dynamic body attached to the moving head
        public Vector3 LocalBasePos;
        public Vector3 LocalAxis;
        public float RetractedLength;
        public float MaxStroke;
        public float CurrentExt;
        public required MeshInstance3D SleeveMesh;
        public required MeshInstance3D RodMesh;
        public required MeshInstance3D HeadPlateMesh;
        public required AnimatableBody3D HeadCollider; // unscaled Jolt ram head that physically launches cars/barrels/rubble!
    }

    private readonly List<ActivePiston> _pistons = new(12);
    private bool _active;
    private bool _extended;

    private Node3D? _previewRoot;
    private MeshInstance3D? _previewMesh;
    private ArrayMesh? _sharedSleeveMesh;
    private ArrayMesh? _sharedRodMesh;
    private ArrayMesh? _sharedHeadMesh;

    public int ActivePistonCount => _pistons.Count;
    public bool IsExtended => _extended;

    public override void _EnterTree()
    {
        Name = "PistonTool";
        ProcessMode = ProcessModeEnum.Always;
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
    }

    public override void _Ready()
    {
        EnsureSharedVisuals();
        BuildPreviewRig();
    }

    public void OnActivated()
    {
        _active = true;
        SandboxServices.Instance?.NotifyStatusToast("Hydraulic Piston: LMB place on floor/wall/car · RMB or X toggle EXTEND / RETRACT!");
    }

    public void OnDeactivated()
    {
        _active = false;
        HidePreview();
    }

    public void ClearActiveState()
    {
        HidePreview();
    }

    public void ClearAllPistons()
    {
        for (int i = _pistons.Count - 1; i >= 0; i--)
        {
            if (GodotObject.IsInstanceValid(_pistons[i].Root))
                _pistons[i].Root.QueueFree();
        }
        _pistons.Clear();
        _extended = false;
        HidePreview();
    }

    public void SetAllPistonsExtended(bool extend, bool showToast = true)
    {
        if (_pistons.Count == 0) return;
        _extended = extend;
        Vector3 sfxPos = GodotObject.IsInstanceValid(_pistons[0].SleeveMesh) ? _pistons[0].SleeveMesh.GlobalPosition : Vector3.Zero;
        SandboxServices.Instance?.Audio?.PlayPistonActuate(sfxPos, _extended);
        SandboxServices.Instance?.Camera?.AddTrauma(0.06f);
        if (showToast)
        {
            SandboxServices.Instance?.NotifyStatusToast(_extended
                ? $"HYDRAULIC PISTONS EXTENDING ({_pistons.Count} active)! Press X or RMB to retract"
                : $"Hydraulic Pistons retracting ({_pistons.Count} active)");
        }
    }

    public void TogglePistons(bool showToast = true) => SetAllPistonsExtended(!_extended, showToast);

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is InputEventKey key && key.Pressed && !key.Echo &&
            !key.CtrlPressed && !key.AltPressed && !key.MetaPressed &&
            key.PhysicalKeycode == Key.X && _pistons.Count > 0)
        {
            TogglePistons(showToast: true);
            GetViewport()?.SetInputAsHandled();
        }
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_active || pointerOverUi) return;
        var services = SandboxServices.Instance;
        if (services == null || services.TimeRewind is { IsRewinding: true })
            return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (mb.ButtonIndex == MouseButton.Right)
            {
                if (_pistons.Count > 0)
                    TogglePistons(showToast: true);
                else
                    services.NotifyStatusToast("Place a Hydraulic Piston with Left-Click first!");
                GetViewport()?.SetInputAsHandled();
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (TryRaycast(camera, out Vector3 hitPos, out Vector3 hitNormal, out Node? collider))
                {
                    MountPistonAt(hitPos, hitNormal, collider, explicitBase: null, coupledBody: null);
                    GetViewport()?.SetInputAsHandled();
                }
            }
        }
    }

    public void Tick(float delta, Camera3D camera, bool pointerOverUi)
    {
        if (!_active || pointerOverUi || SandboxServices.Instance?.SuppressToolHoverPreviews == true)
        {
            HidePreview();
            return;
        }
        if (TryRaycast(camera, out Vector3 hitPos, out Vector3 hitNormal, out _))
            UpdatePreview(hitPos, hitNormal);
        else
            HidePreview();
    }

    public void TickPhysics(float delta, Camera3D camera, bool pointerOverUi) { }

    /// <summary>
    /// Deterministic showcase helper to mount a hydraulic piston at a world point facing <paramref name="pushDir"/>.
    /// </summary>
    public bool ScriptedMountPiston(
        Vector3 worldPos,
        Vector3 pushDir,
        RigidBody3D? baseBody = null,
        RigidBody3D? coupledHeadBody = null,
        float maxStrokeMeters = 2.45f)
    {
        Vector3 dir = pushDir.LengthSquared() > 1e-4f ? pushDir.Normalized() : Vector3.Up;
        return MountPistonAt(worldPos, dir, baseBody, baseBody, coupledHeadBody, maxStrokeMeters);
    }

    private bool MountPistonAt(
        Vector3 hitPos,
        Vector3 hitNormal,
        Node? collider,
        RigidBody3D? explicitBase,
        RigidBody3D? coupledBody,
        float customStroke = 0f)
    {
        var services = SandboxServices.Instance;
        EnsureSharedVisuals();

        RigidBody3D? baseBody = explicitBase;
        if (baseBody == null && collider is RigidBody3D rb && GodotObject.IsInstanceValid(rb))
            baseBody = rb;

        if (baseBody == null && services?.Structural is IVoxelSandboxEngine voxel &&
            voxel.TryDetectVehicleAt(hitPos, hitNormal, collider, out _, out _, out _))
        {
            baseBody = voxel.TryAcquireDrivableVehicle(hitPos, hitNormal, collider, out _);
        }

        while (_pistons.Count >= MaxPistons)
        {
            if (GodotObject.IsInstanceValid(_pistons[0].Root))
                _pistons[0].Root.QueueFree();
            _pistons.RemoveAt(0);
        }

        Vector3 axis = hitNormal.LengthSquared() > 1e-4f ? hitNormal.Normalized() : Vector3.Up;
        const float retractedLen = 0.95f;
        float maxStroke = customStroke > 0.4f ? customStroke : ContraptionMath.ComputePistonStrokeMeters(retractedLen);

        var root = new Node3D { Name = $"VoxelPiston_{_pistons.Count + 1}" };
        AddChild(root);

        var sleeve = new MeshInstance3D
        {
            Name = "VoxelPistonSleeve",
            Mesh = _sharedSleeveMesh,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        var rod = new MeshInstance3D
        {
            Name = "VoxelPistonRod",
            Mesh = _sharedRodMesh,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        var headPlate = new MeshInstance3D
        {
            Name = "VoxelPistonHeadPlate",
            Mesh = _sharedHeadMesh,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };

        // Live unscaled Jolt AnimatableBody3D push plate (strict Jolt zero-scale rule: Scale = Vector3.One!)
        var headCol = new AnimatableBody3D
        {
            Name = "PistonHeadCollider",
            SyncToPhysics = false,
            CollisionLayer = StructuralLayers.StaticStructure,
            CollisionMask = StructuralLayers.CompoundIsland | StructuralLayers.VoronoiShard | StructuralLayers.InteractiveProp,
            PhysicsMaterialOverride = new PhysicsMaterial { Friction = 0.6f, Bounce = 0.12f }
        };
        var headShape = new CollisionShape3D
        {
            Shape = new BoxShape3D { Size = new Vector3(0.84f, 0.84f, 0.24f) }
        };
        headCol.AddChild(headShape);
        if (baseBody != null)
            headCol.AddCollisionExceptionWith(baseBody);

        root.AddChild(sleeve);
        root.AddChild(rod);
        root.AddChild(headPlate);
        root.AddChild(headCol);

        var p = new ActivePiston
        {
            Root = root,
            BaseBody = baseBody,
            CoupledBody = coupledBody,
            LocalBasePos = baseBody != null ? baseBody.ToLocal(hitPos) : hitPos,
            LocalAxis = baseBody != null ? (baseBody.GlobalTransform.Basis.Inverse() * axis).Normalized() : axis,
            RetractedLength = retractedLen,
            MaxStroke = maxStroke,
            CurrentExt = _extended ? maxStroke : 0f,
            SleeveMesh = sleeve,
            RodMesh = rod,
            HeadPlateMesh = headPlate,
            HeadCollider = headCol
        };
        SyncPistonTransform(p);
        _pistons.Add(p);

        services?.Audio?.PlayWeldArc(hitPos);
        services?.NotifyStatusToast($"Mounted Hydraulic Piston #{_pistons.Count} · Press X or RMB to extend/retract!");
        return true;
    }

    public override void _PhysicsProcess(double delta)
    {
        var services = SandboxServices.Instance;
        if (services == null || services.IsPaused || services.TimeRewind is { IsRewinding: true })
            return;

        float dt = (float)delta;
        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;

        for (int i = _pistons.Count - 1; i >= 0; i--)
        {
            ActivePiston p = _pistons[i];
            if (!GodotObject.IsInstanceValid(p.Root) ||
                (p.BaseBody != null && (!GodotObject.IsInstanceValid(p.BaseBody) || IsRetired(p.BaseBody))))
            {
                if (GodotObject.IsInstanceValid(p.Root))
                    p.Root.QueueFree();
                _pistons.RemoveAt(i);
                continue;
            }

            float prevExt = p.CurrentExt;
            p.CurrentExt = ContraptionMath.StepPistonExtension(p.CurrentExt, _extended, p.MaxStroke, ContraptionMath.DefaultPistonSpeedMps * 1.45f, dt);
            float extSpeed = (p.CurrentExt - prevExt) / MathF.Max(0.001f, dt);

            SyncPistonTransform(p);

            // When rapidly extending, punch any cars/barrels/dynamic islands resting on or in front of the push plate
            // AND smash static voxel walls right in the ram's path!
            if (extSpeed > 0.5f)
            {
                Vector3 baseW = p.BaseBody != null ? p.BaseBody.ToGlobal(p.LocalBasePos) : p.LocalBasePos;
                Vector3 axisW = p.BaseBody != null ? (p.BaseBody.GlobalTransform.Basis * p.LocalAxis).Normalized() : p.LocalAxis;
                Vector3 headPos = baseW + axisW * (p.RetractedLength + p.CurrentExt);

                // Drive any explicitly coupled head body smoothly with the ram
                if (p.CoupledBody != null && GodotObject.IsInstanceValid(p.CoupledBody) && !IsRetired(p.CoupledBody))
                {
                    p.CoupledBody.Sleeping = false;
                    p.CoupledBody.LinearVelocity = p.CoupledBody.LinearVelocity.Lerp(axisW * (extSpeed * 1.35f), Math.Clamp(dt * 14f, 0f, 1f));
                }

                // Launch/shove nearby resting dynamic bodies (cars, barrels, anvils, rubble) right off the piston head!
                PushNearbyBodies(headPos, axisW, extSpeed, p.BaseBody);

                // Smash static brick/wood/glass wall directly ahead of an extending hydraulic ram!
                if (voxel != null && voxel.IsStaticVoxelSolidAt(headPos + axisW * 0.22f))
                {
                    voxel.ApplyVehicleRamImpact(headPos + axisW * 0.22f, axisW, vehicleMassKg: 2600f, speedMps: 14.5f, VoxelVehicleKind.None, out _);
                }
            }
        }
    }

    private void PushNearbyBodies(Vector3 headPos, Vector3 axis, float extSpeed, RigidBody3D? ignoreBody)
    {
        var query = new PhysicsShapeQueryParameters3D
        {
            Shape = new BoxShape3D { Size = new Vector3(1.15f, 1.15f, 0.75f) },
            Transform = new Transform3D(Basis.LookingAt(-axis, MathF.Abs(axis.Y) > 0.94f ? Vector3.Right : Vector3.Up), headPos + axis * 0.28f),
            CollisionMask = StructuralLayers.CompoundIsland | StructuralLayers.VoronoiShard | StructuralLayers.InteractiveProp
        };
        var hits = GetWorld3D().DirectSpaceState.IntersectShape(query, maxResults: 8);
        for (int h = 0; h < hits.Count; h++)
        {
            if (hits[h]["collider"].AsGodotObject() is RigidBody3D rb &&
                GodotObject.IsInstanceValid(rb) &&
                !ReferenceEquals(rb, ignoreBody))
            {
                rb.Sleeping = false;
                float along = rb.LinearVelocity.Dot(axis);
                float targetLaunch = MathF.Max(extSpeed * 1.85f, 10.5f);
                if (along < targetLaunch)
                    rb.LinearVelocity += axis * (targetLaunch - along) * 0.55f;
            }
        }
    }

    private static void SyncPistonTransform(ActivePiston p)
    {
        Vector3 baseW = p.BaseBody != null && GodotObject.IsInstanceValid(p.BaseBody)
            ? p.BaseBody.ToGlobal(p.LocalBasePos)
            : p.LocalBasePos;
        Vector3 axisW = p.BaseBody != null && GodotObject.IsInstanceValid(p.BaseBody)
            ? (p.BaseBody.GlobalTransform.Basis * p.LocalAxis).Normalized()
            : p.LocalAxis.Normalized();
        if (axisW.LengthSquared() < 1e-4f) axisW = Vector3.Up;

        Vector3 upRef = MathF.Abs(axisW.Y) > 0.94f ? Vector3.Right : Vector3.Up;
        Basis rot = Basis.LookingAt(-axisW, upRef); // +Z points along axisW!

        p.SleeveMesh.GlobalTransform = new Transform3D(rot, baseW);

        float rodTotalLen = MathF.Max(0.25f, p.CurrentExt + 0.55f);
        Basis rodBasis = rot * Basis.FromScale(new Vector3(1f, 1f, rodTotalLen));
        p.RodMesh.GlobalTransform = new Transform3D(rodBasis, baseW + axisW * (p.RetractedLength * 0.55f + rodTotalLen * 0.5f));

        Vector3 headPos = baseW + axisW * (p.RetractedLength + p.CurrentExt);
        p.HeadPlateMesh.GlobalTransform = new Transform3D(rot, headPos);
        // Unscaled rigid collider at head plate!
        p.HeadCollider.GlobalTransform = new Transform3D(rot, headPos);
    }

    private static bool IsRetired(RigidBody3D rb) =>
        (rb is InteractivePropBody p && (p.IsDetonated || p.IsParkedInVoid)) ||
        (rb is VoxelIslandBody v && !v.IsActiveInWorld);

    private bool TryRaycast(Camera3D cam, out Vector3 hitPos, out Vector3 hitNormal, out Node? collider)
    {
        hitPos = Vector3.Zero;
        hitNormal = Vector3.Up;
        collider = null;
        Viewport? vp = GetViewport();
        if (vp == null) return false;
        Vector2 m = vp.GetMousePosition();
        Vector3 ro = cam.ProjectRayOrigin(m);
        Vector3 rd = cam.ProjectRayNormal(m);
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(PhysicsRayQueryParameters3D.Create(ro, ro + rd * 500f, RayMask));
        if (hit.Count > 0)
        {
            hitPos = hit["position"].AsVector3();
            hitNormal = hit["normal"].AsVector3();
            collider = hit["collider"].AsGodotObject() as Node;
            return true;
        }
        return false;
    }

    private void BuildPreviewRig()
    {
        _previewRoot = new Node3D { Name = "PistonPreview", Visible = false };
        AddChild(_previewRoot);
        _previewMesh = new MeshInstance3D
        {
            Mesh = _sharedSleeveMesh,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = new StandardMaterial3D
            {
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                AlbedoColor = new Color(0.98f, 0.78f, 0.14f, 0.55f),
                EmissionEnabled = true,
                Emission = new Color(0.96f, 0.74f, 0.12f, 1.0f),
                EmissionEnergyMultiplier = 1.1f
            }
        };
        _previewRoot.AddChild(_previewMesh);
    }

    private void UpdatePreview(Vector3 hitPos, Vector3 hitNormal)
    {
        if (_previewRoot == null || _previewMesh == null) return;
        Vector3 n = hitNormal.LengthSquared() > 1e-4f ? hitNormal.Normalized() : Vector3.Up;
        Vector3 up = MathF.Abs(n.Y) > 0.94f ? Vector3.Right : Vector3.Up;
        _previewRoot.Visible = true;
        _previewMesh.GlobalTransform = new Transform3D(Basis.LookingAt(-n, up), hitPos);
    }

    private void HidePreview()
    {
        if (_previewRoot != null) _previewRoot.Visible = false;
    }

    private void EnsureSharedVisuals()
    {
        if (_sharedSleeveMesh == null) _sharedSleeveMesh = BuildVoxelCylinderSleeveMesh();
        if (_sharedRodMesh == null) _sharedRodMesh = BuildVoxelPistonRodMesh();
        if (_sharedHeadMesh == null) _sharedHeadMesh = BuildVoxelHeadPlateMesh();
    }

    private static ArrayMesh BuildVoxelCylinderSleeveMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        Color indYellow = new(0.95f, 0.72f, 0.12f);
        Color steelDark = new(0.22f, 0.24f, 0.28f);
        Color hoseBlack = new(0.14f, 0.15f, 0.18f);

        // Heavy steel base mounting block + industrial yellow voxel hydraulic sleeve + end collar + side hydraulic line
        AddBox(st, new Vector3(0f, 0f, 0.06f), new Vector3(0.62f, 0.62f, 0.12f), steelDark);
        AddBox(st, new Vector3(0f, 0f, 0.46f), new Vector3(0.42f, 0.36f, 0.74f), indYellow);
        AddBox(st, new Vector3(0f, 0f, 0.46f), new Vector3(0.36f, 0.42f, 0.74f), indYellow);
        AddBox(st, new Vector3(0f, 0f, 0.84f), new Vector3(0.46f, 0.46f, 0.12f), steelDark);
        AddBox(st, new Vector3(0.24f, 0f, 0.46f), new Vector3(0.08f, 0.08f, 0.64f), hoseBlack);

        st.GenerateNormals();
        ArrayMesh mesh = st.Commit();
        mesh.SurfaceSetMaterial(0, new StandardMaterial3D { VertexColorUseAsAlbedo = true, Roughness = 0.46f, Metallic = 0.38f });
        return mesh;
    }

    private static ArrayMesh BuildVoxelPistonRodMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        Color chromeSteel = new(0.80f, 0.84f, 0.90f);
        AddBox(st, Vector3.Zero, new Vector3(0.20f, 0.20f, 1.0f), chromeSteel);
        st.GenerateNormals();
        ArrayMesh mesh = st.Commit();
        mesh.SurfaceSetMaterial(0, new StandardMaterial3D { VertexColorUseAsAlbedo = true, Roughness = 0.24f, Metallic = 0.78f });
        return mesh;
    }

    private static ArrayMesh BuildVoxelHeadPlateMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        Color steelDark = new(0.24f, 0.27f, 0.32f);
        Color hazardYellow = new(0.96f, 0.76f, 0.14f);

        // Chunky heavy voxel steel ram bumper head with yellow hazard strips
        AddBox(st, new Vector3(0f, 0f, 0.06f), new Vector3(0.86f, 0.86f, 0.18f), steelDark);
        AddBox(st, new Vector3(0f, 0.36f, 0.12f), new Vector3(0.80f, 0.10f, 0.10f), hazardYellow);
        AddBox(st, new Vector3(0f, -0.36f, 0.12f), new Vector3(0.80f, 0.10f, 0.10f), hazardYellow);

        st.GenerateNormals();
        ArrayMesh mesh = st.Commit();
        mesh.SurfaceSetMaterial(0, new StandardMaterial3D { VertexColorUseAsAlbedo = true, Roughness = 0.42f, Metallic = 0.52f });
        return mesh;
    }

    private static void AddBox(SurfaceTool st, Vector3 center, Vector3 size, Color col)
    {
        Vector3 h = size * 0.5f;
        Vector3 p000 = center + new Vector3(-h.X, -h.Y, -h.Z);
        Vector3 p100 = center + new Vector3( h.X, -h.Y, -h.Z);
        Vector3 p110 = center + new Vector3( h.X,  h.Y, -h.Z);
        Vector3 p010 = center + new Vector3(-h.X,  h.Y, -h.Z);
        Vector3 p001 = center + new Vector3(-h.X, -h.Y,  h.Z);
        Vector3 p101 = center + new Vector3( h.X, -h.Y,  h.Z);
        Vector3 p111 = center + new Vector3( h.X,  h.Y,  h.Z);
        Vector3 p011 = center + new Vector3(-h.X,  h.Y,  h.Z);

        AddQuad(st, p001, p101, p111, p011, col);
        AddQuad(st, p100, p000, p010, p110, col);
        AddQuad(st, p010, p011, p111, p110, col);
        AddQuad(st, p001, p000, p100, p101, col);
        AddQuad(st, p101, p100, p110, p111, col);
        AddQuad(st, p000, p001, p011, p010, col);
    }

    private static void AddQuad(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Color col)
    {
        st.SetColor(col); st.AddVertex(a);
        st.SetColor(col); st.AddVertex(c);
        st.SetColor(col); st.AddVertex(b);
        st.SetColor(col); st.AddVertex(a);
        st.SetColor(col); st.AddVertex(d);
        st.SetColor(col); st.AddVertex(c);
    }
}
