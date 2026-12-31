using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Props;

/// <summary>
/// Dynamic physical Laser Bomb (Layer-5 RigidBody3D with Jolt swept CCD, bouncing collisions,
/// God Hand grab compatibility, and lossless 15-second Time Rewind).
/// Built as a machined metallic sphere studded with 12 protruding radial emitter spigots:
/// - After 2.0 seconds of arming (with pulsing lens glow and final-0.75s laser sightlines),
///   all 12 spigots simultaneously fire volumetric procedural lasers for 2.0 seconds while spinning:
///   * RedPlasma variant (Left-Click): blazing red Plasma-Saw cutting lasers that slice glass,
///     wood (igniting it), brick, concrete, and steel with molten sparks and gravity collapses.
///   * CryoFreeze variant (Right-Click): glacial cyan-white Freeze lasers that flash-freeze every
///     hit surface into glass-brittle CryoIce and shower frost crystals.
/// </summary>
public partial class LaserBombBody : RigidBody3D
{
    private const float CutTickIntervalSec = 0.05f; // 20 Hz laser cutting/freezing updates
    private const float RewindRetentionSec = 16.5f;

    public int BodyId { get; private set; }
    public LaserBombVariant Variant { get; private set; }
    public float BornSimTime { get; private set; }
    public float ArmDurationSec { get; private set; } = LaserBombMath.ArmDurationSec;
    public float FireDurationSec { get; private set; } = LaserBombMath.FireDurationSec;
    public LaserBombPhase CurrentPhase { get; private set; } = LaserBombPhase.Arming;
    public bool IsRetired { get; private set; }
    public bool HiddenForRewind { get; private set; }
    public float RetiredAtSimTime { get; private set; } = -1f;
    public bool IsActiveInWorld => !IsRetired && !HiddenForRewind && Visible;

    private Node3D _visualPivot = null!;
    private Node3D _beamWorldRoot = null!;
    private StandardMaterial3D _accentMat = null!;
    private StandardMaterial3D _lensMat = null!;
    private OmniLight3D _coreLight = null!;

    private readonly MeshInstance3D[] _beamOuters = new MeshInstance3D[LaserBombMath.SpigotCount];
    private readonly MeshInstance3D[] _beamCores = new MeshInstance3D[LaserBombMath.SpigotCount];
    private readonly MeshInstance3D[] _hitFlares = new MeshInstance3D[LaserBombMath.SpigotCount];
    private readonly ShaderMaterial?[] _beamShaderMats = new ShaderMaterial?[LaserBombMath.SpigotCount];

    private Action<Vector3, Vector3, bool>? _onSpawnBeamSpark;
    private Shader? _beamShader;

    private float _simClock;
    private float _elapsedSec;
    private float _cutTickAccum;
    private float _beepAccum;
    private float _audioCooldown;
    private bool _wasRewinding;
    private bool _registeredWithRewind;
    private bool _firingAnchorCaptured;
    private Vector3 _firingBasePos;
    private float _firingBaseYaw;
    private readonly Random _rng = new();

    public void Initialize(
        int bodyId,
        LaserBombVariant variant,
        Vector3 spawnWorldPos,
        Vector3 initialLinearVelocity,
        Vector3 initialAngularVelocity,
        float simTime,
        Shader? beamShader,
        Action<Vector3, Vector3, bool>? onSpawnBeamSpark,
        float armDurationSec = LaserBombMath.ArmDurationSec,
        float fireDurationSec = LaserBombMath.FireDurationSec)
    {
        BodyId = bodyId;
        Variant = variant;
        BornSimTime = simTime;
        _simClock = simTime;
        _elapsedSec = 0f;
        ArmDurationSec = MathF.Max(0.2f, armDurationSec);
        FireDurationSec = MathF.Max(0.2f, fireDurationSec);
        _beamShader = beamShader;
        _onSpawnBeamSpark = onSpawnBeamSpark;
        Name = $"LaserBomb_{variant}_{bodyId}";

        // STRICT JOLT RULE: Scale == Vector3.One; unscaled SphereShape3D
        Scale = Vector3.One;
        CollisionLayer = PhysicsLayers.InteractiveProp;
        CollisionMask = PhysicsLayers.PropCollideMask;
        Mass = LaserBombMath.BombMassKg;
        ContinuousCd = true;
        ContactMonitor = true;
        MaxContactsReported = 6;
        CanSleep = false;
        LinearDamp = 0.14f;
        AngularDamp = 0.24f;

        PhysicsMaterialOverride = new PhysicsMaterial
        {
            Friction = 0.88f,
            Bounce = 0.22f
        };

        var collider = new CollisionShape3D
        {
            Name = "LaserBombSphereCollider",
            Shape = new SphereShape3D { Radius = LaserBombMath.SphereRadiusMeters + 0.05f }
        };
        AddChild(collider);

        _visualPivot = new Node3D { Name = "VisualPivot" };
        AddChild(_visualPivot);

        // Top-level container for world-aligned radial volumetric lasers so beam transforms never double-rotate
        _beamWorldRoot = new Node3D
        {
            Name = "LaserBeamWorldRoot",
            TopLevel = true
        };
        AddChild(_beamWorldRoot);

        BuildOrbAndSpigotsVisuals();
        BuildRadialLaserBeamMeshes();

        if (IsInsideTree())
        {
            GlobalTransform = new Transform3D(Basis.Identity, spawnWorldPos);
            ResetPhysicsInterpolation();
        }
        else
        {
            Transform = new Transform3D(Basis.Identity, spawnWorldPos);
        }

        LinearVelocity = initialLinearVelocity;
        AngularVelocity = initialAngularVelocity;

        RegisterWithRewind();
    }

    private void BuildOrbAndSpigotsVisuals()
    {
        bool isFreeze = Variant == LaserBombVariant.CryoFreeze;

        // Sleek brushed metallic orb hull (dark obsidian-gunmetal for Red Plasma; frosted titanium-silver for Freeze)
        var hullMat = new StandardMaterial3D
        {
            AlbedoColor = isFreeze ? new Color(0.76f, 0.86f, 0.94f) : new Color(0.14f, 0.15f, 0.18f),
            Metallic = isFreeze ? 0.62f : 0.78f,
            Roughness = isFreeze ? 0.28f : 0.30f
        };

        var collarMat = new StandardMaterial3D
        {
            AlbedoColor = isFreeze ? new Color(0.24f, 0.36f, 0.48f) : new Color(0.26f, 0.27f, 0.31f),
            Metallic = 0.84f,
            Roughness = 0.26f
        };

        var nozzleMat = new StandardMaterial3D
        {
            AlbedoColor = isFreeze ? new Color(0.42f, 0.64f, 0.80f) : new Color(0.38f, 0.14f, 0.14f),
            Metallic = 0.76f,
            Roughness = 0.30f
        };

        Color primaryGlow = isFreeze ? new Color(0.14f, 0.86f, 1.0f) : new Color(1.0f, 0.14f, 0.08f);
        Color brightLens = isFreeze ? new Color(0.74f, 0.98f, 1.0f) : new Color(1.0f, 0.38f, 0.24f);

        _accentMat = new StandardMaterial3D
        {
            AlbedoColor = primaryGlow,
            Metallic = 0.25f,
            Roughness = 0.20f,
            EmissionEnabled = true,
            Emission = primaryGlow,
            EmissionEnergyMultiplier = 2.4f
        };

        _lensMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = brightLens,
            EmissionEnabled = true,
            Emission = primaryGlow,
            EmissionEnergyMultiplier = 3.8f
        };

        // 1. Central spherical hull ("circle")
        var hullMesh = new SphereMesh
        {
            Radius = LaserBombMath.SphereRadiusMeters,
            Height = LaserBombMath.SphereRadiusMeters * 2.0f,
            RadialSegments = 20,
            Rings = 12
        };
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "OrbHull",
            Mesh = hullMesh,
            MaterialOverride = hullMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        });

        // 2. Glowing equatorial & meridian power bands wrapping the sphere
        var eqBandMesh = new CylinderMesh
        {
            TopRadius = LaserBombMath.SphereRadiusMeters + 0.014f,
            BottomRadius = LaserBombMath.SphereRadiusMeters + 0.014f,
            Height = 0.055f,
            RadialSegments = 24,
            Rings = 1
        };
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "EquatorialEnergyBand",
            Mesh = eqBandMesh,
            MaterialOverride = _accentMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        });

        var capRingMesh = new CylinderMesh
        {
            TopRadius = 0.16f,
            BottomRadius = 0.19f,
            Height = 0.045f,
            RadialSegments = 16,
            Rings = 1
        };
        var topCap = new MeshInstance3D
        {
            Name = "CrownRing",
            Mesh = capRingMesh,
            MaterialOverride = collarMat,
            Position = new Vector3(0f, LaserBombMath.SphereRadiusMeters - 0.01f, 0f)
        };
        _visualPivot.AddChild(topCap);

        // 3. 12 protruding 3D radial spigots/nozzles sticking out all around the sphere!
        var collarMesh = new CylinderMesh
        {
            TopRadius = 0.072f,
            BottomRadius = 0.088f,
            Height = 0.075f,
            RadialSegments = 12,
            Rings = 1
        };
        var barrelMesh = new CylinderMesh
        {
            TopRadius = 0.042f,
            BottomRadius = 0.062f,
            Height = LaserBombMath.SpigotProtrusionMeters,
            RadialSegments = 12,
            Rings = 1
        };
        var tipRingMesh = new CylinderMesh
        {
            TopRadius = 0.050f,
            BottomRadius = 0.048f,
            Height = 0.032f,
            RadialSegments = 12,
            Rings = 1
        };
        var lensMesh = new SphereMesh
        {
            Radius = 0.044f,
            Height = 0.088f,
            RadialSegments = 10,
            Rings = 6
        };

        for (int i = 0; i < LaserBombMath.SpigotCount; i++)
        {
            System.Numerics.Vector3 sd = LaserBombMath.LocalSpigotDirections[i];
            Vector3 localDir = new Vector3(sd.X, sd.Y, sd.Z).Normalized();
            Vector3 upRef = MathF.Abs(localDir.Dot(Vector3.Up)) > 0.94f ? Vector3.Right : Vector3.Up;
            Basis look = Basis.LookingAt(localDir, upRef);
            // Cylinder +Y aligned outward along +localDir (LookingAt maps -Z -> localDir, RotX(-90) maps +Y -> -Z = localDir)
            Basis spigotBasis = look * new Basis(Vector3.Right, -Mathf.Pi * 0.5f);

            var spigotRoot = new Node3D
            {
                Name = $"Spigot_{i:D2}",
                Transform = new Transform3D(spigotBasis, Vector3.Zero)
            };
            _visualPivot.AddChild(spigotRoot);

            spigotRoot.AddChild(new MeshInstance3D
            {
                Mesh = collarMesh,
                MaterialOverride = collarMat,
                Position = new Vector3(0f, LaserBombMath.SphereRadiusMeters - 0.015f, 0f)
            });

            spigotRoot.AddChild(new MeshInstance3D
            {
                Mesh = barrelMesh,
                MaterialOverride = nozzleMat,
                Position = new Vector3(0f, LaserBombMath.SphereRadiusMeters + LaserBombMath.SpigotProtrusionMeters * 0.45f, 0f)
            });

            spigotRoot.AddChild(new MeshInstance3D
            {
                Mesh = tipRingMesh,
                MaterialOverride = _accentMat,
                Position = new Vector3(0f, LaserBombMath.SpigotTipRadiusMeters - 0.025f, 0f),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            });

            spigotRoot.AddChild(new MeshInstance3D
            {
                Mesh = lensMesh,
                MaterialOverride = _lensMat,
                Position = new Vector3(0f, LaserBombMath.SpigotTipRadiusMeters + 0.008f, 0f),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            });
        }

        // 4. Core dynamic point light (crimson red or glacial cyan)
        _coreLight = new OmniLight3D
        {
            LightColor = primaryGlow,
            OmniRange = 11.5f,
            OmniAttenuation = 1.45f,
            LightEnergy = 1.6f,
            ShadowEnabled = false
        };
        _visualPivot.AddChild(_coreLight);
    }

    private void BuildRadialLaserBeamMeshes()
    {
        bool isFreeze = Variant == LaserBombVariant.CryoFreeze;

        var beamCyl = new CylinderMesh
        {
            TopRadius = 1.0f,
            BottomRadius = 1.0f,
            Height = 1.0f,
            RadialSegments = 14,
            Rings = 2,
            CapTop = false,
            CapBottom = false
        };

        var coreMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = isFreeze ? new Color(0.32f, 0.94f, 1.0f) : new Color(1.0f, 0.18f, 0.10f),
            EmissionEnabled = true,
            Emission = isFreeze ? new Color(0.16f, 0.86f, 1.0f) : new Color(1.0f, 0.08f, 0.04f),
            EmissionEnergyMultiplier = isFreeze ? 2.2f : 2.4f
        };

        // Alpha-mix (non-additive) outer sheath prevents daylight concrete from blowing out beams to pure white,
        // so Red Lasers read unmistakably blazing crimson-red and Freeze Lasers read unmistakably electric cyan-blue!
        var outerMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Mix,
            AlbedoColor = isFreeze ? new Color(0.04f, 0.64f, 1.0f, 0.44f) : new Color(0.96f, 0.04f, 0.04f, 0.46f),
            EmissionEnabled = true,
            Emission = isFreeze ? new Color(0.06f, 0.72f, 1.0f) : new Color(1.0f, 0.06f, 0.04f),
            EmissionEnergyMultiplier = 1.9f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        var flareMesh = new SphereMesh { Radius = 0.24f, Height = 0.48f, RadialSegments = 10, Rings = 6 };
        var flareMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Mix,
            AlbedoColor = isFreeze ? new Color(0.24f, 0.88f, 1.0f, 0.78f) : new Color(1.0f, 0.16f, 0.06f, 0.82f),
            EmissionEnabled = true,
            Emission = isFreeze ? new Color(0.18f, 0.86f, 1.0f) : new Color(1.0f, 0.14f, 0.04f),
            EmissionEnergyMultiplier = 2.8f,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        for (int i = 0; i < LaserBombMath.SpigotCount; i++)
        {
            _beamShaderMats[i] = null;

            var outer = new MeshInstance3D
            {
                Name = $"BeamOuter_{i:D2}",
                Mesh = beamCyl,
                MaterialOverride = outerMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                Visible = false
            };
            _beamWorldRoot.AddChild(outer);
            _beamOuters[i] = outer;

            var core = new MeshInstance3D
            {
                Name = $"BeamCore_{i:D2}",
                Mesh = beamCyl,
                MaterialOverride = coreMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                Visible = false
            };
            _beamWorldRoot.AddChild(core);
            _beamCores[i] = core;

            var flare = new MeshInstance3D
            {
                Name = $"BeamFlare_{i:D2}",
                Mesh = flareMesh,
                MaterialOverride = flareMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                Visible = false
            };
            _beamWorldRoot.AddChild(flare);
            _hitFlares[i] = flare;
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

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        var services = SandboxServices.Instance;
        var rewind = services?.TimeRewind;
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
            SyncRewindState(_simClock);
        }

        _simClock += dt;

        if (IsRetired || HiddenForRewind)
        {
            if (IsRetired && RetiredAtSimTime >= 0f && (_simClock - RetiredAtSimTime) > RewindRetentionSec)
                QueueFree();
            return;
        }

        _elapsedSec = MathF.Max(0f, _simClock - BornSimTime);
        if (_audioCooldown > 0f)
            _audioCooldown = MathF.Max(0f, _audioCooldown - dt);

        LaserBombPhase phase = LaserBombMath.EvaluatePhase(
            _elapsedSec,
            out float phaseProgress,
            out float beamIntensity,
            ArmDurationSec,
            FireDurationSec);
        CurrentPhase = phase;

        switch (phase)
        {
            case LaserBombPhase.Arming:
                UpdateArmingPhase(dt, phaseProgress);
                break;

            case LaserBombPhase.Firing:
                UpdateFiringPhase(dt, phaseProgress, beamIntensity);
                break;

            case LaserBombPhase.CoolingDown:
                UpdateCooldownPhase(dt, phaseProgress, beamIntensity);
                break;

            case LaserBombPhase.Spent:
                RetireBomb();
                break;
        }
    }

    private void UpdateArmingPhase(float dt, float progress)
    {
        // Accelerating pulse frequency & brightness during the 2.0-second countdown!
        float pulseHz = Mathf.Lerp(3.2f, 18.0f, progress * progress);
        float pulse = 0.5f + 0.5f * MathF.Sin(_elapsedSec * pulseHz * Mathf.Tau);

        _accentMat.EmissionEnergyMultiplier = Mathf.Lerp(2.0f, 7.5f, progress) * (0.70f + 0.55f * pulse);
        _lensMat.EmissionEnergyMultiplier = Mathf.Lerp(3.4f, 10.5f, progress) * (0.75f + 0.55f * pulse);
        _coreLight.LightEnergy = Mathf.Lerp(1.6f, 5.4f, progress) * (0.65f + 0.55f * pulse);

        // Accelerating countdown beep cadence
        float beepInterval = Mathf.Lerp(0.45f, 0.14f, progress);
        _beepAccum += dt;
        if (_beepAccum >= beepInterval)
        {
            _beepAccum = 0f;
            float pitch = Variant == LaserBombVariant.CryoFreeze
                ? Mathf.Lerp(1.25f, 1.95f, progress)
                : Mathf.Lerp(0.95f, 1.68f, progress);
            SandboxServices.Instance?.Audio?.PlayUiClick(pitch);
        }

        // Final 0.75 seconds: project crisp thin laser-sight targeting beams out of all 12 spigots!
        float remainingArm = ArmDurationSec - _elapsedSec;
        if (remainingArm <= 0.75f)
        {
            float sightAlpha = Math.Clamp(1.0f - remainingArm / 0.75f, 0.15f, 1.0f);
            RenderBeamsAtCurrentPose(
                outerRadius: 0.032f * sightAlpha,
                coreRadius: 0.015f,
                intensity: 0.45f + 0.45f * pulse,
                applyVoxelDamage: false,
                tickDt: dt);
        }
        else
        {
            HideAllBeams();
        }
    }

    private void UpdateFiringPhase(float dt, float phaseProgress, float beamIntensity)
    {
        float fireElapsed = _elapsedSec - ArmDurationSec;

        // Smoothly lock & hover slightly above resting surface so equatorial spigots sweep cleanly!
        if (!_firingAnchorCaptured)
        {
            _firingAnchorCaptured = true;
            _firingBasePos = GlobalPosition;
            _firingBaseYaw = GlobalRotation.Y;
            Freeze = true;
            LinearVelocity = Vector3.Zero;
            AngularVelocity = Vector3.Zero;
            _cutTickAccum = CutTickIntervalSec; // immediate cut/freeze on first firing frame!

            // Ignition punch audio & micro-trauma
            var services = SandboxServices.Instance;
            services?.Camera?.AddTrauma(0.18f);
            services?.Audio?.PlayImpact(new ImpactAudioEvent(
                Variant == LaserBombVariant.CryoFreeze ? "glass" : "steel",
                PropPhysicsUtil.ToSys(_firingBasePos),
                Variant == LaserBombVariant.CryoFreeze ? 62f : 94f,
                true));
        }

        // Smoothly rise to hover height in the first 0.22s of firing and hold steady while spinning
        float liftT = Math.Clamp(fireElapsed / 0.22f, 0f, 1f);
        float smoothLift = liftT * liftT * (3f - 2f * liftT);
        float hoverBob = MathF.Sin(fireElapsed * 14.0f) * 0.03f;
        Vector3 targetPos = _firingBasePos + new Vector3(0f, LaserBombMath.FiringHoverLiftMeters * smoothLift + hoverBob, 0f);

        var (spinYaw, spinPitch) = LaserBombMath.ComputeFiringRotation(fireElapsed);
        Basis spinBasis = new Basis(Vector3.Up, _firingBaseYaw + spinYaw) * new Basis(Vector3.Right, spinPitch);
        GlobalTransform = new Transform3D(spinBasis.Orthonormalized(), targetPos);

        // Blazing core emission while all 12 lasers fire at full power
        float shimmer = 0.90f + 0.16f * MathF.Sin(fireElapsed * 56.0f);
        _accentMat.EmissionEnergyMultiplier = 9.2f * shimmer;
        _lensMat.EmissionEnergyMultiplier = 13.5f * shimmer;
        _coreLight.LightEnergy = 7.4f * beamIntensity * shimmer;

        _cutTickAccum += dt;
        bool doVoxelTick = _cutTickAccum >= CutTickIntervalSec;
        float stepDt = doVoxelTick ? _cutTickAccum : dt;
        if (doVoxelTick)
            _cutTickAccum = 0f;

        float outerR = (Variant == LaserBombVariant.CryoFreeze ? 0.135f : 0.145f) * (0.94f + 0.08f * MathF.Sin(fireElapsed * 48f)) * beamIntensity;
        float coreR = (Variant == LaserBombVariant.CryoFreeze ? 0.044f : 0.050f) * beamIntensity;

        RenderBeamsAtCurrentPose(
            outerRadius: outerR,
            coreRadius: coreR,
            intensity: beamIntensity,
            applyVoxelDamage: doVoxelTick,
            tickDt: stepDt);
    }

    private void UpdateCooldownPhase(float dt, float phaseProgress, float beamIntensity)
    {
        float fade = Math.Clamp(1.0f - phaseProgress, 0f, 1f);
        _accentMat.EmissionEnergyMultiplier = 2.0f * fade;
        _lensMat.EmissionEnergyMultiplier = 4.0f * fade;
        _coreLight.LightEnergy = 4.5f * fade;

        if (fade > 0.05f)
        {
            RenderBeamsAtCurrentPose(
                outerRadius: 0.11f * fade,
                coreRadius: 0.036f * fade,
                intensity: fade,
                applyVoxelDamage: false,
                tickDt: dt);
        }
        else
        {
            HideAllBeams();
        }
    }

    private void RenderBeamsAtCurrentPose(
        float outerRadius,
        float coreRadius,
        float intensity,
        bool applyVoxelDamage,
        float tickDt)
    {
        var services = SandboxServices.Instance;
        IVoxelSandboxEngine? voxel = services?.Structural as IVoxelSandboxEngine;
        bool isFreeze = Variant == LaserBombVariant.CryoFreeze;

        Transform3D xform = GlobalTransform;
        Basis worldBasis = xform.Basis.Orthonormalized();
        Vector3 center = xform.Origin;

        int totalModified = 0;
        int hitCount = 0;
        Vector3 lastHitPos = center;
        VoxelMaterial lastDomMat = VoxelMaterial.Concrete;

        // First pass: raycast all 12 spigots so we know which hit is last (batch connectivity solve once per tick!)
        Span<bool> hasVoxelHit = stackalloc bool[LaserBombMath.SpigotCount];
        Span<Vector3> tips = stackalloc Vector3[LaserBombMath.SpigotCount];
        Span<Vector3> dirs = stackalloc Vector3[LaserBombMath.SpigotCount];
        Span<Vector3> ends = stackalloc Vector3[LaserBombMath.SpigotCount];
        Span<Vector3> normals = stackalloc Vector3[LaserBombMath.SpigotCount];

        int lastVoxelHitIdx = -1;
        for (int i = 0; i < LaserBombMath.SpigotCount; i++)
        {
            System.Numerics.Vector3 sd = LaserBombMath.LocalSpigotDirections[i];
            Vector3 worldDir = (worldBasis * new Vector3(sd.X, sd.Y, sd.Z)).Normalized();
            Vector3 tip = center + worldDir * LaserBombMath.SpigotTipRadiusMeters;

            tips[i] = tip;
            dirs[i] = worldDir;

            float maxLen = LaserBombMath.LaserRangeMeters;
            // Clamp against baseplate ground plane y = 0.02 if pointing downward
            if (worldDir.Y < -0.02f && tip.Y > 0.03f)
            {
                float tFloor = (0.02f - tip.Y) / worldDir.Y;
                if (tFloor > 0.05f && tFloor < maxLen)
                    maxLen = tFloor;
            }

            if (voxel != null && voxel.TryRaycastStaticVoxel(tip, worldDir, maxLen, out Vector3 hitPos, out Vector3 hitNormal, out _))
            {
                hasVoxelHit[i] = true;
                ends[i] = hitPos;
                normals[i] = hitNormal;
                lastVoxelHitIdx = i;
            }
            else
            {
                hasVoxelHit[i] = false;
                ends[i] = tip + worldDir * maxLen;
                normals[i] = -worldDir;
            }
        }

        // Second pass: align all 12 volumetric shader beams with ScaledLocal + apply Plasma-Saw cuts or Cryo-Freeze!
        for (int i = 0; i < LaserBombMath.SpigotCount; i++)
        {
            Vector3 tip = tips[i];
            Vector3 end = ends[i];
            Vector3 dir = dirs[i];
            float len = tip.DistanceTo(end);

            if (len < 0.06f)
            {
                _beamOuters[i].Visible = false;
                _beamCores[i].Visible = false;
                _hitFlares[i].Visible = false;
                continue;
            }

            Vector3 beamMid = (tip + end) * 0.5f;
            Vector3 upRef = MathF.Abs(dir.Dot(Vector3.Up)) > 0.94f ? Vector3.Right : Vector3.Up;
            Basis aimBasis = Basis.LookingAt(dir, upRef);
            // cylAim.Y == -dir => UV.y=0 at spigot tip, UV.y=1 at target hit!
            Basis cylAim = aimBasis * new Basis(Vector3.Right, Mathf.Pi * 0.5f);

            _beamOuters[i].Visible = true;
            _beamOuters[i].GlobalTransform = new Transform3D(
                cylAim.ScaledLocal(new Vector3(outerRadius, len, outerRadius)),
                beamMid);
            if (_beamShaderMats[i] != null)
                _beamShaderMats[i]!.SetShaderParameter("intensity", (isFreeze ? 3.8f : 4.4f) * intensity);

            _beamCores[i].Visible = true;
            _beamCores[i].GlobalTransform = new Transform3D(
                cylAim.ScaledLocal(new Vector3(coreRadius, len, coreRadius)),
                beamMid);

            // Show glowing contact flare whenever a laser strikes a solid voxel or the floor
            bool showFlare = hasVoxelHit[i] || (end.Y <= 0.05f && dir.Y < -0.02f);
            _hitFlares[i].Visible = showFlare && intensity > 0.25f;
            if (_hitFlares[i].Visible)
            {
                float fs = (isFreeze ? 0.95f : 1.05f) * intensity * (0.88f + 0.22f * MathF.Sin(_elapsedSec * 46f + i));
                _hitFlares[i].GlobalPosition = end + normals[i] * 0.06f;
                _hitFlares[i].Scale = Vector3.One * MathF.Max(0.05f, fs);
            }

            if (applyVoxelDamage && hasVoxelHit[i] && voxel != null)
            {
                hitCount++;
                lastHitPos = end;
                bool solveNow = (i == lastVoxelHitIdx);

                if (isFreeze)
                {
                    int frozen = voxel.ApplyCryoFreeze(end, LaserBombMath.FreezeLaserRadiusMeters, out _);
                    totalModified += frozen;

                    // Spray shimmering frost crystals off frozen laser contact points
                    for (int k = 0; k < 2; k++)
                        _onSpawnBeamSpark?.Invoke(end + normals[i] * 0.06f, normals[i], true);
                }
                else
                {
                    Vector3 segStart = end - dir * 0.10f;
                    Vector3 segEnd = end + dir * LaserBombMath.RedLaserPlungeDepthMeters;
                    float energy = LaserBombMath.RedLaserPowerPerSec * MathF.Max(0.03f, tickDt);

                    int cut = voxel.ApplyPlasmaSawCut(
                        segStart,
                        segEnd,
                        LaserBombMath.RedLaserKerfRadiusMeters,
                        energy,
                        out VoxelMaterial domMat,
                        out int damaged,
                        solveConnectivityNow: solveNow);

                    totalModified += cut;
                    if (domMat != VoxelMaterial.Air)
                        lastDomMat = domMat;

                    if (cut > 0 || damaged > 0)
                    {
                        for (int k = 0; k < 3; k++)
                            _onSpawnBeamSpark?.Invoke(end + normals[i] * 0.06f, normals[i], false);
                    }
                }
            }
        }

        if (applyVoxelDamage && hitCount > 0)
        {
            if (totalModified > 4)
                services?.Camera?.AddTrauma(Mathf.Clamp(0.020f + totalModified * 0.0014f, 0.020f, 0.085f));

            if (_audioCooldown <= 0f)
            {
                _audioCooldown = 0.14f;
                string soundMat = isFreeze
                    ? "glass"
                    : (lastDomMat == VoxelMaterial.StructuralSteel ? "steel" : "concrete");
                services?.Audio?.PlayImpact(new ImpactAudioEvent(
                    soundMat,
                    PropPhysicsUtil.ToSys(lastHitPos),
                    isFreeze ? 34f : 56f,
                    totalModified > 2));
            }
        }
    }

    private void HideAllBeams()
    {
        for (int i = 0; i < LaserBombMath.SpigotCount; i++)
        {
            if (_beamOuters[i] != null) _beamOuters[i].Visible = false;
            if (_beamCores[i] != null) _beamCores[i].Visible = false;
            if (_hitFlares[i] != null) _hitFlares[i].Visible = false;
        }
    }

    public void AnnihilateSilently()
    {
        if (IsRetired || HiddenForRewind) return;
        RetireBomb();
    }

    private void RetireBomb()
    {
        if (IsRetired) return;
        Vector3 pos = GlobalPosition;

        IsRetired = true;
        RetiredAtSimTime = _simClock;
        CurrentPhase = LaserBombPhase.Spent;
        HideAllBeams();
        Visible = false;
        Freeze = true;
        CollisionLayer = 0;
        CollisionMask = 0;
        _coreLight.Visible = false;

        // Crisp power-down exhaust burst
        bool isFreeze = Variant == LaserBombVariant.CryoFreeze;
        for (int k = 0; k < 10; k++)
            _onSpawnBeamSpark?.Invoke(pos, Vector3.Up, isFreeze);
    }

    private void SyncRewindState(float cursorSimTime)
    {
        if (cursorSimTime < BornSimTime - 0.005f)
        {
            HiddenForRewind = true;
            IsRetired = false;
            RetiredAtSimTime = -1f;
            _firingAnchorCaptured = false;
            HideAllBeams();
            Visible = false;
            Freeze = true;
            CollisionLayer = 0;
            CollisionMask = 0;
            _coreLight.Visible = false;
            return;
        }

        float elapsed = MathF.Max(0f, cursorSimTime - BornSimTime);
        LaserBombPhase phase = LaserBombMath.EvaluatePhase(
            elapsed,
            out float phaseProgress,
            out float beamIntensity,
            ArmDurationSec,
            FireDurationSec);

        if (phase == LaserBombPhase.Spent || (RetiredAtSimTime >= 0f && cursorSimTime >= RetiredAtSimTime - 0.005f))
        {
            HiddenForRewind = false;
            IsRetired = true;
            CurrentPhase = LaserBombPhase.Spent;
            HideAllBeams();
            Visible = false;
            Freeze = true;
            CollisionLayer = 0;
            CollisionMask = 0;
            _coreLight.Visible = false;
            return;
        }

        HiddenForRewind = false;
        IsRetired = false;
        _elapsedSec = elapsed;
        CurrentPhase = phase;
        Visible = true;
        _coreLight.Visible = true;
        CollisionLayer = PhysicsLayers.InteractiveProp;
        CollisionMask = PhysicsLayers.PropCollideMask;

        if (phase == LaserBombPhase.Arming)
        {
            _firingAnchorCaptured = false;
            Freeze = false;
            HideAllBeams();
        }
        else if (phase == LaserBombPhase.Firing)
        {
            Freeze = true;
            RenderBeamsAtCurrentPose(0.135f * beamIntensity, 0.044f * beamIntensity, beamIntensity, applyVoxelDamage: false, tickDt: 0.016f);
        }
        else
        {
            Freeze = true;
            HideAllBeams();
        }
    }

    private void RegisterWithRewind()
    {
        if (_registeredWithRewind) return;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind != null)
        {
            rewind.RegisterTrackedBody(BodyId, this, "laser_bomb");
            _registeredWithRewind = true;
        }
    }
}
