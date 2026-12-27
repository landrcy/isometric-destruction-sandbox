using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Props;

/// <summary>
/// Layer-5 Dramatic Pressurized Fuel Tank RigidBody3D using a rounded-cap convex hull
/// (NEVER CylinderShape3D). When damaged or heated, punctures its valve and enters
/// SkitterSec (1.45s) high-pressure jetting & erratic skittering (ApplyCentralForce along
/// local axis + erratic tumble + blazing exhaust flame + Audio.PlayFuelSkitter),
/// then detonates with a huge blast and spawns a burning fuel puddle!
/// </summary>
public partial class FuelTankBody : InteractivePropBody
{
    private bool _isSkittering;
    private float _skitterDuration = 1.45f;
    private float _skitterRemaining;
    private float _skitterElapsed;
    private float _skitterAudioTimer;
    private float _wobblePhaseA;
    private float _wobblePhaseB;

    private bool _hasPendingImpact;
    private float _pendingImpactEnergy;
    private Vector3 _pendingImpactPos;
    private Vector3 _pendingImpactNormal;
    private GodotObject? _pendingImpactCollider;

    private Node3D? _exhaustRoot;
    private MeshInstance3D? _flameOuterMesh;
    private MeshInstance3D? _flameCoreMesh;
    private CpuParticles3D? _jetParticles;
    private OmniLight3D? _jetLight;
    private readonly Random _rng = new();

    protected override void BuildColliderAndVisuals()
    {
        // STRICT JOLT RULE: Dome-capped convex hull, NEVER CylinderShape3D.
        var shape = PropPhysicsUtil.CreateTankConvexShape(Spec.Radius, Spec.Height, sides: 12);
        var collider = new CollisionShape3D
        {
            Name = "FuelTankConvexCollider",
            Shape = shape
        };
        AddChild(collider);

        Color baseAlbedo = Color.FromHtml(Spec.AlbedoHex);

        if (PropPhysicsUtil.TryLoadGlbCentered(Spec.MeshPath, out Node3D? glbRoot, out List<MeshInstance3D> glbMeshes) && glbRoot != null)
        {
            VisualPivot.AddChild(glbRoot);
            EmissiveMaterials.AddRange(PropPhysicsUtil.CloneMaterialsForEmissivePulse(glbMeshes, baseAlbedo, 0.36f, 0.42f));
        }
        else
        {
            BuildProceduralStudioFuelTank(baseAlbedo);
        }

        BuildJetExhaustVfx();

        _wobblePhaseA = (float)_rng.NextDouble() * MathF.Tau;
        _wobblePhaseB = (float)_rng.NextDouble() * MathF.Tau;
    }

    private void BuildProceduralStudioFuelTank(Color baseAlbedo)
    {
        var tankMat = new StandardMaterial3D
        {
            AlbedoColor = baseAlbedo,
            Roughness = 0.34f,
            Metallic = 0.44f
        };
        EmissiveMaterials.Add(tankMat);

        var collarMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.20f, 0.23f, 0.27f),
            Roughness = 0.38f,
            Metallic = 0.78f
        };

        var brassMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.84f, 0.68f, 0.28f),
            Roughness = 0.28f,
            Metallic = 0.85f
        };

        var stripeMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.96f, 0.94f, 0.88f),
            Roughness = 0.46f,
            Metallic = 0.12f
        };
        EmissiveMaterials.Add(stripeMat);

        // Capsule visual body (with rounded pressurized dome ends)
        var vessel = new MeshInstance3D
        {
            Name = "PressureVessel",
            Mesh = new CapsuleMesh
            {
                Radius = Spec.Radius * 0.96f,
                Height = Spec.Height * 0.96f,
                RadialSegments = 16,
                Rings = 6
            },
            MaterialOverride = tankMat
        };
        VisualPivot.AddChild(vessel);

        // Two dark structural mounting bands + center hazard band
        foreach (float yOff in new[] { -Spec.Height * 0.22f, Spec.Height * 0.22f })
        {
            var band = new MeshInstance3D
            {
                Mesh = new CylinderMesh
                {
                    TopRadius = Spec.Radius * 1.01f,
                    BottomRadius = Spec.Radius * 1.01f,
                    Height = 0.08f,
                    RadialSegments = 16
                },
                Position = new Vector3(0f, yOff, 0f),
                MaterialOverride = collarMat
            };
            VisualPivot.AddChild(band);
        }

        var centerStripe = new MeshInstance3D
        {
            Mesh = new CylinderMesh
            {
                TopRadius = Spec.Radius * 0.985f,
                BottomRadius = Spec.Radius * 0.985f,
                Height = 0.22f,
                RadialSegments = 16
            },
            MaterialOverride = stripeMat
        };
        VisualPivot.AddChild(centerStripe);

        // Top pressurized valve assembly & protective collar
        var valveCollar = new MeshInstance3D
        {
            Mesh = new CylinderMesh
            {
                TopRadius = Spec.Radius * 0.38f,
                BottomRadius = Spec.Radius * 0.44f,
                Height = 0.14f,
                RadialSegments = 12
            },
            Position = new Vector3(0f, Spec.Height * 0.46f, 0f),
            MaterialOverride = collarMat
        };
        VisualPivot.AddChild(valveCollar);

        var valveStem = new MeshInstance3D
        {
            Mesh = new CylinderMesh
            {
                TopRadius = 0.08f,
                BottomRadius = 0.10f,
                Height = 0.16f,
                RadialSegments = 10
            },
            Position = new Vector3(0f, Spec.Height * 0.52f, 0f),
            MaterialOverride = brassMat
        };
        VisualPivot.AddChild(valveStem);
    }

    private void BuildJetExhaustVfx()
    {
        // Exhaust bursts out the top punctured valve (+Y), pushing the tank violently along -Y!
        _exhaustRoot = new Node3D
        {
            Name = "PressurizedJetExhaust",
            Position = new Vector3(0f, Spec.Height * 0.54f, 0f),
            Visible = false
        };
        AddChild(_exhaustRoot);

        var outerMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(1.0f, 0.52f, 0.08f, 0.85f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.48f, 0.08f),
            EmissionEnergyMultiplier = 4.2f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };

        _flameOuterMesh = new MeshInstance3D
        {
            Mesh = new CylinderMesh
            {
                TopRadius = 0.04f,
                BottomRadius = 0.26f,
                Height = 1.65f,
                RadialSegments = 10
            },
            Position = new Vector3(0f, 0.82f, 0f),
            MaterialOverride = outerMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        _exhaustRoot.AddChild(_flameOuterMesh);

        var coreMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.88f, 0.96f, 1.0f, 0.95f),
            EmissionEnabled = true,
            Emission = new Color(0.82f, 0.94f, 1.0f),
            EmissionEnergyMultiplier = 6.5f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };

        _flameCoreMesh = new MeshInstance3D
        {
            Mesh = new CylinderMesh
            {
                TopRadius = 0.02f,
                BottomRadius = 0.13f,
                Height = 1.05f,
                RadialSegments = 8
            },
            Position = new Vector3(0f, 0.52f, 0f),
            MaterialOverride = coreMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        _exhaustRoot.AddChild(_flameCoreMesh);

        var jetSparkMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.65f, 0.18f),
            EmissionEnergyMultiplier = 3.6f
        };

        var grad = new Gradient();
        grad.AddPoint(0.0f, new Color(1.0f, 0.98f, 0.85f, 1.0f));
        grad.AddPoint(0.35f, new Color(1.0f, 0.55f, 0.12f, 0.92f));
        grad.AddPoint(1.0f, new Color(0.28f, 0.24f, 0.22f, 0.0f));

        _jetParticles = new CpuParticles3D
        {
            Name = "JetFlameTrail",
            Emitting = false,
            Amount = 54,
            Lifetime = 0.36f,
            Randomness = 0.35f,
            Direction = Vector3.Up,
            Spread = 16f,
            Gravity = new Vector3(0f, 2.2f, 0f),
            InitialVelocityMin = 12f,
            InitialVelocityMax = 21f,
            ScaleAmountMin = 0.12f,
            ScaleAmountMax = 0.28f,
            ColorRamp = grad,
            Mesh = new SphereMesh
            {
                Radius = 0.24f,
                Height = 0.48f,
                RadialSegments = 6,
                Rings = 4,
                Material = jetSparkMat
            }
        };
        _exhaustRoot.AddChild(_jetParticles);

        _jetLight = new OmniLight3D
        {
            LightColor = new Color(1.0f, 0.62f, 0.22f),
            LightEnergy = 5.5f,
            OmniRange = 9.0f,
            ShadowEnabled = false
        };
        _exhaustRoot.AddChild(_jetLight);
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
        float deltaSpeed = (state.LinearVelocity - PrevLinearVelocity).Length();
        float maxEnergy = 0f;
        Vector3 hitPos = GlobalPosition;
        Vector3 hitNormal = Vector3.Up;
        GodotObject? hitCollider = null;

        if (contacts > 0)
        {
            for (int i = 0; i < contacts; i++)
            {
                Vector3 impulse = state.GetContactImpulse(i);
                float impSpeed = impulse.Length() / MathF.Max(1.0f, Mass);
                float effSpeed = MathF.Max(impSpeed, deltaSpeed);
                float energy = 0.5f * Mass * effSpeed * effSpeed;
                if (energy > maxEnergy)
                {
                    maxEnergy = energy;
                    hitPos = state.GetContactColliderPosition(i);
                    hitNormal = state.GetContactLocalNormal(i);
                    hitCollider = state.GetContactColliderObject(i);
                }
            }
        }

        if (maxEnergy > 180f)
        {
            _pendingImpactEnergy = MathF.Max(_pendingImpactEnergy, maxEnergy);
            _pendingImpactPos = hitPos;
            _pendingImpactNormal = hitNormal;
            _pendingImpactCollider = hitCollider;
            _hasPendingImpact = true;
        }

        PrevLinearVelocity = state.LinearVelocity;
    }

    protected override void TickPropPhysics(float dt)
    {
        if (IsDetonated) return;

        if (_hasPendingImpact)
        {
            float energy = _pendingImpactEnergy;
            Vector3 pos = _pendingImpactPos;
            Vector3 normal = _pendingImpactNormal;
            GodotObject? collider = _pendingImpactCollider;
            _hasPendingImpact = false;
            _pendingImpactEnergy = 0f;
            _pendingImpactCollider = null;

            PlayMetalImpactAudio("steel", pos, energy * 0.06f, false);

            // If skittering at rocket speed into a building wall or debris chunk, smash it!
            if (_isSkittering && energy >= 450f && PropPhysicsUtil.HasPhysicsLayer(collider, PhysicsLayers.StaticStructure))
            {
                int nodeId = PropPhysicsUtil.TryResolveStructuralNodeId(collider, pos, normal);
                if (nodeId >= 0)
                {
                    float wallDmg = Math.Clamp(energy * 0.012f, 25f, 165f);
                    SandboxServices.Instance?.Structural?.ApplyDamage(nodeId, wallDmg, pos, -normal * 120f);
                }
            }
            else if (_isSkittering && energy >= 260f && collider is Node shardNode && PropPhysicsUtil.IsVoronoiShardCollider(collider))
            {
                float shardDmg = Math.Clamp(energy * 0.016f, 32f, 175f);
                SandboxServices.Instance?.Structural?.ApplyDamageToShardBody(shardNode, pos, shardDmg, 85f);
            }
            else if (!_isSkittering && energy >= 620f)
            {
                float dmg = (energy - 420f) * 0.035f;
                ApplyDamage(dmg, normal * 30f, pos);
            }
        }

        if (!_isSkittering && (CurrentHp <= 0f || AccumulatedHeat >= 1.0f))
        {
            BeginSkitter(Spec.SkitterSec > 0.05f ? Spec.SkitterSec : 1.45f);
        }

        if (_isSkittering)
        {
            _skitterElapsed += dt;
            _skitterRemaining -= dt;
            float progress = Math.Clamp(_skitterElapsed / MathF.Max(0.1f, _skitterDuration), 0f, 1f);

            // High-pressure jet thrust along local -Y (opposite the punctured +Y valve)
            // plus smooth harmonic chaos so the tank skitters & corkscrews dramatically!
            float t = _skitterElapsed;
            Vector3 localJetAxis = -GlobalBasis.Y.Normalized();
            Vector3 chaos = (
                GlobalBasis.X * MathF.Sin(t * 11.5f + _wobblePhaseA) +
                GlobalBasis.Z * MathF.Cos(t * 9.2f + _wobblePhaseB)
            ) * 0.34f;

            // Bias slightly horizontally if pointed straight into the sky or ground so it careens across buildings
            Vector3 thrustDir = (localJetAxis + chaos).Normalized();
            if (MathF.Abs(thrustDir.Y) > 0.78f)
            {
                Vector3 horiz = new Vector3(thrustDir.X, 0f, thrustDir.Z);
                if (horiz.LengthSquared() < 0.01f)
                    horiz = new Vector3(MathF.Cos(_wobblePhaseA), 0f, MathF.Sin(_wobblePhaseA));
                thrustDir = (horiz.Normalized() * 0.85f + Vector3.Up * 0.18f).Normalized();
            }

            float thrustMagnitude = Spec.SkitterThrust > 10f ? Spec.SkitterThrust : 2400f;
            Sleeping = false;
            ApplyCentralForce(thrustDir * thrustMagnitude);

            // Erratic angular tumble torque
            Vector3 tumbleTorque = new Vector3(
                MathF.Sin(t * 14.0f + _wobblePhaseA) * 210f,
                MathF.Cos(t * 10.5f + _wobblePhaseB) * 160f,
                MathF.Sin(t * 12.7f - _wobblePhaseA) * 210f
            );
            ApplyTorque(tumbleTorque);

            // Animate roaring exhaust flame plume
            if (_flameOuterMesh != null && _flameCoreMesh != null)
            {
                float flicker = 0.82f + 0.38f * MathF.Sin(t * 48.0f + _wobblePhaseA);
                _flameOuterMesh.Scale = new Vector3(flicker, 0.9f + 0.45f * flicker, flicker);
                _flameCoreMesh.Scale = new Vector3(0.95f * flicker, 0.85f + 0.35f * flicker, 0.95f * flicker);
            }

            if (_jetLight != null)
            {
                _jetLight.LightEnergy = 4.8f + 3.0f * MathF.Sin(t * 36.0f);
            }

            // Escalating pressure glow on vessel hull
            float pulse = 0.5f + 0.5f * MathF.Sin(t * Mathf.Lerp(6f, 22f, progress) * MathF.Tau);
            Color glowCol = new Color(1.0f, Mathf.Lerp(0.42f, 0.95f, progress), Mathf.Lerp(0.08f, 0.38f, progress));
            SetVisualEmissive(glowCol, Mathf.Lerp(0.7f, 5.2f, progress) * (0.45f + 0.55f * pulse));

            // Re-trigger skitter hiss sound midway through jetting
            _skitterAudioTimer -= dt;
            if (_skitterAudioTimer <= 0f && _skitterRemaining > 0.25f)
            {
                _skitterAudioTimer = 0.58f;
                SandboxServices.Instance?.Audio?.PlayFuelSkitter(GlobalPosition);
            }

            if (_skitterRemaining <= 0f)
            {
                Detonate();
            }
        }
        else if (AccumulatedHeat > 0.1f)
        {
            SetVisualEmissive(new Color(1.0f, 0.40f, 0.10f), Math.Clamp(AccumulatedHeat, 0f, 1f) * 1.1f);
        }
        else
        {
            SetVisualEmissive(Colors.Black, 0f);
        }
    }

    public override void ApplyBlast(BlastEvent blast)
    {
        if (IsDetonated || IsParkedInVoid) return;

        Vector3 origin = PropPhysicsUtil.ToGodot(blast.WorldOrigin);
        float dist = GlobalPosition.DistanceTo(origin);
        base.ApplyBlast(blast);

        if (CurrentHp <= 0f || AccumulatedHeat >= 1.0f)
        {
            // Keep dramatic skittering visible even in chain reactions (0.55s..1.45s)
            float skitterTime = Math.Clamp(0.55f + dist * 0.11f, 0.55f, Spec.SkitterSec > 0.1f ? Spec.SkitterSec : 1.45f);
            if (!_isSkittering)
                BeginSkitter(skitterTime);
            else
                _skitterRemaining = MathF.Min(_skitterRemaining, skitterTime);
        }
    }

    public override void ApplyDamage(float damage, Vector3 impulse, Vector3 hitPos)
    {
        base.ApplyDamage(damage, impulse, hitPos);
        if (CurrentHp <= 0f && !_isSkittering && !IsDetonated)
        {
            BeginSkitter(Spec.SkitterSec > 0.05f ? Spec.SkitterSec : 1.45f);
        }
    }

    public override void ApplyHeat(float heatAmount, Vector3 heatSourcePos)
    {
        base.ApplyHeat(heatAmount, heatSourcePos);
        if (AccumulatedHeat >= 1.0f && !_isSkittering && !IsDetonated)
        {
            BeginSkitter(Spec.SkitterSec > 0.05f ? Spec.SkitterSec : 1.45f);
        }
    }

    public void TriggerSkitter(float? customDurationSec = null)
    {
        if (IsDetonated) return;
        BeginSkitter(customDurationSec ?? (Spec.SkitterSec > 0.05f ? Spec.SkitterSec : 1.45f));
    }

    private void BeginSkitter(float durationSec)
    {
        if (_isSkittering || IsDetonated) return;
        _isSkittering = true;
        _skitterDuration = MathF.Max(0.2f, durationSec);
        _skitterRemaining = _skitterDuration;
        _skitterElapsed = 0f;
        _skitterAudioTimer = 0.58f;
        Sleeping = false;

        if (_exhaustRoot != null)
            _exhaustRoot.Visible = true;
        if (_jetParticles != null)
            _jetParticles.Emitting = true;

        // Kick tank onto an angled trajectory immediately so it skitters wildly across the arena
        float angle = (float)_rng.NextDouble() * MathF.Tau;
        Vector3 kickAxis = new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle));
        ApplyTorqueImpulse(kickAxis * 155f);
        ApplyCentralImpulse(new Vector3(-kickAxis.Z, 0.35f, kickAxis.X).Normalized() * 480f);

        SandboxServices.Instance?.Audio?.PlayFuelSkitter(GlobalPosition);
    }

    private void Detonate()
    {
        if (IsDetonated) return;
        IsDetonated = true;

        Vector3 pos = GlobalPosition;
        var services = SandboxServices.Instance;

        Vector3 basePos = pos - new Vector3(0f, Spec.Height * 0.5f, 0f);
        string payload = FormattableString.Invariant(
            $"{{\"prop\":\"{PropId}\",\"pos\":[{basePos.X:F3},{basePos.Y:F3},{basePos.Z:F3}],\"rot_deg\":{RotationDegrees.Y:F1}}}"
        );
        services?.TimeRewind?.RecordDiscreteEvent(RewindEventKind.PropExploded, PropBodyId, payload);

        OwnerManager?.SpawnBlastFlash(pos, Spec.BlastRadius, new Color(1.0f, 0.56f, 0.14f));

        services?.TriggerBlast(new BlastEvent(
            PropPhysicsUtil.ToSys(pos),
            Spec.BlastRadius,
            Spec.BlastImpulse,
            Spec.StructuralDamage,
            Spec.FireSplashRadius
        ));

        // Raycast straight down to place the burning fuel puddle flush on the baseplate or floor slab
        Vector3 puddlePos = ResolvePuddleGroundPos(pos);
        float puddleRadius = Spec.PuddleRadius > 0.5f ? Spec.PuddleRadius : 4.6f;
        float puddleDuration = Spec.PuddleDurationSec > 1.0f ? Spec.PuddleDurationSec : 16.0f;
        services?.ElementalFire?.SpawnBurningFuelPuddle(puddlePos, puddleRadius, puddleDuration);

        FinalizeDetonationCleanup();
    }

    private Vector3 ResolvePuddleGroundPos(Vector3 origin)
    {
        var world = GetWorld3D();
        if (world?.DirectSpaceState != null)
        {
            var query = PhysicsRayQueryParameters3D.Create(
                origin + Vector3.Up * 0.5f,
                origin + Vector3.Down * 18.0f,
                PhysicsLayers.Baseplate | PhysicsLayers.StaticStructure
            );
            var hit = world.DirectSpaceState.IntersectRay(query);
            if (hit.Count > 0)
            {
                Vector3 hp = (Vector3)hit["position"];
                return hp + Vector3.Up * 0.03f;
            }
        }
        return new Vector3(origin.X, MathF.Max(0.03f, origin.Y - Spec.Height * 0.45f), origin.Z);
    }
}
