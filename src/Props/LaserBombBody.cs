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
    private readonly MeshInstance3D[] _hitFlareCores = new MeshInstance3D[LaserBombMath.SpigotCount];
    private readonly ShaderMaterial?[] _beamShaderMats = new ShaderMaterial?[LaserBombMath.SpigotCount];
    private readonly ShaderMaterial?[] _beamCoreShaderMats = new ShaderMaterial?[LaserBombMath.SpigotCount];

    private Action<Vector3, Vector3, bool>? _onSpawnBeamSpark;
    private Shader? _beamShader;

    private float _simClock;
    private float _elapsedSec;
    private float _cutTickAccum;
    private float _beepAccum;
    private float _audioCooldown;
    private bool _wasRewinding;
    private bool _registeredWithRewind;
    private bool _lockAnchorCaptured;
    private bool _firingIgnited;
    private Vector3 _lockStartPos;
    private Basis _lockStartBasis = Basis.Identity;
    private Vector3 _lockedFiringPos;
    private Basis _lockedFiringBasis = Basis.Identity;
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
            RadialSegments = 16,
            Rings = 2,
            CapTop = false,
            CapBottom = false
        };

        var fallbackCoreMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = isFreeze ? new Color(0.86f, 0.99f, 1.0f) : new Color(1.0f, 0.88f, 0.72f),
            EmissionEnabled = true,
            Emission = isFreeze ? new Color(0.24f, 0.92f, 1.0f) : new Color(1.0f, 0.24f, 0.06f),
            EmissionEnergyMultiplier = 3.4f
        };

        var fallbackOuterMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Mix,
            AlbedoColor = isFreeze ? new Color(0.06f, 0.54f, 1.0f, 0.36f) : new Color(0.92f, 0.04f, 0.12f, 0.38f),
            EmissionEnabled = true,
            Emission = isFreeze ? new Color(0.06f, 0.68f, 1.0f) : new Color(1.0f, 0.08f, 0.08f),
            EmissionEnergyMultiplier = 2.4f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        // 2-layer multi-tone impact flare: wide glowing crimson/sapphire bloom + incandescent white-gold / ice-white core
        var flareHaloMesh = new SphereMesh { Radius = 0.36f, Height = 0.72f, RadialSegments = 12, Rings = 8 };
        var flareHaloMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Mix,
            AlbedoColor = isFreeze ? new Color(0.08f, 0.66f, 1.0f, 0.46f) : new Color(1.0f, 0.14f, 0.05f, 0.48f),
            EmissionEnabled = true,
            Emission = isFreeze ? new Color(0.10f, 0.78f, 1.0f) : new Color(1.0f, 0.20f, 0.04f),
            EmissionEnergyMultiplier = 2.9f,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        var flareCoreMesh = new SphereMesh { Radius = 0.14f, Height = 0.28f, RadialSegments = 10, Rings = 6 };
        var flareCoreMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = isFreeze ? new Color(0.94f, 1.0f, 1.0f) : new Color(1.0f, 0.94f, 0.78f),
            EmissionEnabled = true,
            Emission = isFreeze ? new Color(0.84f, 0.99f, 1.0f) : new Color(1.0f, 0.76f, 0.34f),
            EmissionEnergyMultiplier = 4.6f
        };

        // Multi-tone 4-stop color palettes (NEVER flat 1-color!)
        Color coreCol = isFreeze ? new Color(0.95f, 1.0f, 1.0f) : new Color(1.0f, 0.95f, 0.80f);
        Color innerCol = isFreeze ? new Color(0.24f, 0.95f, 1.0f) : new Color(1.0f, 0.38f, 0.04f);
        Color midCol = isFreeze ? new Color(0.04f, 0.64f, 1.0f) : new Color(1.0f, 0.06f, 0.05f);
        Color outerCol = isFreeze ? new Color(0.08f, 0.18f, 0.96f) : new Color(0.60f, 0.01f, 0.18f);

        for (int i = 0; i < LaserBombMath.SpigotCount; i++)
        {
            Material outerMat = fallbackOuterMat;
            Material coreMat = fallbackCoreMat;

            if (_beamShader != null)
            {
                var shHalo = new ShaderMaterial { Shader = _beamShader };
                shHalo.SetShaderParameter("core_color", coreCol);
                shHalo.SetShaderParameter("inner_color", innerCol);
                shHalo.SetShaderParameter("mid_color", midCol);
                shHalo.SetShaderParameter("outer_color", outerCol);
                shHalo.SetShaderParameter("halo_mode", 1.0f);
                shHalo.SetShaderParameter("edge_power", 2.6f);
                shHalo.SetShaderParameter("core_power", 5.5f);
                shHalo.SetShaderParameter("scroll_speed", isFreeze ? 18.0f : 26.0f);
                shHalo.SetShaderParameter("intensity", isFreeze ? 2.4f : 2.6f);
                shHalo.SetShaderParameter("opacity_scale", 0.54f);
                shHalo.SetShaderParameter("beam_length", 12.0f);
                _beamShaderMats[i] = shHalo;
                outerMat = shHalo;

                var shCore = new ShaderMaterial { Shader = _beamShader };
                shCore.SetShaderParameter("core_color", coreCol);
                shCore.SetShaderParameter("inner_color", innerCol);
                shCore.SetShaderParameter("mid_color", midCol);
                shCore.SetShaderParameter("outer_color", outerCol);
                shCore.SetShaderParameter("halo_mode", 0.0f);
                shCore.SetShaderParameter("edge_power", 1.9f);
                shCore.SetShaderParameter("core_power", 6.2f);
                shCore.SetShaderParameter("scroll_speed", isFreeze ? 22.0f : 30.0f);
                shCore.SetShaderParameter("intensity", isFreeze ? 3.2f : 3.5f);
                shCore.SetShaderParameter("opacity_scale", 0.96f);
                shCore.SetShaderParameter("beam_length", 12.0f);
                _beamCoreShaderMats[i] = shCore;
                coreMat = shCore;
            }
            else
            {
                _beamShaderMats[i] = null;
                _beamCoreShaderMats[i] = null;
            }

            var outer = new MeshInstance3D
            {
                Name = $"BeamBloomHalo_{i:D2}",
                Mesh = beamCyl,
                MaterialOverride = outerMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                ExtraCullMargin = 180.0f,
                Visible = false
            };
            _beamWorldRoot.AddChild(outer);
            _beamOuters[i] = outer;

            var core = new MeshInstance3D
            {
                Name = $"BeamPlasmaCore_{i:D2}",
                Mesh = beamCyl,
                MaterialOverride = coreMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                ExtraCullMargin = 180.0f,
                Visible = false
            };
            _beamWorldRoot.AddChild(core);
            _beamCores[i] = core;

            var flare = new MeshInstance3D
            {
                Name = $"BeamFlareHalo_{i:D2}",
                Mesh = flareHaloMesh,
                MaterialOverride = flareHaloMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                Visible = false
            };
            _beamWorldRoot.AddChild(flare);
            _hitFlares[i] = flare;

            var flareCore = new MeshInstance3D
            {
                Name = $"BeamFlareCore_{i:D2}",
                Mesh = flareCoreMesh,
                MaterialOverride = flareCoreMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                Visible = false
            };
            _beamWorldRoot.AddChild(flareCore);
            _hitFlareCores[i] = flareCore;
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

        // Final 0.75 seconds: smoothly level & lock completely STILL, then project steady targeting sightlines!
        float remainingArm = ArmDurationSec - _elapsedSec;
        if (remainingArm <= 0.75f)
        {
            EnsureSteadyLockPose(remainingArm);

            float sightAlpha = Math.Clamp(1.0f - remainingArm / 0.75f, 0.20f, 1.0f);
            RenderBeamsAtCurrentPose(
                outerRadius: 0.065f * sightAlpha,
                coreRadius: 0.022f,
                intensity: 0.55f + 0.35f * pulse,
                applyVoxelDamage: false,
                tickDt: dt);
        }
        else
        {
            HideAllBeams();
        }
    }

    private void EnsureSteadyLockPose(float remainingArmSec)
    {
        if (!_lockAnchorCaptured)
        {
            _lockAnchorCaptured = true;
            _lockStartPos = GlobalPosition;
            _lockStartBasis = GlobalTransform.Basis.Orthonormalized();
            float keepYaw = GlobalRotation.Y;
            _lockedFiringBasis = new Basis(Vector3.Up, keepYaw).Orthonormalized();
            _lockedFiringPos = _lockStartPos + new Vector3(0f, LaserBombMath.FiringHoverLiftMeters, 0f);
            Freeze = true;
            LinearVelocity = Vector3.Zero;
            AngularVelocity = Vector3.Zero;
        }

        // Smoothly glide into level hover during the first 0.22s of lock-on, then stay 100% motionless!
        float lockElapsed = MathF.Max(0f, 0.75f - remainingArmSec);
        float t = Math.Clamp(lockElapsed / 0.22f, 0f, 1f);
        float smooth = t * t * (3f - 2f * t);
        Vector3 pos = _lockStartPos.Lerp(_lockedFiringPos, smooth);
        Basis basis = _lockStartBasis.GetRotationQuaternion().Slerp(_lockedFiringBasis.GetRotationQuaternion(), smooth) is Quaternion q
            ? new Basis(q).Orthonormalized()
            : _lockedFiringBasis;
        GlobalTransform = new Transform3D(basis, pos);
    }

    private void UpdateFiringPhase(float dt, float phaseProgress, float beamIntensity)
    {
        float fireElapsed = _elapsedSec - ArmDurationSec;

        if (!_lockAnchorCaptured)
            EnsureSteadyLockPose(0f);

        // Stay 100% STILL throughout the entire 2.0-second laser firing burst (zero spin, zero wobble!)
        GlobalTransform = new Transform3D(_lockedFiringBasis, _lockedFiringPos);

        if (!_firingIgnited)
        {
            _firingIgnited = true;
            _cutTickAccum = CutTickIntervalSec; // immediate cut/freeze on first firing frame!

            var services = SandboxServices.Instance;
            services?.Camera?.AddTrauma(0.18f);
            services?.Audio?.PlayImpact(new ImpactAudioEvent(
                Variant == LaserBombVariant.CryoFreeze ? "glass" : "steel",
                PropPhysicsUtil.ToSys(_lockedFiringPos),
                Variant == LaserBombVariant.CryoFreeze ? 62f : 94f,
                true));
        }

        // Blazing core emission while all 12 lasers fire at full power
        float shimmer = 0.92f + 0.14f * MathF.Sin(fireElapsed * 52.0f);
        _accentMat.EmissionEnergyMultiplier = 9.5f * shimmer;
        _lensMat.EmissionEnergyMultiplier = 14.0f * shimmer;
        _coreLight.LightEnergy = 7.6f * beamIntensity * shimmer;

        _cutTickAccum += dt;
        bool doVoxelTick = _cutTickAccum >= CutTickIntervalSec;
        float stepDt = doVoxelTick ? _cutTickAccum : dt;
        if (doVoxelTick)
            _cutTickAccum = 0f;

        // Multi-tone blooming laser dimensions: vivid plasma core (0.092m) inside wide soft bloom aura (0.28m)
        float outerR = (Variant == LaserBombVariant.CryoFreeze ? 0.27f : 0.29f) * (0.95f + 0.06f * MathF.Sin(fireElapsed * 44f)) * beamIntensity;
        float coreR = (Variant == LaserBombVariant.CryoFreeze ? 0.088f : 0.095f) * beamIntensity;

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
                outerRadius: 0.22f * fade,
                coreRadius: 0.072f * fade,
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
        PhysicsDirectSpaceState3D? spaceState = GetWorld3D()?.DirectSpaceState;
        bool isFreeze = Variant == LaserBombVariant.CryoFreeze;

        Transform3D xform = GlobalTransform;
        Basis worldBasis = xform.Basis.Orthonormalized();
        Vector3 center = xform.Origin;

        int totalModified = 0;
        int hitCount = 0;
        Vector3 lastHitPos = center;
        VoxelMaterial lastDomMat = VoxelMaterial.Concrete;

        // First pass: raycast all 12 spigots up to 160m (effectively infinite) and STOP STRICTLY at the closest
        // solid hit across BOTH static voxels (3D DDA) AND dynamic/static Jolt physics bodies + floor!
        Span<bool> hasVoxelHit = stackalloc bool[LaserBombMath.SpigotCount];
        Span<bool> hasSolidHit = stackalloc bool[LaserBombMath.SpigotCount];
        Span<Vector3> tips = stackalloc Vector3[LaserBombMath.SpigotCount];
        Span<Vector3> dirs = stackalloc Vector3[LaserBombMath.SpigotCount];
        Span<Vector3> ends = stackalloc Vector3[LaserBombMath.SpigotCount];
        Span<Vector3> normals = stackalloc Vector3[LaserBombMath.SpigotCount];
        var hitBodies = new Node?[LaserBombMath.SpigotCount];

        Godot.Collections.Array<Rid>? excludeSelf = null;
        if (spaceState != null)
            excludeSelf = new Godot.Collections.Array<Rid> { GetRid() };

        int lastVoxelHitIdx = -1;
        for (int i = 0; i < LaserBombMath.SpigotCount; i++)
        {
            System.Numerics.Vector3 sd = LaserBombMath.LocalSpigotDirections[i];
            Vector3 worldDir = (worldBasis * new Vector3(sd.X, sd.Y, sd.Z)).Normalized();
            Vector3 tip = center + worldDir * LaserBombMath.SpigotTipRadiusMeters;

            tips[i] = tip;
            dirs[i] = worldDir;

            float bestDist = LaserBombMath.LaserRangeMeters;
            Vector3 bestEnd = tip + worldDir * bestDist;
            Vector3 bestNorm = -worldDir;
            bool isVoxel = false;
            bool isSolid = false;

            // 1) Clamp against baseplate ground plane y = 0.02 if pointing downward
            if (worldDir.Y < -0.005f && tip.Y > 0.03f)
            {
                float tFloor = (0.02f - tip.Y) / worldDir.Y;
                if (tFloor > 0.04f && tFloor < bestDist)
                {
                    bestDist = tFloor;
                    bestEnd = tip + worldDir * tFloor;
                    bestNorm = Vector3.Up;
                    isSolid = true;
                }
            }

            // 2) Exact 3D DDA raycast against static voxels (walls, buildings, vehicles, terrain)
            if (voxel != null && voxel.TryRaycastStaticVoxel(tip, worldDir, bestDist, out Vector3 vHitPos, out Vector3 vHitNormal, out _))
            {
                float d = tip.DistanceTo(vHitPos);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestEnd = vHitPos;
                    bestNorm = vHitNormal;
                    isVoxel = true;
                    isSolid = true;
                }
            }

            // 3) Jolt physics raycast against ALL solid world layers (catches dynamic detached slabs, barrels, props, floor!)
            if (spaceState != null && bestDist > 0.06f)
            {
                var query = PhysicsRayQueryParameters3D.Create(tip, tip + worldDir * bestDist, PhysicsLayers.SolidWorld, excludeSelf);
                query.CollideWithAreas = false;
                query.CollideWithBodies = true;
                var hit = spaceState.IntersectRay(query);
                if (hit.Count > 0)
                {
                    Vector3 pHit = (Vector3)hit["position"];
                    Vector3 pNorm = (Vector3)hit["normal"];
                    float d = tip.DistanceTo(pHit);
                    // Only override static voxel hit if physics solid (e.g., fallen dynamic chunk or prop) is strictly closer!
                    if (d + 0.02f < bestDist)
                    {
                        bestDist = d;
                        bestEnd = pHit;
                        bestNorm = pNorm.LengthSquared() > 1e-4f ? pNorm.Normalized() : -worldDir;
                        isSolid = true;
                        isVoxel = false;
                        if (hit.ContainsKey("collider") && hit["collider"].Obj is Node colNode)
                            hitBodies[i] = colNode;
                    }
                }
            }

            hasVoxelHit[i] = isVoxel;
            hasSolidHit[i] = isSolid;
            ends[i] = bestEnd;
            normals[i] = bestNorm;
            if (isVoxel)
                lastVoxelHitIdx = i;
        }

        // Second pass: align all 12 multi-tone blooming beams with ScaledLocal + apply Plasma-Saw cuts or Cryo-Freeze!
        for (int i = 0; i < LaserBombMath.SpigotCount; i++)
        {
            Vector3 tip = tips[i];
            Vector3 end = ends[i];
            Vector3 dir = dirs[i];
            float len = tip.DistanceTo(end);

            if (len < 0.05f)
            {
                _beamOuters[i].Visible = false;
                _beamCores[i].Visible = false;
                _hitFlares[i].Visible = false;
                _hitFlareCores[i].Visible = false;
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
            {
                _beamShaderMats[i]!.SetShaderParameter("beam_length", len);
                _beamShaderMats[i]!.SetShaderParameter("intensity", (isFreeze ? 2.4f : 2.7f) * intensity);
            }

            _beamCores[i].Visible = true;
            _beamCores[i].GlobalTransform = new Transform3D(
                cylAim.ScaledLocal(new Vector3(coreRadius, len, coreRadius)),
                beamMid);
            if (_beamCoreShaderMats[i] != null)
            {
                _beamCoreShaderMats[i]!.SetShaderParameter("beam_length", len);
                _beamCoreShaderMats[i]!.SetShaderParameter("intensity", (isFreeze ? 3.2f : 3.6f) * intensity);
            }

            // Show blazing 2-tone contact bloom flare whenever a laser stops on ANY solid object or floor
            bool showFlare = hasSolidHit[i] && intensity > 0.25f;
            _hitFlares[i].Visible = showFlare;
            _hitFlareCores[i].Visible = showFlare;
            if (showFlare)
            {
                float pulse = 0.88f + 0.22f * MathF.Sin(_elapsedSec * 46f + i);
                float fs = (isFreeze ? 1.05f : 1.15f) * intensity * pulse;
                Vector3 flarePos = end + normals[i] * 0.05f;
                _hitFlares[i].GlobalPosition = flarePos;
                _hitFlares[i].Scale = Vector3.One * MathF.Max(0.05f, fs);
                _hitFlareCores[i].GlobalPosition = flarePos;
                _hitFlareCores[i].Scale = Vector3.One * MathF.Max(0.05f, fs * 0.92f);
            }

            if (applyVoxelDamage && hasSolidHit[i])
            {
                hitCount++;
                lastHitPos = end;
                bool solveNow = (i == lastVoxelHitIdx);

                if (hasVoxelHit[i] && voxel != null)
                {
                    if (isFreeze)
                    {
                        int frozen = voxel.ApplyCryoFreeze(end, LaserBombMath.FreezeLaserRadiusMeters, out _);
                        totalModified += frozen;

                        for (int k = 0; k < 2; k++)
                            _onSpawnBeamSpark?.Invoke(end + normals[i] * 0.06f, normals[i], true);
                    }
                    else
                    {
                        Vector3 segStart = end - dir * 0.08f;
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
                else if (!isFreeze && hitBodies[i] != null)
                {
                    // Red Plasma laser also cuts/heats blocking dynamic chunks and explosive barrels!
                    ToolController.Instance?.ApplyToolDebrisImpact(hitBodies[i], end, 0.55f, damage: 45f, impulseForce: 8f);
                    services?.Props?.ApplyHeatToProps(end, 0.95f, heat: 3.4f);
                    for (int k = 0; k < 2; k++)
                        _onSpawnBeamSpark?.Invoke(end + normals[i] * 0.06f, normals[i], false);
                }
                else if (isFreeze && hitBodies[i] != null)
                {
                    for (int k = 0; k < 2; k++)
                        _onSpawnBeamSpark?.Invoke(end + normals[i] * 0.06f, normals[i], true);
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
            if (_hitFlareCores[i] != null) _hitFlareCores[i].Visible = false;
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
            _lockAnchorCaptured = false;
            _firingIgnited = false;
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
            _lockAnchorCaptured = false;
            _firingIgnited = false;
            Freeze = false;
            HideAllBeams();
        }
        else if (phase == LaserBombPhase.Firing)
        {
            Freeze = true;
            RenderBeamsAtCurrentPose(0.27f * beamIntensity, 0.090f * beamIntensity, beamIntensity, applyVoxelDamage: false, tickDt: 0.016f);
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
