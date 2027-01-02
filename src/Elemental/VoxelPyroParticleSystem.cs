using System;
using Godot;

namespace DestructionSandbox.Elemental;

/// <summary>
/// Ultra-fast 100% Pure-Voxel Fire, Smoke, Steam, Dust &amp; Spark Engine.
/// Replaces expensive full-screen 3D raymarching + CPU 3D Navier-Stokes fluid grids with a single
/// GPU-instanced MultiMeshInstance3D of colored, translucent, HDR-blooming 3D voxel cubes snapped
/// cleanly to discrete voxel pixel cells (0.125m / 0.25m pixel place).
/// </summary>
public sealed partial class VoxelPyroParticleSystem : Node3D
{
    public enum VoxelFxKind : byte
    {
        Fire = 0,
        Smoke = 1,
        Steam = 2,
        Dust = 3,
        Spark = 4,
        BlastCore = 5
    }

    private const int DefaultCapacity = 2600;
    private const string FxShaderPath = "res://assets/shaders/voxel_fx_cube.gdshader";

    private struct FxVoxel
    {
        public bool Active;
        public VoxelFxKind Kind;
        public Vector3 Pos;
        public Vector3 Vel;
        public Color ColorStart;
        public Color ColorEnd;
        public float AlphaPeak;
        public float BloomStart;
        public float BloomEnd;
        public float SizeStart;
        public float SizeEnd;
        public float GridSnap;
        public float Buoyancy;
        public float Drag;
        public float Spread;
        public float Age;
        public float Lifetime;
        public float SpawnSimTime;
        public float Seed;
    }

    private readonly FxVoxel[] _pool = new FxVoxel[DefaultCapacity];
    private int _writeCursor;
    private int _activeCount;
    private uint _rngState = 0xA3C59AC3u;

    private MultiMeshInstance3D _mmi = null!;
    private MultiMesh _mm = null!;
    private float[] _buffer = Array.Empty<float>();
    private int _maxVisibleCap = DefaultCapacity;

    public int ActiveCount => _activeCount;
    public bool IsIdle => _activeCount == 0;

    public override void _Ready()
    {
        Name = "VoxelPyroParticleSystem";
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
        BuildMultiMesh();
    }

    public void SetBudgetCap(int cap)
    {
        _maxVisibleCap = Math.Clamp(cap, 450, DefaultCapacity);
    }

    private void BuildMultiMesh()
    {
        Material mat;
        if (ResourceLoader.Exists(FxShaderPath))
        {
            mat = new ShaderMaterial
            {
                Shader = GD.Load<Shader>(FxShaderPath),
                RenderPriority = 5
            };
        }
        else
        {
            mat = new StandardMaterial3D
            {
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                VertexColorUseAsAlbedo = true,
                RenderPriority = 5
            };
        }

        var cube = new BoxMesh
        {
            Size = Vector3.One,
            Material = mat
        };

        _mm = new MultiMesh
        {
            Mesh = cube,
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = true,
            InstanceCount = DefaultCapacity,
            VisibleInstanceCount = 0
        };

        // Transform3D (12) + Color (4) + CustomData (4) = 20 floats per instance
        _buffer = new float[DefaultCapacity * 20];

        _mmi = new MultiMeshInstance3D
        {
            Name = "VoxelPyroMultiMesh",
            Multimesh = _mm,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            ExtraCullMargin = 240.0f,
            Visible = false
        };
        AddChild(_mmi);
    }

    public void ClearAll()
    {
        for (int i = 0; i < _pool.Length; i++)
            _pool[i].Active = false;
        _activeCount = 0;
        if (_mm != null)
            _mm.VisibleInstanceCount = 0;
        if (_mmi != null)
            _mmi.Visible = false;
    }

    public void ClearSphere(Vector3 center, float radius)
    {
        float rSq = radius * radius;
        for (int i = 0; i < _pool.Length; i++)
        {
            if (_pool[i].Active && _pool[i].Pos.DistanceSquaredTo(center) <= rSq)
                _pool[i].Active = false;
        }
    }

    public void SpawnFireColumn(Vector3 worldPos, float radius, float strength, float simTime, bool emitSmoke = true)
    {
        int flames = Math.Clamp((int)(2 + strength * 2.2f), 2, 6);
        for (int i = 0; i < flames; i++)
        {
            float ang = NextFloat() * MathF.Tau;
            float r = MathF.Sqrt(NextFloat()) * radius;
            Vector3 pos = worldPos + new Vector3(MathF.Cos(ang) * r, NextFloat() * 0.35f, MathF.Sin(ang) * r);

            bool hotCore = NextFloat() < 0.35f;
            Color cStart = hotCore
                ? new Color(1.00f, 0.94f, 0.62f, 1f) // blazing white-gold core
                : new Color(1.00f, 0.56f, 0.10f, 1f); // vivid orange flame
            Color cEnd = new Color(0.90f, 0.16f, 0.04f, 1f); // crimson flame tip

            Emit(new FxVoxel
            {
                Active = true,
                Kind = VoxelFxKind.Fire,
                Pos = pos,
                Vel = new Vector3((NextFloat() - 0.5f) * 1.1f, 2.2f + NextFloat() * 2.6f * strength, (NextFloat() - 0.5f) * 1.1f),
                ColorStart = cStart,
                ColorEnd = cEnd,
                AlphaPeak = hotCore ? 0.88f : 0.78f,
                BloomStart = hotCore ? 3.2f : 2.3f,
                BloomEnd = 1.1f,
                SizeStart = 0.25f,
                SizeEnd = 0.18f,
                GridSnap = 0.125f,
                Buoyancy = 2.8f,
                Drag = 1.6f,
                Spread = 0.85f,
                Age = 0f,
                Lifetime = 0.42f + NextFloat() * 0.48f,
                SpawnSimTime = simTime,
                Seed = NextFloat() * 100f
            });
        }

        if (emitSmoke && NextFloat() < 0.72f)
        {
            int smokeCount = Math.Clamp((int)(1 + strength * 1.2f), 1, 3);
            for (int i = 0; i < smokeCount; i++)
            {
                float ang = NextFloat() * MathF.Tau;
                float r = MathF.Sqrt(NextFloat()) * (radius * 1.15f);
                Vector3 pos = worldPos + new Vector3(MathF.Cos(ang) * r, 0.45f + NextFloat() * 0.5f, MathF.Sin(ang) * r);
                float shade = 0.16f + NextFloat() * 0.14f;
                Emit(new FxVoxel
                {
                    Active = true,
                    Kind = VoxelFxKind.Smoke,
                    Pos = pos,
                    Vel = new Vector3((NextFloat() - 0.5f) * 0.9f, 1.5f + NextFloat() * 1.4f, (NextFloat() - 0.5f) * 0.9f),
                    ColorStart = new Color(shade + 0.05f, shade + 0.02f, shade, 1f),
                    ColorEnd = new Color(shade + 0.24f, shade + 0.25f, shade + 0.27f, 1f),
                    AlphaPeak = 0.50f,
                    BloomStart = 0.0f,
                    BloomEnd = 0.0f,
                    SizeStart = 0.25f,
                    SizeEnd = 0.50f,
                    GridSnap = 0.25f,
                    Buoyancy = 0.95f,
                    Drag = 1.25f,
                    Spread = 1.15f,
                    Age = 0f,
                    Lifetime = 1.9f + NextFloat() * 2.1f,
                    SpawnSimTime = simTime,
                    Seed = NextFloat() * 100f
                });
            }
        }
    }

    public void SpawnBlastFireball(Vector3 worldPos, float radius, float simTime, Color? dustTint = null)
    {
        float rNorm = Math.Clamp(radius / 5.5f, 0.45f, 2.2f);
        int fireCount = Math.Clamp((int)(28 * rNorm), 16, 64);
        int smokeCount = Math.Clamp((int)(22 * rNorm), 12, 48);
        int sparkCount = Math.Clamp((int)(24 * rNorm), 12, 52);

        // 1. Expanding incandescent voxel fireball cubes (white-gold -> amber -> crimson with bloom)
        for (int i = 0; i < fireCount; i++)
        {
            Vector3 dir = RandomUnitSphere();
            dir.Y = MathF.Abs(dir.Y) * 0.82f + 0.14f;
            dir = dir.Normalized();
            float dist = NextFloat() * radius * 0.42f;
            float speed = (3.0f + NextFloat() * 6.5f) * MathF.Sqrt(rNorm);
            bool innerCore = i < fireCount / 3;

            Emit(new FxVoxel
            {
                Active = true,
                Kind = VoxelFxKind.BlastCore,
                Pos = worldPos + dir * dist,
                Vel = dir * speed,
                ColorStart = innerCore
                    ? new Color(1.00f, 0.97f, 0.76f, 1f)
                    : new Color(1.00f, 0.58f, 0.08f, 1f),
                ColorEnd = new Color(0.86f, 0.14f, 0.03f, 1f),
                AlphaPeak = innerCore ? 0.92f : 0.84f,
                BloomStart = innerCore ? 4.2f : 2.9f,
                BloomEnd = 0.85f,
                SizeStart = innerCore ? 0.50f : 0.375f,
                SizeEnd = 0.25f,
                GridSnap = 0.25f,
                Buoyancy = 3.2f,
                Drag = 2.4f,
                Spread = 0.9f,
                Age = 0f,
                Lifetime = (innerCore ? 0.35f : 0.58f) + NextFloat() * 0.38f,
                SpawnSimTime = simTime,
                Seed = NextFloat() * 100f
            });
        }

        // 2. Rising & slowly spreading translucent charcoal/ash smoke voxels
        for (int i = 0; i < smokeCount; i++)
        {
            Vector3 dir = RandomUnitSphere();
            dir.Y = MathF.Abs(dir.Y) * 0.90f + 0.25f;
            dir = dir.Normalized();
            float dist = NextFloat() * radius * 0.55f;
            float shade = 0.14f + NextFloat() * 0.16f;

            Emit(new FxVoxel
            {
                Active = true,
                Kind = VoxelFxKind.Smoke,
                Pos = worldPos + dir * dist + Vector3.Up * 0.35f,
                Vel = dir * ((1.8f + NextFloat() * 3.4f) * MathF.Sqrt(rNorm)),
                ColorStart = new Color(shade + 0.07f, shade + 0.03f, shade, 1f),
                ColorEnd = new Color(shade + 0.28f, shade + 0.29f, shade + 0.31f, 1f),
                AlphaPeak = 0.56f,
                BloomStart = 0.0f,
                BloomEnd = 0.0f,
                SizeStart = 0.375f,
                SizeEnd = 0.625f,
                GridSnap = 0.25f,
                Buoyancy = 1.1f,
                Drag = 1.35f,
                Spread = 1.35f,
                Age = 0f,
                Lifetime = 2.2f + NextFloat() * 2.4f,
                SpawnSimTime = simTime,
                Seed = NextFloat() * 100f
            });
        }

        // 3. Hot glowing voxel spark cubes flying outward & bouncing off floor
        for (int i = 0; i < sparkCount; i++)
        {
            Vector3 dir = RandomUnitSphere();
            dir.Y = MathF.Abs(dir.Y) * 0.72f + 0.22f;
            dir = dir.Normalized();
            float speed = (8.0f + NextFloat() * 16.0f) * MathF.Sqrt(rNorm);

            Emit(new FxVoxel
            {
                Active = true,
                Kind = VoxelFxKind.Spark,
                Pos = worldPos + dir * (0.25f + NextFloat() * radius * 0.25f),
                Vel = dir * speed,
                ColorStart = new Color(1.00f, 0.92f, 0.45f, 1f),
                ColorEnd = new Color(1.00f, 0.32f, 0.04f, 1f),
                AlphaPeak = 0.96f,
                BloomStart = 4.4f,
                BloomEnd = 1.6f,
                SizeStart = 0.125f,
                SizeEnd = 0.08f,
                GridSnap = 0.125f,
                Buoyancy = -12.5f, // real gravity on hot sparks!
                Drag = 0.65f,
                Spread = 0.0f,
                Age = 0f,
                Lifetime = 0.45f + NextFloat() * 0.65f,
                SpawnSimTime = simTime,
                Seed = NextFloat() * 100f
            });
        }

        // 4. Optional ground-hugging material dust voxel collar
        if (dustTint.HasValue)
        {
            SpawnDustCloud(worldPos, radius * 0.95f, dustTint.Value, simTime, count: Math.Clamp((int)(14 * rNorm), 8, 28));
        }
    }

    public void SpawnSteamBurst(Vector3 worldPos, float radius, float simTime)
    {
        int count = Math.Clamp((int)(6 + radius * 4f), 6, 18);
        for (int i = 0; i < count; i++)
        {
            Vector3 off = RandomUnitSphere() * (radius * 0.45f);
            off.Y = MathF.Abs(off.Y) + 0.15f;
            Emit(new FxVoxel
            {
                Active = true,
                Kind = VoxelFxKind.Steam,
                Pos = worldPos + off,
                Vel = new Vector3((NextFloat() - 0.5f) * 1.4f, 2.2f + NextFloat() * 2.0f, (NextFloat() - 0.5f) * 1.4f),
                ColorStart = new Color(0.84f, 0.94f, 1.00f, 1f),
                ColorEnd = new Color(0.92f, 0.97f, 1.00f, 1f),
                AlphaPeak = 0.46f,
                BloomStart = 0.35f,
                BloomEnd = 0.08f,
                SizeStart = 0.25f,
                SizeEnd = 0.50f,
                GridSnap = 0.25f,
                Buoyancy = 1.6f,
                Drag = 1.4f,
                Spread = 1.2f,
                Age = 0f,
                Lifetime = 1.1f + NextFloat() * 1.1f,
                SpawnSimTime = simTime,
                Seed = NextFloat() * 100f
            });
        }
    }

    public void SpawnDustCloud(Vector3 worldPos, float radius, Color tint, float simTime, int count = 10)
    {
        for (int i = 0; i < count; i++)
        {
            float ang = NextFloat() * MathF.Tau;
            float r = MathF.Sqrt(NextFloat()) * radius;
            Vector3 pos = worldPos + new Vector3(MathF.Cos(ang) * r, NextFloat() * 0.4f, MathF.Sin(ang) * r);
            float vShade = 0.86f + NextFloat() * 0.24f;
            Color col = new(
                Math.Clamp(tint.R * vShade, 0f, 1f),
                Math.Clamp(tint.G * vShade, 0f, 1f),
                Math.Clamp(tint.B * vShade, 0f, 1f),
                1f);

            Emit(new FxVoxel
            {
                Active = true,
                Kind = VoxelFxKind.Dust,
                Pos = pos,
                Vel = new Vector3(MathF.Cos(ang) * (0.9f + NextFloat() * 1.6f), 0.7f + NextFloat() * 1.2f, MathF.Sin(ang) * (0.9f + NextFloat() * 1.6f)),
                ColorStart = col,
                ColorEnd = col.Lerp(new Color(0.76f, 0.74f, 0.72f, 1f), 0.35f),
                AlphaPeak = 0.48f,
                BloomStart = 0.0f,
                BloomEnd = 0.0f,
                SizeStart = 0.125f,
                SizeEnd = 0.25f,
                GridSnap = 0.125f,
                Buoyancy = 0.25f,
                Drag = 1.9f,
                Spread = 0.75f,
                Age = 0f,
                Lifetime = 1.3f + NextFloat() * 1.4f,
                SpawnSimTime = simTime,
                Seed = NextFloat() * 100f
            });
        }
    }

    public void SpawnExhaustPuff(Vector3 worldPos, Vector3 exhaustDir, float simTime, bool boost = false)
    {
        float shade = boost ? 0.28f : 0.66f;
        Emit(new FxVoxel
        {
            Active = true,
            Kind = boost ? VoxelFxKind.Fire : VoxelFxKind.Smoke,
            Pos = worldPos,
            Vel = exhaustDir * (boost ? 3.8f : 1.35f) + new Vector3((NextFloat() - 0.5f) * 0.45f, 0.65f + NextFloat() * 0.45f, (NextFloat() - 0.5f) * 0.45f),
            ColorStart = boost ? new Color(1.00f, 0.64f, 0.18f, 1f) : new Color(shade, shade, shade + 0.03f, 1f),
            ColorEnd = new Color(0.78f, 0.80f, 0.84f, 1f),
            AlphaPeak = boost ? 0.78f : 0.38f,
            BloomStart = boost ? 2.4f : 0.0f,
            BloomEnd = 0.0f,
            SizeStart = 0.125f,
            SizeEnd = 0.25f,
            GridSnap = 0.125f,
            Buoyancy = 0.85f,
            Drag = 2.1f,
            Spread = 0.55f,
            Age = 0f,
            Lifetime = boost ? 0.35f : 0.85f + NextFloat() * 0.45f,
            SpawnSimTime = simTime,
            Seed = NextFloat() * 100f
        });
    }

    public void Tick(float dt, float simTime, Vector3 wind, bool isRewinding)
    {
        if (_mm == null || _mmi == null)
            return;

        float safeDt = Math.Clamp(dt, 0.001f, 0.05f);
        int visible = 0;

        for (int i = 0; i < _pool.Length; i++)
        {
            ref FxVoxel p = ref _pool[i];
            if (!p.Active) continue;

            if (isRewinding)
            {
                if (simTime < p.SpawnSimTime)
                {
                    p.Active = false;
                    continue;
                }
                p.Age = MathF.Max(0f, simTime - p.SpawnSimTime);
            }
            else
            {
                p.Age += safeDt;
                if (p.Age >= p.Lifetime)
                {
                    p.Active = false;
                    continue;
                }

                // Velocity integration: buoyancy/gravity + wind advection + subtle spread turbulence
                float windFactor = p.Kind == VoxelFxKind.Spark ? 0.05f : 0.26f;
                p.Vel.X += (wind.X * windFactor + MathF.Sin(simTime * 2.3f + p.Seed) * p.Spread) * safeDt;
                p.Vel.Z += (wind.Z * windFactor + MathF.Cos(simTime * 2.1f + p.Seed * 1.3f) * p.Spread) * safeDt;
                p.Vel.Y += p.Buoyancy * safeDt;

                float damp = MathF.Exp(-p.Drag * safeDt);
                p.Vel *= damp;
                p.Pos += p.Vel * safeDt;

                if (p.Pos.Y < 0.08f)
                {
                    p.Pos.Y = 0.08f;
                    if (p.Kind == VoxelFxKind.Spark)
                    {
                        p.Vel.Y = MathF.Abs(p.Vel.Y) * 0.42f;
                        p.Vel.X *= 0.72f;
                        p.Vel.Z *= 0.72f;
                    }
                    else if (p.Vel.Y < 0f)
                    {
                        p.Vel.Y = 0f;
                    }
                }
            }

            if (visible >= _maxVisibleCap)
                continue;

            float t = Math.Clamp(p.Age / MathF.Max(0.05f, p.Lifetime), 0f, 1f);
            float fadeIn = Math.Clamp(t * 7.0f, 0f, 1f);
            float fadeOut = 1.0f - t * t;
            float alpha = p.AlphaPeak * fadeIn * fadeOut;
            if (alpha <= 0.015f)
                continue;

            Color col = p.ColorStart.Lerp(p.ColorEnd, t);
            float bloom = Mathf.Lerp(p.BloomStart, p.BloomEnd, t);
            float sz = Mathf.Lerp(p.SizeStart, p.SizeEnd, t);

            // Pixel-grid snapping ("pixel place"!) so every fire/smoke/steam/dust cube lives cleanly on discrete voxel slots
            float snap = p.GridSnap;
            float invSnap = 1.0f / snap;
            float sx = MathF.Floor(p.Pos.X * invSnap + 0.5f) * snap;
            float sy = MathF.Max(sz * 0.5f, MathF.Floor(p.Pos.Y * invSnap + 0.5f) * snap);
            float szPos = MathF.Floor(p.Pos.Z * invSnap + 0.5f) * snap;

            int o = visible * 20;
            // Transform3D (3x4 row-major: basis rows with origin in col 3)
            _buffer[o + 0] = sz;  _buffer[o + 1] = 0f;  _buffer[o + 2] = 0f;  _buffer[o + 3] = sx;
            _buffer[o + 4] = 0f;  _buffer[o + 5] = sz;  _buffer[o + 6] = 0f;  _buffer[o + 7] = sy;
            _buffer[o + 8] = 0f;  _buffer[o + 9] = 0f;  _buffer[o + 10] = sz; _buffer[o + 11] = szPos;

            // Color (RGBA)
            _buffer[o + 12] = col.R;
            _buffer[o + 13] = col.G;
            _buffer[o + 14] = col.B;
            _buffer[o + 15] = alpha;

            // CustomData (R = HDR bloom gain)
            _buffer[o + 16] = bloom;
            _buffer[o + 17] = 0f;
            _buffer[o + 18] = 0f;
            _buffer[o + 19] = 0f;

            visible++;
        }

        _activeCount = visible;
        _mm.VisibleInstanceCount = visible;
        if (visible > 0)
        {
            _mm.Buffer = _buffer;
            if (!_mmi.Visible)
                _mmi.Visible = true;
        }
        else if (_mmi.Visible)
        {
            _mmi.Visible = false;
        }
    }

    private void Emit(in FxVoxel v)
    {
        _pool[_writeCursor] = v;
        _writeCursor = (_writeCursor + 1) % _pool.Length;
    }

    private float NextFloat()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return (x & 0x00FFFFFFu) / 16777216.0f;
    }

    private Vector3 RandomUnitSphere()
    {
        float z = NextFloat() * 2.0f - 1.0f;
        float a = NextFloat() * MathF.Tau;
        float r = MathF.Sqrt(MathF.Max(0f, 1.0f - z * z));
        return new Vector3(r * MathF.Cos(a), z, r * MathF.Sin(a));
    }
}
