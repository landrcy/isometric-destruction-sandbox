using System;
using DestructionSandbox.Core;
using DestructionSandbox.Tools;
using Godot;

namespace DestructionSandbox.Props;

/// <summary>
/// WorldBox-inspired 3D Antimatter Singularity Implosion VFX:
///   1. Super-black pitch-void event-horizon sphere ringed by a piercing electric-violet Fresnel rim
///      and animated spiraling ultraviolet gravitational bands.
///   2. Dual whirling black-violet logarithmic vortex discs (horizontal ground-plane + camera-billboarded swirl).
///   3. 96 chunky pitch-black void particles + 36 bright ultraviolet motes swirling inward and rapidly
///      shrinking from crisp full size straight down to 0.0 until they vanish completely.
///   4. Expanding-then-snapping electric-violet boundary ring + eerie deep-violet OmniLight3D.
/// Zero fire, zero grey blast smoke, zero lingering rubble—pure black-violet annihilation.
/// </summary>
public partial class AntimatterVortexVfx : Node3D
{
    private const int BlackParticleCount = 132;
    private const int VioletParticleCount = 32;

    private static Shader? _sharedCoreShader;
    private static Shader? _sharedVortexDiscShader;

    private struct VoidParticle
    {
        public Vector3 StartOffset;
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

    private float _radiusMeters = AntimatterMath.DefaultRadiusMeters;
    private float _durationSec = AntimatterMath.VortexDurationSec;
    private float _elapsed;

    private MeshInstance3D _coreSphere = null!;
    private ShaderMaterial _coreMat = null!;
    private MeshInstance3D _groundVortexDisc = null!;
    private ShaderMaterial _groundDiscMat = null!;
    private MeshInstance3D _billboardVortexDisc = null!;
    private ShaderMaterial _billboardDiscMat = null!;
    private MeshInstance3D _perimeterRing = null!;
    private StandardMaterial3D _perimeterRingMat = null!;
    private OmniLight3D _voidLight = null!;

    private MultiMeshInstance3D _blackParticlesNode = null!;
    private MultiMesh _blackMultiMesh = null!;
    private VoidParticle[] _blackParticles = Array.Empty<VoidParticle>();

    private MultiMeshInstance3D _violetParticlesNode = null!;
    private MultiMesh _violetMultiMesh = null!;
    private VoidParticle[] _violetParticles = Array.Empty<VoidParticle>();

    private readonly Random _rng = new();

    public void Initialize(Vector3 worldOrigin, float radiusMeters, float durationSec = AntimatterMath.VortexDurationSec)
    {
        Name = "AntimatterVortexVfx";
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
        _radiusMeters = MathF.Max(0.8f, radiusMeters);
        _durationSec = MathF.Max(0.45f, durationSec);
        _elapsed = 0f;

        if (IsInsideTree())
            GlobalPosition = worldOrigin;
        else
            Position = worldOrigin;

        EnsureShaders();
        BuildVortexLayers();
        BuildShrinkingVoidParticles();
        UpdateVisuals(0.001f);
    }

    private static void EnsureShaders()
    {
        if (_sharedCoreShader == null)
        {
            _sharedCoreShader = new Shader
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
    float fresnel = pow(1.0 - ndotv, 2.35);
    float tight_rim = pow(1.0 - ndotv, 5.2);

    // Spiraling deep abyssal-black & saturated electric-violet gravitational bands
    float angle = atan(n.z, n.x);
    float band1 = sin(angle * 4.0 + n.y * 9.5 - u_time * 14.0);
    float band2 = sin(angle * 7.0 - n.y * 13.0 + u_time * 19.0);
    float swirl = smoothstep(0.36, 0.96, 0.5 + 0.35 * band1 + 0.25 * band2);

    // Core stays SUPER BLACK (absorbs light even in bright daylight!) with rich deep-violet eddies
    vec3 pitch_black = vec3(0.004, 0.000, 0.012);
    vec3 abyss_violet = vec3(0.16, 0.015, 0.38);
    vec3 electric_violet = vec3(0.52, 0.08, 0.96);
    vec3 bright_violet = vec3(0.76, 0.28, 1.00);

    vec3 col = mix(pitch_black, abyss_violet, swirl * (0.30 + 0.45 * fresnel));
    col = mix(col, electric_violet, fresnel * 0.88 * u_rim_intensity);
    col += bright_violet * tight_rim * (0.95 + 1.25 * u_collapse) * u_rim_intensity;

    // Final pinch briefly glints vivid ultraviolet just before snapping to zero
    col = mix(col, bright_violet * 1.35, smoothstep(0.80, 0.98, u_collapse) * 0.55);

    ALBEDO = col;
    ALPHA = 1.0;
}
"
            };
        }

        if (_sharedVortexDiscShader == null)
        {
            _sharedVortexDiscShader = new Shader
            {
                Code = @"
shader_type spatial;
render_mode unshaded, cull_disabled, blend_mix, depth_draw_never;

uniform float u_time = 0.0;
uniform float u_intensity = 1.0;
uniform float u_collapse = 0.0;

void fragment() {
    vec2 p = UV * 2.0 - vec2(1.0);
    float r = length(p);
    if (r > 1.0) discard;

    float angle = atan(p.y, p.x);

    // WorldBox-inspired multi-arm logarithmic SUPER-BLACK & DEEP-VIOLET swirling vortex
    float log_r = log(max(r, 0.025));
    float spiral_a = sin(angle * 4.0 + log_r * 7.6 - u_time * 16.5);
    float spiral_b = sin(angle * 7.0 + log_r * 11.2 - u_time * 22.5);
    float arms = smoothstep(-0.10, 0.88, 0.55 * spiral_a + 0.35 * spiral_b + 0.10);

    // Super-black void center + tight saturated deep-violet rim (no washed-out pastel pink halo!)
    float inner_void = 1.0 - smoothstep(0.22, 0.78, r);
    float outer_fade = 1.0 - smoothstep(0.82, 0.99, r);
    float violet_ring = exp(-pow((r - 0.82) / 0.058, 2.0));
    float inner_ring = exp(-pow((r - 0.58) / 0.095, 2.0));

    vec3 pitch_black = vec3(0.004, 0.000, 0.012);
    vec3 dark_violet = vec3(0.22, 0.02, 0.50);
    vec3 electric_violet = vec3(0.56, 0.10, 0.98);
    vec3 crisp_violet = vec3(0.76, 0.28, 1.00);

    vec3 col = mix(pitch_black, dark_violet, arms * (1.0 - inner_void * 0.82));
    col = mix(col, electric_violet, violet_ring * 0.92 + inner_ring * arms * 0.52);
    col += crisp_violet * violet_ring * (0.35 + 0.55 * u_collapse);

    float alpha = (inner_void * 0.96 + arms * 0.68 * (1.0 - r * 0.52) + violet_ring * 0.88) * outer_fade * u_intensity;
    ALBEDO = col;
    ALPHA = clamp(alpha, 0.0, 0.98);
}
"
            };
        }
    }

    private void BuildVortexLayers()
    {
        // 1. Pitch-black event horizon singularity sphere with glowing violet Fresnel rim
        _coreMat = new ShaderMaterial { Shader = _sharedCoreShader };
        _coreSphere = new MeshInstance3D
        {
            Name = "SingularityCoreSphere",
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Mesh = new SphereMesh
            {
                Radius = 1.0f,
                Height = 2.0f,
                RadialSegments = 28,
                Rings = 16,
                Material = _coreMat
            }
        };
        AddChild(_coreSphere);

        // 2a. Horizontal ground-plane swirling black-violet vortex circle (matches WorldBox top-down circle!)
        _groundDiscMat = new ShaderMaterial { Shader = _sharedVortexDiscShader };
        _groundVortexDisc = new MeshInstance3D
        {
            Name = "GroundVortexDisc",
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Mesh = new PlaneMesh
            {
                Size = new Vector2(2.0f, 2.0f),
                Material = _groundDiscMat
            }
        };
        AddChild(_groundVortexDisc);

        // 2b. Camera-facing swirling black-violet halo disc so the vortex spiral reads bold from isometric side angles too!
        _billboardDiscMat = new ShaderMaterial { Shader = _sharedVortexDiscShader };
        _billboardVortexDisc = new MeshInstance3D
        {
            Name = "BillboardVortexDisc",
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Mesh = new PlaneMesh
            {
                Size = new Vector2(2.0f, 2.0f),
                Material = _billboardDiscMat
            }
        };
        AddChild(_billboardVortexDisc);

        // 3. Razor-thin electric-violet annihilation perimeter ring
        _perimeterRingMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.58f, 0.12f, 0.98f, 0.95f),
            EmissionEnabled = true,
            Emission = new Color(0.52f, 0.08f, 0.96f),
            EmissionEnergyMultiplier = 3.8f
        };
        _perimeterRing = new MeshInstance3D
        {
            Name = "PerimeterAnnihilationRing",
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Mesh = new TorusMesh
            {
                InnerRadius = 0.965f,
                OuterRadius = 1.0f,
                Rings = 40,
                RingSegments = 8,
                Material = _perimeterRingMat
            }
        };
        AddChild(_perimeterRing);

        // 4. Deep rich violet OmniLight3D rim-lighting the newly carved void edges
        _voidLight = new OmniLight3D
        {
            Name = "AntimatterVioletLight",
            LightColor = new Color(0.56f, 0.12f, 0.98f),
            LightEnergy = 7.5f,
            OmniRange = _radiusMeters * 3.0f,
            OmniAttenuation = 1.4f,
            ShadowEnabled = false
        };
        AddChild(_voidLight);
    }

    private void BuildShrinkingVoidParticles()
    {
        // Pure jet-black unshaded void chunks that pop across the circular zone, spiral inward, and rapidly shrink to 0!
        var blackMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(0.008f, 0.002f, 0.018f, 1.0f)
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
            // Distribute richly around the outer perimeter & circular disk so shrinking black dots pop clearly!
            float rFrac = 0.34f + MathF.Pow((float)_rng.NextDouble(), 0.65f) * 0.96f;
            float baseR = _radiusMeters * rFrac;
            float height = ((float)_rng.NextDouble() * 2f - 1f) * _radiusMeters * 0.72f;
            float delay = (float)_rng.NextDouble() * 0.16f;
            float life = 0.34f + (float)_rng.NextDouble() * 0.42f;
            float baseSize = _radiusMeters * (0.075f + (float)_rng.NextDouble() * 0.095f);

            Vector3 axis = new Vector3(
                (float)_rng.NextDouble() * 2f - 1f,
                (float)_rng.NextDouble() * 2f - 1f,
                (float)_rng.NextDouble() * 2f - 1f);
            axis = axis.LengthSquared() > 1e-4f ? axis.Normalized() : Vector3.Up;

            _blackParticles[i] = new VoidParticle
            {
                StartOffset = new Vector3(MathF.Cos(angle) * baseR, height, MathF.Sin(angle) * baseR),
                BaseRadius = baseR,
                BaseAngle = angle,
                StartHeight = height,
                SwirlSpeed = 3.2f + (float)_rng.NextDouble() * 4.4f,
                DelaySec = delay,
                LifeSec = life,
                BaseSize = Math.Clamp(baseSize, 0.24f, 0.85f),
                SpinAxis = axis,
                SpinSpeed = 4.0f + (float)_rng.NextDouble() * 7.0f
            };
        }

        // Smaller electric-violet / lavender accent motes swirling right alongside the shrinking black particles
        var violetMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(0.86f, 0.46f, 1.0f, 1.0f),
            EmissionEnabled = true,
            Emission = new Color(0.76f, 0.28f, 1.0f),
            EmissionEnergyMultiplier = 3.8f
        };
        var violetMesh = new BoxMesh
        {
            Size = new Vector3(0.55f, 0.55f, 0.55f),
            Material = violetMat
        };

        _violetMultiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            InstanceCount = VioletParticleCount,
            Mesh = violetMesh
        };
        _violetParticlesNode = new MultiMeshInstance3D
        {
            Name = "ShrinkingVioletSparkParticles",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Multimesh = _violetMultiMesh
        };
        AddChild(_violetParticlesNode);

        _violetParticles = new VoidParticle[VioletParticleCount];
        for (int i = 0; i < VioletParticleCount; i++)
        {
            float angle = (float)_rng.NextDouble() * Mathf.Tau;
            float rFrac = 0.45f + (float)_rng.NextDouble() * 0.85f;
            float baseR = _radiusMeters * rFrac;
            float height = ((float)_rng.NextDouble() * 2f - 1f) * _radiusMeters * 0.65f;
            float delay = (float)_rng.NextDouble() * 0.14f;
            float life = 0.30f + (float)_rng.NextDouble() * 0.38f;
            float baseSize = _radiusMeters * (0.042f + (float)_rng.NextDouble() * 0.045f);

            Vector3 axis = new Vector3(
                (float)_rng.NextDouble() * 2f - 1f,
                (float)_rng.NextDouble() * 2f - 1f,
                (float)_rng.NextDouble() * 2f - 1f);
            axis = axis.LengthSquared() > 1e-4f ? axis.Normalized() : Vector3.Up;

            _violetParticles[i] = new VoidParticle
            {
                StartOffset = new Vector3(MathF.Cos(angle) * baseR, height, MathF.Sin(angle) * baseR),
                BaseRadius = baseR,
                BaseAngle = angle,
                StartHeight = height,
                SwirlSpeed = 4.5f + (float)_rng.NextDouble() * 5.2f,
                DelaySec = delay,
                LifeSec = life,
                BaseSize = Math.Clamp(baseSize, 0.14f, 0.45f),
                SpinAxis = axis,
                SpinSpeed = 6.0f + (float)_rng.NextDouble() * 8.0f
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
            QueueFree();
            return;
        }

        UpdateVisuals(_elapsed);
    }

    private void UpdateVisuals(float elapsed)
    {
        float u = Math.Clamp(elapsed / _durationSec, 0f, 1f);
        float coreRadius = AntimatterMath.EvaluateVortexCoreScale(elapsed, _radiusMeters, _durationSec);
        float rimIntensity = AntimatterMath.EvaluateVortexRimIntensity(elapsed, _durationSec);
        float collapsePhase = Math.Clamp((u - 0.58f) / 0.42f, 0f, 1f);

        // 1. Update pitch-black event-horizon sphere
        if (coreRadius > 0.015f)
        {
            _coreSphere.Visible = true;
            _coreSphere.Scale = Vector3.One * (coreRadius * 0.84f);
            _coreSphere.Rotation = new Vector3(elapsed * 1.4f, elapsed * 5.8f, elapsed * 0.9f);
            _coreMat.SetShaderParameter("u_time", elapsed);
            _coreMat.SetShaderParameter("u_rim_intensity", rimIntensity);
            _coreMat.SetShaderParameter("u_collapse", collapsePhase);
        }
        else
        {
            _coreSphere.Visible = false;
        }

        // 2. Update dual swirling black-violet vortex discs (horizontal + camera-facing)
        float discScale = coreRadius * 1.08f;
        float discIntensity = Math.Clamp(rimIntensity * (1f - collapsePhase * 0.35f), 0f, 1.30f);
        if (discScale > 0.02f && discIntensity > 0.02f)
        {
            _groundVortexDisc.Visible = true;
            // Clamp just above floor plane if center is near ground so there is zero Z-fighting
            float groundY = MathF.Max(-GlobalPosition.Y + 0.06f, -0.05f);
            _groundVortexDisc.Position = new Vector3(0f, groundY, 0f);
            _groundVortexDisc.Scale = new Vector3(discScale, 1f, discScale);
            _groundDiscMat.SetShaderParameter("u_time", elapsed);
            _groundDiscMat.SetShaderParameter("u_intensity", discIntensity);
            _groundDiscMat.SetShaderParameter("u_collapse", collapsePhase);

            // Face active camera so the crisp black-violet circular vortex reads head-on from any angle
            Camera3D? cam = GetViewport()?.GetCamera3D();
            if (cam != null && GodotObject.IsInstanceValid(cam))
            {
                _billboardVortexDisc.Visible = true;
                Vector3 toCam = (cam.GlobalPosition - GlobalPosition);
                if (toCam.LengthSquared() > 1e-4f)
                {
                    Vector3 upRef = MathF.Abs(toCam.Normalized().Y) > 0.95f ? Vector3.Forward : Vector3.Up;
                    Basis faceBasis = Basis.LookingAt(-toCam.Normalized(), upRef);
                    // PlaneMesh lies in XZ with +Y normal; rotate +90deg around X so plane normal faces camera
                    _billboardVortexDisc.GlobalBasis = faceBasis * new Basis(Vector3.Right, Mathf.Pi * 0.5f);
                }
                _billboardVortexDisc.Scale = new Vector3(discScale * 0.96f, 1f, discScale * 0.96f);
                _billboardDiscMat.SetShaderParameter("u_time", elapsed * 1.15f + 0.6f);
                _billboardDiscMat.SetShaderParameter("u_intensity", discIntensity * 0.94f);
                _billboardDiscMat.SetShaderParameter("u_collapse", collapsePhase);
            }
            else
            {
                _billboardVortexDisc.Visible = false;
            }
        }
        else
        {
            _groundVortexDisc.Visible = false;
            _billboardVortexDisc.Visible = false;
        }

        // 3. Expanding-then-snapping electric-violet annihilation boundary ring
        if (u < 0.68f)
        {
            _perimeterRing.Visible = true;
            float ringScale = u < 0.14f
                ? Mathf.Lerp(_radiusMeters * 0.30f, _radiusMeters * 1.06f, u / 0.14f)
                : Mathf.Lerp(_radiusMeters * 1.06f, _radiusMeters * 0.12f, MathF.Pow((u - 0.14f) / 0.54f, 1.55f));
            float ringAlpha = u < 0.14f
                ? 0.92f
                : Math.Clamp(1.0f - (u - 0.14f) / 0.54f, 0f, 1f) * 0.88f;
            float ringGroundY = MathF.Max(-GlobalPosition.Y + 0.09f, 0f);
            _perimeterRing.Position = new Vector3(0f, ringGroundY, 0f);
            _perimeterRing.Scale = new Vector3(ringScale, MathF.Max(0.25f, ringScale * 0.25f), ringScale);
            _perimeterRingMat.AlbedoColor = new Color(0.58f, 0.12f, 0.98f, ringAlpha);
            _perimeterRingMat.EmissionEnergyMultiplier = 3.8f * ringAlpha;
        }
        else
        {
            _perimeterRing.Visible = false;
        }

        // 4. Deep violet OmniLight3D pulse
        _voidLight.LightEnergy = MathF.Max(0f, 8.5f * rimIntensity * (1f - u * 0.45f));

        // 5. Update rapidly shrinking jet-black void particles + electric-violet spark motes
        UpdateParticleMultiMesh(_blackMultiMesh, _blackParticles, elapsed);
        UpdateParticleMultiMesh(_violetMultiMesh, _violetParticles, elapsed);
    }

    private void UpdateParticleMultiMesh(MultiMesh mm, VoidParticle[] particles, float elapsed)
    {
        for (int i = 0; i < particles.Length; i++)
        {
            ref readonly VoidParticle p = ref particles[i];
            float localT = elapsed - p.DelaySec;
            if (localT < 0f || localT >= p.LifeSec)
            {
                mm.SetInstanceTransform(i, new Transform3D(Basis.Identity.Scaled(Vector3.Zero), Vector3.Zero));
                continue;
            }

            float age = localT / p.LifeSec;
            float scaleNorm = AntimatterMath.EvaluateShrinkingParticleScale(age);
            if (scaleNorm <= 0.01f)
            {
                mm.SetInstanceTransform(i, new Transform3D(Basis.Identity.Scaled(Vector3.Zero), Vector3.Zero));
                continue;
            }

            // Spiral rapidly inward toward the singularity center while shrinking to nothing!
            float pull = MathF.Pow(age, 1.35f);
            float r = p.BaseRadius * MathF.Max(0.02f, 1.0f - pull * 0.88f);
            float theta = p.BaseAngle + p.SwirlSpeed * localT;
            float y = p.StartHeight * (1.0f - pull * 0.82f);

            // Prevent particles from clipping below arena floor Y = 0
            float minLocalY = -GlobalPosition.Y + 0.08f;
            if (y < minLocalY) y = minLocalY;

            Vector3 pos = new(MathF.Cos(theta) * r, y, MathF.Sin(theta) * r);
            float worldSize = p.BaseSize * scaleNorm;
            Basis basis = new Basis(p.SpinAxis, p.SpinSpeed * localT).Scaled(Vector3.One * worldSize);
            mm.SetInstanceTransform(i, new Transform3D(basis, pos));
        }
    }
}
