using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool [M] Guided Missile / Carpet Airstrike (hotkey M):
/// - Left-click: launches a high-altitude tactical cruise missile that steers LIVE toward your cursor
///   via proportional navigation, leaving a billowing glowing exhaust &amp; smoke contrail before smashing
///   into buildings or vehicles with an 880 kPa / 3.35m high-explosive blast!
/// - Right-click: calls in a 3-missile staggered Carpet Airstrike salvo across the target corridor!
/// </summary>
public partial class GuidedMissileTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.GuidedMissile;

    private const int TrailPoolSize = 220;

    private sealed class ActiveMissile
    {
        public Vector3 Pos;
        public Vector3 Vel;
        public Vector3 FixedTarget;
        public bool FollowLiveCursor;
        public bool IsAirstrikeWarhead;
        public float AgeSec;
        public float LaunchDelaySec;
        public bool Launched;
        public Node3D VisualRoot = null!;
        public OmniLight3D ThrusterLight = null!;
    }

    private struct TrailPuff
    {
        public bool Active;
        public Vector3 Pos;
        public Vector3 Vel;
        public float Age;
        public float Lifetime;
        public float StartSize;
        public bool IsFlame;
    }

    private GizmoCanvas _gizmo = null!;
    private MultiMeshInstance3D _trailInst = null!;
    private MultiMesh _trailMultiMesh = null!;
    private readonly TrailPuff[] _trails = new TrailPuff[TrailPoolSize];
    private int _trailCursor;
    private readonly List<ActiveMissile> _missiles = new(8);
    private readonly Random _rng = new(7731);

    private bool _isActive;
    private Vector3 _liveCursorTarget;
    private bool _hasLiveCursorTarget;
    private bool _scriptedOverride;
    private float _animTime;

    public bool IsScriptedOverride => _scriptedOverride || _missiles.Count > 0;
    public int ActiveMissileCount => _missiles.Count;

    public override void _Ready()
    {
        Name = "GuidedMissileTool";
        _gizmo = new GizmoCanvas("GuidedMissileGizmo");
        AddChild(_gizmo.Instance);

        var puffMesh = new SphereMesh { Radius = 0.22f, Height = 0.44f, RadialSegments = 10, Rings = 6 };
        var puffMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };
        _trailMultiMesh = new MultiMesh();
        _trailMultiMesh.TransformFormat = MultiMesh.TransformFormatEnum.Transform3D;
        _trailMultiMesh.UseColors = true;
        _trailMultiMesh.Mesh = puffMesh;
        _trailMultiMesh.InstanceCount = TrailPoolSize;
        _trailMultiMesh.VisibleInstanceCount = 0;
        _trailInst = new MultiMeshInstance3D
        {
            Name = "GuidedMissileTrail",
            Multimesh = _trailMultiMesh,
            MaterialOverride = puffMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        AddChild(_trailInst);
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
        _scriptedOverride = false;
        _gizmo.Clear();
        ClearAllMissiles();
    }

    public void ClearAllMissiles()
    {
        for (int i = 0; i < _missiles.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_missiles[i].VisualRoot)) _missiles[i].VisualRoot.QueueFree();
        }
        _missiles.Clear();
        for (int i = 0; i < TrailPoolSize; i++) _trails[i].Active = false;
        if (_trailMultiMesh != null) _trailMultiMesh.VisibleInstanceCount = 0;
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (@event is InputEventMouseButton mb && mb.Pressed && !pointerOverUi)
        {
            if (TryResolveTarget(camera, mb.Position, out Vector3 targetPos))
            {
                _liveCursorTarget = targetPos;
                _hasLiveCursorTarget = true;

                if (mb.ButtonIndex == MouseButton.Left)
                {
                    Vector3 camBack = camera.GlobalBasis.Z;
                    camBack.Y = 0f;
                    camBack = camBack.LengthSquared() > 1e-4f ? camBack.Normalized() : Vector3.Back;
                    SpawnMissile(targetPos, camBack, followCursor: true, delaySec: 0f);
                    GetViewport().SetInputAsHandled();
                }
                else if (mb.ButtonIndex == MouseButton.Right)
                {
                    Vector3 runDir = camera.GlobalBasis.X;
                    runDir.Y = 0f;
                    runDir = runDir.LengthSquared() > 1e-4f ? runDir.Normalized() : Vector3.Right;
                    LaunchCarpetAirstrike(targetPos, runDir);
                    GetViewport().SetInputAsHandled();
                }
            }
        }
    }

    public void LaunchGuidedMissile(Vector3 targetPos, Vector3? approachBackDir = null, bool followLiveTarget = false)
    {
        _scriptedOverride = true;
        _liveCursorTarget = targetPos;
        _hasLiveCursorTarget = true;
        Vector3 backDir = approachBackDir ?? new Vector3(-0.75f, 0f, 0.65f);
        SpawnMissile(targetPos, backDir.Normalized(), followCursor: followLiveTarget, delaySec: 0f);
    }

    public void UpdateScriptedTarget(Vector3 targetPos)
    {
        _liveCursorTarget = targetPos;
        _hasLiveCursorTarget = true;
    }

    public void LaunchCarpetAirstrike(Vector3 centerPos, Vector3 runDirection)
    {
        _scriptedOverride = true;
        NumVec3[] targets = SuperWeaponMath.ComputeAirstrikeSalvoTargets(
            new NumVec3(centerPos.X, centerPos.Y, centerPos.Z),
            new NumVec3(runDirection.X, 0f, runDirection.Z));

        Vector3 approachBack = new Vector3(-runDirection.X, 0f, -runDirection.Z);
        if (approachBack.LengthSquared() < 1e-4f) approachBack = Vector3.Left;
        approachBack = approachBack.Normalized();

        for (int i = 0; i < targets.Length; i++)
        {
            Vector3 t = new Vector3(targets[i].X, targets[i].Y, targets[i].Z);
            SpawnMissile(t, approachBack, followCursor: false, delaySec: i * 0.24f, isAirstrikeWarhead: true);
        }

        SandboxServices.Instance?.NotifyStatusToast("Heavy Carpet Airstrike (4× Power): 3 bunker-buster missiles inbound!");
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;
        _gizmo.Clear();

        if (!pointerOverUi && !(SandboxServices.Instance?.SuppressToolHoverPreviews ?? false))
        {
            Vector2 mouse = GetViewport().GetMousePosition();
            if (TryResolveTarget(camera, mouse, out Vector3 hoverPos))
            {
                _liveCursorTarget = hoverPos;
                _hasLiveCursorTarget = true;

                float pulse = 0.85f + 0.15f * MathF.Sin(_animTime * 9.0f);
                var amber = new Color(1.0f, 0.45f, 0.16f, 0.90f);
                _gizmo.AddRing(hoverPos, Vector3.Up, SuperWeaponMath.MissileBlastRadiusMeters * 0.55f * pulse, 28, amber, 0.10f);
                _gizmo.AddRing(hoverPos, Vector3.Up, SuperWeaponMath.MissileBlastRadiusMeters, 32, new Color(1.0f, 0.36f, 0.12f, 0.42f), 0.08f);
            }
        }
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi)
    {
    }

    /// <summary>Called every frame by ToolController so in-flight missiles complete steering &amp; impact cleanly.</summary>
    public void TickActiveMissiles(float dt)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        _animTime += dt;

        for (int i = _missiles.Count - 1; i >= 0; i--)
        {
            ActiveMissile m = _missiles[i];
            if (!m.Launched)
            {
                m.LaunchDelaySec -= dt;
                if (m.LaunchDelaySec > 0f)
                {
                    // Draw incoming target lock ring on the ground
                    float lockR = m.IsAirstrikeWarhead ? 2.4f : 1.45f;
                    _gizmo.AddRing(m.FixedTarget, Vector3.Up, lockR, 26, new Color(1.0f, 0.24f, 0.10f, 0.78f), 0.12f);
                    continue;
                }
                m.Launched = true;
                m.VisualRoot.Visible = true;
                SandboxServices.Instance?.Audio?.PlayUiClick(m.IsAirstrikeWarhead ? 0.62f : 0.75f);
            }

            m.AgeSec += dt;
            Vector3 target = (m.FollowLiveCursor && _hasLiveCursorTarget) ? _liveCursorTarget : m.FixedTarget;

            // Draw pulsing target lock ring on the target point
            float activeR = m.IsAirstrikeWarhead ? 2.1f : 1.15f;
            _gizmo.AddRing(target, Vector3.Up, activeR + 0.22f * MathF.Sin(_animTime * 14f), 24, new Color(1.0f, 0.28f, 0.10f, 0.88f), 0.14f);

            NumVec3 newVel = SuperWeaponMath.SteerMissileVelocity(
                new NumVec3(m.Pos.X, m.Pos.Y, m.Pos.Z),
                new NumVec3(m.Vel.X, m.Vel.Y, m.Vel.Z),
                new NumVec3(target.X, target.Y, target.Z),
                dt);

            m.Vel = new Vector3(newVel.X, newVel.Y, newVel.Z);
            Vector3 nextPos = m.Pos + m.Vel * dt;

            // Orient 3D cruise missile fuselage cleanly along velocity vector
            Vector3 forward = m.Vel.LengthSquared() > 1e-4f ? m.Vel.Normalized() : Vector3.Down;
            Vector3 upRef = MathF.Abs(forward.Y) > 0.94f ? Vector3.Right : Vector3.Up;
            Basis b = Basis.LookingAt(forward, upRef);
            if (m.IsAirstrikeWarhead)
                b = b.Scaled(Vector3.One * 1.42f);
            m.VisualRoot.GlobalTransform = new Transform3D(b, nextPos);

            // Emit glowing thruster flame + dense white-gray smoke contrail
            Vector3 tailPos = nextPos - forward * (m.IsAirstrikeWarhead ? 1.32f : 0.95f);
            SpawnTrailPuff(tailPos, -forward * 2.4f, isFlame: true, scaleMult: m.IsAirstrikeWarhead ? 1.45f : 1.0f);
            SpawnTrailPuff(tailPos - forward * 0.38f, new Vector3(RandRange(-0.7f, 0.7f), RandRange(0.2f, 1.1f), RandRange(-0.7f, 0.7f)), isFlame: false, scaleMult: m.IsAirstrikeWarhead ? 1.35f : 1.0f);

            // Impact check against voxel world, ground plane, or proximity to locked target
            bool hit = nextPos.Y <= 0.25f || nextPos.DistanceTo(target) <= 0.75f || m.AgeSec >= 5.0f;
            if (!hit && SandboxServices.Instance?.Structural is IVoxelSandboxEngine ve)
            {
                // Sub-step check along fast segment so the missile never tunnels through a 0.25m wall
                Vector3 mid = m.Pos.Lerp(nextPos, 0.5f);
                if (ve.IsStaticVoxelSolidAt(mid) || ve.IsStaticVoxelSolidAt(nextPos))
                    hit = true;
            }

            m.Pos = nextPos;

            if (hit)
            {
                DetonateMissile(new Vector3(m.Pos.X, MathF.Max(0.25f, m.Pos.Y), m.Pos.Z), m.IsAirstrikeWarhead);
                if (GodotObject.IsInstanceValid(m.VisualRoot)) m.VisualRoot.QueueFree();
                _missiles.RemoveAt(i);
            }
        }

        if (_missiles.Count == 0)
            _scriptedOverride = false;

        UpdateTrails(dt);
    }

    private void SpawnMissile(Vector3 targetPos, Vector3 approachBackDir, bool followCursor, float delaySec, bool isAirstrikeWarhead = false)
    {
        Vector3 back = new Vector3(approachBackDir.X, 0f, approachBackDir.Z);
        back = back.LengthSquared() > 1e-4f ? back.Normalized() : Vector3.Back;

        Vector3 spawnPos = targetPos + back * SuperWeaponMath.MissileLaunchBackOffsetMeters + Vector3.Up * SuperWeaponMath.MissileLaunchHeightMeters;
        // Start with a slightly lofted arc velocity so the missile visibly curves down onto the target!
        Vector3 initialDir = ((targetPos - spawnPos).Normalized() + Vector3.Up * 0.28f).Normalized();

        Node3D root = BuildMissileVisualMesh(isAirstrikeWarhead);
        root.Position = spawnPos;
        root.Visible = delaySec <= 0f;
        AddChild(root);

        var thrusterLight = new OmniLight3D
        {
            LightColor = isAirstrikeWarhead ? new Color(1.0f, 0.45f, 0.10f) : new Color(1.0f, 0.55f, 0.16f),
            OmniRange = isAirstrikeWarhead ? 12.0f : 8.0f,
            LightEnergy = isAirstrikeWarhead ? 7.0f : 4.5f,
            ShadowEnabled = false,
            Position = new Vector3(0f, 0f, 0.95f)
        };
        root.AddChild(thrusterLight);

        _missiles.Add(new ActiveMissile
        {
            Pos = spawnPos,
            Vel = initialDir * SuperWeaponMath.MissileSpeedMps,
            FixedTarget = targetPos,
            FollowLiveCursor = followCursor,
            IsAirstrikeWarhead = isAirstrikeWarhead,
            AgeSec = 0f,
            LaunchDelaySec = delaySec,
            Launched = delaySec <= 0f,
            VisualRoot = root,
            ThrusterLight = thrusterLight
        });

        if (delaySec <= 0f)
            SandboxServices.Instance?.Audio?.PlayUiClick(isAirstrikeWarhead ? 0.62f : 0.75f);
    }

    private static Node3D BuildMissileVisualMesh(bool isHeavyAirstrike)
    {
        var root = new Node3D { Name = isHeavyAirstrike ? "HeavyAirstrikeMissile" : "TacticalCruiseMissile" };

        // Olive-slate (or gunmetal-crimson for heavy airstrike) cylindrical missile fuselage
        var bodyMesh = new CylinderMesh { TopRadius = 0.16f, BottomRadius = 0.16f, Height = 1.45f, RadialSegments = 12 };
        var bodyMat = new StandardMaterial3D
        {
            AlbedoColor = isHeavyAirstrike ? new Color(0.18f, 0.20f, 0.24f) : new Color(0.24f, 0.27f, 0.30f),
            Metallic = 0.70f,
            Roughness = 0.32f
        };
        var body = new MeshInstance3D
        {
            Mesh = bodyMesh,
            MaterialOverride = bodyMat,
            RotationDegrees = new Vector3(90f, 0f, 0f)
        };
        root.AddChild(body);

        // Bright red-orange (or glowing crimson-gold for 4x airstrike) warhead nosecone
        var noseMesh = new CylinderMesh { TopRadius = 0.02f, BottomRadius = 0.16f, Height = 0.48f, RadialSegments = 12 };
        var noseMat = new StandardMaterial3D
        {
            AlbedoColor = isHeavyAirstrike ? new Color(1.0f, 0.30f, 0.08f) : new Color(0.92f, 0.20f, 0.12f),
            Metallic = 0.35f,
            Roughness = 0.28f,
            EmissionEnabled = isHeavyAirstrike,
            Emission = new Color(1.0f, 0.34f, 0.08f),
            EmissionEnergyMultiplier = 1.4f
        };
        var nose = new MeshInstance3D
        {
            Mesh = noseMesh,
            MaterialOverride = noseMat,
            Position = new Vector3(0f, 0f, -0.95f),
            RotationDegrees = new Vector3(-90f, 0f, 0f)
        };
        root.AddChild(nose);

        // 4 swept cruciform tail fins
        var finMesh = new BoxMesh { Size = new Vector3(0.72f, 0.038f, 0.36f) };
        var finMat = new StandardMaterial3D { AlbedoColor = isHeavyAirstrike ? new Color(1.0f, 0.76f, 0.22f) : new Color(0.86f, 0.88f, 0.90f), Metallic = 0.55f, Roughness = 0.38f };
        var finH = new MeshInstance3D { Mesh = finMesh, MaterialOverride = finMat, Position = new Vector3(0f, 0f, 0.52f) };
        var finV = new MeshInstance3D { Mesh = finMesh, MaterialOverride = finMat, Position = new Vector3(0f, 0f, 0.52f), RotationDegrees = new Vector3(0f, 0f, 90f) };
        root.AddChild(finH);
        root.AddChild(finV);

        // Glowing hot amber rocket exhaust flare
        var flareMesh = new SphereMesh { Radius = 0.24f, Height = 0.60f, RadialSegments = 10, Rings = 6 };
        var flareMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(1.0f, 0.84f, 0.38f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.62f, 0.14f),
            EmissionEnergyMultiplier = isHeavyAirstrike ? 6.0f : 4.5f
        };
        var flare = new MeshInstance3D { Mesh = flareMesh, MaterialOverride = flareMat, Position = new Vector3(0f, 0f, 0.88f) };
        root.AddChild(flare);

        return root;
    }

    private void DetonateMissile(Vector3 pos, bool isAirstrikeWarhead)
    {
        float blastRadius = isAirstrikeWarhead ? SuperWeaponMath.AirstrikeBlastRadiusMeters : SuperWeaponMath.MissileBlastRadiusMeters;
        float blastPressure = isAirstrikeWarhead ? SuperWeaponMath.AirstrikeBlastPressureKpa : SuperWeaponMath.MissileBlastPressureKpa;
        float blastImpulse = isAirstrikeWarhead ? SuperWeaponMath.AirstrikeBlastImpulse : SuperWeaponMath.MissileBlastImpulse;

        var blast = new BlastEvent(
            new NumVec3(pos.X, pos.Y, pos.Z),
            blastRadius,
            Impulse: blastImpulse,
            StructuralDamage: blastPressure,
            FireSplashRadius: blastRadius * 1.05f);

        SandboxServices.Instance?.Structural?.ApplyBlast(blast);
        SandboxServices.Instance?.Props?.ApplyBlastToProps(blast);
        SandboxServices.Instance?.FluidWater?.ApplyBlastImpulse(blast);
        ToolController.Instance?.C4?.ApplyExternalForce(pos, blastRadius * 1.55f, isAirstrikeWarhead ? 1200f : 420f);

        SandboxServices.Instance?.ElementalFire?.SpawnExplosionBoom(pos, blastRadius * (isAirstrikeWarhead ? 1.55f : 1.35f), blastImpulse);
        SandboxServices.Instance?.ElementalFire?.InjectExplosionVolume(
            pos,
            blastRadius * 1.25f,
            isAirstrikeWarhead ? 2.45f : 1.85f,
            isAirstrikeWarhead ? 2.10f : 1.55f,
            isAirstrikeWarhead ? 22.0f : 14.0f);
        SandboxServices.Instance?.ElementalFire?.SpawnGroundScorch(new Vector3(pos.X, 0f, pos.Z), blastRadius * 1.20f);

        SandboxServices.Instance?.Audio?.PlayBlast(pos, blastRadius * 2.1f);
        SandboxServices.Instance?.Camera?.AddTrauma(isAirstrikeWarhead ? 0.85f : 0.55f);
        SandboxServices.Instance?.Camera?.TriggerHitstop(isAirstrikeWarhead ? 0.042f : 0.028f);
    }

    private void SpawnTrailPuff(Vector3 pos, Vector3 vel, bool isFlame, float scaleMult = 1.0f)
    {
        ref TrailPuff p = ref _trails[_trailCursor];
        _trailCursor = (_trailCursor + 1) % TrailPoolSize;
        p.Active = true;
        p.Pos = pos;
        p.Vel = vel;
        p.Age = 0f;
        p.Lifetime = isFlame ? RandRange(0.10f, 0.22f) : RandRange(0.55f, 1.15f);
        p.StartSize = (isFlame ? RandRange(0.55f, 0.90f) : RandRange(0.75f, 1.25f)) * scaleMult;
        p.IsFlame = isFlame;
    }

    private void UpdateTrails(float dt)
    {
        int visible = 0;
        for (int i = 0; i < TrailPoolSize; i++)
        {
            ref TrailPuff p = ref _trails[i];
            if (!p.Active) continue;
            p.Age += dt;
            if (p.Age >= p.Lifetime)
            {
                p.Active = false;
                continue;
            }
            p.Pos += p.Vel * dt;
            float u = p.Age / p.Lifetime;
            float fade = 1.0f - u;
            float scale = p.IsFlame
                ? p.StartSize * (0.4f + 0.8f * fade)
                : p.StartSize * (0.85f + 1.55f * u);
            _trailMultiMesh.SetInstanceTransform(visible, new Transform3D(Basis.Identity.Scaled(Vector3.One * scale), p.Pos));
            Color col = p.IsFlame
                ? new Color(1.0f, 0.65f + 0.30f * fade, 0.20f, fade * 0.95f)
                : new Color(0.84f, 0.86f, 0.88f, fade * 0.52f);
            _trailMultiMesh.SetInstanceColor(visible, col);
            visible++;
        }
        _trailMultiMesh.VisibleInstanceCount = visible;
    }

    private bool TryResolveTarget(Camera3D camera, Vector2 screenPos, out Vector3 worldPos)
    {
        return ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out worldPos, out _, out _);
    }

    private float RandRange(float min, float max) => min + (float)_rng.NextDouble() * (max - min);
}
