using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using Godot;

namespace DestructionSandbox.Props;

/// <summary>
/// Dynamic physical Dynamite bundle (Layer-5 RigidBody3D with Jolt swept CCD, bouncing collisions,
/// God Hand grab compatibility, visibly burning 2.0-second sparking cord fuse, glass-crash penetration,
/// compact surgical explosion, and lossless 15-second Time Rewind retirement/restoration).
/// </summary>
public partial class DynamiteBody : RigidBody3D
{
    private const int FuseSegmentCount = 6;
    private const float FuseBaseZ = 0.21f;
    private const float FuseTotalLength = 0.26f;
    private const float RewindRetentionSec = 16.5f;

    public int BodyId { get; private set; }
    public float BornSimTime { get; private set; }
    public float FuseDurationSec { get; private set; } = DynamiteThrowMath.DefaultFuseDurationSec;
    public float FuseRemainingSec { get; private set; } = DynamiteThrowMath.DefaultFuseDurationSec;
    public bool IsDetonated { get; private set; }
    public bool HiddenForRewind { get; private set; }
    public float RetiredAtSimTime { get; private set; } = -1f;
    public bool IsActiveInWorld => !IsDetonated && !HiddenForRewind && Visible;

    private Node3D _visualPivot = null!;
    private MeshInstance3D[] _fuseSegments = Array.Empty<MeshInstance3D>();
    private Vector3[] _fuseSegmentBasePos = Array.Empty<Vector3>();
    private Vector3[] _fuseSegmentBaseRot = Array.Empty<Vector3>();
    private Node3D _sparkTipNode = null!;
    private MeshInstance3D _sparkBeadMesh = null!;
    private StandardMaterial3D _sparkBeadMat = null!;
    private StandardMaterial3D _stickPaperMat = null!;
    private OmniLight3D _fuseLight = null!;
    private CpuParticles3D _sparkParticles = null!;
    private CpuParticles3D _smokeParticles = null!;

    private Vector3 _prevLinearVelocity;
    private float _audioCooldown;
    private float _sizzleAudioAccum;
    private float _glassSmashCooldown;
    private float _simClock;
    private bool _wasRewinding;
    private bool _registeredWithRewind;
    private bool _pendingGlassCrash;
    private Vector3 _pendingGlassPos;
    private Vector3 _pendingGlassNormal;
    private Vector3 _pendingGlassVelocity;
    private float _pendingGlassSpeed;
    private bool _pendingBounceThud;
    private Vector3 _pendingBouncePos;
    private float _pendingBounceEnergy;
    private readonly Random _rng = new();

    public void Initialize(
        int bodyId,
        Vector3 spawnWorldPos,
        Vector3 initialLinearVelocity,
        Vector3 initialAngularVelocity,
        float simTime,
        float fuseDurationSec = DynamiteThrowMath.DefaultFuseDurationSec)
    {
        BodyId = bodyId;
        BornSimTime = simTime;
        _simClock = simTime;
        FuseDurationSec = MathF.Max(0.25f, fuseDurationSec);
        FuseRemainingSec = FuseDurationSec;
        Name = $"Dynamite_{bodyId}";

        // STRICT JOLT RULE: Scale == Vector3.One; unscaled BoxShape3D matching 3-stick bundle envelope
        Scale = Vector3.One;
        CollisionLayer = PhysicsLayers.InteractiveProp;
        CollisionMask = PhysicsLayers.PropCollideMask;
        Mass = DynamiteThrowMath.StickMassKg;
        ContinuousCd = true;
        ContactMonitor = true;
        MaxContactsReported = 6;
        CanSleep = false; // Lit sizzling dynamite stays awake until it explodes
        LinearDamp = 0.05f;
        AngularDamp = 0.09f;

        PhysicsMaterialOverride = new PhysicsMaterial
        {
            Friction = 0.92f,
            Bounce = 0.12f
        };

        var collider = new CollisionShape3D
        {
            Name = "DynamiteBoxCollider",
            Shape = new BoxShape3D { Size = new Vector3(0.22f, 0.19f, 0.44f) }
        };
        AddChild(collider);

        _visualPivot = new Node3D { Name = "VisualPivot" };
        AddChild(_visualPivot);
        BuildDynamiteVisuals();

        // Orient initially along throw direction for clean silhouette on launch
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
        UpdateFuseVisuals(0f);
    }

    private void BuildDynamiteVisuals()
    {
        // Classic 3-stick crimson wax-paper bundle cinched with matte black tape bands
        _stickPaperMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.80f, 0.14f, 0.10f),
            Roughness = 0.56f,
            Metallic = 0.04f
        };

        var capMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.85f, 0.76f, 0.60f),
            Roughness = 0.78f,
            Metallic = 0.0f
        };

        var tapeMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.11f, 0.13f, 0.16f),
            Roughness = 0.60f,
            Metallic = 0.12f
        };

        var fuseCordMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.88f, 0.82f, 0.68f),
            Roughness = 0.88f,
            Metallic = 0.0f
        };

        // 3 cylindrical sticks packed in a tight triangle cross-section along local Z
        Vector2[] stickOffsets =
        [
            new(-0.054f, -0.032f),
            new(0.054f, -0.032f),
            new(0.000f, 0.054f)
        ];

        var stickMesh = new CylinderMesh
        {
            TopRadius = 0.054f,
            BottomRadius = 0.054f,
            Height = 0.41f,
            RadialSegments = 10,
            Rings = 1
        };

        var capMesh = new CylinderMesh
        {
            TopRadius = 0.048f,
            BottomRadius = 0.048f,
            Height = 0.018f,
            RadialSegments = 10,
            Rings = 1
        };

        for (int i = 0; i < stickOffsets.Length; i++)
        {
            Vector2 off = stickOffsets[i];
            var stick = new MeshInstance3D
            {
                Name = $"Stick_{i}",
                Mesh = stickMesh,
                Position = new Vector3(off.X, off.Y, 0f),
                RotationDegrees = new Vector3(90f, 0f, 0f),
                MaterialOverride = _stickPaperMat
            };
            _visualPivot.AddChild(stick);

            // Parchment crimped ends at both caps
            foreach (float endZ in new[] { -0.208f, 0.208f })
            {
                var cap = new MeshInstance3D
                {
                    Mesh = capMesh,
                    Position = new Vector3(off.X, off.Y, endZ),
                    RotationDegrees = new Vector3(90f, 0f, 0f),
                    MaterialOverride = capMat
                };
                _visualPivot.AddChild(cap);
            }
        }

        // Two matte black tape bands cinching the 3-stick bundle together
        var bandMesh = new BoxMesh { Size = new Vector3(0.226f, 0.194f, 0.044f) };
        foreach (float bandZ in new[] { -0.105f, 0.105f })
        {
            var band = new MeshInstance3D
            {
                Mesh = bandMesh,
                Position = new Vector3(0f, 0.010f, bandZ),
                MaterialOverride = tapeMat
            };
            _visualPivot.AddChild(band);
        }

        // Braided curved cord fuse (6 segments that visibly burn down from tip -> cap over 2.0s!)
        _fuseSegments = new MeshInstance3D[FuseSegmentCount];
        _fuseSegmentBasePos = new Vector3[FuseSegmentCount];
        _fuseSegmentBaseRot = new Vector3[FuseSegmentCount];

        float segLen = FuseTotalLength / FuseSegmentCount;
        var segMesh = new CylinderMesh
        {
            TopRadius = 0.013f,
            BottomRadius = 0.014f,
            Height = segLen * 1.15f,
            RadialSegments = 6,
            Rings = 1
        };

        for (int s = 0; s < FuseSegmentCount; s++)
        {
            float frac = (s + 0.5f) / FuseSegmentCount;
            Vector3 p = EvaluateFuseLocalPoint(frac);
            Vector3 pNext = EvaluateFuseLocalPoint(MathF.Min(1f, frac + 0.08f));
            Vector3 dir = (pNext - p).Normalized();
            float pitchDeg = 90f - Mathf.RadToDeg(MathF.Asin(Math.Clamp(dir.Y, -1f, 1f)));
            float yawDeg = Mathf.RadToDeg(MathF.Atan2(dir.X, dir.Z));

            _fuseSegmentBasePos[s] = p;
            _fuseSegmentBaseRot[s] = new Vector3(pitchDeg, yawDeg, 0f);

            var segNode = new MeshInstance3D
            {
                Name = $"FuseSeg_{s}",
                Mesh = segMesh,
                Position = p,
                RotationDegrees = _fuseSegmentBaseRot[s],
                MaterialOverride = fuseCordMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            _visualPivot.AddChild(segNode);
            _fuseSegments[s] = segNode;
        }

        // Live burning fuse tip: glowing spark bead + warm flickering OmniLight3D + world-space sparks & wisps!
        _sparkTipNode = new Node3D
        {
            Name = "FuseSparkTip",
            Position = EvaluateFuseLocalPoint(1.0f)
        };
        _visualPivot.AddChild(_sparkTipNode);

        _sparkBeadMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(1.0f, 0.94f, 0.72f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.74f, 0.22f),
            EmissionEnergyMultiplier = 6.5f
        };

        _sparkBeadMesh = new MeshInstance3D
        {
            Name = "SparkCore",
            Mesh = new SphereMesh { Radius = 0.042f, Height = 0.084f, RadialSegments = 8, Rings = 5 },
            MaterialOverride = _sparkBeadMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        _sparkTipNode.AddChild(_sparkBeadMesh);

        _fuseLight = new OmniLight3D
        {
            Name = "FuseLight",
            LightColor = new Color(1.0f, 0.66f, 0.20f),
            LightEnergy = 2.6f,
            OmniRange = 4.6f,
            ShadowEnabled = false
        };
        _sparkTipNode.AddChild(_fuseLight);

        // Sizzling golden-amber spark shower trailing behind in world space!
        var sparkGrad = new Gradient();
        sparkGrad.AddPoint(0.0f, new Color(1.0f, 0.98f, 0.80f, 1.0f));
        sparkGrad.AddPoint(0.45f, new Color(1.0f, 0.62f, 0.14f, 0.95f));
        sparkGrad.AddPoint(1.0f, new Color(0.95f, 0.22f, 0.04f, 0.0f));

        var sparkPartMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.72f, 0.24f),
            EmissionEnergyMultiplier = 4.2f
        };

        _sparkParticles = new CpuParticles3D
        {
            Name = "FuseSparks",
            LocalCoords = false,
            Emitting = true,
            Amount = 26,
            Lifetime = 0.26f,
            Explosiveness = 0.08f,
            Randomness = 0.55f,
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Sphere,
            EmissionSphereRadius = 0.025f,
            Direction = Vector3.Up,
            Spread = 165f,
            Gravity = new Vector3(0f, -6.5f, 0f),
            InitialVelocityMin = 1.6f,
            InitialVelocityMax = 4.6f,
            ScaleAmountMin = 0.65f,
            ScaleAmountMax = 1.25f,
            ColorRamp = sparkGrad,
            Mesh = new BoxMesh
            {
                Size = new Vector3(0.026f, 0.056f, 0.026f),
                Material = sparkPartMat
            }
        };
        _sparkTipNode.AddChild(_sparkParticles);

        // Subtle thin white-gray fuse smoke wisp trail (light & airy, never messy!)
        var smokeGrad = new Gradient();
        smokeGrad.AddPoint(0.0f, new Color(0.94f, 0.92f, 0.88f, 0.46f));
        smokeGrad.AddPoint(0.55f, new Color(0.86f, 0.86f, 0.88f, 0.24f));
        smokeGrad.AddPoint(1.0f, new Color(0.80f, 0.82f, 0.86f, 0.0f));

        var smokePartMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            VertexColorUseAsAlbedo = true,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        _smokeParticles = new CpuParticles3D
        {
            Name = "FuseSmokeWisp",
            LocalCoords = false,
            Emitting = true,
            Amount = 14,
            Lifetime = 0.55f,
            Randomness = 0.35f,
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Sphere,
            EmissionSphereRadius = 0.025f,
            Direction = Vector3.Up,
            Spread = 35f,
            Gravity = new Vector3(0f, 1.9f, 0f),
            InitialVelocityMin = 0.35f,
            InitialVelocityMax = 0.95f,
            ScaleAmountMin = 0.65f,
            ScaleAmountMax = 1.35f,
            ColorRamp = smokeGrad,
            Mesh = new SphereMesh
            {
                Radius = 0.048f,
                Height = 0.096f,
                RadialSegments = 6,
                Rings = 4,
                Material = smokePartMat
            }
        };
        _sparkTipNode.AddChild(_smokeParticles);
    }

    private static Vector3 EvaluateFuseLocalPoint(float t)
    {
        float u = Math.Clamp(t, 0f, 1f);
        float z = FuseBaseZ + u * FuseTotalLength;
        float y = 0.054f + MathF.Sin(u * MathF.PI * 0.85f) * 0.085f + u * 0.045f;
        float x = MathF.Sin(u * MathF.PI * 1.4f) * 0.028f;
        return new Vector3(x, y, z);
    }

    private void RegisterWithRewind()
    {
        if (_registeredWithRewind) return;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind != null)
        {
            rewind.RegisterTrackedBody(BodyId, this, "dynamite");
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
        if (IsDetonated || HiddenForRewind) return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            _prevLinearVelocity = state.LinearVelocity;
            return;
        }

        int contacts = state.GetContactCount();
        float deltaSpeed = (state.LinearVelocity - _prevLinearVelocity).Length();
        if (contacts > 0)
        {
            float preSpeed = _prevLinearVelocity.Length();
            Vector3 hitPos = state.GetContactColliderPosition(0);
            Vector3 hitNormal = state.GetContactLocalNormal(0);

            // Fast thrown dynamite can smash right through fragile glass panes & bounce inside the room!
            if (_glassSmashCooldown <= 0f && preSpeed >= DynamiteThrowMath.GlassBreakSpeedMps)
            {
                _pendingGlassCrash = true;
                _pendingGlassPos = hitPos;
                _pendingGlassNormal = hitNormal;
                _pendingGlassVelocity = _prevLinearVelocity;
                _pendingGlassSpeed = preSpeed;
            }

            if (deltaSpeed >= 1.4f)
            {
                float energy = 0.5f * Mass * deltaSpeed * deltaSpeed;
                if (energy > _pendingBounceEnergy)
                {
                    _pendingBounceEnergy = energy;
                    _pendingBouncePos = hitPos;
                    _pendingBounceThud = true;
                }
            }

            // Realistic taped-bundle grip on contact: stops bundles from skating 3m away on smooth floors
            // while preserving 100% pure ballistic arcs in mid-air and fast glass-crash penetration!
            if (!_pendingGlassCrash)
            {
                float step = MathF.Max(0.001f, state.Step);
                float horizDamp = MathF.Exp(-8.5f * step);
                float angDamp = MathF.Exp(-9.0f * step);
                Vector3 lv = state.LinearVelocity;
                state.LinearVelocity = new Vector3(lv.X * horizDamp, lv.Y, lv.Z * horizDamp);
                state.AngularVelocity *= angDamp;
            }
        }

        _prevLinearVelocity = state.LinearVelocity;
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        if (_audioCooldown > 0f)
            _audioCooldown = MathF.Max(0f, _audioCooldown - dt);
        if (_glassSmashCooldown > 0f)
            _glassSmashCooldown = MathF.Max(0f, _glassSmashCooldown - dt);

        if (!_registeredWithRewind)
            RegisterWithRewind();

        var rewind = SandboxServices.Instance?.TimeRewind;
        bool isRewinding = rewind?.IsRewinding ?? false;

        if (isRewinding)
        {
            _wasRewinding = true;
            float rewindMult = (rewind as DestructionSandbox.Rewind.TimeRewindEngine)?.RewindSpeedMultiplier ?? 1.8f;
            _simClock = MathF.Max(0f, _simClock - dt * rewindMult);
            SyncRewindState(_simClock);
            return;
        }

        if (_wasRewinding)
        {
            _wasRewinding = false;
            if (HiddenForRewind && _simClock < BornSimTime - 0.005f)
            {
                QueueFree();
                return;
            }
        }

        _simClock += dt;

        if (IsDetonated)
        {
            // Keep retired stick quietly in the 15s rewind window, then free cleanly once aged out
            if (RetiredAtSimTime >= 0f && (_simClock - RetiredAtSimTime) > RewindRetentionSec)
                QueueFree();
            return;
        }

        // Process queued glass crash safely outside _IntegrateForces
        if (_pendingGlassCrash)
        {
            _pendingGlassCrash = false;
            TryCrashThroughGlass(_pendingGlassPos, _pendingGlassNormal, _pendingGlassVelocity, _pendingGlassSpeed);
        }

        // Crisp wooden/cardboard bounce foley on floor & wall impacts
        if (_pendingBounceThud)
        {
            _pendingBounceThud = false;
            float energy = _pendingBounceEnergy;
            _pendingBounceEnergy = 0f;
            if (_audioCooldown <= 0f)
            {
                _audioCooldown = 0.09f;
                SandboxServices.Instance?.Audio?.PlayImpact(
                    new ImpactAudioEvent("wood", PropPhysicsUtil.ToSys(_pendingBouncePos), Math.Clamp(energy * 0.45f, 8f, 45f), false));
            }
        }

        // Void safety cull
        if (GlobalPosition.Y < -42.0f)
        {
            RetireAfterDetonation();
            return;
        }

        // Advance the 2.0-second live burning fuse!
        FuseRemainingSec -= dt;
        UpdateFuseVisuals(dt);

        // Sizzling fuse crackle audio ticks accelerating as detonation approaches
        float progress = 1.0f - DynamiteThrowMath.EvaluateFuseFraction(FuseRemainingSec, FuseDurationSec);
        _sizzleAudioAccum += dt;
        float tickInterval = Mathf.Lerp(0.22f, 0.08f, progress);
        if (_sizzleAudioAccum >= tickInterval)
        {
            _sizzleAudioAccum = 0f;
            SandboxServices.Instance?.Audio?.PlayUiClick(Mathf.Lerp(1.65f, 2.25f, progress));
        }

        if (FuseRemainingSec <= 0f)
        {
            Detonate();
        }
    }

    private void TryCrashThroughGlass(Vector3 hitPos, Vector3 hitNormal, Vector3 preImpactVelocity, float impactSpeed)
    {
        if (SandboxServices.Instance?.Structural is not IVoxelSandboxEngine voxelEngine)
            return;

        if (voxelEngine.TrySampleStaticVoxelAt(hitPos, hitNormal, out string matId, out Vector3 voxelCenter, out _)
            && string.Equals(matId, "glass", StringComparison.OrdinalIgnoreCase))
        {
            _glassSmashCooldown = 0.14f;
            Vector3 inwardDir = preImpactVelocity.LengthSquared() > 1e-4f
                ? preImpactVelocity.Normalized()
                : -hitNormal;
            Vector3 push = inwardDir * Math.Clamp(impactSpeed * 0.65f, 4.5f, 9.5f);
            voxelEngine.RipVoxelClusterAt(voxelCenter, hitNormal, push, radiusMeters: 0.45f);

            // Step cleanly past the shattered glass plane & preserve true pre-impact inward velocity so the stick tumbles INSIDE the room!
            GlobalPosition += inwardDir * 0.34f + Vector3.Up * 0.08f;
            Vector3 carryVel = preImpactVelocity * 0.68f;
            carryVel.Y = MathF.Max(carryVel.Y, 1.15f);
            LinearVelocity = carryVel;
            _prevLinearVelocity = carryVel;
        }
    }

    private void UpdateFuseVisuals(float dt)
    {
        float remainingFrac = DynamiteThrowMath.EvaluateFuseFraction(FuseRemainingSec, FuseDurationSec);
        float progress = 1.0f - remainingFrac;

        for (int s = 0; s < _fuseSegments.Length; s++)
        {
            float segStart = s / (float)_fuseSegments.Length;
            float segEnd = (s + 1) / (float)_fuseSegments.Length;
            MeshInstance3D seg = _fuseSegments[s];
            if (remainingFrac <= segStart + 0.01f)
            {
                seg.Visible = false;
            }
            else if (remainingFrac >= segEnd)
            {
                seg.Visible = true;
                seg.Scale = Vector3.One;
            }
            else
            {
                seg.Visible = true;
                float localScale = Math.Clamp((remainingFrac - segStart) / (segEnd - segStart), 0.12f, 1.0f);
                seg.Scale = new Vector3(1f, localScale, 1f);
            }
        }

        // Move incandescent spark head + OmniLight3D + particle emitters smoothly down the shrinking cord!
        _sparkTipNode.Position = EvaluateFuseLocalPoint(remainingFrac);

        float flicker = 0.78f + (float)_rng.NextDouble() * 0.48f;
        float urgentPulse = progress > 0.75f
            ? (0.65f + 0.35f * MathF.Sin(_simClock * 34.0f))
            : 1.0f;

        _sparkBeadMesh.Scale = Vector3.One * (Mathf.Lerp(0.85f, 1.45f, progress) * flicker);
        _sparkBeadMat.EmissionEnergyMultiplier = Mathf.Lerp(5.5f, 10.5f, progress) * flicker;
        _fuseLight.LightEnergy = Mathf.Lerp(2.2f, 5.2f, progress) * flicker * urgentPulse;

        // Subtle red-orange pre-detonation warning glow on the sticks in the final 0.35s
        if (FuseRemainingSec <= 0.35f)
        {
            float urgent = Math.Clamp(1.0f - FuseRemainingSec / 0.35f, 0f, 1f);
            float flash = 0.5f + 0.5f * MathF.Sin(_simClock * 42.0f);
            _stickPaperMat.EmissionEnabled = true;
            _stickPaperMat.Emission = new Color(1.0f, 0.34f, 0.08f);
            _stickPaperMat.EmissionEnergyMultiplier = urgent * (1.2f + 2.4f * flash);
        }
        else
        {
            _stickPaperMat.EmissionEnabled = false;
            _stickPaperMat.EmissionEnergyMultiplier = 0f;
        }
    }

    public void ApplyNearbyBlast(BlastEvent blast)
    {
        if (IsDetonated || HiddenForRewind) return;

        Vector3 origin = PropPhysicsUtil.ToGodot(blast.WorldOrigin);
        Vector3 delta = GlobalPosition - origin;
        float dist = delta.Length();
        float reach = blast.Radius * 1.65f;
        if (dist > reach || reach <= 0.01f)
            return;

        float falloff = Math.Clamp(1.0f - dist / reach, 0f, 1f);
        Vector3 dir = dist > 0.05f ? delta / dist : Vector3.Up;
        Sleeping = false;
        ApplyCentralImpulse((dir + Vector3.Up * 0.40f).Normalized() * (blast.Impulse * falloff * 0.14f));

        // Close blast cooks off the dynamite quickly (0.14s–0.32s) for snappy chain reactions!
        if (dist <= blast.Radius * 1.18f)
        {
            float stagger = Math.Clamp(0.14f + dist * 0.07f, 0.14f, 0.34f);
            FuseRemainingSec = MathF.Min(FuseRemainingSec, stagger);
        }
    }

    private void Detonate()
    {
        if (IsDetonated) return;

        Vector3 pos = GlobalPosition;
        var services = SandboxServices.Instance;

        RetireAfterDetonation();

        // Crisp bright golden-orange dynamite flash + small surgical voxel explosion!
        if (GetParent() is Node3D parent)
            PropPhysicsUtil.SpawnBlastFlashVfx(parent, pos, DynamiteThrowMath.BlastRadiusMeters * 0.95f, new Color(1.0f, 0.72f, 0.24f));

        services?.TriggerBlast(new BlastEvent(
            PropPhysicsUtil.ToSys(pos),
            DynamiteThrowMath.BlastRadiusMeters,
            DynamiteThrowMath.BlastImpulse,
            DynamiteThrowMath.StructuralDamage,
            DynamiteThrowMath.FireSplashRadius
        ));
    }

    public void AnnihilateSilently()
    {
        if (IsDetonated || HiddenForRewind) return;
        RetireAfterDetonation();
    }

    private void RetireAfterDetonation()
    {
        IsDetonated = true;
        RetiredAtSimTime = _simClock;
        Visible = false;
        Freeze = true;
        CollisionLayer = 0;
        CollisionMask = 0;
        _fuseLight.Visible = false;
        _sparkParticles.Emitting = false;
        _smokeParticles.Emitting = false;
    }

    private void SyncRewindState(float cursorSimTime)
    {
        if (cursorSimTime < BornSimTime - 0.005f)
        {
            HiddenForRewind = true;
            Visible = false;
            _fuseLight.Visible = false;
            _sparkParticles.Emitting = false;
            _smokeParticles.Emitting = false;
            return;
        }

        HiddenForRewind = false;

        if (IsDetonated && RetiredAtSimTime >= 0f && cursorSimTime < RetiredAtSimTime - 0.005f)
        {
            // Un-detonate cleanly as rewind plays backward past the explosion!
            IsDetonated = false;
            RetiredAtSimTime = -1f;
            Visible = true;
            CollisionLayer = PhysicsLayers.InteractiveProp;
            CollisionMask = PhysicsLayers.PropCollideMask;
            _fuseLight.Visible = true;
            _sparkParticles.Emitting = true;
            _smokeParticles.Emitting = true;
        }

        if (!IsDetonated)
        {
            Visible = true;
            float elapsed = MathF.Max(0f, cursorSimTime - BornSimTime);
            FuseRemainingSec = Math.Clamp(FuseDurationSec - elapsed, 0.02f, FuseDurationSec);
            UpdateFuseVisuals(0f);
        }
    }
}
