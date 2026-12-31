using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using Godot;

namespace DestructionSandbox.Props;

/// <summary>
/// Dynamic physical Shockwave Grenade (Layer-5 RigidBody3D with Jolt swept CCD, bouncing collisions,
/// God Hand grab compatibility, and lossless 15-second Time Rewind).
/// - Left-Click throws a 1.2s-fuse bouncing concussion grenade.
/// - Right-Click throws an impact-detonating concussion grenade.
/// - Detonates with ZERO smoke, ZERO fire, ZERO soot — just a crisp blinding flash and an
///   instant supersonic shockwave that flings everything around it violently outward!
/// </summary>
public partial class ShockwaveGrenadeBody : RigidBody3D
{
    private const float RewindRetentionSec = 16.5f;

    public int BodyId { get; private set; }
    public float BornSimTime { get; private set; }
    public float FuseDurationSec { get; private set; } = ShockwaveGrenadeMath.DefaultFuseDurationSec;
    public bool ImpactDetonate { get; private set; }
    public bool IsDetonated { get; private set; }
    public bool HiddenForRewind { get; private set; }
    public float RetiredAtSimTime { get; private set; } = -1f;
    public bool IsActiveInWorld => !IsDetonated && !HiddenForRewind && Visible;

    private Node3D _visualPivot = null!;
    private StandardMaterial3D _ventGlowMat = null!;
    private OmniLight3D _pulseLight = null!;
    private Action<Vector3>? _onShockwaveFlash;

    private float _simClock;
    private float _elapsedSec;
    private float _beepAccum;
    private bool _wasRewinding;
    private bool _registeredWithRewind;
    private bool _pendingImpactDetonate;

    public void Initialize(
        int bodyId,
        Vector3 spawnWorldPos,
        Vector3 initialLinearVelocity,
        Vector3 initialAngularVelocity,
        float simTime,
        bool impactDetonate,
        Action<Vector3>? onShockwaveFlash,
        float fuseDurationSec = ShockwaveGrenadeMath.DefaultFuseDurationSec)
    {
        BodyId = bodyId;
        BornSimTime = simTime;
        _simClock = simTime;
        _elapsedSec = 0f;
        ImpactDetonate = impactDetonate;
        FuseDurationSec = MathF.Max(0.25f, fuseDurationSec);
        _onShockwaveFlash = onShockwaveFlash;
        Name = $"ShockwaveGrenade_{bodyId}";

        // STRICT JOLT RULE: Scale == Vector3.One; unscaled CapsuleShape3D
        Scale = Vector3.One;
        CollisionLayer = PhysicsLayers.InteractiveProp;
        CollisionMask = PhysicsLayers.PropCollideMask;
        Mass = ShockwaveGrenadeMath.GrenadeMassKg;
        ContinuousCd = true;
        ContactMonitor = true;
        MaxContactsReported = 4;
        CanSleep = false;
        LinearDamp = 0.08f;
        AngularDamp = 0.14f;

        PhysicsMaterialOverride = new PhysicsMaterial
        {
            Friction = 0.78f,
            Bounce = impactDetonate ? 0.05f : 0.32f
        };

        var collider = new CollisionShape3D
        {
            Name = "ShockwaveGrenadeCollider",
            Shape = new CapsuleShape3D { Radius = 0.13f, Height = 0.36f }
        };
        AddChild(collider);

        _visualPivot = new Node3D { Name = "VisualPivot" };
        AddChild(_visualPivot);
        BuildGrenadeVisuals();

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

    private void BuildGrenadeVisuals()
    {
        // Sleek brushed titanium-silver flash/concussion canister with glowing cyan-white vent ports
        var bodyMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.82f, 0.88f, 0.94f),
            Metallic = 0.76f,
            Roughness = 0.24f
        };

        var darkBandMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.14f, 0.17f, 0.22f),
            Metallic = 0.65f,
            Roughness = 0.38f
        };

        var accentRingMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.32f, 0.86f, 1.0f),
            Metallic = 0.35f,
            Roughness = 0.22f,
            EmissionEnabled = true,
            Emission = new Color(0.28f, 0.88f, 1.0f),
            EmissionEnergyMultiplier = 1.6f
        };

        _ventGlowMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(0.92f, 0.99f, 1.0f),
            EmissionEnabled = true,
            Emission = new Color(0.55f, 0.94f, 1.0f),
            EmissionEnergyMultiplier = 3.2f
        };

        // Main cylindrical canister hull
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "CanisterHull",
            Mesh = new CylinderMesh { TopRadius = 0.115f, BottomRadius = 0.115f, Height = 0.28f, RadialSegments = 14 },
            MaterialOverride = bodyMat
        });

        // Top & bottom beveled endcaps
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "TopCap",
            Mesh = new CylinderMesh { TopRadius = 0.088f, BottomRadius = 0.115f, Height = 0.055f, RadialSegments = 14 },
            MaterialOverride = darkBandMat,
            Position = new Vector3(0f, 0.165f, 0f)
        });
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "BottomCap",
            Mesh = new CylinderMesh { TopRadius = 0.115f, BottomRadius = 0.088f, Height = 0.045f, RadialSegments = 14 },
            MaterialOverride = darkBandMat,
            Position = new Vector3(0f, -0.16f, 0f)
        });

        // Dark tactical belly grip collar
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "GripCollar",
            Mesh = new CylinderMesh { TopRadius = 0.121f, BottomRadius = 0.121f, Height = 0.10f, RadialSegments = 14 },
            MaterialOverride = darkBandMat
        });

        // Upper & lower glowing cyan status rings
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "UpperRing",
            Mesh = new CylinderMesh { TopRadius = 0.122f, BottomRadius = 0.122f, Height = 0.022f, RadialSegments = 16 },
            MaterialOverride = accentRingMat,
            Position = new Vector3(0f, 0.085f, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        });
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "LowerRing",
            Mesh = new CylinderMesh { TopRadius = 0.122f, BottomRadius = 0.122f, Height = 0.022f, RadialSegments = 16 },
            MaterialOverride = accentRingMat,
            Position = new Vector3(0f, -0.085f, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        });

        // 6 radial white-cyan flash vent ports around the canister belly
        var portMesh = new SphereMesh { Radius = 0.028f, Height = 0.056f, RadialSegments = 8, Rings = 5 };
        for (int i = 0; i < 6; i++)
        {
            float ang = i * (Mathf.Tau / 6.0f);
            _visualPivot.AddChild(new MeshInstance3D
            {
                Name = $"VentPort_{i}",
                Mesh = portMesh,
                MaterialOverride = _ventGlowMat,
                Position = new Vector3(MathF.Cos(ang) * 0.114f, 0f, MathF.Sin(ang) * 0.114f),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            });
        }

        // Top striker neck & spoon lever
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "FuseHead",
            Mesh = new CylinderMesh { TopRadius = 0.042f, BottomRadius = 0.052f, Height = 0.06f, RadialSegments = 10 },
            MaterialOverride = bodyMat,
            Position = new Vector3(0f, 0.215f, 0f)
        });
        _visualPivot.AddChild(new MeshInstance3D
        {
            Name = "SpoonLever",
            Mesh = new BoxMesh { Size = new Vector3(0.036f, 0.20f, 0.024f) },
            MaterialOverride = darkBandMat,
            Position = new Vector3(0.115f, 0.11f, 0f),
            RotationDegrees = new Vector3(0f, 0f, -12f)
        });

        _pulseLight = new OmniLight3D
        {
            LightColor = new Color(0.74f, 0.96f, 1.0f),
            OmniRange = 5.5f,
            OmniAttenuation = 1.6f,
            LightEnergy = 1.8f,
            ShadowEnabled = false
        };
        _visualPivot.AddChild(_pulseLight);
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
        if (IsDetonated || HiddenForRewind) return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false) return;

        if (ImpactDetonate && _elapsedSec > 0.04f && state.GetContactCount() > 0)
        {
            _pendingImpactDetonate = true;
        }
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
            SyncRewindState(_simClock);
        }

        _simClock += dt;

        if (IsDetonated || HiddenForRewind)
        {
            if (IsDetonated && RetiredAtSimTime >= 0f && (_simClock - RetiredAtSimTime) > RewindRetentionSec)
                QueueFree();
            return;
        }

        _elapsedSec = MathF.Max(0f, _simClock - BornSimTime);
        float progress = Math.Clamp(_elapsedSec / FuseDurationSec, 0f, 1f);

        // Accelerating bright cyan-white warning strobe right before concussive flash
        float pulseHz = Mathf.Lerp(5.0f, 24.0f, progress * progress);
        float pulse = 0.5f + 0.5f * MathF.Sin(_elapsedSec * pulseHz * Mathf.Tau);
        _ventGlowMat.EmissionEnergyMultiplier = Mathf.Lerp(2.8f, 11.5f, progress) * (0.65f + 0.55f * pulse);
        _pulseLight.LightEnergy = Mathf.Lerp(1.6f, 6.4f, progress) * (0.65f + 0.55f * pulse);

        float beepInterval = Mathf.Lerp(0.32f, 0.10f, progress);
        _beepAccum += dt;
        if (_beepAccum >= beepInterval)
        {
            _beepAccum = 0f;
            SandboxServices.Instance?.Audio?.PlayUiClick(Mathf.Lerp(1.35f, 2.20f, progress));
        }

        if (_pendingImpactDetonate || _elapsedSec >= FuseDurationSec)
        {
            _pendingImpactDetonate = false;
            Detonate();
        }
    }

    private void Detonate()
    {
        if (IsDetonated) return;
        Vector3 pos = GlobalPosition;

        IsDetonated = true;
        RetiredAtSimTime = _simClock;
        Visible = false;
        Freeze = true;
        CollisionLayer = 0;
        CollisionMask = 0;
        _pulseLight.Visible = false;

        _onShockwaveFlash?.Invoke(pos);
    }

    public void AnnihilateSilently()
    {
        if (IsDetonated || HiddenForRewind) return;
        IsDetonated = true;
        RetiredAtSimTime = _simClock;
        Visible = false;
        Freeze = true;
        CollisionLayer = 0;
        CollisionMask = 0;
        _pulseLight.Visible = false;
    }

    private void SyncRewindState(float cursorSimTime)
    {
        if (cursorSimTime < BornSimTime - 0.005f)
        {
            HiddenForRewind = true;
            IsDetonated = false;
            RetiredAtSimTime = -1f;
            Visible = false;
            Freeze = true;
            CollisionLayer = 0;
            CollisionMask = 0;
            _pulseLight.Visible = false;
            return;
        }

        if (RetiredAtSimTime >= 0f && cursorSimTime >= RetiredAtSimTime - 0.005f)
        {
            HiddenForRewind = false;
            IsDetonated = true;
            Visible = false;
            Freeze = true;
            CollisionLayer = 0;
            CollisionMask = 0;
            _pulseLight.Visible = false;
            return;
        }

        HiddenForRewind = false;
        IsDetonated = false;
        _elapsedSec = MathF.Max(0f, cursorSimTime - BornSimTime);
        Visible = true;
        Freeze = false;
        CollisionLayer = PhysicsLayers.InteractiveProp;
        CollisionMask = PhysicsLayers.PropCollideMask;
        _pulseLight.Visible = true;
    }

    private void RegisterWithRewind()
    {
        if (_registeredWithRewind) return;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind != null)
        {
            rewind.RegisterTrackedBody(BodyId, this, "shockwave_grenade");
            _registeredWithRewind = true;
        }
    }
}
