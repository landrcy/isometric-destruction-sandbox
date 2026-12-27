using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool 1: Slingshot Click-and-Drag Demolition Cannon.
/// Click anywhere to anchor shot origin, drag back to aim angle & velocity with a crisp
/// dotted 3D ballistic preview arc (ImmediateMesh) + surface-aligned landing ring,
/// and release to fire heavy iron shells using Jolt ContinuousCd = true (Cast motion CCD).
/// </summary>
public partial class CannonTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Cannon;

    private GizmoCanvas _gizmo = null!;
    private Node3D _shellsContainer = null!;
    private bool _isActive;
    private bool _isDragging;

    private Vector3 _anchorSurfacePos;
    private Vector3 _anchorOriginPos;
    private Vector3 _dragWorldPos;
    private Vector3 _launchVelocity;
    private bool _hasValidAim;

    private const float GravityMag = 9.8f;

    public override void _Ready()
    {
        Name = "CannonTool";
        _gizmo = new GizmoCanvas("CannonTrajectoryGizmo");
        AddChild(_gizmo.Instance);

        _shellsContainer = new Node3D { Name = "ActiveCannonShells" };
        AddChild(_shellsContainer);
    }

    public void OnActivated()
    {
        _isActive = true;
        _isDragging = false;
        _gizmo.Clear();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _isDragging = false;
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _isDragging = false;
        _gizmo.Clear();
        foreach (Node child in _shellsContainer.GetChildren())
            child.QueueFree();
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Right && mb.Pressed && _isDragging)
            {
                // Right-click cancels slingshot shot cleanly
                _isDragging = false;
                _gizmo.Clear();
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed)
                {
                    if (pointerOverUi) return;
                    if (ToolRaycastUtil.TryAimWorldPoint(camera, mb.Position, PhysicsLayers.SolidWorld, out Vector3 hitPos, out _, out _))
                    {
                        _anchorSurfacePos = hitPos;
                        _anchorOriginPos = hitPos + Vector3.Up * 0.95f;
                        _dragWorldPos = _anchorOriginPos;
                        _isDragging = true;
                        _hasValidAim = false;
                    }
                }
                else if (_isDragging)
                {
                    // Release fires cannon even if cursor slid over UI; quick click without dragback directly smashes targeted shard/rubble
                    UpdateSlingshotAim(camera, mb.Position);
                    if (_hasValidAim)
                    {
                        FireVolley();
                    }
                    else if (!pointerOverUi)
                    {
                        var cfg = SandboxServices.Instance?.Catalog?.Tools?.Cannon ?? new CannonConfig();
                        bool smashed = ToolController.Instance?.TrySmashDebrisAtCursor(
                            camera,
                            mb.Position,
                            damage: MathF.Max(75f, cfg.StructuralDamage * 0.55f),
                            impulseForce: MathF.Max(35f, cfg.BlastImpulse * 0.22f),
                            splashRadius: 1.45f
                        ) ?? false;
                        if (smashed)
                            PropPhysicsUtil.SpawnBlastFlashVfx(_shellsContainer, _anchorSurfacePos, 1.4f, new Color(1.0f, 0.72f, 0.30f));
                    }

                    _isDragging = false;
                    _gizmo.Clear();
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        Vector2 mousePos = GetViewport().GetMousePosition();

        if (_isDragging)
        {
            UpdateSlingshotAim(camera, mousePos);
            DrawSlingshotAndTrajectory(camera.GetWorld3D());
            return;
        }

        if (pointerOverUi)
        {
            _gizmo.Clear();
            return;
        }

        // Hover reticle showing clean slingshot anchor point
        if (ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 pos, out Vector3 norm, out _))
        {
            Color col = new Color(0.18f, 0.80f, 0.96f, 0.82f);
            _gizmo.AddRing(pos, norm, 0.65f, 24, col);
            _gizmo.AddCrosshair(pos, norm, 0.42f, col);
            _gizmo.Commit();
        }
        else
        {
            _gizmo.Clear();
        }
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    private void UpdateSlingshotAim(Camera3D camera, Vector2 mousePos)
    {
        if (!ToolRaycastUtil.TryProjectToHorizontalPlane(camera, mousePos, _anchorOriginPos.Y, out Vector3 dragPt))
            return;

        _dragWorldPos = dragPt;
        Vector3 pull = _anchorOriginPos - _dragWorldPos;
        pull.Y = 0f;
        float pullDist = pull.Length();

        var cfg = SandboxServices.Instance?.Catalog?.Tools?.Cannon ?? new CannonConfig();

        if (pullDist < 0.25f)
        {
            _hasValidAim = false;
            return;
        }

        Vector3 horizDir = pull / pullDist;
        float norm = Math.Clamp((pullDist - 0.25f) / 11.5f, 0f, 1f);
        float speed = Mathf.Lerp(cfg.MinSpeed, cfg.MaxSpeed, norm);
        float pitchRad = Mathf.DegToRad(Mathf.Lerp(14.0f, 30.0f, norm));

        _launchVelocity = horizDir * (speed * MathF.Cos(pitchRad)) + Vector3.Up * (speed * MathF.Sin(pitchRad));
        _hasValidAim = true;
    }

    private void DrawSlingshotAndTrajectory(World3D? world)
    {
        Color anchorCol = new Color(0.98f, 0.72f, 0.22f, 0.92f);
        Color pullbackCol = new Color(1.0f, 0.45f, 0.16f, 0.78f);

        // Anchor origin post + base ring
        _gizmo.AddRing(_anchorSurfacePos, Vector3.Up, 0.52f, 20, anchorCol);
        _gizmo.AddLine(_anchorSurfacePos, _anchorOriginPos, anchorCol);
        _gizmo.AddCrosshair(_anchorOriginPos, Vector3.Up, 0.35f, anchorCol, 0f);

        // Pullback slingshot tension line
        _gizmo.AddDashedLine(_anchorOriginPos, _dragWorldPos, 0.35f, 0.22f, pullbackCol);
        _gizmo.AddRing(_dragWorldPos, Vector3.Up, 0.28f, 14, pullbackCol, 0f);

        if (!_hasValidAim)
        {
            _gizmo.Commit();
            return;
        }

        // Simulate crisp dotted 3D ballistic parabola + raycast landing prediction
        Vector3 prev = _anchorOriginPos;
        Vector3 landPos = _anchorOriginPos;
        Vector3 landNormal = Vector3.Up;
        bool landed = false;

        const float stepDt = 0.055f;
        const int maxSteps = 76;

        for (int i = 1; i <= maxSteps; i++)
        {
            float t = i * stepDt;
            Vector3 next = _anchorOriginPos + _launchVelocity * t + new Vector3(0f, -0.5f * GravityMag * t * t, 0f);
            float frac = i / (float)maxSteps;

            if (ToolRaycastUtil.TrySegmentRaycast(world, prev, next, PhysicsLayers.SolidWorld, out RaycastHit hit))
            {
                landPos = hit.Position;
                landNormal = hit.Normal;
                landed = true;

                Color hitSegCol = new Color(1.0f, 0.56f, 0.18f, 0.95f);
                _gizmo.AddLine(prev, landPos, hitSegCol);
                break;
            }

            // Crisp dotted arc (every even step draws a luminous dash + tiny perpendicular bead)
            if ((i & 1) == 1)
            {
                Color dotCol = new Color(
                    Mathf.Lerp(0.98f, 1.0f, frac),
                    Mathf.Lerp(0.96f, 0.52f, frac),
                    Mathf.Lerp(0.88f, 0.18f, frac),
                    Mathf.Lerp(0.95f, 0.42f, frac)
                );
                _gizmo.AddLine(prev, next, dotCol);
            }

            prev = next;
            if (next.Y < -25.0f)
                break;
        }

        if (landed)
        {
            var cfg = SandboxServices.Instance?.Catalog?.Tools?.Cannon ?? new CannonConfig();
            Color outerRing = new Color(1.0f, 0.36f, 0.16f, 0.92f);
            Color innerRing = new Color(1.0f, 0.86f, 0.42f, 0.95f);

            // Surface-aligned landing reticle & blast radius preview ring
            _gizmo.AddRing(landPos, landNormal, 0.65f, 24, innerRing, 0.06f);
            _gizmo.AddCrosshair(landPos, landNormal, 0.55f, innerRing, 0.06f);
            if (cfg.BlastRadius > 0.5f)
                _gizmo.AddRing(landPos, landNormal, cfg.BlastRadius * 0.55f, 32, outerRing, 0.05f);
        }

        _gizmo.Commit();
    }

    private void FireVolley()
    {
        var cfg = SandboxServices.Instance?.Catalog?.Tools?.Cannon ?? new CannonConfig();
        int count = Math.Clamp(cfg.ClusterCount, 1, 9);

        Vector3 forward = _launchVelocity.Normalized();
        float baseSpeed = _launchVelocity.Length();
        Basis aimBasis = ToolRaycastUtil.BuildBasisFromUpNormal(Vector3.Up);
        Vector3 right = forward.Cross(Vector3.Up).Normalized();
        if (right.LengthSquared() < 0.01f) right = aimBasis.X;
        Vector3 up = right.Cross(forward).Normalized();

        for (int i = 0; i < count; i++)
        {
            Vector3 shotVel = _launchVelocity;
            Vector3 spawnPos = _anchorOriginPos;

            if (count > 1)
            {
                float offsetIdx = i - (count - 1) * 0.5f;
                float yawSpread = Mathf.DegToRad(offsetIdx * 3.4f);
                float pitchSpread = Mathf.DegToRad(((i % 2 == 0) ? 1f : -1f) * 1.4f);
                Vector3 dir = (forward + right * MathF.Sin(yawSpread) + up * MathF.Sin(pitchSpread)).Normalized();
                shotVel = dir * (baseSpeed * (0.96f + 0.04f * (i % 3)));
                spawnPos += right * (offsetIdx * (cfg.CaliberRadius * 2.2f));
            }

            var shell = new CannonShellBody();
            _shellsContainer.AddChild(shell);
            shell.Launch(spawnPos, shotVel, cfg);
        }

        // Crisp firing feedback
        var services = SandboxServices.Instance;
        services?.Camera?.AddTrauma(0.14f);
        services?.Audio?.PlayImpact(new ImpactAudioEvent("steel", PropPhysicsUtil.ToSys(_anchorOriginPos), 95f, false));
        services?.Audio?.PlayBlast(_anchorOriginPos, 2.2f);
    }
}

/// <summary>
/// Heavy forged iron cannon shell using Jolt ContinuousCd = true (Cast motion CCD)
/// so high-velocity shots never tunnel through thin architectural walls.
/// </summary>
public partial class CannonShellBody : RigidBody3D
{
    private int _bodyId;
    private float _blastRadius;
    private float _blastImpulse;
    private float _structuralDamage;
    private float _caliberRadius;
    private float _age;
    private bool _detonated;
    private bool _registeredRewind;

    private bool _hasImpact;
    private Vector3 _impactPos;
    private Vector3 _impactNormal;
    private GodotObject? _impactCollider;
    private Vector3 _prevVelocity;

    public void Launch(Vector3 origin, Vector3 initialVelocity, CannonConfig cfg)
    {
        _bodyId = PropPhysicsUtil.AllocateToolBodyId();
        _blastRadius = cfg.BlastRadius;
        _blastImpulse = cfg.BlastImpulse;
        _structuralDamage = cfg.StructuralDamage;
        _caliberRadius = Math.Clamp(cfg.CaliberRadius, 0.14f, 0.85f);

        Name = $"CannonShell_{_bodyId}";
        CollisionLayer = PhysicsLayers.ToolProjectile;
        CollisionMask = PhysicsLayers.PropCollideMask;
        Mass = MathF.Max(5f, cfg.ProjectileMass);

        // CRITICAL JOLT SETTING: Continuous Collision Detection (Cast motion) prevents wall tunneling!
        ContinuousCd = true;
        ContactMonitor = true;
        MaxContactsReported = 6;
        LinearDamp = 0.01f;

        var shape = new SphereShape3D { Radius = _caliberRadius };
        AddChild(new CollisionShape3D { Shape = shape });

        var ironMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.16f, 0.18f, 0.21f),
            Roughness = 0.30f,
            Metallic = 0.86f,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.42f, 0.10f),
            EmissionEnergyMultiplier = 0.35f
        };
        AddChild(new MeshInstance3D
        {
            Mesh = new SphereMesh
            {
                Radius = _caliberRadius,
                Height = _caliberRadius * 2.0f,
                RadialSegments = 14,
                Rings = 8
            },
            MaterialOverride = ironMat
        });

        // Crisp smoke & ember ballistic flight tracer
        var trailMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.65f, 0.28f),
            EmissionEnergyMultiplier = 1.8f
        };
        var grad = new Gradient();
        grad.AddPoint(0.0f, new Color(1.0f, 0.82f, 0.45f, 0.9f));
        grad.AddPoint(0.45f, new Color(0.62f, 0.60f, 0.58f, 0.55f));
        grad.AddPoint(1.0f, new Color(0.45f, 0.45f, 0.48f, 0.0f));

        AddChild(new CpuParticles3D
        {
            Amount = 26,
            Lifetime = 0.32f,
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Sphere,
            EmissionSphereRadius = _caliberRadius * 0.4f,
            Gravity = new Vector3(0f, 1.4f, 0f),
            InitialVelocityMin = 0.4f,
            InitialVelocityMax = 1.4f,
            ScaleAmountMin = 0.09f,
            ScaleAmountMax = 0.18f,
            ColorRamp = grad,
            Mesh = new SphereMesh { Radius = 0.35f, Height = 0.7f, RadialSegments = 6, Rings = 4, Material = trailMat }
        });

        GlobalPosition = origin;
        LinearVelocity = initialVelocity;
        _prevVelocity = initialVelocity;

        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind != null)
        {
            rewind.RegisterTrackedBody(_bodyId, this, "tool:cannon_shell");
            _registeredRewind = true;
        }
    }

    public override void _ExitTree()
    {
        if (_registeredRewind)
        {
            SandboxServices.Instance?.TimeRewind?.UnregisterTrackedBody(_bodyId);
            _registeredRewind = false;
        }
    }

    public override void _IntegrateForces(PhysicsDirectBodyState3D state)
    {
        if (_detonated || _age < 0.025f) return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false) return;

        int contacts = state.GetContactCount();
        if (contacts > 0)
        {
            _impactPos = state.GetContactColliderPosition(0);
            _impactNormal = state.GetContactLocalNormal(0);
            _impactCollider = state.GetContactColliderObject(0);
            _hasImpact = true;
        }

        _prevVelocity = state.LinearVelocity;
    }

    public override void _PhysicsProcess(double delta)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        _age += (float)delta;

        if (_hasImpact && !_detonated)
        {
            _hasImpact = false;
            DetonateOnImpact();
            return;
        }

        if (_age > 10.0f || GlobalPosition.Y < -50.0f)
        {
            QueueFree();
        }
    }

    private void DetonateOnImpact()
    {
        _detonated = true;
        var services = SandboxServices.Instance;
        Vector3 hitPos = _impactPos;
        Vector3 hitNormal = _impactNormal;
        Vector3 impactDir = _prevVelocity.LengthSquared() > 0.1f ? _prevVelocity.Normalized() : -hitNormal;

        // Direct shatter strike on hit static structural node, debris shard, or interactive prop
        if (services?.Structural != null && PropPhysicsUtil.HasPhysicsLayer(_impactCollider, PhysicsLayers.StaticStructure))
        {
            int nodeId = PropPhysicsUtil.TryResolveStructuralNodeId(_impactCollider, hitPos, hitNormal);
            if (nodeId >= 0)
            {
                services.Structural.ApplyDamage(
                    nodeId,
                    _structuralDamage,
                    hitPos,
                    impactDir * (_blastImpulse * 0.9f)
                );
            }
        }
        else if (services?.Structural != null && _impactCollider is Node shardNode && PropPhysicsUtil.IsVoronoiShardCollider(_impactCollider))
        {
            services.Structural.ApplyDamageToShardBody(
                shardNode,
                hitPos,
                _structuralDamage * 1.15f,
                Math.Clamp(_blastImpulse * 0.45f, 40f, 260f)
            );
        }
        else if (_impactCollider is InteractivePropBody prop)
        {
            prop.ApplyDamage(_structuralDamage, impactDir * _blastImpulse, hitPos);
        }

        if (_blastRadius > 0.15f)
        {
            if (GetParent() is Node parent)
                PropPhysicsUtil.SpawnBlastFlashVfx(parent, hitPos, _blastRadius, new Color(1.0f, 0.65f, 0.24f));

            services?.TriggerBlast(new BlastEvent(
                PropPhysicsUtil.ToSys(hitPos),
                _blastRadius,
                _blastImpulse,
                _structuralDamage * 0.78f,
                FireSplashRadius: MathF.Min(2.4f, _blastRadius * 0.45f)
            ));
        }
        else
        {
            // Pure kinetic iron shell (no blast): still crushes surrounding shards & settled rubble under impact!
            services?.Structural?.ApplyDamageToDebrisAt(
                hitPos,
                MathF.Max(1.65f, _caliberRadius * 4.5f),
                _structuralDamage,
                Math.Clamp(_blastImpulse * 0.45f, 45f, 260f),
                allowInstantPulverize: _structuralDamage >= 260f
            );
            services?.Audio?.PlayImpact(new ImpactAudioEvent("concrete", PropPhysicsUtil.ToSys(hitPos), 140f, true));
            services?.Camera?.AddTrauma(0.26f);
        }

        QueueFree();
    }
}
