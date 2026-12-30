using System;
using DestructionSandbox.Core;
using DestructionSandbox.Tools;
using Godot;

namespace DestructionSandbox.Props;

/// <summary>
/// Minimalist, true-3D Antimatter Singularity &amp; Custom Lightning/Lighting VFX:
///   1. Compact, clean true-3D pitch-black singularity sphere (~0.58 * R) with only a subtle, broken
///      deep-violet Fresnel edge (92%+ pure pitch black, zero flat 2D billboard discs, zero full outer rings).
///   2. 112 crisp matte jet-black 3D void particles orbiting cleanly outside the sphere across the erased
///      volume, pulling inward and rapidly shrinking straight down to 0 until they disappear.
///   3. Custom Soft-Corona Branched 3D Purple-White Lightning VFX:
///      - Radial fractal bolts with secondary forks snapping between the carved cavity edges and the 3D sphere.
///      - Curved surface-hugging 3D electric arcs dancing across the pitch-black sphere contour.
///      - Custom UV-falloff additive violet corona shader + razor-sharp white-violet core (zero hard quad edges).
///   4. Custom 3D Scene Lighting VFX:
///      - Negative OmniLight3D ("Darkness Well") physically draining daylight off surrounding carved walls.
///      - Lightning-synchronized flickering OmniLight3D casting crisp electric-violet rim flashes onto cut edges.
/// Zero fire, zero smoke, zero rubble—simple, crisp, 3D black-void annihilation.
/// </summary>
public partial class AntimatterVortexVfx : Node3D
{
    private const int BlackParticleCount = 112;
    private const int RadialBoltCount = 6;
    private const int SurfaceArcCount = 3;

    private static Shader? _sharedCoreSphereShader;
    private static Shader? _sharedLightningGlowShader;
    private static Shader? _sharedLightningCoreShader;

    private struct VoidParticle
    {
        public float BaseRadius;
        public float BaseAngle;
        public float StartHeight;
        public float SwirlSpeed;
        public float DelaySec;
        public float LifeSec;
        public float BaseSize;
        public Vector3 SpinAxis;
        public float SpinSpeed;
    }

    private struct RadialBoltData
    {
        public Vector3 OuterDir;
        public float StartNorm;
        public float EndNorm;
        public float OuterScale;
        public int Seed;
    }

    private struct SurfaceArcData
    {
        public Vector3 AxisA;
        public Vector3 AxisB;
        public float ArcSpanRad;
        public float SpinSpeed;
        public float Phase;
        public float StartNorm;
        public float EndNorm;
        public int Seed;
    }

    private float _radiusMeters = AntimatterMath.DefaultRadiusMeters;
    private float _durationSec = AntimatterMath.VortexDurationSec;
    private float _elapsed;
    private bool _liveProgressiveMode;
    private float _maxErasedRadius;
    private bool _fullRadiusSolved;
    private int _suctionWavesTriggered;
    private int _suctionSeed;

    private MeshInstance3D _coreSphere = null!;
    private ShaderMaterial _coreMat = null!;

    private MeshInstance3D _lightningGlowNode = null!;
    private ImmediateMesh _lightningGlowMesh = null!;
    private ShaderMaterial _lightningGlowMat = null!;

    private MeshInstance3D _lightningCoreNode = null!;
    private ImmediateMesh _lightningCoreMesh = null!;
    private ShaderMaterial _lightningCoreMat = null!;

    private RadialBoltData[] _radialBolts = Array.Empty<RadialBoltData>();
    private SurfaceArcData[] _surfaceArcs = Array.Empty<SurfaceArcData>();

    private OmniLight3D _darknessWellLight = null!;
    private OmniLight3D _lightningFlashLight = null!;

    private MultiMeshInstance3D _blackParticlesNode = null!;
    private MultiMesh _blackMultiMesh = null!;
    private VoidParticle[] _blackParticles = Array.Empty<VoidParticle>();

    private readonly Random _rng = new();

    public void Initialize(
        Vector3 worldOrigin,
        float radiusMeters,
        float durationSec = AntimatterMath.VortexDurationSec,
        bool liveProgressiveMode = false)
    {
        Name = "AntimatterVortexVfx";
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
        _radiusMeters = MathF.Max(0.8f, radiusMeters);
        _durationSec = MathF.Max(0.45f, durationSec);
        _elapsed = 0f;
        _liveProgressiveMode = liveProgressiveMode;
        _maxErasedRadius = 0f;
        _fullRadiusSolved = false;
        _suctionWavesTriggered = 0;
        _suctionSeed = Random.Shared.Next(1, int.MaxValue);

        if (IsInsideTree())
            GlobalPosition = worldOrigin;
        else
            Position = worldOrigin;

        EnsureShaders();
        BuildCoreSphere();
        BuildCustomLightingAndLightning();
        BuildShrinkingBlackParticles();
        UpdateVisuals(0.001f);

        // Immediately break/erase the initial smallish core right where the black sphere first appears!
        if (_liveProgressiveMode)
        {
            float initialTouch = AntimatterMath.EvaluateVortexCoreScale(0.001f, _radiusMeters, _durationSec) * 1.02f;
            _maxErasedRadius = MathF.Min(_radiusMeters, initialTouch);
            SandboxServices.Instance?.StepAntimatterContactErasure(GlobalPosition, _maxErasedRadius, solveConnectivity: false);
        }
    }

    private static void EnsureShaders()
    {
        if (_sharedCoreSphereShader == null)
        {
            _sharedCoreSphereShader = new Shader
            {
                Code = @"
shader_type spatial;
render_mode unshaded, cull_back, blend_mix, depth_draw_opaque;

uniform float u_time = 0.0;
uniform float u_rim_intensity = 1.0;
uniform float u_collapse = 0.0;

void fragment() {
    vec3 n = normalize(NORMAL);
    vec3 v = normalize(VIEW);
    float ndotv = clamp(dot(n, v), 0.0, 1.0);

    // Ultra-tight 3D Fresnel edge only — keeps 93%+ of the 3D sphere pure abyssal pitch-black void!
    float thin_rim = pow(1.0 - ndotv, 6.2);
    float razor_glint = pow(1.0 - ndotv, 11.5);

    // Subtly break the silhouette glint around the 3D contour so it never reads like a uniform neon ring
    float azimuth = atan(n.z, n.x);
    float rim_break = smoothstep(0.20, 0.94, 0.50 + 0.50 * sin(azimuth * 3.0 + n.y * 4.2 - u_time * 8.5));

    vec3 pitch_black = vec3(0.002, 0.000, 0.004);
    vec3 dark_violet = vec3(0.26, 0.04, 0.58);
    vec3 crisp_violet_white = vec3(0.76, 0.52, 1.00);

    vec3 col = mix(pitch_black, dark_violet, thin_rim * rim_break * 0.74 * u_rim_intensity);
    col += crisp_violet_white * razor_glint * (0.35 + 0.65 * rim_break + 0.95 * u_collapse) * u_rim_intensity;

    ALBEDO = col;
    ALPHA = 1.0;
}
"
            };
        }

        if (_sharedLightningGlowShader == null)
        {
            _sharedLightningGlowShader = new Shader
            {
                Code = @"
shader_type spatial;
render_mode unshaded, cull_disabled, blend_add, depth_draw_never;

uniform float u_intensity = 1.0;

void fragment() {
    // Smooth Gaussian falloff across UV.y so every 3D lightning bolt has a silky violet electric corona (zero hard quad edges!)
    float across = abs(UV.y * 2.0 - 1.0);
    float glow = exp(-pow(across / 0.38, 2.0));
    float tip_fade = smoothstep(0.0, 0.06, UV.x) * (1.0 - smoothstep(0.92, 1.0, UV.x));

    vec3 deep_violet = vec3(0.46, 0.08, 0.98);
    vec3 hot_violet = vec3(0.78, 0.44, 1.00);
    vec3 col = mix(deep_violet, hot_violet, glow * 0.55) * (2.6 * u_intensity);

    float a = glow * tip_fade * 0.85 * u_intensity;
    if (a < 0.005) discard;
    ALBEDO = col;
    ALPHA = clamp(a, 0.0, 1.0);
}
"
            };
        }

        if (_sharedLightningCoreShader == null)
        {
            _sharedLightningCoreShader = new Shader
            {
                Code = @"
shader_type spatial;
render_mode unshaded, cull_disabled, blend_mix, depth_draw_never;

uniform float u_intensity = 1.0;

void fragment() {
    float across = abs(UV.y * 2.0 - 1.0);
    float core = 1.0 - smoothstep(0.18, 0.95, across);
    float tip_fade = smoothstep(0.0, 0.04, UV.x) * (1.0 - smoothstep(0.94, 1.0, UV.x));

    vec3 lavender_edge = vec3(0.78, 0.52, 1.00);
    vec3 white_hot = vec3(0.98, 0.95, 1.00);
    vec3 col = mix(lavender_edge, white_hot, core) * (2.2 * u_intensity);

    float a = core * tip_fade * u_intensity;
    if (a < 0.01) discard;
    ALBEDO = col;
    ALPHA = clamp(a, 0.0, 1.0);
}
"
            };
        }
    }

    private void BuildCoreSphere()
    {
        // Clean, compact true-3D pitch-black singularity sphere (~0.58 * R, zero flat 2D billboard or outer ring)
        _coreMat = new ShaderMaterial { Shader = _sharedCoreSphereShader };
        _coreSphere = new MeshInstance3D
        {
            Name = "SingularityCoreSphere3D",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Mesh = new SphereMesh
            {
                Radius = 1.0f,
                Height = 2.0f,
                RadialSegments = 40,
                Rings = 24,
                Material = _coreMat
            }
        };
        AddChild(_coreSphere);
    }

    private void BuildCustomLightingAndLightning()
    {
        // A. Custom Darkness-Well Negative Light: physically drains warm sunlight off surrounding carved walls & floor!
        _darknessWellLight = new OmniLight3D
        {
            Name = "AntimatterDarknessWellLight",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            LightNegative = true,
            LightColor = new Color(1.0f, 0.96f, 0.88f),
            LightEnergy = 5.2f,
            OmniRange = _radiusMeters * 3.8f,
            OmniAttenuation = 1.35f,
            ShadowEnabled = false
        };
        AddChild(_darknessWellLight);

        // B. Lightning-Synchronized Rim Flash Light: reaches cleanly past the full-radius black sphere to highlight cut 3D edges
        _lightningFlashLight = new OmniLight3D
        {
            Name = "AntimatterLightningFlashLight",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            LightColor = new Color(0.64f, 0.34f, 1.0f),
            LightEnergy = 9.0f,
            OmniRange = _radiusMeters * 3.0f,
            OmniAttenuation = 1.75f,
            ShadowEnabled = false
        };
        AddChild(_lightningFlashLight);

        // C. Dual-Layer Soft-Corona Custom 3D Branched Lightning (additive violet corona + blazing white-violet core)
        _lightningGlowMesh = new ImmediateMesh();
        _lightningGlowMat = new ShaderMaterial { Shader = _sharedLightningGlowShader };
        _lightningGlowNode = new MeshInstance3D
        {
            Name = "AntimatterLightningGlow3D",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Mesh = _lightningGlowMesh,
            MaterialOverride = _lightningGlowMat
        };
        AddChild(_lightningGlowNode);

        _lightningCoreMesh = new ImmediateMesh();
        _lightningCoreMat = new ShaderMaterial { Shader = _sharedLightningCoreShader };
        _lightningCoreNode = new MeshInstance3D
        {
            Name = "AntimatterLightningCore3D",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Mesh = _lightningCoreMesh,
            MaterialOverride = _lightningCoreMat
        };
        AddChild(_lightningCoreNode);

        // 6 radial 3D bolts distributed cleanly around all quadrants so bolts visibly arc from any isometric camera angle
        _radialBolts = new RadialBoltData[RadialBoltCount];
        for (int i = 0; i < RadialBoltCount; i++)
        {
            float yaw = (i / (float)RadialBoltCount) * Mathf.Tau + (float)_rng.NextDouble() * 0.42f;
            float elev = ((i % 2 == 0) ? 0.22f : -0.06f) + ((float)_rng.NextDouble() * 0.45f - 0.12f);
            Vector3 dir = new Vector3(
                MathF.Cos(yaw) * MathF.Cos(elev),
                MathF.Sin(elev),
                MathF.Sin(yaw) * MathF.Cos(elev)).Normalized();

            // Active right from impact (0.00..0.05) and rippling through contraction so lightning feels immediate and alive
            float startN = i < 4 ? (0.00f + i * 0.015f) : (0.26f + (i - 4) * 0.14f);
            float endN = MathF.Min(0.84f, startN + 0.44f + (float)_rng.NextDouble() * 0.14f);

            _radialBolts[i] = new RadialBoltData
            {
                OuterDir = dir,
                StartNorm = startN,
                EndNorm = endN,
                OuterScale = 1.06f + (float)_rng.NextDouble() * 0.28f,
                Seed = _rng.Next(1000, 99999)
            };
        }

        // 3 curved surface-hugging 3D electric arcs dancing directly across the pitch-black 3D sphere (never a closed full circle!)
        _surfaceArcs = new SurfaceArcData[SurfaceArcCount];
        Vector3[] normals =
        [
            new Vector3(0.32f, 0.88f, 0.34f).Normalized(),
            new Vector3(-0.74f, 0.46f, 0.48f).Normalized(),
            new Vector3(0.45f, -0.35f, 0.82f).Normalized()
        ];
        for (int i = 0; i < SurfaceArcCount; i++)
        {
            Vector3 n = normals[i];
            Vector3 a = n.Cross(MathF.Abs(n.Y) > 0.9f ? Vector3.Right : Vector3.Up).Normalized();
            Vector3 b = n.Cross(a).Normalized();

            _surfaceArcs[i] = new SurfaceArcData
            {
                AxisA = a,
                AxisB = b,
                ArcSpanRad = Mathf.DegToRad(72f + i * 16f), // partial open jagged electric arcs (72-104 deg), never closed rings!
                SpinSpeed = (i % 2 == 0 ? 1f : -1f) * (3.8f + i * 1.3f),
                Phase = (float)_rng.NextDouble() * Mathf.Tau,
                StartNorm = 0.00f + i * 0.05f,
                EndNorm = 0.78f - i * 0.06f,
                Seed = _rng.Next(1000, 99999)
            };
        }
    }

    private void BuildShrinkingBlackParticles()
    {
        // Crisp matte pitch-black 3D particles distributed OUTSIDE the compact 3D sphere so they read clearly & shrink to 0!
        var blackMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(0.005f, 0.001f, 0.012f, 1.0f)
        };
        var blackMesh = new SphereMesh
        {
            Radius = 0.5f,
            Height = 1.0f,
            RadialSegments = 8,
            Rings = 6,
            Material = blackMat
        };

        _blackMultiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            InstanceCount = BlackParticleCount,
            Mesh = blackMesh
        };
        _blackParticlesNode = new MultiMeshInstance3D
        {
            Name = "ShrinkingBlackVoidParticles",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Multimesh = _blackMultiMesh
        };
        AddChild(_blackParticlesNode);

        _blackParticles = new VoidParticle[BlackParticleCount];
        for (int i = 0; i < BlackParticleCount; i++)
        {
            float angle = (float)_rng.NextDouble() * Mathf.Tau;
            // Start cleanly outside the sphere perimeter; scaled dynamically with the growing orb during expansion
            float rFrac = 1.06f + MathF.Pow((float)_rng.NextDouble(), 0.72f) * 0.48f;
            float baseR = _radiusMeters * rFrac;
            float height = ((float)_rng.NextDouble() * 2f - 1f) * _radiusMeters * 1.02f;
            float delay = (float)_rng.NextDouble() * 0.34f;
            float life = 0.38f + (float)_rng.NextDouble() * 0.46f;
            float baseSize = _radiusMeters * (0.064f + (float)_rng.NextDouble() * 0.082f);

            Vector3 axis = new Vector3(
                (float)_rng.NextDouble() * 2f - 1f,
                (float)_rng.NextDouble() * 2f - 1f,
                (float)_rng.NextDouble() * 2f - 1f);
            axis = axis.LengthSquared() > 1e-4f ? axis.Normalized() : Vector3.Up;

            _blackParticles[i] = new VoidParticle
            {
                BaseRadius = baseR,
                BaseAngle = angle,
                StartHeight = height,
                SwirlSpeed = 2.6f + (float)_rng.NextDouble() * 3.8f,
                DelaySec = delay,
                LifeSec = life,
                BaseSize = Math.Clamp(baseSize, 0.20f, 0.72f),
                SpinAxis = axis,
                SpinSpeed = 4.0f + (float)_rng.NextDouble() * 6.5f
            };
        }
    }

    public override void _Process(double delta)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            QueueFree();
            return;
        }

        _elapsed += (float)delta;
        if (_elapsed >= _durationSec)
        {
            // Guarantee full deletion radius completed before cleanup on low-FPS frames
            if (_liveProgressiveMode && !_fullRadiusSolved)
            {
                _fullRadiusSolved = true;
                SandboxServices.Instance?.StepAntimatterContactErasure(GlobalPosition, _radiusMeters, solveConnectivity: true);
            }
            QueueFree();
            return;
        }

        UpdateVisuals(_elapsed);
    }

    public override void _PhysicsProcess(double delta)
    {
        if (!_liveProgressiveMode || (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false))
            return;

        var services = SandboxServices.Instance;
        if (services == null) return;

        float dt = (float)delta;
        float u = Math.Clamp(_elapsed / _durationSec, 0f, 1f);
        float coreRadius = AntimatterMath.EvaluateVortexCoreScale(_elapsed, _radiusMeters, _durationSec);
        float sphereRadius = coreRadius;
        float maxVisualRadius = _radiusMeters * 1.015f;

        // 1. Progressive 1:1 Contact Erasure: EVERY voxel, chunk, or prop the growing pitch-black sphere touches breaks immediately!
        if (u <= AntimatterMath.CollapseStartNormalized)
        {
            float targetTouch = MathF.Min(maxVisualRadius, sphereRadius * 1.005f);
            if (!_fullRadiusSolved && targetTouch >= _radiusMeters * 0.995f)
            {
                _fullRadiusSolved = true;
                _maxErasedRadius = maxVisualRadius;
                services.StepAntimatterContactErasure(GlobalPosition, maxVisualRadius, solveConnectivity: true);
            }
            else if (targetTouch >= _maxErasedRadius + 0.18f)
            {
                _maxErasedRadius = targetTouch;
                services.StepAntimatterContactErasure(GlobalPosition, targetTouch, solveConnectivity: false);
            }
        }
        else if (!_fullRadiusSolved)
        {
            _fullRadiusSolved = true;
            _maxErasedRadius = maxVisualRadius;
            services.StepAntimatterContactErasure(GlobalPosition, maxVisualRadius, solveConnectivity: true);
        }

        // 2. Continuous Contact-Eating + 3 Staggered Random-Clump Gravitational Suction Waves:
        //    As the black sphere shrinks, fires 3 staggered suction pulses tearing random chunky clumps of
        //    weak/medium materials (Brick, Wood, Shingles, Glass, SheetMetal, Interior) inward while strong
        //    structural materials (Concrete, Stone, Steel, Rebar, Asphalt, heavy Anvils) resist suction!
        float pullStrength = AntimatterMath.EvaluateCollapsePullStrength(_elapsed, _durationSec);
        bool detachRimNow = false;
        float rimInner = maxVisualRadius + 0.16f;
        float rimOuter = maxVisualRadius + Math.Clamp(_radiusMeters * 0.44f, 1.35f, 2.35f);
        int maxRimClusters = 6;
        int waveSeed = 0;

        if (_suctionWavesTriggered == 0 && u >= AntimatterMath.CollapseStartNormalized + 0.02f)
        {
            _suctionWavesTriggered = 1;
            detachRimNow = true;
            rimInner = MathF.Max(0.25f, maxVisualRadius - 0.08f);
            rimOuter = maxVisualRadius + Math.Clamp(_radiusMeters * 0.42f, 1.35f, 2.25f);
            maxRimClusters = 6;
            waveSeed = unchecked(_suctionSeed ^ 0x13579BDF);
            services.Camera?.AddTrauma(Mathf.Clamp(_radiusMeters * 0.032f, 0.10f, 0.20f));
        }
        else if (_suctionWavesTriggered == 1 && u >= 0.56f)
        {
            _suctionWavesTriggered = 2;
            detachRimNow = true;
            rimInner = MathF.Max(0.25f, maxVisualRadius - 0.08f);
            rimOuter = maxVisualRadius + Math.Clamp(_radiusMeters * 0.56f, 1.70f, 2.75f);
            maxRimClusters = 6;
            waveSeed = unchecked(_suctionSeed ^ 0x2468ACE1);
        }
        else if (_suctionWavesTriggered == 2 && u >= 0.72f)
        {
            _suctionWavesTriggered = 3;
            detachRimNow = true;
            rimInner = MathF.Max(0.25f, maxVisualRadius - 0.08f);
            rimOuter = maxVisualRadius + Math.Clamp(_radiusMeters * 0.65f, 1.95f, 3.15f);
            maxRimClusters = 5;
            waveSeed = unchecked(_suctionSeed ^ 0x7654321F);
        }

        float pullRadius = _radiusMeters * AntimatterMath.GravityPullRadiusMultiplier;
        float eatRadius = sphereRadius * 1.00f;
        services.StepAntimatterCollapsePull(
            GlobalPosition,
            eatRadius,
            pullRadius,
            pullStrength,
            dt,
            detachRimNow,
            rimInner,
            rimOuter,
            maxRimClusters,
            waveSeed);
    }

    private void UpdateVisuals(float elapsed)
    {
        float u = Math.Clamp(elapsed / _durationSec, 0f, 1f);
        float coreRadius = AntimatterMath.EvaluateVortexCoreScale(elapsed, _radiusMeters, _durationSec);
        float rimIntensity = AntimatterMath.EvaluateVortexRimIntensity(elapsed, _durationSec);
        float collapsePhase = Math.Clamp((u - AntimatterMath.CollapseStartNormalized) / (1f - AntimatterMath.CollapseStartNormalized), 0f, 1f);

        // 1. Growing-then-collapsing true-3D pitch-black singularity sphere (starts smallish 0.22R -> 1.015R -> collapses to 0!)
        float sphereRadius = coreRadius;
        if (sphereRadius > 0.015f)
        {
            _coreSphere.Visible = true;
            _coreSphere.Scale = Vector3.One * sphereRadius;
            _coreSphere.Rotation = new Vector3(elapsed * 1.1f, elapsed * 4.2f, elapsed * 0.65f);
            _coreMat.SetShaderParameter("u_time", elapsed);
            _coreMat.SetShaderParameter("u_rim_intensity", rimIntensity * 0.76f);
            _coreMat.SetShaderParameter("u_collapse", collapsePhase);
        }
        else
        {
            _coreSphere.Visible = false;
        }

        // 2. Custom Soft-Corona Branched 3D Lightning (radial bolts + curved sphere-hugging electric arcs)
        float lightningActivity = RebuildBranchedLightning(u, elapsed, sphereRadius);

        // 3. Custom 3D Scene Lighting VFX:
        //    (a) Negative Darkness-Well Light visibly drains daylight off surrounding brick/steel/concrete walls
        float darkEnvelope = u < 0.06f
            ? 0.55f + 0.45f * (u / 0.06f)
            : (u < 0.70f ? 1.0f : MathF.Max(0f, 1.0f - (u - 0.70f) / 0.28f));
        _darknessWellLight.OmniRange = MathF.Max(_radiusMeters * 0.95f, sphereRadius * 2.15f);
        _darknessWellLight.LightEnergy = 5.2f * darkEnvelope;

        //    (b) Synchronized Lightning-Flash Rim Light: sharp white-violet pop at impact + dynamic electric flicker with bolts
        float microFlicker = 0.62f + 0.38f * MathF.Abs(MathF.Sin(elapsed * 73.0f) * MathF.Cos(elapsed * 41.0f));
        if (u < 0.09f)
        {
            float flash = MathF.Sin((u / 0.09f) * MathF.PI);
            _lightningFlashLight.LightColor = new Color(0.86f, 0.72f, 1.0f);
            _lightningFlashLight.LightEnergy = 13.5f * flash;
        }
        else if (u < 0.84f)
        {
            _lightningFlashLight.LightColor = new Color(0.56f, 0.22f, 1.0f);
            _lightningFlashLight.LightEnergy = (1.5f + 7.2f * lightningActivity) * microFlicker * (1f - u * 0.35f);
        }
        else
        {
            float snap = MathF.Sin(Math.Clamp((u - 0.84f) / 0.14f, 0f, 1f) * MathF.PI);
            _lightningFlashLight.LightColor = new Color(0.84f, 0.66f, 1.0f);
            _lightningFlashLight.LightEnergy = 7.2f * snap;
        }

        // 4. Crisp matte jet-black 3D void particles pulling inward & rapidly shrinking straight to 0
        UpdateShrinkingBlackParticles(elapsed, sphereRadius);
    }

    private float RebuildBranchedLightning(float u, float elapsed, float sphereRadius)
    {
        _lightningGlowMesh.ClearSurfaces();
        _lightningCoreMesh.ClearSurfaces();

        if (sphereRadius <= 0.06f || u > 0.86f)
        {
            _lightningGlowNode.Visible = false;
            _lightningCoreNode.Visible = false;
            return 0f;
        }

        Camera3D? cam = GetViewport()?.GetCamera3D();
        Vector3 viewDir = (cam != null && GodotObject.IsInstanceValid(cam))
            ? (cam.GlobalPosition - GlobalPosition).Normalized()
            : Vector3.Up;

        int flickerTick = (int)(elapsed * 20.0f);
        float coreBaseW = Math.Clamp(_radiusMeters * 0.0068f, 0.015f, 0.036f);
        float glowBaseW = coreBaseW * 3.4f;
        float minY = -GlobalPosition.Y + 0.08f;

        // Hoisted stackalloc buffers outside all loops (zero GC alloc, zero CA2014 stack-overflow warnings)
        Span<Vector3> radialPts = stackalloc Vector3[13];
        Span<Vector3> forkPts = stackalloc Vector3[6];
        Span<Vector3> surfacePts = stackalloc Vector3[11];

        bool started = false;
        int activeCount = 0;

        // Part A: Radial branched 3D bolts arcing from the 3D sphere outward to the freshly carved cavity rim
        for (int b = 0; b < _radialBolts.Length; b++)
        {
            ref readonly RadialBoltData bolt = ref _radialBolts[b];
            if (u < bolt.StartNorm || u > bolt.EndNorm)
                continue;

            int tickHash = HashInt(bolt.Seed + flickerTick * 73);
            if ((tickHash & 7) == 0)
                continue;

            float bt = (u - bolt.StartNorm) / MathF.Max(0.05f, bolt.EndNorm - bolt.StartNorm);
            float innerR = MathF.Max(0.14f, sphereRadius * 0.99f);
            float outerR = MathF.Max(innerR + MathF.Max(0.45f, sphereRadius * 0.38f), sphereRadius * bolt.OuterScale * Mathf.Lerp(1.26f, 1.12f, bt));
            if (outerR <= innerR + 0.22f)
                continue;

            if (!started)
            {
                _lightningGlowMesh.SurfaceBegin(Mesh.PrimitiveType.Triangles);
                _lightningCoreMesh.SurfaceBegin(Mesh.PrimitiveType.Triangles);
                started = true;
            }
            activeCount++;

            float driftYaw = HashSigned(bolt.Seed + flickerTick * 19) * 0.18f;
            Vector3 dir = new Basis(Vector3.Up, driftYaw) * bolt.OuterDir;

            Vector3 start = dir * innerR;
            Vector3 end = dir * outerR;
            if (start.Y < minY) start.Y = minY;
            if (end.Y < minY) end.Y = minY;

            BuildFractalPath(start, end, bolt.Seed + flickerTick * 131, _radiusMeters * 0.12f, minY, radialPts);
            EmitTaperedLightningPolyline(_lightningGlowMesh, radialPts, viewDir, glowBaseW, glowBaseW * 0.22f);
            EmitTaperedLightningPolyline(_lightningCoreMesh, radialPts, viewDir, coreBaseW, coreBaseW * 0.18f);

            // Razor-thin secondary electric fork branching off mid-bolt
            int forkIdx = 3 + (Math.Abs(tickHash) % 5);
            Vector3 forkOrigin = radialPts[forkIdx];
            Vector3 tangentA = dir.Cross(MathF.Abs(dir.Y) > 0.9f ? Vector3.Right : Vector3.Up).Normalized();
            Vector3 tangentB = dir.Cross(tangentA).Normalized();
            Vector3 forkDir = (dir * 0.62f
                + tangentA * HashSigned(bolt.Seed + flickerTick * 41 + 3) * 0.88f
                + tangentB * HashSigned(bolt.Seed + flickerTick * 59 + 7) * 0.68f).Normalized();
            Vector3 forkEnd = forkOrigin + forkDir * (_radiusMeters * 0.34f);
            if (forkEnd.Y < minY) forkEnd.Y = minY;

            BuildFractalPath(forkOrigin, forkEnd, bolt.Seed + flickerTick * 197 + 11, _radiusMeters * 0.062f, minY, forkPts);
            EmitTaperedLightningPolyline(_lightningGlowMesh, forkPts, viewDir, glowBaseW * 0.56f, glowBaseW * 0.12f);
            EmitTaperedLightningPolyline(_lightningCoreMesh, forkPts, viewDir, coreBaseW * 0.52f, coreBaseW * 0.10f);
        }

        // Part B: Curved jagged surface-hugging 3D electric arcs dancing across the pitch-black 3D sphere (never a closed circle!)
        float surfR = sphereRadius * 1.028f;
        for (int a = 0; a < _surfaceArcs.Length; a++)
        {
            ref readonly SurfaceArcData arc = ref _surfaceArcs[a];
            if (u < arc.StartNorm || u > arc.EndNorm)
                continue;

            int tickHash = HashInt(arc.Seed + flickerTick * 61);
            if ((tickHash & 7) == 1)
                continue;

            if (!started)
            {
                _lightningGlowMesh.SurfaceBegin(Mesh.PrimitiveType.Triangles);
                _lightningCoreMesh.SurfaceBegin(Mesh.PrimitiveType.Triangles);
                started = true;
            }
            activeCount++;

            float baseAngle = arc.Phase + elapsed * arc.SpinSpeed + HashSigned(arc.Seed + flickerTick * 23) * 0.18f;
            Vector3 normal = arc.AxisA.Cross(arc.AxisB).Normalized();
            int segCount = surfacePts.Length - 1;

            for (int s = 0; s <= segCount; s++)
            {
                float frac = s / (float)segCount;
                float ang = baseAngle + (frac - 0.5f) * arc.ArcSpanRad;
                Vector3 radialDir = (arc.AxisA * MathF.Cos(ang) + arc.AxisB * MathF.Sin(ang)).Normalized();

                float env = MathF.Sin(frac * MathF.PI);
                float jRad = HashSigned(arc.Seed + flickerTick * 89 + s * 37) * (sphereRadius * 0.08f) * env;
                float jLat = HashSigned(arc.Seed + flickerTick * 107 + s * 53) * (sphereRadius * 0.14f) * env;

                Vector3 pt = radialDir * (surfR + MathF.Abs(jRad)) + normal * jLat;
                if (pt.Y < minY) pt.Y = minY;
                surfacePts[s] = pt;
            }

            EmitTaperedLightningPolyline(_lightningGlowMesh, surfacePts, viewDir, glowBaseW * 0.80f, glowBaseW * 0.38f);
            EmitTaperedLightningPolyline(_lightningCoreMesh, surfacePts, viewDir, coreBaseW * 0.78f, coreBaseW * 0.34f);
        }

        if (started)
        {
            _lightningGlowMesh.SurfaceEnd();
            _lightningCoreMesh.SurfaceEnd();
            _lightningGlowNode.Visible = true;
            _lightningCoreNode.Visible = true;

            float env = u < 0.64f ? 1.0f : Math.Clamp(1f - (u - 0.64f) / 0.22f, 0f, 1f);
            _lightningGlowMat.SetShaderParameter("u_intensity", env);
            _lightningCoreMat.SetShaderParameter("u_intensity", env);
            return Math.Clamp(activeCount / 5.0f, 0f, 1f) * env;
        }

        _lightningGlowNode.Visible = false;
        _lightningCoreNode.Visible = false;
        return 0f;
    }

    private static void BuildFractalPath(Vector3 start, Vector3 end, int seed, float maxDisplacement, float minY, Span<Vector3> pts)
    {
        int n = pts.Length - 1;
        Vector3 axis = end - start;
        Vector3 axisDir = axis.LengthSquared() > 1e-6f ? axis.Normalized() : Vector3.Right;
        Vector3 tA = axisDir.Cross(MathF.Abs(axisDir.Y) > 0.9f ? Vector3.Right : Vector3.Up).Normalized();
        Vector3 tB = axisDir.Cross(tA).Normalized();

        pts[0] = start;
        pts[n] = end;

        for (int i = 1; i < n; i++)
        {
            float frac = i / (float)n;
            float env = MathF.Sin(frac * MathF.PI);
            float coarseA = HashSigned(seed + (i / 2) * 37) * 0.65f;
            float coarseB = HashSigned(seed + (i / 2) * 53 + 17) * 0.65f;
            float fineA = HashSigned(seed + i * 97 + 5) * 0.55f;
            float fineB = HashSigned(seed + i * 113 + 29) * 0.55f;

            Vector3 p = start.Lerp(end, frac) + (tA * (coarseA + fineA) + tB * (coarseB + fineB)) * (maxDisplacement * env);
            if (p.Y < minY) p.Y = minY;
            pts[i] = p;
        }
    }

    private static void EmitTaperedLightningPolyline(ImmediateMesh mesh, ReadOnlySpan<Vector3> pts, Vector3 viewDir, float startHalfW, float endHalfW)
    {
        int n = pts.Length - 1;
        for (int i = 0; i < n; i++)
        {
            float f0 = i / (float)n;
            float f1 = (i + 1) / (float)n;
            float w0 = Mathf.Lerp(startHalfW, endHalfW, f0);
            float w1 = Mathf.Lerp(startHalfW, endHalfW, f1);

            Vector3 p0 = pts[i];
            Vector3 p1 = pts[i + 1];
            Vector3 seg = p1 - p0;
            Vector3 side = seg.Cross(viewDir);
            Vector3 sideDir = side.LengthSquared() > 1e-6f ? side.Normalized() : Vector3.Up;

            Vector3 a0 = p0 - sideDir * w0;
            Vector3 b0 = p0 + sideDir * w0;
            Vector3 a1 = p1 - sideDir * w1;
            Vector3 b1 = p1 + sideDir * w1;

            mesh.SurfaceSetUV(new Vector2(f0, 0f)); mesh.SurfaceAddVertex(a0);
            mesh.SurfaceSetUV(new Vector2(f0, 1f)); mesh.SurfaceAddVertex(b0);
            mesh.SurfaceSetUV(new Vector2(f1, 1f)); mesh.SurfaceAddVertex(b1);

            mesh.SurfaceSetUV(new Vector2(f0, 0f)); mesh.SurfaceAddVertex(a0);
            mesh.SurfaceSetUV(new Vector2(f1, 1f)); mesh.SurfaceAddVertex(b1);
            mesh.SurfaceSetUV(new Vector2(f1, 0f)); mesh.SurfaceAddVertex(a1);
        }
    }

    private static int HashInt(int x)
    {
        unchecked
        {
            x = ((x >> 16) ^ x) * 0x45d9f3b;
            x = ((x >> 16) ^ x) * 0x45d9f3b;
            x = (x >> 16) ^ x;
            return x;
        }
    }

    private static float HashSigned(int x)
    {
        int h = HashInt(x) & 0x7FFF;
        return (h / 16383.5f) - 1.0f;
    }

    private void UpdateShrinkingBlackParticles(float elapsed, float sphereRadius)
    {
        float u = Math.Clamp(elapsed / _durationSec, 0f, 1f);
        float growthScale = u < AntimatterMath.CollapseStartNormalized
            ? Math.Clamp(sphereRadius / MathF.Max(0.25f, _radiusMeters), 0.34f, 1.06f)
            : 1.06f;

        for (int i = 0; i < _blackParticles.Length; i++)
        {
            ref readonly VoidParticle p = ref _blackParticles[i];
            float localT = elapsed - p.DelaySec;
            if (localT < 0f || localT >= p.LifeSec)
            {
                _blackMultiMesh.SetInstanceTransform(i, new Transform3D(Basis.Identity.Scaled(Vector3.Zero), Vector3.Zero));
                continue;
            }

            float age = localT / p.LifeSec;
            float scaleNorm = AntimatterMath.EvaluateShrinkingParticleScale(age);
            if (scaleNorm <= 0.01f)
            {
                _blackMultiMesh.SetInstanceTransform(i, new Transform3D(Basis.Identity.Scaled(Vector3.Zero), Vector3.Zero));
                continue;
            }

            float pull = MathF.Pow(age, 1.45f);
            float startR = p.BaseRadius * growthScale;
            float targetR = MathF.Max(0.18f, sphereRadius * 1.04f);
            float r = Mathf.Lerp(startR, MathF.Min(startR * 0.88f, targetR), pull);
            float theta = p.BaseAngle + p.SwirlSpeed * localT;
            float y = (p.StartHeight * growthScale) * (1.0f - pull * 0.56f);

            float minLocalY = -GlobalPosition.Y + 0.08f;
            if (y < minLocalY) y = minLocalY;

            Vector3 pos = new(MathF.Cos(theta) * r, y, MathF.Sin(theta) * r);
            float worldSize = p.BaseSize * scaleNorm;
            Basis basis = new Basis(p.SpinAxis, p.SpinSpeed * localT).Scaled(Vector3.One * worldSize);
            _blackMultiMesh.SetInstanceTransform(i, new Transform3D(basis, pos));
        }
    }
}
