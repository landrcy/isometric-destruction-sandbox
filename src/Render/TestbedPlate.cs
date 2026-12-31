using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Render;

/// <summary>
/// Infinite Concrete-to-Hologram Architectural Testbed Plate (Wave 4 Cinema Realism):
/// - Solid Jolt StaticBody3D collider (Layer 1, 2.0m thick, exact Y = 0.0 top) spanning [-halfCore, +halfCore]
///   so debris and liquid water pour cleanly past the solid frontier into the void.
/// - Opaque alpha-scissored 2K cast concrete core dissolving geometrically into blazing cyan (#28E0FF)
///   holographic tiles across [halfCore - 4m .. halfCore + 6m].
/// - Continuous 520m x 520m translucent infinite cyan holographic coordinate field extending endlessly
///   into horizon depth fog, adapting seamlessly across Daylight, Golden Hour, and Dark Holodeck moods.
/// - Zero-GC pooled luminous cyan holographic wireframe flash + rising data-spark digitize VFX when
///   debris or fluid crosses past the solid core frontier.
/// - Sleek physical animated brushed-steel corner Wind Vane.
/// </summary>
public partial class TestbedPlate : Node3D, ITestbedPlate
{
    private const float SlabThickness = 2.0f;
    private const float InfiniteFieldSpanMeters = 520.0f;
    private const float DissolveMarginMeters = 7.5f;
    private const float VaneMaxCornerInset = 8.2f;

    private const int MaxDigitizeBursts = 48;
    private const int SparksPerBurst = 10;
    private const int TotalSparkInstances = MaxDigitizeBursts * SparksPerBurst;
    private const float DigitizeDurationSec = 0.65f;

    private struct DigitizeBurstSlot
    {
        public bool Active;
        public float Age;
        public float Duration;
        public float BaseScale;
        public Vector3 Origin;
        public Vector3 RingOrigin;
        public float SpinSpeed;
        public float InitialYaw;
        public MeshInstance3D WireCube;
        public MeshInstance3D RippleRing;
    }

    private struct SparkMotion
    {
        public Vector3 Offset;
        public Vector3 Velocity;
        public float Size;
        public float Phase;
    }

    public int SizeMeters { get; private set; } = 64;

    private StaticBody3D _body = null!;
    private CollisionShape3D _collisionShape = null!;
    private BoxShape3D _boxShape = null!;
    private MeshInstance3D _concreteCoreMesh = null!;
    private PlaneMesh _concreteCorePlane = null!;
    private MeshInstance3D _infiniteHoloMesh = null!;
    private readonly CollisionShape3D[] _ravineSplitColliders = new CollisionShape3D[4];
    private readonly BoxShape3D[] _ravineSplitShapes = new BoxShape3D[4];

    // Physical corner Wind Vane assembly
    private Node3D _windVaneRoot = null!;
    private Node3D _vanePivot = null!;
    private readonly Node3D[] _streamerSegments = new Node3D[3];

    // Pooled Hologram Digitize VFX (wireframe flash + ripple ring + single-draw-call rising sparks)
    private Node3D _digitizeRoot = null!;
    private readonly DigitizeBurstSlot[] _digitizePool = new DigitizeBurstSlot[MaxDigitizeBursts];
    private readonly SparkMotion[] _sparkMotions = new SparkMotion[TotalSparkInstances];
    private MultiMeshInstance3D _sparkMultiMeshNode = null!;
    private MultiMesh _sparkMultiMesh = null!;
    private StandardMaterial3D _wireframeMat = null!;
    private StandardMaterial3D _rippleMat = null!;
    private StandardMaterial3D _sparkMat = null!;
    private int _nextDigitizeSlot;
    private int _activeDigitizeCount;
    private double _lastSpawnTimeSec = -10.0;
    private Vector3 _lastSpawnPos;
    private uint _rngState = 0x9E3779B9u;

    private Vector3 _targetWind = new(2.5f, 0f, 1.0f);
    private float _currentYawRad;
    private float _yawVelocity;
    private float _smoothedSpeed = 2.7f;
    private float _flutterPhase;
    private LightingPresetKind _activeMood = LightingPresetKind.DaylightPhotoStudio;

    public override void _Ready()
    {
        Name = "TestbedPlate";

        int initialSize = SandboxServices.Instance?.Catalog?.Atmosphere?.BaseplateSizeMeters ?? 64;
        SizeMeters = SanitizeSize(initialSize);
        _activeMood = SandboxServices.Instance?.Catalog?.Atmosphere?.LightingPreset
            ?? LightingPresetKind.DaylightPhotoStudio;

        BuildBaseplateHierarchy();
        BuildWindVaneHierarchy();
        BuildDigitizeVfxPool();
        ApplyPlateGeometry(SizeMeters);
        SetLightingMood(_activeMood);

        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.TestbedPlate = this;
        }
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance != null && ReferenceEquals(SandboxServices.Instance.TestbedPlate, this))
        {
            SandboxServices.Instance.TestbedPlate = null;
        }
    }

    public void SetPlateSize(int sizeMeters)
    {
        int clamped = SanitizeSize(sizeMeters);
        if (clamped == SizeMeters && _concreteCoreMesh?.Mesh != null)
            return;

        SizeMeters = clamped;
        ApplyPlateGeometry(SizeMeters);
    }

    /// <summary>
    /// Opens or closes a voxel-quantized seismic ravine cutout in both the baseplate/hologram shaders
    /// AND the Jolt floor collider (swapping to 4 rotated perimeter slabs so debris falls into the chasm,
    /// then restoring the single continuous solid baseplate seamlessly when closed).
    /// </summary>
    public void SetSeismicRavineCutout(
        Vector3 center,
        Vector3 faultDir,
        float halfLen,
        float halfWidth,
        float seed,
        bool active)
    {
        Vector2 dir2 = new Vector2(faultDir.X, faultDir.Z);
        if (dir2.LengthSquared() < 1e-6f) dir2 = Vector2.Right;
        dir2 = dir2.Normalized();

        if (_concreteCoreMesh?.MaterialOverride is ShaderMaterial coreMat)
        {
            coreMat.SetShaderParameter("u_ravine_active", active ? 1.0f : 0.0f);
            coreMat.SetShaderParameter("u_ravine_center", new Vector2(center.X, center.Z));
            coreMat.SetShaderParameter("u_ravine_dir", dir2);
            coreMat.SetShaderParameter("u_ravine_half_len", halfLen);
            coreMat.SetShaderParameter("u_ravine_half_width", active ? halfWidth : 0.0f);
            coreMat.SetShaderParameter("u_ravine_seed", seed);
        }

        if (_infiniteHoloMesh?.MaterialOverride is ShaderMaterial holoMat)
        {
            holoMat.SetShaderParameter("u_ravine_active", active ? 1.0f : 0.0f);
            holoMat.SetShaderParameter("u_ravine_center", new Vector2(center.X, center.Z));
            holoMat.SetShaderParameter("u_ravine_dir", dir2);
            holoMat.SetShaderParameter("u_ravine_half_len", halfLen);
            holoMat.SetShaderParameter("u_ravine_half_width", active ? halfWidth : 0.0f);
            holoMat.SetShaderParameter("u_ravine_seed", seed);
        }

        bool openCollider = active && halfWidth > 0.22f;
        if (_collisionShape != null)
            _collisionShape.Disabled = openCollider;

        if (!openCollider)
        {
            for (int i = 0; i < 4; i++)
            {
                if (_ravineSplitColliders[i] != null)
                    _ravineSplitColliders[i].Disabled = true;
            }
            return;
        }

        // Orient 4 perimeter slab colliders cleanly around the open ravine slot!
        Vector3 dir3 = new(dir2.X, 0f, dir2.Y);
        Vector3 perp3 = new(-dir2.Y, 0f, dir2.X);
        var basis = new Basis(dir3, Vector3.Up, perp3);

        float slotHalfW = MathF.Max(0.28f, halfWidth * 0.88f);
        float slotHalfL = MathF.Max(1.0f, halfLen * 0.90f);
        const float span = 128.0f;
        float yCenter = -SlabThickness * 0.5f;
        Vector3 cFlat = new(center.X, yCenter, center.Z);

        // 0: +perp side slab
        _ravineSplitShapes[0].Size = new Vector3(span * 2.0f, SlabThickness, span);
        _ravineSplitColliders[0].Transform = new Transform3D(basis, cFlat + perp3 * (slotHalfW + span * 0.5f));
        _ravineSplitColliders[0].Disabled = false;

        // 1: -perp side slab
        _ravineSplitShapes[1].Size = new Vector3(span * 2.0f, SlabThickness, span);
        _ravineSplitColliders[1].Transform = new Transform3D(basis, cFlat - perp3 * (slotHalfW + span * 0.5f));
        _ravineSplitColliders[1].Disabled = false;

        // 2: +dir end cap
        _ravineSplitShapes[2].Size = new Vector3(span, SlabThickness, slotHalfW * 2.0f);
        _ravineSplitColliders[2].Transform = new Transform3D(basis, cFlat + dir3 * (slotHalfL + span * 0.5f));
        _ravineSplitColliders[2].Disabled = false;

        // 3: -dir end cap
        _ravineSplitShapes[3].Size = new Vector3(span, SlabThickness, slotHalfW * 2.0f);
        _ravineSplitColliders[3].Transform = new Transform3D(basis, cFlat - dir3 * (slotHalfL + span * 0.5f));
        _ravineSplitColliders[3].Disabled = false;
    }

    public void SetWindIndicator(Vector3 windVec)
    {
        _targetWind = new Vector3(windVec.X, 0f, windVec.Z);
    }

    public void SetLightingMood(LightingPresetKind preset)
    {
        _activeMood = preset;
        PbrMaterialFactory.ApplyBaseplateLightingMood(preset);

        if (_wireframeMat != null && _rippleMat != null && _sparkMat != null)
        {
            float glow = preset switch
            {
                LightingPresetKind.DarkHolodeck => 5.4f,
                LightingPresetKind.GoldenHourCinematic => 3.5f,
                _ => 2.8f
            };
            _wireframeMat.EmissionEnergyMultiplier = glow;
            _rippleMat.EmissionEnergyMultiplier = glow * 0.9f;
            _sparkMat.EmissionEnergyMultiplier = glow * 1.15f;
        }
    }

    public void SpawnDigitizeEffect(Vector3 worldPos, float scale = 1.0f)
    {
        if (_digitizeRoot == null) return;

        // Soft spatial+temporal throttle so huge waterfalls/avalanches create an electric curtain
        // along the entire boundary without saturating all 48 slots in one single point
        double now = Time.GetTicksMsec() * 0.001;
        if (now - _lastSpawnTimeSec < 0.032 && worldPos.DistanceSquaredTo(_lastSpawnPos) < 1.44f)
            return;

        _lastSpawnTimeSec = now;
        _lastSpawnPos = worldPos;

        int slotIdx = _nextDigitizeSlot;
        _nextDigitizeSlot = (_nextDigitizeSlot + 1) % MaxDigitizeBursts;

        ref var slot = ref _digitizePool[slotIdx];
        if (!slot.Active)
        {
            _activeDigitizeCount++;
        }

        float clampedScale = Mathf.Clamp(scale, 0.35f, 3.2f);
        slot.Active = true;
        slot.Age = 0f;
        slot.Duration = DigitizeDurationSec * Mathf.Lerp(0.85f, 1.25f, NextRand01());
        slot.BaseScale = clampedScale;
        slot.Origin = new Vector3(worldPos.X, Mathf.Max(worldPos.Y, -1.5f), worldPos.Z);
        slot.RingOrigin = new Vector3(worldPos.X, 0.035f, worldPos.Z);
        slot.InitialYaw = NextRand01() * Mathf.Tau;
        slot.SpinSpeed = (NextRand01() > 0.5f ? 1f : -1f) * (1.8f + NextRand01() * 2.2f);

        slot.WireCube.Visible = true;
        slot.WireCube.Position = slot.Origin;
        slot.WireCube.Rotation = new Vector3(0f, slot.InitialYaw, 0f);
        slot.WireCube.Scale = Vector3.One * (clampedScale * 0.72f);

        slot.RippleRing.Visible = true;
        slot.RippleRing.Position = slot.RingOrigin;
        slot.RippleRing.Scale = Vector3.One * (clampedScale * 0.5f);

        // Seed 10 rising cyan data-spark voxels for this burst
        int sparkBase = slotIdx * SparksPerBurst;
        for (int i = 0; i < SparksPerBurst; i++)
        {
            float ang = NextRand01() * Mathf.Tau;
            float rad = (0.18f + NextRand01() * 0.65f) * clampedScale;
            float speedOut = (0.6f + NextRand01() * 2.0f) * clampedScale;
            float speedUp = 2.6f + NextRand01() * 4.8f * Mathf.Sqrt(clampedScale);

            _sparkMotions[sparkBase + i] = new SparkMotion
            {
                Offset = new Vector3(Mathf.Cos(ang) * rad, (NextRand01() - 0.3f) * 0.6f * clampedScale, Mathf.Sin(ang) * rad),
                Velocity = new Vector3(Mathf.Cos(ang) * speedOut, speedUp, Mathf.Sin(ang) * speedOut),
                Size = (0.075f + NextRand01() * 0.095f) * Mathf.Clamp(clampedScale, 0.6f, 1.8f),
                Phase = NextRand01() * Mathf.Tau
            };
        }
    }

    public override void _Process(double delta)
    {
        float dt = Mathf.Clamp((float)delta, 0.0001f, 0.1f);
        UpdateWindVane(dt);
        if (_activeDigitizeCount > 0)
        {
            UpdateDigitizePool(dt);
        }
    }

    private void UpdateWindVane(float dt)
    {
        if (_vanePivot == null) return;

        float targetSpeed = _targetWind.Length();
        _smoothedSpeed = Mathf.Lerp(_smoothedSpeed, targetSpeed, 1f - Mathf.Exp(-5.0f * dt));

        float targetYaw = targetSpeed > 0.05f
            ? Mathf.Atan2(_targetWind.X, _targetWind.Z)
            : _currentYawRad;

        float angleDiff = Mathf.Wrap(targetYaw - _currentYawRad, -Mathf.Pi, Mathf.Pi);
        float stiffness = 18.0f + Mathf.Clamp(_smoothedSpeed * 2.2f, 0f, 38.0f);
        float damping = 2.0f * Mathf.Sqrt(stiffness) * 0.85f;
        _yawVelocity += (angleDiff * stiffness - _yawVelocity * damping) * dt;
        _currentYawRad = Mathf.Wrap(_currentYawRad + _yawVelocity * dt, -Mathf.Pi, Mathf.Pi);

        float speedNorm = Mathf.Clamp(_smoothedSpeed / 16.0f, 0f, 1.5f);
        _flutterPhase += dt * (4.0f + speedNorm * 22.0f);

        float microJitterYaw = (Mathf.Sin(_flutterPhase * 1.37f) * 0.65f + Mathf.Sin(_flutterPhase * 2.91f) * 0.35f)
            * (0.012f + speedNorm * 0.065f);
        float microJitterPitch = Mathf.Sin(_flutterPhase * 1.93f) * speedNorm * 0.025f;

        _vanePivot.Rotation = new Vector3(microJitterPitch, _currentYawRad + microJitterYaw, 0f);

        float droopAngle = Mathf.Lerp(-0.78f, -0.04f, Mathf.Clamp(speedNorm * 1.15f, 0f, 1f));
        for (int i = 0; i < _streamerSegments.Length; i++)
        {
            var seg = _streamerSegments[i];
            if (seg == null) continue;

            float wavePhase = _flutterPhase - i * 1.05f;
            float amp = (0.03f + speedNorm * 0.22f) * (1.0f + i * 0.38f);
            float yawWave = Mathf.Sin(wavePhase) * amp;
            float pitchWave = droopAngle * (i == 0 ? 1.0f : 0.22f) + Mathf.Cos(wavePhase * 1.3f) * amp * 0.35f;
            seg.Rotation = new Vector3(pitchWave, yawWave, 0f);
        }
    }

    private void UpdateDigitizePool(float dt)
    {
        int stillActive = 0;
        Transform3D hiddenXform = new(Basis.FromScale(new Vector3(0.0001f, 0.0001f, 0.0001f)), new Vector3(0f, -9999f, 0f));

        for (int s = 0; s < MaxDigitizeBursts; s++)
        {
            ref var slot = ref _digitizePool[s];
            int sparkBase = s * SparksPerBurst;

            if (!slot.Active)
                continue;

            slot.Age += dt;
            float t = slot.Age / Mathf.Max(slot.Duration, 0.05f);
            if (t >= 1.0f)
            {
                slot.Active = false;
                slot.WireCube.Visible = false;
                slot.RippleRing.Visible = false;
                for (int i = 0; i < SparksPerBurst; i++)
                {
                    _sparkMultiMesh.SetInstanceTransform(sparkBase + i, hiddenXform);
                }
                continue;
            }

            stillActive++;

            // Holographic wireframe cube flashes bright, rises slightly, expands & collapses cleanly
            float inv = 1.0f - t;
            float easeOut = 1.0f - inv * inv * inv;
            float wireScale = slot.BaseScale * (0.68f + easeOut * 0.95f) * Mathf.Clamp(inv * 1.35f, 0.04f, 1.0f);
            slot.WireCube.Position = slot.Origin + new Vector3(0f, easeOut * 0.85f * slot.BaseScale, 0f);
            slot.WireCube.Rotation = new Vector3(t * 0.8f, slot.InitialYaw + slot.SpinSpeed * slot.Age, t * 0.5f);
            slot.WireCube.Scale = Vector3.One * Mathf.Max(0.02f, wireScale);

            // Flat holographic ripple square ring expands outward on Y = 0.035m
            float ringScale = slot.BaseScale * (0.55f + easeOut * 2.25f);
            slot.RippleRing.Scale = new Vector3(ringScale, 1.0f, ringScale);
            slot.RippleRing.Visible = t < 0.82f;

            // Update 10 rising holographic cyan data sparks with slight digital step jitter
            for (int i = 0; i < SparksPerBurst; i++)
            {
                ref readonly var sp = ref _sparkMotions[sparkBase + i];
                float age = slot.Age;
                float drag = 1.0f - Mathf.Exp(-2.2f * age);
                Vector3 pos = slot.Origin + sp.Offset
                    + new Vector3(sp.Velocity.X * drag * 0.55f, sp.Velocity.Y * age - 0.8f * age * age, sp.Velocity.Z * drag * 0.55f);

                // Subtle quantized holographic flicker
                float flicker = 0.55f + 0.45f * Mathf.Sin(age * 28.0f + sp.Phase);
                float sz = sp.Size * inv * (0.6f + 0.6f * flicker);
                if (sz < 0.005f)
                {
                    _sparkMultiMesh.SetInstanceTransform(sparkBase + i, hiddenXform);
                }
                else
                {
                    Basis b = Basis.FromEuler(new Vector3(age * 3.0f, sp.Phase + age * 4.5f, 0f)).Scaled(new Vector3(sz, sz * 1.85f, sz));
                    _sparkMultiMesh.SetInstanceTransform(sparkBase + i, new Transform3D(b, pos));
                }
            }
        }

        _activeDigitizeCount = stillActive;
    }

    private static int SanitizeSize(int sizeMeters)
    {
        if (sizeMeters <= 0) return 64;
        return Mathf.Clamp(sizeMeters, 16, 128);
    }

    private void BuildBaseplateHierarchy()
    {
        // Solid Jolt collider strictly covering the concrete core [-halfCore, +halfCore] at exact Y = 0.0
        _body = new StaticBody3D
        {
            Name = "BaseplateBody",
            CollisionLayer = 1, // Layer 1 = "Baseplate" in project.godot
            CollisionMask = 0,
            PhysicsMaterialOverride = new PhysicsMaterial
            {
                Friction = 0.86f,
                Bounce = 0.04f
            }
        };
        AddChild(_body);

        _boxShape = new BoxShape3D();
        _collisionShape = new CollisionShape3D
        {
            Name = "BaseplateCollider",
            Shape = _boxShape,
            Position = new Vector3(0f, -SlabThickness * 0.5f, 0f) // Top plane at exact Y = 0.0
        };
        _body.AddChild(_collisionShape);

        for (int i = 0; i < 4; i++)
        {
            _ravineSplitShapes[i] = new BoxShape3D { Size = new Vector3(16f, SlabThickness, 16f) };
            _ravineSplitColliders[i] = new CollisionShape3D
            {
                Name = $"BaseplateRavineSplit_{i}",
                Shape = _ravineSplitShapes[i],
                Disabled = true
            };
            _body.AddChild(_ravineSplitColliders[i]);
        }

        // Layer A: Opaque alpha-scissored 2K cast concrete core + glowing cyan tile dissolve frontier at Y = 0.0
        _concreteCorePlane = new PlaneMesh
        {
            SubdivideWidth = 1,
            SubdivideDepth = 1
        };
        _concreteCoreMesh = new MeshInstance3D
        {
            Name = "ConcreteCoreMesh",
            Mesh = _concreteCorePlane,
            Position = Vector3.Zero,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        _body.AddChild(_concreteCoreMesh);

        // Layer B: Continuous 520m x 520m translucent glowing cyan holographic coordinate field at Y = -0.008m
        var holoPlane = new PlaneMesh
        {
            Size = new Vector2(InfiniteFieldSpanMeters, InfiniteFieldSpanMeters),
            SubdivideWidth = 1,
            SubdivideDepth = 1
        };
        _infiniteHoloMesh = new MeshInstance3D
        {
            Name = "InfiniteHologramField",
            Mesh = holoPlane,
            Position = new Vector3(0f, -0.008f, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        AddChild(_infiniteHoloMesh);
    }

    private void ApplyPlateGeometry(int sizeMeters)
    {
        float half = sizeMeters * 0.5f;

        _boxShape.Size = new Vector3(sizeMeters, SlabThickness, sizeMeters);
        _collisionShape.Position = new Vector3(0f, -SlabThickness * 0.5f, 0f);

        float concreteSpan = (half + DissolveMarginMeters) * 2.0f;
        _concreteCorePlane.Size = new Vector2(concreteSpan, concreteSpan);
        _concreteCoreMesh.MaterialOverride = PbrMaterialFactory.GetBaseplateMaterial(half);
        _infiniteHoloMesh.MaterialOverride = PbrMaterialFactory.GetHologramFieldMaterial(half);

        // Anchor physical Wind Vane firmly on the solid concrete SW corner (inside the dissolve frontier)
        if (_windVaneRoot != null)
        {
            float inset = Mathf.Clamp(half * 0.25f, 5.2f, VaneMaxCornerInset);
            _windVaneRoot.Position = new Vector3(-half + inset, 0f, half - inset);
        }
    }

    private void BuildDigitizeVfxPool()
    {
        _digitizeRoot = new Node3D
        {
            Name = "HologramDigitizeVfx",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_digitizeRoot);

        Color cyan = Color.FromHtml("#28E0FF");
        _wireframeMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(0.55f, 0.96f, 1.0f, 0.92f),
            EmissionEnabled = true,
            Emission = cyan,
            EmissionEnergyMultiplier = 2.8f,
            NoDepthTest = false
        };

        _rippleMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(0.35f, 0.92f, 1.0f, 0.85f),
            EmissionEnabled = true,
            Emission = cyan,
            EmissionEnergyMultiplier = 2.5f
        };

        _sparkMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(0.75f, 0.98f, 1.0f, 0.96f),
            EmissionEnabled = true,
            Emission = cyan,
            EmissionEnergyMultiplier = 3.2f
        };

        ArrayMesh wireCubeMesh = BuildWireframeCubeMesh();
        ArrayMesh rippleMesh = BuildHologramSquareRingMesh();

        for (int i = 0; i < MaxDigitizeBursts; i++)
        {
            var wire = new MeshInstance3D
            {
                Name = $"DigitizeWire_{i}",
                Mesh = wireCubeMesh,
                MaterialOverride = _wireframeMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                Visible = false
            };
            _digitizeRoot.AddChild(wire);

            var ring = new MeshInstance3D
            {
                Name = $"DigitizeRing_{i}",
                Mesh = rippleMesh,
                MaterialOverride = _rippleMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                Visible = false
            };
            _digitizeRoot.AddChild(ring);

            _digitizePool[i] = new DigitizeBurstSlot
            {
                Active = false,
                WireCube = wire,
                RippleRing = ring
            };
        }

        // Single-draw-call pooled MultiMesh for all 480 rising cyan holographic data-spark voxels
        _sparkMultiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            InstanceCount = TotalSparkInstances,
            Mesh = new BoxMesh { Size = Vector3.One }
        };

        Transform3D hiddenXform = new(Basis.FromScale(new Vector3(0.0001f, 0.0001f, 0.0001f)), new Vector3(0f, -9999f, 0f));
        for (int i = 0; i < TotalSparkInstances; i++)
        {
            _sparkMultiMesh.SetInstanceTransform(i, hiddenXform);
        }

        _sparkMultiMeshNode = new MultiMeshInstance3D
        {
            Name = "DigitizeSparkPool",
            Multimesh = _sparkMultiMesh,
            MaterialOverride = _sparkMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        _digitizeRoot.AddChild(_sparkMultiMeshNode);
    }

    private static ArrayMesh BuildWireframeCubeMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Lines);

        float h = 0.5f;
        Vector3[] v =
        [
            new(-h, -h, -h), new( h, -h, -h), new( h, -h,  h), new(-h, -h,  h),
            new(-h,  h, -h), new( h,  h, -h), new( h,  h,  h), new(-h,  h,  h),
        ];

        int[] edges =
        [
            0,1, 1,2, 2,3, 3,0,
            4,5, 5,6, 6,7, 7,4,
            0,4, 1,5, 2,6, 3,7,
            // Internal holographic cross-diagonals
            0,6, 1,7, 2,4, 3,5
        ];

        for (int i = 0; i < edges.Length; i++)
        {
            st.AddVertex(v[edges[i]]);
        }
        return st.Commit();
    }

    private static ArrayMesh BuildHologramSquareRingMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Lines);

        float outer = 0.65f;
        float inner = 0.42f;
        Vector3[] o =
        [
            new(-outer, 0f, -outer), new(outer, 0f, -outer),
            new(outer, 0f, outer), new(-outer, 0f, outer)
        ];
        Vector3[] n =
        [
            new(-inner, 0f, -inner), new(inner, 0f, -inner),
            new(inner, 0f, inner), new(-inner, 0f, inner)
        ];

        for (int i = 0; i < 4; i++)
        {
            int next = (i + 1) & 3;
            st.AddVertex(o[i]); st.AddVertex(o[next]);
            st.AddVertex(n[i]); st.AddVertex(n[next]);
            st.AddVertex(o[i]); st.AddVertex(n[i]);
        }
        return st.Commit();
    }

    private float NextRand01()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return (x & 0x00FFFFFFu) / 16777216.0f;
    }

    private void BuildWindVaneHierarchy()
    {
        _windVaneRoot = new Node3D
        {
            Name = "CornerWindVane",
            Scale = Vector3.One * 1.40f,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_windVaneRoot);

        var steelMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#687482"),
            Metallic = 0.88f,
            Roughness = 0.26f
        };
        var darkMetalMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#222831"),
            Metallic = 0.72f,
            Roughness = 0.36f
        };
        var accentMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#E64A28"),
            Metallic = 0.16f,
            Roughness = 0.32f
        };
        var streamerMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#F25C34"),
            Metallic = 0.05f,
            Roughness = 0.48f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };

        var compassPad = new MeshInstance3D
        {
            Name = "CompassPlinthPad",
            Mesh = new CylinderMesh
            {
                TopRadius = 0.56f,
                BottomRadius = 0.62f,
                Height = 0.06f,
                RadialSegments = 28
            },
            Position = new Vector3(0f, 0.03f, 0f),
            MaterialOverride = darkMetalMat
        };
        _windVaneRoot.AddChild(compassPad);

        var baseFlange = new MeshInstance3D
        {
            Name = "MountingFlange",
            Mesh = new CylinderMesh
            {
                TopRadius = 0.26f,
                BottomRadius = 0.34f,
                Height = 0.14f,
                RadialSegments = 20
            },
            Position = new Vector3(0f, 0.10f, 0f),
            MaterialOverride = steelMat
        };
        _windVaneRoot.AddChild(baseFlange);

        for (int i = 0; i < 4; i++)
        {
            float ang = i * Mathf.Pi * 0.5f;
            var pip = new MeshInstance3D
            {
                Name = $"CardinalPip_{i}",
                Mesh = new BoxMesh { Size = new Vector3(0.045f, 0.03f, 0.18f) },
                Position = new Vector3(Mathf.Sin(ang) * 0.43f, 0.07f, Mathf.Cos(ang) * 0.43f),
                Rotation = new Vector3(0f, ang, 0f),
                MaterialOverride = i == 0 ? accentMat : steelMat
            };
            _windVaneRoot.AddChild(pip);
        }

        var mast = new MeshInstance3D
        {
            Name = "SpireMast",
            Mesh = new CylinderMesh
            {
                TopRadius = 0.024f,
                BottomRadius = 0.068f,
                Height = 3.55f,
                RadialSegments = 16
            },
            Position = new Vector3(0f, 1.825f, 0f),
            MaterialOverride = steelMat
        };
        _windVaneRoot.AddChild(mast);

        var finial = new MeshInstance3D
        {
            Name = "ApexFinial",
            Mesh = new SphereMesh { Radius = 0.055f, Height = 0.11f, RadialSegments = 14, Rings = 8 },
            Position = new Vector3(0f, 3.62f, 0f),
            MaterialOverride = darkMetalMat
        };
        _windVaneRoot.AddChild(finial);

        _vanePivot = new Node3D
        {
            Name = "VanePivot",
            Position = new Vector3(0f, 3.22f, 0f)
        };
        _windVaneRoot.AddChild(_vanePivot);

        var hub = new MeshInstance3D
        {
            Name = "PivotHub",
            Mesh = new CylinderMesh { TopRadius = 0.055f, BottomRadius = 0.055f, Height = 0.14f, RadialSegments = 16 },
            MaterialOverride = darkMetalMat
        };
        _vanePivot.AddChild(hub);

        var shaft = new MeshInstance3D
        {
            Name = "VaneShaft",
            Mesh = new CylinderMesh { TopRadius = 0.018f, BottomRadius = 0.018f, Height = 1.68f, RadialSegments = 12 },
            Rotation = new Vector3(Mathf.Pi * 0.5f, 0f, 0f),
            Position = new Vector3(0f, 0f, 0.06f),
            MaterialOverride = steelMat
        };
        _vanePivot.AddChild(shaft);

        var arrowHead = new MeshInstance3D
        {
            Name = "ArrowCone",
            Mesh = new CylinderMesh
            {
                TopRadius = 0.004f,
                BottomRadius = 0.115f,
                Height = 0.42f,
                RadialSegments = 4
            },
            Rotation = new Vector3(Mathf.Pi * 0.5f, 0f, Mathf.Pi * 0.25f),
            Position = new Vector3(0f, 0f, 0.94f),
            MaterialOverride = accentMat
        };
        _vanePivot.AddChild(arrowHead);

        var tailFin = new MeshInstance3D
        {
            Name = "TailFin",
            Mesh = BuildTailFinMesh(),
            Position = new Vector3(0f, 0f, -0.78f),
            MaterialOverride = steelMat
        };
        _vanePivot.AddChild(tailFin);

        var counterWeight = new MeshInstance3D
        {
            Name = "CounterWeight",
            Mesh = new SphereMesh { Radius = 0.052f, Height = 0.104f, RadialSegments = 12, Rings = 8 },
            Position = new Vector3(0f, 0f, -0.82f),
            MaterialOverride = darkMetalMat
        };
        _vanePivot.AddChild(counterWeight);

        Node3D parent = _vanePivot;
        float[] segLengths = [0.46f, 0.44f, 0.40f];
        float[] segHeights = [0.14f, 0.11f, 0.075f];
        for (int i = 0; i < _streamerSegments.Length; i++)
        {
            var segPivot = new Node3D
            {
                Name = $"StreamerSeg_{i}",
                Position = i == 0
                    ? new Vector3(0f, -0.04f, 0.24f)
                    : new Vector3(0f, 0f, segLengths[i - 1])
            };
            parent.AddChild(segPivot);

            var ribbon = new MeshInstance3D
            {
                Name = $"RibbonMesh_{i}",
                Mesh = new BoxMesh { Size = new Vector3(0.012f, segHeights[i], segLengths[i]) },
                Position = new Vector3(0f, 0f, segLengths[i] * 0.5f),
                MaterialOverride = streamerMat
            };
            segPivot.AddChild(ribbon);

            _streamerSegments[i] = segPivot;
            parent = segPivot;
        }
    }

    private static ArrayMesh BuildTailFinMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        float halfT = 0.012f;
        Vector3 p0 = new(0f, -0.14f, 0.24f);
        Vector3 p1 = new(0f,  0.22f, 0.12f);
        Vector3 p2 = new(0f,  0.28f, -0.26f);
        Vector3 p3 = new(0f, -0.16f, -0.20f);

        Vector3 offset = new(halfT, 0f, 0f);
        AddQuad(st, p0 + offset, p1 + offset, p2 + offset, p3 + offset, Vector3.Right);
        AddQuad(st, p3 - offset, p2 - offset, p1 - offset, p0 - offset, Vector3.Left);
        AddQuadAutoNormal(st, p0 + offset, p0 - offset, p1 - offset, p1 + offset);
        AddQuadAutoNormal(st, p1 + offset, p1 - offset, p2 - offset, p2 + offset);
        AddQuadAutoNormal(st, p2 + offset, p2 - offset, p3 - offset, p3 + offset);
        AddQuadAutoNormal(st, p3 + offset, p3 - offset, p0 - offset, p0 + offset);

        return st.Commit();
    }

    private static void AddQuad(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal)
    {
        st.SetNormal(normal); st.SetUV(new Vector2(a.X, a.Z)); st.AddVertex(a);
        st.SetNormal(normal); st.SetUV(new Vector2(b.X, b.Z)); st.AddVertex(b);
        st.SetNormal(normal); st.SetUV(new Vector2(c.X, c.Z)); st.AddVertex(c);
        st.SetNormal(normal); st.SetUV(new Vector2(a.X, a.Z)); st.AddVertex(a);
        st.SetNormal(normal); st.SetUV(new Vector2(c.X, c.Z)); st.AddVertex(c);
        st.SetNormal(normal); st.SetUV(new Vector2(d.X, d.Z)); st.AddVertex(d);
    }

    private static void AddQuadAutoNormal(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        Vector3 n = (c - a).Cross(b - a).Normalized();
        AddQuad(st, a, b, c, d, n);
    }
}
