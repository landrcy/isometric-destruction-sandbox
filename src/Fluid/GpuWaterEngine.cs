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
/// + Orthographic Screen-Space Liquid Surface Renderer (<c>water_ssfr.gdshader</c>).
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
    private const string SurfaceShaderPath = "res://assets/shaders/water_ssfr.gdshader";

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

    // Screen-Space Liquid MultiMesh rendering
    private MultiMeshInstance3D? _multiMeshInstance;
    private MultiMesh? _multiMesh;
    private ShaderMaterial? _waterMaterial;
    private float[] _mmBuffer = System.Array.Empty<float>();
    private int _mmCapacity;
    private float _steamBurstCooldown;

    public bool IsUsingGpuCompute => _gpuReady;
    public FluidSpatialCore CpuCore => _cpuCore;

    public int ActiveParticleCount => _gpuReady ? _gpuAliveCount : _cpuCore.ActiveCount;

    public override void _Ready()
    {
        Name = "GpuWaterEngine";

        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.FluidWater = this;
            _elementalConfig = SandboxServices.Instance.Catalog.Atmosphere;
            _waterToolConfig = SandboxServices.Instance.Catalog.Tools.Water;
            _cpuCore.ApplyElementalConfig(_elementalConfig, _waterToolConfig);
        }

        InitializeRenderer();
        InitializeGpuCompute();

        if (SandboxServices.Instance != null)
        {
            var eff = SandboxServices.Instance.GetCurrentEffectiveQuality();
            ApplyQualityPreset(eff, SandboxServices.Instance.Governor.IsThrottling);
        }
        else
        {
            EnsureMultiMeshCapacity(_cpuCore.ActiveCap);
        }

        GD.Print($"[GpuWaterEngine] Backend={(_gpuReady ? "GPU_COMPUTE" : "CPU_FALLBACK")} (ActiveCap={_cpuCore.ActiveCap}, SolverIters={_cpuCore.SolverIterations})");
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance != null && ReferenceEquals(SandboxServices.Instance.FluidWater, this))
        {
            SandboxServices.Instance.FluidWater = null;
        }
        DisposeGpuResources();
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = Mathf.Clamp((float)delta, 1f / 240f, 1f / 20f);
        _steamBurstCooldown = Mathf.Max(0f, _steamBurstCooldown - dt);

        // Sync live global wind vector from ElementalFireEngine when available
        if (SandboxServices.Instance?.ElementalFire != null)
        {
            var w = SandboxServices.Instance.ElementalFire.CurrentWind;
            _cpuCore.WindVelocity = new NumVec3(w.X, w.Y, w.Z);
        }

        // Sync 3D Structural Occupancy Grid ONLY when Structural.OccupancyDirty is true (or first run)
        SyncOccupancyIfDirty();

        if (_gpuReady)
        {
            StepGpu(dt);
        }
        else
        {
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
            _waterMaterial?.SetShaderParameter("u_evap_alpha", 1.0f);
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

            InsertGpuParticle(p, v, foam: 0.48f);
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
            _waterMaterial?.SetShaderParameter("u_evap_alpha", 1.0f);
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

        // If multiple blasts occur in the same tick, preserve the stronger shockwave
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
            _waterMaterial?.SetShaderParameter("u_evap_alpha", 1.0f);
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

        if (_multiMesh != null)
        {
            _multiMesh.VisibleInstanceCount = 0;
        }
        _waterMaterial?.SetShaderParameter("u_evap_alpha", 1.0f);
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

        if (_waterMaterial != null)
        {
            _waterMaterial.SetShaderParameter("u_enable_refraction", preset.WaterRefraction ? 1.0f : 0.0f);
            _waterMaterial.SetShaderParameter("u_enable_foam", preset.WaterFoam ? 1.0f : 0.0f);
            _waterMaterial.SetShaderParameter("u_enable_caustics", preset.WaterCaustics ? 1.0f : 0.0f);
            _waterMaterial.SetShaderParameter("u_blur_softness", Mathf.Clamp(preset.WaterBlurPasses * 0.45f, 0.55f, 1.85f));
        }
    }

    public void ApplyElementalConfig(ElementalConfig cfg, WaterToolConfig toolCfg)
    {
        int prevPlate = (int)MathF.Round(_cpuCore.BaseplateHalfSize * 2f);
        _elementalConfig = cfg;
        _waterToolConfig = toolCfg;
        _cpuCore.ApplyElementalConfig(cfg, toolCfg);

        // If baseplate size changed, mark occupancy dirty so grid origin/cell size re-syncs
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
    // Renderer Setup (MultiMeshInstance3D + water_ssfr.gdshader)
    // -------------------------------------------------------------------------

    private void InitializeRenderer()
    {
        var quad = new QuadMesh
        {
            Size = new Vector2(1.0f, 1.0f)
        };

        var shader = ResourceLoader.Exists(SurfaceShaderPath)
            ? ResourceLoader.Load<Shader>(SurfaceShaderPath)
            : null;

        if (shader != null)
        {
            _waterMaterial = new ShaderMaterial { Shader = shader };
            _waterMaterial.SetShaderParameter("u_evap_alpha", 1.0f);
            quad.Material = _waterMaterial;
        }
        else
        {
            // Safe glossy translucent fallback material if shader hasn't imported yet
            quad.Material = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.25f, 0.68f, 0.82f, 0.82f),
                Roughness = 0.06f,
                Metallic = 0.0f,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                BillboardMode = BaseMaterial3D.BillboardModeEnum.Enabled
            };
        }

        _multiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = false,
            UseCustomData = true,
            Mesh = quad,
            InstanceCount = 0,
            VisibleInstanceCount = 0
        };

        _multiMeshInstance = new MultiMeshInstance3D
        {
            Name = "WaterSurfaceMultiMesh",
            Multimesh = _multiMesh,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            ExtraCullMargin = 96.0f,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };

        AddChild(_multiMeshInstance);
    }

    private void EnsureMultiMeshCapacity(int capacity)
    {
        int clamped = Math.Clamp(capacity, 64, MaxParticles);
        if (_multiMesh == null || _mmCapacity == clamped) return;

        _mmCapacity = clamped;
        _multiMesh.InstanceCount = clamped;
        _multiMesh.VisibleInstanceCount = Math.Min(_multiMesh.VisibleInstanceCount, clamped);
        _mmBuffer = new float[clamped * MultiMeshFloatsPerInstance];
    }

    // -------------------------------------------------------------------------
    // Godot 4 Forward+ Local RenderingDevice Compute Initialization
    // -------------------------------------------------------------------------

    private void InitializeGpuCompute()
    {
        _gpuReady = false;

        // Headless/dummy renderer has no RenderingDevice — gracefully use FluidSpatialCore CPU fallback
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

            // Create GPU buffers
            _uboSimParams = _rd.UniformBufferCreate(128u);
            uint particleBytes = (uint)(MaxParticles * 16);
            _ssboPosLife = _rd.StorageBufferCreate(particleBytes);
            _ssboPredPos = _rd.StorageBufferCreate(particleBytes);
            _ssboVelFoam = _rd.StorageBufferCreate(particleBytes);
            _ssboLambdaDelta = _rd.StorageBufferCreate(particleBytes);
            _ssboCellHead = _rd.StorageBufferCreate((uint)(TotalCells * 4));
            _ssboParticleNext = _rd.StorageBufferCreate((uint)(MaxParticles * 4));
            _ssboOccupancy = _rd.StorageBufferCreate((uint)TotalCells, _cpuCore.OccupancyGrid);

            // Create per-shader UniformSets matching each shader's exact bindings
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
        // Prefer Godot-imported RDShaderFile SPIR-V if available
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

        // Runtime fallback: read GLSL 450 source text, strip #[compute] marker, compile to SPIR-V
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
        // vec4 grid_origin_cell
        _uboFloats[0] = _cpuCore.GridOrigin.X;
        _uboFloats[1] = _cpuCore.GridOrigin.Y;
        _uboFloats[2] = _cpuCore.GridOrigin.Z;
        _uboFloats[3] = _cpuCore.CellSize;

        // vec4 hash_origin_h
        _uboFloats[4] = _cpuCore.HashOrigin.X;
        _uboFloats[5] = _cpuCore.HashOrigin.Y;
        _uboFloats[6] = _cpuCore.HashOrigin.Z;
        _uboFloats[7] = _cpuCore.SmoothingRadius;

        // uvec4 grid_dims_count
        _uboFloats[8] = BitConverter.UInt32BitsToSingle(FluidSpatialCore.GridX);
        _uboFloats[9] = BitConverter.UInt32BitsToSingle(FluidSpatialCore.GridY);
        _uboFloats[10] = BitConverter.UInt32BitsToSingle(FluidSpatialCore.GridZ);
        _uboFloats[11] = BitConverter.UInt32BitsToSingle((uint)activeCount);

        // vec4 sim_dt_grav_plate
        _uboFloats[12] = dt;
        _uboFloats[13] = _cpuCore.Gravity;
        _uboFloats[14] = _cpuCore.BaseplateHalfSize;
        _uboFloats[15] = evapRate;

        // vec4 pbf_params
        _uboFloats[16] = _cpuCore.RestDensity;
        _uboFloats[17] = _cpuCore.CfmEpsilon;
        _uboFloats[18] = _cpuCore.SCorrK;
        _uboFloats[19] = _cpuCore.Viscosity;

        // vec4 kernel_consts
        _uboFloats[20] = _cpuCore.Poly6Coeff;
        _uboFloats[21] = _cpuCore.SpikyGradCoeff;
        _uboFloats[22] = _cpuCore.InvWDq;
        _uboFloats[23] = _cpuCore.MaxSpeed;

        // vec4 blast_origin_rad & vec4 blast_imp_wind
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
                _waterMaterial?.SetShaderParameter("u_evap_alpha", 1.0f);
            }
            if (_multiMesh != null && _multiMesh.VisibleInstanceCount != 0)
            {
                _multiMesh.VisibleInstanceCount = 0;
            }
            return;
        }

        if (_gpuEvaporating)
        {
            _gpuEvapElapsed += dt;
            float evapAlpha = Mathf.Clamp(1.0f - _gpuEvapElapsed / RewindEvapDurationSec, 0.0f, 1.0f);
            _waterMaterial?.SetShaderParameter("u_evap_alpha", evapAlpha);
            if (_gpuEvapElapsed >= RewindEvapDurationSec)
            {
                ClearAllWater();
                return;
            }
        }
        else
        {
            _waterMaterial?.SetShaderParameter("u_evap_alpha", 1.0f);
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
                DispatchPass(cl, _pipePbf, _uniformSetPbf, 1u, particleGroups); // Delta-P + s_corr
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

        // Read back active slices for MultiMesh rendering & two-way coupling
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
        int alive = 0;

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

            // Density-adaptive metaball sizing: delicate fine spray (0.56–0.75m) vs. large fused liquid sheets (1.05–1.26m)
            float poolWeight = Mathf.Clamp((densityNorm - 0.12f) / 0.55f, 0.0f, 1.0f);
            float scale = Mathf.Clamp(Mathf.Lerp(0.56f, 1.16f, poolWeight) + foam * 0.08f - (1.0f - life) * 0.16f, 0.46f, 1.26f);
            WriteMultiMeshInstance(alive, px, py, pz, scale, foam, spdNorm, life, densityNorm);

            _couplingPos[alive] = new NumVec3(px, py, pz);
            _couplingVel[alive] = new NumVec3(vx, vy, vz);
            _couplingLife[alive] = life;
            alive++;
        }

        _gpuAliveCount = alive;
        if (_multiMesh != null)
        {
            _multiMesh.VisibleInstanceCount = Math.Min(alive, _mmCapacity);
            if (alive > 0)
            {
                _multiMesh.Buffer = _mmBuffer;
            }
        }

        // Batched two-way coupling (fire cooling/steam + glass shatter/debris push)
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

        // Periodic compaction when dead void-fallen droplets leave large gaps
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

        _waterMaterial?.SetShaderParameter("u_evap_alpha", _cpuCore.EvaporationAlpha);

        int count = _cpuCore.ActiveCount;
        if (_multiMesh != null)
        {
            EnsureMultiMeshCapacity(_cpuCore.ActiveCap);
            if (count == 0)
            {
                _multiMesh.VisibleInstanceCount = 0;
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
                int drawCount = Math.Min(count, _mmCapacity);

                for (int i = 0; i < drawCount; i++)
                {
                    NumVec3 p = positions[i];
                    NumVec3 v = velocities[i];
                    float foam = foams[i];
                    float life = lives[i];
                    float densityNorm = Mathf.Clamp(densities[i] * invRestDensity, 0.0f, 1.5f);
                    float spdNorm = Mathf.Clamp(v.Length() * invMaxSpeed, 0.0f, 1.0f);
                    float poolWeight = Mathf.Clamp((densityNorm - 0.12f) / 0.55f, 0.0f, 1.0f);
                    float scale = Mathf.Clamp(Mathf.Lerp(0.56f, 1.16f, poolWeight) + foam * 0.08f - (1.0f - life) * 0.16f, 0.46f, 1.26f);

                    WriteMultiMeshInstance(i, p.X, p.Y, p.Z, scale, foam, spdNorm, life, densityNorm);
                }

                _multiMesh.VisibleInstanceCount = drawCount;
                _multiMesh.Buffer = _mmBuffer;
            }
        }

        if (count > 0 && !_cpuCore.IsEvaporating)
        {
            int stride = count > 8000 ? 2 : 1;
            int sampleCount = _cpuCore.CollectCouplingSamples(_couplingSamples, stride);
            ApplyTwoWayCoupling(sampleCount, dt);
        }
    }

    // -------------------------------------------------------------------------
    // Two-Way Cross-Engine Coupling (Fire Cooling/Steam + Structural Impulse)
    // -------------------------------------------------------------------------

    private void ApplyTwoWayCoupling(int sampleCount, float dt)
    {
        if (sampleCount <= 0) return;

        var fire = SandboxServices.Instance?.ElementalFire;
        var structural = SandboxServices.Instance?.Structural;
        if (fire == null && structural == null) return;

        bool hasActiveFires = fire != null && fire.BurningNodeCount > 0;
        int steamSpawnedThisTick = 0;

        for (int i = 0; i < sampleCount; i++)
        {
            var s = _couplingSamples[i];
            var gPos = new Vector3(s.WorldPos.X, s.WorldPos.Y, s.WorldPos.Z);
            var gVel = new Vector3(s.AvgVelocity.X, s.AvgVelocity.Y, s.AvgVelocity.Z);

            // 1. Fire cooling, wetness application, and steam plume generation
            if (fire != null)
            {
                float coolingStrength = MathF.Min(1.25f, s.ParticleCount / 8.0f) * _waterToolConfig.ExtinguishRate * dt * 2.4f;
                fire.ApplyWaterCooling(gPos, 2.5f, coolingStrength);

                if (hasActiveFires && _steamBurstCooldown <= 0f && steamSpawnedThisTick < 6 && s.ParticleCount >= 3)
                {
                    float steamIntensity = MathF.Min(1.5f, (s.ParticleCount / 10.0f) * _waterToolConfig.SteamRate);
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
            _steamBurstCooldown = 0.08f;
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

    private NumVec3 NextUnitSphere()
    {
        float z = NextSpawnFloat() * 2.0f - 1.0f;
        float phi = NextSpawnFloat() * MathF.Tau;
        float r = MathF.Sqrt(MathF.Max(0f, 1.0f - z * z));
        return new NumVec3(r * MathF.Cos(phi), z, r * MathF.Sin(phi));
    }
}
