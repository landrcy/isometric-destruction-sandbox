using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Detailed 100% Voxel Spinning Motor / Powered Axle Contraption Tool:
/// - Left-click Object A (chassis, car roof, static wall, pillar) -> Left-click Object B (dynamic steel beam, cube, car)
///   to couple them with a powered Jolt HingeJoint3D motor along Click A's surface normal!
/// - OR double-click / click the same spot twice to auto-spawn a 3.5m Dynamic Structural Steel Voxel Demolition Blade
///   right onto the motor axle so you can instantly build spinning battle-cars or wall shredders!
/// - Right-click (or M key) cycles Forward -> Reverse -> Off for all active motors!
/// </summary>
public partial class MotorTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Motor;

    private const uint RayMask =
        PhysicsLayers.Baseplate |
        PhysicsLayers.StaticStructure |
        PhysicsLayers.CompoundIsland |
        PhysicsLayers.InteractiveProp;

    private const int MaxMotors = 24;

    private struct MotorAnchor
    {
        public RigidBody3D? Body;
        public Vector3 LocalOrWorldPos;
        public Vector3 LocalOrWorldAxis;
        public bool IsDynamic => Body != null && GodotObject.IsInstanceValid(Body);

        public readonly Vector3 ResolveWorldPos() =>
            Body != null && GodotObject.IsInstanceValid(Body) ? Body.ToGlobal(LocalOrWorldPos) : LocalOrWorldPos;

        public readonly Vector3 ResolveWorldAxis() =>
            Body != null && GodotObject.IsInstanceValid(Body)
                ? (Body.GlobalTransform.Basis * LocalOrWorldAxis).Normalized()
                : LocalOrWorldAxis.Normalized();
    }

    private sealed class ActiveMotor
    {
        public required Node3D Root;
        public required HingeJoint3D Joint;
        public StaticBody3D? StaticMount;
        public RigidBody3D? BaseBody;
        public required RigidBody3D RotorBody;
        public Vector3 LocalMountPos;
        public Vector3 LocalMountAxis;
        public required MeshInstance3D HousingMesh;
        public required MeshInstance3D RotorHubMesh;
        public float SpinAngleRad;
        public float TargetSpeedRad;
    }

    private readonly List<ActiveMotor> _motors = new(8);
    private bool _active;
    private bool _hasPendingBase;
    private MotorAnchor _pendingBase;
    private int _motorDirMode = 1; // 1 = Forward, -1 = Reverse, 0 = Off

    private Node3D? _previewRoot;
    private MeshInstance3D? _previewMesh;
    private ArrayMesh? _sharedHousingMesh;
    private ArrayMesh? _sharedRotorHubMesh;

    public int ActiveMotorCount => _motors.Count;
    public int ActiveSpinningMotorCount => _motorDirMode == 0 ? 0 : _motors.Count;

    public override void _EnterTree()
    {
        Name = "MotorTool";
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
        _hasPendingBase = false;
        SandboxServices.Instance?.NotifyStatusToast("Motor: LMB Chassis -> LMB Rotor (or LMB same spot twice for spinning Steel Blade!) · RMB/M reverse/stop");
    }

    public void OnDeactivated()
    {
        _active = false;
        _hasPendingBase = false;
        HidePreview();
    }

    public void ClearActiveState()
    {
        _hasPendingBase = false;
        HidePreview();
    }

    public void ClearAllMotors()
    {
        for (int i = _motors.Count - 1; i >= 0; i--)
            DisposeMotor(_motors[i]);
        _motors.Clear();
        _hasPendingBase = false;
        SandboxServices.Instance?.Audio?.SetContraptionAmbience(-1f, 0f);
        HidePreview();
    }

    public void CycleMotorDirection(bool showToast = true)
    {
        _motorDirMode = _motorDirMode switch
        {
            1 => -1,
            -1 => 0,
            _ => 1
        };
        ApplyMotorDirectionToAll();
        if (showToast)
        {
            string label = _motorDirMode > 0 ? "FORWARD" : (_motorDirMode < 0 ? "REVERSE" : "STOPPED");
            SandboxServices.Instance?.NotifyStatusToast($"Spinning Motors: {label} ({_motors.Count} active)");
        }
    }

    public void SetMotorSpeedMode(int dirMode)
    {
        _motorDirMode = Math.Clamp(dirMode, -1, 1);
        ApplyMotorDirectionToAll();
    }

    private void ApplyMotorDirectionToAll()
    {
        for (int i = 0; i < _motors.Count; i++)
        {
            ActiveMotor m = _motors[i];
            if (!GodotObject.IsInstanceValid(m.Joint)) continue;
            float spd = _motorDirMode * ContraptionMath.DefaultMotorSpeedRadPerSec;
            m.TargetSpeedRad = spd;
            m.Joint.SetFlag(HingeJoint3D.Flag.EnableMotor, _motorDirMode != 0);
            m.Joint.SetParam(HingeJoint3D.Param.MotorTargetVelocity, spd);
            if (_motorDirMode != 0 && GodotObject.IsInstanceValid(m.RotorBody))
                m.RotorBody.Sleeping = false;
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is InputEventKey key && key.Pressed && !key.Echo &&
            !key.CtrlPressed && !key.AltPressed && !key.MetaPressed &&
            key.PhysicalKeycode == Key.M && _motors.Count > 0)
        {
            CycleMotorDirection(showToast: true);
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
                if (_hasPendingBase)
                {
                    _hasPendingBase = false;
                    services.Audio?.PlayUiClick(0.85f);
                }
                else if (_motors.Count > 0)
                {
                    CycleMotorDirection(showToast: true);
                }
                GetViewport()?.SetInputAsHandled();
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (!TryRaycast(camera, out Vector3 hitPos, out Vector3 hitNormal, out Node? collider))
                    return;

                RigidBody3D? pickedBody = ResolveBodyOrPromoteVehicle(hitPos, hitNormal, collider);

                if (!_hasPendingBase)
                {
                    _pendingBase = new MotorAnchor
                    {
                        Body = pickedBody,
                        LocalOrWorldPos = pickedBody != null ? pickedBody.ToLocal(hitPos) : hitPos,
                        LocalOrWorldAxis = pickedBody != null
                            ? (pickedBody.GlobalTransform.Basis.Inverse() * hitNormal).Normalized()
                            : hitNormal.Normalized()
                    };
                    _hasPendingBase = true;
                    services.Audio?.PlayUiClick(1.14f);
                    services.NotifyStatusToast("Motor mount set — click Rotor object OR click again for auto Spinning Steel Blade!");
                }
                else
                {
                    MotorAnchor baseAnchor = _pendingBase;
                    _hasPendingBase = false;

                    // If user clicked the same body/spot twice, auto-spawn a 3.5m dynamic Structural Steel spinning blade!
                    if (pickedBody == null || ReferenceEquals(pickedBody, baseAnchor.Body))
                    {
                        SpawnMotorWithAutoBlade(baseAnchor);
                    }
                    else
                    {
                        CreateMotorJoint(baseAnchor, pickedBody);
                    }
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
        if (TryRaycast(camera, out Vector3 hitPos, out Vector3 hitNormal, out _))
            UpdatePreview(hitPos, hitNormal);
        else
            HidePreview();
    }

    public void TickPhysics(float delta, Camera3D camera, bool pointerOverUi) { }

    /// <summary>
    /// Deterministic showcase helper: mounts a spinning motor + optional auto-spawned 3.5m Steel Demolition Blade!
    /// </summary>
    public RigidBody3D? ScriptedCreateMotorWithBlade(
        Vector3 worldMountPos,
        Vector3 spinAxis,
        RigidBody3D? baseBody = null,
        RigidBody3D? explicitRotor = null)
    {
        Vector3 axis = spinAxis.LengthSquared() > 1e-4f ? spinAxis.Normalized() : Vector3.Up;
        var anchor = new MotorAnchor
        {
            Body = baseBody,
            LocalOrWorldPos = baseBody != null ? baseBody.ToLocal(worldMountPos) : worldMountPos,
            LocalOrWorldAxis = baseBody != null ? (baseBody.GlobalTransform.Basis.Inverse() * axis).Normalized() : axis
        };
        if (explicitRotor != null && GodotObject.IsInstanceValid(explicitRotor))
        {
            CreateMotorJoint(anchor, explicitRotor);
            return explicitRotor;
        }
        return SpawnMotorWithAutoBlade(anchor);
    }

    private RigidBody3D? SpawnMotorWithAutoBlade(MotorAnchor baseAnchor)
    {
        var voxel = SandboxServices.Instance?.Structural as IVoxelSandboxEngine;
        if (voxel == null) return null;

        Vector3 mountPos = baseAnchor.ResolveWorldPos();
        Vector3 axis = baseAnchor.ResolveWorldAxis();
        Vector3 bladeBasePos = mountPos + axis * 0.42f;
        // Center vertically around bladeBasePos if vertical axis
        if (MathF.Abs(axis.Y) > 0.7f)
            bladeBasePos.Y = mountPos.Y + 0.34f;

        int vox = voxel.StampPlaceableVoxelItem(
            PlaceableItemKind.Beam,
            VoxelMaterial.StructuralSteel,
            bladeBasePos,
            rotY: 0,
            asDynamic: true,
            out RigidBody3D? bladeBody);

        if (vox <= 0 || bladeBody == null) return null;

        CreateMotorJoint(baseAnchor, bladeBody);
        return bladeBody;
    }

    private void CreateMotorJoint(MotorAnchor baseAnchor, RigidBody3D rotorBody)
    {
        var services = SandboxServices.Instance;
        EnsureSharedVisuals();

        while (_motors.Count >= MaxMotors)
        {
            DisposeMotor(_motors[0]);
            _motors.RemoveAt(0);
        }

        Vector3 mountPos = baseAnchor.ResolveWorldPos();
        Vector3 axis = baseAnchor.ResolveWorldAxis();
        if (axis.LengthSquared() < 1e-4f) axis = Vector3.Up;
        Vector3 upRef = MathF.Abs(axis.Y) > 0.94f ? Vector3.Right : Vector3.Up;
        // HingeJoint3D rotates around its LOCAL Z axis! LookingAt(-axis, upRef) aligns +Z directly with `axis`!
        Basis jointBasis = Basis.LookingAt(-axis, upRef);

        var root = new Node3D { Name = $"VoxelMotor_{_motors.Count + 1}" };
        AddChild(root);

        StaticBody3D? staticMount = null;
        PhysicsBody3D nodeA;
        if (baseAnchor.IsDynamic && baseAnchor.Body != null)
        {
            nodeA = baseAnchor.Body;
            baseAnchor.Body.AddCollisionExceptionWith(rotorBody);
            rotorBody.AddCollisionExceptionWith(baseAnchor.Body);
            baseAnchor.Body.Sleeping = false;
        }
        else
        {
            staticMount = new StaticBody3D { Name = "MotorStaticMount", Position = mountPos };
            root.AddChild(staticMount);
            nodeA = staticMount;
        }

        rotorBody.Sleeping = false;

        var joint = new HingeJoint3D
        {
            Name = "PoweredMotorHinge",
            Transform = new Transform3D(jointBasis, mountPos),
            ExcludeNodesFromCollision = true
        };
        float targetSpd = (_motorDirMode == 0 ? 1 : _motorDirMode) * ContraptionMath.DefaultMotorSpeedRadPerSec;
        if (_motorDirMode == 0) _motorDirMode = 1;
        joint.SetFlag(HingeJoint3D.Flag.EnableMotor, true);
        joint.SetParam(HingeJoint3D.Param.MotorTargetVelocity, targetSpd);
        joint.SetParam(HingeJoint3D.Param.MotorMaxImpulse, ContraptionMath.DefaultMotorMaxImpulse);

        root.AddChild(joint);
        joint.NodeA = joint.GetPathTo(nodeA);
        joint.NodeB = joint.GetPathTo(rotorBody);

        var housing = new MeshInstance3D
        {
            Name = "VoxelMotorHousing",
            Mesh = _sharedHousingMesh,
            Transform = new Transform3D(jointBasis, mountPos),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        var rotorHub = new MeshInstance3D
        {
            Name = "VoxelMotorRotorHub",
            Mesh = _sharedRotorHubMesh,
            Transform = new Transform3D(jointBasis, mountPos + axis * 0.24f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        root.AddChild(housing);
        root.AddChild(rotorHub);

        _motors.Add(new ActiveMotor
        {
            Root = root,
            Joint = joint,
            StaticMount = staticMount,
            BaseBody = baseAnchor.IsDynamic ? baseAnchor.Body : null,
            RotorBody = rotorBody,
            LocalMountPos = baseAnchor.LocalOrWorldPos,
            LocalMountAxis = baseAnchor.LocalOrWorldAxis,
            HousingMesh = housing,
            RotorHubMesh = rotorHub,
            TargetSpeedRad = targetSpd
        });

        services?.Audio?.PlayWeldArc(mountPos);
        services?.NotifyStatusToast($"Spinning Voxel Motor attached! ({_motors.Count} active · M or RMB reverse/stop)");
    }

    public override void _PhysicsProcess(double delta)
    {
        var services = SandboxServices.Instance;
        if (services == null || services.IsPaused || services.TimeRewind is { IsRewinding: true })
            return;

        float dt = (float)delta;
        int spinning = 0;

        for (int i = _motors.Count - 1; i >= 0; i--)
        {
            ActiveMotor m = _motors[i];
            if (!GodotObject.IsInstanceValid(m.Root) ||
                !GodotObject.IsInstanceValid(m.RotorBody) ||
                IsRetired(m.RotorBody) ||
                (m.BaseBody != null && (!GodotObject.IsInstanceValid(m.BaseBody) || IsRetired(m.BaseBody))))
            {
                DisposeMotor(m);
                _motors.RemoveAt(i);
                continue;
            }

            Vector3 mountWorld = m.BaseBody != null ? m.BaseBody.ToGlobal(m.LocalMountPos) : m.LocalMountPos;
            Vector3 axisWorld = m.BaseBody != null
                ? (m.BaseBody.GlobalTransform.Basis * m.LocalMountAxis).Normalized()
                : m.LocalMountAxis.Normalized();
            if (axisWorld.LengthSquared() < 1e-4f) axisWorld = Vector3.Up;

            Vector3 upRef = MathF.Abs(axisWorld.Y) > 0.94f ? Vector3.Right : Vector3.Up;
            Basis housingBasis = Basis.LookingAt(-axisWorld, upRef);
            m.HousingMesh.GlobalTransform = new Transform3D(housingBasis, mountWorld);

            if (_motorDirMode != 0)
            {
                spinning++;
                m.SpinAngleRad += m.TargetSpeedRad * dt;
                // Strong torque assist along exact world spin axis so heavy steel demolition blades whirl & slice cleanly!
                m.RotorBody.Sleeping = false;
                float currentAlong = m.RotorBody.AngularVelocity.Dot(axisWorld);
                float err = m.TargetSpeedRad - currentAlong;
                m.RotorBody.ApplyTorque(axisWorld * Math.Clamp(err * m.RotorBody.Mass * 5.0f, -28000f, 28000f));

                // High-speed spinning steel blade tips fracture adjacent brick/wood/glass walls!
                if (m.RotorBody is VoxelIslandBody vib && services.Structural is IVoxelSandboxEngine voxel)
                {
                    float angSpd = MathF.Abs(currentAlong);
                    if (angSpd > 2.4f)
                    {
                        Vector3 tipDir = (vib.GlobalTransform.Basis.X).Normalized();
                        float tipSpd = MathF.Max(angSpd * 1.85f, 11.5f);
                        Vector3 tip1 = vib.GlobalPosition + tipDir * 1.72f;
                        Vector3 tip2 = vib.GlobalPosition - tipDir * 1.72f;
                        Vector3 velDir = axisWorld.Cross(tipDir).Normalized() * MathF.Sign(m.TargetSpeedRad);
                        voxel.ApplyVehicleRamImpact(tip1, velDir, vib.Mass * 0.95f, tipSpd, VoxelVehicleKind.None, out _);
                        voxel.ApplyVehicleRamImpact(tip2, -velDir, vib.Mass * 0.95f, tipSpd, VoxelVehicleKind.None, out _);
                    }
                }
            }

            Basis rotorBasis = new Basis(axisWorld, m.SpinAngleRad) * housingBasis;
            m.RotorHubMesh.GlobalTransform = new Transform3D(rotorBasis, mountWorld + axisWorld * 0.24f);
        }

        float whir = spinning > 0 ? Math.Clamp(0.35f + spinning * 0.16f, 0f, 0.9f) : 0f;
        services.Audio?.SetContraptionAmbience(-1f, whir);
    }

    private static void DisposeMotor(ActiveMotor m)
    {
        if (m.BaseBody != null && GodotObject.IsInstanceValid(m.BaseBody) && GodotObject.IsInstanceValid(m.RotorBody))
        {
            m.BaseBody.RemoveCollisionExceptionWith(m.RotorBody);
            m.RotorBody.RemoveCollisionExceptionWith(m.BaseBody);
        }
        if (GodotObject.IsInstanceValid(m.Root))
            m.Root.QueueFree();
    }

    private static bool IsRetired(RigidBody3D rb) =>
        (rb is InteractivePropBody p && (p.IsDetonated || p.IsParkedInVoid)) ||
        (rb is VoxelIslandBody v && !v.IsActiveInWorld);

    private RigidBody3D? ResolveBodyOrPromoteVehicle(Vector3 hitPos, Vector3 hitNormal, Node? collider)
    {
        if (collider is RigidBody3D rb && GodotObject.IsInstanceValid(rb))
            return rb;
        if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel &&
            voxel.TryDetectVehicleAt(hitPos, hitNormal, collider, out _, out _, out _))
        {
            return voxel.TryAcquireDrivableVehicle(hitPos, hitNormal, collider, out _);
        }
        return null;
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
        _previewRoot = new Node3D { Name = "MotorPreview", Visible = false };
        AddChild(_previewRoot);
        _previewMesh = new MeshInstance3D
        {
            Mesh = _sharedHousingMesh,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = new StandardMaterial3D
            {
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                AlbedoColor = new Color(0.24f, 0.62f, 1.0f, 0.55f),
                EmissionEnabled = true,
                Emission = new Color(0.20f, 0.56f, 1.0f, 1.0f),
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
        if (_sharedHousingMesh == null) _sharedHousingMesh = BuildVoxelMotorHousingMesh();
        if (_sharedRotorHubMesh == null) _sharedRotorHubMesh = BuildVoxelRotorHubMesh();
    }

    private static ArrayMesh BuildVoxelMotorHousingMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        Color cobalt = new(0.18f, 0.44f, 0.82f);
        Color steelDark = new(0.22f, 0.25f, 0.30f);
        Color copper = new(0.86f, 0.48f, 0.20f);

        // Heavy steel baseplate + ribbed cobalt-blue voxel electric motor block + copper coil vents!
        AddBox(st, new Vector3(0f, 0f, 0.04f), new Vector3(0.54f, 0.54f, 0.08f), steelDark);
        AddBox(st, new Vector3(0f, 0f, 0.18f), new Vector3(0.42f, 0.42f, 0.24f), cobalt);
        AddBox(st, new Vector3(0f, 0f, 0.18f), new Vector3(0.48f, 0.14f, 0.20f), steelDark);
        AddBox(st, new Vector3(0f, 0f, 0.18f), new Vector3(0.14f, 0.48f, 0.20f), steelDark);
        AddBox(st, new Vector3(0f, 0f, 0.19f), new Vector3(0.46f, 0.30f, 0.10f), copper);

        st.GenerateNormals();
        ArrayMesh mesh = st.Commit();
        mesh.SurfaceSetMaterial(0, new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.44f,
            Metallic = 0.45f
        });
        return mesh;
    }

    private static ArrayMesh BuildVoxelRotorHubMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        Color brightSteel = new(0.76f, 0.80f, 0.86f);
        Color caution = new(0.98f, 0.76f, 0.14f);

        // Rotating steel voxel axle shaft + cross hub flange with yellow indicator tips
        AddBox(st, new Vector3(0f, 0f, 0.10f), new Vector3(0.16f, 0.16f, 0.26f), brightSteel);
        AddBox(st, new Vector3(0f, 0f, 0.18f), new Vector3(0.56f, 0.14f, 0.10f), brightSteel);
        AddBox(st, new Vector3(0f, 0f, 0.18f), new Vector3(0.14f, 0.56f, 0.10f), brightSteel);
        AddBox(st, new Vector3( 0.26f, 0f, 0.18f), new Vector3(0.10f, 0.16f, 0.12f), caution);
        AddBox(st, new Vector3(-0.26f, 0f, 0.18f), new Vector3(0.10f, 0.16f, 0.12f), caution);

        st.GenerateNormals();
        ArrayMesh mesh = st.Commit();
        mesh.SurfaceSetMaterial(0, new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.35f,
            Metallic = 0.65f
        });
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
