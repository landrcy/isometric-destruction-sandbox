using System;
using System.Collections.Generic;
using DestructionSandbox.Tools;
using Godot;

namespace DestructionSandbox.VFX;

/// <summary>
/// Photorealistic 6-layer boiling volumetric nuclear mushroom cloud:
///  1) Blinding Gaussian pure-white double thermal flash + 110-energy world flash light
///  2) 22-lobe boiling toroidal cauliflower Mushroom Cap (3D FBM vertex+fragment pyroclastic shader)
///  3) 14-lobe towering central Dust &amp; Fire Stem sucking ground ash upward into the cap
///  4) 18-lobe expanding radial Base-Surge pulverized dust skirt racing across the plaza
///  5) 2 iconic thin white Wilson Condensation Skirts encircling the upper stem
///  6) Supersonic Mach-stem Shockwave shell + swirling rising embers &amp; fallout ash particles
/// </summary>
public partial class NukeMushroomCloudNode : Node3D
{
    private const string GaussianFlashShaderCode = @"
shader_type spatial;
render_mode unshaded, blend_add, depth_draw_never, cull_back;

uniform vec3 flash_color : source_color = vec3(1.0, 0.96, 0.86);
uniform float intensity = 26.0;
uniform float falloff_power = 3.6;

void fragment() {
    float ndv = clamp(dot(normalize(NORMAL), normalize(VIEW)), 0.0, 1.0);
    float g = pow(ndv, falloff_power) * smoothstep(0.06, 0.44, ndv);
    ALBEDO = flash_color * (intensity * g);
    ALPHA = clamp(g, 0.0, 1.0);
}
";

    private const string CondensationRingShaderCode = @"
shader_type spatial;
render_mode unshaded, blend_mix, depth_draw_never, cull_disabled;

uniform float opacity = 0.45;
uniform float time_sec = 0.0;
uniform float inner_hole = 0.28;

float hash21(vec2 p) {
    p = fract(p * vec2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
}

float n2(vec2 x) {
    vec2 i = floor(x);
    vec2 f = fract(x);
    f = f * f * (3.0 - 2.0 * f);
    return mix(
        mix(hash21(i), hash21(i + vec2(1.0, 0.0)), f.x),
        mix(hash21(i + vec2(0.0, 1.0)), hash21(i + vec2(1.0, 1.0)), f.x),
        f.y);
}

void fragment() {
    vec2 uv = UV * 2.0 - 1.0;
    float r = length(uv);
    float ang = atan(uv.y, uv.x);
    float wisp = n2(vec2(ang * 3.0 + time_sec * 0.35, r * 6.0 - time_sec * 0.5)) * 0.65
               + n2(vec2(ang * 7.0 - time_sec * 0.5, r * 12.0)) * 0.35;
    float ring = smoothstep(inner_hole, inner_hole + 0.22, r) * (1.0 - smoothstep(0.58, 0.98, r));
    float alpha = ring * (0.55 + 0.55 * wisp) * opacity;
    ALBEDO = vec3(0.95, 0.97, 1.0);
    ALPHA = clamp(alpha, 0.0, 0.85);
}
";

    private const string ShockwaveShellShaderCode = @"
shader_type spatial;
render_mode unshaded, blend_mix, depth_draw_never, cull_disabled;

uniform float opacity = 0.35;
uniform vec3 wave_color : source_color = vec3(0.92, 0.96, 1.0);

void fragment() {
    float ndv = abs(dot(normalize(NORMAL), normalize(VIEW)));
    // Crisp grazing-edge Mach-stem shell rim (bright at rim, almost clear at center)
    float rim = pow(clamp(1.0 - ndv, 0.0, 1.0), 2.4);
    ALBEDO = wave_color * (1.1 + rim * 1.4);
    ALPHA = clamp((0.12 + rim * 0.88) * opacity, 0.0, 0.72);
}
";

    private sealed class CloudLobe
    {
        public MeshInstance3D Mesh = null!;
        public ShaderMaterial Mat = null!;
        public float AngleRad;
        public float RingFrac;    // Radial or height normalized placement
        public float HeightBias;
        public float BaseScale;
        public float Seed;
    }

    private static Shader? _sharedCloudShader;
    private static Shader? _sharedFlashShader;
    private static Shader? _sharedRingShader;
    private static Shader? _sharedShockShader;
    private static SphereMesh? _sharedHiResSphere;
    private static SphereMesh? _sharedMedSphere;
    private static PlaneMesh? _sharedDiskMesh;

    public float AgeSec { get; private set; }
    public float BornSimTime { get; private set; }
    public bool IsFinished => AgeSec >= NukeMath.CloudLifetimeSec;

    private readonly List<CloudLobe> _capLobes = new(24);
    private readonly List<CloudLobe> _stemLobes = new(16);
    private readonly List<CloudLobe> _baseSurgeLobes = new(20);
    private readonly List<(MeshInstance3D Mesh, ShaderMaterial Mat, float HeightFrac, float RadiusMult)> _wilsonRings = new(2);

    private MeshInstance3D _flashCore = null!;
    private ShaderMaterial _flashCoreMat = null!;
    private MeshInstance3D _shockShell = null!;
    private ShaderMaterial _shockShellMat = null!;
    private OmniLight3D _flashLight = null!;
    private OmniLight3D _capFireLight = null!;
    private CpuParticles3D _blazingSparks = null!;
    private CpuParticles3D _risingEmbers = null!;
    private CpuParticles3D _groundBlastWindDust = null!;
    private CpuParticles3D _flyingRoofSplinters = null!;
    private CpuParticles3D _thermalAshPlumes = null!;
    private CpuParticles3D _decayMotes = null!;
    private CpuParticles3D _falloutSnow = null!;
    private MeshInstance3D _groundScorch = null!;
    private StandardMaterial3D _groundScorchMat = null!;

    public void Initialize(Vector3 groundZero, float bornSimTime)
    {
        Name = "NukeMushroomCloud";
        BornSimTime = bornSimTime;
        AgeSec = 0f;
        Position = groundZero;

        EnsureSharedAssets();
        BuildFlashAndLights();
        BuildMushroomCap();
        BuildMushroomStem();
        BuildBaseSurge();
        BuildWilsonCondensationSkirts();
        BuildShockwaveShell();
        BuildFalloutAndEmberParticles();
        BuildGroundScorch();

        UpdateCloudGeometry(0.016f);
    }

    private static void EnsureSharedAssets()
    {
        _sharedCloudShader ??= GD.Load<Shader>("res://assets/shaders/nuke_mushroom_cloud.gdshader");
        _sharedFlashShader ??= new Shader { Code = GaussianFlashShaderCode };
        _sharedRingShader ??= new Shader { Code = CondensationRingShaderCode };
        _sharedShockShader ??= new Shader { Code = ShockwaveShellShaderCode };
        _sharedHiResSphere ??= new SphereMesh { Radius = 1.0f, Height = 2.0f, RadialSegments = 22, Rings = 14 };
        _sharedMedSphere ??= new SphereMesh { Radius = 1.0f, Height = 2.0f, RadialSegments = 16, Rings = 10 };
        _sharedDiskMesh ??= new PlaneMesh { Size = new Vector2(2.0f, 2.0f) };
    }

    private ShaderMaterial CreateCloudMat(
        float seed,
        float displaceAmp,
        float noiseScale,
        float scrollSpeed,
        Vector3 flowDir,
        Color litCol,
        Color shadowCol,
        float undersideBias)
    {
        var mat = new ShaderMaterial { Shader = _sharedCloudShader };
        mat.SetShaderParameter("seed_offset", seed);
        mat.SetShaderParameter("displace_amp", displaceAmp);
        mat.SetShaderParameter("noise_scale", noiseScale);
        mat.SetShaderParameter("scroll_speed", scrollSpeed);
        mat.SetShaderParameter("flow_dir", flowDir);
        mat.SetShaderParameter("smoke_lit_color", litCol);
        mat.SetShaderParameter("smoke_shadow_color", shadowCol);
        mat.SetShaderParameter("underside_glow_bias", undersideBias);
        mat.SetShaderParameter("incandescence", 1.0f);
        mat.SetShaderParameter("opacity", 0.96f);
        return mat;
    }

    private void BuildFlashAndLights()
    {
        _flashCoreMat = new ShaderMaterial { Shader = _sharedFlashShader };
        _flashCoreMat.SetShaderParameter("flash_color", new Vector3(1.0f, 0.97f, 0.88f));
        _flashCoreMat.SetShaderParameter("intensity", 28.0f);
        _flashCoreMat.SetShaderParameter("falloff_power", 3.5f);

        _flashCore = new MeshInstance3D
        {
            Name = "NuclearThermalFlash",
            Mesh = _sharedHiResSphere,
            MaterialOverride = _flashCoreMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Position = new Vector3(0f, 1.8f, 0f),
            Scale = Vector3.One * 5.0f
        };
        AddChild(_flashCore);

        _flashLight = new OmniLight3D
        {
            Name = "NuclearFlashLight",
            LightColor = new Color(1.0f, 0.95f, 0.82f),
            OmniRange = 75.0f,
            OmniAttenuation = 0.72f,
            LightEnergy = 115.0f,
            ShadowEnabled = false,
            Position = new Vector3(0f, 4.0f, 0f)
        };
        AddChild(_flashLight);

        _capFireLight = new OmniLight3D
        {
            Name = "MushroomCapFireLight",
            LightColor = new Color(1.0f, 0.56f, 0.16f),
            OmniRange = 46.0f,
            OmniAttenuation = 0.95f,
            LightEnergy = 18.0f,
            ShadowEnabled = false,
            Position = new Vector3(0f, 6.0f, 0f)
        };
        AddChild(_capFireLight);
    }

    private void BuildMushroomCap()
    {
        var rng = new Random(19450716);
        Color capLit = new(0.95f, 0.90f, 0.83f);      // Sunlit warm cream-ivory cumulus
        Color capShadow = new(0.17f, 0.14f, 0.13f);   // Deep volcanic ash fold

        // 1. 5 Upper Crown Lobes (rounded billowing cauliflower dome top!)
        for (int i = 0; i < 5; i++)
        {
            float ang = i * (Mathf.Tau / 5.0f) + 0.25f;
            float seed = (float)(rng.NextDouble() * 40.0);
            var mat = CreateCloudMat(
                seed, displaceAmp: 0.34f, noiseScale: 2.0f, scrollSpeed: 0.65f,
                flowDir: new Vector3(MathF.Cos(ang) * 0.45f, 0.90f, MathF.Sin(ang) * 0.45f),
                capLit, capShadow, undersideBias: 0.30f);

            var mesh = new MeshInstance3D
            {
                Name = $"CapCrown_{i}",
                Mesh = _sharedHiResSphere,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            AddChild(mesh);
            _capLobes.Add(new CloudLobe
            {
                Mesh = mesh,
                Mat = mat,
                AngleRad = ang,
                RingFrac = i == 0 ? 0.0f : 0.38f,
                HeightBias = i == 0 ? 0.44f : 0.30f,
                BaseScale = i == 0 ? 0.56f : 0.46f,
                Seed = seed
            });
        }

        // 2. 12 Outer Toroidal Rim Lobes (classic rolling mushroom anvil overhang!)
        for (int i = 0; i < 12; i++)
        {
            float ang = i * (Mathf.Tau / 12.0f) + (float)(rng.NextDouble() * 0.16);
            float seed = (float)(rng.NextDouble() * 50.0 + 10.0);
            // Toroidal convection rolls outward and downward around the rim
            Vector3 flow = new Vector3(MathF.Cos(ang) * 0.72f, -0.58f, MathF.Sin(ang) * 0.72f).Normalized();
            var mat = CreateCloudMat(
                seed, displaceAmp: 0.38f, noiseScale: 2.2f, scrollSpeed: 0.88f,
                flowDir: flow,
                capLit, capShadow, undersideBias: 0.65f);

            var mesh = new MeshInstance3D
            {
                Name = $"CapRim_{i}",
                Mesh = _sharedHiResSphere,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            AddChild(mesh);
            _capLobes.Add(new CloudLobe
            {
                Mesh = mesh,
                Mat = mat,
                AngleRad = ang,
                RingFrac = 0.78f + (float)(rng.NextDouble() * 0.14),
                HeightBias = -0.05f + (float)(rng.NextDouble() * 0.16 - 0.08),
                BaseScale = 0.38f + (float)(rng.NextDouble() * 0.10),
                Seed = seed
            });
        }

        // 3. 5 Glowing Underside Collar Lobes (hot fiery underbelly feeding from the stem)
        for (int i = 0; i < 5; i++)
        {
            float ang = i * (Mathf.Tau / 5.0f) + 0.62f;
            float seed = (float)(rng.NextDouble() * 50.0 + 60.0);
            Vector3 flow = new Vector3(MathF.Cos(ang) * 0.60f, 0.75f, MathF.Sin(ang) * 0.60f).Normalized();
            var mat = CreateCloudMat(
                seed, displaceAmp: 0.34f, noiseScale: 2.3f, scrollSpeed: 0.95f,
                flowDir: flow,
                new Color(0.72f, 0.64f, 0.58f), new Color(0.14f, 0.11f, 0.10f), undersideBias: 0.95f);

            var mesh = new MeshInstance3D
            {
                Name = $"CapUnder_{i}",
                Mesh = _sharedMedSphere,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            AddChild(mesh);
            _capLobes.Add(new CloudLobe
            {
                Mesh = mesh,
                Mat = mat,
                AngleRad = ang,
                RingFrac = 0.44f,
                HeightBias = -0.26f,
                BaseScale = 0.36f,
                Seed = seed
            });
        }
    }

    private void BuildMushroomStem()
    {
        var rng = new Random(19521101);
        Color stemLit = new(0.68f, 0.61f, 0.55f);    // Dust-laden warm ash column
        Color stemShadow = new(0.13f, 0.11f, 0.10f); // Dark charred dust interior

        // 14 stacked swirling dust & fire stem lobes rising from crater floor into cap underside
        for (int i = 0; i < 14; i++)
        {
            float hFrac = i / 13.0f;
            float ang = i * 2.39996f; // Golden-angle spiral for organic non-repeating stack
            float seed = (float)(rng.NextDouble() * 60.0 + 100.0);
            var mat = CreateCloudMat(
                seed, displaceAmp: 0.36f, noiseScale: 2.35f, scrollSpeed: 1.25f,
                flowDir: Vector3.Up, // Sucks ground dust & embers straight UP into the cap!
                stemLit, stemShadow, undersideBias: 0.25f);

            var mesh = new MeshInstance3D
            {
                Name = $"StemLobe_{i}",
                Mesh = _sharedMedSphere,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            AddChild(mesh);
            _stemLobes.Add(new CloudLobe
            {
                Mesh = mesh,
                Mat = mat,
                AngleRad = ang,
                RingFrac = hFrac,
                HeightBias = (float)(rng.NextDouble() * 0.22 - 0.11),
                BaseScale = 0.85f + (float)(rng.NextDouble() * 0.35),
                Seed = seed
            });
        }
    }

    private void BuildBaseSurge()
    {
        var rng = new Random(19540301);
        Color dustLit = new(0.76f, 0.69f, 0.60f);    // Pulverized concrete/brick/earth dust
        Color dustShadow = new(0.24f, 0.21f, 0.19f);

        // 18 radial ground dust-surge clouds roaring outward across the concrete arena
        for (int i = 0; i < 18; i++)
        {
            float ang = i * (Mathf.Tau / 18.0f) + (float)(rng.NextDouble() * 0.12);
            float seed = (float)(rng.NextDouble() * 60.0 + 200.0);
            Vector3 outDir = new Vector3(MathF.Cos(ang), 0.18f, MathF.Sin(ang)).Normalized();
            var mat = CreateCloudMat(
                seed, displaceAmp: 0.40f, noiseScale: 2.4f, scrollSpeed: 1.05f,
                flowDir: outDir,
                dustLit, dustShadow, undersideBias: 0.15f);

            var mesh = new MeshInstance3D
            {
                Name = $"BaseSurge_{i}",
                Mesh = _sharedMedSphere,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            AddChild(mesh);
            _baseSurgeLobes.Add(new CloudLobe
            {
                Mesh = mesh,
                Mat = mat,
                AngleRad = ang,
                RingFrac = 0.82f + (float)(rng.NextDouble() * 0.32),
                HeightBias = 0.45f + (float)(rng.NextDouble() * 0.45),
                BaseScale = 0.78f + (float)(rng.NextDouble() * 0.42),
                Seed = seed
            });
        }
    }

    private void BuildWilsonCondensationSkirts()
    {
        // Two iconic razor-thin white atmospheric Wilson condensation collars encircling the upper stem!
        (float HeightFrac, float RadiusMult, float TiltDeg)[] specs =
        [
            (0.62f, 0.76f, 2.2f),
            (0.76f, 0.94f, -1.8f)
        ];

        for (int i = 0; i < specs.Length; i++)
        {
            var mat = new ShaderMaterial { Shader = _sharedRingShader };
            mat.SetShaderParameter("opacity", 0.0f);
            mat.SetShaderParameter("inner_hole", 0.26f);

            var disk = new MeshInstance3D
            {
                Name = $"WilsonSkirt_{i}",
                Mesh = _sharedDiskMesh,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                RotationDegrees = new Vector3(specs[i].TiltDeg, i * 47f, -specs[i].TiltDeg * 0.6f)
            };
            AddChild(disk);
            _wilsonRings.Add((disk, mat, specs[i].HeightFrac, specs[i].RadiusMult));
        }
    }

    private void BuildShockwaveShell()
    {
        _shockShellMat = new ShaderMaterial { Shader = _sharedShockShader };
        _shockShellMat.SetShaderParameter("opacity", 0.42f);

        _shockShell = new MeshInstance3D
        {
            Name = "NuclearMachShockwaveShell",
            Mesh = _sharedHiResSphere,
            MaterialOverride = _shockShellMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Position = new Vector3(0f, 0.25f, 0f),
            Scale = new Vector3(2.5f, 1.4f, 2.5f)
        };
        AddChild(_shockShell);
    }

    private void BuildFalloutAndEmberParticles()
    {
        // TYPE 1: Blazing Incandescent Fireball Sparks (220 particles) — violent radial burst of white-gold sparks
        var sparkMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.84f, 0.42f),
            EmissionEnergyMultiplier = 6.2f
        };
        var sparkGrad = new Gradient();
        sparkGrad.SetOffset(0, 0.0f);
        sparkGrad.SetColor(0, new Color(1.0f, 0.98f, 0.84f, 1.0f));
        sparkGrad.SetOffset(1, 0.55f);
        sparkGrad.SetColor(1, new Color(1.0f, 0.54f, 0.12f, 0.92f));
        sparkGrad.AddPoint(1.0f, new Color(0.45f, 0.12f, 0.02f, 0.0f));

        _blazingSparks = new CpuParticles3D
        {
            Name = "NuclearBlazingSparks",
            Amount = 220,
            Lifetime = 1.65f,
            OneShot = false,
            Explosiveness = 0.72f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.08f, 0.08f, 0.34f), Material = sparkMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Sphere,
            EmissionSphereRadius = 2.6f,
            Direction = Vector3.Up,
            Spread = 88f,
            Gravity = new Vector3(0f, -9.8f, 0f),
            InitialVelocityMin = 8.5f,
            InitialVelocityMax = 19.5f,
            RadialAccelMin = 24f,
            RadialAccelMax = 46f,
            ScaleAmountMin = 0.55f,
            ScaleAmountMax = 1.45f,
            ColorRamp = sparkGrad,
            Position = new Vector3(0f, 1.6f, 0f)
        };
        AddChild(_blazingSparks);

        // TYPE 2: Swirling Rising Stem Embers (240 particles) — glowing cinders sucked up the stem into the cap
        var emberMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.60f, 0.14f),
            EmissionEnergyMultiplier = 4.6f
        };
        var emberGrad = new Gradient();
        emberGrad.SetOffset(0, 0.0f);
        emberGrad.SetColor(0, new Color(1.0f, 0.94f, 0.62f, 1.0f));
        emberGrad.SetOffset(1, 0.60f);
        emberGrad.SetColor(1, new Color(1.0f, 0.36f, 0.06f, 0.85f));
        emberGrad.AddPoint(1.0f, new Color(0.22f, 0.16f, 0.14f, 0.0f));

        _risingEmbers = new CpuParticles3D
        {
            Name = "NuclearRisingEmbers",
            Amount = 240,
            Lifetime = 3.4f,
            OneShot = false,
            Explosiveness = 0.18f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.14f, 0.14f, 0.14f), Material = emberMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Sphere,
            EmissionSphereRadius = 3.8f,
            Direction = Vector3.Up,
            Spread = 34f,
            Gravity = new Vector3(0f, 2.2f, 0f),
            InitialVelocityMin = 4.8f,
            InitialVelocityMax = 11.2f,
            ScaleAmountMin = 0.6f,
            ScaleAmountMax = 1.65f,
            ColorRamp = emberGrad,
            Position = new Vector3(0f, 1.2f, 0f)
        };
        AddChild(_risingEmbers);

        // TYPE 3: Supersonic Ground Blast-Wind Dust Streaks (280 particles) — low tan/concrete dust racing radially outward
        var windDustMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };
        var windDustGrad = new Gradient();
        windDustGrad.SetOffset(0, 0.0f);
        windDustGrad.SetColor(0, new Color(0.76f, 0.69f, 0.59f, 0.58f));
        windDustGrad.SetOffset(1, 0.58f);
        windDustGrad.SetColor(1, new Color(0.62f, 0.56f, 0.49f, 0.34f));
        windDustGrad.AddPoint(1.0f, new Color(0.48f, 0.44f, 0.40f, 0.0f));

        _groundBlastWindDust = new CpuParticles3D
        {
            Name = "NuclearBlastWindDust",
            Amount = 280,
            Lifetime = 2.4f,
            OneShot = false,
            Explosiveness = 0.42f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.54f, 0.16f, 0.54f), Material = windDustMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(4.8f, 0.30f, 4.8f),
            Direction = new Vector3(1f, 0.10f, 0f),
            Spread = 180f,
            Flatness = 0.90f,
            Gravity = new Vector3(0f, 0.55f, 0f),
            InitialVelocityMin = 6.0f,
            InitialVelocityMax = 13.5f,
            RadialAccelMin = 18f,
            RadialAccelMax = 36f,
            DampingMin = 3.2f,
            DampingMax = 6.0f,
            ScaleAmountMin = 0.65f,
            ScaleAmountMax = 2.1f,
            ColorRamp = windDustGrad,
            Position = new Vector3(0f, 0.55f, 0f)
        };
        AddChild(_groundBlastWindDust);

        // TYPE 4: Flying Roof Shingles & Charred Wood Splinters (220 particles) — flat dark shingle/rafter wafers blown sideways
        var splinterMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };
        var splinterGrad = new Gradient();
        splinterGrad.SetOffset(0, 0.0f);
        splinterGrad.SetColor(0, new Color(0.38f, 0.27f, 0.21f, 0.96f));
        splinterGrad.SetOffset(1, 0.72f);
        splinterGrad.SetColor(1, new Color(0.22f, 0.18f, 0.16f, 0.85f));
        splinterGrad.AddPoint(1.0f, new Color(0.16f, 0.14f, 0.13f, 0.0f));

        _flyingRoofSplinters = new CpuParticles3D
        {
            Name = "NuclearFlyingRoofSplinters",
            Amount = 220,
            Lifetime = 2.8f,
            OneShot = false,
            Explosiveness = 0.52f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.32f, 0.05f, 0.19f), Material = splinterMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(6.5f, 1.4f, 6.5f),
            Direction = new Vector3(0f, 0.45f, 0f),
            Spread = 120f,
            Gravity = new Vector3(0f, -8.4f, 0f),
            InitialVelocityMin = 6.5f,
            InitialVelocityMax = 15.5f,
            RadialAccelMin = 20f,
            RadialAccelMax = 38f,
            AngularVelocityMin = -360f,
            AngularVelocityMax = 360f,
            ScaleAmountMin = 0.65f,
            ScaleAmountMax = 1.65f,
            ColorRamp = splinterGrad,
            Position = new Vector3(0f, 2.8f, 0f)
        };
        AddChild(_flyingRoofSplinters);

        // TYPE 5: Rising Thermal Ash Plumes (220 particles) — soft billowing grey/beige ash wisps curling up from scorched ruins
        var plumeMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };
        var plumeGrad = new Gradient();
        plumeGrad.SetOffset(0, 0.0f);
        plumeGrad.SetColor(0, new Color(0.62f, 0.57f, 0.52f, 0.36f));
        plumeGrad.SetOffset(1, 0.65f);
        plumeGrad.SetColor(1, new Color(0.42f, 0.39f, 0.37f, 0.22f));
        plumeGrad.AddPoint(1.0f, new Color(0.34f, 0.32f, 0.31f, 0.0f));

        _thermalAshPlumes = new CpuParticles3D
        {
            Name = "NuclearThermalAshPlumes",
            Amount = 220,
            Lifetime = 4.6f,
            OneShot = false,
            Explosiveness = 0.14f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new SphereMesh { Radius = 0.26f, Height = 0.52f, RadialSegments = 8, Rings = 5, Material = plumeMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(13.5f, 1.2f, 13.5f),
            Direction = new Vector3(0.18f, 1.0f, 0.12f),
            Spread = 32f,
            Gravity = new Vector3(0.25f, 0.45f, 0.15f),
            InitialVelocityMin = 1.1f,
            InitialVelocityMax = 2.9f,
            ScaleAmountMin = 0.7f,
            ScaleAmountMax = 2.2f,
            ColorRamp = plumeGrad,
            Position = new Vector3(0f, 1.1f, 0f)
        };
        AddChild(_thermalAshPlumes);

        // TYPE 6: Glowing Thermal Decay Micro-Motes (260 particles) — warm orange-to-soot specks lifting off disintegrating ruins
        var decayMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.48f, 0.14f),
            EmissionEnergyMultiplier = 2.4f
        };
        var decayGrad = new Gradient();
        decayGrad.SetOffset(0, 0.0f);
        decayGrad.SetColor(0, new Color(1.0f, 0.72f, 0.34f, 0.92f));
        decayGrad.SetOffset(1, 0.48f);
        decayGrad.SetColor(1, new Color(0.55f, 0.32f, 0.18f, 0.65f));
        decayGrad.AddPoint(1.0f, new Color(0.22f, 0.20f, 0.19f, 0.0f));

        _decayMotes = new CpuParticles3D
        {
            Name = "NuclearDecayMotes",
            Amount = 260,
            Lifetime = 3.8f,
            OneShot = false,
            Explosiveness = 0.20f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.11f, 0.11f, 0.11f), Material = decayMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(14.8f, 2.4f, 14.8f),
            Direction = new Vector3(0.15f, 0.95f, 0.10f),
            Spread = 55f,
            Gravity = new Vector3(0.30f, 0.35f, 0.18f),
            InitialVelocityMin = 0.9f,
            InitialVelocityMax = 2.8f,
            ScaleAmountMin = 0.55f,
            ScaleAmountMax = 1.55f,
            ColorRamp = decayGrad,
            Position = new Vector3(0f, 1.8f, 0f)
        };
        AddChild(_decayMotes);

        // TYPE 7: Slow-Falling Nuclear Fallout Snow & Ash Flakes (280 particles) — eerie grey ash gently drifting down across the wide plaza
        var snowMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };
        var snowGrad = new Gradient();
        snowGrad.SetOffset(0, 0.0f);
        snowGrad.SetColor(0, new Color(0.84f, 0.82f, 0.79f, 0.72f));
        snowGrad.SetOffset(1, 0.70f);
        snowGrad.SetColor(1, new Color(0.48f, 0.46f, 0.45f, 0.48f));
        snowGrad.AddPoint(1.0f, new Color(0.32f, 0.31f, 0.30f, 0.0f));

        _falloutSnow = new CpuParticles3D
        {
            Name = "NuclearFalloutSnow",
            Amount = 280,
            Lifetime = 6.2f,
            OneShot = false,
            Explosiveness = 0.08f,
            Emitting = false,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.13f, 0.035f, 0.13f), Material = snowMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(22.0f, 3.2f, 22.0f),
            Direction = new Vector3(0.35f, -0.85f, 0.20f),
            Spread = 45f,
            Gravity = new Vector3(0.38f, -0.75f, 0.22f),
            InitialVelocityMin = 0.4f,
            InitialVelocityMax = 1.6f,
            AngularVelocityMin = -90f,
            AngularVelocityMax = 90f,
            ScaleAmountMin = 0.6f,
            ScaleAmountMax = 1.6f,
            ColorRamp = snowGrad,
            Position = new Vector3(0f, 13.5f, 0f)
        };
        AddChild(_falloutSnow);
    }

    private void BuildGroundScorch()
    {
        // Wide nuclear thermal blast scorch crater mark on the plaza floor
        _groundScorchMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.06f, 0.05f, 0.05f, 0.74f),
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        var gradTex = new GradientTexture2D
        {
            Width = 128,
            Height = 128,
            Fill = GradientTexture2D.FillEnum.Radial,
            FillFrom = new Vector2(0.5f, 0.5f),
            FillTo = new Vector2(1.0f, 0.5f),
            Gradient = new Gradient()
        };
        gradTex.Gradient.SetOffset(0, 0.0f);
        gradTex.Gradient.SetColor(0, new Color(0.04f, 0.03f, 0.03f, 0.92f));
        gradTex.Gradient.SetOffset(1, 0.55f);
        gradTex.Gradient.SetColor(1, new Color(0.11f, 0.09f, 0.08f, 0.52f));
        gradTex.Gradient.AddPoint(1.0f, new Color(0.14f, 0.12f, 0.11f, 0.0f));
        _groundScorchMat.AlbedoTexture = gradTex;

        _groundScorch = new MeshInstance3D
        {
            Name = "GroundZeroScorch",
            Mesh = _sharedDiskMesh,
            MaterialOverride = _groundScorchMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Position = new Vector3(0f, 0.04f, 0f),
            Scale = new Vector3(11.5f, 1.0f, 11.5f)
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

        // Overall slow atmospheric dissipation ONLY near the very end (t = 12.5..17.5s)
        float masterFade = age < 12.5f ? 1.0f : Math.Clamp(1.0f - (age - 12.5f) / (NukeMath.CloudLifetimeSec - 12.5f), 0f, 1f);

        // 1. Blinding thermal double-flash (0.0 .. 0.55s)
        float flashU = Math.Clamp(age / 0.52f, 0f, 1f);
        if (flashU < 1.0f)
        {
            float flashInv = 1.0f - flashU;
            _flashCore.Visible = true;
            _flashCore.Position = new Vector3(0f, Mathf.Lerp(1.6f, 4.8f, flashU), 0f);
            _flashCore.Scale = Vector3.One * Mathf.Lerp(4.8f, 13.5f, 1.0f - flashInv * flashInv);
            _flashCoreMat.SetShaderParameter("intensity", 28.0f * MathF.Pow(flashInv, 1.45f));
        }
        else
        {
            _flashCore.Visible = false;
        }

        // Flash OmniLight peaks at 115 energy, then drops quickly into sustained warm nuclear fire glow
        float flashLightEnergy = 115.0f * MathF.Pow(Math.Clamp(1.0f - age / 0.55f, 0f, 1f), 1.8f);
        _flashLight.LightEnergy = flashLightEnergy;
        _capFireLight.Position = new Vector3(0f, MathF.Max(2.2f, capAlt * 0.72f), 0f);
        _capFireLight.LightEnergy = 22.0f * incand * masterFade;

        // 2. Toroidal Boiling Mushroom Cap (22 billowing cauliflower lobes!)
        float capHeightThick = capR * 0.54f;
        float capOpacity = Math.Clamp(age / 0.14f, 0.35f, 1.0f) * 0.96f * masterFade;
        for (int i = 0; i < _capLobes.Count; i++)
        {
            CloudLobe l = _capLobes[i];
            float r = capR * l.RingFrac;
            // Subtle slow toroidal swirl rotation around vertical axis
            float swirlAng = l.AngleRad + age * 0.08f;
            float px = MathF.Cos(swirlAng) * r;
            float pz = MathF.Sin(swirlAng) * r;
            float py = capAlt + capHeightThick * l.HeightBias;

            float lobeRad = capR * l.BaseScale;
            l.Mesh.Position = new Vector3(px, py, pz);
            l.Mesh.Scale = new Vector3(lobeRad * 1.08f, lobeRad * 0.84f, lobeRad * 1.08f);
            l.Mat.SetShaderParameter("time_sec", age);
            l.Mat.SetShaderParameter("incandescence", incand);
            l.Mat.SetShaderParameter("opacity", capOpacity);
        }

        // 3. Towering Boiling Stem (14 dust & fire column lobes stretching from crater floor up into cap!)
        float stemTopY = MathF.Max(1.8f, capAlt - capHeightThick * 0.32f);
        float stemIncand = incand * 0.82f;
        float stemOpacity = Math.Clamp((age - 0.10f) / 0.35f, 0f, 1f) * 0.94f * masterFade;
        for (int i = 0; i < _stemLobes.Count; i++)
        {
            CloudLobe l = _stemLobes[i];
            float h = l.RingFrac;
            float y = Mathf.Lerp(0.75f, stemTopY, h);
            // Iconic hourglass profile: wide flared dusty base, tight roaring waist, flaring back into cap underside!
            float waistProfile = 1.0f + 0.58f * MathF.Pow(1.0f - h, 2.4f) + 0.38f * MathF.Pow(h, 3.0f);
            float colR = stemR * waistProfile;
            float jitterR = colR * 0.24f;
            float ang = l.AngleRad + age * 0.35f;

            l.Mesh.Position = new Vector3(MathF.Cos(ang) * jitterR, y + l.HeightBias, MathF.Sin(ang) * jitterR);
            l.Mesh.Scale = new Vector3(colR * l.BaseScale, colR * l.BaseScale * 1.12f, colR * l.BaseScale);
            l.Mat.SetShaderParameter("time_sec", age);
            l.Mat.SetShaderParameter("incandescence", stemIncand * (0.35f + 0.65f * h));
            l.Mat.SetShaderParameter("opacity", stemOpacity);
        }

        // 4. Expanding Ground Base-Surge Dust Skirt (18 low-lying billowing pulverized dust clouds!)
        float surgeFade = Math.Clamp((age - 0.12f) / 0.35f, 0f, 1f) * Math.Clamp(1.0f - (age - 5.0f) / 7.5f, 0f, 1f);
        float surgeIncand = incand * 0.22f;
        for (int i = 0; i < _baseSurgeLobes.Count; i++)
        {
            CloudLobe l = _baseSurgeLobes[i];
            float r = surgeR * l.RingFrac * 0.72f;
            float lobeW = (1.6f + surgeR * 0.20f) * l.BaseScale;
            float lobeH = (0.95f + surgeR * 0.08f) * l.BaseScale;
            l.Mesh.Position = new Vector3(MathF.Cos(l.AngleRad) * r, lobeH * 0.48f + l.HeightBias * 0.35f, MathF.Sin(l.AngleRad) * r);
            l.Mesh.Scale = new Vector3(lobeW * 1.18f, lobeH * 0.76f, lobeW * 1.18f);
            l.Mat.SetShaderParameter("time_sec", age);
            l.Mat.SetShaderParameter("incandescence", surgeIncand);
            l.Mat.SetShaderParameter("opacity", surgeFade * 0.86f);
        }

        // 5. Iconic Thin White Wilson Condensation Skirts encircling the upper stem!
        float wilsonIn = Math.Clamp((age - 0.55f) / 0.65f, 0f, 1f);
        float wilsonOut = Math.Clamp(1.0f - (age - 7.5f) / 5.0f, 0f, 1f);
        float wilsonOp = wilsonIn * wilsonOut * 0.72f;
        for (int i = 0; i < _wilsonRings.Count; i++)
        {
            var (mesh, mat, hFrac, rMult) = _wilsonRings[i];
            mesh.Visible = wilsonOp > 0.01f;
            if (!mesh.Visible) continue;

            float ringY = capAlt * hFrac;
            float ringR = MathF.Max(stemR * 2.1f, capR * rMult * 1.15f);
            mesh.Position = new Vector3(0f, ringY, 0f);
            mesh.Scale = new Vector3(ringR, 1.0f, ringR);
            mat.SetShaderParameter("opacity", wilsonOp);
            mat.SetShaderParameter("time_sec", age);
        }

        // 6. Expanding Supersonic Mach-Stem Shockwave Shell (0.06s .. 1.45s)
        float shockU = Math.Clamp(age / NukeMath.ShockwaveSweepDurationSec, 0f, 1f);
        if (shockU < 1.0f)
        {
            float sr = NukeMath.EvaluateShockwaveRadius(age);
            _shockShell.Visible = true;
            _shockShell.Scale = new Vector3(sr, sr * 0.52f, sr);
            _shockShellMat.SetShaderParameter("opacity", MathF.Pow(1.0f - shockU, 1.35f) * 0.42f);
        }
        else
        {
            _shockShell.Visible = false;
        }

        // Stage all 7 nuclear particle types smoothly across the detonation lifecycle!
        _blazingSparks.Emitting = age < 1.9f;
        _risingEmbers.Emitting = age < 8.5f;
        _groundBlastWindDust.Emitting = age >= 0.08f && age < 3.6f;
        _flyingRoofSplinters.Emitting = age >= 0.14f && age < 4.0f;
        _thermalAshPlumes.Emitting = age >= 0.45f && age < 11.0f;
        _decayMotes.Emitting = age >= 0.30f && age < 7.8f;
        _falloutSnow.Emitting = age >= 1.45f && age < 14.0f;
    }
}
