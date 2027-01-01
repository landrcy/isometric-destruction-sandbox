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
/// Detailed 100% Voxel Rocket Thruster Contraption Tool:
/// - Left-click any car, truck, dynamic voxel beam/cube, barrel, anvil, or static wall to weld a detailed
///   micro-voxel rocket thruster pod flush against the surface (auto-promoting static vehicles!).
/// - Nozzle points outward along surfaceNormal so thrust pushes straight into the object (or creates torque when off-center!).
/// - Right-click (or T key) toggles ALL thrusters ON / OFF with blazing multi-layer voxel exhaust flames,
///   dynamic thruster glow light, smoke trails, wood ignition behind the exhaust, and roaring jet audio.
/// - Works cleanly during Freeze Time (ProcessMode.Always for placement/previews; physics pauses cleanly).
/// </summary>
public partial class ThrusterTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Thruster;

    private const uint RayMask =
        PhysicsLayers.Baseplate |
        PhysicsLayers.StaticStructure |
        PhysicsLayers.CompoundIsland |
        PhysicsLayers.InteractiveProp;

    private const int MaxThrusters = 36;

    private sealed class ActiveThruster
    {
        public required Node3D Root;
        public required MeshInstance3D PodMesh;
        public required MeshInstance3D FlameCoreMesh;
        public required MeshInstance3D FlameOuterMesh;
        public required OmniLight3D ExhaustLight;
        public RigidBody3D? HostBody; // null if mounted on static wall (visual flamethrower jet!)
        public Vector3 LocalPos;
        public Vector3 LocalNozzleDir; // points OUTWARD (exhaust direction); thrust is -LocalNozzleDir
        public float ForceNewtons;
        public float PhaseSeed;
        public float SmokeAccum;
        public float IgniteAccum;
    }

    private readonly List<ActiveThruster> _thrusters = new(16);
    private bool _active;
    private bool _thrustersFiring;
    private float _simTime;

    private Node3D? _previewRoot;
    private MeshInstance3D? _previewMesh;
    private ArrayMesh? _sharedPodMesh;
    private ArrayMesh? _sharedFlameCoreMesh;
    private ArrayMesh? _sharedFlameOuterMesh;
    private StandardMaterial3D? _sharedFlameCoreMat;
    private StandardMaterial3D? _sharedFlameOuterMat;

    public int ActiveThrusterCount => _thrusters.Count;
    public bool IsFiring => _thrustersFiring;

    public override void _EnterTree()
    {
        Name = "ThrusterTool";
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
        SandboxServices.Instance?.NotifyStatusToast("Rocket Thruster: LMB attach to car/block · RMB or T ignite/cut thrust!");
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

    public void ClearAllThrusters()
    {
        for (int i = _thrusters.Count - 1; i >= 0; i--)
        {
            if (GodotObject.IsInstanceValid(_thrusters[i].Root))
                _thrusters[i].Root.QueueFree();
        }
        _thrusters.Clear();
        _thrustersFiring = false;
        SandboxServices.Instance?.Audio?.SetContraptionAmbience(0f, -1f);
        HidePreview();
    }

    public void SetAllThrustersFiring(bool firing, bool showToast = true)
    {
        _thrustersFiring = firing && _thrusters.Count > 0;
        if (_thrustersFiring)
        {
            for (int i = 0; i < _thrusters.Count; i++)
            {
                if (_thrusters[i].HostBody != null && GodotObject.IsInstanceValid(_thrusters[i].HostBody))
                    _thrusters[i].HostBody!.Sleeping = false;
            }
            SandboxServices.Instance?.Camera?.AddTrauma(0.10f);
        }
        if (showToast)
        {
            SandboxServices.Instance?.NotifyStatusToast(_thrustersFiring
                ? $"ROCKET THRUSTERS IGNITED ({_thrusters.Count} active)! Press T or RMB to cut"
                : "Rocket Thrusters shut down");
        }
    }

    public void ToggleThrusters(bool showToast = true) => SetAllThrustersFiring(!_thrustersFiring, showToast);

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is InputEventKey key && key.Pressed && !key.Echo &&
            !key.CtrlPressed && !key.AltPressed && !key.MetaPressed &&
            key.PhysicalKeycode == Key.T && _thrusters.Count > 0)
        {
            ToggleThrusters(showToast: true);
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
                if (_thrusters.Count > 0)
                    ToggleThrusters(showToast: true);
                else
                    services.NotifyStatusToast("Attach a Rocket Thruster with Left-Click first!");
                GetViewport()?.SetInputAsHandled();
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (TryRaycast(camera, out Vector3 hitPos, out Vector3 hitNormal, out Node? collider))
                {
                    AttachThrusterAt(hitPos, hitNormal, collider, explicitBody: null);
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
        {
            UpdatePreview(hitPos, hitNormal);
        }
        else
        {
            HidePreview();
        }
    }

    public void TickPhysics(float delta, Camera3D camera, bool pointerOverUi) { }

    /// <summary>
    /// Deterministic showcase helper to mount a voxel rocket thruster directly onto a target body/world point.
    /// </summary>
    public bool ScriptedAttachThruster(
        Vector3 worldPos,
        Vector3 nozzleOutwardDir,
        RigidBody3D? explicitBody = null,
        float forceNewtons = ContraptionMath.DefaultThrusterForceNewtons)
    {
        Vector3 n = nozzleOutwardDir.LengthSquared() > 1e-4f ? nozzleOutwardDir.Normalized() : Vector3.Back;
        return AttachThrusterAt(worldPos, n, explicitBody, explicitBody, forceNewtons);
    }

    private bool AttachThrusterAt(
        Vector3 hitPos,
        Vector3 hitNormal,
        Node? collider,
        RigidBody3D? explicitBody,
        float forceNewtons = ContraptionMath.DefaultThrusterForceNewtons)
    {
        var services = SandboxServices.Instance;
        EnsureSharedVisuals();

        RigidBody3D? host = explicitBody;
        if (host == null && collider is RigidBody3D rb && GodotObject.IsInstanceValid(rb))
            host = rb;

        // Auto-promote clicked static voxel vehicles so players can slap rocket thrusters onto any car immediately!
        if (host == null && services?.Structural is IVoxelSandboxEngine voxel &&
            voxel.TryDetectVehicleAt(hitPos, hitNormal, collider, out _, out _, out _))
        {
            host = voxel.TryAcquireDrivableVehicle(hitPos, hitNormal, collider, out _);
        }

        while (_thrusters.Count >= MaxThrusters)
        {
            if (GodotObject.IsInstanceValid(_thrusters[0].Root))
                _thrusters[0].Root.QueueFree();
            _thrusters.RemoveAt(0);
        }

        Vector3 nozzleDir = hitNormal.LengthSquared() > 1e-4f ? hitNormal.Normalized() : Vector3.Back;
        Vector3 mountWorld = hitPos + nozzleDir * 0.04f;

        var root = new Node3D { Name = $"VoxelThruster_{_thrusters.Count + 1}" };
        AddChild(root);

        var pod = new MeshInstance3D
        {
            Name = "ThrusterVoxelPod",
            Mesh = _sharedPodMesh,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        var flameCore = new MeshInstance3D
        {
            Name = "VoxelFlameCore",
            Mesh = _sharedFlameCoreMesh,
            MaterialOverride = _sharedFlameCoreMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        var flameOuter = new MeshInstance3D
        {
            Name = "VoxelFlameOuter",
            Mesh = _sharedFlameOuterMesh,
            MaterialOverride = _sharedFlameOuterMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        var light = new OmniLight3D
        {
            Name = "ThrusterGlow",
            LightColor = new Color(1.0f, 0.54f, 0.14f),
            LightEnergy = 0f,
            OmniRange = 5.5f,
            ShadowEnabled = false,
            Visible = false
        };

        root.AddChild(pod);
        pod.AddChild(flameCore);
        pod.AddChild(flameOuter);
        pod.AddChild(light);
        light.Position = new Vector3(0f, 0f, 0.95f);

        Vector3 localPos = host != null ? host.ToLocal(mountWorld) : mountWorld;
        Vector3 localDir = host != null ? (host.GlobalTransform.Basis.Inverse() * nozzleDir).Normalized() : nozzleDir;

        var t = new ActiveThruster
        {
            Root = root,
            PodMesh = pod,
            FlameCoreMesh = flameCore,
            FlameOuterMesh = flameOuter,
            ExhaustLight = light,
            HostBody = host,
            LocalPos = localPos,
            LocalNozzleDir = localDir,
            ForceNewtons = forceNewtons,
            PhaseSeed = _thrusters.Count * 1.91f
        };
        SyncThrusterTransform(t, isFiring: _thrustersFiring, simTime: _simTime);
        _thrusters.Add(t);

        services?.Audio?.PlayWeldArc(mountWorld);
        services?.NotifyStatusToast($"Mounted Rocket Thruster #{_thrusters.Count} · Press T or RMB to fire!");
        return true;
    }

    public override void _PhysicsProcess(double delta)
    {
        var services = SandboxServices.Instance;
        if (services == null || services.IsPaused || services.TimeRewind is { IsRewinding: true })
            return;

        float dt = (float)delta;
        _simTime += dt;

        int firingCount = 0;
        for (int i = _thrusters.Count - 1; i >= 0; i--)
        {
            ActiveThruster t = _thrusters[i];
            if (!GodotObject.IsInstanceValid(t.Root) ||
                (t.HostBody != null && (!GodotObject.IsInstanceValid(t.HostBody) || IsRetired(t.HostBody))))
            {
                if (GodotObject.IsInstanceValid(t.Root))
                    t.Root.QueueFree();
                _thrusters.RemoveAt(i);
                continue;
            }

            SyncThrusterTransform(t, _thrustersFiring, _simTime);

            if (!_thrustersFiring) continue;
            firingCount++;

            Vector3 worldMount = t.HostBody != null ? t.HostBody.ToGlobal(t.LocalPos) : t.LocalPos;
            Vector3 worldNozzle = t.HostBody != null
                ? (t.HostBody.GlobalTransform.Basis * t.LocalNozzleDir).Normalized()
                : t.LocalNozzleDir;
            Vector3 thrustDir = -worldNozzle;

            if (t.HostBody != null)
            {
                NumVec3 forceNum = ContraptionMath.ComputeThrusterForceVector(
                    new NumVec3(thrustDir.X, thrustDir.Y, thrustDir.Z),
                    new NumVec3(t.HostBody.LinearVelocity.X, t.HostBody.LinearVelocity.Y, t.HostBody.LinearVelocity.Z),
                    t.ForceNewtons,
                    isFiring: true);

                Vector3 forceGd = new(forceNum.X, forceNum.Y, forceNum.Z);
                Vector3 leverArm = worldMount - t.HostBody.GlobalPosition;
                // Keep lever arm slightly clamped so off-center rockets spin fun without exploding solver
                if (leverArm.Length() > 2.2f) leverArm = leverArm.Normalized() * 2.2f;
                t.HostBody.Sleeping = false;
                t.HostBody.ApplyForce(forceGd, leverArm);

                // Rocket-propelled vehicles/beams smash through walls on high-speed impact!
                if (t.HostBody is VoxelIslandBody vib && services.Structural is IVoxelSandboxEngine voxel)
                {
                    float speed = vib.LinearVelocity.Length();
                    if (speed > 8.0f)
                    {
                        Vector3 lead = vib.GlobalPosition + vib.LinearVelocity.Normalized() * 1.65f;
                        voxel.ApplyVehicleRamImpact(lead, vib.LinearVelocity.Normalized(), vib.Mass, speed, vib.VehicleKind, out _);
                    }
                }
            }

            // Voxel exhaust smoke trail + scorch/ignite flammable wood right behind the nozzle!
            t.SmokeAccum += dt;
            if (t.SmokeAccum >= 0.08f)
            {
                t.SmokeAccum = 0f;
                Vector3 exhaustTip = worldMount + worldNozzle * 1.15f;
                services.ElementalFire?.SpawnFractureDustParticles(
                    exhaustTip, worldNozzle, new Color(0.76f, 0.72f, 0.68f, 1.0f),
                    count: 3, spreadRadius: 0.16f, speedScale: 1.45f);
            }

            t.IgniteAccum += dt;
            if (t.IgniteAccum >= 0.22f)
            {
                t.IgniteAccum = 0f;
                Vector3 jetPos = worldMount + worldNozzle * 1.45f;
                services.ElementalFire?.IgniteAt(jetPos, radius: 0.85f, heatAmount: 1.6f);
            }
        }

        if (_thrusters.Count == 0)
            _thrustersFiring = false;

        float intensity = firingCount > 0 ? Math.Clamp(0.45f + firingCount * 0.18f, 0f, 1.0f) : 0f;
        services.Audio?.SetContraptionAmbience(intensity, -1f);
    }

    private static bool IsRetired(RigidBody3D rb) =>
        (rb is InteractivePropBody p && (p.IsDetonated || p.IsParkedInVoid)) ||
        (rb is VoxelIslandBody v && !v.IsActiveInWorld);

    private static void SyncThrusterTransform(ActiveThruster t, bool isFiring, float simTime)
    {
        Vector3 worldPos = t.HostBody != null && GodotObject.IsInstanceValid(t.HostBody)
            ? t.HostBody.ToGlobal(t.LocalPos)
            : t.LocalPos;
        Vector3 worldNozzle = t.HostBody != null && GodotObject.IsInstanceValid(t.HostBody)
            ? (t.HostBody.GlobalTransform.Basis * t.LocalNozzleDir).Normalized()
            : t.LocalNozzleDir;

        if (worldNozzle.LengthSquared() < 1e-4f) worldNozzle = Vector3.Back;
        Vector3 up = MathF.Abs(worldNozzle.Y) > 0.94f ? Vector3.Right : Vector3.Up;
        // LookingAt points -Z toward target -> passing -worldNozzle aligns +Z directly along worldNozzle!
        Basis rot = Basis.LookingAt(-worldNozzle, up);
        t.PodMesh.GlobalTransform = new Transform3D(rot, worldPos);

        t.FlameCoreMesh.Visible = isFiring;
        t.FlameOuterMesh.Visible = isFiring;
        t.ExhaustLight.Visible = isFiring;

        if (isFiring)
        {
            float pulse = 0.84f + 0.28f * MathF.Sin(simTime * 42.0f + t.PhaseSeed);
            float pulse2 = 0.80f + 0.34f * MathF.Cos(simTime * 33.0f + t.PhaseSeed * 1.7f);
            t.FlameCoreMesh.Position = new Vector3(0f, 0f, 0.54f);
            t.FlameCoreMesh.Scale = new Vector3(0.95f, 0.95f, pulse * 1.25f);
            t.FlameOuterMesh.Position = new Vector3(0f, 0f, 0.54f);
            t.FlameOuterMesh.Scale = new Vector3(1.05f, 1.05f, pulse2 * 1.45f);
            t.ExhaustLight.LightEnergy = 2.6f * pulse;
        }
        else
        {
            t.ExhaustLight.LightEnergy = 0f;
        }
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
        _previewRoot = new Node3D { Name = "ThrusterPreview", Visible = false };
        AddChild(_previewRoot);
        _previewMesh = new MeshInstance3D
        {
            Mesh = _sharedPodMesh,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = new StandardMaterial3D
            {
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                AlbedoColor = new Color(1.0f, 0.45f, 0.16f, 0.55f),
                EmissionEnabled = true,
                Emission = new Color(1.0f, 0.42f, 0.12f, 1.0f),
                EmissionEnergyMultiplier = 1.2f
            }
        };
        _previewRoot.AddChild(_previewMesh);
    }

    private void UpdatePreview(Vector3 hitPos, Vector3 hitNormal)
    {
        if (_previewRoot == null || _previewMesh == null) return;
        Vector3 n = hitNormal.LengthSquared() > 1e-4f ? hitNormal.Normalized() : Vector3.Back;
        Vector3 up = MathF.Abs(n.Y) > 0.94f ? Vector3.Right : Vector3.Up;
        _previewRoot.Visible = true;
        _previewMesh.GlobalTransform = new Transform3D(Basis.LookingAt(-n, up), hitPos + n * 0.04f);
    }

    private void HidePreview()
    {
        if (_previewRoot != null) _previewRoot.Visible = false;
    }

    // =========================================================================
    // 100% Pure Voxel Rocket Thruster Pod & Multi-Layer Voxel Exhaust Flames
    // =========================================================================

    private void EnsureSharedVisuals()
    {
        if (_sharedPodMesh == null) _sharedPodMesh = BuildVoxelThrusterPodMesh();
        if (_sharedFlameCoreMesh == null) _sharedFlameCoreMesh = BuildVoxelFlameMesh(inner: true);
        if (_sharedFlameOuterMesh == null) _sharedFlameOuterMesh = BuildVoxelFlameMesh(inner: false);
        _sharedFlameCoreMat ??= new StandardMaterial3D
        {
            AlbedoColor = new Color(1.0f, 0.96f, 0.72f, 1.0f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.92f, 0.58f, 1.0f),
            EmissionEnergyMultiplier = 4.2f,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
        };
        _sharedFlameOuterMat ??= new StandardMaterial3D
        {
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(1.0f, 0.36f, 0.06f, 0.88f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.38f, 0.06f, 1.0f),
            EmissionEnergyMultiplier = 3.1f,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
        };
    }

    private static ArrayMesh BuildVoxelThrusterPodMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        Color steelDark = new(0.24f, 0.27f, 0.32f);
        Color steelMid = new(0.38f, 0.42f, 0.48f);
        Color crimson = new(0.86f, 0.18f, 0.16f);
        Color amber = new(0.96f, 0.68f, 0.16f);
        Color nozzleChar = new(0.16f, 0.17f, 0.20f);

        // +Z points OUTWARD (nozzle direction), Z=0 is flush mounting face!
        // 1. Heavy steel mounting baseplate + 4 corner voxel rivets
        AddBox(st, new Vector3(0f, 0f, 0.05f), new Vector3(0.46f, 0.46f, 0.10f), steelDark);
        AddBox(st, new Vector3(-0.18f, -0.18f, 0.10f), new Vector3(0.08f, 0.08f, 0.06f), amber);
        AddBox(st, new Vector3( 0.18f, -0.18f, 0.10f), new Vector3(0.08f, 0.08f, 0.06f), amber);
        AddBox(st, new Vector3(-0.18f,  0.18f, 0.10f), new Vector3(0.08f, 0.08f, 0.06f), amber);
        AddBox(st, new Vector3( 0.18f,  0.18f, 0.10f), new Vector3(0.08f, 0.08f, 0.06f), amber);

        // 2. Main voxel fuel cylinder + bright crimson band + twin side fuel lines
        AddBox(st, new Vector3(0f, 0f, 0.24f), new Vector3(0.36f, 0.32f, 0.30f), steelMid);
        AddBox(st, new Vector3(0f, 0f, 0.24f), new Vector3(0.32f, 0.36f, 0.30f), steelMid);
        AddBox(st, new Vector3(0f, 0f, 0.22f), new Vector3(0.39f, 0.39f, 0.12f), crimson);
        AddBox(st, new Vector3( 0.21f, 0f, 0.26f), new Vector3(0.07f, 0.07f, 0.28f), amber);
        AddBox(st, new Vector3(-0.21f, 0f, 0.26f), new Vector3(0.07f, 0.07f, 0.28f), amber);

        // 3. Pinched voxel nozzle throat -> flared stepped voxel rocket bell!
        AddBox(st, new Vector3(0f, 0f, 0.42f), new Vector3(0.24f, 0.24f, 0.09f), steelDark);
        AddBox(st, new Vector3(0f, 0f, 0.50f), new Vector3(0.32f, 0.32f, 0.09f), nozzleChar);
        AddBox(st, new Vector3(0f, 0f, 0.58f), new Vector3(0.40f, 0.36f, 0.09f), nozzleChar);
        AddBox(st, new Vector3(0f, 0f, 0.58f), new Vector3(0.36f, 0.40f, 0.09f), nozzleChar);

        st.GenerateNormals();
        ArrayMesh mesh = st.Commit();
        mesh.SurfaceSetMaterial(0, new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.48f,
            Metallic = 0.42f
        });
        return mesh;
    }

    private static ArrayMesh BuildVoxelFlameMesh(bool inner)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        if (inner)
        {
            AddBox(st, new Vector3(0f, 0f, 0.22f), new Vector3(0.20f, 0.20f, 0.44f), Colors.White);
            AddBox(st, new Vector3(0f, 0f, 0.56f), new Vector3(0.13f, 0.13f, 0.32f), Colors.White);
        }
        else
        {
            AddBox(st, new Vector3(0f, 0f, 0.32f), new Vector3(0.32f, 0.32f, 0.56f), Colors.White);
            AddBox(st, new Vector3(0f, 0f, 0.78f), new Vector3(0.22f, 0.22f, 0.46f), Colors.White);
            AddBox(st, new Vector3(0f, 0f, 1.18f), new Vector3(0.12f, 0.12f, 0.30f), Colors.White);
        }
        st.GenerateNormals();
        return st.Commit();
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
