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
            MaterialOverride = _sharedFlameCoreShaderMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        var flameOuter = new MeshInstance3D
        {
            Name = "VoxelFlameOuter",
            Mesh = _sharedFlameOuterMesh,
            MaterialOverride = _sharedFlameOuterShaderMat,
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
                if (t.HostBody is VoxelIslandBody settledHost && settledHost.IsSettledStaticFreeze)
                    settledHost.WakeFromSettledFreeze();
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

            // Realistic soft volumetric smoke trail + glowing hot micro-sparks (no blocky beige cubes!)
            t.SmokeAccum += dt;
            if (t.SmokeAccum >= 0.065f)
            {
                t.SmokeAccum = 0f;
                Vector3 exhaustTip = worldMount + worldNozzle * 1.35f;
                if (services.ElementalFire is DestructionSandbox.Elemental.ElementalFireEngine fireEng)
                {
                    var tipSys = new NumVec3(exhaustTip.X, MathF.Max(0.18f, exhaustTip.Y), exhaustTip.Z);
                    fireEng.Pyro?.InjectFireSource(
                        tipSys,
                        radius: 0.42f,
                        tempRate: 1.55f,
                        fuelRate: 0.25f,
                        smokeRate: 1.15f,
                        upwardVel: 2.2f,
                        dt: 0.065f,
                        jitterPhase: _simTime + t.PhaseSeed);
                }
            }

            t.IgniteAccum += dt;
            if (t.IgniteAccum >= 0.25f)
            {
                t.IgniteAccum = 0f;
                Vector3 jetPos = worldMount + worldNozzle * 1.55f;
                services.ElementalFire?.IgniteAt(jetPos, radius: 0.85f, heatAmount: 1.5f);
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
        t.ExhaustLight.Visible = false;

        if (isFiring)
        {
            float flicker = 0.92f + 0.14f * MathF.Sin(simTime * 54.0f + t.PhaseSeed)
                          + 0.08f * MathF.Cos(simTime * 83.0f + t.PhaseSeed * 2.1f);
            float swell = 0.95f + 0.09f * MathF.Sin(simTime * 37.0f + t.PhaseSeed * 1.4f);
            t.FlameCoreMesh.Position = new Vector3(0f, 0f, 0.56f);
            t.FlameCoreMesh.Scale = new Vector3(swell, swell, flicker * 1.12f);
            t.FlameOuterMesh.Position = new Vector3(0f, 0f, 0.54f);
            t.FlameOuterMesh.Scale = new Vector3(swell * 1.04f, swell * 1.04f, flicker * 1.24f);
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
    // Realistic Supersonic Rocket Thruster Pod & Mach-Diamond Jet Plume
    // =========================================================================

    private const string RocketJetPlumeShaderCode = @"
shader_type spatial;
render_mode unshaded, blend_add, depth_draw_never, cull_disabled, shadows_disabled;

uniform float is_core = 1.0;
uniform float intensity = 4.2;

float hash21(vec2 p) {
    p = fract(p * vec2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
}

float n2(vec2 x) {
    vec2 i = floor(x);
    vec2 f = fract(x);
    f = f * f * (3.0 - 2.0 * f);
    return mix(
        mix(hash21(i), hash21(i + vec2(1.0, 0.0)), f.x),
        mix(hash21(i + vec2(0.0, 1.0)), hash21(i + vec2(1.0, 1.0)), f.x),
        f.y);
}

void fragment() {
    // UV.y = 0.0 at nozzle throat -> 1.0 at jet tip; UV.x wraps around circumference
    float z = clamp(UV.y, 0.0, 1.0);
    float t = TIME;

    // High-speed supersonic axial jet turbulence
    float turb1 = n2(vec2(UV.x * 6.0, z * 5.0 - t * 22.0));
    float turb2 = n2(vec2(UV.x * 12.0 + 3.1, z * 10.0 - t * 36.0));
    float flow = turb1 * 0.62 + turb2 * 0.38;

    // Soft volumetric Fresnel so the jet has ZERO hard geometric edges!
    float ndv = abs(dot(normalize(NORMAL), normalize(VIEW)));
    float soft_edge = pow(clamp(ndv, 0.0, 1.0), is_core > 0.5 ? 1.15 : 1.55);

    // Smooth entry out of the bell nozzle + turbulent wispy tip fadeout
    float nozzle_in = smoothstep(0.0, 0.06, z);
    float tip_fade = 1.0 - smoothstep(is_core > 0.5 ? 0.45 : 0.35, 1.0, z + (flow - 0.5) * 0.22);

    vec3 col;
    float alpha;
    if (is_core > 0.5) {
        // Supersonic Mach shock diamonds pulsing inside an incandescent blue-white plasma jet
        float diamond_wave = pow(max(0.0, sin(z * 21.0 - t * 18.0 + 0.4)), 2.8) * (1.0 - z * 0.78);
        vec3 blue_plasma = vec3(0.42, 0.72, 1.0);
        vec3 white_hot = vec3(1.0, 0.96, 0.86);
        vec3 gold_tail = vec3(1.0, 0.58, 0.12);
        col = mix(white_hot, blue_plasma, smoothstep(0.05, 0.32, z) * 0.55);
        col = mix(col, gold_tail, smoothstep(0.45, 0.92, z));
        col += white_hot * (diamond_wave * 1.65);
        alpha = soft_edge * nozzle_in * tip_fade * (0.78 + 0.42 * diamond_wave + 0.20 * flow);
    } else {
        // Turbulent golden-orange -> crimson outer exhaust afterburner sheath
        vec3 inner_gold = vec3(1.0, 0.74, 0.22);
        vec3 mid_orange = vec3(1.0, 0.34, 0.04);
        vec3 deep_red   = vec3(0.65, 0.08, 0.01);
        col = mix(inner_gold, mid_orange, smoothstep(0.08, 0.52, z));
        col = mix(col, deep_red, smoothstep(0.55, 0.98, z));
        alpha = soft_edge * nozzle_in * tip_fade * (0.45 + 0.65 * flow);
    }

    alpha = clamp(alpha, 0.0, 1.0);
    ALBEDO = col * (intensity * (0.85 + 0.30 * flow));
    ALPHA = alpha;
}
";

    private ShaderMaterial? _sharedFlameCoreShaderMat;
    private ShaderMaterial? _sharedFlameOuterShaderMat;

    private void EnsureSharedVisuals()
    {
        if (_sharedPodMesh == null) _sharedPodMesh = BuildVoxelThrusterPodMesh();
        if (_sharedFlameCoreMesh == null) _sharedFlameCoreMesh = BuildSupersonicJetConeMesh(length: 1.42f, baseRadius: 0.135f, tipRadius: 0.025f, bulge: 0.032f);
        if (_sharedFlameOuterMesh == null) _sharedFlameOuterMesh = BuildSupersonicJetConeMesh(length: 2.15f, baseRadius: 0.185f, tipRadius: 0.065f, bulge: 0.075f);

        if (_sharedFlameCoreShaderMat == null || _sharedFlameOuterShaderMat == null)
        {
            var shader = new Shader { Code = RocketJetPlumeShaderCode };
            _sharedFlameCoreShaderMat = new ShaderMaterial { Shader = shader, RenderPriority = 7 };
            _sharedFlameCoreShaderMat.SetShaderParameter("is_core", 1.0f);
            _sharedFlameCoreShaderMat.SetShaderParameter("intensity", 4.6f);

            _sharedFlameOuterShaderMat = new ShaderMaterial { Shader = shader, RenderPriority = 6 };
            _sharedFlameOuterShaderMat.SetShaderParameter("is_core", 0.0f);
            _sharedFlameOuterShaderMat.SetShaderParameter("intensity", 2.8f);
        }
    }

    private static ArrayMesh BuildSupersonicJetConeMesh(float length, float baseRadius, float tipRadius, float bulge)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        const int segs = 16;
        const int rings = 10;

        for (int r = 0; r < rings; r++)
        {
            float v0 = r / (float)rings;
            float v1 = (r + 1) / (float)rings;
            float z0 = v0 * length;
            float z1 = v1 * length;

            // Realistic under-expanded rocket plume profile: swells right after nozzle exit, then tapers cleanly
            float rad0 = Mathf.Lerp(baseRadius, tipRadius, MathF.Pow(v0, 0.85f)) + MathF.Sin(v0 * MathF.PI) * bulge;
            float rad1 = Mathf.Lerp(baseRadius, tipRadius, MathF.Pow(v1, 0.85f)) + MathF.Sin(v1 * MathF.PI) * bulge;

            for (int s = 0; s < segs; s++)
            {
                float u0 = s / (float)segs;
                float u1 = (s + 1) / (float)segs;
                float a0 = u0 * Mathf.Tau;
                float a1 = u1 * Mathf.Tau;

                float c0 = MathF.Cos(a0), sn0 = MathF.Sin(a0);
                float c1 = MathF.Cos(a1), sn1 = MathF.Sin(a1);

                Vector3 p00 = new(c0 * rad0, sn0 * rad0, z0);
                Vector3 p10 = new(c1 * rad0, sn1 * rad0, z0);
                Vector3 p01 = new(c0 * rad1, sn0 * rad1, z1);
                Vector3 p11 = new(c1 * rad1, sn1 * rad1, z1);

                Vector3 n0 = new Vector3(c0, sn0, 0.15f).Normalized();
                Vector3 n1 = new Vector3(c1, sn1, 0.15f).Normalized();

                st.SetNormal(n0); st.SetUV(new Vector2(u0, v0)); st.AddVertex(p00);
                st.SetNormal(n1); st.SetUV(new Vector2(u1, v1)); st.AddVertex(p11);
                st.SetNormal(n1); st.SetUV(new Vector2(u1, v0)); st.AddVertex(p10);

                st.SetNormal(n0); st.SetUV(new Vector2(u0, v0)); st.AddVertex(p00);
                st.SetNormal(n0); st.SetUV(new Vector2(u0, v1)); st.AddVertex(p01);
                st.SetNormal(n1); st.SetUV(new Vector2(u1, v1)); st.AddVertex(p11);
            }
        }

        return st.Commit();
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
