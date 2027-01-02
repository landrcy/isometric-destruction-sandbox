using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool 3: Overhead Crane Anchor & 650 kg Wrecking Ball.
/// Spawns a floating crane gantry marker + ground drop-alignment cross + taut steel cable
/// + 650 kg wrecking ball RigidBody3D swung via damped pendulum & spring tether forces as
/// the player click-drags the overhead anchor across buildings, smashing through floors & walls
/// using _IntegrateForces kinetic impact energy!
/// </summary>
public partial class WreckingBallTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.WreckingBall;

    private bool _isActive;
    private bool _isDragging;

    private Vector3 _anchorPos = new(0f, 16f, 0f);
    private Vector3 _targetAnchorPos = new(0f, 16f, 0f);
    private Vector3 _anchorVelocity;

    private Node3D? _gantryMarker;
    private MeshInstance3D? _cableMesh;
    private WreckingBallBody? _ballBody;
    private GizmoCanvas _gizmo = null!;

    public override void _Ready()
    {
        Name = "WreckingBallTool";
        _gizmo = new GizmoCanvas("WreckingBallGizmo");
        AddChild(_gizmo.Instance);
    }

    public void OnActivated()
    {
        _isActive = true;
        _isDragging = false;

        var cfg = SandboxServices.Instance?.Catalog?.Tools?.WreckingBall ?? new WreckingBallConfig();
        Vector3 initialCenter = ResolveInitialAnchorXZ();
        _anchorPos = new Vector3(initialCenter.X, cfg.AnchorHeight, initialCenter.Z);
        _targetAnchorPos = _anchorPos;
        _anchorVelocity = Vector3.Zero;

        EnsureRigSpawned(cfg);
        SetRigEnabled(true, cfg);
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _isDragging = false;
        _gizmo.Clear();
        SetRigEnabled(false, SandboxServices.Instance?.Catalog?.Tools?.WreckingBall ?? new WreckingBallConfig());
    }

    public void ClearActiveState()
    {
        _isDragging = false;
        _gizmo.Clear();
        if (_ballBody != null && GodotObject.IsInstanceValid(_ballBody))
        {
            _ballBody.QueueFree();
            _ballBody = null;
        }
        if (_gantryMarker != null && GodotObject.IsInstanceValid(_gantryMarker))
        {
            _gantryMarker.QueueFree();
            _gantryMarker = null;
        }
        if (_cableMesh != null && GodotObject.IsInstanceValid(_cableMesh))
        {
            _cableMesh.QueueFree();
            _cableMesh = null;
        }
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed)
                {
                    if (pointerOverUi) return;
                    _isDragging = true;
                    UpdateAnchorTargetFromCursor(camera, mb.Position);
                }
                else
                {
                    _isDragging = false;
                }
            }
            else if (mb.ButtonIndex == MouseButton.Right && mb.Pressed && !pointerOverUi)
            {
                // Right-click snaps gantry target immediately above cursor to reposition crane
                UpdateAnchorTargetFromCursor(camera, mb.Position);
            }
        }
        else if (@event is InputEventMouseMotion mm && _isDragging)
        {
            UpdateAnchorTargetFromCursor(camera, mm.Position);
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || _gantryMarker == null || _cableMesh == null || _ballBody == null)
            return;

        if (_isDragging)
            UpdateAnchorTargetFromCursor(camera, GetViewport().GetMousePosition());

        UpdateRigVisuals();
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || _ballBody == null || !GodotObject.IsInstanceValid(_ballBody))
            return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        var cfg = SandboxServices.Instance?.Catalog?.Tools?.WreckingBall ?? new WreckingBallConfig();
        _ballBody.SyncConfig(cfg);

        // Smoothly slew the overhead crane trolley toward target XZ while maintaining AnchorHeight
        _targetAnchorPos.Y = cfg.AnchorHeight;
        Vector3 prevAnchor = _anchorPos;
        Vector3 toTarget = _targetAnchorPos - _anchorPos;
        float maxStep = 28.0f * dt;
        float distToTarget = toTarget.Length();
        if (distToTarget > 0.001f)
        {
            float move = MathF.Min(distToTarget, MathF.Max(maxStep * 0.25f, distToTarget * MathF.Min(1f, dt * 11.5f)));
            move = MathF.Min(move, maxStep);
            _anchorPos += (toTarget / distToTarget) * move;
        }
        _anchorVelocity = (_anchorPos - prevAnchor) / MathF.Max(0.0001f, dt);

        // Damped pendulum & taut steel cable constraint on the 650 kg ball
        Vector3 ballPos = _ballBody.GlobalPosition;
        Vector3 offset = ballPos - _anchorPos;
        float dist = offset.Length();
        float cableLen = MathF.Max(2.5f, cfg.CableLength);

        _ballBody.Sleeping = false;

        if (dist > 0.001f)
        {
            Vector3 radialDir = offset / dist;
            float stretch = dist - cableLen;

            if (stretch > 0f)
            {
                // Stiff steel cable restoration + outward radial velocity damping
                float outwardVel = _ballBody.LinearVelocity.Dot(radialDir);
                float stiffness = _ballBody.Mass * 260.0f;
                float damping = _ballBody.Mass * 22.0f;
                float tensionMag = stretch * stiffness + MathF.Max(0f, outwardVel) * damping;
                _ballBody.ApplyCentralForce(-radialDir * tensionMag);

                // Clamp runaway stretch on violent whips so cable stays visually and physically taut
                if (stretch > 0.65f && outwardVel > 0f)
                {
                    _ballBody.LinearVelocity -= radialDir * (outwardVel * 0.85f);
                }
            }
        }

        // Responsive lateral swing gain when dragging the overhead crane trolley across buildings
        Vector3 horizErr = new Vector3(_anchorPos.X - ballPos.X, 0f, _anchorPos.Z - ballPos.Z);
        float gain = Math.Clamp(cfg.SwingGain, 4f, 80f);
        Vector3 swingForce = horizErr * (_ballBody.Mass * gain * 0.11f)
            + new Vector3(_anchorVelocity.X, 0f, _anchorVelocity.Z) * (_ballBody.Mass * gain * 0.045f);
        _ballBody.ApplyCentralForce(swingForce);
    }

    private void UpdateAnchorTargetFromCursor(Camera3D camera, Vector2 screenPos)
    {
        var cfg = SandboxServices.Instance?.Catalog?.Tools?.WreckingBall ?? new WreckingBallConfig();
        // Aim on the mid-building plane (Y = 2.0m or slice plane) so orthographic cursor feels dead-on
        float aimPlane = MathF.Max(1.0f, ToolRaycastUtil.GetFallbackPlaneY());
        if (ToolRaycastUtil.TryProjectToHorizontalPlane(camera, screenPos, aimPlane, out Vector3 worldPt))
        {
            float halfLimit = (SandboxServices.Instance?.TestbedPlate?.SizeMeters ?? 64) * 0.65f;
            _targetAnchorPos = new Vector3(
                Math.Clamp(worldPt.X, -halfLimit, halfLimit),
                cfg.AnchorHeight,
                Math.Clamp(worldPt.Z, -halfLimit, halfLimit)
            );
        }
    }

    private Vector3 ResolveInitialAnchorXZ()
    {
        var cam = SandboxServices.Instance?.Camera?.Camera ?? GetViewport().GetCamera3D();
        if (cam != null)
        {
            Vector2 center = GetViewport().GetVisibleRect().Size * 0.5f;
            if (ToolRaycastUtil.TryProjectToHorizontalPlane(cam, center, 2.0f, out Vector3 pt))
                return pt;
        }
        return Vector3.Zero;
    }

    private void EnsureRigSpawned(WreckingBallConfig cfg)
    {
        if (_gantryMarker == null || !GodotObject.IsInstanceValid(_gantryMarker))
        {
            _gantryMarker = BuildGantryMarker();
            AddChild(_gantryMarker);
        }

        if (_cableMesh == null || !GodotObject.IsInstanceValid(_cableMesh))
        {
            var cableMat = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.18f, 0.20f, 0.24f),
                Roughness = 0.35f,
                Metallic = 0.85f
            };
            _cableMesh = new MeshInstance3D
            {
                Name = "SteelCraneCable",
                Mesh = new BoxMesh { Size = new Vector3(0.10f, 1.0f, 0.10f) },
                MaterialOverride = cableMat
            };
            AddChild(_cableMesh);
        }

        if (_ballBody == null || !GodotObject.IsInstanceValid(_ballBody))
        {
            _ballBody = new WreckingBallBody();
            AddChild(_ballBody);
            _ballBody.Initialize(cfg, _anchorPos + Vector3.Down * MathF.Min(cfg.CableLength, cfg.AnchorHeight - 2.5f));
        }
    }

    private void SetRigEnabled(bool enabled, WreckingBallConfig cfg)
    {
        if (_gantryMarker != null && GodotObject.IsInstanceValid(_gantryMarker))
            _gantryMarker.Visible = enabled;
        if (_cableMesh != null && GodotObject.IsInstanceValid(_cableMesh))
            _cableMesh.Visible = enabled;

        if (_ballBody != null && GodotObject.IsInstanceValid(_ballBody))
        {
            if (enabled)
            {
                _ballBody.Visible = true;
                _ballBody.CollisionLayer = PhysicsLayers.ToolProjectile;
                _ballBody.CollisionMask = PhysicsLayers.PropCollideMask;
                _ballBody.Freeze = false;
                _ballBody.LinearVelocity = Vector3.Zero;
                _ballBody.AngularVelocity = Vector3.Zero;
                _ballBody.GlobalPosition = _anchorPos + Vector3.Down * MathF.Min(cfg.CableLength, MathF.Max(3.0f, cfg.AnchorHeight - 2.2f));
            }
            else
            {
                _ballBody.CollisionLayer = 0;
                _ballBody.CollisionMask = 0;
                _ballBody.Freeze = true;
                _ballBody.Visible = false;
            }
        }
    }

    private static Node3D BuildGantryMarker()
    {
        var root = new Node3D { Name = "CraneGantryMarker" };
        var frameMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.95f, 0.68f, 0.12f),
            Roughness = 0.40f,
            Metallic = 0.45f,
            EmissionEnabled = true,
            Emission = new Color(0.95f, 0.62f, 0.10f),
            EmissionEnergyMultiplier = 0.55f
        };
        var steelMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.22f, 0.25f, 0.29f),
            Roughness = 0.36f,
            Metallic = 0.80f
        };

        // Crisp architectural crane trolley crossbeam
        root.AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(2.4f, 0.26f, 0.36f) },
            MaterialOverride = frameMat
        });
        root.AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.36f, 0.26f, 2.4f) },
            MaterialOverride = frameMat
        });
        // Central hoist winch drum
        root.AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.62f, 0.52f, 0.62f) },
            Position = new Vector3(0f, -0.22f, 0f),
            MaterialOverride = steelMat
        });
        return root;
    }

    private void UpdateRigVisuals()
    {
        if (_gantryMarker == null || _cableMesh == null || _ballBody == null) return;

        _gantryMarker.GlobalPosition = _anchorPos;

        Vector3 cableTop = _anchorPos + Vector3.Down * 0.42f;
        Vector3 ballTop = _ballBody.GlobalPosition + Vector3.Up * (_ballBody.BallRadius * 0.92f);
        Vector3 span = ballTop - cableTop;
        float len = MathF.Max(0.1f, span.Length());

        _cableMesh.GlobalPosition = (cableTop + ballTop) * 0.5f;
        Basis cableBasis = ToolRaycastUtil.BuildBasisFromUpNormal(span / len);
        _cableMesh.GlobalBasis = cableBasis.Scaled(new Vector3(1f, len, 1f));

        // Ground orthographic shadow indicator directly beneath overhead crane anchor & ball
        Vector3 groundAnchor = new Vector3(_anchorPos.X, 0.03f, _anchorPos.Z);
        Vector3 groundBall = new Vector3(_ballBody.GlobalPosition.X, 0.03f, _ballBody.GlobalPosition.Z);

        Color gantryRingCol = _isDragging
            ? new Color(1.0f, 0.72f, 0.16f, 0.92f)
            : new Color(0.95f, 0.78f, 0.32f, 0.62f);

        _gizmo.AddRing(groundAnchor, Vector3.Up, 1.05f, 24, gantryRingCol);
        _gizmo.AddCrosshair(groundAnchor, Vector3.Up, 0.75f, gantryRingCol);
        _gizmo.AddDashedLine(groundAnchor, _anchorPos, 0.55f, 0.45f, new Color(0.95f, 0.72f, 0.18f, 0.32f));

        // Dark drop-shadow disc under the 650 kg ball for instant orthographic height readability
        _gizmo.AddFilledDisc(groundBall, Vector3.Up, _ballBody.BallRadius * 0.95f, 20, new Color(0.06f, 0.08f, 0.10f, 0.42f), 0.03f);
        _gizmo.Commit();
    }
}

/// <summary>
/// 650 kg Forged Cast-Iron Wrecking Ball RigidBody3D reading _IntegrateForces kinetic
/// impact energy (0.5 * m * v^2) to smash through building walls, pillars, and floor slabs.
/// </summary>
public partial class WreckingBallBody : RigidBody3D
{
    private readonly struct BallStrike
    {
        public readonly GodotObject? Collider;
        public readonly Vector3 Position;
        public readonly Vector3 Normal;
        public readonly float Speed;
        public readonly float Energy;

        public BallStrike(GodotObject? col, Vector3 pos, Vector3 norm, float speed, float energy)
        {
            Collider = col; Position = pos; Normal = norm; Speed = speed; Energy = energy;
        }
    }

    public float BallRadius { get; private set; } = 1.05f;

    private int _bodyId;
    private bool _registeredRewind;
    private float _impactDamageScale = 1.45f;
    private Vector3 _prevVelocity;
    private float _audioCooldown;
    private float _hitClearTimer;

    private readonly List<BallStrike> _pendingStrikes = new(8);
    private readonly HashSet<int> _recentlyHitNodes = new();

    public void Initialize(WreckingBallConfig cfg, Vector3 spawnPos)
    {
        _bodyId = PropPhysicsUtil.AllocateToolBodyId();
        BallRadius = Math.Clamp(cfg.BallRadius, 0.55f, 2.2f);
        _impactDamageScale = cfg.ImpactDamageScale;

        Name = $"WreckingBall_{_bodyId}";
        CollisionLayer = PhysicsLayers.ToolProjectile;
        CollisionMask = PhysicsLayers.PropCollideMask;
        Mass = MathF.Max(80f, cfg.BallMass);
        ContinuousCd = true;
        ContactMonitor = true;
        MaxContactsReported = 8;
        LinearDamp = 0.09f;
        AngularDamp = 0.20f;

        PhysicsMaterialOverride = new PhysicsMaterial
        {
            Friction = 0.55f,
            Bounce = 0.16f
        };

        AddChild(new CollisionShape3D
        {
            Shape = new SphereShape3D { Radius = BallRadius }
        });

        var ironMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.18f, 0.20f, 0.24f),
            Roughness = 0.34f,
            Metallic = 0.86f
        };
        var bandMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.92f, 0.64f, 0.12f),
            Roughness = 0.42f,
            Metallic = 0.45f
        };

        // Pure stepped voxel wrecking ball (chunky cube core + chamfered voxel faces!)
        float coreD = BallRadius * 1.65f;
        float capD = BallRadius * 1.25f;
        float capSpan = BallRadius * 1.92f;
        AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(coreD, coreD, coreD) }, MaterialOverride = ironMat });
        AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(capSpan, capD, capD) }, MaterialOverride = ironMat });
        AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(capD, capSpan, capD) }, MaterialOverride = ironMat });
        AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(capD, capD, capSpan) }, MaterialOverride = ironMat });
        // Reinforced equatorial hazard band
        AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(BallRadius * 1.98f, 0.24f, BallRadius * 1.98f) },
            MaterialOverride = bandMat
        });
        // Top forged voxel shackle
        AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.36f, 0.32f, 0.16f) },
            Position = new Vector3(0f, BallRadius * 0.98f, 0f),
            MaterialOverride = ironMat
        });

        GlobalPosition = spawnPos;

        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind != null)
        {
            rewind.RegisterTrackedBody(_bodyId, this, "tool:wrecking_ball");
            _registeredRewind = true;
        }
    }

    public void SyncConfig(WreckingBallConfig cfg)
    {
        if (MathF.Abs(Mass - cfg.BallMass) > 1.0f)
            Mass = MathF.Max(80f, cfg.BallMass);
        _impactDamageScale = cfg.ImpactDamageScale;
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
        if (Freeze || !Visible) return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            _prevVelocity = state.LinearVelocity;
            return;
        }

        int contacts = state.GetContactCount();
        if (contacts > 0)
        {
            float deltaSpeed = (state.LinearVelocity - _prevVelocity).Length();
            for (int i = 0; i < contacts; i++)
            {
                Vector3 normal = state.GetContactLocalNormal(i);
                Vector3 pos = state.GetContactColliderPosition(i);
                GodotObject? col = state.GetContactColliderObject(i);

                float closing = MathF.Max(0f, -_prevVelocity.Dot(normal));
                float impSpeed = state.GetContactImpulse(i).Length() / MathF.Max(1f, Mass);
                float speed = MathF.Max(closing, MathF.Max(impSpeed, deltaSpeed * 0.8f));

                if (speed >= 2.6f)
                {
                    float energy = 0.5f * Mass * speed * speed;
                    _pendingStrikes.Add(new BallStrike(col, pos, normal, speed, energy));
                }
            }
        }

        _prevVelocity = state.LinearVelocity;
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        if (_audioCooldown > 0f)
            _audioCooldown = MathF.Max(0f, _audioCooldown - dt);

        if (_hitClearTimer > 0f)
        {
            _hitClearTimer -= dt;
            if (_hitClearTimer <= 0f)
                _recentlyHitNodes.Clear();
        }

        if (_pendingStrikes.Count == 0)
            return;

        var services = SandboxServices.Instance;
        var structural = services?.Structural;
        float maxSpeed = 0f;
        float maxEnergy = 0f;
        Vector3 maxPos = GlobalPosition;
        bool smashedBuilding = false;

        foreach (var s in _pendingStrikes)
        {
            if (s.Speed > maxSpeed)
            {
                maxSpeed = s.Speed;
                maxEnergy = s.Energy;
                maxPos = s.Position;
            }

            // Kinetic energy smashing calibrated for 650 kg swinging iron ball
            float damage = (s.Energy / 1000.0f) * _impactDamageScale * 3.8f;
            Vector3 swingImpulse = (_prevVelocity.LengthSquared() > 1f ? _prevVelocity.Normalized() : -s.Normal)
                * (s.Speed * Mass * 0.055f);

            if (structural != null && PropPhysicsUtil.HasPhysicsLayer(s.Collider, PhysicsLayers.StaticStructure))
            {
                int nodeId = PropPhysicsUtil.TryResolveStructuralNodeId(s.Collider, s.Position, s.Normal);
                if (nodeId >= 0 && _recentlyHitNodes.Add(nodeId))
                {
                    structural.ApplyDamage(nodeId, damage, s.Position, swingImpulse);
                    smashedBuilding = true;
                }

                // Sweep immediate ball contact corridor on fast sweeps so wrecking ball carves cleanly through stories
                if (s.Speed >= 6.5f)
                {
                    Vector3 sweepAhead = s.Position - s.Normal * 0.6f;
                    int nearId = structural.FindNearestNode(sweepAhead, BallRadius * 1.25f);
                    if (nearId >= 0 && _recentlyHitNodes.Add(nearId))
                    {
                        structural.ApplyDamage(nearId, damage * 0.72f, sweepAhead, swingImpulse);
                        smashedBuilding = true;
                    }
                }
            }
            else if (structural != null && s.Collider is Node shardNode && PropPhysicsUtil.IsVoronoiShardCollider(s.Collider))
            {
                float shardImpulse = Math.Clamp(s.Speed * Mass * 0.035f, 35f, 260f);
                if (structural.ApplyDamageToShardBody(shardNode, s.Position, damage * 1.15f, shardImpulse))
                    smashedBuilding = true;
            }
            else if (s.Collider is InteractivePropBody prop)
            {
                prop.ApplyDamage(damage, swingImpulse, s.Position);
            }
        }

        _pendingStrikes.Clear();
        _hitClearTimer = 0.09f;

        if (maxSpeed >= 2.8f)
        {
            // Sweeping the 650 kg wrecking ball through broken debris & resting rubble grinds chunks down to dust
            if (structural != null)
            {
                float sweepDmg = MathF.Max(42f, (maxEnergy / 1000.0f) * _impactDamageScale * 3.2f);
                float sweepImp = Math.Clamp(maxSpeed * Mass * 0.035f, 32f, 260f);
                int crushed = structural.ApplyDamageToDebrisAt(
                    maxPos,
                    BallRadius * 1.65f,
                    sweepDmg,
                    sweepImp,
                    allowInstantPulverize: maxSpeed >= 13.5f
                );
                if (crushed > 0)
                    smashedBuilding = true;
            }

            if (smashedBuilding && maxSpeed >= 7.0f)
            {
                // Preserve momentum when crashing through walls instead of bouncing dead
                LinearVelocity = LinearVelocity.Lerp(_prevVelocity * 0.78f, 0.55f);
            }

            services?.Camera?.AddTrauma(Math.Clamp(maxSpeed / 24.0f, 0.10f, 0.55f));
            if (_audioCooldown <= 0f)
            {
                _audioCooldown = 0.12f;
                services?.Audio?.PlayImpact(
                    new ImpactAudioEvent(smashedBuilding ? "concrete" : "steel", PropPhysicsUtil.ToSys(maxPos), maxEnergy * 0.004f, smashedBuilding)
                );
            }
        }
    }
}
