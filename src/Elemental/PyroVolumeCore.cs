using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DestructionSandbox.Elemental;

/// <summary>
/// Pure-C# 3D Eulerian Navier-Stokes Pyro Fluid Core (ZERO Godot dependencies).
/// Simulates unified volumetric Fire (Temperature + Fuel combustion), Dark Soot Smoke,
/// Dense Rising White Steam, and Mineral Demolition Dust on a 64x44x64 3D voxel grid
/// with buoyancy, global wind shear, vorticity confinement, Jacobi divergence projection,
/// solid structural obstacle deflection, semi-Lagrangian advection, and tight sparse
/// active-AABB domain tracking for ultra-fast real-time solves.
/// </summary>
public sealed class PyroVolumeCore
{
    public const int DefaultNx = 48;
    public const int DefaultNy = 32;
    public const int DefaultNz = 48;
    public const float DefaultSimHz = 16.0f;

    public int Nx { get; }
    public int Ny { get; }
    public int Nz { get; }
    public int SliceSize { get; }
    public int TotalVoxels { get; }

    public Vector3 WorldMin { get; }
    public Vector3 WorldMax { get; }
    public Vector3 WorldSize { get; }
    public float CellSizeX { get; }
    public float CellSizeY { get; }
    public float CellSizeZ { get; }
    public float InvCellX { get; }
    public float InvCellY { get; }
    public float InvCellZ { get; }

    // Velocity fields (m/s), ping-ponged each advection step
    private float[] _vx;
    private float[] _vy;
    private float[] _vz;
    private float[] _vxTmp;
    private float[] _vyTmp;
    private float[] _vzTmp;

    // Vorticity confinement scratch buffers
    private float[] _curlX;
    private float[] _curlY;
    private float[] _curlZ;
    private float[] _curlMag;

    // Pressure projection scratch buffers
    private float[] _div;
    private float[] _pressure;
    private float[] _pressureTmp;

    // Unified volumetric scalar fields (ping-ponged)
    private float[] _fuel;
    private float[] _fuelTmp;
    private float[] _temp;   // Packed to RGBAHalf R (blackbody fire + glow)
    private float[] _tempTmp;
    private float[] _smoke;  // Packed to RGBAHalf G (dark soot smoke)
    private float[] _smokeTmp;
    private float[] _steam;  // Packed to RGBAHalf B (radiant white water vapor)
    private float[] _steamTmp;
    private float[] _dust;   // Packed to RGBAHalf A (mineral demolition dust)
    private float[] _dustTmp;

    // Lightweight half-resolution (32x22x32) per-voxel material dust color field:
    // lets terracotta brick dust, warm cedar sawdust, pale concrete powder, slate steel & glass mist
    // billow simultaneously side-by-side in true distinct colors in a single raymarch pass!
    public int TintNx { get; }
    public int TintNy { get; }
    public int TintNz { get; }
    public int TintSliceSize { get; }
    public int TotalTintVoxels { get; }

    private float[] _tintR;
    private float[] _tintG;
    private float[] _tintB;
    private float[] _tintW;
    private float[] _tintRTmp;
    private float[] _tintGTmp;
    private float[] _tintBTmp;
    private float[] _tintWTmp;
    private int _prevPackedTintMinZ = int.MaxValue;
    private int _prevPackedTintMaxZ = int.MinValue;
    private bool _tintActive;

    // Solid obstacle voxel mask (0 = open air, 1 = solid structure)
    private readonly byte[] _solid;

    // Tight sparse active voxel AABB tracking (eliminates wasted work on empty air!)
    private struct VoxelBox
    {
        public int MinX, MaxX, MinY, MaxY, MinZ, MaxZ;
        public bool IsEmpty => MinX > MaxX || MinY > MaxY || MinZ > MaxZ;

        public static VoxelBox Empty => new()
        {
            MinX = int.MaxValue, MaxX = int.MinValue,
            MinY = int.MaxValue, MaxY = int.MinValue,
            MinZ = int.MaxValue, MaxZ = int.MinValue
        };

        public void Encapsulate(int minX, int maxX, int minY, int maxY, int minZ, int maxZ)
        {
            if (minX < MinX) MinX = minX;
            if (maxX > MaxX) MaxX = maxX;
            if (minY < MinY) MinY = minY;
            if (maxY > MaxY) MaxY = maxY;
            if (minZ < MinZ) MinZ = minZ;
            if (maxZ > MaxZ) MaxZ = maxZ;
        }

        public void Encapsulate(VoxelBox other)
        {
            if (other.IsEmpty) return;
            Encapsulate(other.MinX, other.MaxX, other.MinY, other.MaxY, other.MinZ, other.MaxZ);
        }

        public VoxelBox Expanded(int pad, int nx, int ny, int nz)
        {
            if (IsEmpty) return Empty;
            return new VoxelBox
            {
                MinX = Math.Clamp(MinX - pad, 1, nx - 2),
                MaxX = Math.Clamp(MaxX + pad, 1, nx - 2),
                MinY = Math.Clamp(MinY - pad, 0, ny - 2),
                MaxY = Math.Clamp(MaxY + pad, 0, ny - 2),
                MinZ = Math.Clamp(MinZ - pad, 1, nz - 2),
                MaxZ = Math.Clamp(MaxZ + pad, 1, nz - 2)
            };
        }
    }

    private VoxelBox _activeBox = VoxelBox.Empty;
    private VoxelBox _prevDirtyBox = VoxelBox.Empty;
    private int _prevPackedMinZ = int.MaxValue;
    private int _prevPackedMaxZ = int.MinValue;

    private float _accumulatorSec;
    private float _driftClock;
    private int _activeVoxelEstimate;
    private bool _hasInjectedSinceLastStep;

    public bool IsIdle => _activeVoxelEstimate == 0 && !_hasInjectedSinceLastStep && _activeBox.IsEmpty;
    public int ActiveVoxelEstimate => _activeVoxelEstimate;
    public int LastPackedMinZ { get; private set; }
    public int LastPackedMaxZ { get; private set; } = -1;
    public int LastPackedTintMinZ { get; private set; }
    public int LastPackedTintMaxZ { get; private set; } = -1;
    public int JacobiIterations { get; set; } = 3;
    public float FixedStepSec { get; set; } = 1.0f / DefaultSimHz;

    public void GetActiveWorldBounds(out Vector3 minWorld, out Vector3 maxWorld)
    {
        if (_activeBox.IsEmpty)
        {
            minWorld = WorldMin;
            maxWorld = WorldMin;
            return;
        }

        float padX = CellSizeX * 1.6f;
        float padY = CellSizeY * 1.6f;
        float padZ = CellSizeZ * 1.6f;
        minWorld = Vector3.Max(WorldMin, new Vector3(
            WorldMin.X + _activeBox.MinX * CellSizeX - padX,
            WorldMin.Y + _activeBox.MinY * CellSizeY - padY,
            WorldMin.Z + _activeBox.MinZ * CellSizeZ - padZ));
        maxWorld = Vector3.Min(WorldMax, new Vector3(
            WorldMin.X + (_activeBox.MaxX + 1) * CellSizeX + padX,
            WorldMin.Y + (_activeBox.MaxY + 1) * CellSizeY + padY,
            WorldMin.Z + (_activeBox.MaxZ + 1) * CellSizeZ + padZ));
    }

    public PyroVolumeCore(
        int nx = DefaultNx,
        int ny = DefaultNy,
        int nz = DefaultNz,
        Vector3? worldMin = null,
        Vector3? worldMax = null)
    {
        Nx = Math.Max(16, nx);
        Ny = Math.Max(16, ny);
        Nz = Math.Max(16, nz);
        SliceSize = Nx * Ny;
        TotalVoxels = SliceSize * Nz;

        TintNx = Math.Max(8, Nx / 2);
        TintNy = Math.Max(8, Ny / 2);
        TintNz = Math.Max(8, Nz / 2);
        TintSliceSize = TintNx * TintNy;
        TotalTintVoxels = TintSliceSize * TintNz;

        WorldMin = worldMin ?? new Vector3(-28.0f, 0.0f, -28.0f);
        WorldMax = worldMax ?? new Vector3(28.0f, 34.0f, 28.0f);
        WorldSize = WorldMax - WorldMin;

        CellSizeX = WorldSize.X / Nx;
        CellSizeY = WorldSize.Y / Ny;
        CellSizeZ = WorldSize.Z / Nz;
        InvCellX = 1.0f / CellSizeX;
        InvCellY = 1.0f / CellSizeY;
        InvCellZ = 1.0f / CellSizeZ;

        _vx = new float[TotalVoxels];
        _vy = new float[TotalVoxels];
        _vz = new float[TotalVoxels];
        _vxTmp = new float[TotalVoxels];
        _vyTmp = new float[TotalVoxels];
        _vzTmp = new float[TotalVoxels];

        _curlX = new float[TotalVoxels];
        _curlY = new float[TotalVoxels];
        _curlZ = new float[TotalVoxels];
        _curlMag = new float[TotalVoxels];

        _div = new float[TotalVoxels];
        _pressure = new float[TotalVoxels];
        _pressureTmp = new float[TotalVoxels];

        _fuel = new float[TotalVoxels];
        _fuelTmp = new float[TotalVoxels];
        _temp = new float[TotalVoxels];
        _tempTmp = new float[TotalVoxels];
        _smoke = new float[TotalVoxels];
        _smokeTmp = new float[TotalVoxels];
        _steam = new float[TotalVoxels];
        _steamTmp = new float[TotalVoxels];
        _dust = new float[TotalVoxels];
        _dustTmp = new float[TotalVoxels];

        _tintR = new float[TotalTintVoxels];
        _tintG = new float[TotalTintVoxels];
        _tintB = new float[TotalTintVoxels];
        _tintW = new float[TotalTintVoxels];
        _tintRTmp = new float[TotalTintVoxels];
        _tintGTmp = new float[TotalTintVoxels];
        _tintBTmp = new float[TotalTintVoxels];
        _tintWTmp = new float[TotalTintVoxels];

        _solid = new byte[TotalVoxels];
    }

    public int Index(int x, int y, int z) => (z * Ny + y) * Nx + x;

    /// <summary>
    /// Copies structural occupancy bytes (canonical layout <c>x + z * sizeX + y * sizeX * sizeZ</c>)
    /// into the solver's solid obstacle mask. Value 1 = solid obstacle; 0 or 2 (window glass) stays open/vented.
    /// </summary>
    public void UpdateSolidObstaclesFromOccupancy(
        byte[] occupancy,
        int occX,
        int occY,
        int occZ,
        Vector3 occOrigin,
        float occCellSize)
    {
        if (occupancy.Length < occX * occY * occZ || occCellSize <= 0.001f)
            return;

        float invOcc = 1.0f / occCellSize;
        int occSliceY = occX * occZ;

        Parallel.For(0, Nz, z =>
        {
            float wz = WorldMin.Z + (z + 0.5f) * CellSizeZ;
            int oz = (int)MathF.Floor((wz - occOrigin.Z) * invOcc);
            int zOff = z * SliceSize;

            for (int y = 0; y < Ny; y++)
            {
                float wy = WorldMin.Y + (y + 0.5f) * CellSizeY;
                int oy = (int)MathF.Floor((wy - occOrigin.Y) * invOcc);
                int rowOff = zOff + y * Nx;

                if (oz < 0 || oz >= occZ || oy < 0 || oy >= occY)
                {
                    Array.Clear(_solid, rowOff, Nx);
                    continue;
                }

                int occRow = oy * occSliceY + oz * occX;
                for (int x = 0; x < Nx; x++)
                {
                    float wx = WorldMin.X + (x + 0.5f) * CellSizeX;
                    int ox = (int)MathF.Floor((wx - occOrigin.X) * invOcc);
                    if (ox >= 0 && ox < occX)
                        _solid[rowOff + x] = occupancy[occRow + ox] == 1 ? (byte)1 : (byte)0;
                    else
                        _solid[rowOff + x] = 0;
                }
            }
        });
    }

    public void ClearAll()
    {
        Array.Clear(_vx);
        Array.Clear(_vy);
        Array.Clear(_vz);
        Array.Clear(_vxTmp);
        Array.Clear(_vyTmp);
        Array.Clear(_vzTmp);
        Array.Clear(_fuel);
        Array.Clear(_fuelTmp);
        Array.Clear(_temp);
        Array.Clear(_tempTmp);
        Array.Clear(_smoke);
        Array.Clear(_smokeTmp);
        Array.Clear(_steam);
        Array.Clear(_steamTmp);
        Array.Clear(_dust);
        Array.Clear(_dustTmp);
        Array.Clear(_tintR);
        Array.Clear(_tintG);
        Array.Clear(_tintB);
        Array.Clear(_tintW);
        Array.Clear(_tintRTmp);
        Array.Clear(_tintGTmp);
        Array.Clear(_tintBTmp);
        Array.Clear(_tintWTmp);
        Array.Clear(_pressure);
        Array.Clear(_pressureTmp);
        _activeBox = VoxelBox.Empty;
        _prevDirtyBox = VoxelBox.Empty;
        _prevPackedMinZ = 0;
        _prevPackedMaxZ = Nz - 1;
        _prevPackedTintMinZ = 0;
        _prevPackedTintMaxZ = TintNz - 1;
        _tintActive = false;
        _accumulatorSec = 0f;
        _driftClock = 0f;
        _activeVoxelEstimate = 0;
        _hasInjectedSinceLastStep = false;
    }

    public void EraseSphere(Vector3 worldPos, float radius)
    {
        if (radius <= 0.05f || _activeBox.IsEmpty) return;

        float rSq = radius * radius;
        int minX = Math.Clamp((int)MathF.Floor((worldPos.X - radius - WorldMin.X) / CellSizeX), 0, Nx - 1);
        int maxX = Math.Clamp((int)MathF.Ceiling((worldPos.X + radius - WorldMin.X) / CellSizeX), 0, Nx - 1);
        int minY = Math.Clamp((int)MathF.Floor((worldPos.Y - radius - WorldMin.Y) / CellSizeY), 0, Ny - 1);
        int maxY = Math.Clamp((int)MathF.Ceiling((worldPos.Y + radius - WorldMin.Y) / CellSizeY), 0, Ny - 1);
        int minZ = Math.Clamp((int)MathF.Floor((worldPos.Z - radius - WorldMin.Z) / CellSizeZ), 0, Nz - 1);
        int maxZ = Math.Clamp((int)MathF.Ceiling((worldPos.Z + radius - WorldMin.Z) / CellSizeZ), 0, Nz - 1);

        for (int z = minZ; z <= maxZ; z++)
        {
            float wz = WorldMin.Z + (z + 0.5f) * CellSizeZ;
            float dz = wz - worldPos.Z;
            int zOff = z * Ny * Nx;

            for (int y = minY; y <= maxY; y++)
            {
                float wy = WorldMin.Y + (y + 0.5f) * CellSizeY;
                float dy = wy - worldPos.Y;
                int rowOff = zOff + y * Nx;

                for (int x = minX; x <= maxX; x++)
                {
                    float wx = WorldMin.X + (x + 0.5f) * CellSizeX;
                    float dx = wx - worldPos.X;
                    if (dx * dx + dy * dy + dz * dz > rSq) continue;

                    int idx = rowOff + x;
                    _fuel[idx] = 0f;
                    _temp[idx] = 0f;
                    _smoke[idx] = 0f;
                    _steam[idx] = 0f;
                    _dust[idx] = 0f;
                    _vx[idx] = 0f;
                    _vy[idx] = 0f;
                    _vz[idx] = 0f;
                }
            }
        }
    }

    /// <summary>
    /// Smoothly dissolves active volumetric plumes during Time Rewind so reconstructed intact
    /// structures are revealed cleanly without stale blast smoke lingering over them.
    /// </summary>
    public bool ApplyRewindFade(float dt)
    {
        if (IsIdle || dt <= 0f) return false;

        var box = _activeBox;
        if (box.IsEmpty)
        {
            _activeVoxelEstimate = 0;
            _hasInjectedSinceLastStep = false;
            return false;
        }

        float fade = MathF.Exp(-2.8f * dt);
        int active = 0;
        var nextBox = VoxelBox.Empty;
        object boxLock = new();

        Parallel.For(box.MinZ, box.MaxZ + 1, () => (count: 0, localBox: VoxelBox.Empty), (z, _, state) =>
        {
            int zOff = z * SliceSize;
            for (int y = box.MinY; y <= box.MaxY; y++)
            {
                int rowOff = zOff + y * Nx;
                for (int x = box.MinX; x <= box.MaxX; x++)
                {
                    int i = rowOff + x;
                    float t = _temp[i] * fade;
                    float s = _smoke[i] * fade;
                    float st = _steam[i] * fade;
                    float d = _dust[i] * fade;
                    float f = _fuel[i] * fade;

                    _temp[i] = t < 0.004f ? 0f : t;
                    _smoke[i] = s < 0.004f ? 0f : s;
                    _steam[i] = st < 0.004f ? 0f : st;
                    _dust[i] = d < 0.004f ? 0f : d;
                    _fuel[i] = f < 0.004f ? 0f : f;

                    if (_temp[i] > 0f || _smoke[i] > 0f || _steam[i] > 0f || _dust[i] > 0f || _fuel[i] > 0f)
                    {
                        state.count++;
                        state.localBox.Encapsulate(x, x, y, y, z, z);
                    }
                    else
                    {
                        _vx[i] = 0f; _vy[i] = 0f; _vz[i] = 0f;
                    }
                }
            }
            return state;
        }, state =>
        {
            if (state.count > 0)
            {
                Interlocked.Add(ref active, state.count);
                lock (boxLock) nextBox.Encapsulate(state.localBox);
            }
        });

        _prevDirtyBox.Encapsulate(box);
        _activeBox = nextBox;
        _activeVoxelEstimate = active;
        _hasInjectedSinceLastStep = false;
        return true;
    }

    /// <summary>
    /// Injects continuous fire combustion (fuel + temperature + dark soot smoke + buoyant updraft)
    /// from burning structural nodes, burning debris, or fuel puddles.
    /// </summary>
    public void InjectFireSource(
        Vector3 worldPos,
        float radius,
        float tempRate,
        float fuelRate,
        float smokeRate,
        float upwardVel,
        float dt,
        float jitterPhase = 0f)
    {
        float r = Math.Clamp(radius, 0.7f, 12.0f);
        ComputeVoxelBounds(worldPos, r, out int minX, out int maxX, out int minY, out int maxY, out int minZ, out int maxZ);
        if (minX > maxX || minY > maxY || minZ > maxZ) return;

        float invR = 1.0f / r;
        float dtScale = Math.Clamp(dt, 0.004f, 0.1f);
        bool touched = false;

        for (int z = minZ; z <= maxZ; z++)
        {
            float dz = (WorldMin.Z + (z + 0.5f) * CellSizeZ) - worldPos.Z;
            int zOff = z * SliceSize;
            for (int y = minY; y <= maxY; y++)
            {
                float dy = (WorldMin.Y + (y + 0.5f) * CellSizeY) - worldPos.Y;
                int rowOff = zOff + y * Nx;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = rowOff + x;
                    if (_solid[idx] != 0) continue;

                    float dx = (WorldMin.X + (x + 0.5f) * CellSizeX) - worldPos.X;
                    float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (dist >= r) continue;

                    float w = 1.0f - dist * invR;
                    w *= w;

                    float n = 0.72f + 0.34f * MathF.Sin(x * 2.31f + y * 1.91f + z * 2.67f + jitterPhase * 7.9f);
                    float wn = w * n;

                    float addFuel = fuelRate * wn * dtScale;
                    float targetTemp = tempRate * wn;
                    float addSmoke = smokeRate * wn * dtScale;

                    _fuel[idx] = MathF.Min(2.40f, _fuel[idx] + addFuel);
                    _temp[idx] = MathF.Min(4.50f, MathF.Max(_temp[idx], targetTemp * 0.90f) + targetTemp * dtScale * 1.65f);
                    _smoke[idx] = MathF.Min(1.60f, _smoke[idx] + addSmoke);
                    _vy[idx] = MathF.Min(30.0f, _vy[idx] + upwardVel * wn * dtScale * 5.0f);
                    touched = true;
                }
            }
        }

        if (touched)
        {
            _activeBox.Encapsulate(minX, maxX, minY, maxY, minZ, maxZ);
            _hasInjectedSinceLastStep = true;
        }
    }

    /// <summary>
    /// Injects realistic, crisp flickering wood/fuel flame tongues (T = 1.85..2.55, tight flame radius
    /// 0.65..1.15m over lower 0..2.8m) transitioning smoothly into a dramatic towering DARK CHARCOAL-BLACK
    /// smoke plume rising 6-10m above the flames and curving visibly downwind along <paramref name="windVec"/>.
    /// </summary>
    public void InjectBurningColumn(
        Vector3 worldPos,
        float baseRadius,
        float columnHeight,
        float tempPeak,
        float fuelRate,
        float smokeRate,
        float upwardVel,
        Vector3 windVec,
        float dt,
        float jitterPhase,
        bool injectFlames = true,
        bool injectSmoke = true)
    {
        float flameR = Math.Clamp(baseRadius, 0.38f, 1.90f);
        float flameH = Math.Clamp(columnHeight, 1.05f, 4.6f);
        float smokeStartY = flameH * 1.12f;
        float smokeTopH = Math.Clamp(smokeStartY + MathF.Min(5.0f, flameH * 1.45f), 2.8f, 11.2f);
        float windLen = MathF.Sqrt(windVec.X * windVec.X + windVec.Z * windVec.Z);
        float windLeanX = windVec.X * 0.88f;
        float windLeanZ = windVec.Z * 0.88f;

        float smokeMaxR = Math.Clamp(flameR * 1.05f + 0.45f, 0.72f, 2.15f);
        float maxH = injectSmoke ? smokeTopH : (flameH + 0.55f);
        float maxR = injectSmoke ? smokeMaxR : (flameR * 1.38f + 0.5f);
        float minWx = worldPos.X + MathF.Min(0f, windLeanX) - maxR - 0.6f;
        float maxWx = worldPos.X + MathF.Max(0f, windLeanX) + maxR + 0.6f;
        float minWz = worldPos.Z + MathF.Min(0f, windLeanZ) - maxR - 0.6f;
        float maxWz = worldPos.Z + MathF.Max(0f, windLeanZ) + maxR + 0.6f;

        int minX = Math.Clamp((int)MathF.Floor((minWx - WorldMin.X) * InvCellX), 1, Nx - 2);
        int maxX = Math.Clamp((int)MathF.Ceiling((maxWx - WorldMin.X) * InvCellX), 1, Nx - 2);
        int minY = Math.Clamp((int)MathF.Floor((worldPos.Y - 0.35f - WorldMin.Y) * InvCellY), 0, Ny - 2);
        int maxY = Math.Clamp((int)MathF.Ceiling((worldPos.Y + maxH - WorldMin.Y) * InvCellY), 0, Ny - 2);
        int minZ = Math.Clamp((int)MathF.Floor((minWz - WorldMin.Z) * InvCellZ), 1, Nz - 2);
        int maxZ = Math.Clamp((int)MathF.Ceiling((maxWz - WorldMin.Z) * InvCellZ), 1, Nz - 2);
        if (minX > maxX || minY > maxY || minZ > maxZ) return;

        float dtScale = Math.Clamp(dt, 0.008f, 0.10f);
        // Sweet spot for AgX two-regime blackbody: vibrant saturated fiery orange-amber (NEVER white snowball!)
        float clampedTemp = Math.Clamp(tempPeak, 2.35f, 2.78f);
        bool touched = false;

        // Gentle slow plume sway so smoke moves smoothly with fluid velocity instead of vibrating
        float offX = MathF.Sin(jitterPhase * 0.55f) * 0.16f;
        float offZ = MathF.Cos(jitterPhase * 0.65f) * 0.16f;

        for (int z = minZ; z <= maxZ; z++)
        {
            float wz = WorldMin.Z + (z + 0.5f) * CellSizeZ;
            int zOff = z * SliceSize;
            for (int y = minY; y <= maxY; y++)
            {
                float wy = WorldMin.Y + (y + 0.5f) * CellSizeY;
                float relY = wy - (worldPos.Y - 0.25f);
                float hSmoke = Math.Clamp(relY / smokeTopH, 0f, 1f);
                float hFlame = relY / flameH;

                // Plume rises vertically over flames, then sweeps gracefully downwind along the breeze
                float bend = hSmoke * MathF.Sqrt(hSmoke);
                float swayX = MathF.Sin(hSmoke * 2.6f - jitterPhase * 0.55f) * 0.20f * hSmoke + windLeanX * bend + offX;
                float swayZ = MathF.Cos(hSmoke * 2.4f - jitterPhase * 0.48f) * 0.20f * hSmoke + windLeanZ * bend + offZ;
                float cx = worldPos.X + swayX;
                float cz = worldPos.Z + swayZ;

                // Crisp licking flame tongues in lower 0..flameH; dark smoke starts strictly ABOVE smokeStartY
                float localFlameR = (injectFlames && hFlame >= 0f && hFlame <= 1.0f)
                    ? flameR * (1.0f - 0.42f * hFlame)
                    : 0f;
                if (injectFlames && relY >= 0f && relY < MathF.Min(1.8f, flameH * 0.65f))
                    localFlameR = MathF.Max(localFlameR, MathF.Min(1.85f, flameR * 1.28f));
                float clearSmokeR = localFlameR * 1.35f;

                float smokeSpan = MathF.Max(1.0f, smokeTopH - smokeStartY);
                float smokeNorm = (relY - smokeStartY) / smokeSpan;
                float localSmokeR = (injectSmoke && smokeNorm >= 0f && smokeNorm <= 1.0f)
                    ? MathF.Min(smokeMaxR, flameR * 0.68f + smokeMaxR * 0.85f * MathF.Sqrt(smokeNorm))
                    : 0f;

                float invFlameR = localFlameR > 0.05f ? 1.0f / localFlameR : 0f;
                float invSmokeR = localSmokeR > 0.05f ? 1.0f / localSmokeR : 0f;

                float fireEnv = (injectFlames && hFlame >= 0f && hFlame < 1.0f)
                    ? (hFlame < 0.72f ? (1.0f - 0.14f * (hFlame / 0.72f)) : MathF.Max(0f, 0.86f * (1.0f - (hFlame - 0.72f) / 0.28f)))
                    : 0f;
                float smokeEnv = (injectSmoke && smokeNorm >= 0f && smokeNorm < 1.0f)
                    ? (smokeNorm < 0.24f ? smokeNorm / 0.24f : (smokeNorm < 0.84f ? 1.0f : MathF.Max(0f, 1.0f - (smokeNorm - 0.84f) / 0.16f)))
                    : 0f;

                if (fireEnv <= 0.02f && smokeEnv <= 0.02f) continue;

                int rowOff = zOff + y * Nx;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = rowOff + x;
                    if (_solid[idx] != 0) continue;

                    float wx = WorldMin.X + (x + 0.5f) * CellSizeX;
                    float dx = wx - cx;
                    float dz = wz - cz;
                    float hDist = MathF.Sqrt(dx * dx + dz * dz);
                    if (hDist >= localSmokeR && hDist >= clearSmokeR) continue;

                    // 1. Calm billowing dark charcoal smoke plume rising and spreading smoothly via 3D advection
                    if (smokeEnv > 0.02f && hDist < localSmokeR && _temp[idx] < 0.75f)
                    {
                        float sr = 1.0f - hDist * invSmokeR;
                        float puff = 0.86f + 0.14f * MathF.Cos(x * 0.9f + y * 0.7f - z * 0.9f - jitterPhase * 0.85f);
                        float targetSmoke = MathF.Min(1.75f, smokeRate * smokeEnv * MathF.Sqrt(sr) * puff);
                        _smoke[idx] = MathF.Min(1.75f, MathF.Max(_smoke[idx], targetSmoke * 0.88f) + targetSmoke * dtScale * 1.6f);
                        _vy[idx] = MathF.Min(22.0f, MathF.Max(_vy[idx], (upwardVel * 0.68f) * (0.45f + 0.55f * sr)));
                        if (windLen > 0.1f)
                        {
                            _vx[idx] = Math.Clamp(_vx[idx] + windVec.X * 0.52f * dtScale * 6.0f, -26f, 26f);
                            _vz[idx] = Math.Clamp(_vz[idx] + windVec.Z * 0.52f * dtScale * 6.0f, -26f, 26f);
                        }
                        touched = true;
                    }

                    // 2. Crisp, vivid fiery orange-amber licking tongues + soot-free front air halo!
                    if (fireEnv > 0.02f && hDist < clearSmokeR)
                    {
                        // Clear any black soot veil wrapping in front of active flames so orange tongues shine cleanly!
                        _smoke[idx] = MathF.Min(_smoke[idx], 0.04f);

                        if (hDist < localFlameR)
                        {
                            float fr = 1.0f - hDist * invFlameR;
                            float tongue = 0.88f + 0.24f * MathF.Sin(x * 3.1f - y * 2.1f + z * 2.7f - jitterPhase * 10.5f);
                            float localT = clampedTemp * fireEnv * MathF.Pow(fr, 0.24f) * tongue;
                            if (localT > 0.35f)
                            {
                                // Hard cap at 2.78f -> guaranteed rich fiery orange-amber under AgX (zero white snowball!)
                                _temp[idx] = MathF.Min(2.78f, MathF.Max(_temp[idx], localT));
                                _fuel[idx] = MathF.Min(0.85f, MathF.Max(_fuel[idx], fuelRate * 0.24f * fireEnv * fr));
                            }
                            _vy[idx] = MathF.Min(24.0f, MathF.Max(_vy[idx], upwardVel * (0.55f + 0.45f * fr)));
                        }
                        touched = true;
                    }
                }
            }
        }

        if (touched)
        {
            _activeBox.Encapsulate(minX, maxX, minY, maxY, minZ, maxZ);
            _hasInjectedSinceLastStep = true;
        }
    }

    /// <summary>
    /// Injects a Hollywood 3D mushroom explosion fireball (blinding HDR core up to T=4.8,
    /// rising fiery vertical stem, swirling dark carbonaceous soot shell, and strong buoyant
    /// vortex ring) directly into the Eulerian pyro grid.
    /// </summary>
    public void InjectExplosionVolume(
        Vector3 worldPos,
        float radius,
        float temperature,
        float fuel,
        float radialVelocity)
    {
        float r = Math.Clamp(radius, 1.6f, 4.8f);
        float outerR = r * 1.28f;
        Vector3 headCenter = new(worldPos.X, MathF.Max(1.4f, worldPos.Y + r * 0.42f), worldPos.Z);
        ComputeVoxelBounds(headCenter, outerR + 1.2f, out int minX, out int maxX, out int minY, out int maxY, out int minZ, out int maxZ);
        minY = 0; // Include ground-hugging stem root down to the slab
        if (minX > maxX || minY > maxY || minZ > maxZ) return;

        float invOuter = 1.0f / outerR;
        float invCore = 1.0f / (r * 0.82f);
        float clampedTemp = Math.Clamp(temperature, 1.6f, 4.8f);
        float clampedFuel = Math.Clamp(fuel, 0.5f, 2.6f);
        float clampedVel = Math.Clamp(radialVelocity, 8.0f, 30.0f);
        float stemRadius = r * 0.56f;
        float stemTopY = headCenter.Y + r * 0.25f;
        bool touched = false;

        for (int z = minZ; z <= maxZ; z++)
        {
            float wz = WorldMin.Z + (z + 0.5f) * CellSizeZ;
            float dz = wz - headCenter.Z;
            int zOff = z * SliceSize;
            for (int y = minY; y <= maxY; y++)
            {
                float wy = WorldMin.Y + (y + 0.5f) * CellSizeY;
                float dy = wy - headCenter.Y;
                int rowOff = zOff + y * Nx;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = rowOff + x;
                    if (_solid[idx] != 0) continue;

                    float wx = WorldMin.X + (x + 0.5f) * CellSizeX;
                    float dx = wx - headCenter.X;
                    float horizDist = MathF.Sqrt(dx * dx + dz * dz);
                    float dist = MathF.Sqrt(horizDist * horizDist + dy * dy);

                    // Check if voxel sits inside rising mushroom fireball head OR fiery vertical stem
                    bool inHead = dist < outerR;
                    bool inStem = wy <= stemTopY && horizDist < stemRadius;
                    if (!inHead && !inStem) continue;

                    float lump = 0.74f
                               + 0.18f * MathF.Sin(dx * 1.75f + dy * 2.1f) * MathF.Cos(dz * 1.85f)
                               + 0.14f * MathF.Sin((dx - dz) * 2.9f + dy * 2.4f);
                    float effDist = dist / MathF.Max(0.50f, lump);

                    float outerW = inHead ? Math.Clamp(1.0f - effDist * invOuter, 0f, 1f) : 0f;
                    float coreW = inHead ? Math.Clamp(1.0f - effDist * invCore, 0f, 1f) : 0f;
                    float stemW = inStem ? Math.Clamp(1.0f - horizDist / stemRadius, 0f, 1f) * 0.85f : 0f;
                    float combinedCore = MathF.Max(coreW, stemW);

                    if (combinedCore > 0f)
                    {
                        float cw = combinedCore * combinedCore;
                        float localT = clampedTemp * (0.55f + 0.65f * cw);
                        float localF = clampedFuel * cw * 0.90f;
                        _temp[idx] = MathF.Min(4.80f, MathF.Max(_temp[idx], localT) + localT * 0.18f);
                        _fuel[idx] = MathF.Min(2.60f, MathF.Max(_fuel[idx], localF) + localF * 0.14f);
                    }

                    // Crisp dark soot wrapping the outer fireball shell without hiding collapsing voxel rubble
                    float shellW = MathF.Max(outerW * (0.32f + 0.64f * (1.0f - coreW * 0.72f)), stemW * 0.42f);
                    float localSmoke = 0.72f * shellW;
                    _smoke[idx] = MathF.Min(1.18f, MathF.Max(_smoke[idx], localSmoke) + localSmoke * 0.13f);

                    // Upward buoyant mushroom cap + vortex swirl
                    float invDist = dist > 0.05f ? 1.0f / dist : 0f;
                    float invH = horizDist > 0.05f ? 1.0f / horizDist : 0f;
                    float velMag = clampedVel * MathF.Max(outerW, stemW);
                    float swirl = 5.2f * MathF.Max(outerW, stemW);

                    _vx[idx] = Math.Clamp(_vx[idx] + dx * invDist * velMag * 0.52f - dz * invH * swirl, -30f, 30f);
                    _vy[idx] = Math.Clamp(_vy[idx] + (0.78f + 0.55f * combinedCore) * velMag, -16f, 34f);
                    _vz[idx] = Math.Clamp(_vz[idx] + dz * invDist * velMag * 0.52f + dx * invH * swirl, -30f, 30f);
                    touched = true;
                }
            }
        }

        if (touched)
        {
            _activeBox.Encapsulate(minX, maxX, minY, maxY, minZ, maxZ);
            _hasInjectedSinceLastStep = true;
        }
    }

    /// <summary>
    /// Injects a dramatic low ground-hugging radial concussive shock-dust collar along Y = 0.2..2.0m
    /// rushing outward beneath an explosion's rising mushroom stem.
    /// </summary>
    public void InjectShockDustCollar(Vector3 worldPos, float blastRadius, float intensity = 1.65f)
    {
        float innerR = Math.Clamp(blastRadius * 0.35f, 1.0f, 3.2f);
        float outerR = Math.Clamp(blastRadius * 1.45f, 3.5f, 9.5f);
        float collarHeight = 2.2f;

        int minX = Math.Clamp((int)MathF.Floor((worldPos.X - outerR - WorldMin.X) * InvCellX), 1, Nx - 2);
        int maxX = Math.Clamp((int)MathF.Ceiling((worldPos.X + outerR - WorldMin.X) * InvCellX), 1, Nx - 2);
        int minY = 0;
        int maxY = Math.Clamp((int)MathF.Ceiling((collarHeight - WorldMin.Y) * InvCellY), 1, Ny - 2);
        int minZ = Math.Clamp((int)MathF.Floor((worldPos.Z - outerR - WorldMin.Z) * InvCellZ), 1, Nz - 2);
        int maxZ = Math.Clamp((int)MathF.Ceiling((worldPos.Z + outerR - WorldMin.Z) * InvCellZ), 1, Nz - 2);
        if (minX > maxX || minZ > maxZ) return;

        float ringCenter = (innerR + outerR) * 0.5f;
        float ringHalfW = MathF.Max(0.8f, (outerR - innerR) * 0.5f);
        bool touched = false;

        for (int z = minZ; z <= maxZ; z++)
        {
            float dz = (WorldMin.Z + (z + 0.5f) * CellSizeZ) - worldPos.Z;
            int zOff = z * SliceSize;
            for (int y = minY; y <= maxY; y++)
            {
                float wy = WorldMin.Y + (y + 0.5f) * CellSizeY;
                float yW = Math.Clamp(1.0f - wy / collarHeight, 0f, 1f);
                int rowOff = zOff + y * Nx;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = rowOff + x;
                    if (_solid[idx] != 0) continue;

                    float dx = (WorldMin.X + (x + 0.5f) * CellSizeX) - worldPos.X;
                    float hDist = MathF.Sqrt(dx * dx + dz * dz);
                    if (hDist < innerR * 0.5f || hDist > outerR) continue;

                    float ringW = Math.Clamp(1.0f - MathF.Abs(hDist - ringCenter) / ringHalfW, 0f, 1f);
                    float w = ringW * (0.45f + 0.55f * yW);
                    if (w <= 0.02f) continue;

                    float localDust = intensity * 1.15f * w;
                    _dust[idx] = MathF.Min(1.75f, MathF.Max(_dust[idx], localDust) + localDust * 0.25f);
                    StampDustTintAtVoxel(x, y, z, 0.745f, 0.725f, 0.690f, localDust * 0.65f);

                    float invH = hDist > 0.05f ? 1.0f / hDist : 0f;
                    float rush = 18.0f * w;
                    _vx[idx] = Math.Clamp(_vx[idx] + dx * invH * rush, -30f, 30f);
                    _vy[idx] = Math.Clamp(_vy[idx] + 3.2f * w, -16f, 22f);
                    _vz[idx] = Math.Clamp(_vz[idx] + dz * invH * rush, -30f, 30f);
                    touched = true;
                }
            }
        }

        if (touched)
        {
            _activeBox.Encapsulate(minX, maxX, minY, maxY, minZ, maxZ);
            _hasInjectedSinceLastStep = true;
        }
    }

    /// <summary>
    /// Ultra-fast 2x2x2 voxel smoke &amp; ember trail injector called along arcing flaming cinder paths.
    /// </summary>
    public void InjectCinderTrail(Vector3 worldPos, float heat, float smokeAmount)
    {
        int cx = (int)MathF.Floor((worldPos.X - WorldMin.X) * InvCellX);
        int cy = (int)MathF.Floor((worldPos.Y - WorldMin.Y) * InvCellY);
        int cz = (int)MathF.Floor((worldPos.Z - WorldMin.Z) * InvCellZ);
        if (cx < 1 || cx >= Nx - 1 || cy < 0 || cy >= Ny - 1 || cz < 1 || cz >= Nz - 1)
            return;

        int minX = Math.Max(1, cx);
        int maxX = Math.Min(Nx - 2, cx + 1);
        int minY = Math.Max(0, cy);
        int maxY = Math.Min(Ny - 2, cy + 1);
        int minZ = Math.Max(1, cz);
        int maxZ = Math.Min(Nz - 2, cz + 1);
        bool touched = false;

        for (int z = minZ; z <= maxZ; z++)
        {
            int zOff = z * SliceSize;
            for (int y = minY; y <= maxY; y++)
            {
                int rowOff = zOff + y * Nx;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = rowOff + x;
                    if (_solid[idx] != 0) continue;
                    _smoke[idx] = MathF.Min(1.45f, _smoke[idx] + smokeAmount);
                    if (heat > 0.1f)
                        _temp[idx] = MathF.Min(3.40f, MathF.Max(_temp[idx], heat));
                    _vy[idx] = MathF.Min(20.0f, _vy[idx] + 1.4f);
                    touched = true;
                }
            }
        }

        if (touched)
        {
            _activeBox.Encapsulate(minX, maxX, minY, maxY, minZ, maxZ);
            _hasInjectedSinceLastStep = true;
        }
    }

    /// <summary>
    /// Injects wispy rising white volumetric steam (B channel) and quenches overlapping fire
    /// when water contacts burning zones.
    /// </summary>
    public void InjectSteamBurst(Vector3 worldPos, float radius, float intensity, float upwardVel = 8.5f)
    {
        float r = Math.Clamp(radius, 0.85f, 3.4f);
        ComputeVoxelBounds(worldPos, r, out int minX, out int maxX, out int minY, out int maxY, out int minZ, out int maxZ);
        if (minX > maxX || minY > maxY || minZ > maxZ) return;

        float invR = 1.0f / r;
        float clampedInt = Math.Clamp(intensity, 0.15f, 2.2f);
        bool touched = false;

        for (int z = minZ; z <= maxZ; z++)
        {
            float dz = (WorldMin.Z + (z + 0.5f) * CellSizeZ) - worldPos.Z;
            int zOff = z * SliceSize;
            for (int y = minY; y <= maxY; y++)
            {
                float dy = (WorldMin.Y + (y + 0.5f) * CellSizeY) - worldPos.Y;
                int rowOff = zOff + y * Nx;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = rowOff + x;
                    if (_solid[idx] != 0) continue;

                    float dx = (WorldMin.X + (x + 0.5f) * CellSizeX) - worldPos.X;
                    float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (dist >= r) continue;

                    float w = 1.0f - dist * invR;
                    float w2 = w * (0.40f + 0.60f * w);

                    // Quench flame temperature & fuel sharply where water vaporizes
                    _temp[idx] *= Math.Clamp(1.0f - 0.72f * w, 0.08f, 1.0f);
                    _fuel[idx] *= Math.Clamp(1.0f - 0.80f * w, 0.05f, 1.0f);

                    // Cap steam cleanly so it rises as vivid wispy vapor rather than a solid clay ball
                    float localSteam = clampedInt * 1.32f * w2;
                    _steam[idx] = MathF.Min(2.40f, MathF.Max(_steam[idx], localSteam) + localSteam * 0.28f);
                    float invDist = dist > 0.05f ? 1.0f / dist : 0f;
                    _vx[idx] = Math.Clamp(_vx[idx] + dx * invDist * 1.6f * w, -24f, 24f);
                    _vy[idx] = Math.Clamp(_vy[idx] + upwardVel * w2, -16f, 28f);
                    _vz[idx] = Math.Clamp(_vz[idx] + dz * invDist * 1.6f * w, -24f, 24f);
                    touched = true;
                }
            }
        }

        if (touched)
        {
            _activeBox.Encapsulate(minX, maxX, minY, maxY, minZ, maxZ);
            _hasInjectedSinceLastStep = true;
        }
    }

    /// <summary>
    /// Injects warm mineral demolition dust clouds (A channel) + per-voxel material dust tint
    /// from structural collapses, shattering masonry/concrete, and blast ground impacts.
    /// </summary>
    public void InjectDustPlume(
        Vector3 worldPos,
        float radius,
        float intensity,
        float outwardVel = 4.2f,
        Vector3? dustTintRgb = null)
    {
        float r = Math.Clamp(radius, 0.9f, 5.5f);
        ComputeVoxelBounds(worldPos, r, out int minX, out int maxX, out int minY, out int maxY, out int minZ, out int maxZ);
        if (minX > maxX || minY > maxY || minZ > maxZ) return;

        float invR = 1.0f / r;
        float clampedInt = Math.Clamp(intensity, 0.15f, 2.2f);
        var tint = dustTintRgb ?? new Vector3(0.745f, 0.725f, 0.690f);
        bool touched = false;

        for (int z = minZ; z <= maxZ; z++)
        {
            float dz = (WorldMin.Z + (z + 0.5f) * CellSizeZ) - worldPos.Z;
            int zOff = z * SliceSize;
            for (int y = minY; y <= maxY; y++)
            {
                float dy = (WorldMin.Y + (y + 0.5f) * CellSizeY) - worldPos.Y;
                int rowOff = zOff + y * Nx;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = rowOff + x;
                    if (_solid[idx] != 0) continue;

                    float dx = (WorldMin.X + (x + 0.5f) * CellSizeX) - worldPos.X;
                    float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (dist >= r) continue;

                    float w = 1.0f - dist * invR;
                    float w2 = w * (0.40f + 0.60f * w);

                    float localDust = clampedInt * 0.85f * w2;
                    _dust[idx] = MathF.Min(1.95f, MathF.Max(_dust[idx], localDust) + localDust * 0.22f);
                    StampDustTintAtVoxel(x, y, z, tint.X, tint.Y, tint.Z, localDust);

                    float horizDist = MathF.Sqrt(dx * dx + dz * dz);
                    float invH = horizDist > 0.05f ? 1.0f / horizDist : 0f;
                    _vx[idx] = Math.Clamp(_vx[idx] + dx * invH * outwardVel * w, -24f, 24f);
                    _vy[idx] = Math.Clamp(_vy[idx] + outwardVel * 0.36f * w, -16f, 18f);
                    _vz[idx] = Math.Clamp(_vz[idx] + dz * invH * outwardVel * w, -24f, 24f);
                    touched = true;
                }
            }
        }

        if (touched)
        {
            _activeBox.Encapsulate(minX, maxX, minY, maxY, minZ, maxZ);
            _hasInjectedSinceLastStep = true;
        }
    }

    /// <summary>
    /// Injects a lush, billowing, material-tinted pulverization dust cloud (ground-hugging powder skirt
    /// + rising turbulent cauliflower billows) when Stage 1/2/3 chunks shatter or dissolve into pure dust!
    /// Stamps exact material RGB tint into the 32x22x32 tint field so terracotta brick dust, warm cedar
    /// sawdust, and pale concrete powder visibly contrast side-by-side in the same 3D volume.
    /// </summary>
    public void InjectPulverizeDust(
        Vector3 worldPos,
        float radius,
        float intensity,
        Vector3 dustTintRgb)
    {
        float clampedInt = Math.Clamp(intensity, 0.14f, 2.4f);
        bool gentleDissolve = clampedInt < 0.70f;
        float r = gentleDissolve ? Math.Clamp(radius, 0.55f, 2.4f) : Math.Clamp(radius, 0.95f, 4.8f);
        float heightSpan = gentleDissolve ? Math.Clamp(r * 1.15f, 0.95f, 2.6f) : Math.Clamp(r * 1.35f, 1.8f, 5.2f);
        Vector3 center = new(worldPos.X, MathF.Max(0.30f, worldPos.Y + r * 0.24f), worldPos.Z);

        int minX = Math.Clamp((int)MathF.Floor((center.X - r * 1.18f - WorldMin.X) * InvCellX), 1, Nx - 2);
        int maxX = Math.Clamp((int)MathF.Ceiling((center.X + r * 1.18f - WorldMin.X) * InvCellX), 1, Nx - 2);
        int minY = Math.Clamp((int)MathF.Floor((MathF.Max(0f, worldPos.Y - 0.35f) - WorldMin.Y) * InvCellY), 0, Ny - 2);
        int maxY = Math.Clamp((int)MathF.Ceiling((worldPos.Y + heightSpan - WorldMin.Y) * InvCellY), 0, Ny - 2);
        int minZ = Math.Clamp((int)MathF.Floor((center.Z - r * 1.18f - WorldMin.Z) * InvCellZ), 1, Nz - 2);
        int maxZ = Math.Clamp((int)MathF.Ceiling((center.Z + r * 1.18f - WorldMin.Z) * InvCellZ), 1, Nz - 2);
        if (minX > maxX || minY > maxY || minZ > maxZ) return;

        bool touched = false;

        for (int z = minZ; z <= maxZ; z++)
        {
            float wz = WorldMin.Z + (z + 0.5f) * CellSizeZ;
            float dz = wz - center.Z;
            int zOff = z * SliceSize;
            for (int y = minY; y <= maxY; y++)
            {
                float wy = WorldMin.Y + (y + 0.5f) * CellSizeY;
                float relY = MathF.Max(0f, wy - MathF.Max(0f, worldPos.Y - 0.2f));
                float yNorm = Math.Clamp(relY / heightSpan, 0f, 1f);
                // Fuller low-to-mid billowing skirt tapering gently into rising vapor puffs
                float localR = r * (1.15f - 0.35f * yNorm);
                float invLocalR = 1.0f / MathF.Max(0.40f, localR);

                int rowOff = zOff + y * Nx;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = rowOff + x;
                    if (_solid[idx] != 0) continue;

                    float wx = WorldMin.X + (x + 0.5f) * CellSizeX;
                    float dx = wx - center.X;
                    float hDist = MathF.Sqrt(dx * dx + dz * dz);
                    if (hDist >= localR) continue;

                    // Organic billowing cauliflower asymmetry (never a smooth sphere!)
                    float lump = 0.78f
                               + 0.16f * MathF.Sin(dx * 2.1f + relY * 2.5f) * MathF.Cos(dz * 2.3f)
                               + 0.10f * MathF.Cos((dx + dz) * 3.1f - relY * 1.8f);
                    float effDist = hDist / MathF.Max(0.55f, lump);
                    float radialW = Math.Clamp(1.0f - effDist * invLocalR, 0f, 1f);
                    if (radialW <= 0.01f) continue;

                    float vertW = 1.0f - yNorm * yNorm;
                    float w = MathF.Sqrt(radialW) * (0.45f + 0.55f * vertW);
                    float localDust = clampedInt * (gentleDissolve ? 0.92f : 1.18f) * w;

                    _dust[idx] = MathF.Min(2.05f, MathF.Max(_dust[idx], localDust) + localDust * (gentleDissolve ? 0.18f : 0.28f));
                    // Stamp strong exact material RGB tint so adjacent brick & concrete dust contrast crisply!
                    StampDustTintAtVoxel(x, y, z, dustTintRgb.X, dustTintRgb.Y, dustTintRgb.Z, localDust * 1.65f);

                    float invH = hDist > 0.05f ? 1.0f / hDist : 0f;
                    float outward = gentleDissolve
                        ? (0.55f + clampedInt * 1.45f) * radialW * (1.0f - 0.45f * yNorm)
                        : (3.4f + clampedInt * 2.2f) * radialW * (1.0f - 0.45f * yNorm);
                    float upward = gentleDissolve
                        ? (0.85f + clampedInt * 1.35f) * radialW * (0.45f + 0.55f * (1.0f - yNorm))
                        : (2.8f + clampedInt * 1.8f) * radialW * (0.45f + 0.55f * (1.0f - yNorm));
                    _vx[idx] = Math.Clamp(_vx[idx] + dx * invH * outward, -24f, 24f);
                    _vy[idx] = Math.Clamp(_vy[idx] + upward, -12f, 20f);
                    _vz[idx] = Math.Clamp(_vz[idx] + dz * invH * outward, -24f, 24f);
                    touched = true;
                }
            }
        }

        if (touched)
        {
            _activeBox.Encapsulate(minX, maxX, minY, maxY, minZ, maxZ);
            _hasInjectedSinceLastStep = true;
        }
    }

    private void StampDustTintAtVoxel(int x, int y, int z, float r, float g, float b, float weight)
    {
        if (weight <= 0.001f) return;
        int tx = Math.Clamp(x >> 1, 0, TintNx - 1);
        int ty = Math.Clamp(y >> 1, 0, TintNy - 1);
        int tz = Math.Clamp(z >> 1, 0, TintNz - 1);
        int ti = (tz * TintNy + ty) * TintNx + tx;

        float prevW = _tintW[ti];
        float addW = weight;
        float nextW = MathF.Min(6.0f, prevW + addW);
        float blend = addW / MathF.Max(0.0001f, prevW * 0.65f + addW);

        if (prevW <= 0.001f)
        {
            _tintR[ti] = r;
            _tintG[ti] = g;
            _tintB[ti] = b;
        }
        else
        {
            _tintR[ti] += (r - _tintR[ti]) * blend;
            _tintG[ti] += (g - _tintG[ti]) * blend;
            _tintB[ti] += (b - _tintB[ti]) * blend;
        }
        _tintW[ti] = nextW;
        _tintActive = true;
    }

    /// <summary>
    /// Advances the 3D Eulerian Navier-Stokes solver at fixed <see cref="FixedStepSec"/>
    /// (at most 1 substep per render frame to keep software Vulkan snappy).
    /// Returns true if the volume data changed and needs GPU texture upload.
    /// </summary>
    public bool Advance(
        float deltaSec,
        Vector3 windVec,
        float curlTurbulence,
        float smokeDensityScale,
        float steamDensityScale)
    {
        if (IsIdle)
        {
            _accumulatorSec = 0f;
            return false;
        }

        bool dirty = _hasInjectedSinceLastStep;
        _accumulatorSec += MathF.Min(MathF.Max(0f, deltaSec), FixedStepSec * 1.5f);

        if (_accumulatorSec >= FixedStepSec - 1e-4f)
        {
            _accumulatorSec = MathF.Max(0f, _accumulatorSec - FixedStepSec);
            StepFixed(FixedStepSec, windVec, curlTurbulence, smokeDensityScale, steamDensityScale);
            dirty = true;
        }

        return dirty;
    }

    /// <summary>
    /// Executes one full 3D Navier-Stokes pyro step strictly inside the active padded AABB:
    /// Forces -> Vorticity Confinement -> Jacobi Pressure Projection -> Semi-Lagrangian Advection -> Combustion &amp; Cooling.
    /// </summary>
    public void StepFixed(
        float dt,
        Vector3 windVec,
        float curlTurbulence,
        float smokeDensityScale,
        float steamDensityScale)
    {
        _hasInjectedSinceLastStep = false;
        if (dt <= 0f || _activeBox.IsEmpty)
            return;

        // Work box covers active domain expanded by 2-voxel advection halo + previous ping-pong dirty box
        // so stale ping-pong entries are guaranteed zeroed without ever touching empty outer air.
        var workBox = _activeBox.Expanded(2, Nx, Ny, Nz);
        workBox.Encapsulate(_prevDirtyBox);

        int minX = Math.Clamp(workBox.MinX, 1, Nx - 2);
        int maxX = Math.Clamp(workBox.MaxX, 1, Nx - 2);
        int minY = Math.Clamp(workBox.MinY, 0, Ny - 2);
        int maxY = Math.Clamp(workBox.MaxY, 0, Ny - 2);
        int minZ = Math.Clamp(workBox.MinZ, 1, Nz - 2);
        int maxZ = Math.Clamp(workBox.MaxZ, 1, Nz - 2);
        int minYInner = Math.Max(1, minY);

        _driftClock += dt;

        float drag = MathF.Exp(-0.62f * dt);
        float windX = windVec.X;
        float windZ = windVec.Z;
        float driftTime = _driftClock * 0.55f;

        // 1. Buoyancy, smooth organic 3D meander, global wind shear, drag & solid obstacle masking
        Parallel.For(minZ, maxZ + 1, z =>
        {
            int zOff = z * SliceSize;
            float pz = z * 0.24f;
            for (int y = minY; y <= maxY; y++)
            {
                float heightWind = Math.Clamp((y + 0.5f) / 5.5f, 0.28f, 1.0f);
                float windPull = Math.Clamp(1.35f * heightWind * dt, 0f, 0.40f);
                float py = y * 0.22f;
                int rowOff = zOff + y * Nx;

                for (int x = minX; x <= maxX; x++)
                {
                    int i = rowOff + x;
                    if (_solid[i] != 0)
                    {
                        _vx[i] = 0f; _vy[i] = 0f; _vz[i] = 0f;
                        continue;
                    }

                    float temp = _temp[i];
                    float smoke = _smoke[i];
                    float steam = _steam[i];
                    float dust = _dust[i];

                    float vx = _vx[i] * drag;
                    float vy = _vy[i] * drag;
                    float vz = _vz[i] * drag;

                    // Keep cool and thinning smoke steadily rising rather than stalling mid-air
                    float smokeLift = smoke > 0.015f ? (0.70f + smoke * 1.45f) : 0f;
                    float steamLift = steam > 0.015f ? (0.85f + steam * 2.15f) : 0f;
                    float buoy = temp * 5.8f + steamLift + smokeLift - dust * 0.45f;
                    vy += buoy * dt;

                    float vapor = smoke + steam;
                    if (vapor > 0.015f)
                    {
                        // Slow, continuous low-frequency 3D meander so plumes drift and curl organically without strobing
                        float px = x * 0.24f;
                        float driftX = MathF.Sin(py + driftTime * 0.90f + pz * 0.60f) * MathF.Cos(px * 0.70f - driftTime * 0.50f);
                        float driftZ = MathF.Cos(py * 0.85f - driftTime * 0.80f + px * 0.60f) * MathF.Sin(pz * 0.70f + driftTime * 0.45f);
                        float driftY = MathF.Sin(px * 0.65f + pz * 0.65f + driftTime * 0.70f) * 0.35f;
                        float wanderAmp = 1.45f * Math.Clamp(vapor * 2.2f, 0.30f, 1.0f);
                        vx += driftX * wanderAmp * dt;
                        vz += driftZ * wanderAmp * dt;
                        vy += driftY * wanderAmp * dt;
                    }

                    if (temp + smoke + steam + dust > 0.01f)
                    {
                        vx += (windX - vx) * windPull;
                        vz += (windZ - vz) * windPull;
                    }

                    _vx[i] = Math.Clamp(vx, -36f, 36f);
                    _vy[i] = Math.Clamp(vy, -24f, 36f);
                    _vz[i] = Math.Clamp(vz, -36f, 36f);
                }
            }
        });

        // 2. Vorticity Confinement (calm, rolling Houdini pyro eddies without high-frequency whipping)
        float vortStrength = 2.15f * Math.Clamp(curlTurbulence, 0.25f, 2.5f);
        if (vortStrength > 0.05f && minYInner <= maxY)
        {
            float halfInvX = 0.5f * InvCellX;
            float halfInvY = 0.5f * InvCellY;
            float halfInvZ = 0.5f * InvCellZ;

            Parallel.For(minZ, maxZ + 1, z =>
            {
                int zOff = z * SliceSize;
                for (int y = minYInner; y <= maxY; y++)
                {
                    int rowOff = zOff + y * Nx;
                    for (int x = minX; x <= maxX; x++)
                    {
                        int i = rowOff + x;
                        if (_solid[i] != 0)
                        {
                            _curlX[i] = 0f; _curlY[i] = 0f; _curlZ[i] = 0f; _curlMag[i] = 0f;
                            continue;
                        }

                        float cx = (_vz[i + Nx] - _vz[i - Nx]) * halfInvY - (_vy[i + SliceSize] - _vy[i - SliceSize]) * halfInvZ;
                        float cy = (_vx[i + SliceSize] - _vx[i - SliceSize]) * halfInvZ - (_vz[i + 1] - _vz[i - 1]) * halfInvX;
                        float cz = (_vy[i + 1] - _vy[i - 1]) * halfInvX - (_vx[i + Nx] - _vx[i - Nx]) * halfInvY;

                        _curlX[i] = cx;
                        _curlY[i] = cy;
                        _curlZ[i] = cz;
                        _curlMag[i] = MathF.Sqrt(cx * cx + cy * cy + cz * cz);
                    }
                }
            });

            Parallel.For(minZ, maxZ + 1, z =>
            {
                int zOff = z * SliceSize;
                for (int y = minYInner; y <= maxY; y++)
                {
                    int rowOff = zOff + y * Nx;
                    for (int x = minX; x <= maxX; x++)
                    {
                        int i = rowOff + x;
                        if (_solid[i] != 0) continue;

                        float gx = (_curlMag[i + 1] - _curlMag[i - 1]) * halfInvX;
                        float gy = (_curlMag[i + Nx] - _curlMag[i - Nx]) * halfInvY;
                        float gz = (_curlMag[i + SliceSize] - _curlMag[i - SliceSize]) * halfInvZ;
                        float invLen = 1.0f / (MathF.Sqrt(gx * gx + gy * gy + gz * gz) + 1e-5f);

                        float nx = gx * invLen;
                        float ny = gy * invLen;
                        float nz = gz * invLen;

                        float cx = _curlX[i];
                        float cy = _curlY[i];
                        float cz = _curlZ[i];

                        float localBoost = (_temp[i] > 0.1f || _smoke[i] > 0.08f || _steam[i] > 0.08f) ? 1.35f : 0.45f;
                        float scale = vortStrength * localBoost * dt;

                        _vx[i] = Math.Clamp(_vx[i] + (ny * cz - nz * cy) * scale, -36f, 36f);
                        _vy[i] = Math.Clamp(_vy[i] + (nz * cx - nx * cz) * scale, -24f, 36f);
                        _vz[i] = Math.Clamp(_vz[i] + (nx * cy - ny * cx) * scale, -36f, 36f);
                    }
                }
            });
        }

        // 3. Divergence + Jacobi Pressure Projection
        ProjectVelocity(minX, maxX, minYInner, maxY, minZ, maxZ);

        // 4. Semi-Lagrangian Advection + Combustion + Cooling + Dissipation
        var nextActiveBox = VoxelBox.Empty;
        int activeCount = AdvectAndCombust(minX, maxX, minY, maxY, minZ, maxZ, dt, smokeDensityScale, steamDensityScale, ref nextActiveBox);

        // 5. Advect lightweight 32x22x32 per-voxel material dust tint field (only when dust tint is active!)
        if (_tintActive)
            AdvectDustTint(minX, maxX, minY, maxY, minZ, maxZ, dt);

        _prevDirtyBox = _activeBox;
        _activeBox = nextActiveBox;
        _activeVoxelEstimate = activeCount;
    }

    private void AdvectDustTint(int minX, int maxX, int minY, int maxY, int minZ, int maxZ, float dt)
    {
        int tMinX = Math.Clamp(minX >> 1, 0, TintNx - 1);
        int tMaxX = Math.Clamp((maxX >> 1) + 1, 0, TintNx - 1);
        int tMinY = Math.Clamp(minY >> 1, 0, TintNy - 1);
        int tMaxY = Math.Clamp((maxY >> 1) + 1, 0, TintNy - 1);
        int tMinZ = Math.Clamp(minZ >> 1, 0, TintNz - 1);
        int tMaxZ = Math.Clamp((maxZ >> 1) + 1, 0, TintNz - 1);

        float tintDecay = MathF.Exp(-0.20f * dt);
        float invTintCellX = InvCellX * 0.5f;
        float invTintCellY = InvCellY * 0.5f;
        float invTintCellZ = InvCellZ * 0.5f;
        int anyTint = 0;

        Parallel.For(tMinZ, tMaxZ + 1, () => 0, (tz, _, localAny) =>
        {
            int fz = Math.Clamp((tz << 1) + 1, 0, Nz - 1);
            int tzOff = tz * TintSliceSize;
            for (int ty = tMinY; ty <= tMaxY; ty++)
            {
                int fy = Math.Clamp((ty << 1) + 1, 0, Ny - 1);
                int rowOff = tzOff + ty * TintNx;
                int fineRowOff = (fz * Ny + fy) * Nx;
                for (int tx = tMinX; tx <= tMaxX; tx++)
                {
                    int ti = rowOff + tx;
                    int fx = Math.Clamp((tx << 1) + 1, 0, Nx - 1);
                    int fi = fineRowOff + fx;

                    float bx = Math.Clamp(tx - _vx[fi] * dt * invTintCellX, 0f, TintNx - 1.001f);
                    float by = Math.Clamp(ty - _vy[fi] * dt * invTintCellY, 0f, TintNy - 1.001f);
                    float bz = Math.Clamp(tz - _vz[fi] * dt * invTintCellZ, 0f, TintNz - 1.001f);

                    int x0 = (int)bx;
                    int y0 = (int)by;
                    int z0 = (int)bz;
                    int x1 = Math.Min(x0 + 1, TintNx - 1);
                    int y1 = Math.Min(y0 + 1, TintNy - 1);
                    int z1 = Math.Min(z0 + 1, TintNz - 1);

                    float fxT = bx - x0;
                    float fyT = by - y0;
                    float fzT = bz - z0;
                    float ifx = 1.0f - fxT;
                    float ify = 1.0f - fyT;
                    float ifz = 1.0f - fzT;

                    int i000 = (z0 * TintNy + y0) * TintNx + x0;
                    int i100 = (z0 * TintNy + y0) * TintNx + x1;
                    int i010 = (z0 * TintNy + y1) * TintNx + x0;
                    int i110 = (z0 * TintNy + y1) * TintNx + x1;
                    int i001 = (z1 * TintNy + y0) * TintNx + x0;
                    int i101 = (z1 * TintNy + y0) * TintNx + x1;
                    int i011 = (z1 * TintNy + y1) * TintNx + x0;
                    int i111 = (z1 * TintNy + y1) * TintNx + x1;

                    // Weight-preserving trilinear advection so colors stay vivid & never fade to dark gray near air!
                    float w000 = ifx * ify * ifz * _tintW[i000];
                    float w100 = fxT * ify * ifz * _tintW[i100];
                    float w010 = ifx * fyT * ifz * _tintW[i010];
                    float w110 = fxT * fyT * ifz * _tintW[i110];
                    float w001 = ifx * ify * fzT * _tintW[i001];
                    float w101 = fxT * ify * fzT * _tintW[i101];
                    float w011 = ifx * fyT * fzT * _tintW[i011];
                    float w111 = fxT * fyT * fzT * _tintW[i111];

                    float sumW = w000 + w100 + w010 + w110 + w001 + w101 + w011 + w111;
                    if (sumW > 0.002f)
                    {
                        float invSum = 1.0f / sumW;
                        _tintRTmp[ti] = (_tintR[i000] * w000 + _tintR[i100] * w100 + _tintR[i010] * w010 + _tintR[i110] * w110
                                       + _tintR[i001] * w001 + _tintR[i101] * w101 + _tintR[i011] * w011 + _tintR[i111] * w111) * invSum;
                        _tintGTmp[ti] = (_tintG[i000] * w000 + _tintG[i100] * w100 + _tintG[i010] * w010 + _tintG[i110] * w110
                                       + _tintG[i001] * w001 + _tintG[i101] * w101 + _tintG[i011] * w011 + _tintG[i111] * w111) * invSum;
                        _tintBTmp[ti] = (_tintB[i000] * w000 + _tintB[i100] * w100 + _tintB[i010] * w010 + _tintB[i110] * w110
                                       + _tintB[i001] * w001 + _tintB[i101] * w101 + _tintB[i011] * w011 + _tintB[i111] * w111) * invSum;
                        _tintWTmp[ti] = sumW * tintDecay;
                        localAny = 1;
                    }
                    else
                    {
                        _tintRTmp[ti] = 0f;
                        _tintGTmp[ti] = 0f;
                        _tintBTmp[ti] = 0f;
                        _tintWTmp[ti] = 0f;
                    }
                }
            }
            return localAny;
        }, localAny =>
        {
            if (localAny != 0) Interlocked.Exchange(ref anyTint, 1);
        });

        (_tintR, _tintRTmp) = (_tintRTmp, _tintR);
        (_tintG, _tintGTmp) = (_tintGTmp, _tintG);
        (_tintB, _tintBTmp) = (_tintBTmp, _tintB);
        (_tintW, _tintWTmp) = (_tintWTmp, _tintW);
        _tintActive = anyTint != 0;
    }

    /// <summary>
    /// Packs the 4 volumetric channels <c>(Temperature, Smoke, Steam, Dust)</c> into
    /// pre-allocated RGBA16F (<c>Image.Format.Rgbah</c>) Z-slice byte arrays with zero GC allocations,
    /// touching only active and previously-dirty Z slices!
    /// </summary>
    public void PackToRgbaHalfSlices(byte[][] sliceBuffers)
    {
        if (sliceBuffers.Length != Nz)
            throw new ArgumentException($"Expected {Nz} slice buffers, got {sliceBuffers.Length}.");

        int curMinZ = _activeBox.IsEmpty ? Nz : Math.Clamp(_activeBox.MinZ, 0, Nz - 1);
        int curMaxZ = _activeBox.IsEmpty ? -1 : Math.Clamp(_activeBox.MaxZ, 0, Nz - 1);
        int packMinZ = Math.Min(curMinZ, _prevPackedMinZ);
        int packMaxZ = Math.Max(curMaxZ, _prevPackedMaxZ);

        if (packMinZ <= packMaxZ)
        {
            packMinZ = Math.Clamp(packMinZ, 0, Nz - 1);
            packMaxZ = Math.Clamp(packMaxZ, 0, Nz - 1);
            LastPackedMinZ = packMinZ;
            LastPackedMaxZ = packMaxZ;

            Parallel.For(packMinZ, packMaxZ + 1, z =>
            {
                byte[] dst = sliceBuffers[z];
                if (z < curMinZ || z > curMaxZ)
                {
                    Array.Clear(dst, 0, dst.Length);
                    return;
                }

                Span<ushort> dstU16 = MemoryMarshal.Cast<byte, ushort>(dst);
                int srcBase = z * SliceSize;

                for (int i = 0; i < SliceSize; i++)
                {
                    int idx = srcBase + i;
                    float t = _temp[idx];
                    float s = _smoke[idx];
                    float st = _steam[idx];
                    float d = _dust[idx];
                    int o = i << 2;

                    if (t == 0f && s == 0f && st == 0f && d == 0f)
                    {
                        dstU16[o] = 0;
                        dstU16[o + 1] = 0;
                        dstU16[o + 2] = 0;
                        dstU16[o + 3] = 0;
                    }
                    else
                    {
                        dstU16[o] = BitConverter.HalfToUInt16Bits((Half)t);
                        dstU16[o + 1] = BitConverter.HalfToUInt16Bits((Half)s);
                        dstU16[o + 2] = BitConverter.HalfToUInt16Bits((Half)st);
                        dstU16[o + 3] = BitConverter.HalfToUInt16Bits((Half)d);
                    }
                }
            });
        }
        else
        {
            LastPackedMinZ = 0;
            LastPackedMaxZ = -1;
        }

        _prevPackedMinZ = curMinZ;
        _prevPackedMaxZ = curMaxZ;
    }

    /// <summary>
    /// Packs the lightweight 32x22x32 per-voxel material dust tint field into pre-allocated
    /// <c>Image.Format.Rgb8</c> Z-slice byte arrays (2,112 bytes/slice) with zero GC allocations.
    /// </summary>
    public void PackDustTintToRgb8Slices(byte[][] tintSliceBuffers)
    {
        if (tintSliceBuffers.Length != TintNz)
            throw new ArgumentException($"Expected {TintNz} tint slice buffers, got {tintSliceBuffers.Length}.");

        int curMinZ = (_activeBox.IsEmpty || !_tintActive) ? TintNz : Math.Clamp(_activeBox.MinZ >> 1, 0, TintNz - 1);
        int curMaxZ = (_activeBox.IsEmpty || !_tintActive) ? -1 : Math.Clamp((_activeBox.MaxZ >> 1) + 1, 0, TintNz - 1);
        int packMinZ = Math.Min(curMinZ, _prevPackedTintMinZ);
        int packMaxZ = Math.Max(curMaxZ, _prevPackedTintMaxZ);

        if (packMinZ <= packMaxZ)
        {
            packMinZ = Math.Clamp(packMinZ, 0, TintNz - 1);
            packMaxZ = Math.Clamp(packMaxZ, 0, TintNz - 1);
            LastPackedTintMinZ = packMinZ;
            LastPackedTintMaxZ = packMaxZ;

            Parallel.For(packMinZ, packMaxZ + 1, z =>
            {
                byte[] dst = tintSliceBuffers[z];
                if (z < curMinZ || z > curMaxZ)
                {
                    Array.Clear(dst, 0, dst.Length);
                    return;
                }

                int srcBase = z * TintSliceSize;
                for (int i = 0; i < TintSliceSize; i++)
                {
                    int idx = srcBase + i;
                    int o = i * 3;
                    if (_tintW[idx] <= 0.002f)
                    {
                        dst[o] = 0;
                        dst[o + 1] = 0;
                        dst[o + 2] = 0;
                    }
                    else
                    {
                        dst[o] = (byte)Math.Clamp((int)MathF.Round(_tintR[idx] * 255.0f), 1, 255);
                        dst[o + 1] = (byte)Math.Clamp((int)MathF.Round(_tintG[idx] * 255.0f), 1, 255);
                        dst[o + 2] = (byte)Math.Clamp((int)MathF.Round(_tintB[idx] * 255.0f), 1, 255);
                    }
                }
            });
        }
        else
        {
            LastPackedTintMinZ = 0;
            LastPackedTintMaxZ = -1;
        }

        _prevPackedTintMinZ = curMinZ;
        _prevPackedTintMaxZ = curMaxZ;
    }

    public Vector4 SampleAtWorld(Vector3 worldPos)
    {
        float fx = (worldPos.X - WorldMin.X) * InvCellX - 0.5f;
        float fy = (worldPos.Y - WorldMin.Y) * InvCellY - 0.5f;
        float fz = (worldPos.Z - WorldMin.Z) * InvCellZ - 0.5f;
        if (fx < 0 || fx >= Nx - 1 || fy < 0 || fy >= Ny - 1 || fz < 0 || fz >= Nz - 1)
            return Vector4.Zero;

        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        int z0 = (int)MathF.Floor(fz);
        int idx = Index(x0, y0, z0);
        return new Vector4(_temp[idx], _smoke[idx], _steam[idx], _dust[idx]);
    }

    private void ProjectVelocity(int minX, int maxX, int minY, int maxY, int minZ, int maxZ)
    {
        if (minY > maxY) return;

        float halfInvX = 0.5f * InvCellX;
        float halfInvY = 0.5f * InvCellY;
        float halfInvZ = 0.5f * InvCellZ;

        Parallel.For(minZ, maxZ + 1, z =>
        {
            int zOff = z * SliceSize;
            for (int y = minY; y <= maxY; y++)
            {
                int rowOff = zOff + y * Nx;
                for (int x = minX; x <= maxX; x++)
                {
                    int i = rowOff + x;
                    if (_solid[i] != 0)
                    {
                        _div[i] = 0f;
                        _pressure[i] = 0f;
                        continue;
                    }

                    float vxR = _solid[i + 1] != 0 ? 0f : _vx[i + 1];
                    float vxL = _solid[i - 1] != 0 ? 0f : _vx[i - 1];
                    float vyU = _solid[i + Nx] != 0 ? 0f : _vy[i + Nx];
                    float vyD = (y == 1 || _solid[i - Nx] != 0) ? 0f : _vy[i - Nx];
                    float vzF = _solid[i + SliceSize] != 0 ? 0f : _vz[i + SliceSize];
                    float vzB = _solid[i - SliceSize] != 0 ? 0f : _vz[i - SliceSize];

                    float expansion = _fuel[i] * 0.85f;
                    _div[i] = -((vxR - vxL) * halfInvX + (vyU - vyD) * halfInvY + (vzF - vzB) * halfInvZ) + expansion;
                    _pressure[i] *= 0.60f;
                }
            }
        });

        int iters = Math.Clamp(JacobiIterations, 3, 12);
        float avgCellSq = CellSizeX * CellSizeX;

        for (int iter = 0; iter < iters; iter++)
        {
            Parallel.For(minZ, maxZ + 1, z =>
            {
                int zOff = z * SliceSize;
                for (int y = minY; y <= maxY; y++)
                {
                    int rowOff = zOff + y * Nx;
                    for (int x = minX; x <= maxX; x++)
                    {
                        int i = rowOff + x;
                        if (_solid[i] != 0)
                        {
                            _pressureTmp[i] = 0f;
                            continue;
                        }

                        float pC = _pressure[i];
                        float pR = _solid[i + 1] != 0 ? pC : _pressure[i + 1];
                        float pL = _solid[i - 1] != 0 ? pC : _pressure[i - 1];
                        float pU = _solid[i + Nx] != 0 ? pC : _pressure[i + Nx];
                        float pD = (y == 1 || _solid[i - Nx] != 0) ? pC : _pressure[i - Nx];
                        float pF = _solid[i + SliceSize] != 0 ? pC : _pressure[i + SliceSize];
                        float pB = _solid[i - SliceSize] != 0 ? pC : _pressure[i - SliceSize];

                        _pressureTmp[i] = (pR + pL + pU + pD + pF + pB + _div[i] * avgCellSq) * (1.0f / 6.0f);
                    }
                }
            });

            (_pressure, _pressureTmp) = (_pressureTmp, _pressure);
        }

        Parallel.For(minZ, maxZ + 1, z =>
        {
            int zOff = z * SliceSize;
            for (int y = minY; y <= maxY; y++)
            {
                int rowOff = zOff + y * Nx;
                for (int x = minX; x <= maxX; x++)
                {
                    int i = rowOff + x;
                    if (_solid[i] != 0)
                    {
                        _vx[i] = 0f; _vy[i] = 0f; _vz[i] = 0f;
                        continue;
                    }

                    float pC = _pressure[i];
                    float pR = _solid[i + 1] != 0 ? pC : _pressure[i + 1];
                    float pL = _solid[i - 1] != 0 ? pC : _pressure[i - 1];
                    float pU = _solid[i + Nx] != 0 ? pC : _pressure[i + Nx];
                    float pD = (y == 1 || _solid[i - Nx] != 0) ? pC : _pressure[i - Nx];
                    float pF = _solid[i + SliceSize] != 0 ? pC : _pressure[i + SliceSize];
                    float pB = _solid[i - SliceSize] != 0 ? pC : _pressure[i - SliceSize];

                    _vx[i] = Math.Clamp(_vx[i] - (pR - pL) * halfInvX, -36f, 36f);
                    _vy[i] = Math.Clamp(_vy[i] - (pU - pD) * halfInvY, -24f, 36f);
                    _vz[i] = Math.Clamp(_vz[i] - (pF - pB) * halfInvZ, -36f, 36f);
                }
            }
        });
    }

    private int AdvectAndCombust(
        int minX, int maxX, int minY, int maxY, int minZ, int maxZ,
        float dt, float smokeDensityScale, float steamDensityScale,
        ref VoxelBox nextActiveBox)
    {
        float smokeDecay = MathF.Exp(-0.22f * dt);
        float steamDecay = MathF.Exp(-0.48f * dt);
        float dustDecay = MathF.Exp(-0.38f * dt);
        float smokeDiff = Math.Clamp(1.85f * dt, 0f, 0.28f);
        float steamDiff = Math.Clamp(1.25f * dt, 0f, 0.22f);
        float steamTailFade = MathF.Exp(-1.8f * dt);
        float burnFraction = MathF.Min(1.0f, 4.4f * dt);
        float smokeGenScale = 0.72f * Math.Clamp(smokeDensityScale, 0.25f, 2.0f);
        float steamClamp = 1.85f * Math.Clamp(steamDensityScale, 0.25f, 1.8f);

        int maxXIdx = Nx - 2;
        int maxYIdx = Ny - 2;
        int maxZIdx = Nz - 2;
        int totalActive = 0;
        var mergedBox = VoxelBox.Empty;
        object boxLock = new();

        Parallel.For(minZ, maxZ + 1, () => (count: 0, localBox: VoxelBox.Empty), (z, _, state) =>
        {
            int zOff = z * SliceSize;

            for (int y = minY; y <= maxY; y++)
            {
                int rowOff = zOff + y * Nx;

                for (int x = minX; x <= maxX; x++)
                {
                    int i = rowOff + x;
                    if (_solid[i] != 0)
                    {
                        _vxTmp[i] = 0f; _vyTmp[i] = 0f; _vzTmp[i] = 0f;
                        _fuelTmp[i] = 0f; _tempTmp[i] = 0f;
                        _smokeTmp[i] = 0f; _steamTmp[i] = 0f; _dustTmp[i] = 0f;
                        continue;
                    }

                    float bx = Math.Clamp(x - _vx[i] * dt * InvCellX, 0.5f, maxXIdx + 0.5f);
                    float by = Math.Clamp(y - _vy[i] * dt * InvCellY, 0.0f, maxYIdx + 0.5f);
                    float bz = Math.Clamp(z - _vz[i] * dt * InvCellZ, 0.5f, maxZIdx + 0.5f);

                    int x0 = (int)bx;
                    int y0 = (int)by;
                    int z0 = (int)bz;
                    int x1 = Math.Min(x0 + 1, Nx - 1);
                    int y1 = Math.Min(y0 + 1, Ny - 1);
                    int z1 = Math.Min(z0 + 1, Nz - 1);

                    int i000 = (z0 * Ny + y0) * Nx + x0;
                    if (_solid[i000] != 0)
                    {
                        x0 = x; y0 = y; z0 = z;
                        x1 = x; y1 = y; z1 = z;
                        i000 = i;
                    }

                    float tx = bx - x0;
                    float ty = by - y0;
                    float tz = bz - z0;
                    float itx = 1.0f - tx;
                    float ity = 1.0f - ty;
                    float itz = 1.0f - tz;

                    int i100 = (z0 * Ny + y0) * Nx + x1;
                    int i010 = (z0 * Ny + y1) * Nx + x0;
                    int i110 = (z0 * Ny + y1) * Nx + x1;
                    int i001 = (z1 * Ny + y0) * Nx + x0;
                    int i101 = (z1 * Ny + y0) * Nx + x1;
                    int i011 = (z1 * Ny + y1) * Nx + x0;
                    int i111 = (z1 * Ny + y1) * Nx + x1;

                    float w000 = itx * ity * itz;
                    float w100 = tx * ity * itz;
                    float w010 = itx * ty * itz;
                    float w110 = tx * ty * itz;
                    float w001 = itx * ity * tz;
                    float w101 = tx * ity * tz;
                    float w011 = itx * ty * tz;
                    float w111 = tx * ty * tz;

                    float avx = _vx[i000] * w000 + _vx[i100] * w100 + _vx[i010] * w010 + _vx[i110] * w110
                              + _vx[i001] * w001 + _vx[i101] * w101 + _vx[i011] * w011 + _vx[i111] * w111;
                    float avy = _vy[i000] * w000 + _vy[i100] * w100 + _vy[i010] * w010 + _vy[i110] * w110
                              + _vy[i001] * w001 + _vy[i101] * w101 + _vy[i011] * w011 + _vy[i111] * w111;
                    float avz = _vz[i000] * w000 + _vz[i100] * w100 + _vz[i010] * w010 + _vz[i110] * w110
                              + _vz[i001] * w001 + _vz[i101] * w101 + _vz[i011] * w011 + _vz[i111] * w111;

                    float fuel = _fuel[i000] * w000 + _fuel[i100] * w100 + _fuel[i010] * w010 + _fuel[i110] * w110
                               + _fuel[i001] * w001 + _fuel[i101] * w101 + _fuel[i011] * w011 + _fuel[i111] * w111;
                    float temp = _temp[i000] * w000 + _temp[i100] * w100 + _temp[i010] * w010 + _temp[i110] * w110
                               + _temp[i001] * w001 + _temp[i101] * w101 + _temp[i011] * w011 + _temp[i111] * w111;
                    float smoke = _smoke[i000] * w000 + _smoke[i100] * w100 + _smoke[i010] * w010 + _smoke[i110] * w110
                                + _smoke[i001] * w001 + _smoke[i101] * w101 + _smoke[i011] * w011 + _smoke[i111] * w111;
                    float steam = _steam[i000] * w000 + _steam[i100] * w100 + _steam[i010] * w010 + _steam[i110] * w110
                                + _steam[i001] * w001 + _steam[i101] * w101 + _steam[i011] * w011 + _steam[i111] * w111;
                    float dust = _dust[i000] * w000 + _dust[i100] * w100 + _dust[i010] * w010 + _dust[i110] * w110
                               + _dust[i001] * w001 + _dust[i101] * w101 + _dust[i011] * w011 + _dust[i111] * w111;

                    // Mass-conserving 6-neighbor diffusion around backtraced parcel so rising smoke & steam
                    // slowly spread wider horizontally and thin out smoothly into surrounding air
                    int sx = Math.Clamp(x0, 1, maxXIdx);
                    int sy = Math.Clamp(y0, 0, maxYIdx);
                    int sz = Math.Clamp(z0, 1, maxZIdx);
                    int sc = (sz * Ny + sy) * Nx + sx;
                    int sDown = sy > 0 ? sc - Nx : sc;

                    float smokeNb = ((_smoke[sc - 1] + _smoke[sc + 1] + _smoke[sc - SliceSize] + _smoke[sc + SliceSize]) * 1.25f
                                   + (_smoke[sDown] + _smoke[sc + Nx]) * 0.50f) * (1.0f / 6.0f);
                    smoke += (smokeNb - smoke) * smokeDiff;

                    float steamNb = ((_steam[sc - 1] + _steam[sc + 1] + _steam[sc - SliceSize] + _steam[sc + SliceSize]) * 1.15f
                                   + (_steam[sDown] + _steam[sc + Nx]) * 0.70f) * (1.0f / 6.0f);
                    steam += (steamNb - steam) * steamDiff;

                    if (fuel > 0.004f)
                    {
                        float burned = fuel * burnFraction;
                        fuel -= burned;
                        temp = MathF.Min(4.80f, temp + burned * 2.25f);
                        smoke = MathF.Min(1.42f, smoke + burned * 0.72f * smokeGenScale);
                    }

                    // Realistic radiative cooling: hot explosion cores blaze golden-orange inside
                    // rich billowing charcoal smoke crowns that rise, thin, and fade naturally!
                    if (temp > 0.002f)
                    {
                        float cooled = (temp * 1.65f + temp * temp * 0.45f) * dt;
                        float nextTemp = MathF.Max(0f, temp - cooled);
                        if (temp > 0.55f)
                            smoke = MathF.Min(1.42f, smoke + cooled * 0.21f * smokeGenScale);
                        temp = nextTemp;
                    }

                    float smokeAltFade = y > 16 ? MathF.Exp(-0.055f * (y - 16) * dt) : 1.0f;
                    smoke = MathF.Min(1.48f, smoke * smokeDecay * smokeAltFade);
                    float steamAltFade = y > 14 ? MathF.Exp(-1.35f * dt) : 1.0f;
                    steam = MathF.Min(steamClamp, steam * steamDecay * steamAltFade);
                    if (steam < 0.06f) steam *= steamTailFade;
                    dust = MathF.Min(1.75f, dust * dustDecay);

                    float edgeFade = (x == 1 || x == maxXIdx || z == 1 || z == maxZIdx || y == maxYIdx) ? 0.55f : 1.0f;
                    fuel *= edgeFade;
                    temp *= edgeFade;
                    smoke *= edgeFade;
                    steam *= edgeFade;
                    dust *= edgeFade;

                    float ft = fuel < 0.002f ? 0f : fuel;
                    float tt = temp < 0.003f ? 0f : temp;
                    float smt = smoke < 0.002f ? 0f : smoke;
                    float stt = steam < 0.008f ? 0f : steam;
                    float dtVal = dust < 0.003f ? 0f : dust;

                    _fuelTmp[i] = ft;
                    _tempTmp[i] = tt;
                    _smokeTmp[i] = smt;
                    _steamTmp[i] = stt;
                    _dustTmp[i] = dtVal;

                    bool hasScalar = tt > 0f || smt > 0f || stt > 0f || dtVal > 0f || ft > 0f;
                    if (hasScalar)
                    {
                        _vxTmp[i] = avx;
                        _vyTmp[i] = avy;
                        _vzTmp[i] = avz;
                        state.count++;
                        state.localBox.Encapsulate(x, x, y, y, z, z);
                    }
                    else
                    {
                        float velSq = avx * avx + avy * avy + avz * avz;
                        if (velSq > 0.04f)
                        {
                            _vxTmp[i] = avx;
                            _vyTmp[i] = avy;
                            _vzTmp[i] = avz;
                            state.localBox.Encapsulate(x, x, y, y, z, z);
                        }
                        else
                        {
                            _vxTmp[i] = 0f;
                            _vyTmp[i] = 0f;
                            _vzTmp[i] = 0f;
                        }
                    }
                }
            }
            return state;
        }, state =>
        {
            if (state.count > 0)
                Interlocked.Add(ref totalActive, state.count);
            if (!state.localBox.IsEmpty)
                lock (boxLock) mergedBox.Encapsulate(state.localBox);
        });

        (_vx, _vxTmp) = (_vxTmp, _vx);
        (_vy, _vyTmp) = (_vyTmp, _vy);
        (_vz, _vzTmp) = (_vzTmp, _vz);
        (_fuel, _fuelTmp) = (_fuelTmp, _fuel);
        (_temp, _tempTmp) = (_tempTmp, _temp);
        (_smoke, _smokeTmp) = (_smokeTmp, _smoke);
        (_steam, _steamTmp) = (_steamTmp, _steam);
        (_dust, _dustTmp) = (_dustTmp, _dust);

        nextActiveBox = mergedBox;
        return totalActive;
    }

    private void ComputeVoxelBounds(
        Vector3 worldPos,
        float radius,
        out int minX, out int maxX,
        out int minY, out int maxY,
        out int minZ, out int maxZ)
    {
        minX = Math.Clamp((int)MathF.Floor((worldPos.X - radius - WorldMin.X) * InvCellX), 1, Nx - 2);
        maxX = Math.Clamp((int)MathF.Ceiling((worldPos.X + radius - WorldMin.X) * InvCellX), 1, Nx - 2);
        minY = Math.Clamp((int)MathF.Floor((worldPos.Y - radius - WorldMin.Y) * InvCellY), 0, Ny - 2);
        maxY = Math.Clamp((int)MathF.Ceiling((worldPos.Y + radius - WorldMin.Y) * InvCellY), 0, Ny - 2);
        minZ = Math.Clamp((int)MathF.Floor((worldPos.Z - radius - WorldMin.Z) * InvCellZ), 1, Nz - 2);
        maxZ = Math.Clamp((int)MathF.Ceiling((worldPos.Z + radius - WorldMin.Z) * InvCellZ), 1, Nz - 2);
    }
}
