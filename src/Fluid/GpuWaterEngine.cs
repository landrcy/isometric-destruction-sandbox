using System;
using System.Runtime.InteropServices;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;
using Godot.Collections;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Fluid;

/// <summary>
/// Engine 2: Realistic GPU Compute Particle Fluid Water (Macklin &amp; Muller PBF/SPH)
/// + True Multi-Pass Screen-Space Fluid Rendering (SSFR) Continuous Liquid Pipeline:
///   Pass 1A (<c>water_ssfr_depth.gdshader</c>): HDR 18-bit sphere depth + hardware Z-buffer
///   Pass 1B (<c>water_ssfr_thickness.gdshader</c>): Half-res HDR additive volume thickness + foam + speed
///   Pass 2  (<c>water_ssfr_blur.gdshader</c>): 2-pass separable narrow-range bilateral depth smoothing
///   Pass 3  (<c>water_ssfr_composite.gdshader</c>): Full-screen smooth world normal reconstruction,
///           exact scene occlusion, refraction, Beer-Lambert absorption, Fresnel sky reflection,
///           directional sun specular, and turbulent white foam crests (works in both Telephoto
///           Perspective and True Orthographic camera modes across all 3 lighting moods!).
/// Runs GLSL 450 compute pipelines on a dedicated Godot 4 Forward+ local <see cref="RenderingDevice"/>
/// and automatically falls back to <see cref="FluidSpatialCore"/> when running headless/dummy.
/// </summary>
public partial class GpuWaterEngine : Node3D, IFluidWaterEngine
{
    private const int MaxParticles = 60000;
    private const int WorkgroupSize = 64;
    private const int TotalCells = FluidSpatialCore.TotalCells; // 64 * 32 * 64 = 131,072
    private const float RewindEvapDurationSec = 0.5f;
    private const int MultiMeshFloatsPerInstance = 16; // 12 (3x4 Transform3D) + 4 (CustomData)

    private const string HashShaderPath = "res://assets/shaders/water_hash.glsl";
    private const string PbfShaderPath = "res://assets/shaders/water_pbf_solve.glsl";
    private const string IntegrateShaderPath = "res://assets/shaders/water_integrate_collide.glsl";

    private const string DepthShaderPath = "res://assets/shaders/water_ssfr_depth.gdshader";
    private const string ThickShaderPath = "res://assets/shaders/water_ssfr_thickness.gdshader";
    private const string BlurShaderPath = "res://assets/shaders/water_ssfr_blur.gdshader";
    private const string CompositeShaderPath = "res://assets/shaders/water_ssfr_composite.gdshader";

    private readonly FluidSpatialCore _cpuCore = new(MaxParticles);
    private WaterToolConfig _waterToolConfig = new();
    private ElementalConfig _elementalConfig = new();

    // Local Vulkan RenderingDevice compute pipeline resources
    private RenderingDevice? _rd;
    private bool _gpuReady;
    private Rid _shaderHash;
    private Rid _shaderPbf;
    private Rid _shaderIntegrate;
    private Rid _pipeHash;
    private Rid _pipePbf;
    private Rid _pipeIntegrate;
    private Rid _uboSimParams;
    private Rid _ssboPosLife;
    private Rid _ssboPredPos;
    private Rid _ssboVelFoam;
    private Rid _ssboLambdaDelta;
    private Rid _ssboCellHead;
    private Rid _ssboParticleNext;
    private Rid _ssboOccupancy;
    private Rid _uniformSetHash;
    private Rid _uniformSetPbf;
    private Rid _uniformSetIntegrate;

    // GPU host mirror buffers (zero-GC pre-allocated)
    private readonly float[] _gpuPosLife = new float[MaxParticles * 4];
    private readonly float[] _gpuPredPos = new float[MaxParticles * 4];
    private readonly float[] _gpuVelFoam = new float[MaxParticles * 4];
    private readonly float[] _uboFloats = new float[32]; // 128 bytes std140 SimParams
    private readonly uint[] _pushConsts = new uint[4];   // 16 bytes push_constant
    private readonly NumVec3[] _couplingPos = new NumVec3[MaxParticles];
    private readonly NumVec3[] _couplingVel = new NumVec3[MaxParticles];
    private readonly float[] _couplingLife = new float[MaxParticles];
    private readonly FluidCouplingSample[] _couplingSamples = new FluidCouplingSample[48];
    private readonly Vector3[] _digitizeHits = new Vector3[4];

    private int _gpuHighWater;
    private int _gpuAliveCount;
    private int _gpuEvictCursor;
    private int _gpuDirtyStart = int.MaxValue;
    private int _gpuDirtyEnd = -1;
    private int _gpuFrameCounter;
    private bool _gpuEvaporating;
    private float _gpuEvapElapsed;
    private bool _hasPendingBlast;
    private BlastEvent _pendingBlast;
    private bool _occupancyInitialized;
    private uint _spawnRng = 0x517CC1B7u;

    // Shared MultiMesh updated once per tick & rendered in both Depth + Thickness SubViewports
    private MultiMesh? _sharedMultiMesh;
    private float[] _mmBuffer = System.Array.Empty<float>();
    private int _mmCapacity;

    // Multi-Pass SSFR SubViewport Pipeline
    private bool _ssfrReady;
    private SubViewport? _vpDepth;
    private SubViewport? _vpThick;
    private SubViewport? _vpBlurH1;
    private SubViewport? _vpBlurV1;
    private SubViewport? _vpBlurH2;
    private SubViewport? _vpBlurV2;
    private Camera3D? _camDepth;
    private Camera3D? _camThick;
    private MultiMeshInstance3D? _mmDepthInstance;
    private MultiMeshInstance3D? _mmThickInstance;
    private ColorRect? _rectBlurH1;
    private ColorRect? _rectBlurV1;
    private ColorRect? _rectBlurH2;
    private ColorRect? _rectBlurV2;
    private MeshInstance3D? _compositeQuad;

    private ShaderMaterial? _matDepth;
    private ShaderMaterial? _matThick;
    private ShaderMaterial? _matBlurH1;
    private ShaderMaterial? _matBlurV1;
    private ShaderMaterial? _matBlurH2;
    private ShaderMaterial? _matBlurV2;
    private ShaderMaterial? _matComposite;

    private Vector2I _lastViewportSize = Vector2I.Zero;
    private float _ssfrResScale = 1.0f;
    private bool _useSecondBlurPass = true;
    private float _currentEvapAlpha = 1.0f;
    private float _steamBurstCooldown;
    private float _digitizeCooldown;

    public bool IsUsingGpuCompute => _gpuReady;
    public bool IsUsingSsfrPipeline => _ssfrReady;
    public FluidSpatialCore CpuCore => _cpuCore;

    public int ActiveParticleCount => _gpuReady ? _gpuAliveCount : _cpuCore.ActiveCount;

    public override void _Ready()
    {
        Name = "GpuWaterEngine";
        // Run _Process AFTER IsoCameraRig so SSFR SubViewport cameras sync with 0-frame lag
        ProcessPriority = 50;
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;

        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.FluidWater = this;
            SandboxServices.Instance.LightingPresetChanged += OnLightingPresetChanged;
            _elementalConfig = SandboxServices.Instance.Catalog.Atmosphere;
            _waterToolConfig = SandboxServices.Instance.Catalog.Tools.Water;
            _cpuCore.ApplyElementalConfig(_elementalConfig, _waterToolConfig);
        }

        InitializeSsfrPipeline();
        InitializeGpuCompute();

        if (SandboxServices.Instance != null)
        {
            var eff = SandboxServices.Instance.GetCurrentEffectiveQuality();
            ApplyQualityPreset(eff, SandboxServices.Instance.Governor.IsThrottling);
            SyncLightingMoodUniforms();
        }
        else
        {
            EnsureMultiMeshCapacity(_cpuCore.ActiveCap);
        }

        GD.Print($"[GpuWaterEngine] Backend={(_gpuReady ? "GPU_COMPUTE" : "CPU_FALLBACK")} SSFR={(_ssfrReady ? "MULTIPASS_SSFR" : "HEADLESS_OFF")} (ActiveCap={_cpuCore.ActiveCap}, SolverIters={_cpuCore.SolverIterations})");
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.LightingPresetChanged -= OnLightingPresetChanged;
            if (ReferenceEquals(SandboxServices.Instance.FluidWater, this))
                SandboxServices.Instance.FluidWater = null;
        }
        DisposeGpuResources();
    }

    public override void _Process(double delta)
    {
        if (!_ssfrReady) return;

        bool hasWater = ActiveParticleCount > 0 && _currentEvapAlpha > 0.01f;
        UpdateSsfrActiveState(hasWater);
        if (!hasWater) return;

        SyncSsfrViewportSizes();
        SyncSsfrCamerasAndDepthRange();
        SyncLightingMoodUniforms();
    }

    private float _gpuWaterStepAccum;
    private const float GpuWaterStepInterval = 1.0f / 30.0f;

    public override void _PhysicsProcess(double delta)
    {
        float dt = Mathf.Clamp((float)delta, 1f / 240f, 1f / 20f);
        _steamBurstCooldown = Mathf.Max(0f, _steamBurstCooldown - dt);
        _digitizeCooldown = Mathf.Max(0f, _digitizeCooldown - dt);

        if (SandboxServices.Instance?.ElementalFire != null)
        {
            var w = SandboxServices.Instance.ElementalFire.CurrentWind;
            _cpuCore.WindVelocity = new NumVec3(w.X, w.Y, w.Z);
        }

        if (_gpuReady)
        {
            bool hasDirtySpawns = _gpuDirtyEnd >= _gpuDirtyStart;
            if (_gpuHighWater == 0 && !hasDirtySpawns && !_gpuEvaporating)
            {
                _gpuWaterStepAccum = 0f;
                return;
            }

            _gpuWaterStepAccum += dt;
            if (_gpuWaterStepAccum < GpuWaterStepInterval && !hasDirtySpawns && !_hasPendingBlast)
                return;

            float stepDt = Mathf.Clamp(_gpuWaterStepAccum, 1f / 60f, 1f / 24f);
            _gpuWaterStepAccum = 0f;
            SyncOccupancyIfDirty();
            StepGpu(stepDt);
        }
        else
        {
            SyncOccupancyIfDirty();
            StepCpuFallback(dt);
        }
    }

    // -------------------------------------------------------------------------
    // IFluidWaterEngine API
    // -------------------------------------------------------------------------

    public void EmitHoseStream(Vector3 origin, Vector3 velocity, int count)
    {
        if (count <= 0) return;

        if (!_gpuReady)
        {
            _cpuCore.EmitHoseStream(ToNum(origin), ToNum(velocity), count);
            return;
        }

        int cap = _cpuCore.ActiveCap;
        if (cap <= 0) return;

        if (_gpuEvaporating)
        {
            _gpuEvaporating = false;
            _gpuEvapElapsed = 0f;
            SetEvapAlphaUniforms(1.0f);
        }

        NumVec3 nOrigin = ToNum(origin);
        NumVec3 nVel = ToNum(velocity);
        float speed = nVel.Length();
        NumVec3 dir = speed > 1e-3f ? nVel / speed : NumVec3.UnitZ;
        NumVec3 upRef = MathF.Abs(dir.Y) < 0.9f ? NumVec3.UnitY : NumVec3.UnitX;
        NumVec3 right = NumVec3.Normalize(NumVec3.Cross(dir, upRef));
        NumVec3 up = NumVec3.Normalize(NumVec3.Cross(right, dir));

        float nozzleRadius = 0.24f;
        float streamLength = MathF.Min(speed * 0.018f, 0.85f);
        float spread = 0.05f * speed;

        for (int i = 0; i < count; i++)
        {
            float angle = NextSpawnFloat() * MathF.Tau;
            float rad = MathF.Sqrt(NextSpawnFloat()) * nozzleRadius;
            float along = NextSpawnFloat() * streamLength;

            NumVec3 p = nOrigin + (right * MathF.Cos(angle) + up * MathF.Sin(angle)) * rad + dir * along;
            NumVec3 v = nVel
                + right * ((NextSpawnFloat() - 0.5f) * spread)
                + up * ((NextSpawnFloat() - 0.5f) * spread);

            InsertGpuParticle(p, v, foam: 0.55f);
        }
    }

    public void EmitFloodBurst(Vector3 origin, int count, float radius)
    {
        if (count <= 0) return;

        if (!_gpuReady)
        {
            _cpuCore.EmitFloodBurst(ToNum(origin), count, radius);
            return;
        }

        int cap = _cpuCore.ActiveCap;
        if (cap <= 0) return;

        if (_gpuEvaporating)
        {
            _gpuEvaporating = false;
            _gpuEvapElapsed = 0f;
            SetEvapAlphaUniforms(1.0f);
        }

        NumVec3 nOrigin = ToNum(origin);
        float halfPlate = _cpuCore.BaseplateHalfSize;
        float horizRadius = Math.Clamp(radius * 0.62f, 0.55f, 2.25f);
        float targetVol = count / MathF.Max(_cpuCore.RestDensity, 1.0f);
        float columnHeight = Math.Clamp(targetVol / (MathF.PI * horizRadius * horizRadius), 0.9f, 3.6f);

        for (int i = 0; i < count; i++)
        {
            float angle = NextSpawnFloat() * MathF.Tau;
            float radialNorm = MathF.Sqrt(NextSpawnFloat());
            float hFrac = NextSpawnFloat() * 2.0f - 1.0f;
            float domeProfile = MathF.Sqrt(MathF.Max(0.28f, 1.0f - 0.45f * hFrac * hFrac));
            float r = radialNorm * horizRadius * domeProfile;

            NumVec3 p = nOrigin + new NumVec3(
                MathF.Cos(angle) * r,
                hFrac * (columnHeight * 0.5f),
                MathF.Sin(angle) * r);

            if (p.Y < FluidSpatialCore.ParticleCollisionRadius + 0.05f &&
                MathF.Abs(p.X) <= halfPlate &&
                MathF.Abs(p.Z) <= halfPlate)
            {
                p.Y = FluidSpatialCore.ParticleCollisionRadius + 0.05f + NextSpawnFloat() * 0.35f;
            }

            NumVec3 v = new(
                MathF.Cos(angle) * radialNorm * 0.45f,
                -4.2f + hFrac * 0.4f,
                MathF.Sin(angle) * radialNorm * 0.45f);
            InsertGpuParticle(p, v, foam: 0.38f);
        }
    }

    public void ApplyBlastImpulse(BlastEvent blast)
    {
        if (!_gpuReady)
        {
            _cpuCore.ApplyBlastImpulse(blast);
            return;
        }

        if (_gpuHighWater == 0) return;

        if (!_hasPendingBlast || blast.Impulse >= _pendingBlast.Impulse)
        {
            _pendingBlast = blast;
            _hasPendingBlast = true;
        }
    }

    public void BeginRewindEvaporation()
    {
        if (!_gpuReady)
        {
            _cpuCore.BeginRewindEvaporation(RewindEvapDurationSec);
            return;
        }

        if (_gpuHighWater == 0)
        {
            _gpuEvaporating = false;
            _gpuEvapElapsed = 0f;
            SetEvapAlphaUniforms(1.0f);
            return;
        }

        _gpuEvaporating = true;
        _gpuEvapElapsed = 0f;
    }

    public void ClearAllWater()
    {
        _cpuCore.ClearAllWater();

        _gpuHighWater = 0;
        _gpuAliveCount = 0;
        _gpuEvictCursor = 0;
        _gpuDirtyStart = int.MaxValue;
        _gpuDirtyEnd = -1;
        _gpuEvaporating = false;
        _gpuEvapElapsed = 0f;
        _hasPendingBlast = false;

        if (_sharedMultiMesh != null)
        {
            _sharedMultiMesh.VisibleInstanceCount = 0;
        }
        SetEvapAlphaUniforms(1.0f);
        UpdateSsfrActiveState(false);
    }

    public void ApplyQualityPreset(QualityPreset preset, bool governorThrottled)
    {
        _cpuCore.ApplyQualityPreset(preset, governorThrottled);

        int cap = _cpuCore.ActiveCap;
        if (_gpuHighWater > cap)
        {
            _gpuHighWater = cap;
            _gpuAliveCount = Math.Min(_gpuAliveCount, cap);
            _gpuEvictCursor %= Math.Max(1, cap);
        }

        EnsureMultiMeshCapacity(cap);

        _ssfrResScale = preset.Tier switch
        {
            QualityTier.Low => 0.65f,
            QualityTier.Medium => 0.80f,
            _ => 1.0f
        };
        _useSecondBlurPass = preset.WaterBlurPasses >= 2;

        if (_matComposite != null)
        {
            _matComposite.SetShaderParameter("u_enable_refraction", preset.WaterRefraction ? 1.0f : 0.0f);
            bool enableFoam = preset.WaterFoam || preset.Tier >= QualityTier.High;
            _matComposite.SetShaderParameter("u_enable_foam", enableFoam ? 1.0f : 0.0f);
            _matComposite.SetShaderParameter("u_enable_caustics", preset.WaterCaustics ? 1.0f : 0.0f);

            var depthSource = (_useSecondBlurPass && _vpBlurV2 != null)
                ? _vpBlurV2.GetTexture()
                : _vpBlurV1?.GetTexture();
            if (depthSource != null)
            {
                _matComposite.SetShaderParameter("u_fluid_depth_tex", depthSource);
            }
        }

        _lastViewportSize = Vector2I.Zero; // trigger resolution sync next frame
    }

    public void ApplyElementalConfig(ElementalConfig cfg, WaterToolConfig toolCfg)
    {
        int prevPlate = (int)MathF.Round(_cpuCore.BaseplateHalfSize * 2f);
        _elementalConfig = cfg;
        _waterToolConfig = toolCfg;
        _cpuCore.ApplyElementalConfig(cfg, toolCfg);
        SyncLightingMoodUniforms();

        if (cfg.BaseplateSizeMeters != prevPlate)
        {
            _occupancyInitialized = false;
            if (SandboxServices.Instance?.Structural != null)
            {
                SandboxServices.Instance.Structural.OccupancyDirty = true;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Multi-Pass Offscreen SSFR Pipeline Setup
    // -------------------------------------------------------------------------

    private void InitializeSsfrPipeline()
    {
        _ssfrReady = false;

        var quadMesh = new QuadMesh { Size = new Vector2(1.0f, 1.0f) };
        _sharedMultiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = false,
            UseCustomData = true,
            Mesh = quadMesh,
            InstanceCount = 0,
            VisibleInstanceCount = 0
        };

        // Headless / dummy driver has no Vulkan framebuffer — skip offscreen SubViewports cleanly
        if (RenderingServer.GetRenderingDevice() == null ||
            string.Equals(DisplayServer.GetName(), "headless", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var depthShader = LoadShaderSafe(DepthShaderPath);
        var thickShader = LoadShaderSafe(ThickShaderPath);
        var blurShader = LoadShaderSafe(BlurShaderPath);
        var compShader = LoadShaderSafe(CompositeShaderPath);

        if (depthShader == null || thickShader == null || blurShader == null || compShader == null)
        {
            GD.PushWarning("[GpuWaterEngine] Missing one or more SSFR shaders; SSFR rendering disabled.");
            return;
        }

        _matDepth = new ShaderMaterial { Shader = depthShader };
        _matThick = new ShaderMaterial { Shader = thickShader };
        _matBlurH1 = new ShaderMaterial { Shader = blurShader };
        _matBlurV1 = new ShaderMaterial { Shader = blurShader };
        _matBlurH2 = new ShaderMaterial { Shader = blurShader };
        _matBlurV2 = new ShaderMaterial { Shader = blurShader };
        _matComposite = new ShaderMaterial
        {
            Shader = compShader,
            // Composite cleanly ABOVE ground scorches (-2), fuel puddles (-1), and infinite hologram grid (0),
            // and cleanly BELOW 3D volumetric fire/smoke/steam (6) and micro-embers (7)!
            RenderPriority = 3
        };

        Vector2I initSize = new(1280, 720);
        Vector2I halfSize = new(640, 360);

        // Pass 1A: 3D Sphere Depth SubViewport (HDR RGBA16F, hardware Z-buffer, own World3D)
        _vpDepth = Create3DSsfrViewport("SsfrDepthViewport", initSize, out _camDepth);
        _mmDepthInstance = new MultiMeshInstance3D
        {
            Name = "SsfrDepthMultiMesh",
            Multimesh = _sharedMultiMesh,
            MaterialOverride = _matDepth,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            ExtraCullMargin = 128.0f,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        _vpDepth.AddChild(_mmDepthInstance);
        AddChild(_vpDepth);

        // Pass 1B: 3D Additive Thickness + Foam + Speed SubViewport (half-res HDR RGBA16F)
        _vpThick = Create3DSsfrViewport("SsfrThicknessViewport", halfSize, out _camThick);
        _mmThickInstance = new MultiMeshInstance3D
        {
            Name = "SsfrThicknessMultiMesh",
            Multimesh = _sharedMultiMesh,
            MaterialOverride = _matThick,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            ExtraCullMargin = 128.0f,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        _vpThick.AddChild(_mmThickInstance);
        AddChild(_vpThick);

        // Pass 2A–2D: 2-Iteration Separable Narrow-Range Bilateral Depth Smoothing (HDR RGBA16F)
        _vpBlurH1 = Create2DBlurViewport("SsfrBlurH1", initSize, _matBlurH1, _vpDepth.GetTexture(), new Vector2(1f, 0f), out _rectBlurH1);
        AddChild(_vpBlurH1);

        _vpBlurV1 = Create2DBlurViewport("SsfrBlurV1", initSize, _matBlurV1, _vpBlurH1.GetTexture(), new Vector2(0f, 1f), out _rectBlurV1);
        AddChild(_vpBlurV1);

        _vpBlurH2 = Create2DBlurViewport("SsfrBlurH2", initSize, _matBlurH2, _vpBlurV1.GetTexture(), new Vector2(1f, 0f), out _rectBlurH2);
        AddChild(_vpBlurH2);

        _vpBlurV2 = Create2DBlurViewport("SsfrBlurV2", initSize, _matBlurV2, _vpBlurH2.GetTexture(), new Vector2(0f, 1f), out _rectBlurV2);
        AddChild(_vpBlurV2);

        // Pass 3: Full-Screen Liquid Composite Quad in main 3D scene
        _matComposite.SetShaderParameter("u_fluid_depth_tex", _vpBlurV2.GetTexture());
        _matComposite.SetShaderParameter("u_fluid_thick_tex", _vpThick.GetTexture());

        var fullQuad = new QuadMesh
        {
            Size = new Vector2(2.0f, 2.0f),
            Material = _matComposite
        };
        _compositeQuad = new MeshInstance3D
        {
            Name = "SsfrCompositeQuad",
            Mesh = fullQuad,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            ExtraCullMargin = 16384.0f,
            IgnoreOcclusionCulling = true,
            Visible = false,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_compositeQuad);

        _ssfrReady = true;
        SetEvapAlphaUniforms(1.0f);
        UpdateSsfrActiveState(false);
    }

    private static Shader? LoadShaderSafe(string path)
    {
        return ResourceLoader.Exists(path) ? ResourceLoader.Load<Shader>(path) : null;
    }

    private static SubViewport Create3DSsfrViewport(string name, Vector2I size, out Camera3D cam)
    {
        var vp = new SubViewport
        {
            Name = name,
            Size = size,
            OwnWorld3D = true,
            TransparentBg = true,
            UseHdr2D = true,
            Msaa3D = Viewport.Msaa.Disabled,
            GuiDisableInput = true,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled
        };

        // Pure linear un-tonemapped environment so RGBA16F depth & thickness suffer zero gamma distortion
        var linearEnv = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Color,
            BackgroundColor = new Color(0f, 0f, 0f, 0f),
            TonemapMode = Godot.Environment.ToneMapper.Linear,
            TonemapExposure = 1.0f,
            GlowEnabled = false,
            SsaoEnabled = false,
            SsilEnabled = false,
            FogEnabled = false
        };
        var worldEnv = new WorldEnvironment
        {
            Name = "LinearSsfrEnv",
            Environment = linearEnv
        };
        vp.AddChild(worldEnv);

        cam = new Camera3D
        {
            Name = "SsfrCamera",
            Current = true,
            Near = 0.1f,
            Far = 600.0f,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        vp.AddChild(cam);
        return vp;
    }

    private static SubViewport Create2DBlurViewport(
        string name,
        Vector2I size,
        ShaderMaterial mat,
        Texture2D inputTex,
        Vector2 dir,
        out ColorRect rect)
    {
        var vp = new SubViewport
        {
            Name = name,
            Size = size,
            Disable3D = true,
            TransparentBg = true,
            UseHdr2D = true,
            Msaa2D = Viewport.Msaa.Disabled,
            GuiDisableInput = true,
            CanvasItemDefaultTextureFilter = Viewport.DefaultCanvasItemTextureFilter.Nearest,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled
        };

        mat.SetShaderParameter("u_depth_tex", inputTex);
        mat.SetShaderParameter("u_blur_dir", dir);

        rect = new ColorRect
        {
            Name = "BlurQuad",
            Position = Vector2.Zero,
            Size = new Vector2(size.X, size.Y),
            Color = Colors.White,
            Material = mat,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        vp.AddChild(rect);
        return vp;
    }

    private void UpdateSsfrActiveState(bool active)
    {
        if (!_ssfrReady) return;

        var mode = active ? SubViewport.UpdateMode.Always : SubViewport.UpdateMode.Disabled;
        var secondMode = (active && _useSecondBlurPass) ? SubViewport.UpdateMode.Always : SubViewport.UpdateMode.Disabled;

        if (_vpDepth != null) _vpDepth.RenderTargetUpdateMode = mode;
        if (_vpThick != null) _vpThick.RenderTargetUpdateMode = mode;
        if (_vpBlurH1 != null) _vpBlurH1.RenderTargetUpdateMode = mode;
        if (_vpBlurV1 != null) _vpBlurV1.RenderTargetUpdateMode = mode;
        if (_vpBlurH2 != null) _vpBlurH2.RenderTargetUpdateMode = secondMode;
        if (_vpBlurV2 != null) _vpBlurV2.RenderTargetUpdateMode = secondMode;

        if (_compositeQuad != null)
        {
            _compositeQuad.Visible = active;
        }
    }

    private void SyncSsfrViewportSizes()
    {
        var mainVp = GetViewport();
        if (mainVp == null) return;

        Vector2 visibleSize = mainVp.GetVisibleRect().Size;
        int baseW = Math.Clamp((int)MathF.Round(visibleSize.X * _ssfrResScale), 320, 2560);
        int baseH = Math.Clamp((int)MathF.Round(visibleSize.Y * _ssfrResScale), 180, 1440);
        Vector2I target = new(baseW, baseH);
        if (target == _lastViewportSize) return;

        _lastViewportSize = target;
        Vector2I half = new(Math.Max(160, baseW / 2), Math.Max(90, baseH / 2));
        Vector2 targetF = new(baseW, baseH);

        if (_vpDepth != null) _vpDepth.Size = target;
        if (_vpThick != null) _vpThick.Size = half;

        void ResizeBlur(SubViewport? vp, ColorRect? rect)
        {
            if (vp != null) vp.Size = target;
            if (rect != null) rect.Size = targetF;
        }

        ResizeBlur(_vpBlurH1, _rectBlurH1);
        ResizeBlur(_vpBlurV1, _rectBlurV1);
        ResizeBlur(_vpBlurH2, _rectBlurH2);
        ResizeBlur(_vpBlurV2, _rectBlurV2);
    }

    private void SyncSsfrCamerasAndDepthRange()
    {
        Camera3D? mainCam = SandboxServices.Instance?.Camera?.Camera ?? GetViewport()?.GetCamera3D();
        if (mainCam == null) return;

        void MirrorCamera(Camera3D? dst)
        {
            if (dst == null) return;
            dst.GlobalTransform = mainCam.GlobalTransform;
            dst.Projection = mainCam.Projection;
            dst.Fov = mainCam.Fov;
            dst.Size = mainCam.Size;
            dst.Near = mainCam.Near;
            dst.Far = mainCam.Far;
            dst.HOffset = mainCam.HOffset;
            dst.VOffset = mainCam.VOffset;
            dst.KeepAspect = mainCam.KeepAspect;
        }

        MirrorCamera(_camDepth);
        MirrorCamera(_camThick);

        // Compute focus distance along camera forward to ground level (Y = 2m) so 18-bit linear depth
        // encoding stays centered on the scene with ~0.48mm precision at ANY zoom & lens mode!
        Vector3 camPos = mainCam.GlobalPosition;
        Vector3 camFwd = -mainCam.GlobalBasis.Z;
        float focusDist = 180.0f;
        if (camFwd.Y < -0.05f)
        {
            focusDist = Mathf.Clamp((2.0f - camPos.Y) / camFwd.Y, 18.0f, 480.0f);
        }
        else
        {
            focusDist = Mathf.Clamp(camPos.Length(), 18.0f, 480.0f);
        }

        float depthRange = 128.0f;
        float depthMin = Mathf.Max(0.5f, focusDist - depthRange * 0.5f);

        // Adapt bilateral filter pixel radius to screen-space droplet size so spheres always fuse seamlessly
        float visibleWorldH = mainCam.Projection == Camera3D.ProjectionType.Orthogonal
            ? Mathf.Max(mainCam.Size, 6.0f)
            : Mathf.Max(2.0f * focusDist * Mathf.Tan(Mathf.DegToRad(mainCam.Fov * 0.5f)), 6.0f);
        float pxPerMeter = _lastViewportSize.Y / visibleWorldH;
        float blurRadius1 = Mathf.Clamp(pxPerMeter * 0.68f, 6.0f, 16.0f);
        float blurRadius2 = Mathf.Clamp(pxPerMeter * 0.50f, 4.0f, 12.0f);

        _matDepth?.SetShaderParameter("u_depth_min", depthMin);
        _matDepth?.SetShaderParameter("u_depth_range", depthRange);

        void UpdateBlurParams(ShaderMaterial? mat, float radiusPx, float thresholdM)
        {
            if (mat == null) return;
            mat.SetShaderParameter("u_depth_min", depthMin);
            mat.SetShaderParameter("u_depth_range", depthRange);
            mat.SetShaderParameter("u_blur_radius_px", radiusPx);
            mat.SetShaderParameter("u_bilateral_threshold", thresholdM);
        }

        UpdateBlurParams(_matBlurH1, blurRadius1, 1.45f);
        UpdateBlurParams(_matBlurV1, blurRadius1, 1.45f);
        UpdateBlurParams(_matBlurH2, blurRadius2, 1.15f);
        UpdateBlurParams(_matBlurV2, blurRadius2, 1.15f);

        _matComposite?.SetShaderParameter("u_depth_min", depthMin);
        _matComposite?.SetShaderParameter("u_depth_range", depthRange);
    }

    private void OnLightingPresetChanged(LightingPresetKind _)
    {
        SyncLightingMoodUniforms();
    }

    private void SyncLightingMoodUniforms()
    {
        if (_matComposite == null) return;

        var services = SandboxServices.Instance;
        var preset = services?.Catalog.Atmosphere.LightingPreset ?? LightingPresetKind.DaylightPhotoStudio;

        Vector3 sunDir = new Vector3(0.45f, 0.72f, 0.52f).Normalized();
        Color sunColor = new(1.0f, 0.97f, 0.92f);
        float sunEnergy = 1.65f;

        if (services?.StudioSun != null)
        {
            // DirectionalLight3D shines along -Basis.Z, so vector TOWARD the sun is +Basis.Z
            sunDir = services.StudioSun.GlobalBasis.Z.Normalized();
            sunColor = services.StudioSun.LightColor;
            sunEnergy = services.StudioSun.LightEnergy;
        }

        Color skyZenith, skyHorizon, ambientColor;
        float ambientEnergy, holodeckMode;

        switch (preset)
        {
            case LightingPresetKind.GoldenHourCinematic:
                skyZenith = new Color(0.22f, 0.34f, 0.58f);
                skyHorizon = new Color(0.96f, 0.65f, 0.40f);
                ambientColor = new Color(0.88f, 0.74f, 0.62f);
                ambientEnergy = 0.36f;
                holodeckMode = 0.0f;
                break;
            case LightingPresetKind.DarkHolodeck:
                skyZenith = new Color(0.04f, 0.08f, 0.16f);
                skyHorizon = new Color(0.09f, 0.24f, 0.36f);
                ambientColor = new Color(0.32f, 0.68f, 0.86f);
                ambientEnergy = 0.34f;
                holodeckMode = 1.0f;
                break;
            default: // DaylightPhotoStudio
                skyZenith = new Color(0.36f, 0.60f, 0.88f);
                skyHorizon = new Color(0.84f, 0.91f, 0.97f);
                ambientColor = new Color(0.80f, 0.86f, 0.94f);
                ambientEnergy = 0.44f;
                holodeckMode = 0.0f;
                break;
        }

        _matComposite.SetShaderParameter("u_sun_dir", sunDir);
        _matComposite.SetShaderParameter("u_sun_color", sunColor);
        _matComposite.SetShaderParameter("u_sun_energy", sunEnergy);
        _matComposite.SetShaderParameter("u_sky_zenith", skyZenith);
        _matComposite.SetShaderParameter("u_sky_horizon", skyHorizon);
        _matComposite.SetShaderParameter("u_ambient_color", ambientColor);
        _matComposite.SetShaderParameter("u_ambient_energy", ambientEnergy);
        _matComposite.SetShaderParameter("u_holodeck_mode", holodeckMode);
    }

    private void SetEvapAlphaUniforms(float alpha)
    {
        _currentEvapAlpha = Mathf.Clamp(alpha, 0.0f, 1.0f);
        _matDepth?.SetShaderParameter("u_evap_alpha", _currentEvapAlpha);
        _matThick?.SetShaderParameter("u_evap_alpha", _currentEvapAlpha);
        _matComposite?.SetShaderParameter("u_evap_alpha", _currentEvapAlpha);
    }

    private void EnsureMultiMeshCapacity(int capacity)
    {
        int clamped = Math.Clamp(capacity, 64, MaxParticles);
        if (_sharedMultiMesh == null || _mmCapacity == clamped) return;

        _mmCapacity = clamped;
        _sharedMultiMesh.InstanceCount = clamped;
        _sharedMultiMesh.VisibleInstanceCount = Math.Min(_sharedMultiMesh.VisibleInstanceCount, clamped);
        _mmBuffer = new float[clamped * MultiMeshFloatsPerInstance];
    }

    // -------------------------------------------------------------------------
    // Godot 4 Forward+ Local RenderingDevice Compute Initialization
    // -------------------------------------------------------------------------

    private void InitializeGpuCompute()
    {
        _gpuReady = false;

        if (RenderingServer.GetRenderingDevice() == null)
        {
            return;
        }

        try
        {
            _rd = RenderingServer.CreateLocalRenderingDevice();
            if (_rd == null) return;

            _shaderHash = CompileComputeShader(_rd, HashShaderPath, "water_hash");
            _shaderPbf = CompileComputeShader(_rd, PbfShaderPath, "water_pbf_solve");
            _shaderIntegrate = CompileComputeShader(_rd, IntegrateShaderPath, "water_integrate_collide");

            if (!_shaderHash.IsValid || !_shaderPbf.IsValid || !_shaderIntegrate.IsValid)
            {
                GD.PushWarning("[GpuWaterEngine] Compute shader compilation unavailable; falling back to FluidSpatialCore CPU solver.");
                DisposeGpuResources();
                return;
            }

            _uboSimParams = _rd.UniformBufferCreate(128u);
            uint particleBytes = (uint)(MaxParticles * 16);
            _ssboPosLife = _rd.StorageBufferCreate(particleBytes);
            _ssboPredPos = _rd.StorageBufferCreate(particleBytes);
            _ssboVelFoam = _rd.StorageBufferCreate(particleBytes);
            _ssboLambdaDelta = _rd.StorageBufferCreate(particleBytes);
            _ssboCellHead = _rd.StorageBufferCreate((uint)(TotalCells * 4));
            _ssboParticleNext = _rd.StorageBufferCreate((uint)(MaxParticles * 4));
            _ssboOccupancy = _rd.StorageBufferCreate((uint)TotalCells, _cpuCore.OccupancyGrid);

            _uniformSetHash = CreateUniformSet(_rd, _shaderHash, new[]
            {
                MakeUniform(RenderingDevice.UniformType.UniformBuffer, 0, _uboSimParams),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 1, _ssboPredPos),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 2, _ssboPosLife),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 3, _ssboCellHead),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 4, _ssboParticleNext)
            });

            _uniformSetPbf = CreateUniformSet(_rd, _shaderPbf, new[]
            {
                MakeUniform(RenderingDevice.UniformType.UniformBuffer, 0, _uboSimParams),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 1, _ssboPosLife),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 2, _ssboPredPos),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 3, _ssboVelFoam),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 4, _ssboLambdaDelta),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 5, _ssboCellHead),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 6, _ssboParticleNext),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 7, _ssboOccupancy)
            });

            _uniformSetIntegrate = CreateUniformSet(_rd, _shaderIntegrate, new[]
            {
                MakeUniform(RenderingDevice.UniformType.UniformBuffer, 0, _uboSimParams),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 1, _ssboPosLife),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 2, _ssboPredPos),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 3, _ssboVelFoam),
                MakeUniform(RenderingDevice.UniformType.StorageBuffer, 4, _ssboOccupancy)
            });

            _pipeHash = _rd.ComputePipelineCreate(_shaderHash);
            _pipePbf = _rd.ComputePipelineCreate(_shaderPbf);
            _pipeIntegrate = _rd.ComputePipelineCreate(_shaderIntegrate);

            if (!_rd.ComputePipelineIsValid(_pipeHash) ||
                !_rd.ComputePipelineIsValid(_pipePbf) ||
                !_rd.ComputePipelineIsValid(_pipeIntegrate))
            {
                GD.PushWarning("[GpuWaterEngine] Compute pipeline validation failed; falling back to FluidSpatialCore CPU solver.");
                DisposeGpuResources();
                return;
            }

            _gpuReady = true;
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[GpuWaterEngine] Local RenderingDevice init failed ({ex.Message}); using FluidSpatialCore CPU fallback.");
            DisposeGpuResources();
        }
    }

    private static Rid CompileComputeShader(RenderingDevice rd, string resPath, string debugName)
    {
        if (ResourceLoader.Exists(resPath))
        {
            var shaderFile = ResourceLoader.Load<RDShaderFile>(resPath);
            if (shaderFile != null)
            {
                var importedSpirV = shaderFile.GetSpirV();
                if (importedSpirV != null &&
                    string.IsNullOrEmpty(importedSpirV.CompileErrorCompute) &&
                    importedSpirV.BytecodeCompute.Length > 0)
                {
                    return rd.ShaderCreateFromSpirV(importedSpirV, debugName);
                }
            }
        }

        if (!FileAccess.FileExists(resPath))
        {
            GD.PushWarning($"[GpuWaterEngine] Missing compute shader file: {resPath}");
            return default;
        }

        string raw = FileAccess.GetFileAsString(resPath);
        string body = StripGodotComputeHeader(raw);

        using var src = new RDShaderSource
        {
            Language = RenderingDevice.ShaderLanguage.Glsl,
            SourceCompute = body
        };

        var spirv = rd.ShaderCompileSpirVFromSource(src, allowCache: true);
        if (spirv == null || !string.IsNullOrEmpty(spirv.CompileErrorCompute))
        {
            GD.PushWarning($"[GpuWaterEngine] SPIR-V compile error in {resPath}: {spirv?.CompileErrorCompute}");
            return default;
        }

        return rd.ShaderCreateFromSpirV(spirv, debugName);
    }

    private static string StripGodotComputeHeader(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var span = text.AsSpan().TrimStart();
        if (span.StartsWith("#[compute]".AsSpan(), StringComparison.Ordinal))
        {
            int nl = span.IndexOf('\n');
            return nl >= 0 ? span[(nl + 1)..].ToString() : string.Empty;
        }
        return text;
    }

    private static RDUniform MakeUniform(RenderingDevice.UniformType type, int binding, Rid bufferRid)
    {
        var u = new RDUniform
        {
            UniformType = type,
            Binding = binding
        };
        u.AddId(bufferRid);
        return u;
    }

    private static Rid CreateUniformSet(RenderingDevice rd, Rid shader, RDUniform[] uniforms)
    {
        var arr = new Array<RDUniform>();
        for (int i = 0; i < uniforms.Length; i++) arr.Add(uniforms[i]);
        return rd.UniformSetCreate(arr, shader, 0u);
    }

    private void DisposeGpuResources()
    {
        _gpuReady = false;
        if (_rd == null) return;

        void FreeSafe(ref Rid rid)
        {
            if (rid.IsValid)
            {
                _rd.FreeRid(rid);
                rid = default;
            }
        }

        FreeSafe(ref _pipeHash);
        FreeSafe(ref _pipePbf);
        FreeSafe(ref _pipeIntegrate);
        FreeSafe(ref _uniformSetHash);
        FreeSafe(ref _uniformSetPbf);
        FreeSafe(ref _uniformSetIntegrate);
        FreeSafe(ref _shaderHash);
        FreeSafe(ref _shaderPbf);
        FreeSafe(ref _shaderIntegrate);
        FreeSafe(ref _uboSimParams);
        FreeSafe(ref _ssboPosLife);
        FreeSafe(ref _ssboPredPos);
        FreeSafe(ref _ssboVelFoam);
        FreeSafe(ref _ssboLambdaDelta);
        FreeSafe(ref _ssboCellHead);
        FreeSafe(ref _ssboParticleNext);
        FreeSafe(ref _ssboOccupancy);

        _rd.Free();
        _rd = null;
    }

    // -------------------------------------------------------------------------
    // 3D Structural Occupancy Grid Sync (Dirty-Flagged Only)
    // -------------------------------------------------------------------------

    private void SyncOccupancyIfDirty()
    {
        var structural = SandboxServices.Instance?.Structural;
        if (structural == null) return;
        if (_occupancyInitialized && !structural.OccupancyDirty) return;

        var origin = new Vector3(_cpuCore.GridOrigin.X, _cpuCore.GridOrigin.Y, _cpuCore.GridOrigin.Z);
        structural.GetOccupancyGrid(
            _cpuCore.OccupancyGrid,
            FluidSpatialCore.GridX,
            FluidSpatialCore.GridY,
            FluidSpatialCore.GridZ,
            origin,
            _cpuCore.CellSize);

        structural.OccupancyDirty = false;
        _occupancyInitialized = true;

        if (_gpuReady && _rd != null && _ssboOccupancy.IsValid)
        {
            _rd.BufferUpdate(_ssboOccupancy, 0u, (uint)_cpuCore.OccupancyGrid.Length, _cpuCore.OccupancyGrid);
        }
    }

    // -------------------------------------------------------------------------
    // GPU Compute Simulation Step
    // -------------------------------------------------------------------------

    private void InsertGpuParticle(NumVec3 pos, NumVec3 vel, float foam)
    {
        int cap = _cpuCore.ActiveCap;
        int idx;
        if (_gpuHighWater < cap)
        {
            idx = _gpuHighWater++;
        }
        else
        {
            idx = _gpuEvictCursor;
            _gpuEvictCursor = (_gpuEvictCursor + 1) % cap;
        }

        int b = idx * 4;
        _gpuPosLife[b] = pos.X;
        _gpuPosLife[b + 1] = pos.Y;
        _gpuPosLife[b + 2] = pos.Z;
        _gpuPosLife[b + 3] = 1.0f;

        _gpuPredPos[b] = pos.X;
        _gpuPredPos[b + 1] = pos.Y;
        _gpuPredPos[b + 2] = pos.Z;
        _gpuPredPos[b + 3] = _cpuCore.RestDensity * 0.5f;

        _gpuVelFoam[b] = vel.X;
        _gpuVelFoam[b + 1] = vel.Y;
        _gpuVelFoam[b + 2] = vel.Z;
        _gpuVelFoam[b + 3] = foam;

        if (idx < _gpuDirtyStart) _gpuDirtyStart = idx;
        if (idx > _gpuDirtyEnd) _gpuDirtyEnd = idx;
    }

    private void UploadDirtySpawnsToGpu()
    {
        if (_rd == null || _gpuDirtyEnd < _gpuDirtyStart) return;

        int start = Math.Max(0, _gpuDirtyStart);
        int end = Math.Min(_gpuHighWater - 1, _gpuDirtyEnd);
        if (end >= start)
        {
            uint offsetBytes = (uint)(start * 16);
            int floatCount = (end - start + 1) * 4;
            uint byteCount = (uint)(floatCount * sizeof(float));

            _rd.BufferUpdate(_ssboPosLife, offsetBytes, byteCount,
                MemoryMarshal.AsBytes(_gpuPosLife.AsSpan(start * 4, floatCount)));
            _rd.BufferUpdate(_ssboPredPos, offsetBytes, byteCount,
                MemoryMarshal.AsBytes(_gpuPredPos.AsSpan(start * 4, floatCount)));
            _rd.BufferUpdate(_ssboVelFoam, offsetBytes, byteCount,
                MemoryMarshal.AsBytes(_gpuVelFoam.AsSpan(start * 4, floatCount)));
        }

        _gpuDirtyStart = int.MaxValue;
        _gpuDirtyEnd = -1;
    }

    private void PackSimParamsUbo(float dt, int activeCount, float evapRate)
    {
        _uboFloats[0] = _cpuCore.GridOrigin.X;
        _uboFloats[1] = _cpuCore.GridOrigin.Y;
        _uboFloats[2] = _cpuCore.GridOrigin.Z;
        _uboFloats[3] = _cpuCore.CellSize;

        _uboFloats[4] = _cpuCore.HashOrigin.X;
        _uboFloats[5] = _cpuCore.HashOrigin.Y;
        _uboFloats[6] = _cpuCore.HashOrigin.Z;
        _uboFloats[7] = _cpuCore.SmoothingRadius;

        _uboFloats[8] = BitConverter.UInt32BitsToSingle(FluidSpatialCore.GridX);
        _uboFloats[9] = BitConverter.UInt32BitsToSingle(FluidSpatialCore.GridY);
        _uboFloats[10] = BitConverter.UInt32BitsToSingle(FluidSpatialCore.GridZ);
        _uboFloats[11] = BitConverter.UInt32BitsToSingle((uint)activeCount);

        _uboFloats[12] = dt;
        _uboFloats[13] = _cpuCore.Gravity;
        _uboFloats[14] = _cpuCore.BaseplateHalfSize;
        _uboFloats[15] = evapRate;

        _uboFloats[16] = _cpuCore.RestDensity;
        _uboFloats[17] = _cpuCore.CfmEpsilon;
        _uboFloats[18] = _cpuCore.SCorrK;
        _uboFloats[19] = _cpuCore.Viscosity;

        _uboFloats[20] = _cpuCore.Poly6Coeff;
        _uboFloats[21] = _cpuCore.SpikyGradCoeff;
        _uboFloats[22] = _cpuCore.InvWDq;
        _uboFloats[23] = _cpuCore.MaxSpeed;

        if (_hasPendingBlast)
        {
            _uboFloats[24] = _pendingBlast.WorldOrigin.X;
            _uboFloats[25] = _pendingBlast.WorldOrigin.Y;
            _uboFloats[26] = _pendingBlast.WorldOrigin.Z;
            _uboFloats[27] = _pendingBlast.Radius;
            _uboFloats[28] = _pendingBlast.Impulse;
        }
        else
        {
            _uboFloats[24] = 0f;
            _uboFloats[25] = 0f;
            _uboFloats[26] = 0f;
            _uboFloats[27] = 0f;
            _uboFloats[28] = 0f;
        }

        _uboFloats[29] = _cpuCore.WindVelocity.X;
        _uboFloats[30] = _cpuCore.WindVelocity.Y;
        _uboFloats[31] = _cpuCore.WindVelocity.Z;
    }

    private void DispatchPass(long computeList, Rid pipeline, Rid uniformSet, uint passMode, uint groupsX)
    {
        _pushConsts[0] = passMode;
        _pushConsts[1] = (uint)MaxParticles;
        _pushConsts[2] = (uint)TotalCells;
        _pushConsts[3] = 0u;

        _rd!.ComputeListBindComputePipeline(computeList, pipeline);
        _rd.ComputeListBindUniformSet(computeList, uniformSet, 0u);
        _rd.ComputeListSetPushConstant(computeList, MemoryMarshal.AsBytes(_pushConsts.AsSpan()), 16u);
        _rd.ComputeListDispatch(computeList, groupsX, 1u, 1u);
    }

    private void StepGpu(float dt)
    {
        if (_rd == null) return;

        if (_gpuHighWater == 0)
        {
            if (_gpuEvaporating)
            {
                _gpuEvaporating = false;
                _gpuEvapElapsed = 0f;
                SetEvapAlphaUniforms(1.0f);
            }
            if (_sharedMultiMesh != null && _sharedMultiMesh.VisibleInstanceCount != 0)
            {
                _sharedMultiMesh.VisibleInstanceCount = 0;
            }
            return;
        }

        if (_gpuEvaporating)
        {
            _gpuEvapElapsed += dt;
            float evapAlpha = Mathf.Clamp(1.0f - _gpuEvapElapsed / RewindEvapDurationSec, 0.0f, 1.0f);
            SetEvapAlphaUniforms(evapAlpha);
            if (_gpuEvapElapsed >= RewindEvapDurationSec)
            {
                ClearAllWater();
                return;
            }
        }
        else
        {
            SetEvapAlphaUniforms(1.0f);
        }

        UploadDirtySpawnsToGpu();

        float simDt = Mathf.Clamp(dt, 1f / 240f, 1f / 30f);
        float evapRate = _gpuEvaporating ? (1.0f / RewindEvapDurationSec) : 0.0f;
        int activeRange = _gpuHighWater;

        PackSimParamsUbo(simDt, activeRange, evapRate);
        _hasPendingBlast = false;
        _rd.BufferUpdate(_uboSimParams, 0u, 128u, MemoryMarshal.AsBytes(_uboFloats.AsSpan()));

        uint particleGroups = (uint)((activeRange + WorkgroupSize - 1) / WorkgroupSize);
        uint cellGroups = (uint)((TotalCells + WorkgroupSize - 1) / WorkgroupSize);
        int solverIters = Math.Clamp(_cpuCore.SolverIterations, 1, 6);

        long cl = _rd.ComputeListBegin();

        // 1. Integration, gravity, blast shockwave, baseplate spillover, 3D occupancy collision, rewind evap
        DispatchPass(cl, _pipeIntegrate, _uniformSetIntegrate, 0u, particleGroups);
        _rd.ComputeListAddBarrier(cl);

        if (!_gpuEvaporating)
        {
            // 2. Spatial Hash Grid clear & atomic particle insertion
            DispatchPass(cl, _pipeHash, _uniformSetHash, 0u, cellGroups);
            _rd.ComputeListAddBarrier(cl);
            DispatchPass(cl, _pipeHash, _uniformSetHash, 1u, particleGroups);
            _rd.ComputeListAddBarrier(cl);

            // 3. Macklin & Muller PBF incompressibility iterations (2/2/3/4 per QualityPreset)
            for (int iter = 0; iter < solverIters; iter++)
            {
                DispatchPass(cl, _pipePbf, _uniformSetPbf, 0u, particleGroups); // Density & Lambda
                _rd.ComputeListAddBarrier(cl);
                DispatchPass(cl, _pipePbf, _uniformSetPbf, 1u, particleGroups); // Delta-P + s_corr + cohesion
                _rd.ComputeListAddBarrier(cl);
                DispatchPass(cl, _pipePbf, _uniformSetPbf, 2u, particleGroups); // Apply Delta-P + Collide
                _rd.ComputeListAddBarrier(cl);
            }
        }

        // 4. Velocity update + XSPH viscosity + foam crests + commit position
        DispatchPass(cl, _pipePbf, _uniformSetPbf, 3u, particleGroups);
        _rd.ComputeListAddBarrier(cl);
        DispatchPass(cl, _pipePbf, _uniformSetPbf, 4u, particleGroups);

        _rd.ComputeListEnd();
        _rd.Submit();
        _rd.Sync();

        uint readBytes = (uint)(activeRange * 16);
        byte[] posBytes = _rd.BufferGetData(_ssboPosLife, 0u, readBytes);
        byte[] predBytes = _rd.BufferGetData(_ssboPredPos, 0u, readBytes);
        byte[] velBytes = _rd.BufferGetData(_ssboVelFoam, 0u, readBytes);

        Buffer.BlockCopy(posBytes, 0, _gpuPosLife, 0, posBytes.Length);
        Buffer.BlockCopy(predBytes, 0, _gpuPredPos, 0, predBytes.Length);
        Buffer.BlockCopy(velBytes, 0, _gpuVelFoam, 0, velBytes.Length);

        EnsureMultiMeshCapacity(_cpuCore.ActiveCap);

        float invRestDensity = 1.0f / MathF.Max(_cpuCore.RestDensity, 1.0f);
        float invMaxSpeed = 1.0f / MathF.Max(_cpuCore.MaxSpeed * 0.55f, 1.0f);
        float edgeFrontier = _cpuCore.BaseplateHalfSize - 0.8f;
        int alive = 0;
        int rendered = 0;
        int digitizeCount = 0;

        for (int i = 0; i < activeRange; i++)
        {
            int b = i * 4;
            float life = _gpuPosLife[b + 3];
            if (life <= 0.01f) continue;

            float px = _gpuPosLife[b];
            float py = _gpuPosLife[b + 1];
            float pz = _gpuPosLife[b + 2];
            float vx = _gpuVelFoam[b];
            float vy = _gpuVelFoam[b + 1];
            float vz = _gpuVelFoam[b + 2];
            float foam = _gpuVelFoam[b + 3];
            float densityNorm = Mathf.Clamp(_gpuPredPos[b + 3] * invRestDensity, 0.0f, 1.5f);
            float spdNorm = Mathf.Clamp(MathF.Sqrt(vx * vx + vy * vy + vz * vz) * invMaxSpeed, 0.0f, 1.0f);

            _couplingPos[alive] = new NumVec3(px, py, pz);
            _couplingVel[alive] = new NumVec3(vx, vy, vz);
            _couplingLife[alive] = life;

            // Detect water pouring past solid concrete core onto the dissolving hologram frontier
            if (_digitizeCooldown <= 0f && digitizeCount < _digitizeHits.Length &&
                py > -6.0f && py < 3.5f &&
                (MathF.Abs(px) > edgeFrontier || MathF.Abs(pz) > edgeFrontier))
            {
                TryRecordDigitizeHit(new Vector3(px, MathF.Max(py, 0.08f), pz), ref digitizeCount);
            }

            alive++;

            // Suppress lone isolated airborne stray droplets (blast-ejected singletons with <=1 neighbor)
            // so zero stray white bubbles float in mid-air while coherent pools, waterfalls & hoses stay 100% crisp!
            bool isolatedAirborne = densityNorm < 0.165f && py > 0.75f;
            bool isolatedSingleton = densityNorm < 0.135f;
            if (!isolatedAirborne && !isolatedSingleton)
            {
                float poolWeight = Mathf.Clamp((densityNorm - 0.14f) / 0.42f, 0.0f, 1.0f);
                float visLife = life * Mathf.Clamp((densityNorm - 0.135f) / 0.12f, 0.0f, 1.0f);
                float visFoam = foam * Mathf.Lerp(0.15f, 1.0f, poolWeight);
                float scale = Mathf.Clamp(Mathf.Lerp(0.62f, 1.28f, poolWeight) + visFoam * 0.06f - (1.0f - life) * 0.16f, 0.48f, 1.38f);
                WriteMultiMeshInstance(rendered, px, py, pz, scale, visFoam, spdNorm, visLife, densityNorm);
                rendered++;
            }
        }

        _gpuAliveCount = alive;
        if (_sharedMultiMesh != null)
        {
            _sharedMultiMesh.VisibleInstanceCount = Math.Min(rendered, _mmCapacity);
            if (rendered > 0)
            {
                _sharedMultiMesh.Buffer = _mmBuffer;
            }
        }

        EmitDigitizeSplashes(digitizeCount);

        if (alive > 0 && !_gpuEvaporating)
        {
            int stride = alive > 16000 ? 4 : (alive > 6000 ? 2 : 1);
            int sampleCount = _cpuCore.AggregateCouplingSamples(
                _couplingPos.AsSpan(0, alive),
                _couplingVel.AsSpan(0, alive),
                _couplingLife.AsSpan(0, alive),
                _couplingSamples,
                stride);
            ApplyTwoWayCoupling(sampleCount, dt);
        }

        _gpuFrameCounter++;
        if (alive == 0)
        {
            _gpuHighWater = 0;
            _gpuEvictCursor = 0;
        }
        else if ((_gpuFrameCounter % 30 == 0) && alive < (int)(_gpuHighWater * 0.65f))
        {
            CompactGpuBuffers(activeRange);
        }
    }

    private void CompactGpuBuffers(int activeRange)
    {
        if (_rd == null) return;

        int dst = 0;
        for (int src = 0; src < activeRange; src++)
        {
            int sb = src * 4;
            if (_gpuPosLife[sb + 3] <= 0.01f) continue;
            if (dst != src)
            {
                int db = dst * 4;
                for (int k = 0; k < 4; k++)
                {
                    _gpuPosLife[db + k] = _gpuPosLife[sb + k];
                    _gpuPredPos[db + k] = _gpuPredPos[sb + k];
                    _gpuVelFoam[db + k] = _gpuVelFoam[sb + k];
                }
            }
            dst++;
        }

        _gpuHighWater = dst;
        _gpuAliveCount = dst;
        _gpuEvictCursor %= Math.Max(1, _cpuCore.ActiveCap);

        if (dst > 0)
        {
            int floatCount = dst * 4;
            uint byteCount = (uint)(floatCount * sizeof(float));
            _rd.BufferUpdate(_ssboPosLife, 0u, byteCount, MemoryMarshal.AsBytes(_gpuPosLife.AsSpan(0, floatCount)));
            _rd.BufferUpdate(_ssboPredPos, 0u, byteCount, MemoryMarshal.AsBytes(_gpuPredPos.AsSpan(0, floatCount)));
            _rd.BufferUpdate(_ssboVelFoam, 0u, byteCount, MemoryMarshal.AsBytes(_gpuVelFoam.AsSpan(0, floatCount)));
        }
    }

    // -------------------------------------------------------------------------
    // Headless / Dummy CPU Fallback Step (FluidSpatialCore)
    // -------------------------------------------------------------------------

    private void StepCpuFallback(float dt)
    {
        _cpuCore.Step(dt);
        SetEvapAlphaUniforms(_cpuCore.EvaporationAlpha);

        int count = _cpuCore.ActiveCount;
        int digitizeCount = 0;
        float edgeFrontier = _cpuCore.BaseplateHalfSize - 0.8f;

        if (_sharedMultiMesh != null)
        {
            EnsureMultiMeshCapacity(_cpuCore.ActiveCap);
            if (count == 0)
            {
                _sharedMultiMesh.VisibleInstanceCount = 0;
            }
            else
            {
                var positions = _cpuCore.Positions;
                var velocities = _cpuCore.Velocities;
                var densities = _cpuCore.Densities;
                var foams = _cpuCore.Foams;
                var lives = _cpuCore.Lifetimes;

                float invRestDensity = 1.0f / MathF.Max(_cpuCore.RestDensity, 1.0f);
                float invMaxSpeed = 1.0f / MathF.Max(_cpuCore.MaxSpeed * 0.55f, 1.0f);
                int drawLimit = Math.Min(count, _mmCapacity);
                int rendered = 0;

                for (int i = 0; i < drawLimit; i++)
                {
                    NumVec3 p = positions[i];
                    NumVec3 v = velocities[i];
                    float foam = foams[i];
                    float life = lives[i];
                    float densityNorm = Mathf.Clamp(densities[i] * invRestDensity, 0.0f, 1.5f);
                    float spdNorm = Mathf.Clamp(v.Length() * invMaxSpeed, 0.0f, 1.0f);

                    if (_digitizeCooldown <= 0f && digitizeCount < _digitizeHits.Length &&
                        p.Y > -6.0f && p.Y < 3.5f &&
                        (MathF.Abs(p.X) > edgeFrontier || MathF.Abs(p.Z) > edgeFrontier))
                    {
                        TryRecordDigitizeHit(new Vector3(p.X, MathF.Max(p.Y, 0.08f), p.Z), ref digitizeCount);
                    }

                    bool isolatedAirborne = densityNorm < 0.165f && p.Y > 0.75f;
                    bool isolatedSingleton = densityNorm < 0.135f;
                    if (!isolatedAirborne && !isolatedSingleton)
                    {
                        float poolWeight = Mathf.Clamp((densityNorm - 0.14f) / 0.42f, 0.0f, 1.0f);
                        float visLife = life * Mathf.Clamp((densityNorm - 0.135f) / 0.12f, 0.0f, 1.0f);
                        float visFoam = foam * Mathf.Lerp(0.15f, 1.0f, poolWeight);
                        float scale = Mathf.Clamp(Mathf.Lerp(0.62f, 1.28f, poolWeight) + visFoam * 0.06f - (1.0f - life) * 0.16f, 0.48f, 1.38f);
                        WriteMultiMeshInstance(rendered, p.X, p.Y, p.Z, scale, visFoam, spdNorm, visLife, densityNorm);
                        rendered++;
                    }
                }

                _sharedMultiMesh.VisibleInstanceCount = rendered;
                if (rendered > 0)
                {
                    _sharedMultiMesh.Buffer = _mmBuffer;
                }
            }
        }

        EmitDigitizeSplashes(digitizeCount);

        if (count > 0 && !_cpuCore.IsEvaporating)
        {
            int stride = count > 8000 ? 2 : 1;
            int sampleCount = _cpuCore.CollectCouplingSamples(_couplingSamples, stride);
            ApplyTwoWayCoupling(sampleCount, dt);
        }
    }

    // -------------------------------------------------------------------------
    // Hologram Frontier Digitize Splashes & Two-Way Cross-Engine Coupling
    // -------------------------------------------------------------------------

    private void TryRecordDigitizeHit(Vector3 pos, ref int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (_digitizeHits[i].DistanceSquaredTo(pos) < 4.0f) return;
        }
        _digitizeHits[count++] = pos;
    }

    private void EmitDigitizeSplashes(int hitCount)
    {
        if (hitCount <= 0) return;
        var plate = SandboxServices.Instance?.TestbedPlate;
        if (plate == null) return;

        for (int i = 0; i < hitCount; i++)
        {
            plate.SpawnDigitizeEffect(_digitizeHits[i], 0.72f);
        }
        _digitizeCooldown = 0.065f;
    }

    private void ApplyTwoWayCoupling(int sampleCount, float dt)
    {
        if (sampleCount <= 0) return;

        var fire = SandboxServices.Instance?.ElementalFire;
        var structural = SandboxServices.Instance?.Structural;
        if (fire == null && structural == null) return;

        bool hasVoxelFire = structural is IVoxelSandboxEngine vx && vx.BurningVoxelCount > 0;
        bool hasActiveFires = (fire != null && fire.BurningNodeCount > 0) || hasVoxelFire;
        int steamSpawnedThisTick = 0;

        for (int i = 0; i < sampleCount; i++)
        {
            var s = _couplingSamples[i];
            var gPos = new Vector3(s.WorldPos.X, s.WorldPos.Y, s.WorldPos.Z);
            var gVel = new Vector3(s.AvgVelocity.X, s.AvgVelocity.Y, s.AvgVelocity.Z);

            // 1. Fire cooling, voxel fire suppression, wetness application, and 3D volumetric steam plume injection
            if (fire != null)
            {
                float coolingStrength = MathF.Min(1.25f, s.ParticleCount / 8.0f) * _waterToolConfig.ExtinguishRate * dt * 2.4f;
                fire.ApplyWaterCooling(gPos, 2.5f, coolingStrength);

                bool extinguishedVoxels = false;
                if (hasVoxelFire && structural is Voxel.VoxelSandboxEngine voxelEng)
                {
                    extinguishedVoxels = voxelEng.ExtinguishVoxelsAt(gPos, 2.4f, coolingStrength * 1.65f) > 0;
                }

                if ((hasActiveFires || extinguishedVoxels) && _steamBurstCooldown <= 0f && steamSpawnedThisTick < 8 && s.ParticleCount >= 3)
                {
                    float steamIntensity = MathF.Min(1.8f, (s.ParticleCount / 9.0f) * _waterToolConfig.SteamRate * (extinguishedVoxels ? 1.25f : 1.0f));
                    fire.SpawnSteamBurst(gPos, steamIntensity);
                    steamSpawnedThisTick++;
                }
            }

            // 2. High-pressure Fire Hose glass shattering & Flood Dump debris sweeping
            if (structural != null)
            {
                float avgSpeed = s.AvgVelocity.Length();
                bool highPressureImpact = s.MaxSpeed >= 7.5f || (s.TouchedGlass && s.MaxSpeed >= 4.0f);
                bool heavyFloodSweep = s.ParticleCount >= 6 && avgSpeed >= 2.0f;

                if (highPressureImpact)
                {
                    float baseImpulse = s.TouchedGlass
                        ? _waterToolConfig.GlassShatterImpulse * 1.45f
                        : MathF.Max(_waterToolConfig.GlassShatterImpulse, _waterToolConfig.DebrisPushForce * 0.45f);
                    float strength = baseImpulse * MathF.Min(3.0f, (s.MaxSpeed / 14.0f) * (0.6f + s.ParticleCount * 0.08f));
                    structural.ApplyFluidImpulseAt(gPos, gVel, strength);
                }
                else if (heavyFloodSweep)
                {
                    float strength = _waterToolConfig.DebrisPushForce * MathF.Min(2.5f, s.ParticleCount / 12.0f) * dt * 3.0f;
                    structural.ApplyFluidImpulseAt(gPos, gVel, strength);
                }
            }
        }

        if (steamSpawnedThisTick > 0)
        {
            _steamBurstCooldown = 0.07f;
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void WriteMultiMeshInstance(
        int instanceIndex,
        float px, float py, float pz,
        float scale,
        float foam, float speedNorm, float life, float densityNorm)
    {
        int o = instanceIndex * MultiMeshFloatsPerInstance;
        if (o + MultiMeshFloatsPerInstance > _mmBuffer.Length) return;

        // 3x4 row-major Transform3D (uniform scale basis + origin)
        _mmBuffer[o + 0] = scale;
        _mmBuffer[o + 1] = 0f;
        _mmBuffer[o + 2] = 0f;
        _mmBuffer[o + 3] = px;

        _mmBuffer[o + 4] = 0f;
        _mmBuffer[o + 5] = scale;
        _mmBuffer[o + 6] = 0f;
        _mmBuffer[o + 7] = py;

        _mmBuffer[o + 8] = 0f;
        _mmBuffer[o + 9] = 0f;
        _mmBuffer[o + 10] = scale;
        _mmBuffer[o + 11] = pz;

        // INSTANCE_CUSTOM (r = foam, g = speedNorm, b = life, a = densityNorm)
        _mmBuffer[o + 12] = foam;
        _mmBuffer[o + 13] = speedNorm;
        _mmBuffer[o + 14] = life;
        _mmBuffer[o + 15] = densityNorm;
    }

    private static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);

    private float NextSpawnFloat()
    {
        uint x = _spawnRng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _spawnRng = x;
        return (x & 0x00FFFFFFu) / 16777216.0f;
    }
}
