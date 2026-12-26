using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using DestructionSandbox.Data;

namespace DestructionSandbox.Fluid;

/// <summary>
/// Coarse 2m-grid fluid contact summary emitted by <see cref="FluidSpatialCore.CollectCouplingSamples"/>
/// for batched two-way coupling with fire cooling/steam and structural glass/debris impulse.
/// </summary>
public readonly record struct FluidCouplingSample(
    Vector3 WorldPos,
    Vector3 AvgVelocity,
    int ParticleCount,
    float MaxSpeed,
    bool TouchedSolid,
    bool TouchedGlass
);

/// <summary>
/// Pure-C# (zero Godot dependencies) high-speed zero-GC spatial-hash Position-Based Fluids (PBF)
/// solver implementing Macklin &amp; Muller (2013) incompressibility, tensile instability correction (s_corr),
/// XSPH viscosity, floating baseplate spillover, and 3D structural occupancy grid containment.
/// Used both for standalone .NET 8 verification/benchmarks and as automatic CPU fallback when
/// running headless/dummy without a Vulkan RenderingDevice.
/// </summary>
public sealed class FluidSpatialCore
{
    public const int GridX = 64;
    public const int GridY = 32;
    public const int GridZ = 64;
    public const int TotalCells = GridX * GridY * GridZ; // 131,072 cells

    public const int CoarseX = 32;
    public const int CoarseY = 16;
    public const int CoarseZ = 32;
    public const int TotalCoarseCells = CoarseX * CoarseY * CoarseZ;

    public const float DefaultCellSize = 1.0f;
    public const float DefaultSmoothingRadius = 0.80f;
    public const float DefaultRestDensity = 30.0f;
    public const float DefaultCfmEpsilon = 34.0f;
    public const float DefaultGravity = -22.0f;
    public const float DefaultMaxSpeed = 45.0f;
    public const float ParticleCollisionRadius = 0.16f;
    public const float WallCollisionMargin = 0.06f;
    public const float VoidCullY = -42.0f;

    private const int MaxNeighborsPerCell = 48;

    private readonly Vector3[] _pos;
    private readonly Vector3[] _predPos;
    private readonly Vector3[] _vel;
    private readonly Vector3[] _velScratch;
    private readonly Vector3[] _deltaPos;
    private readonly float[] _life;
    private readonly float[] _density;
    private readonly float[] _lambda;
    private readonly float[] _foam;

    // Lock-free-style uniform 3D spatial hash linked list + dirty cell tracker (zero GC)
    private readonly int[] _cellHead = new int[TotalCells];
    private readonly int[] _particleNext;
    private readonly int[] _touchedCells = new int[TotalCells];
    private int _touchedCellCount;

    // 3D Structural Occupancy Grid: idx = x + z * GridX + y * GridX * GridZ
    // 0 = empty, 1 = solid structural piece, 2 = glass / window_wall pane
    private readonly byte[] _occupancyGrid = new byte[TotalCells];

    // Pre-allocated coarse 2m grid accumulators for zero-GC two-way coupling
    private readonly Vector3[] _coarsePosSum = new Vector3[TotalCoarseCells];
    private readonly Vector3[] _coarseVelSum = new Vector3[TotalCoarseCells];
    private readonly int[] _coarseCount = new int[TotalCoarseCells];
    private readonly float[] _coarseMaxSpeed = new float[TotalCoarseCells];
    private readonly byte[] _coarseHitFlags = new byte[TotalCoarseCells]; // bit 0: solid, bit 1: glass
    private readonly int[] _coarseTouched = new int[TotalCoarseCells];
    private int _coarseTouchedCount;

    private int _activeCount;
    private int _evictCursor;
    private uint _rngState = 0xA341316Cu;

    private float _smoothingRadius = DefaultSmoothingRadius;
    private float _poly6Coeff;
    private float _spikyGradCoeff;
    private float _invWDq;

    private float _evapDurationSec = 0.5f;
    private float _evapElapsedSec;

    public int MaxCapacity { get; }
    public int ActiveCap { get; set; }
    public int SolverIterations { get; set; } = 3;
    public int ActiveCount => _activeCount;

    public float BaseplateHalfSize { get; set; } = 32.0f;
    public float CellSize { get; set; } = DefaultCellSize;
    public Vector3 GridOrigin { get; set; } = new(-32f, 0f, -32f);
    public Vector3 HashOrigin { get; set; } = new(-32f, -4f, -32f);

    public float SmoothingRadius
    {
        get => _smoothingRadius;
        set
        {
            _smoothingRadius = Math.Clamp(value, 0.2f, 2.5f);
            RecomputeKernelConstants();
        }
    }

    public float RestDensity { get; set; } = DefaultRestDensity;
    public float CfmEpsilon { get; set; } = DefaultCfmEpsilon;
    public float Gravity { get; set; } = DefaultGravity;
    public float MaxSpeed { get; set; } = DefaultMaxSpeed;
    public float Viscosity { get; set; } = 0.08f;
    public float SurfaceTension { get; set; } = 0.015f;
    public float SCorrK => Math.Clamp(SurfaceTension * 0.14f, 0.0005f, 0.012f);
    public Vector3 WindVelocity { get; set; } = Vector3.Zero;

    public float Poly6Coeff => _poly6Coeff;
    public float SpikyGradCoeff => _spikyGradCoeff;
    public float InvWDq => _invWDq;

    public bool IsEvaporating { get; private set; }
    public float EvaporationRate => IsEvaporating ? (1.0f / MathF.Max(0.05f, _evapDurationSec)) : 0.0f;
    public float EvaporationAlpha => IsEvaporating
        ? Math.Clamp(1.0f - _evapElapsedSec / MathF.Max(0.05f, _evapDurationSec), 0f, 1f)
        : 1.0f;

    public byte[] OccupancyGrid => _occupancyGrid;

    public ReadOnlySpan<Vector3> Positions => _pos.AsSpan(0, _activeCount);
    public ReadOnlySpan<Vector3> Velocities => _vel.AsSpan(0, _activeCount);
    public ReadOnlySpan<float> Densities => _density.AsSpan(0, _activeCount);
    public ReadOnlySpan<float> Foams => _foam.AsSpan(0, _activeCount);
    public ReadOnlySpan<float> Lifetimes => _life.AsSpan(0, _activeCount);

    public FluidSpatialCore(int maxCapacity = 60000)
    {
        MaxCapacity = Math.Max(64, maxCapacity);
        ActiveCap = Math.Min(30000, MaxCapacity);

        _pos = new Vector3[MaxCapacity];
        _predPos = new Vector3[MaxCapacity];
        _vel = new Vector3[MaxCapacity];
        _velScratch = new Vector3[MaxCapacity];
        _deltaPos = new Vector3[MaxCapacity];
        _life = new float[MaxCapacity];
        _density = new float[MaxCapacity];
        _lambda = new float[MaxCapacity];
        _foam = new float[MaxCapacity];
        _particleNext = new int[MaxCapacity];

        Array.Fill(_cellHead, -1);
        Array.Fill(_particleNext, -1);
        RecomputeKernelConstants();
    }

    private void RecomputeKernelConstants()
    {
        float h = _smoothingRadius;
        float h2 = h * h;
        float h6 = h2 * h2 * h2;
        float h9 = h6 * h2 * h;

        _poly6Coeff = 315.0f / (64.0f * MathF.PI * h9);
        _spikyGradCoeff = -45.0f / (MathF.PI * h6);

        float dq = 0.25f * h;
        float wDq = WPoly6(dq * dq, h2);
        _invWDq = wDq > 1e-8f ? 1.0f / wDq : 0.0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int OccupancyIndex(int x, int y, int z, int sizeX = GridX, int sizeZ = GridZ)
        => x + z * sizeX + y * sizeX * sizeZ;

    public void ConfigureBaseplateSize(int sizeMeters)
    {
        float clamped = Math.Clamp(sizeMeters, 16, 128);
        BaseplateHalfSize = clamped * 0.5f;
        CellSize = MathF.Max(1.0f, clamped / GridX);
        float halfSpan = GridX * CellSize * 0.5f;
        GridOrigin = new Vector3(-halfSpan, 0f, -halfSpan);
        HashOrigin = new Vector3(-halfSpan, -4f, -halfSpan);
    }

    public void ClearOccupancyGrid()
    {
        Array.Clear(_occupancyGrid, 0, _occupancyGrid.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetOccupancyCell(int x, int y, int z, byte value)
    {
        if ((uint)x >= GridX || (uint)y >= GridY || (uint)z >= GridZ) return;
        _occupancyGrid[OccupancyIndex(x, y, z)] = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte GetOccupancyCell(int x, int y, int z)
    {
        if ((uint)x >= GridX || (uint)y >= GridY || (uint)z >= GridZ) return 0;
        return _occupancyGrid[OccupancyIndex(x, y, z)];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte SampleOccupancyWorld(Vector3 worldPos)
    {
        float inv = 1.0f / MathF.Max(CellSize, 1e-4f);
        int ox = (int)MathF.Floor((worldPos.X - GridOrigin.X) * inv);
        int oy = (int)MathF.Floor((worldPos.Y - GridOrigin.Y) * inv);
        int oz = (int)MathF.Floor((worldPos.Z - GridOrigin.Z) * inv);
        return GetOccupancyCell(ox, oy, oz);
    }

    /// <summary>
    /// Marks all occupancy cells whose centers lie inside [minWorld, maxWorld] with <paramref name="value"/>.
    /// Useful for building test rooms, floors, walls, and blast breaches cleanly.
    /// </summary>
    public void SetOccupancyBoxWorld(Vector3 minWorld, Vector3 maxWorld, byte value = 1)
    {
        float inv = 1.0f / MathF.Max(CellSize, 1e-4f);
        int minX = Math.Clamp((int)MathF.Floor((minWorld.X - GridOrigin.X) * inv), 0, GridX - 1);
        int minY = Math.Clamp((int)MathF.Floor((minWorld.Y - GridOrigin.Y) * inv), 0, GridY - 1);
        int minZ = Math.Clamp((int)MathF.Floor((minWorld.Z - GridOrigin.Z) * inv), 0, GridZ - 1);
        int maxX = Math.Clamp((int)MathF.Floor((maxWorld.X - GridOrigin.X - 1e-4f) * inv), 0, GridX - 1);
        int maxY = Math.Clamp((int)MathF.Floor((maxWorld.Y - GridOrigin.Y - 1e-4f) * inv), 0, GridY - 1);
        int maxZ = Math.Clamp((int)MathF.Floor((maxWorld.Z - GridOrigin.Z - 1e-4f) * inv), 0, GridZ - 1);

        for (int y = minY; y <= maxY; y++)
            for (int z = minZ; z <= maxZ; z++)
                for (int x = minX; x <= maxX; x++)
                    _occupancyGrid[OccupancyIndex(x, y, z)] = value;
    }

    public void ApplyQualityPreset(QualityPreset preset, bool governorThrottled = false)
    {
        int cap = Math.Clamp(preset.MaxWaterParticles, 1000, MaxCapacity);
        if (governorThrottled)
        {
            // Keep responsive safety margin if caller passed an un-throttled preset
            cap = Math.Min(cap, MaxCapacity);
        }
        ActiveCap = cap;
        SolverIterations = Math.Clamp(preset.WaterSolverIterations, 1, 6);

        if (_activeCount > ActiveCap)
        {
            _activeCount = ActiveCap;
            _evictCursor %= Math.Max(1, ActiveCap);
        }
    }

    public void ApplyElementalConfig(ElementalConfig atm, WaterToolConfig tool)
    {
        Viscosity = Math.Clamp(tool.Viscosity * atm.WaterViscosityScale, 0.005f, 0.45f);
        SurfaceTension = Math.Clamp(tool.SurfaceTension * atm.WaterSurfaceTensionScale, 0.001f, 0.08f);
        ConfigureBaseplateSize(atm.BaseplateSizeMeters);

        float rad = atm.WindDirectionDeg * (MathF.PI / 180f);
        WindVelocity = new Vector3(MathF.Cos(rad) * atm.WindSpeed, 0f, MathF.Sin(rad) * atm.WindSpeed);
    }

    public int SpawnParticle(Vector3 position, Vector3 velocity, float initialFoam = 0.15f)
    {
        if (ActiveCap <= 0) return -1;

        // Spawning fresh water exits rewind evaporation state cleanly
        if (IsEvaporating)
        {
            IsEvaporating = false;
            _evapElapsedSec = 0f;
        }

        int idx;
        if (_activeCount < ActiveCap)
        {
            idx = _activeCount++;
        }
        else
        {
            idx = _evictCursor;
            _evictCursor = (_evictCursor + 1) % ActiveCap;
        }

        _pos[idx] = position;
        _predPos[idx] = position;
        _vel[idx] = velocity;
        _velScratch[idx] = velocity;
        _deltaPos[idx] = Vector3.Zero;
        _life[idx] = 1.0f;
        _density[idx] = RestDensity * 0.5f;
        _lambda[idx] = 0.0f;
        _foam[idx] = Math.Clamp(initialFoam, 0f, 1f);
        return idx;
    }

    public int EmitHoseStream(Vector3 origin, Vector3 velocity, int count, float nozzleRadius = 0.24f)
    {
        if (count <= 0 || ActiveCap <= 0) return 0;

        float speed = velocity.Length();
        Vector3 dir = speed > 1e-3f ? velocity / speed : Vector3.UnitZ;
        Vector3 upRef = MathF.Abs(dir.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        Vector3 right = Vector3.Normalize(Vector3.Cross(dir, upRef));
        Vector3 up = Vector3.Normalize(Vector3.Cross(right, dir));

        int spawned = 0;
        float streamLength = MathF.Min(speed * 0.018f, 0.85f);

        for (int i = 0; i < count; i++)
        {
            float angle = NextFloat() * MathF.Tau;
            float rad = MathF.Sqrt(NextFloat()) * nozzleRadius;
            float along = NextFloat() * streamLength;

            Vector3 radialOffset = (right * MathF.Cos(angle) + up * MathF.Sin(angle)) * rad;
            Vector3 p = origin + radialOffset + dir * along;

            float spread = 0.05f * speed;
            Vector3 v = velocity
                + right * ((NextFloat() - 0.5f) * spread)
                + up * ((NextFloat() - 0.5f) * spread);

            if (SpawnParticle(p, v, initialFoam: 0.48f) >= 0)
                spawned++;
        }

        return spawned;
    }

    public int EmitFloodBurst(Vector3 origin, int count, float radius)
    {
        if (count <= 0 || ActiveCap <= 0) return 0;

        // Compact cohesive cylindrical/dome column so Flood Dump rushes down and pools densely
        // instead of scattering individual droplets 20m across the baseplate
        float horizRadius = Math.Clamp(radius * 0.62f, 0.55f, 2.25f);
        float targetVol = count / MathF.Max(RestDensity, 1.0f);
        float columnHeight = Math.Clamp(targetVol / (MathF.PI * horizRadius * horizRadius), 0.9f, 3.6f);
        int spawned = 0;

        for (int i = 0; i < count; i++)
        {
            float angle = NextFloat() * MathF.Tau;
            float radialNorm = MathF.Sqrt(NextFloat());
            // Gently taper dome top/bottom for natural pouring slug profile
            float hFrac = NextFloat() * 2.0f - 1.0f; // [-1, +1]
            float domeProfile = MathF.Sqrt(MathF.Max(0.28f, 1.0f - 0.45f * hFrac * hFrac));
            float r = radialNorm * horizRadius * domeProfile;

            Vector3 offset = new(
                MathF.Cos(angle) * r,
                hFrac * (columnHeight * 0.5f),
                MathF.Sin(angle) * r);
            Vector3 p = origin + offset;

            if (p.Y < ParticleCollisionRadius + 0.05f &&
                MathF.Abs(p.X) <= BaseplateHalfSize &&
                MathF.Abs(p.Z) <= BaseplateHalfSize)
            {
                p.Y = ParticleCollisionRadius + 0.05f + NextFloat() * 0.35f;
            }

            // Cohesive downward plunging torrent with very mild radial spread
            Vector3 outVel = new(
                MathF.Cos(angle) * radialNorm * 0.45f,
                -4.2f + hFrac * 0.4f,
                MathF.Sin(angle) * radialNorm * 0.45f);
            if (SpawnParticle(p, outVel, initialFoam: 0.38f) >= 0)
                spawned++;
        }

        return spawned;
    }

    public void ApplyBlastImpulse(BlastEvent blast)
    {
        if (_activeCount == 0 || blast.Radius <= 0.01f) return;

        float rSqMax = blast.Radius * blast.Radius;
        float invR = 1.0f / blast.Radius;
        Vector3 origin = blast.WorldOrigin;

        for (int i = 0; i < _activeCount; i++)
        {
            Vector3 diff = _pos[i] - origin;
            float dSq = diff.LengthSquared();
            if (dSq >= rSqMax) continue;

            float dist = MathF.Sqrt(dSq);
            float falloff = 1.0f - dist * invR;
            Vector3 dir = dist > 1e-3f ? diff / dist : Vector3.UnitY;
            Vector3 pushDir = Vector3.Normalize(dir + new Vector3(0f, 0.45f, 0f));
            float kick = MathF.Min(blast.Impulse * 0.065f * falloff * falloff, MaxSpeed * 0.85f);

            Vector3 v = _vel[i] + pushDir * kick;
            float spd = v.Length();
            if (spd > MaxSpeed) v *= MaxSpeed / spd;

            _vel[i] = v;
            _foam[i] = MathF.Min(1.0f, _foam[i] + falloff * 0.9f);
        }
    }

    public void BeginRewindEvaporation(float durationSec = 0.5f)
    {
        if (_activeCount == 0)
        {
            IsEvaporating = false;
            _evapElapsedSec = 0f;
            return;
        }
        _evapDurationSec = MathF.Max(0.1f, durationSec);
        _evapElapsedSec = 0f;
        IsEvaporating = true;
    }

    public void ClearAllWater()
    {
        _activeCount = 0;
        _evictCursor = 0;
        IsEvaporating = false;
        _evapElapsedSec = 0f;
        ClearTouchedHashCells();
    }

    /// <summary>
    /// Advances the PBF fluid simulation by <paramref name="dt"/> seconds (zero heap allocations).
    /// </summary>
    public void Step(float dt)
    {
        if (dt <= 0f) return;

        if (_activeCount == 0)
        {
            if (IsEvaporating)
            {
                IsEvaporating = false;
                _evapElapsedSec = 0f;
            }
            return;
        }

        // Substep if frame delta is large to preserve strict PBF stability
        int substeps = dt > (1.0f / 45.0f) ? 2 : 1;
        float subDt = Math.Clamp(dt / substeps, 1.0f / 240.0f, 1.0f / 30.0f);

        for (int s = 0; s < substeps; s++)
        {
            StepSingle(subDt);
            if (_activeCount == 0) break;
        }
    }

    private void StepSingle(float dt)
    {
        if (IsEvaporating)
        {
            _evapElapsedSec += dt;
            if (_evapElapsedSec >= _evapDurationSec)
            {
                ClearAllWater();
                return;
            }
        }

        float evapRate = EvaporationRate;
        float h = _smoothingRadius;
        float h2 = h * h;
        float invCell = 1.0f / MathF.Max(CellSize, 1e-4f);
        float rho0 = MathF.Max(RestDensity, 1.0f);
        float cfmEps = CfmEpsilon;
        float kCorr = SCorrK;
        float invWDq = _invWDq;
        float maxDp = 0.036f * h;
        float cXsph = Math.Clamp(Viscosity, 0.005f, 0.45f);

        // 1. External forces, rewind evaporation, semi-implicit Euler prediction & collisions
        int n = _activeCount;
        int writeIdx = 0;
        for (int i = 0; i < n; i++)
        {
            float life = _life[i];
            Vector3 pos = _pos[i];
            Vector3 vel = _vel[i];
            float foam = _foam[i];

            if (evapRate > 0f)
            {
                life -= evapRate * dt;
                if (life <= 0f) continue;

                vel.Y += 5.5f * dt;
                float damp = MathF.Max(0f, 1.0f - 2.5f * dt);
                vel.X *= damp;
                vel.Z *= damp;
                foam = MathF.Min(1.0f, foam + dt * 2.0f);
            }
            else
            {
                vel.Y += Gravity * dt;
                if (pos.Y > 1.6f)
                {
                    vel += WindVelocity * (0.03f * dt);
                }
                float airDrag = vel.LengthSquared() > 16.0f ? 0.38f : 0.14f;
                vel *= MathF.Max(0f, 1.0f - airDrag * dt);
            }

            float spdSq = vel.LengthSquared();
            if (spdSq > MaxSpeed * MaxSpeed)
            {
                vel *= MaxSpeed / MathF.Sqrt(spdSq);
            }

            Vector3 nextPos = pos + vel * dt;

            // Floating Baseplate collision ([-BaseplateHalfSize, +BaseplateHalfSize], y >= 0)
            // Water beyond [-BaseplateHalfSize, +BaseplateHalfSize] pours cleanly OVER the slab edges into the void!
            ResolveBaseplateCollision(pos, ref nextPos, ref vel);

            // Recycle particles that have poured off the slab and fallen deep into the void
            if (nextPos.Y < VoidCullY) continue;

            // 3D Structural Occupancy Grid collision
            if (ResolveOccupancyCollision(pos, ref nextPos, ref vel) && spdSq > 36.0f)
            {
                foam = MathF.Min(1.0f, foam + 0.35f);
            }

            // Compact alive particle in-place
            if (writeIdx != i)
            {
                _pos[writeIdx] = pos;
                _density[writeIdx] = _density[i];
                _lambda[writeIdx] = _lambda[i];
            }
            _life[writeIdx] = life;
            _predPos[writeIdx] = nextPos;
            _vel[writeIdx] = vel;
            _foam[writeIdx] = foam;
            writeIdx++;
        }

        _activeCount = writeIdx;
        if (_activeCount == 0) return;

        // During fast rewind evaporation mist-out, skip heavy PBF pressure solves
        if (IsEvaporating)
        {
            for (int i = 0; i < _activeCount; i++)
                _pos[i] = _predPos[i];
            return;
        }

        // 2. Build uniform 3D spatial hash over predicted positions
        BuildSpatialHash(invCell);

        // 3. Macklin & Muller PBF Constraint Iterations
        int iters = Math.Clamp(SolverIterations, 1, 6);
        for (int iter = 0; iter < iters; iter++)
        {
            // 3a. Density (Poly6) & Lambda (Spiky gradient + CFM epsilon)
            for (int i = 0; i < _activeCount; i++)
            {
                Vector3 pi = _predPos[i];
                int minX = Math.Max(0, (int)MathF.Floor((pi.X - h - HashOrigin.X) * invCell));
                int maxX = Math.Min(GridX - 1, (int)MathF.Floor((pi.X + h - HashOrigin.X) * invCell));
                int minY = Math.Max(0, (int)MathF.Floor((pi.Y - h - HashOrigin.Y) * invCell));
                int maxY = Math.Min(GridY - 1, (int)MathF.Floor((pi.Y + h - HashOrigin.Y) * invCell));
                int minZ = Math.Max(0, (int)MathF.Floor((pi.Z - h - HashOrigin.Z) * invCell));
                int maxZ = Math.Min(GridZ - 1, (int)MathF.Floor((pi.Z + h - HashOrigin.Z) * invCell));

                float rho = WPoly6(0f, h2);
                Vector3 gradI = Vector3.Zero;
                float sumGradSq = 0f;

                for (int cy = minY; cy <= maxY; cy++)
                {
                    int yOff = cy * GridX * GridZ;
                    for (int cz = minZ; cz <= maxZ; cz++)
                    {
                        int zOff = yOff + cz * GridX;
                        for (int cx = minX; cx <= maxX; cx++)
                        {
                            int j = _cellHead[zOff + cx];
                            int count = 0;
                            while (j != -1 && count < MaxNeighborsPerCell)
                            {
                                if (j != i)
                                {
                                    Vector3 diff = pi - _predPos[j];
                                    float r2 = diff.LengthSquared();
                                    if (r2 < h2)
                                    {
                                        rho += WPoly6(r2, h2);
                                        float r = MathF.Sqrt(r2);
                                        Vector3 gradJ = GradSpiky(diff, r, h) / rho0;
                                        gradI += gradJ;
                                        sumGradSq += gradJ.LengthSquared();
                                    }
                                }
                                j = _particleNext[j];
                                count++;
                            }
                        }
                    }
                }

                float ci = MathF.Max(0f, rho / rho0 - 1.0f);
                float denom = gradI.LengthSquared() + sumGradSq + cfmEps;
                _density[i] = rho;
                _lambda[i] = ci > 0f ? (-ci / MathF.Max(denom, 1e-4f)) : 0f;
            }

            // 3b. Delta-position push with tensile instability correction (s_corr) & surface cohesion
            for (int i = 0; i < _activeCount; i++)
            {
                Vector3 pi = _predPos[i];
                float lambdaI = _lambda[i];
                int minX = Math.Max(0, (int)MathF.Floor((pi.X - h - HashOrigin.X) * invCell));
                int maxX = Math.Min(GridX - 1, (int)MathF.Floor((pi.X + h - HashOrigin.X) * invCell));
                int minY = Math.Max(0, (int)MathF.Floor((pi.Y - h - HashOrigin.Y) * invCell));
                int maxY = Math.Min(GridY - 1, (int)MathF.Floor((pi.Y + h - HashOrigin.Y) * invCell));
                int minZ = Math.Max(0, (int)MathF.Floor((pi.Z - h - HashOrigin.Z) * invCell));
                int maxZ = Math.Min(GridZ - 1, (int)MathF.Floor((pi.Z + h - HashOrigin.Z) * invCell));

                Vector3 dp = Vector3.Zero;

                for (int cy = minY; cy <= maxY; cy++)
                {
                    int yOff = cy * GridX * GridZ;
                    for (int cz = minZ; cz <= maxZ; cz++)
                    {
                        int zOff = yOff + cz * GridX;
                        for (int cx = minX; cx <= maxX; cx++)
                        {
                            int j = _cellHead[zOff + cx];
                            int count = 0;
                            while (j != -1 && count < MaxNeighborsPerCell)
                            {
                                if (j != i)
                                {
                                    Vector3 diff = pi - _predPos[j];
                                    float r2 = diff.LengthSquared();
                                    if (r2 < h2)
                                    {
                                        float r = MathF.Sqrt(r2);
                                        if (r <= 1e-4f)
                                        {
                                            dp += DeterministicNudge(i, j) * (0.04f * h);
                                        }
                                        else
                                        {
                                            float lambdaJ = _lambda[j];
                                            float ratio = WPoly6(r2, h2) * invWDq;
                                            float rSq = ratio * ratio;
                                            float sCorr = -kCorr * (rSq * rSq);
                                            dp += (lambdaI + lambdaJ + sCorr) * GradSpiky(diff, r, h);

                                            // Mild mid-range surface-tension cohesion keeps free-surface water fused into sheets
                                            if (r > 0.42f * h && lambdaI == 0f && lambdaJ == 0f)
                                            {
                                                float tCoh = (r - 0.42f * h) / (0.58f * h);
                                                float cohW = MathF.Sin(tCoh * MathF.PI) * kCorr * 2.6f;
                                                dp -= (diff / r) * (cohW * rho0 * h);
                                            }
                                        }
                                    }
                                }
                                j = _particleNext[j];
                                count++;
                            }
                        }
                    }
                }

                dp /= rho0;
                float dpLenSq = dp.LengthSquared();
                if (dpLenSq > maxDp * maxDp)
                {
                    dp *= maxDp / MathF.Sqrt(dpLenSq);
                }
                _deltaPos[i] = dp;
            }

            // 3c. Apply delta-position + re-project baseplate & 3D occupancy constraints
            for (int i = 0; i < _activeCount; i++)
            {
                Vector3 prevP = _predPos[i];
                Vector3 newP = prevP + _deltaPos[i];
                Vector3 dummyVel = Vector3.Zero;
                ResolveBaseplateCollision(prevP, ref newP, ref dummyVel);
                ResolveOccupancyCollision(prevP, ref newP, ref dummyVel);
                _predPos[i] = newP;
            }
        }

        // 4. Derive velocities from position deltas into scratch array
        float invDt = 1.0f / dt;
        float maxSpdSq = MaxSpeed * MaxSpeed;
        for (int i = 0; i < _activeCount; i++)
        {
            Vector3 pStar = _predPos[i];
            Vector3 v = (pStar - _pos[i]) * invDt;

            if (MathF.Abs(pStar.X) <= BaseplateHalfSize &&
                MathF.Abs(pStar.Z) <= BaseplateHalfSize &&
                pStar.Y <= ParticleCollisionRadius + 0.04f)
            {
                v.X *= 0.955f;
                v.Z *= 0.955f;
                if (v.Y < 0f) v.Y = 0f;
            }

            float spdSq = v.LengthSquared();
            if (spdSq > maxSpdSq) v *= MaxSpeed / MathF.Sqrt(spdSq);
            _velScratch[i] = v;
        }

        // 5. XSPH Viscosity smoothing, velocity-based foam crests, and position commit
        for (int i = 0; i < _activeCount; i++)
        {
            Vector3 pi = _predPos[i];
            Vector3 vi = _velScratch[i];
            float rhoI = MathF.Max(_density[i], rho0);

            int minX = Math.Max(0, (int)MathF.Floor((pi.X - h - HashOrigin.X) * invCell));
            int maxX = Math.Min(GridX - 1, (int)MathF.Floor((pi.X + h - HashOrigin.X) * invCell));
            int minY = Math.Max(0, (int)MathF.Floor((pi.Y - h - HashOrigin.Y) * invCell));
            int maxY = Math.Min(GridY - 1, (int)MathF.Floor((pi.Y + h - HashOrigin.Y) * invCell));
            int minZ = Math.Max(0, (int)MathF.Floor((pi.Z - h - HashOrigin.Z) * invCell));
            int maxZ = Math.Min(GridZ - 1, (int)MathF.Floor((pi.Z + h - HashOrigin.Z) * invCell));

            Vector3 viscSum = Vector3.Zero;
            float weightSum = 0f;
            float shearAcc = 0f;
            int neighborCnt = 0;

            for (int cy = minY; cy <= maxY; cy++)
            {
                int yOff = cy * GridX * GridZ;
                for (int cz = minZ; cz <= maxZ; cz++)
                {
                    int zOff = yOff + cz * GridX;
                    for (int cx = minX; cx <= maxX; cx++)
                    {
                        int j = _cellHead[zOff + cx];
                        int count = 0;
                        while (j != -1 && count < MaxNeighborsPerCell)
                        {
                            if (j != i)
                            {
                                Vector3 diff = pi - _predPos[j];
                                float r2 = diff.LengthSquared();
                                if (r2 < h2)
                                {
                                    float w = WPoly6(r2, h2) / rhoI;
                                    Vector3 vDiff = _velScratch[j] - vi;
                                    viscSum += vDiff * w;
                                    weightSum += w;
                                    shearAcc += vDiff.Length() * w;
                                    neighborCnt++;
                                }
                            }
                            j = _particleNext[j];
                            count++;
                        }
                    }
                }
            }

            float xsphScale = cXsph;
            if (weightSum > 0f && xsphScale * weightSum > 0.85f)
                xsphScale = 0.85f / weightSum;

            Vector3 vFinal = vi + viscSum * xsphScale;
            float spd = vFinal.Length();
            if (spd > MaxSpeed)
            {
                vFinal *= MaxSpeed / spd;
                spd = MaxSpeed;
            }

            float surfaceFactor = Math.Clamp(1.0f - neighborCnt / 20.0f, 0f, 1f);
            float speedFoam = SmoothStep(3.2f, 16.0f, spd);
            float shearFoam = Math.Clamp(shearAcc * 0.25f, 0f, 1f);
            float targetFoam = Math.Clamp(speedFoam * (0.45f + 0.55f * surfaceFactor) + shearFoam * 0.45f, 0f, 1f);
            float prevFoam = _foam[i];
            float foam = targetFoam > prevFoam
                ? prevFoam + (targetFoam - prevFoam) * Math.Clamp(dt * 10.0f, 0f, 1f)
                : MathF.Max(0f, prevFoam - dt * 0.65f);

            _vel[i] = vFinal;
            _foam[i] = foam;
            _pos[i] = pi;
        }
    }

    private void ClearTouchedHashCells()
    {
        for (int i = 0; i < _touchedCellCount; i++)
        {
            _cellHead[_touchedCells[i]] = -1;
        }
        _touchedCellCount = 0;
    }

    private void BuildSpatialHash(float invCell)
    {
        ClearTouchedHashCells();

        for (int i = 0; i < _activeCount; i++)
        {
            Vector3 p = _predPos[i];
            int cx = (int)MathF.Floor((p.X - HashOrigin.X) * invCell);
            int cy = (int)MathF.Floor((p.Y - HashOrigin.Y) * invCell);
            int cz = (int)MathF.Floor((p.Z - HashOrigin.Z) * invCell);

            if ((uint)cx >= GridX || (uint)cy >= GridY || (uint)cz >= GridZ)
            {
                _particleNext[i] = -1;
                continue;
            }

            int cellIdx = cx + cz * GridX + cy * GridX * GridZ;
            int prev = _cellHead[cellIdx];
            if (prev == -1)
            {
                _touchedCells[_touchedCellCount++] = cellIdx;
            }
            _cellHead[cellIdx] = i;
            _particleNext[i] = prev;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ResolveBaseplateCollision(Vector3 prevPos, ref Vector3 nextPos, ref Vector3 vel)
    {
        if (MathF.Abs(nextPos.X) <= BaseplateHalfSize && MathF.Abs(nextPos.Z) <= BaseplateHalfSize)
        {
            if (prevPos.Y >= -0.25f && nextPos.Y < ParticleCollisionRadius)
            {
                nextPos.Y = ParticleCollisionRadius;
                if (vel.Y < 0f) vel.Y = -vel.Y * 0.02f;
                vel.X *= 0.945f;
                vel.Z *= 0.945f;
            }
            else if (prevPos.Y < -0.25f && nextPos.Y > -2.15f && nextPos.Y < ParticleCollisionRadius)
            {
                float dx = BaseplateHalfSize - MathF.Abs(nextPos.X);
                float dz = BaseplateHalfSize - MathF.Abs(nextPos.Z);
                if (dx < dz)
                {
                    float sx = nextPos.X >= 0f ? 1f : -1f;
                    nextPos.X = sx * (BaseplateHalfSize + WallCollisionMargin);
                    vel.X = sx * MathF.Abs(vel.X) * 0.25f;
                }
                else
                {
                    float sz = nextPos.Z >= 0f ? 1f : -1f;
                    nextPos.Z = sz * (BaseplateHalfSize + WallCollisionMargin);
                    vel.Z = sz * MathF.Abs(vel.Z) * 0.25f;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ResolveOccupancyCollision(Vector3 prevPos, ref Vector3 nextPos, ref Vector3 vel)
    {
        float invCell = 1.0f / MathF.Max(CellSize, 1e-4f);
        bool collidedAny = false;

        for (int pass = 0; pass < 2; pass++)
        {
            int ox = (int)MathF.Floor((nextPos.X - GridOrigin.X) * invCell);
            int oy = (int)MathF.Floor((nextPos.Y - GridOrigin.Y) * invCell);
            int oz = (int)MathF.Floor((nextPos.Z - GridOrigin.Z) * invCell);

            if ((uint)ox >= GridX || (uint)oy >= GridY || (uint)oz >= GridZ)
                return collidedAny;

            if (_occupancyGrid[OccupancyIndex(ox, oy, oz)] == 0)
                return collidedAny;

            collidedAny = true;

            float minX = GridOrigin.X + ox * CellSize;
            float minY = GridOrigin.Y + oy * CellSize;
            float minZ = GridOrigin.Z + oz * CellSize;
            float maxX = minX + CellSize;
            float maxY = minY + CellSize;
            float maxZ = minZ + CellSize;

            int px = (int)MathF.Floor((prevPos.X - GridOrigin.X) * invCell);
            int py = (int)MathF.Floor((prevPos.Y - GridOrigin.Y) * invCell);
            int pz = (int)MathF.Floor((prevPos.Z - GridOrigin.Z) * invCell);

            // Exact ray-AABB slab entry when arriving from an empty cell (handles diagonal & fast wall hits cleanly)
            if ((px != ox || py != oy || pz != oz) && GetOccupancyCell(px, py, pz) == 0)
            {
                Vector3 delta = nextPos - prevPos;
                float bestT = -1.0f;
                int hitAxis = -1;
                float hitCoord = 0f;

                if (prevPos.X <= minX && delta.X > 1e-6f)
                {
                    float t = (minX - prevPos.X) / delta.X;
                    if (t >= bestT) { bestT = t; hitAxis = 0; hitCoord = minX - WallCollisionMargin; }
                }
                else if (prevPos.X >= maxX && delta.X < -1e-6f)
                {
                    float t = (maxX - prevPos.X) / delta.X;
                    if (t >= bestT) { bestT = t; hitAxis = 1; hitCoord = maxX + WallCollisionMargin; }
                }

                if (prevPos.Y <= minY && delta.Y > 1e-6f)
                {
                    float t = (minY - prevPos.Y) / delta.Y;
                    if (t >= bestT) { bestT = t; hitAxis = 2; hitCoord = minY - WallCollisionMargin; }
                }
                else if (prevPos.Y >= maxY && delta.Y < -1e-6f)
                {
                    float t = (maxY - prevPos.Y) / delta.Y;
                    if (t >= bestT) { bestT = t; hitAxis = 3; hitCoord = maxY + WallCollisionMargin; }
                }

                if (prevPos.Z <= minZ && delta.Z > 1e-6f)
                {
                    float t = (minZ - prevPos.Z) / delta.Z;
                    if (t >= bestT) { bestT = t; hitAxis = 4; hitCoord = minZ - WallCollisionMargin; }
                }
                else if (prevPos.Z >= maxZ && delta.Z < -1e-6f)
                {
                    float t = (maxZ - prevPos.Z) / delta.Z;
                    if (t >= bestT) { bestT = t; hitAxis = 5; hitCoord = maxZ + WallCollisionMargin; }
                }

                if (hitAxis >= 0)
                {
                    switch (hitAxis)
                    {
                        case 0:
                        case 1:
                            nextPos.X = hitCoord;
                            vel.X = -vel.X * 0.12f;
                            vel.Y *= 0.94f; vel.Z *= 0.94f;
                            break;
                        case 2:
                        case 3:
                            nextPos.Y = hitCoord;
                            vel.Y = -vel.Y * 0.10f;
                            vel.X *= 0.94f; vel.Z *= 0.94f;
                            break;
                        default:
                            nextPos.Z = hitCoord;
                            vel.Z = -vel.Z * 0.12f;
                            vel.X *= 0.94f; vel.Y *= 0.94f;
                            break;
                    }
                    continue;
                }
            }

            // Fallback minimum-penetration ejection to nearest empty cardinal neighbor (e.g. spawned inside solid)
            float bestDist = float.MaxValue;
            int bestAxis = 3; // fallback: +Y
            float rx = nextPos.X - minX;
            float ry = nextPos.Y - minY;
            float rz = nextPos.Z - minZ;

            if (GetOccupancyCell(ox - 1, oy, oz) == 0 && rx < bestDist) { bestDist = rx; bestAxis = 0; }
            if (GetOccupancyCell(ox + 1, oy, oz) == 0 && (CellSize - rx) < bestDist) { bestDist = CellSize - rx; bestAxis = 1; }
            if (oy > 0 && GetOccupancyCell(ox, oy - 1, oz) == 0 && ry < bestDist) { bestDist = ry; bestAxis = 2; }
            if (GetOccupancyCell(ox, oy + 1, oz) == 0 && (CellSize - ry) < bestDist) { bestDist = CellSize - ry; bestAxis = 3; }
            if (GetOccupancyCell(ox, oy, oz - 1) == 0 && rz < bestDist) { bestDist = rz; bestAxis = 4; }
            if (GetOccupancyCell(ox, oy, oz + 1) == 0 && (CellSize - rz) < bestDist) { bestDist = CellSize - rz; bestAxis = 5; }

            switch (bestAxis)
            {
                case 0:
                    nextPos.X = minX - WallCollisionMargin;
                    vel.X = MathF.Min(vel.X, 0f) * -0.12f;
                    vel.Y *= 0.94f; vel.Z *= 0.94f;
                    break;
                case 1:
                    nextPos.X = maxX + WallCollisionMargin;
                    vel.X = MathF.Max(vel.X, 0f) * -0.12f;
                    vel.Y *= 0.94f; vel.Z *= 0.94f;
                    break;
                case 2:
                    nextPos.Y = minY - WallCollisionMargin;
                    vel.Y = MathF.Min(vel.Y, 0f) * -0.10f;
                    vel.X *= 0.94f; vel.Z *= 0.94f;
                    break;
                case 3:
                    nextPos.Y = maxY + WallCollisionMargin;
                    vel.Y = MathF.Max(vel.Y, 0f) * -0.10f;
                    vel.X *= 0.94f; vel.Z *= 0.94f;
                    break;
                case 4:
                    nextPos.Z = minZ - WallCollisionMargin;
                    vel.Z = MathF.Min(vel.Z, 0f) * -0.12f;
                    vel.X *= 0.94f; vel.Y *= 0.94f;
                    break;
                default:
                    nextPos.Z = maxZ + WallCollisionMargin;
                    vel.Z = MathF.Max(vel.Z, 0f) * -0.12f;
                    vel.X *= 0.94f; vel.Y *= 0.94f;
                    break;
            }
        }

        return collidedAny;
    }

    /// <summary>
    /// Batched coarse-grid sampler aggregating active water into 2m architectural cells
    /// for zero-GC two-way fire cooling/steam and structural impulse coupling.
    /// </summary>
    public int CollectCouplingSamples(Span<FluidCouplingSample> output, int sampleStride = 1)
    {
        return AggregateCouplingSamples(
            _pos.AsSpan(0, _activeCount),
            _vel.AsSpan(0, _activeCount),
            _life.AsSpan(0, _activeCount),
            output,
            sampleStride);
    }

    /// <summary>
    /// Aggregates arbitrary particle arrays (CPU or GPU-readback) onto the coarse 2m architectural grid.
    /// </summary>
    public int AggregateCouplingSamples(
        ReadOnlySpan<Vector3> positions,
        ReadOnlySpan<Vector3> velocities,
        ReadOnlySpan<float> lifetimes,
        Span<FluidCouplingSample> output,
        int sampleStride = 1)
    {
        int count = Math.Min(positions.Length, Math.Min(velocities.Length, lifetimes.Length));
        if (count == 0 || output.Length == 0) return 0;

        int stride = Math.Max(1, sampleStride);
        float coarseCellSize = MathF.Max(CellSize * 2.0f, 1.0f);
        float invCoarse = 1.0f / coarseCellSize;
        float invOcc = 1.0f / MathF.Max(CellSize, 1e-4f);

        for (int i = 0; i < _coarseTouchedCount; i++)
        {
            int c = _coarseTouched[i];
            _coarseCount[c] = 0;
            _coarsePosSum[c] = Vector3.Zero;
            _coarseVelSum[c] = Vector3.Zero;
            _coarseMaxSpeed[c] = 0f;
            _coarseHitFlags[c] = 0;
        }
        _coarseTouchedCount = 0;

        for (int i = 0; i < count; i += stride)
        {
            if (lifetimes[i] <= 0.05f) continue;

            Vector3 p = positions[i];
            int cx = (int)MathF.Floor((p.X - GridOrigin.X) * invCoarse);
            int cy = (int)MathF.Floor((p.Y - GridOrigin.Y) * invCoarse);
            int cz = (int)MathF.Floor((p.Z - GridOrigin.Z) * invCoarse);
            if ((uint)cx >= CoarseX || (uint)cy >= CoarseY || (uint)cz >= CoarseZ) continue;

            int cIdx = cx + cz * CoarseX + cy * CoarseX * CoarseZ;
            if (_coarseCount[cIdx] == 0)
            {
                _coarseTouched[_coarseTouchedCount++] = cIdx;
            }

            Vector3 v = velocities[i];
            float spd = v.Length();

            _coarseCount[cIdx] += stride;
            _coarsePosSum[cIdx] += p * stride;
            _coarseVelSum[cIdx] += v * stride;
            if (spd > _coarseMaxSpeed[cIdx]) _coarseMaxSpeed[cIdx] = spd;

            // Probe immediate occupancy neighborhood along velocity direction for wall/glass contact
            if (_coarseHitFlags[cIdx] != 3)
            {
                Vector3 probe = spd > 1.0f ? p + (v / spd) * (CellSize * 0.65f) : p;
                int ox = (int)MathF.Floor((probe.X - GridOrigin.X) * invOcc);
                int oy = (int)MathF.Floor((probe.Y - GridOrigin.Y) * invOcc);
                int oz = (int)MathF.Floor((probe.Z - GridOrigin.Z) * invOcc);
                byte occ = GetOccupancyCell(ox, oy, oz);
                if (occ == 1) _coarseHitFlags[cIdx] |= 1;
                else if (occ == 2) _coarseHitFlags[cIdx] |= 2;
            }
        }

        int written = 0;
        for (int i = 0; i < _coarseTouchedCount && written < output.Length; i++)
        {
            int c = _coarseTouched[i];
            int cnt = _coarseCount[c];
            if (cnt <= 0) continue;

            float invCnt = 1.0f / cnt;
            byte flags = _coarseHitFlags[c];
            output[written++] = new FluidCouplingSample(
                _coarsePosSum[c] * invCnt,
                _coarseVelSum[c] * invCnt,
                cnt,
                _coarseMaxSpeed[c],
                (flags & 1) != 0,
                (flags & 2) != 0);
        }

        return written;
    }

    public float ComputeAverageDensity()
    {
        if (_activeCount == 0) return 0f;
        double sum = 0.0;
        for (int i = 0; i < _activeCount; i++) sum += _density[i];
        return (float)(sum / _activeCount);
    }

    public int CountParticlesInBounds(Vector3 min, Vector3 max)
    {
        int total = 0;
        for (int i = 0; i < _activeCount; i++)
        {
            Vector3 p = _pos[i];
            if (p.X >= min.X && p.X <= max.X &&
                p.Y >= min.Y && p.Y <= max.Y &&
                p.Z >= min.Z && p.Z <= max.Z)
            {
                total++;
            }
        }
        return total;
    }

    public int CountParticlesBelowY(float yThreshold)
    {
        int total = 0;
        for (int i = 0; i < _activeCount; i++)
        {
            if (_pos[i].Y < yThreshold) total++;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float WPoly6(float r2, float h2)
    {
        if (r2 >= h2) return 0f;
        float d = h2 - r2;
        return _poly6Coeff * d * d * d;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector3 GradSpiky(Vector3 diff, float r, float h)
    {
        if (r <= 1e-5f || r >= h) return Vector3.Zero;
        float d = h - r;
        return diff * (_spikyGradCoeff * d * d / r);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 DeterministicNudge(int i, int j)
    {
        uint h = ((uint)i * 73856093u) ^ ((uint)j * 19349663u) ^ 0x9E3779B9u;
        float x = (h & 255u) / 127.5f - 1.0f;
        float y = ((h >> 8) & 255u) / 127.5f - 1.0f + 0.25f;
        float z = ((h >> 16) & 255u) / 127.5f - 1.0f;
        Vector3 v = new(x, y, z);
        float len = v.Length();
        return len > 1e-4f ? v / len : Vector3.UnitY;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float NextFloat()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return (x & 0x00FFFFFFu) / 16777216.0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector3 NextUnitSphere()
    {
        float z = NextFloat() * 2.0f - 1.0f;
        float phi = NextFloat() * MathF.Tau;
        float r = MathF.Sqrt(MathF.Max(0f, 1.0f - z * z));
        return new Vector3(r * MathF.Cos(phi), z, r * MathF.Sin(phi));
    }
}
