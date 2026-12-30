using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Props;

/// <summary>
/// Dynamic physical Molotov Cocktail bottle (Layer-5 RigidBody3D with Jolt swept CCD,
/// tumbling flight, translucent amber-green glass bottle filled with glowing fuel,
/// flaming cloth rag wick + crackling ember/smoke trail, instant glass-shatter impact
/// unleashing persistent burning gasoline puddles, voxel fire ignition, fragile glass
/// pane shattering, wall-drip puddles, prop cook-off, and lossless 15s Time Rewind).
/// </summary>
public partial class MolotovBody : RigidBody3D
{
    private const float RewindRetentionSec = 16.5f;

    public int BodyId { get; private set; }
    public float BornSimTime { get; private set; }
    public float FlightElapsedSec { get; private set; }
    public bool IsShattered { get; private set; }
    public bool HiddenForRewind { get; private set; }
    public float RetiredAtSimTime { get; private set; } = -1f;
    public bool IsActiveInWorld => !IsShattered && !HiddenForRewind && Visible;

    private Node3D _visualPivot = null!;
    private MeshInstance3D _flameOrbMesh = null!;
    private StandardMaterial3D _flameMat = null!;
    private OmniLight3D _wickLight = null!;
    private CpuParticles3D _sparkParticles = null!;
    private CpuParticles3D _smokeParticles = null!;

    private Vector3 _prevLinearVelocity;
    private float _simClock;
    private float _flickerPhase;
    private bool _wasRewinding;
    private bool _registeredWithRewind;

    private bool _pendingShatter;
    private Vector3 _pendingShatterPos;
    private Vector3 _pendingShatterNormal = Vector3.Up;
    private Vector3 _pendingShatterVel;
    private float _pendingShatterSpeed;

    public void Initialize(
        int bodyId,
        Vector3 spawnWorldPos,
        Vector3 initialLinearVelocity,
        Vector3 initialAngularVelocity,
        float simTime)
    {
        BodyId = bodyId;
        BornSimTime = simTime;
        _simClock = simTime;
        FlightElapsedSec = 0f;
        Name = $"Molotov_{bodyId}";

        // STRICT JOLT RULE: Scale == Vector3.One; unscaled BoxShape3D matching bottle envelope
        Scale = Vector3.One;
        CollisionLayer = PhysicsLayers.InteractiveProp;
        CollisionMask = PhysicsLayers.PropCollideMask;
        Mass = MolotovMath.BottleMassKg;
        ContinuousCd = true;
        ContactMonitor = true;
        MaxContactsReported = 6;
        CanSleep = false;
        LinearDamp = 0.03f;
        AngularDamp = 0.05f;

        PhysicsMaterialOverride = new PhysicsMaterial
        {
            Friction = 0.45f,
            Bounce = 0.10f
        };

        AddChild(new CollisionShape3D
        {
            Name = "MolotovBoxCollider",
            Shape = new BoxShape3D { Size = new Vector3(0.16f, 0.36f, 0.16f) }
        });

        _visualPivot = new Node3D { Name = "VisualPivot" };
        AddChild(_visualPivot);
        BuildBottleVisuals();

        Basis startBasis = Basis.Identity;
        if (initialLinearVelocity.LengthSquared() > 0.25f)
        {
            Vector3 fwd = initialLinearVelocity.Normalized();
            Vector3 upRef = MathF.Abs(fwd.Y) > 0.92f ? Vector3.Right : Vector3.Up;
            startBasis = Basis.LookingAt(fwd, upRef).Orthonormalized();
        }

        if (IsInsideTree())
        {
            GlobalTransform = new Transform3D(startBasis, spawnWorldPos);
            ResetPhysicsInterpolation();
        }
        else
        {
            Transform = new Transform3D(startBasis, spawnWorldPos);
        }

        LinearVelocity = initialLinearVelocity;
        AngularVelocity = initialAngularVelocity;
        _prevLinearVelocity = initialLinearVelocity;

        RegisterWithRewind();
    }

    private void BuildBottleVisuals()
    {
        // Translucent dark amber-emerald bottle glass
        var glassMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.24f, 0.42f, 0.20f, 0.68f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            Roughness = 0.12f,
            Metallic = 0.08f
        };

        // Warm golden-amber gasoline liquid glowing inside the lower bottle
        var fuelMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.95f, 0.56f, 0.12f),
            Roughness = 0.16f,
            Metallic = 0.02f,
            EmissionEnabled = true,
            Emission = new Color(0.92f, 0.46f, 0.08f),
            EmissionEnergyMultiplier = 0.85f
        };

        // Stuffed white-cream woven cloth rag wick
        var ragMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.88f, 0.83f, 0.72f),
            Roughness = 0.92f,
            Metallic = 0.0f
        };

        // Bottle lower body (cylinder)
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "BottleBody",
            Mesh = new CylinderMesh { TopRadius = 0.068f, BottomRadius = 0.070f, Height = 0.21f, RadialSegments = 12, Rings = 1 },
            Position = new Vector3(0f, -0.06f, 0f),
            MaterialOverride = glassMat
        });

        // Glowing gasoline liquid inside the bottle
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "BottleFuel",
            Mesh = new CylinderMesh { TopRadius = 0.056f, BottomRadius = 0.058f, Height = 0.145f, RadialSegments = 10, Rings = 1 },
            Position = new Vector3(0f, -0.085f, 0f),
            MaterialOverride = fuelMat
        });

        // Tapered glass shoulder
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "BottleShoulder",
            Mesh = new CylinderMesh { TopRadius = 0.028f, BottomRadius = 0.068f, Height = 0.075f, RadialSegments = 12, Rings = 1 },
            Position = new Vector3(0f, 0.082f, 0f),
            MaterialOverride = glassMat
        });

        // Narrow glass neck + rolled rim
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "BottleNeck",
            Mesh = new CylinderMesh { TopRadius = 0.028f, BottomRadius = 0.028f, Height = 0.09f, RadialSegments = 10, Rings = 1 },
            Position = new Vector3(0f, 0.155f, 0f),
            MaterialOverride = glassMat
        });

        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "BottleRim",
            Mesh = new CylinderMesh { TopRadius = 0.034f, BottomRadius = 0.034f, Height = 0.02f, RadialSegments = 10, Rings = 1 },
            Position = new Vector3(0f, 0.198f, 0f),
            MaterialOverride = glassMat
        });

        // Cloth rag wick stuffed into the neck and trailing out
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "RagWick",
            Mesh = new CylinderMesh { TopRadius = 0.018f, BottomRadius = 0.024f, Height = 0.11f, RadialSegments = 8, Rings = 1 },
            Position = new Vector3(0.016f, 0.242f, 0.008f),
            RotationDegrees = new Vector3(8f, 0f, -18f),
            MaterialOverride = ragMat
        });

        // Blazing flickering flame tip on the rag wick
        _flameMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(1.0f, 0.88f, 0.35f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.54f, 0.10f),
            EmissionEnergyMultiplier = 6.5f
        };

        _flameOrbMesh = new MeshInstance3D
        {
            Name = "WickFlame",
            Mesh = new SphereMesh { Radius = 0.058f, Height = 0.135f, RadialSegments = 10, Rings = 6 },
            Position = new Vector3(0.034f, 0.295f, 0.014f),
            MaterialOverride = _flameMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        _visualPivot.AddChild(_flameOrbMesh);

        _wickLight = new OmniLight3D
        {
            Name = "WickLight",
            Position = new Vector3(0.034f, 0.31f, 0.014f),
            LightColor = new Color(1.0f, 0.58f, 0.14f),
            LightEnergy = 2.8f,
            OmniRange = 4.6f,
            ShadowEnabled = false
        };
        _visualPivot.AddChild(_wickLight);

        // Bright golden-orange flame embers streaming behind the thrown Molotov
        var emberMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.62f, 0.16f),
            EmissionEnergyMultiplier = 4.8f
        };

        var sparkGrad = new Gradient();
        sparkGrad.AddPoint(0.0f, new Color(1.0f, 0.96f, 0.72f, 1.0f));
        sparkGrad.AddPoint(0.45f, new Color(1.0f, 0.52f, 0.10f, 0.95f));
        sparkGrad.AddPoint(1.0f, new Color(0.85f, 0.14f, 0.04f, 0.0f));

        _sparkParticles = new CpuParticles3D
        {
            Name = "WickEmbers",
            Position = new Vector3(0.034f, 0.295f, 0.014f),
            Emitting = true,
            LocalCoords = false,
            Amount = 28,
            Lifetime = 0.36f,
            Randomness = 0.55f,
            Direction = Vector3.Up,
            Spread = 55f,
            Gravity = new Vector3(0f, -2.5f, 0f),
            InitialVelocityMin = 0.8f,
            InitialVelocityMax = 2.6f,
            ScaleAmountMin = 0.035f,
            ScaleAmountMax = 0.075f,
            ColorRamp = sparkGrad,
            Mesh = new BoxMesh { Size = new Vector3(0.055f, 0.055f, 0.055f), Material = emberMat }
        };
        _visualPivot.AddChild(_sparkParticles);

        // Thin dark-warm smoke ribbon trailing behind the burning rag
        var smokeMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            VertexColorUseAsAlbedo = true
        };

        var smokeGrad = new Gradient();
        smokeGrad.AddPoint(0.0f, new Color(0.28f, 0.22f, 0.18f, 0.48f));
        smokeGrad.AddPoint(1.0f, new Color(0.18f, 0.16f, 0.15f, 0.0f));

        _smokeParticles = new CpuParticles3D
        {
            Name = "WickSmoke",
            Position = new Vector3(0.034f, 0.32f, 0.014f),
            Emitting = true,
            LocalCoords = false,
            Amount = 16,
            Lifetime = 0.55f,
            Randomness = 0.45f,
            Direction = Vector3.Up,
            Spread = 32f,
            Gravity = new Vector3(0f, 1.8f, 0f),
            InitialVelocityMin = 0.4f,
            InitialVelocityMax = 1.1f,
            ScaleAmountMin = 0.09f,
            ScaleAmountMax = 0.18f,
            ColorRamp = smokeGrad,
            Mesh = new SphereMesh { Radius = 0.08f, Height = 0.16f, RadialSegments = 6, Rings = 4, Material = smokeMat }
        };
        _visualPivot.AddChild(_smokeParticles);
    }

    private void RegisterWithRewind()
    {
        if (_registeredWithRewind) return;
        if (SandboxServices.Instance?.TimeRewind != null)
        {
            SandboxServices.Instance.TimeRewind.RegisterTrackedBody(BodyId, this, "molotov");
            _registeredWithRewind = true;
        }
    }

    public override void _ExitTree()
    {
        if (_registeredWithRewind)
        {
            SandboxServices.Instance?.TimeRewind?.UnregisterTrackedBody(BodyId);
            _registeredWithRewind = false;
        }
    }

    public override void _IntegrateForces(PhysicsDirectBodyState3D state)
    {
        if (IsShattered || HiddenForRewind) return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            _prevLinearVelocity = state.LinearVelocity;
            return;
        }

        int contacts = state.GetContactCount();
        if (contacts > 0 && !_pendingShatter)
        {
            float preSpeed = _prevLinearVelocity.Length();
            float curSpeed = state.LinearVelocity.Length();
            float deltaSpeed = (state.LinearVelocity - _prevLinearVelocity).Length();
            float effSpeed = MathF.Max(MathF.Max(preSpeed, curSpeed), deltaSpeed);

            if (MolotovMath.ShouldShatterOnImpact(effSpeed, FlightElapsedSec))
            {
                _pendingShatter = true;
                _pendingShatterPos = state.GetContactColliderPosition(0);
                Vector3 n = state.GetContactLocalNormal(0);
                _pendingShatterNormal = n.LengthSquared() > 1e-4f ? n.Normalized() : Vector3.Up;
                _pendingShatterVel = _prevLinearVelocity.LengthSquared() > 0.25f ? _prevLinearVelocity : state.LinearVelocity;
                _pendingShatterSpeed = effSpeed;
            }
        }

        _prevLinearVelocity = state.LinearVelocity;
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        var rewind = SandboxServices.Instance?.TimeRewind;
        bool rewinding = rewind?.IsRewinding ?? false;

        if (rewinding)
        {
            float mult = (rewind as DestructionSandbox.Rewind.TimeRewindEngine)?.RewindSpeedMultiplier ?? 1.8f;
            _simClock = MathF.Max(0f, _simClock - dt * mult);
            _wasRewinding = true;
            SyncRewindState(_simClock);
            return;
        }

        if (_wasRewinding)
        {
            _wasRewinding = false;
            if (!IsShattered && !HiddenForRewind)
                Freeze = false;
        }

        _simClock += dt;

        if (IsShattered)
        {
            if (RetiredAtSimTime >= 0f && (_simClock - RetiredAtSimTime) > RewindRetentionSec)
                QueueFree();
            return;
        }

        if (HiddenForRewind)
            return;

        FlightElapsedSec += dt;
        _flickerPhase += dt * 28.0f;
        float flick = 0.84f + 0.26f * MathF.Sin(_flickerPhase) * MathF.Cos(_flickerPhase * 0.63f);
        _flameOrbMesh.Scale = new Vector3(0.95f * flick, 1.12f * flick, 0.95f * flick);
        _wickLight.LightEnergy = 2.4f + 1.1f * flick;

        if (_pendingShatter)
        {
            _pendingShatter = false;
            ShatterAndIgnite(_pendingShatterPos, _pendingShatterNormal, _pendingShatterVel, _pendingShatterSpeed);
            return;
        }

        // Safety fallback if bottle falls out of bounds or lodges cleanly on the baseplate
        if (GlobalPosition.Y <= 0.14f && FlightElapsedSec >= 0.12f)
        {
            ShatterAndIgnite(new Vector3(GlobalPosition.X, 0.06f, GlobalPosition.Z), Vector3.Up, LinearVelocity, MathF.Max(4.0f, LinearVelocity.Length()));
            return;
        }

        if (GlobalPosition.Y < -25f || FlightElapsedSec >= MolotovMath.MaxFlightSafetySec)
        {
            RetireAfterShatter();
        }
    }

    public void ApplyNearbyBlast(BlastEvent blast)
    {
        if (IsShattered || HiddenForRewind) return;
        Vector3 origin = PropPhysicsUtil.ToGodot(blast.WorldOrigin);
        float dist = GlobalPosition.DistanceTo(origin);
        if (dist <= blast.Radius * 1.45f)
        {
            ShatterAndIgnite(GlobalPosition, Vector3.Up, LinearVelocity, 8.0f);
        }
    }

    public void AnnihilateSilently()
    {
        if (IsShattered || HiddenForRewind) return;
        RetireAfterShatter();
    }

    private void ShatterAndIgnite(Vector3 hitPos, Vector3 hitNormal, Vector3 impactVel, float impactSpeed)
    {
        if (IsShattered) return;

        var services = SandboxServices.Instance;
        Vector3 n = hitNormal.LengthSquared() > 1e-4f ? hitNormal.Normalized() : Vector3.Up;
        RetireAfterShatter();

        // 1. Fragile glass pane crash-through & connected glass ripple cascade!
        if (services?.Structural is IVoxelSandboxEngine voxel)
        {
            if (impactSpeed >= MolotovMath.GlassPaneCrashSpeedMps)
            {
                Vector3 probeDir = impactVel.LengthSquared() > 0.25f ? impactVel.Normalized() : -n;
                bool hitGlass =
                    (voxel.TrySampleStaticVoxelAt(hitPos, n, out string matId, out _, out _) && string.Equals(matId, "glass", StringComparison.OrdinalIgnoreCase)) ||
                    (voxel.TrySampleStaticVoxelAt(hitPos + probeDir * 0.18f, -probeDir, out string matId2, out _, out _) && string.Equals(matId2, "glass", StringComparison.OrdinalIgnoreCase)) ||
                    (voxel.TrySampleStaticVoxelAt(hitPos - n * 0.18f, n, out string matId3, out _, out _) && string.Equals(matId3, "glass", StringComparison.OrdinalIgnoreCase));
                if (hitGlass)
                {
                    voxel.ApplyThrownBodyImpact(hitPos + probeDir * 0.10f, -probeDir, MathF.Max(MolotovMath.BottleMassKg * 4.5f, 8.0f), MathF.Max(impactSpeed, 9.5f));
                }
            }
        }

        // 2. Compute primary wall/floor splash + vertical wall-drip secondary puddle
        MolotovMath.ComputeSplashPattern(
            PropPhysicsUtil.ToSys(hitPos),
            PropPhysicsUtil.ToSys(n),
            out NumVec3 primarySys,
            out NumVec3 dripSys,
            out bool hasDrip);

        Vector3 primaryPos = PropPhysicsUtil.ToGodot(primarySys);
        Vector3 dripPos = PropPhysicsUtil.ToGodot(dripSys);

        // 3. Bottle shatter glass-shard + fiery gasoline splash VFX & crisp glass-break audio
        if (GetParent() is Node3D parent)
        {
            SpawnMolotovShatterBurstVfx(parent, primaryPos, n);
            PropPhysicsUtil.SpawnBlastFlashVfx(parent, primaryPos, 1.55f, new Color(1.0f, 0.56f, 0.12f));
        }

        services?.Audio?.PlayImpact(new ImpactAudioEvent("glass", PropPhysicsUtil.ToSys(hitPos), 95f, true));
        services?.Camera?.AddTrauma(0.11f);

        // 4. Intense voxel-by-voxel fire ignition + volumetric pyro splash + grounded burning fuel puddle!
        if (services?.Structural is IVoxelSandboxEngine voxelEngine)
        {
            voxelEngine.IgniteVoxelsAt(primaryPos, MolotovMath.VoxelIgniteRadiusMeters, MolotovMath.VoxelHeatIntensity);
            if (hasDrip)
            {
                // Ignite a vertical dripping trail down the wall face into the base puddle
                Vector3 midWall = primaryPos.Lerp(dripPos, 0.5f);
                voxelEngine.IgniteVoxelsAt(midWall, MolotovMath.VoxelIgniteRadiusMeters * 0.85f, MolotovMath.VoxelHeatIntensity * 0.90f);
                voxelEngine.IgniteVoxelsAt(dripPos, MolotovMath.VoxelIgniteRadiusMeters * 0.95f, MolotovMath.VoxelHeatIntensity);
            }
        }

        services?.ElementalFire?.InjectExplosionVolume(primaryPos, 1.55f, 3.2f, 1.65f, 5.2f);
        services?.ElementalFire?.IgniteAt(primaryPos, MolotovMath.FuelSplashRadiusMeters, 1.95f);

        // Liquid burning fuel puddles ALWAYS pool on the ground plane (never floating mid-air on walls/burnt roofs!)
        Vector3 puddleGroundPos = hasDrip
            ? new Vector3(dripPos.X, 0.03f, dripPos.Z)
            : new Vector3(primaryPos.X, 0.03f, primaryPos.Z);
        float puddleRadius = primaryPos.Y > 1.2f && !hasDrip
            ? MolotovMath.FuelPuddleRadiusMeters * 0.82f
            : MolotovMath.FuelPuddleRadiusMeters;

        if (hasDrip)
        {
            services?.ElementalFire?.IgniteAt(puddleGroundPos, MolotovMath.FuelSplashRadiusMeters * 0.92f, 1.65f);
        }
        services?.ElementalFire?.SpawnBurningFuelPuddle(puddleGroundPos, puddleRadius, MolotovMath.FuelPuddleDurationSec);
        services?.ElementalFire?.SpawnGroundScorch(new Vector3(puddleGroundPos.X, 0.02f, puddleGroundPos.Z), puddleRadius * 0.82f);

        // 5. Heat nearby interactive props (cooks off Explosive Barrels & Fuel Tanks!)
        services?.Props?.ApplyHeatToProps(primaryPos, MolotovMath.PropHeatRadiusMeters, MolotovMath.PropHeatAmount);
        if (hasDrip)
            services?.Props?.ApplyHeatToProps(puddleGroundPos, MolotovMath.PropHeatRadiusMeters * 0.90f, MolotovMath.PropHeatAmount * 0.85f);
    }

    private static void SpawnMolotovShatterBurstVfx(Node3D parent, Vector3 worldPos, Vector3 normal)
    {
        var vfxRoot = new Node3D { Name = "MolotovShatterVfx" };
        parent.AddChild(vfxRoot);
        vfxRoot.GlobalPosition = worldPos;

        // Amber-green broken bottle glass shards spraying outward
        var shardMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.32f, 0.56f, 0.24f, 0.82f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            Roughness = 0.14f,
            Metallic = 0.12f
        };

        var glassBurst = new CpuParticles3D
        {
            OneShot = true,
            Explosiveness = 0.95f,
            Amount = 16,
            Lifetime = 0.72f,
            Direction = (normal + Vector3.Up * 0.55f).Normalized(),
            Spread = 78f,
            Gravity = new Vector3(0f, -11.0f, 0f),
            InitialVelocityMin = 2.6f,
            InitialVelocityMax = 6.2f,
            ScaleAmountMin = 0.04f,
            ScaleAmountMax = 0.09f,
            Mesh = new BoxMesh { Size = new Vector3(0.06f, 0.018f, 0.05f), Material = shardMat }
        };
        vfxRoot.AddChild(glassBurst);
        glassBurst.Emitting = true;

        // Fiery burning gasoline splash droplets radiating in an amber spray
        var dropMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.54f, 0.10f),
            EmissionEnergyMultiplier = 5.0f
        };

        var dropGrad = new Gradient();
        dropGrad.AddPoint(0.0f, new Color(1.0f, 0.94f, 0.58f, 1.0f));
        dropGrad.AddPoint(0.50f, new Color(1.0f, 0.48f, 0.08f, 0.95f));
        dropGrad.AddPoint(1.0f, new Color(0.82f, 0.12f, 0.03f, 0.0f));

        var fuelSpray = new CpuParticles3D
        {
            OneShot = true,
            Explosiveness = 0.88f,
            Amount = 28,
            Lifetime = 0.58f,
            Direction = (normal + Vector3.Up * 0.45f).Normalized(),
            Spread = 88f,
            Gravity = new Vector3(0f, -8.5f, 0f),
            InitialVelocityMin = 2.4f,
            InitialVelocityMax = 6.8f,
            ScaleAmountMin = 0.06f,
            ScaleAmountMax = 0.13f,
            ColorRamp = dropGrad,
            Mesh = new SphereMesh { Radius = 0.055f, Height = 0.11f, RadialSegments = 6, Rings = 4, Material = dropMat }
        };
        vfxRoot.AddChild(fuelSpray);
        fuelSpray.Emitting = true;

        // Self-clean up the one-shot VFX container after 1.1s
        var timer = parent.GetTree().CreateTimer(1.1);
        timer.Timeout += () =>
        {
            if (GodotObject.IsInstanceValid(vfxRoot))
                vfxRoot.QueueFree();
        };
    }

    private void RetireAfterShatter()
    {
        IsShattered = true;
        RetiredAtSimTime = _simClock;
        Visible = false;
        Freeze = true;
        CollisionLayer = 0;
        CollisionMask = 0;
        _wickLight.Visible = false;
        _sparkParticles.Emitting = false;
        _smokeParticles.Emitting = false;
    }

    private void SyncRewindState(float cursorSimTime)
    {
        if (cursorSimTime < BornSimTime - 0.005f)
        {
            HiddenForRewind = true;
            Visible = false;
            _wickLight.Visible = false;
            _sparkParticles.Emitting = false;
            _smokeParticles.Emitting = false;
            return;
        }

        HiddenForRewind = false;

        if (IsShattered && RetiredAtSimTime >= 0f && cursorSimTime < RetiredAtSimTime - 0.005f)
        {
            IsShattered = false;
            RetiredAtSimTime = -1f;
            Visible = true;
            CollisionLayer = PhysicsLayers.InteractiveProp;
            CollisionMask = PhysicsLayers.PropCollideMask;
            _wickLight.Visible = true;
            _sparkParticles.Emitting = true;
            _smokeParticles.Emitting = true;
        }

        if (!IsShattered)
        {
            Visible = true;
            FlightElapsedSec = MathF.Max(0f, cursorSimTime - BornSimTime);
        }
    }
}
