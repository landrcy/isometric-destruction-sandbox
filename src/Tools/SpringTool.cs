using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Voxel;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Detailed 100% Voxel Elastic Bungee / Helical Coil Spring Contraption Tool:
/// - Click Point A -> Click Point B on cars, walls, barrels, anvils, or rubble to attach a stretchy 3D voxel helical spring!
/// - Auto-promotes clicked static voxel vehicles so you can slingshot cars, anvils &amp; barrels right across the arena!
/// - Renders 42 crisp 100% voxel helical coil segments (safety-orange &amp; dark steel) that visibly stretch and compress in real time!
/// - Real damped Hooke's Law physics (ContraptionMath.ComputeSpringForce) + metallic spring twang SFX + RMB snip!
/// </summary>
public partial class SpringTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Spring;

    private const uint RayMask =
        PhysicsLayers.Baseplate |
        PhysicsLayers.StaticStructure |
        PhysicsLayers.CompoundIsland |
        PhysicsLayers.InteractiveProp;

    private const int MaxSprings = 28;
    private const int CoilTurns = 7;
    private const int PointsPerTurn = 6;
    private const int CoilSegCount = CoilTurns * PointsPerTurn; // 42 crisp voxel helical segments!

    private struct SpringEndpoint
    {
        public RigidBody3D? Body;
        public Vector3 LocalOrWorldPos;
        public readonly bool IsDynamic => Body != null && GodotObject.IsInstanceValid(Body);
        public readonly Vector3 ResolveWorldPos() =>
            Body != null && GodotObject.IsInstanceValid(Body) ? Body.ToGlobal(LocalOrWorldPos) : LocalOrWorldPos;
    }

    private sealed class ActiveSpring
    {
        public required Node3D Root;
        public SpringEndpoint EndA;
        public SpringEndpoint EndB;
        public float RestLength;
        public float Stiffness;
        public float Damping;
        public required MultiMeshInstance3D CoilsMesh;
        public required MeshInstance3D AnchorA;
        public required MeshInstance3D AnchorB;
        public float TwangCooldown;
    }

    private readonly List<ActiveSpring> _springs = new(12);
    private bool _active;
    private bool _hasPendingA;
    private SpringEndpoint _pendingA;

    private Node3D? _previewRoot;
    private MeshInstance3D? _previewA;
    private MeshInstance3D? _previewB;
    private MeshInstance3D? _previewBar;

    private ArrayMesh? _sharedCoilSegMesh;
    private ArrayMesh? _sharedAnchorMesh;

    public int ActiveSpringCount => _springs.Count;

    public override void _EnterTree()
    {
        Name = "SpringTool";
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
        _hasPendingA = false;
        HidePreview();
        SandboxServices.Instance?.NotifyStatusToast("Elastic Bungee Spring: LMB Point A -> LMB Point B to slingshot! · RMB snips nearest");
    }

    public void OnDeactivated()
    {
        _active = false;
        _hasPendingA = false;
        HidePreview();
    }

    public void ClearActiveState()
    {
        _hasPendingA = false;
        HidePreview();
    }

    public void ClearAllSprings()
    {
        for (int i = _springs.Count - 1; i >= 0; i--)
        {
            if (GodotObject.IsInstanceValid(_springs[i].Root))
                _springs[i].Root.QueueFree();
        }
        _springs.Clear();
        _hasPendingA = false;
        HidePreview();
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
                if (_hasPendingA)
                {
                    _hasPendingA = false;
                    HidePreview();
                    services.Audio?.PlayUiClick(0.85f);
                }
                else
                {
                    TrySnipNearestSpring(camera);
                }
                GetViewport()?.SetInputAsHandled();
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (!TryPickEndpoint(camera, out SpringEndpoint ep))
                    return;

                if (!_hasPendingA)
                {
                    _pendingA = ep;
                    _hasPendingA = true;
                    services.Audio?.PlayUiClick(1.16f);
                    services.NotifyStatusToast("Spring Anchor A set — click Object B to attach elastic bungee!");
                }
                else
                {
                    SpringEndpoint a = _pendingA;
                    _hasPendingA = false;
                    HidePreview();
                    CreateSpring(a, ep, slingshotPreTension: 0.42f);
                }
                GetViewport()?.SetInputAsHandled();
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

        if (_hasPendingA)
        {
            Vector3 wa = _pendingA.ResolveWorldPos();
            if (TryRaycast(camera, out Vector3 wb, out _, out _))
                UpdatePreview(wa, wb, showB: true);
            else
                UpdatePreview(wa, wa, showB: false);
        }
        else if (TryRaycast(camera, out Vector3 hoverPos, out _, out _))
        {
            UpdatePreview(hoverPos, hoverPos, showB: false);
        }
        else
        {
            HidePreview();
        }
    }

    public void TickPhysics(float delta, Camera3D camera, bool pointerOverUi) { }

    /// <summary>
    /// Deterministic showcase helper to string an elastic voxel spring between two points/bodies.
    /// </summary>
    public bool ScriptedCreateSpring(
        Vector3 worldA,
        Vector3 worldB,
        RigidBody3D? bodyA = null,
        RigidBody3D? bodyB = null,
        float restLengthRatio = 0.35f)
    {
        SpringEndpoint epA = ResolveScriptedEndpoint(worldA, bodyA);
        SpringEndpoint epB = ResolveScriptedEndpoint(worldB, bodyB);
        return CreateSpring(epA, epB, slingshotPreTension: restLengthRatio);
    }

    private SpringEndpoint ResolveScriptedEndpoint(Vector3 worldPos, RigidBody3D? explicitBody)
    {
        if (explicitBody != null && GodotObject.IsInstanceValid(explicitBody))
            return new SpringEndpoint { Body = explicitBody, LocalOrWorldPos = explicitBody.ToLocal(worldPos) };

        if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel)
        {
            if (voxel.TryDetectVehicleAt(worldPos, Vector3.Up, null, out _, out _, out _))
            {
                RigidBody3D? veh = voxel.TryAcquireDrivableVehicle(worldPos, Vector3.Up, null, out _);
                if (veh != null && GodotObject.IsInstanceValid(veh))
                    return new SpringEndpoint { Body = veh, LocalOrWorldPos = veh.ToLocal(worldPos) };
            }
            RigidBody3D? island = voxel.FindNearestDynamicIsland(worldPos, 1.1f);
            if (island != null && GodotObject.IsInstanceValid(island))
                return new SpringEndpoint { Body = island, LocalOrWorldPos = island.ToLocal(worldPos) };
        }
        return new SpringEndpoint { Body = null, LocalOrWorldPos = worldPos };
    }

    private bool CreateSpring(SpringEndpoint a, SpringEndpoint b, float slingshotPreTension)
    {
        Vector3 wa = a.ResolveWorldPos();
        Vector3 wb = b.ResolveWorldPos();
        float dist = wa.DistanceTo(wb);
        if (dist < 0.35f) return false;

        EnsureSharedVisuals();
        while (_springs.Count >= MaxSprings)
        {
            if (GodotObject.IsInstanceValid(_springs[0].Root))
                _springs[0].Root.QueueFree();
            _springs.RemoveAt(0);
        }

        // Pre-tension rest length below initial span when connected to a dynamic object so it slingshots right away!
        float restLen = MathF.Max(ContraptionMath.MinSpringRestLengthMeters, dist * Math.Clamp(slingshotPreTension, 0.25f, 0.85f));

        var root = new Node3D { Name = $"VoxelSpring_{_springs.Count + 1}" };
        AddChild(root);

        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            InstanceCount = CoilSegCount,
            Mesh = _sharedCoilSegMesh
        };
        Color coilOrange = new(0.98f, 0.44f, 0.10f, 1.0f);
        Color coilDark = new(0.24f, 0.27f, 0.32f, 1.0f);
        for (int i = 0; i < CoilSegCount; i++)
            mm.SetInstanceColor(i, (i % 3 == 0) ? coilDark : coilOrange);

        var coils = new MultiMeshInstance3D
        {
            Name = "VoxelHelicalCoils",
            Multimesh = mm,
            ExtraCullMargin = 48.0f,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        var ancA = new MeshInstance3D { Name = "SpringAnchorA", Mesh = _sharedAnchorMesh, Position = wa };
        var ancB = new MeshInstance3D { Name = "SpringAnchorB", Mesh = _sharedAnchorMesh, Position = wb };
        root.AddChild(coils);
        root.AddChild(ancA);
        root.AddChild(ancB);

        if (a.IsDynamic) a.Body!.Sleeping = false;
        if (b.IsDynamic) b.Body!.Sleeping = false;

        var sp = new ActiveSpring
        {
            Root = root,
            EndA = a,
            EndB = b,
            RestLength = restLen,
            Stiffness = ContraptionMath.DefaultSpringStiffnessNPerM,
            Damping = ContraptionMath.DefaultSpringDampingNPerMps,
            CoilsMesh = coils,
            AnchorA = ancA,
            AnchorB = ancB
        };
        SyncSpringVisuals(sp);
        _springs.Add(sp);

        SandboxServices.Instance?.Audio?.PlaySpringTwang((wa + wb) * 0.5f, 0.85f);
        SandboxServices.Instance?.NotifyStatusToast($"Attached Elastic Voxel Spring! (rest={restLen:F1}m · RMB snips)");
        return true;
    }

    public override void _PhysicsProcess(double delta)
    {
        var services = SandboxServices.Instance;
        if (services == null || services.IsPaused || services.TimeRewind is { IsRewinding: true })
            return;

        float dt = (float)delta;
        for (int i = _springs.Count - 1; i >= 0; i--)
        {
            ActiveSpring s = _springs[i];
            if (!GodotObject.IsInstanceValid(s.Root) ||
                (s.EndA.Body != null && (!GodotObject.IsInstanceValid(s.EndA.Body) || IsRetired(s.EndA.Body))) ||
                (s.EndB.Body != null && (!GodotObject.IsInstanceValid(s.EndB.Body) || IsRetired(s.EndB.Body))))
            {
                if (GodotObject.IsInstanceValid(s.Root))
                    s.Root.QueueFree();
                _springs.RemoveAt(i);
                continue;
            }

            Vector3 wa = s.EndA.ResolveWorldPos();
            Vector3 wb = s.EndB.ResolveWorldPos();
            Vector3 va = s.EndA.IsDynamic ? s.EndA.Body!.LinearVelocity : Vector3.Zero;
            Vector3 vb = s.EndB.IsDynamic ? s.EndB.Body!.LinearVelocity : Vector3.Zero;

            ContraptionMath.ComputeSpringForce(
                new NumVec3(wa.X, wa.Y, wa.Z),
                new NumVec3(va.X, va.Y, va.Z),
                new NumVec3(wb.X, wb.Y, wb.Z),
                new NumVec3(vb.X, vb.Y, vb.Z),
                s.RestLength,
                s.Stiffness,
                s.Damping,
                out NumVec3 fA,
                out NumVec3 fB,
                out float stretch);

            if (s.EndA.IsDynamic)
            {
                s.EndA.Body!.Sleeping = false;
                s.EndA.Body.ApplyCentralForce(new Vector3(fA.X, fA.Y, fA.Z));
            }
            if (s.EndB.IsDynamic)
            {
                s.EndB.Body!.Sleeping = false;
                s.EndB.Body.ApplyCentralForce(new Vector3(fB.X, fB.Y, fB.Z));
            }

            s.TwangCooldown -= dt;
            if (s.TwangCooldown <= 0f && MathF.Abs(stretch) > 2.2f && (va - vb).Length() > 5.0f)
            {
                s.TwangCooldown = 0.55f;
                services.Audio?.PlaySpringTwang((wa + wb) * 0.5f, Math.Clamp(MathF.Abs(stretch) / 5.0f, 0.25f, 1.0f));
            }

            SyncSpringVisuals(s);
        }
    }

    private static void SyncSpringVisuals(ActiveSpring s)
    {
        Vector3 wa = s.EndA.ResolveWorldPos();
        Vector3 wb = s.EndB.ResolveWorldPos();
        s.AnchorA.GlobalPosition = wa;
        s.AnchorB.GlobalPosition = wb;

        MultiMesh? mm = s.CoilsMesh.Multimesh;
        if (mm == null) return;

        NumVec3[] pts = ContraptionMath.ComputeHelicalCoilPoints(
            new NumVec3(wa.X, wa.Y, wa.Z),
            new NumVec3(wb.X, wb.Y, wb.Z),
            CoilTurns,
            PointsPerTurn,
            coilRadiusMeters: 0.22f);

        for (int i = 0; i < CoilSegCount && i + 1 < pts.Length; i++)
        {
            Vector3 p0 = new(pts[i].X, pts[i].Y, pts[i].Z);
            Vector3 p1 = new(pts[i + 1].X, pts[i + 1].Y, pts[i + 1].Z);
            Vector3 seg = p1 - p0;
            float len = seg.Length();
            if (len < 1e-4f)
            {
                mm.SetInstanceTransform(i, new Transform3D(Basis.Identity.Scaled(Vector3.One * 0.001f), p0));
            }
            else
            {
                Vector3 dir = seg / len;
                Vector3 up = MathF.Abs(dir.Y) > 0.94f ? Vector3.Right : Vector3.Up;
                Basis rot = Basis.LookingAt(dir, up) * Basis.FromScale(new Vector3(1f, 1f, len * 1.18f));
                mm.SetInstanceTransform(i, new Transform3D(rot, (p0 + p1) * 0.5f));
            }
        }
    }

    private void TrySnipNearestSpring(Camera3D cam)
    {
        if (_springs.Count == 0 || !TryRaycast(cam, out Vector3 hitPos, out _, out _))
            return;

        int bestIdx = -1;
        float bestDist = 2.6f;
        for (int i = 0; i < _springs.Count; i++)
        {
            Vector3 mid = (_springs[i].EndA.ResolveWorldPos() + _springs[i].EndB.ResolveWorldPos()) * 0.5f;
            float d = MathF.Min(mid.DistanceTo(hitPos),
                MathF.Min(_springs[i].EndA.ResolveWorldPos().DistanceTo(hitPos), _springs[i].EndB.ResolveWorldPos().DistanceTo(hitPos)));
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i;
            }
        }
        if (bestIdx >= 0)
        {
            Vector3 p = (_springs[bestIdx].EndA.ResolveWorldPos() + _springs[bestIdx].EndB.ResolveWorldPos()) * 0.5f;
            if (GodotObject.IsInstanceValid(_springs[bestIdx].Root))
                _springs[bestIdx].Root.QueueFree();
            _springs.RemoveAt(bestIdx);
            SandboxServices.Instance?.Audio?.PlaySpringTwang(p, 1.0f);
            SandboxServices.Instance?.NotifyStatusToast("Snipped Elastic Spring!");
        }
    }

    private static bool IsRetired(RigidBody3D rb) =>
        (rb is InteractivePropBody p && (p.IsDetonated || p.IsParkedInVoid)) ||
        (rb is VoxelIslandBody v && !v.IsActiveInWorld);

    private bool TryPickEndpoint(Camera3D cam, out SpringEndpoint ep)
    {
        ep = default;
        if (!TryRaycast(cam, out Vector3 hitPos, out Vector3 hitNormal, out Node? collider))
            return false;

        if (collider is RigidBody3D rb && GodotObject.IsInstanceValid(rb))
        {
            ep = new SpringEndpoint { Body = rb, LocalOrWorldPos = rb.ToLocal(hitPos) };
            return true;
        }
        if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel &&
            voxel.TryDetectVehicleAt(hitPos, hitNormal, collider, out _, out _, out _))
        {
            RigidBody3D? veh = voxel.TryAcquireDrivableVehicle(hitPos, hitNormal, collider, out _);
            if (veh != null && GodotObject.IsInstanceValid(veh))
            {
                ep = new SpringEndpoint { Body = veh, LocalOrWorldPos = veh.ToLocal(hitPos) };
                return true;
            }
        }
        ep = new SpringEndpoint { Body = null, LocalOrWorldPos = hitPos };
        return true;
    }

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
        _previewRoot = new Node3D { Name = "SpringPreview", Visible = false };
        AddChild(_previewRoot);
        var mat = new StandardMaterial3D
        {
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(1.0f, 0.50f, 0.14f, 0.85f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.45f, 0.10f, 1.0f),
            EmissionEnergyMultiplier = 1.6f,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
        };
        var box = new BoxMesh { Size = new Vector3(0.28f, 0.28f, 0.28f) };
        var bar = new BoxMesh { Size = new Vector3(0.14f, 0.14f, 1.0f) };
        _previewA = new MeshInstance3D { Mesh = box, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _previewB = new MeshInstance3D { Mesh = box, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _previewBar = new MeshInstance3D { Mesh = bar, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _previewRoot.AddChild(_previewA);
        _previewRoot.AddChild(_previewB);
        _previewRoot.AddChild(_previewBar);
    }

    private void UpdatePreview(Vector3 a, Vector3 b, bool showB)
    {
        if (_previewRoot == null || _previewA == null || _previewB == null || _previewBar == null) return;
        _previewRoot.Visible = true;
        _previewA.GlobalPosition = a;
        _previewB.Visible = showB;
        _previewBar.Visible = showB;
        if (showB)
        {
            _previewB.GlobalPosition = b;
            Vector3 d = b - a;
            float len = d.Length();
            if (len > 0.05f)
            {
                Vector3 dir = d / len;
                Vector3 up = MathF.Abs(dir.Y) > 0.94f ? Vector3.Right : Vector3.Up;
                _previewBar.GlobalTransform = new Transform3D(Basis.LookingAt(dir, up) * Basis.FromScale(new Vector3(1f, 1f, len)), (a + b) * 0.5f);
            }
            else _previewBar.Visible = false;
        }
    }

    private void HidePreview()
    {
        if (_previewRoot != null) _previewRoot.Visible = false;
    }

    private void EnsureSharedVisuals()
    {
        if (_sharedCoilSegMesh == null)
        {
            var st = new SurfaceTool();
            st.Begin(Mesh.PrimitiveType.Triangles);
            AddBox(st, Vector3.Zero, new Vector3(0.14f, 0.14f, 1.0f), Colors.White);
            st.GenerateNormals();
            _sharedCoilSegMesh = st.Commit();
            _sharedCoilSegMesh.SurfaceSetMaterial(0, new StandardMaterial3D
            {
                VertexColorUseAsAlbedo = true,
                Roughness = 0.42f,
                Metallic = 0.48f
            });
        }
        if (_sharedAnchorMesh == null)
        {
            var st = new SurfaceTool();
            st.Begin(Mesh.PrimitiveType.Triangles);
            Color darkSteel = new(0.24f, 0.27f, 0.32f);
            Color orange = new(0.98f, 0.44f, 0.10f);
            AddBox(st, Vector3.Zero, new Vector3(0.32f, 0.32f, 0.32f), darkSteel);
            AddBox(st, Vector3.Zero, new Vector3(0.38f, 0.14f, 0.14f), orange);
            st.GenerateNormals();
            _sharedAnchorMesh = st.Commit();
            _sharedAnchorMesh.SurfaceSetMaterial(0, new StandardMaterial3D
            {
                VertexColorUseAsAlbedo = true,
                Roughness = 0.45f,
                Metallic = 0.55f
            });
        }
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
