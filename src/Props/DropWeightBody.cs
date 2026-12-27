using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Props;

/// <summary>
/// Layer-5 1400 kg Heavy Drop-Weight RigidBody3D (chamfered cast-iron convex hull).
/// Uses ContinuousCd = true so drops from Y = 22m never tunnel through thin roofs/bridges,
/// reads _IntegrateForces kinetic impact energy (0.5 * m * v^2), crushes struck static
/// building nodes via Structural.ApplyDamage, crushes struck props, and shakes the camera!
/// </summary>
public partial class DropWeightBody : InteractivePropBody
{
    private readonly struct ContactStrike
    {
        public readonly GodotObject? Collider;
        public readonly Vector3 Position;
        public readonly Vector3 Normal;
        public readonly float ImpactSpeed;
        public readonly float KineticEnergy;

        public ContactStrike(GodotObject? collider, Vector3 pos, Vector3 normal, float speed, float energy)
        {
            Collider = collider;
            Position = pos;
            Normal = normal;
            ImpactSpeed = speed;
            KineticEnergy = energy;
        }
    }

    private readonly List<ContactStrike> _pendingStrikes = new(8);
    private readonly HashSet<int> _recentDamagedNodes = new();
    private float _damageCooldownTimer;
    private float _widthMeters = 2.4f;

    protected override void BuildColliderAndVisuals()
    {
        var cfg = SandboxServices.Instance?.Catalog?.Tools?.DropWeight;
        if (cfg != null)
        {
            Mass = MathF.Max(100f, cfg.Mass);
            _widthMeters = Math.Clamp(cfg.WidthMeters, 1.0f, 5.0f);
        }
        else
        {
            Mass = MathF.Max(100f, Spec.Mass);
            _widthMeters = MathF.Max(1.4f, Spec.Radius * 2.0f);
        }

        // Prevent tunneling through thin 0.32m slabs at terminal drop speeds (~21 m/s)
        ContinuousCd = true;
        LinearDamp = 0.04f;
        AngularDamp = 0.25f;
        PhysicsMaterialOverride = new PhysicsMaterial
        {
            Friction = 0.85f,
            Bounce = 0.05f
        };

        var shape = PropPhysicsUtil.CreateChamferedBlockConvexShape(_widthMeters, Spec.Height, _widthMeters, chamfer: 0.16f);
        var collider = new CollisionShape3D
        {
            Name = "DropWeightConvexCollider",
            Shape = shape
        };
        AddChild(collider);

        Color baseAlbedo = Color.FromHtml(Spec.AlbedoHex);

        if (PropPhysicsUtil.TryLoadGlbCentered(Spec.MeshPath, out Node3D? glbRoot, out List<MeshInstance3D> glbMeshes) && glbRoot != null)
        {
            VisualPivot.AddChild(glbRoot);
            EmissiveMaterials.AddRange(PropPhysicsUtil.CloneMaterialsForEmissivePulse(glbMeshes, baseAlbedo, 0.45f, 0.72f));
        }
        else
        {
            BuildProceduralStudioDropWeight(baseAlbedo);
        }
    }

    private void BuildProceduralStudioDropWeight(Color baseAlbedo)
    {
        var ironMat = new StandardMaterial3D
        {
            AlbedoColor = baseAlbedo,
            Roughness = 0.42f,
            Metallic = 0.78f
        };

        var trimMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.92f, 0.72f, 0.14f),
            Roughness = 0.46f,
            Metallic = 0.25f
        };

        var shackleMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.55f, 0.58f, 0.62f),
            Roughness = 0.30f,
            Metallic = 0.90f
        };

        // Main chamfered cast-iron core block (tiered beveled profile)
        var coreBlock = new MeshInstance3D
        {
            Name = "IronBlockCore",
            Mesh = new BoxMesh { Size = new Vector3(_widthMeters * 0.96f, Spec.Height * 0.82f, _widthMeters * 0.96f) },
            MaterialOverride = ironMat
        };
        VisualPivot.AddChild(coreBlock);

        // Top and bottom chamfered caps
        var topCap = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(_widthMeters * 0.82f, Spec.Height * 0.14f, _widthMeters * 0.82f) },
            Position = new Vector3(0f, Spec.Height * 0.43f, 0f),
            MaterialOverride = ironMat
        };
        VisualPivot.AddChild(topCap);

        var bottomCap = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(_widthMeters * 0.82f, Spec.Height * 0.14f, _widthMeters * 0.82f) },
            Position = new Vector3(0f, -Spec.Height * 0.43f, 0f),
            MaterialOverride = ironMat
        };
        VisualPivot.AddChild(bottomCap);

        // Caution stripe band around lower waist
        var stripe = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(_widthMeters * 0.985f, 0.14f, _widthMeters * 0.985f) },
            Position = new Vector3(0f, -Spec.Height * 0.24f, 0f),
            MaterialOverride = trimMat
        };
        VisualPivot.AddChild(stripe);

        // Forged steel crane lifting ring on top
        var liftingRing = new MeshInstance3D
        {
            Mesh = new TorusMesh { InnerRadius = 0.16f, OuterRadius = 0.26f, Rings = 16, RingSegments = 10 },
            Position = new Vector3(0f, Spec.Height * 0.56f, 0f),
            RotationDegrees = new Vector3(90f, 0f, 0f),
            MaterialOverride = shackleMat
        };
        VisualPivot.AddChild(liftingRing);
    }

    public override void _IntegrateForces(PhysicsDirectBodyState3D state)
    {
        if (IsDetonated || IsParkedInVoid) return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            PrevLinearVelocity = state.LinearVelocity;
            return;
        }

        int contacts = state.GetContactCount();
        if (contacts > 0)
        {
            Vector3 dv = state.LinearVelocity - PrevLinearVelocity;
            float deltaSpeed = dv.Length();

            for (int i = 0; i < contacts; i++)
            {
                Vector3 normal = state.GetContactLocalNormal(i);
                Vector3 pos = state.GetContactColliderPosition(i);
                GodotObject? collider = state.GetContactColliderObject(i);

                float closingSpeed = MathF.Max(0f, -PrevLinearVelocity.Dot(normal));
                float impSpeed = state.GetContactImpulse(i).Length() / MathF.Max(1f, Mass);
                float impactSpeed = MathF.Max(closingSpeed, MathF.Max(impSpeed, deltaSpeed * 0.85f));

                if (impactSpeed >= 2.8f)
                {
                    // Exact kinetic impact energy: E = 0.5 * m * v^2
                    float kineticEnergy = 0.5f * Mass * impactSpeed * impactSpeed;
                    _pendingStrikes.Add(new ContactStrike(collider, pos, normal, impactSpeed, kineticEnergy));
                }
            }
        }

        PrevLinearVelocity = state.LinearVelocity;
    }

    protected override void TickPropPhysics(float dt)
    {
        // Sync live mass from customizer
        var cfg = SandboxServices.Instance?.Catalog?.Tools?.DropWeight;
        if (cfg != null && MathF.Abs(Mass - cfg.Mass) > 1.0f)
            Mass = MathF.Max(100f, cfg.Mass);

        if (_damageCooldownTimer > 0f)
        {
            _damageCooldownTimer -= dt;
            if (_damageCooldownTimer <= 0f)
                _recentDamagedNodes.Clear();
        }

        if (_pendingStrikes.Count == 0)
            return;

        var services = SandboxServices.Instance;
        var structural = services?.Structural;
        float dmgScale = cfg?.ImpactDamageScale ?? 1.6f;

        float strongestSpeed = 0f;
        float strongestEnergy = 0f;
        Vector3 strongestPos = GlobalPosition;
        bool crushedStructure = false;

        foreach (var strike in _pendingStrikes)
        {
            if (strike.ImpactSpeed > strongestSpeed)
            {
                strongestSpeed = strike.ImpactSpeed;
                strongestEnergy = strike.KineticEnergy;
                strongestPos = strike.Position;
            }

            // Convert Joules to calibrated structural HP damage (1400kg @ 20m/s => 280kJ => ~448 dmg)
            float structuralDamage = (strike.KineticEnergy / 1000.0f) * dmgScale;
            Vector3 crushImpulse = (-strike.Normal + Vector3.Down * 0.4f).Normalized() * (strike.ImpactSpeed * Mass * 0.045f);

            if (structural != null && PropPhysicsUtil.HasPhysicsLayer(strike.Collider, PhysicsLayers.StaticStructure))
            {
                int nodeId = PropPhysicsUtil.TryResolveStructuralNodeId(strike.Collider, strike.Position, strike.Normal);
                if (nodeId >= 0 && _recentDamagedNodes.Add(nodeId))
                {
                    structural.ApplyDamage(nodeId, structuralDamage, strike.Position, crushImpulse);
                    crushedStructure = true;
                }

                // Heavy downward slam sweeps the 2.4m footprint directly beneath the block so bridges & multi-cell roofs cave cleanly
                if (strike.ImpactSpeed >= 6.5f)
                {
                    float r = _widthMeters * 0.46f;
                    Vector3 footCenter = new Vector3(GlobalPosition.X, GlobalPosition.Y - Spec.Height * 0.55f, GlobalPosition.Z);
                    ReadOnlySpan<Vector3> probes =
                    [
                        footCenter,
                        footCenter + new Vector3(r, 0f, 0f),
                        footCenter + new Vector3(-r, 0f, 0f),
                        footCenter + new Vector3(0f, 0f, r),
                        footCenter + new Vector3(0f, 0f, -r)
                    ];
                    foreach (var probe in probes)
                    {
                        int nearId = structural.FindNearestNode(probe, 1.35f);
                        if (nearId >= 0 && _recentDamagedNodes.Add(nearId))
                        {
                            structural.ApplyDamage(nearId, structuralDamage * 0.85f, probe, crushImpulse);
                            crushedStructure = true;
                        }
                    }
                }
            }
            else if (structural != null && strike.Collider is Node shardNode && PropPhysicsUtil.IsVoronoiShardCollider(strike.Collider))
            {
                float shardForce = Math.Clamp(strike.ImpactSpeed * Mass * 0.035f, 35f, 320f);
                if (structural.ApplyDamageToShardBody(shardNode, strike.Position, structuralDamage * 1.15f, shardForce))
                    crushedStructure = true;
            }
            else if (strike.Collider is InteractivePropBody otherProp && otherProp != this)
            {
                otherProp.ApplyDamage(structuralDamage, crushImpulse, strike.Position);
            }
        }

        _pendingStrikes.Clear();
        _damageCooldownTimer = 0.08f;

        if (strongestSpeed >= 3.2f)
        {
            // Crush any Stage 1/2/3 shards and settled rubble piles underneath the 1400 kg footprint into crumbs & dust
            Vector3 footCenter = new Vector3(GlobalPosition.X, GlobalPosition.Y - Spec.Height * 0.45f, GlobalPosition.Z);
            float crushRadius = Math.Clamp(_widthMeters * 0.95f, 1.8f, 4.5f);
            float footDamage = (strongestEnergy / 1000.0f) * dmgScale;
            float footImpulse = Math.Clamp(strongestSpeed * Mass * 0.038f, 32f, 340f);
            bool instantPulverize = strongestSpeed >= 13.5f;

            int crushedDebris = OwnerManager != null
                ? OwnerManager.CrushDebrisUnderFootprint(footCenter, crushRadius, footDamage, footImpulse, instantPulverize)
                : (structural?.ApplyDamageToDebrisAt(footCenter, crushRadius, footDamage, footImpulse, instantPulverize) ?? 0);

            if (crushedDebris > 0)
                crushedStructure = true;

            // Keep heavy downward punch-through momentum when smashing a roof/bridge
            if (crushedStructure && strongestSpeed >= 8.0f && LinearVelocity.Y > -strongestSpeed * 0.45f)
            {
                LinearVelocity = new Vector3(
                    LinearVelocity.X * 0.85f,
                    MathF.Min(LinearVelocity.Y, -strongestSpeed * 0.52f),
                    LinearVelocity.Z * 0.85f
                );
            }

            float trauma = Math.Clamp(strongestSpeed / 22.0f, 0.16f, 0.85f);
            services?.Camera?.AddTrauma(trauma);

            if (strongestSpeed >= 6.5f)
            {
                services?.ElementalFire?.SpawnDustPlume(
                    strongestPos,
                    Math.Clamp(_widthMeters * 1.35f, 2.2f, 4.5f),
                    Math.Clamp(strongestSpeed / 16.0f, 0.45f, 1.15f),
                    new Color(0.74f, 0.70f, 0.64f)
                );
            }

            if (crushedStructure && strongestSpeed >= 12.5f)
                services?.TriggerMicroHitstop(0.036f);

            PlayMetalImpactAudio(crushedStructure ? "concrete" : "steel", strongestPos, strongestEnergy * 0.002f, crushedStructure);
        }
    }

    public override void ApplyDamage(float damage, Vector3 impulse, Vector3 hitPos)
    {
        // Drop-weight is solid cast iron (BaseHp = 9999) — absorbs shock without exploding.
        if (impulse.LengthSquared() > 1f)
        {
            Sleeping = false;
            ApplyCentralImpulse(impulse * 0.35f);
        }
    }
}
