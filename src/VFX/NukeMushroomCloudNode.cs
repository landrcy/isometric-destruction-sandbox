using System;
using System.Collections.Generic;
using DestructionSandbox.Tools;
using Godot;

namespace DestructionSandbox.VFX;

/// <summary>
/// Ultra-fast 100% pure-voxel nuclear mushroom cloud rendered in ONE single GPU-instanced
/// MultiMeshInstance3D of translucent, HDR-blooming 3D voxel cubes snapped cleanly to a discrete
/// 0.50m voxel pixel grid — zero high-poly spheres, zero 3D FBM fragment shaders, zero OmniLight3Ds!
///
/// Renders all iconic mushroom cloud layers with crisp volumetric voxel anatomy:
///  1) Blinding white-gold thermal flash core cubes
///  2) Boiling toroidal cauliflower Mushroom Cap (blazing orange-gold underside -> sunlit cream/ash crown)
///  3) Towering hourglass Fire &amp; Dust Stem rising from ground zero into the cap
///  4) Expanding radial ground Base-Surge dust skirt
///  5) Twin translucent white Wilson Condensation Skirts encircling the upper stem
///  6) Supersonic Mach-stem voxel shockwave ring + lightweight pure-voxel fallout/ember cubes
/// </summary>
public partial class NukeMushroomCloudNode : Node3D
{
    private enum VoxelRole : byte
    {
        FlashCore,
        CapCrown,
        CapRim,
        Stem,
        BaseSurge,
        WilsonRing,
        ShockRing
    }

    private struct CloudVoxelSlot
    {
        public VoxelRole Role;
        public float AngleRad;
        public float RingFrac;
        public float HeightBias;
        public float SizeScale;
        public float Phase;
    }

    private static Shader? _voxelFxShader;
    private static BoxMesh? _sharedCubeMesh;

    public float AgeSec { get; private set; }
    public float BornSimTime { get; private set; }
    public bool IsFinished => AgeSec >= NukeMath.CloudLifetimeSec;

    private readonly List<CloudVoxelSlot> _slots = new(420);
    private MultiMeshInstance3D _cloudMmi = null!;
    private MultiMesh _cloudMm = null!;
    private float[] _mmBuf = Array.Empty<float>();

    private CpuParticles3D _voxelSparks = null!;
    private CpuParticles3D _voxelFallout = null!;
    private MeshInstance3D _groundScorch = null!;

    private const int FloatsPerInstance = 20;
    private const float CloudGridStep = 0.50f;

    public void Initialize(Vector3 groundZero, float bornSimTime)
    {
        Name = "NukeMushroomCloud";
        BornSimTime = bornSimTime;
        AgeSec = 0f;
        Position = groundZero;

        EnsureSharedAssets();
        BuildSlots();
        BuildCloudMultiMesh();
        BuildVoxelParticles();
        BuildGroundScorch();

        UpdateCloudGeometry(0.016f);
    }

    private static void EnsureSharedAssets()
    {
        _voxelFxShader ??= GD.Load<Shader>("res://assets/shaders/voxel_fx_cube.gdshader");
        _sharedCubeMesh ??= new BoxMesh { Size = Vector3.One };
    }

    private void BuildSlots()
    {
        _slots.Clear();
        var rng = new Random(19450716);

        // 1. Thermal flash core (18 intense glowing voxel cubes)
        for (int i = 0; i < 18; i++)
        {
            _slots.Add(new CloudVoxelSlot
            {
                Role = VoxelRole.FlashCore,
                AngleRad = (float)(rng.NextDouble() * MathF.Tau),
                RingFrac = (float)rng.NextDouble(),
                HeightBias = (float)(rng.NextDouble() * 1.4 - 0.3),
                SizeScale = 0.9f + (float)rng.NextDouble() * 0.8f,
                Phase = (float)(rng.NextDouble() * MathF.Tau)
            });
        }

        // 2. Mushroom Cap Crown (72 cubes forming the dense billowing dome)
        for (int i = 0; i < 72; i++)
        {
            float ring = MathF.Sqrt((i + 0.5f) / 72f);
            float ang = i * 2.399963f; // golden angle spiral
            _slots.Add(new CloudVoxelSlot
            {
                Role = VoxelRole.CapCrown,
                AngleRad = ang,
                RingFrac = ring * 0.85f,
                HeightBias = (1.0f - ring * ring) * 0.52f + (float)(rng.NextDouble() * 0.16 - 0.08),
                SizeScale = 0.88f + (float)rng.NextDouble() * 0.48f,
                Phase = (float)(rng.NextDouble() * MathF.Tau)
            });
        }

        // 3. Mushroom Cap Outer Toroidal Roll Rim (84 cubes for the iconic rolling overhang)
        for (int i = 0; i < 84; i++)
        {
            float ang = (i / 84f) * MathF.Tau + (float)(rng.NextDouble() * 0.12);
            float roll = (i % 3) / 2.0f;
            _slots.Add(new CloudVoxelSlot
            {
                Role = VoxelRole.CapRim,
                AngleRad = ang,
                RingFrac = 0.72f + roll * 0.34f + (float)(rng.NextDouble() * 0.10 - 0.05),
                HeightBias = -0.24f + roll * 0.38f + (float)(rng.NextDouble() * 0.14 - 0.07),
                SizeScale = 0.82f + (float)rng.NextDouble() * 0.52f,
                Phase = (float)(rng.NextDouble() * MathF.Tau)
            });
        }

        // 4. Hourglass Fire & Dust Stem (84 cubes rising continuously from crater to cap)
        for (int i = 0; i < 84; i++)
        {
            float h = (i + 0.5f) / 84f;
            _slots.Add(new CloudVoxelSlot
            {
                Role = VoxelRole.Stem,
                AngleRad = i * 2.399963f,
                RingFrac = h,
                HeightBias = (float)(rng.NextDouble() * 0.35 - 0.15),
                SizeScale = 0.80f + (float)rng.NextDouble() * 0.46f,
                Phase = (float)(rng.NextDouble() * MathF.Tau)
            });
        }

        // 5. Ground Base-Surge Dust Skirt (68 cubes racing outward across the ground)
        for (int i = 0; i < 68; i++)
        {
            _slots.Add(new CloudVoxelSlot
            {
                Role = VoxelRole.BaseSurge,
                AngleRad = (i / 68f) * MathF.Tau + (float)(rng.NextDouble() * 0.10),
                RingFrac = 0.52f + (float)rng.NextDouble() * 0.48f,
                HeightBias = (float)rng.NextDouble() * 0.9f,
                SizeScale = 0.85f + (float)rng.NextDouble() * 0.55f,
                Phase = (float)(rng.NextDouble() * MathF.Tau)
            });
        }

        // 6. Twin Wilson Condensation Skirts (40 crisp translucent white ring voxels)
        for (int i = 0; i < 40; i++)
        {
            int band = i < 22 ? 0 : 1;
            int countInBand = band == 0 ? 22 : 18;
            int idx = band == 0 ? i : i - 22;
            _slots.Add(new CloudVoxelSlot
            {
                Role = VoxelRole.WilsonRing,
                AngleRad = (idx / (float)countInBand) * MathF.Tau,
                RingFrac = band == 0 ? 0.54f : 0.72f, // height fraction along capAlt
                HeightBias = band == 0 ? 0.78f : 0.62f, // radius multiplier
                SizeScale = band == 0 ? 1.0f : 0.82f,
                Phase = (float)(rng.NextDouble() * MathF.Tau)
            });
        }

        // 7. Expanding Supersonic Shockwave Rim (32 bright translucent voxel cubes)
        for (int i = 0; i < 32; i++)
        {
            _slots.Add(new CloudVoxelSlot
            {
                Role = VoxelRole.ShockRing,
                AngleRad = (i / 32f) * MathF.Tau,
                RingFrac = 1.0f,
                HeightBias = (i & 1) == 0 ? 0.65f : 1.45f,
                SizeScale = 1.0f,
                Phase = i * 0.2f
            });
        }
    }

    private void BuildCloudMultiMesh()
    {
        var mat = new ShaderMaterial { Shader = _voxelFxShader };
        mat.SetShaderParameter("u_bloom_boost", 1.25f);

        _cloudMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = true,
            InstanceCount = _slots.Count,
            VisibleInstanceCount = _slots.Count,
            Mesh = _sharedCubeMesh
        };
        _mmBuf = new float[_slots.Count * FloatsPerInstance];

        _cloudMmi = new MultiMeshInstance3D
        {
            Name = "VoxelMushroomCloudMultiMesh",
            Multimesh = _cloudMm,
            MaterialOverride = mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-36f, -2f, -36f), new Vector3(72f, 44f, 72f))
        };
        AddChild(_cloudMmi);
    }

    private void BuildVoxelParticles()
    {
        var sparkMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.72f, 0.22f),
            EmissionEnergyMultiplier = 3.2f
        };
        _voxelSparks = new CpuParticles3D
        {
            Name = "NuclearVoxelSparks",
            Amount = 96,
            Lifetime = 2.6f,
            OneShot = false,
            Explosiveness = 0.55f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.24f, 0.24f, 0.24f), Material = sparkMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(3.2f, 1.4f, 3.2f),
            Direction = new Vector3(0f, 0.75f, 0f),
            Spread = 125f,
            Gravity = new Vector3(0f, -5.5f, 0f),
            InitialVelocityMin = 6.0f,
            InitialVelocityMax = 15.0f,
            Position = new Vector3(0f, 1.6f, 0f)
        };
        AddChild(_voxelSparks);

        var fallMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };
        _voxelFallout = new CpuParticles3D
        {
            Name = "NuclearVoxelFallout",
            Amount = 80,
            Lifetime = 5.5f,
            OneShot = false,
            Explosiveness = 0.08f,
            Emitting = false,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.18f, 0.18f, 0.18f), Material = fallMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(18.0f, 2.5f, 18.0f),
            Direction = new Vector3(0.25f, -0.9f, 0.15f),
            Spread = 35f,
            Gravity = new Vector3(0.25f, -0.75f, 0.15f),
            InitialVelocityMin = 0.5f,
            InitialVelocityMax = 1.6f,
            Color = new Color(0.84f, 0.80f, 0.74f, 0.52f),
            Position = new Vector3(0f, 12.5f, 0f)
        };
        AddChild(_voxelFallout);
    }

    private void BuildGroundScorch()
    {
        var scorchMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.06f, 0.05f, 0.05f, 0.62f),
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        // Pure flat voxel scorch slab on the ground (no circular plane disk)
        _groundScorch = new MeshInstance3D
        {
            Name = "GroundZeroVoxelScorch",
            Mesh = new BoxMesh { Size = new Vector3(1.0f, 0.04f, 1.0f) },
            MaterialOverride = scorchMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Position = new Vector3(0f, 0.03f, 0f),
            Scale = new Vector3(14.0f, 1.0f, 14.0f)
        };
        AddChild(_groundScorch);
    }

    public void StepCloud(float dt)
    {
        AgeSec += dt;
        UpdateCloudGeometry(dt);
    }

    private void UpdateCloudGeometry(float dt)
    {
        float age = AgeSec;
        float capAlt = NukeMath.EvaluateCapAltitude(age);
        float capR = NukeMath.EvaluateCapRadius(age);
        float stemR = NukeMath.EvaluateStemRadius(age);
        float surgeR = NukeMath.EvaluateBaseSurgeRadius(age);
        float incand = NukeMath.EvaluateIncandescence(age);

        float masterFade = age < 12.5f ? 1.0f : Math.Clamp(1.0f - (age - 12.5f) / (NukeMath.CloudLifetimeSec - 12.5f), 0f, 1f);
        float capHeightThick = capR * 0.56f;
        float stemTopY = MathF.Max(1.8f, capAlt - capHeightThick * 0.30f);

        float flashU = Math.Clamp(age / 0.55f, 0f, 1f);
        float shockU = Math.Clamp(age / NukeMath.ShockwaveSweepDurationSec, 0f, 1f);
        float shockR = shockU < 1.0f ? NukeMath.EvaluateShockwaveRadius(age) : 0f;
        float wilsonOp = Math.Clamp((age - 0.55f) / 0.65f, 0f, 1f) * Math.Clamp(1.0f - (age - 7.5f) / 5.0f, 0f, 1f) * 0.62f;
        float surgeFade = Math.Clamp((age - 0.10f) / 0.35f, 0f, 1f) * Math.Clamp(1.0f - (age - 5.0f) / 7.5f, 0f, 1f);

        int written = 0;

        for (int i = 0; i < _slots.Count; i++)
        {
            CloudVoxelSlot s = _slots[i];
            Vector3 pos;
            float size;
            Color col;
            float bloom;

            switch (s.Role)
            {
                case VoxelRole.FlashCore:
                {
                    if (flashU >= 1.0f) continue;
                    float inv = 1.0f - flashU;
                    float rad = Mathf.Lerp(1.6f, 6.2f, 1.0f - inv * inv) * s.RingFrac;
                    pos = new Vector3(
                        MathF.Cos(s.AngleRad) * rad,
                        Mathf.Lerp(1.6f, 4.6f, flashU) + s.HeightBias * 2.0f,
                        MathF.Sin(s.AngleRad) * rad);
                    size = Mathf.Lerp(1.4f, 3.0f, flashU) * s.SizeScale;
                    col = new Color(1.0f, 0.96f, 0.84f, 0.86f * inv * inv);
                    bloom = 4.2f * inv;
                    break;
                }

                case VoxelRole.CapCrown:
                case VoxelRole.CapRim:
                {
                    float swirl = s.AngleRad + age * (s.Role == VoxelRole.CapRim ? 0.11f : 0.06f);
                    float boil = MathF.Sin(age * 2.1f + s.Phase) * 0.28f;
                    float r = capR * s.RingFrac;
                    pos = new Vector3(
                        MathF.Cos(swirl) * r,
                        capAlt + capHeightThick * s.HeightBias + boil,
                        MathF.Sin(swirl) * r);
                    size = MathF.Max(0.9f, capR * (s.Role == VoxelRole.CapCrown ? 0.30f : 0.27f) * s.SizeScale);

                    // Hot underside & early fireball glow fading into classic cream/ash cumulus mushroom cloud!
                    float heat = Math.Clamp(incand * (s.HeightBias < 0.08f ? 1.25f : 0.72f), 0f, 1f);
                    Color coolSmoke = s.HeightBias > 0.18f
                        ? new Color(0.90f, 0.85f, 0.78f, 0.78f)
                        : new Color(0.32f, 0.28f, 0.26f, 0.80f);
                    Color hotFire = new Color(1.0f, 0.46f + 0.34f * heat, 0.14f, 0.86f);
                    col = coolSmoke.Lerp(hotFire, heat);
                    col.A *= masterFade;
                    bloom = heat * 2.6f;
                    break;
                }

                case VoxelRole.Stem:
                {
                    if (age < 0.08f) continue;
                    // Continuous rising conveyor feel along stem height!
                    float h = (s.RingFrac + age * 0.11f) % 1.0f;
                    float y = Mathf.Lerp(0.6f, stemTopY, h);
                    float waist = 1.0f + 0.56f * MathF.Pow(1.0f - h, 2.2f) + 0.36f * MathF.Pow(h, 2.8f);
                    float colR = stemR * waist * 0.62f;
                    float ang = s.AngleRad + age * 0.32f;
                    pos = new Vector3(MathF.Cos(ang) * colR, y + s.HeightBias, MathF.Sin(ang) * colR);
                    size = MathF.Max(0.75f, stemR * 0.78f * s.SizeScale);

                    float heat = Math.Clamp(incand * (0.35f + 0.65f * h), 0f, 1f);
                    Color stemAsh = new Color(0.36f, 0.31f, 0.28f, 0.78f);
                    Color stemFire = new Color(1.0f, 0.42f, 0.12f, 0.84f);
                    col = stemAsh.Lerp(stemFire, heat);
                    col.A *= Math.Clamp((age - 0.08f) / 0.32f, 0f, 1f) * masterFade;
                    bloom = heat * 2.2f;
                    break;
                }

                case VoxelRole.BaseSurge:
                {
                    if (surgeFade <= 0.01f) continue;
                    float r = surgeR * s.RingFrac * 0.74f;
                    pos = new Vector3(
                        MathF.Cos(s.AngleRad) * r,
                        0.6f + s.HeightBias * (0.9f + surgeR * 0.06f),
                        MathF.Sin(s.AngleRad) * r);
                    size = (1.1f + surgeR * 0.10f) * s.SizeScale;
                    float heat = incand * 0.24f;
                    col = new Color(0.58f, 0.51f, 0.44f, 0.68f * surgeFade).Lerp(new Color(1.0f, 0.52f, 0.18f, 0.72f * surgeFade), heat);
                    bloom = heat * 1.4f;
                    break;
                }

                case VoxelRole.WilsonRing:
                {
                    if (wilsonOp <= 0.01f) continue;
                    float ringY = capAlt * s.RingFrac;
                    float ringR = MathF.Max(stemR * 2.0f, capR * s.HeightBias * 1.12f);
                    float ang = s.AngleRad + age * 0.06f;
                    pos = new Vector3(MathF.Cos(ang) * ringR, ringY, MathF.Sin(ang) * ringR);
                    size = MathF.Max(0.75f, ringR * 0.19f * s.SizeScale);
                    col = new Color(0.94f, 0.96f, 1.0f, wilsonOp);
                    bloom = 0.65f;
                    break;
                }

                case VoxelRole.ShockRing:
                {
                    if (shockU >= 1.0f) continue;
                    float fade = MathF.Pow(1.0f - shockU, 1.3f);
                    pos = new Vector3(
                        MathF.Cos(s.AngleRad) * shockR,
                        s.HeightBias + shockU * 2.2f,
                        MathF.Sin(s.AngleRad) * shockR);
                    size = 0.85f + shockR * 0.07f;
                    col = new Color(0.92f, 0.97f, 1.0f, 0.48f * fade);
                    bloom = 1.6f * fade;
                    break;
                }

                default:
                    continue;
            }

            if (col.A <= 0.01f) continue;

            // Snap every mushroom cloud cube cleanly to the discrete 0.50m voxel pixel grid!
            float gx = MathF.Round(pos.X / CloudGridStep) * CloudGridStep;
            float gy = MathF.Max(CloudGridStep * 0.5f, MathF.Round(pos.Y / CloudGridStep) * CloudGridStep);
            float gz = MathF.Round(pos.Z / CloudGridStep) * CloudGridStep;
            float snappedSize = MathF.Max(CloudGridStep, MathF.Round(size / CloudGridStep) * CloudGridStep);

            int b = written * FloatsPerInstance;
            _mmBuf[b + 0] = snappedSize; _mmBuf[b + 1] = 0f;          _mmBuf[b + 2] = 0f;          _mmBuf[b + 3] = gx;
            _mmBuf[b + 4] = 0f;          _mmBuf[b + 5] = snappedSize; _mmBuf[b + 6] = 0f;          _mmBuf[b + 7] = gy;
            _mmBuf[b + 8] = 0f;          _mmBuf[b + 9] = 0f;          _mmBuf[b + 10] = snappedSize; _mmBuf[b + 11] = gz;
            _mmBuf[b + 12] = col.R;
            _mmBuf[b + 13] = col.G;
            _mmBuf[b + 14] = col.B;
            _mmBuf[b + 15] = col.A;
            _mmBuf[b + 16] = bloom;
            _mmBuf[b + 17] = 0f;
            _mmBuf[b + 18] = 0f;
            _mmBuf[b + 19] = 0f;
            written++;
        }

        _cloudMm.VisibleInstanceCount = written;
        _cloudMmi.Visible = written > 0;
        if (written > 0)
            _cloudMm.Buffer = _mmBuf;

        _voxelSparks.Emitting = age < 2.2f;
        _voxelFallout.Emitting = age >= 1.5f && age < 13.5f;
    }
}
