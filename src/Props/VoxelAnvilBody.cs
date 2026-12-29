using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Props;

/// <summary>
/// Layer-5 Forged Cast-Iron / Steel Metal Anvil RigidBody3D (1,500 kg / 3,500 kg / 8,000 kg tiers).
/// - Uses a sculpted multi-part procedural London-pattern blacksmith anvil mesh inside VisualPivot
///   (flared heavy base, pinched concave waist, overhanging square heel, brushed steel top working face,
///   recessed dark hardy &amp; pritchel holes, and smooth lofted pointed bick/horn along +X).
/// - Uses an unscaled chamfered convex hull collider (NEVER scales RigidBody3D or CollisionShape3D).
/// - Performs true kinetic smash-through penetration against IVoxelSandboxEngine structures and dynamic
///   voxel islands, preserving remaining downward punch-through speed floor-by-floor.
/// - Continuously registers its real gravitational weight (Mass * 9.81 N) into the voxel structural
///   pressure solver when resting or moving slowly so overloaded roofs, beams, and bridges crack and cave.
/// </summary>
public partial class VoxelAnvilBody : InteractivePropBody
{
    public const float DefaultMassKg = 3500f;
    public const float BaseWidthX = 1.55f;
    public const float BaseHeightY = 0.96f;
    public const float BaseDepthZ = 0.96f;
    public const float BaseChamfer = 0.14f;
    public const float BaseFootprintRadius = 0.95f;

    private const float MinPenetrationSpeedMps = 3.2f;
    private const float RestingMaxSpeedMps = 4.0f;
    private const float RestingMinY = 0.35f;
    private const float GravityMps2 = 9.81f;

    private readonly struct ContactStrike
    {
        public readonly GodotObject? Collider;
        public readonly Vector3 Position;
        public readonly Vector3 Normal;
        public readonly float ContactSpeed;
        public readonly float ImpactSpeedY;
        public readonly float KineticEnergy;

        public ContactStrike(
            GodotObject? collider,
            Vector3 pos,
            Vector3 normal,
            float contactSpeed,
            float impactSpeedY,
            float kineticEnergy)
        {
            Collider = collider;
            Position = pos;
            Normal = normal;
            ContactSpeed = contactSpeed;
            ImpactSpeedY = impactSpeedY;
            KineticEnergy = kineticEnergy;
        }
    }

    private readonly List<ContactStrike> _pendingStrikes = new(12);
    private readonly HashSet<int> _recentLegacyNodes = new();
    private readonly HashSet<ulong> _recentCrushedProps = new();

    private CollisionShape3D? _collider;
    private float _configuredMassKg = DefaultMassKg;
    private float _sizeScale = 1.0f;
    private float _widthX = BaseWidthX;
    private float _heightY = BaseHeightY;
    private float _depthZ = BaseDepthZ;
    private float _footprintRadius = BaseFootprintRadius;

    private float _peakPreImpactDownSpeed;
    private float _legacyDamageCooldown;
    private float _crushPropCooldown;
    private float _hitstopCooldown;
    private float _floorCountCooldown;
    private float _lastFloorBreakY = float.PositiveInfinity;

    public float ConfiguredMassKg => _configuredMassKg;
    public Vector3 AnvilSizeMeters => new(_widthX, _heightY, _depthZ);
    public Vector3 AnvilHalfExtents => new(_widthX * 0.5f, _heightY * 0.5f, _depthZ * 0.5f);
    public float FootprintRadiusMeters => _footprintRadius;
    public int FloorsPenetrated { get; private set; }
    public int TotalVoxelsBroken { get; private set; }

    /// <summary>
    /// Computes the uniform visual &amp; convex-hull scale factor for a requested anvil mass.
    /// Exact 1.00x at 3,500 kg (1.55m x 0.96m x 0.96m); ~0.79x at 1,500 kg; ~1.26x at 8,000 kg.
    /// </summary>
    public static float ComputeSizeScale(float massKg)
    {
        float clamped = Math.Clamp(massKg, 200f, 50000f);
        return Math.Clamp(MathF.Pow(clamped / DefaultMassKg, 0.28f), 0.78f, 1.38f);
    }

    /// <summary>
    /// Returns the unscaled world dimensions (widthX, heightY, depthZ) of an anvil of the given mass.
    /// </summary>
    public static Vector3 ComputeAnvilSize(float massKg)
    {
        float s = ComputeSizeScale(massKg);
        return new Vector3(BaseWidthX * s, BaseHeightY * s, BaseDepthZ * s);
    }

    /// <summary>
    /// Configures the anvil's physical mass (e.g., 1500f, 3500f, or 8000f kg), regenerates its unscaled
    /// chamfered convex hull collider, updates its lowered center of mass, and rebuilds the sculpted
    /// procedural forged-iron mesh inside VisualPivot. Safe to call before or after Initialize().
    /// </summary>
    public void ConfigureAnvilMass(float massKg)
    {
        float clampedMass = Math.Clamp(massKg, 200f, 50000f);
        float prevHeight = _heightY;

        _configuredMassKg = clampedMass;
        _sizeScale = ComputeSizeScale(clampedMass);
        _widthX = BaseWidthX * _sizeScale;
        _heightY = BaseHeightY * _sizeScale;
        _depthZ = BaseDepthZ * _sizeScale;
        _footprintRadius = BaseFootprintRadius * _sizeScale;

        Mass = _configuredMassKg;
        CenterOfMassMode = CenterOfMassModeEnum.Custom;
        CenterOfMass = new Vector3(0f, -_heightY * 0.12f, 0f);

        // If already initialized in tree, update collider shape and visual mesh in-place (NEVER scale body/collider!)
        if (_collider != null && GodotObject.IsInstanceValid(_collider))
        {
            _collider.Shape = PropPhysicsUtil.CreateChamferedBlockConvexShape(
                _widthX,
                _heightY,
                _depthZ,
                chamfer: BaseChamfer * _sizeScale
            );

            // Prevent floor interpenetration if resized upwards immediately after spawning near a surface
            if (_heightY > prevHeight && LinearVelocity.LengthSquared() < 0.25f)
            {
                GlobalPosition += new Vector3(0f, (_heightY - prevHeight) * 0.5f, 0f);
            }
        }

        if (VisualPivot != null && GodotObject.IsInstanceValid(VisualPivot))
        {
            RebuildProceduralAnvilVisuals();
        }
    }

    /// <summary>
    /// Convenience alias for <see cref="ConfigureAnvilMass(float)"/>.
    /// </summary>
    public void SetMassTier(float massKg) => ConfigureAnvilMass(massKg);

    protected override void BuildColliderAndVisuals()
    {
        // Solid cast-iron anvil: indestructible, zero tunneling via Cast-Motion CCD, heavy grip, minimal bounce
        CurrentHp = MathF.Max(9999f, Spec?.BaseHp ?? 9999f);
        ContinuousCd = true;
        LinearDamp = 0.03f;
        AngularDamp = 0.30f;
        PhysicsMaterialOverride = new PhysicsMaterial
        {
            Friction = 0.88f,
            Bounce = 0.04f
        };

        // Ensure unscaled transform invariants on RigidBody3D and CollisionShape3D
        Scale = Vector3.One;
        VisualPivot.Scale = Vector3.One;

        _sizeScale = ComputeSizeScale(_configuredMassKg);
        _widthX = BaseWidthX * _sizeScale;
        _heightY = BaseHeightY * _sizeScale;
        _depthZ = BaseDepthZ * _sizeScale;
        _footprintRadius = BaseFootprintRadius * _sizeScale;

        Mass = _configuredMassKg;
        CenterOfMassMode = CenterOfMassModeEnum.Custom;
        CenterOfMass = new Vector3(0f, -_heightY * 0.12f, 0f);

        var shape = PropPhysicsUtil.CreateChamferedBlockConvexShape(
            _widthX,
            _heightY,
            _depthZ,
            chamfer: BaseChamfer * _sizeScale
        );
        _collider = new CollisionShape3D
        {
            Name = "AnvilChamferedConvexCollider",
            Shape = shape,
            Scale = Vector3.One
        };
        AddChild(_collider);

        RebuildProceduralAnvilVisuals();
    }

    private void RebuildProceduralAnvilVisuals()
    {
        foreach (Node child in VisualPivot.GetChildren())
        {
            VisualPivot.RemoveChild(child);
            child.QueueFree();
        }
        EmissiveMaterials.Clear();

        float s = _sizeScale;

        // Hammered dark forged cast-iron PBR material (#2A2F36, metallic 0.86, roughness 0.36)
        var castIronMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#2A2F36"),
            Metallic = 0.86f,
            Roughness = 0.36f
        };
        EmissiveMaterials.Add(castIronMat);

        // Subtle darker forged iron for cast recesses and side reliefs
        var darkForgedMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#1D2127"),
            Metallic = 0.80f,
            Roughness = 0.44f
        };

        // Hardened brushed specular steel top working face (#525860, metallic 0.92, roughness 0.24)
        var steelFaceMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#525860"),
            Metallic = 0.92f,
            Roughness = 0.24f
        };
        EmissiveMaterials.Add(steelFaceMat);

        // Forged horn steel (slightly warmer hammered sheen transitioning into tip)
        var hornSteelMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#444A52"),
            Metallic = 0.90f,
            Roughness = 0.28f
        };
        EmissiveMaterials.Add(hornSteelMat);

        // Dark recessed hardy & pritchel holes
        var holeMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#0D1014"),
            Metallic = 0.35f,
            Roughness = 0.84f
        };

        // 1. Sculpted Cast-Iron Main Body (flared foot + bevel skirt + concave pinched waist + upper chest + cantilevered heel)
        var bodyMesh = BuildSculptedAnvilBodyMesh(s);
        VisualPivot.AddChild(new MeshInstance3D
        {
            Name = "AnvilCastIronBody",
            Mesh = bodyMesh,
            MaterialOverride = castIronMat
        });

        // 2. Four Forged Base Corner Feet & Side Waist Structural Bosses (cast-iron silhouette detail)
        var detailMesh = BuildBaseLugsAndWaistDetailMesh(s);
        VisualPivot.AddChild(new MeshInstance3D
        {
            Name = "AnvilCastDetails",
            Mesh = detailMesh,
            MaterialOverride = darkForgedMat
        });

        // 3. Hardened Brushed Steel Working Top Face Plate + Step Table Top
        var topFaceMesh = BuildHardenedTopFaceMesh(s);
        VisualPivot.AddChild(new MeshInstance3D
        {
            Name = "AnvilHardenedTopFace",
            Mesh = topFaceMesh,
            MaterialOverride = steelFaceMat
        });

        // 4. Tapered Pointed Bick / Horn on +X (smooth multi-ring elliptical loft sweeping up to a forged point)
        var hornMesh = BuildTaperedHornMesh(s);
        VisualPivot.AddChild(new MeshInstance3D
        {
            Name = "AnvilPointedHorn",
            Mesh = hornMesh,
            MaterialOverride = hornSteelMat
        });

        // 5. Recessed Dark Square Hardy Hole & Round Pritchel Hole on the heel end of the working face
        var hardyHole = new MeshInstance3D
        {
            Name = "HardyHole",
            Mesh = new BoxMesh { Size = new Vector3(0.115f * s, 0.018f * s, 0.115f * s) },
            Position = new Vector3(-0.52f * s, 0.474f * s, 0f),
            MaterialOverride = holeMat
        };
        VisualPivot.AddChild(hardyHole);

        var pritchelHole = new MeshInstance3D
        {
            Name = "PritchelHole",
            Mesh = new CylinderMesh
            {
                TopRadius = 0.036f * s,
                BottomRadius = 0.036f * s,
                Height = 0.018f * s,
                RadialSegments = 12
            },
            Position = new Vector3(-0.33f * s, 0.474f * s, 0.11f * s),
            MaterialOverride = holeMat
        };
        VisualPivot.AddChild(pritchelHole);
    }

    public override void _IntegrateForces(PhysicsDirectBodyState3D state)
    {
        if (IsDetonated || IsParkedInVoid) return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            PrevLinearVelocity = state.LinearVelocity;
            return;
        }

        float prevDownSpeed = MathF.Max(0f, -PrevLinearVelocity.Y);
        float currDownSpeed = MathF.Max(0f, -state.LinearVelocity.Y);
        float deltaSpeed = (state.LinearVelocity - PrevLinearVelocity).Length();

        int contacts = state.GetContactCount();
        if (contacts > 0)
        {
            for (int i = 0; i < contacts; i++)
            {
                Vector3 normal = state.GetContactLocalNormal(i);
                Vector3 pos = state.GetContactColliderPosition(i);
                GodotObject? collider = state.GetContactColliderObject(i);

                float closingSpeed = MathF.Max(0f, -PrevLinearVelocity.Dot(normal));
                float impSpeed = state.GetContactImpulse(i).Length() / MathF.Max(1f, Mass);
                float contactSpeed = MathF.Max(closingSpeed, MathF.Max(impSpeed, deltaSpeed * 0.85f));
                float impactSpeedY = MathF.Max(prevDownSpeed, MathF.Max(currDownSpeed, normal.Y > 0.25f ? closingSpeed : 0f));

                if (currDownSpeed >= MinPenetrationSpeedMps || prevDownSpeed >= MinPenetrationSpeedMps || contactSpeed >= MinPenetrationSpeedMps)
                {
                    float effSpeed = MathF.Max(contactSpeed, impactSpeedY);
                    float kineticEnergy = 0.5f * Mass * effSpeed * effSpeed;
                    _pendingStrikes.Add(new ContactStrike(collider, pos, normal, contactSpeed, impactSpeedY, kineticEnergy));
                    if (impactSpeedY > _peakPreImpactDownSpeed)
                        _peakPreImpactDownSpeed = impactSpeedY;
                }
            }
        }

        PrevLinearVelocity = state.LinearVelocity;
    }

    protected override void TickPropPhysics(float dt)
    {
        if (IsDetonated || IsParkedInVoid) return;

        if (_legacyDamageCooldown > 0f)
        {
            _legacyDamageCooldown -= dt;
            if (_legacyDamageCooldown <= 0f)
                _recentLegacyNodes.Clear();
        }

        if (_crushPropCooldown > 0f)
        {
            _crushPropCooldown -= dt;
            if (_crushPropCooldown <= 0f)
                _recentCrushedProps.Clear();
        }

        if (_hitstopCooldown > 0f)
            _hitstopCooldown = MathF.Max(0f, _hitstopCooldown - dt);

        if (_floorCountCooldown > 0f)
            _floorCountCooldown = MathF.Max(0f, _floorCountCooldown - dt);

        var services = SandboxServices.Instance;
        var structural = services?.Structural;
        var voxelEngine = structural as IVoxelSandboxEngine;

        Vector3 footCenterWorld = new(GlobalPosition.X, GlobalPosition.Y - _heightY * 0.5f, GlobalPosition.Z);

        // 1. TRUE KINETIC SMASH-THROUGH PENETRATION & PROP CRUSHING
        if (_pendingStrikes.Count > 0)
        {
            ProcessPendingStrikes(services, structural, voxelEngine, footCenterWorld);
        }

        // 2. CONTINUOUS STATIC WEIGHT & PRESSURE REGISTRATION (34.3 kN @ 3.5t, 78.5 kN @ 8.0t)
        if (voxelEngine != null && GlobalPosition.Y > RestingMinY && LinearVelocity.Length() < RestingMaxSpeedMps)
        {
            float weightNewtons = Mass * GravityMps2;
            voxelEngine.RegisterExternalWeightLoad(footCenterWorld, _footprintRadius, weightNewtons);
        }

        // 3. Subtle dull-red heat glow only if heated intensely by sustained flames
        if (AccumulatedHeat > 3.5f)
        {
            float heatNorm = Math.Clamp((AccumulatedHeat - 3.5f) / 6.0f, 0f, 0.75f);
            SetVisualEmissive(new Color(0.95f, 0.24f, 0.05f), heatNorm);
        }
        else
        {
            SetVisualEmissive(Colors.Black, 0f);
        }
    }

    private void ProcessPendingStrikes(
        SandboxServices? services,
        IStructuralEngine? structural,
        IVoxelSandboxEngine? voxelEngine,
        Vector3 footCenterWorld)
    {
        float strongestContactSpeed = 0f;
        float strongestImpactSpeedY = MathF.Max(_peakPreImpactDownSpeed, MathF.Max(0f, -LinearVelocity.Y));
        float strongestEnergy = 0f;
        Vector3 strongestPos = footCenterWorld;
        bool hitVoxelOrStructure = false;
        bool hitDynamicDebris = false;
        bool crushedProp = false;

        foreach (var strike in _pendingStrikes)
        {
            if (strike.ContactSpeed > strongestContactSpeed)
            {
                strongestContactSpeed = strike.ContactSpeed;
                strongestEnergy = MathF.Max(strongestEnergy, strike.KineticEnergy);
                strongestPos = strike.Position;
            }
            if (strike.ImpactSpeedY > strongestImpactSpeedY)
            {
                strongestImpactSpeedY = strike.ImpactSpeedY;
                strongestEnergy = MathF.Max(strongestEnergy, strike.KineticEnergy);
            }

            // Crush / immediately detonate struck interactive props (like ExplosiveBarrelBody)
            if (strike.Collider is InteractivePropBody otherProp && otherProp != this)
            {
                if (otherProp is not VoxelAnvilBody && otherProp is not DropWeightBody)
                {
                    ulong oid = otherProp.GetInstanceId();
                    if (_recentCrushedProps.Add(oid))
                    {
                        Vector3 crushImpulse = (-strike.Normal + Vector3.Down * 0.5f).Normalized() *
                                               Math.Clamp(strike.ContactSpeed * Mass * 0.04f, 80f, 1200f);
                        float crushDmg = MathF.Max(otherProp.Spec.BaseHp * 4.5f, (strike.KineticEnergy / 1000f) * 2.2f);

                        if (otherProp is ExplosiveBarrelBody barrel)
                        {
                            // Trigger rapid immediate crush-detonation before ApplyDamage latches slow 1.5s cook-off
                            barrel.TriggerCookOff(0.12f);
                            barrel.ApplyDamage(crushDmg, crushImpulse, strike.Position);
                        }
                        else
                        {
                            otherProp.ApplyDamage(crushDmg, crushImpulse, strike.Position);
                        }

                        crushedProp = true;
                    }
                }
                continue;
            }

            bool isStaticStruct = PropPhysicsUtil.HasPhysicsLayer(strike.Collider, PhysicsLayers.StaticStructure);
            bool isDynamicIsland = PropPhysicsUtil.HasPhysicsLayer(strike.Collider, PhysicsLayers.CompoundIsland) ||
                                   PropPhysicsUtil.IsVoronoiShardCollider(strike.Collider);

            if (isStaticStruct)
                hitVoxelOrStructure = true;
            if (isDynamicIsland)
                hitDynamicDebris = true;

            // Legacy IStructuralEngine fallback when voxelEngine is not active
            if (voxelEngine == null && structural != null)
            {
                float legacyDmg = (strike.KineticEnergy / 1000.0f) * 1.85f;
                Vector3 crushImpulse = (-strike.Normal + Vector3.Down * 0.45f).Normalized() * (strike.ContactSpeed * Mass * 0.04f);

                if (isStaticStruct)
                {
                    int nodeId = PropPhysicsUtil.TryResolveStructuralNodeId(strike.Collider, strike.Position, strike.Normal);
                    if (nodeId >= 0 && _recentLegacyNodes.Add(nodeId))
                    {
                        structural.ApplyDamage(nodeId, legacyDmg, strike.Position, crushImpulse);
                    }
                }
                else if (isDynamicIsland && strike.Collider is Node shardNode)
                {
                    float shardForce = Math.Clamp(strike.ContactSpeed * Mass * 0.032f, 45f, 420f);
                    structural.ApplyDamageToShardBody(shardNode, strike.Position, legacyDmg * 1.2f, shardForce);
                }
            }
        }

        _pendingStrikes.Clear();
        _peakPreImpactDownSpeed = 0f;
        _legacyDamageCooldown = 0.08f;
        _crushPropCooldown = 0.14f;

        bool descendingOrFastImpact = LinearVelocity.Y < -MinPenetrationSpeedMps ||
                                      strongestImpactSpeedY >= MinPenetrationSpeedMps ||
                                      strongestContactSpeed >= MinPenetrationSpeedMps;

        int voxelsBroken = 0;
        bool penetratedStructure = false;

        // Voxel smash-through penetration against StaticStructure or CompoundIsland/VoronoiShard
        if (voxelEngine != null && (hitVoxelOrStructure || hitDynamicDebris) && descendingOrFastImpact)
        {
            float impactSpeedY = MathF.Max(strongestImpactSpeedY, strongestContactSpeed);

            // Project the rotated chamfered convex hull onto world XZ (+0.08m clearance) so a yawed/tilted anvil
            // punches a tight opening wide enough for its full iron body without inflating voxel fracture count!
            Basis b = GlobalTransform.Basis;
            Vector3 localHalf = AnvilHalfExtents;
            float worldHalfX = MathF.Abs(b.X.X) * localHalf.X + MathF.Abs(b.Y.X) * localHalf.Y + MathF.Abs(b.Z.X) * localHalf.Z + 0.08f;
            float worldHalfZ = MathF.Abs(b.X.Z) * localHalf.X + MathF.Abs(b.Y.Z) * localHalf.Y + MathF.Abs(b.Z.Z) * localHalf.Z + 0.08f;
            Vector3 worldPunchHalfExtents = new(worldHalfX, localHalf.Y, worldHalfZ);

            bool broke = voxelEngine.ApplyAnvilPenetration(
                footCenterWorld,
                worldPunchHalfExtents,
                Mass,
                impactSpeedY,
                out float remainingSpeedY,
                out voxelsBroken
            );

            if (voxelsBroken > 0)
            {
                penetratedStructure = true;
                TotalVoxelsBroken += voxelsBroken;

                if (_floorCountCooldown <= 0f || MathF.Abs(footCenterWorld.Y - _lastFloorBreakY) >= 1.1f)
                {
                    FloorsPenetrated++;
                    _lastFloorBreakY = footCenterWorld.Y;
                    _floorCountCooldown = 0.16f;
                }

                // Preserve real remaining downward punch-through speed smoothly so the anvil smashes floor-by-floor!
                float clampedRemainY = MathF.Max(0f, remainingSpeedY);
                if (broke && clampedRemainY >= 2.5f && GlobalPosition.Y > 1.2f)
                {
                    // Clear minor static contact overlap on newly opened floor holes so Jolt continues clean descent
                    GlobalPosition += new Vector3(0f, -0.14f, 0f);
                }
                LinearVelocity = new Vector3(
                    LinearVelocity.X * 0.72f,
                    -clampedRemainY,
                    LinearVelocity.Z * 0.72f
                );
                AngularVelocity *= 0.45f;
                PrevLinearVelocity = LinearVelocity;
                Sleeping = false;
            }
            else if (broke)
            {
                penetratedStructure = true;
            }

            // Also crush loose dynamic shards underneath when smashing through dynamic islands/debris
            if (hitDynamicDebris && impactSpeedY >= 4.0f)
            {
                float debrisDmg = (strongestEnergy / 1000.0f) * 1.6f;
                float debrisImpulse = Math.Clamp(impactSpeedY * Mass * 0.032f, 45f, 380f);
                voxelEngine.ApplyDamageToDebrisAt(footCenterWorld, _footprintRadius * 1.15f, debrisDmg, debrisImpulse, impactSpeedY >= 13.0f);
            }
        }
        else if (voxelEngine == null && structural != null && (hitVoxelOrStructure || hitDynamicDebris) && descendingOrFastImpact)
        {
            // Legacy fallback debris crush + momentum preservation
            float footDmg = (strongestEnergy / 1000.0f) * 1.75f;
            float footImpulse = Math.Clamp(strongestImpactSpeedY * Mass * 0.035f, 45f, 380f);
            int crushedDebris = structural.ApplyDamageToDebrisAt(footCenterWorld, _footprintRadius * 1.25f, footDmg, footImpulse, strongestImpactSpeedY >= 13.0f);
            if (crushedDebris > 0 || hitVoxelOrStructure)
            {
                penetratedStructure = true;
                if (strongestImpactSpeedY >= 7.5f && LinearVelocity.Y > -strongestImpactSpeedY * 0.48f)
                {
                    LinearVelocity = new Vector3(LinearVelocity.X * 0.72f, -strongestImpactSpeedY * 0.56f, LinearVelocity.Z * 0.72f);
                    PrevLinearVelocity = LinearVelocity;
                }
            }
        }

        // Audio, dust plume, micro-hitstop, and camera trauma feedback
        float effImpactSpeed = MathF.Max(strongestImpactSpeedY, strongestContactSpeed);
        if (effImpactSpeed >= MinPenetrationSpeedMps || penetratedStructure || crushedProp)
        {
            float massFactor = Math.Clamp(Mass / DefaultMassKg, 0.65f, 1.85f);
            float traumaBase = (effImpactSpeed / 20.0f) * (0.72f + 0.28f * massFactor);
            if (penetratedStructure)
                traumaBase += Math.Clamp(voxelsBroken * 0.0025f, 0.08f, 0.26f);
            services?.Camera?.AddTrauma(Math.Clamp(traumaBase, 0.14f, 0.92f));

            // Subtle architectural impact dust plume
            if (effImpactSpeed >= 5.2f || voxelsBroken >= 8)
            {
                float plumeRadius = Math.Clamp(_footprintRadius * (penetratedStructure ? 1.75f : 1.25f), 1.4f, 3.6f);
                float plumeIntensity = Math.Clamp(
                    (effImpactSpeed / 16.0f) * (penetratedStructure ? 0.95f : 0.55f),
                    0.35f,
                    1.25f
                );
                services?.ElementalFire?.SpawnDustPlume(
                    strongestPos,
                    plumeRadius,
                    plumeIntensity,
                    new Color(0.72f, 0.68f, 0.63f)
                );
            }

            // Micro-hitstop on huge high-energy structural smashes (cooldown-guarded so multi-floor runs stay fluid)
            if (_hitstopCooldown <= 0f &&
                ((voxelsBroken >= 28 && effImpactSpeed >= 8.5f) || (penetratedStructure && effImpactSpeed >= 13.5f)))
            {
                services?.TriggerMicroHitstop(0.032f);
                _hitstopCooldown = 0.24f;
            }

            // Heavy metallic anvil crash audio + masonry crunch on voxel break
            float audioEnergy = MathF.Max(45f, strongestEnergy * 0.0024f);
            PlayMetalImpactAudio("steel", strongestPos, audioEnergy, penetratedStructure);
            if (voxelsBroken >= 10)
            {
                services?.Audio?.PlayImpact(
                    new ImpactAudioEvent("concrete", PropPhysicsUtil.ToSys(strongestPos), Math.Clamp(audioEnergy * 0.78f, 35f, 180f), true)
                );
            }
        }
    }

    public override void ApplyDamage(float damage, Vector3 impulse, Vector3 hitPos)
    {
        // Forged cast-iron anvil never shatters or detonates — absorbs shock with authentic metallic inertia.
        if (impulse.LengthSquared() > 4f)
        {
            Sleeping = false;
            ApplyCentralImpulse(impulse * 0.25f);
        }
    }

    public override BlueprintPropEntry ToBlueprintEntry()
    {
        Vector3 basePos = GlobalPosition - new Vector3(0f, _heightY * 0.5f, 0f);
        return new BlueprintPropEntry
        {
            Pos = [MathF.Round(basePos.X, 3), MathF.Round(basePos.Y, 3), MathF.Round(basePos.Z, 3)],
            RotDeg = MathF.Round(RotationDegrees.Y, 1),
            Prop = PropId
        };
    }

    // -------------------------------------------------------------------------
    // Procedural Studio Forged-Iron London-Pattern Anvil Geometry Builders
    // -------------------------------------------------------------------------

    private static ArrayMesh BuildSculptedAnvilBodyMesh(float s)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // 1. Heavy flared bottom plinth (Y: -0.48s -> -0.35s)
        AppendTaperedFrustum(
            st,
            y0: -0.48f * s, minX0: -0.56f * s, maxX0: 0.50f * s, minZ0: -0.45f * s, maxZ0: 0.45f * s,
            y1: -0.35f * s, minX1: -0.53f * s, maxX1: 0.47f * s, minZ1: -0.42f * s, maxZ1: 0.42f * s,
            capBottom: true, capTop: false
        );

        // 2. Sloped foot bevel shoulder (Y: -0.35s -> -0.22s)
        AppendTaperedFrustum(
            st,
            y0: -0.35f * s, minX0: -0.53f * s, maxX0: 0.47f * s, minZ0: -0.42f * s, maxZ0: 0.42f * s,
            y1: -0.22f * s, minX1: -0.35f * s, maxX1: 0.30f * s, minZ1: -0.27f * s, maxZ1: 0.27f * s,
            capBottom: false, capTop: false
        );

        // 3. Pinched concave lower waist (Y: -0.22s -> -0.02s)
        AppendTaperedFrustum(
            st,
            y0: -0.22f * s, minX0: -0.35f * s, maxX0: 0.30f * s, minZ0: -0.27f * s, maxZ0: 0.27f * s,
            y1: -0.02f * s, minX1: -0.29f * s, maxX1: 0.25f * s, minZ1: -0.22f * s, maxZ1: 0.22f * s,
            capBottom: false, capTop: false
        );

        // 4. Flaring upper chest into top block (Y: -0.02s -> +0.20s)
        AppendTaperedFrustum(
            st,
            y0: -0.02f * s, minX0: -0.29f * s, maxX0: 0.25f * s, minZ0: -0.22f * s, maxZ0: 0.22f * s,
            y1:  0.20f * s, minX1: -0.42f * s, maxX1: 0.36f * s, minZ1: -0.35f * s, maxZ1: 0.35f * s,
            capBottom: false, capTop: false
        );

        // 5. Thick main working block body under the steel plate (Y: +0.20s -> +0.42s)
        AppendTaperedFrustum(
            st,
            y0:  0.20f * s, minX0: -0.42f * s, maxX0: 0.36f * s, minZ0: -0.35f * s, maxZ0: 0.35f * s,
            y1:  0.42f * s, minX1: -0.43f * s, maxX1: 0.35f * s, minZ1: -0.38f * s, maxZ1: 0.38f * s,
            capBottom: false, capTop: true
        );

        // 6. Cantilevered Square Heel extending to -X with sloped underside (X: -0.75s -> -0.41s)
        AppendSlopedHeel(st, s);

        // 7. Forward cutting step / table collar between main block and horn (X: +0.34s -> +0.47s)
        AppendTaperedFrustum(
            st,
            y0:  0.22f * s, minX0: 0.34f * s, maxX0: 0.46f * s, minZ0: -0.27f * s, maxZ0: 0.27f * s,
            y1:  0.41f * s, minX1: 0.34f * s, maxX1: 0.47f * s, minZ1: -0.29f * s, maxZ1: 0.29f * s,
            capBottom: true, capTop: true
        );

        return st.Commit();
    }

    private static ArrayMesh BuildBaseLugsAndWaistDetailMesh(float s)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // Subtle flared cast-iron corner foot pads at the 4 corners of the base
        float[] cx = [-0.52f * s, 0.46f * s];
        float[] cz = [-0.41f * s, 0.41f * s];
        foreach (float x in cx)
        {
            foreach (float z in cz)
            {
                AppendBoxSolid(st, new Vector3(x, -0.435f * s, z), new Vector3(0.16f * s, 0.09f * s, 0.14f * s));
            }
        }

        // Molded cast-iron weight band ribs along +/-Z waist sides
        AppendBoxSolid(st, new Vector3(-0.03f * s, -0.02f * s,  0.235f * s), new Vector3(0.42f * s, 0.065f * s, 0.035f * s));
        AppendBoxSolid(st, new Vector3(-0.03f * s, -0.02f * s, -0.235f * s), new Vector3(0.42f * s, 0.065f * s, 0.035f * s));

        return st.Commit();
    }

    private static ArrayMesh BuildHardenedTopFaceMesh(float s)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // Main hardened brushed-steel working face plate with subtle chamfered top lip (Y: +0.42s -> +0.48s)
        AppendTaperedFrustum(
            st,
            y0: 0.42f * s, minX0: -0.755f * s, maxX0: 0.355f * s, minZ0: -0.395f * s, maxZ0: 0.395f * s,
            y1: 0.468f * s, minX1: -0.755f * s, maxX1: 0.355f * s, minZ1: -0.395f * s, maxZ1: 0.395f * s,
            capBottom: true, capTop: false
        );
        AppendTaperedFrustum(
            st,
            y0: 0.468f * s, minX0: -0.755f * s, maxX0: 0.355f * s, minZ0: -0.395f * s, maxZ0: 0.395f * s,
            y1: 0.480f * s, minX1: -0.740f * s, maxX1: 0.342f * s, minZ1: -0.380f * s, maxZ1: 0.380f * s,
            capBottom: false, capTop: true
        );

        // Brushed steel cap on the step / cutting table just ahead of the face
        AppendBoxSolid(st, new Vector3(0.405f * s, 0.418f * s, 0f), new Vector3(0.125f * s, 0.024f * s, 0.58f * s));

        return st.Commit();
    }

    private static ArrayMesh BuildTaperedHornMesh(float s)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // 6 elliptical cross-section rings lofted along +X from X = +0.42s to pointed tip X = +0.775s
        // Top crest stays nearly flush while bottom belly curves upward into an authentic blacksmith bick/horn.
        const int sides = 14;
        ReadOnlySpan<(float x, float cy, float ry, float rz)> rings =
        [
            (0.420f * s, 0.295f * s, 0.120f * s, 0.245f * s),
            (0.500f * s, 0.315f * s, 0.102f * s, 0.195f * s),
            (0.585f * s, 0.338f * s, 0.080f * s, 0.140f * s),
            (0.665f * s, 0.360f * s, 0.056f * s, 0.090f * s),
            (0.730f * s, 0.376f * s, 0.034f * s, 0.050f * s),
            (0.775f * s, 0.386f * s, 0.016f * s, 0.020f * s)
        ];

        Vector3 hornAxisCenter = new(0.58f * s, 0.34f * s, 0f);

        for (int r = 0; r < rings.Length - 1; r++)
        {
            var a = rings[r];
            var b = rings[r + 1];
            Vector3 segCenter = new((a.x + b.x) * 0.5f, (a.cy + b.cy) * 0.5f, 0f);

            for (int i = 0; i < sides; i++)
            {
                float ang0 = (MathF.Tau * i) / sides;
                float ang1 = (MathF.Tau * (i + 1)) / sides;

                Vector3 p00 = new(a.x, a.cy + MathF.Sin(ang0) * a.ry, MathF.Cos(ang0) * a.rz);
                Vector3 p01 = new(a.x, a.cy + MathF.Sin(ang1) * a.ry, MathF.Cos(ang1) * a.rz);
                Vector3 p11 = new(b.x, b.cy + MathF.Sin(ang1) * b.ry, MathF.Cos(ang1) * b.rz);
                Vector3 p10 = new(b.x, b.cy + MathF.Sin(ang0) * b.ry, MathF.Cos(ang0) * b.rz);

                AppendQuadOutward(st, p00, p01, p11, p10, segCenter);
            }
        }

        // Blunt forged tip cap on +X
        var tip = rings[^1];
        Vector3 tipCenter = new(tip.x + 0.010f * s, tip.cy, 0f);
        for (int i = 0; i < sides; i++)
        {
            float ang0 = (MathF.Tau * i) / sides;
            float ang1 = (MathF.Tau * (i + 1)) / sides;
            Vector3 p0 = new(tip.x, tip.cy + MathF.Sin(ang0) * tip.ry, MathF.Cos(ang0) * tip.rz);
            Vector3 p1 = new(tip.x, tip.cy + MathF.Sin(ang1) * tip.ry, MathF.Cos(ang1) * tip.rz);
            AppendTriOutward(st, tipCenter, p0, p1, hornAxisCenter);
        }

        return st.Commit();
    }

    private static void AppendSlopedHeel(SurfaceTool st, float s)
    {
        float xInner = -0.41f * s;
        float xOuter = -0.75f * s;
        float yTop = 0.42f * s;
        float yInnerBot = 0.20f * s;
        float yOuterBot = 0.305f * s;
        float hz = 0.375f * s;

        Vector3 iB0 = new(xInner, yInnerBot, -hz);
        Vector3 iB1 = new(xInner, yInnerBot,  hz);
        Vector3 iT1 = new(xInner, yTop,       hz);
        Vector3 iT0 = new(xInner, yTop,      -hz);

        Vector3 oB0 = new(xOuter, yOuterBot, -hz);
        Vector3 oB1 = new(xOuter, yOuterBot,  hz);
        Vector3 oT1 = new(xOuter, yTop,       hz);
        Vector3 oT0 = new(xOuter, yTop,      -hz);

        Vector3 center = new((xInner + xOuter) * 0.5f, (yTop + yInnerBot) * 0.5f, 0f);

        // Top, sloped bottom, outer -X end, +Z side, -Z side
        AppendQuadOutward(st, oT0, iT0, iT1, oT1, center);
        AppendQuadOutward(st, oB1, iB1, iB0, oB0, center);
        AppendQuadOutward(st, oB0, oT0, oT1, oB1, center);
        AppendQuadOutward(st, oB1, oT1, iT1, iB1, center);
        AppendQuadOutward(st, iB0, iT0, oT0, oB0, center);
    }

    private static void AppendTaperedFrustum(
        SurfaceTool st,
        float y0, float minX0, float maxX0, float minZ0, float maxZ0,
        float y1, float minX1, float maxX1, float minZ1, float maxZ1,
        bool capBottom, bool capTop)
    {
        Vector3 b0 = new(minX0, y0, minZ0);
        Vector3 b1 = new(maxX0, y0, minZ0);
        Vector3 b2 = new(maxX0, y0, maxZ0);
        Vector3 b3 = new(minX0, y0, maxZ0);

        Vector3 t0 = new(minX1, y1, minZ1);
        Vector3 t1 = new(maxX1, y1, minZ1);
        Vector3 t2 = new(maxX1, y1, maxZ1);
        Vector3 t3 = new(minX1, y1, maxZ1);

        Vector3 center = new(
            (minX0 + maxX0 + minX1 + maxX1) * 0.25f,
            (y0 + y1) * 0.5f,
            (minZ0 + maxZ0 + minZ1 + maxZ1) * 0.25f
        );

        // 4 side walls
        AppendQuadOutward(st, b0, b1, t1, t0, center); // -Z
        AppendQuadOutward(st, b1, b2, t2, t1, center); // +X
        AppendQuadOutward(st, b2, b3, t3, t2, center); // +Z
        AppendQuadOutward(st, b3, b0, t0, t3, center); // -X

        if (capBottom)
            AppendQuadOutward(st, b0, b3, b2, b1, center);
        if (capTop)
            AppendQuadOutward(st, t0, t1, t2, t3, center);
    }

    private static void AppendBoxSolid(SurfaceTool st, Vector3 center, Vector3 size)
    {
        Vector3 h = size * 0.5f;
        AppendTaperedFrustum(
            st,
            y0: center.Y - h.Y, minX0: center.X - h.X, maxX0: center.X + h.X, minZ0: center.Z - h.Z, maxZ0: center.Z + h.Z,
            y1: center.Y + h.Y, minX1: center.X - h.X, maxX1: center.X + h.X, minZ1: center.Z - h.Z, maxZ1: center.Z + h.Z,
            capBottom: true, capTop: true
        );
    }

    private static void AppendQuadOutward(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 solidCenter)
    {
        AppendTriOutward(st, a, b, c, solidCenter);
        AppendTriOutward(st, a, c, d, solidCenter);
    }

    private static void AppendTriOutward(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 solidCenter)
    {
        // Godot 4 SurfaceTool front-face winding uses CW normal: (c - a) x (b - a)
        Vector3 normal = (c - a).Cross(b - a);
        if (normal.LengthSquared() < 1e-10f) return;

        Vector3 triCenter = (a + b + c) * (1f / 3f);
        if (normal.Dot(triCenter - solidCenter) < 0f)
        {
            (b, c) = (c, b);
            normal = -normal;
        }
        normal = normal.Normalized();

        AddBoxProjectedVertex(st, a, normal);
        AddBoxProjectedVertex(st, b, normal);
        AddBoxProjectedVertex(st, c, normal);
    }

    private static void AddBoxProjectedVertex(SurfaceTool st, Vector3 p, Vector3 n)
    {
        float ax = MathF.Abs(n.X);
        float ay = MathF.Abs(n.Y);
        float az = MathF.Abs(n.Z);
        Vector2 uv = ay >= ax && ay >= az
            ? new Vector2(p.X, p.Z) * 0.65f
            : (ax >= az ? new Vector2(p.Z, p.Y) * 0.65f : new Vector2(p.X, p.Y) * 0.65f);

        st.SetNormal(n);
        st.SetUV(uv);
        st.AddVertex(p);
    }
}
