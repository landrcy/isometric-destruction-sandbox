using System;
using System.Collections.Generic;
using System.Numerics;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Pure-C# voxel-by-voxel fire, heat propagation, charring, masonry soot, and structural burn-out solver.
/// Tracks heated/burning voxels in a compact active set (zero full-world scans per frame!) and integrates
/// seamlessly with lossless 15-second Time Rewind via <see cref="RewindSync"/>.
/// </summary>
public sealed class VoxelFireSolver
{
    public const float IgnitionHeatThreshold = 150.0f;
    public const int CharredWoodConversionLevel = 11;
    public const int MaxFlameEmitsPerStep = 64;
    public const int MaxSmokeEmitsPerStep = 64;

    private static readonly VoxelCoord[] SixNeighbors =
    {
        new(1, 0, 0), new(-1, 0, 0),
        new(0, 1, 0), new(0, -1, 0),
        new(0, 0, 1), new(0, 0, -1)
    };

    // Cardinal 6-neighbors + 4 upward-diagonals + 1 two-up thermal plume cell for lively upward/downwind spread.
    private static readonly VoxelCoord[] HeatSpreadOffsets =
    {
        new(1, 0, 0), new(-1, 0, 0),
        new(0, 1, 0), new(0, -1, 0),
        new(0, 0, 1), new(0, 0, -1),
        new(1, 1, 0), new(-1, 1, 0),
        new(0, 1, 1), new(0, 1, -1),
        new(0, 2, 0)
    };

    private struct ActiveFireState
    {
        public float Heat;
        public float BurnElapsedSec;
        public float TotalBurnDurationSec;
        public float FlameEmitTimer;
        public float SmokeEmitTimer;
    }

    private readonly HashSet<VoxelCoord> _activeCoords = new(512);
    private readonly Dictionary<VoxelCoord, ActiveFireState> _states = new(512);
    private readonly List<VoxelCoord> _stepKeysScratch = new(512);
    private readonly List<VoxelCoord> _removeScratch = new(128);
    private readonly List<(VoxelCoord Coord, float HeatAdd)> _pendingHeatAdds = new(512);

    public int ActiveVoxelCount => _activeCoords.Count;
    public int BurningVoxelCount { get; private set; }
    public IReadOnlyCollection<VoxelCoord> ActiveCoords => _activeCoords;

    /// <summary>
    /// Heats and ignites flammable voxels within <paramref name="radiusMeters"/> of <paramref name="worldPos"/>,
    /// and deposits soot on adjacent masonry/concrete surfaces under intense heat.
    /// <paramref name="heatIntensity"/> accepts either normalized intensity (<c>0..4</c>, mapped to <c>*200</c>)
    /// or direct 0..255 temperature units (<c>&gt; 4</c>).
    /// Returns the number of voxels heated or ignited.
    /// </summary>
    public int IgniteArea(
        VoxelWorldCore world,
        Vector3 worldPos,
        float radiusMeters,
        float heatIntensity,
        float simTime)
    {
        if (radiusMeters <= 0.01f || heatIntensity <= 0f || world.SolidVoxelCount <= 0)
        {
            return 0;
        }

        float peakHeat = heatIntensity <= 4.0f ? heatIntensity * 200.0f : heatIntensity;

        int minVx = Math.Max(VoxelConstants.MinVoxelX, (int)MathF.Floor((worldPos.X - radiusMeters) * VoxelConstants.InvVoxelSize));
        int maxVx = Math.Min(VoxelConstants.MaxVoxelX, (int)MathF.Ceiling((worldPos.X + radiusMeters) * VoxelConstants.InvVoxelSize));
        int minVy = Math.Max(VoxelConstants.MinVoxelY, (int)MathF.Floor((worldPos.Y - radiusMeters) * VoxelConstants.InvVoxelSize));
        int maxVy = Math.Min(VoxelConstants.MaxVoxelY, (int)MathF.Ceiling((worldPos.Y + radiusMeters) * VoxelConstants.InvVoxelSize));
        int minVz = Math.Max(VoxelConstants.MinVoxelZ, (int)MathF.Floor((worldPos.Z - radiusMeters) * VoxelConstants.InvVoxelSize));
        int maxVz = Math.Min(VoxelConstants.MaxVoxelZ, (int)MathF.Ceiling((worldPos.Z + radiusMeters) * VoxelConstants.InvVoxelSize));

        int minCx = minVx >> VoxelConstants.ChunkShift;
        int maxCx = maxVx >> VoxelConstants.ChunkShift;
        int minCy = minVy >> VoxelConstants.ChunkShift;
        int maxCy = maxVy >> VoxelConstants.ChunkShift;
        int minCz = minVz >> VoxelConstants.ChunkShift;
        int maxCz = maxVz >> VoxelConstants.ChunkShift;

        int affected = 0;

        for (int cz = minCz; cz <= maxCz; cz++)
        {
            for (int cy = minCy; cy <= maxCy; cy++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    if (!world.TryGetChunk(new ChunkCoord(cx, cy, cz), out VoxelChunk chunk) || chunk.SolidCount <= 0)
                    {
                        continue;
                    }

                    int baseX = cx << VoxelConstants.ChunkShift;
                    int baseY = cy << VoxelConstants.ChunkShift;
                    int baseZ = cz << VoxelConstants.ChunkShift;

                    int lxStart = Math.Max(0, minVx - baseX);
                    int lxEnd = Math.Min(VoxelConstants.ChunkMask, maxVx - baseX);
                    int lyStart = Math.Max(chunk.MinLocalY, minVy - baseY);
                    int lyEnd = Math.Min(chunk.MaxLocalY, maxVy - baseY);
                    int lzStart = Math.Max(0, minVz - baseZ);
                    int lzEnd = Math.Min(VoxelConstants.ChunkMask, maxVz - baseZ);
                    if (lyStart > lyEnd) continue;

                    VoxelCell[] cells = chunk.Cells;
                    for (int lz = lzStart; lz <= lzEnd; lz++)
                    {
                        int vz = baseZ + lz;
                        int zBase = lz << (VoxelConstants.ChunkShift * 2);
                        for (int ly = lyStart; ly <= lyEnd; ly++)
                        {
                            int vy = baseY + ly;
                            int yBase = zBase | (ly << VoxelConstants.ChunkShift);
                            for (int lx = lxStart; lx <= lxEnd; lx++)
                            {
                                VoxelCell cell = cells[yBase | lx];
                                if (!cell.IsSolid) continue;

                                var coord = new VoxelCoord(baseX + lx, vy, vz);
                                float dist = Vector3.Distance(worldPos, VoxelConstants.VoxelCenterToWorld(coord));
                                if (dist > radiusMeters) continue;

                                float falloff = MathF.Max(0.15f, 1.0f - 0.72f * (dist / radiusMeters));
                                float addedHeat = peakHeat * falloff;

                                ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(cell.Material);
                                if (props.Flammability > 0f)
                                {
                                    ApplyHeatToFlammable(world, coord, cell, props, addedHeat, simTime);
                                    affected++;
                                }
                                else if (CanGainSoot(cell.Material) && addedHeat >= 95f)
                                {
                                    int targetSoot = addedHeat >= 195f ? 3 : (addedHeat >= 145f ? 2 : 1);
                                    if (targetSoot > cell.SootLevel)
                                    {
                                        cell.SootLevel = targetSoot;
                                        cell.Heat = (byte)Math.Clamp((int)MathF.Max(cell.Heat, MathF.Min(200f, addedHeat * 0.75f)), 0, 255);
                                        world.SetVoxel(coord, cell, recordMutation: true, simTime);
                                        affected++;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        RecountBurning(world);
        return affected;
    }

    /// <summary>
    /// Cools and extinguishes burning/heated voxels within <paramref name="radiusMeters"/> of <paramref name="worldPos"/>
    /// (for Water Hose suppression). Returns the number of voxels cooled or extinguished.
    /// </summary>
    public int ExtinguishArea(
        VoxelWorldCore world,
        Vector3 worldPos,
        float radiusMeters,
        float coolingStrength,
        float simTime)
    {
        if (radiusMeters <= 0.01f || coolingStrength <= 0f || _activeCoords.Count == 0)
        {
            return 0;
        }

        float coolDelta = coolingStrength <= 4.0f ? coolingStrength * 180.0f : coolingStrength;
        float radSq = radiusMeters * radiusMeters;

        _stepKeysScratch.Clear();
        foreach (VoxelCoord c in _activeCoords)
        {
            _stepKeysScratch.Add(c);
        }

        int cooled = 0;
        for (int i = 0; i < _stepKeysScratch.Count; i++)
        {
            VoxelCoord coord = _stepKeysScratch[i];
            Vector3 center = VoxelConstants.VoxelCenterToWorld(coord);
            float distSq = Vector3.DistanceSquared(worldPos, center);
            if (distSq > radSq) continue;

            if (!_states.TryGetValue(coord, out ActiveFireState st)) continue;
            float dist = MathF.Sqrt(distSq);
            float factor = MathF.Max(0.25f, 1.0f - dist / radiusMeters);
            st.Heat = MathF.Max(0f, st.Heat - coolDelta * factor);

            VoxelCell cell = world.GetVoxel(coord);
            if (!cell.IsSolid)
            {
                _states.Remove(coord);
                _activeCoords.Remove(coord);
                continue;
            }

            bool wasBurning = cell.IsBurning;
            if (st.Heat < IgnitionHeatThreshold * 0.80f && cell.IsBurning)
            {
                cell.IsBurning = false;
            }
            cell.Heat = (byte)Math.Clamp((int)MathF.Round(st.Heat), 0, 255);
            world.SetVoxel(coord, cell, recordMutation: wasBurning && !cell.IsBurning, simTime);

            if (st.Heat <= 1f && !cell.IsBurning)
            {
                _states.Remove(coord);
                _activeCoords.Remove(coord);
            }
            else
            {
                _states[coord] = st;
            }
            cooled++;
        }

        RecountBurning(world);
        return cooled;
    }

    /// <summary>
    /// Advances voxel-by-voxel fire, upward + downwind thermal spread, charring, masonry soot deposition,
    /// and complete burn-out to <see cref="VoxelMaterial.Air"/>.
    /// Appends burned-out coordinates to <paramref name="outBurnedOutCoords"/> and exposed VFX emitter
    /// positions to <paramref name="outFlameEmitPositions"/> and <paramref name="outSmokeEmitPositions"/>.
    /// </summary>
    public void Step(
        VoxelWorldCore world,
        float dt,
        float simTime,
        Vector3 windDir,
        float windSpeed,
        List<VoxelCoord> outBurnedOutCoords,
        List<Vector3> outFlameEmitPositions,
        List<Vector3> outSmokeEmitPositions)
    {
        if (dt <= 0f || _activeCoords.Count == 0)
        {
            BurningVoxelCount = 0;
            return;
        }

        float safeDt = MathF.Min(dt, 0.1f);
        Vector3 windNorm = windDir.LengthSquared() > 1e-5f ? Vector3.Normalize(windDir) : Vector3.Zero;
        float clampedWind = Math.Clamp(windSpeed, 0f, 25f);

        _stepKeysScratch.Clear();
        foreach (VoxelCoord c in _activeCoords)
        {
            _stepKeysScratch.Add(c);
        }

        _removeScratch.Clear();
        _pendingHeatAdds.Clear();

        int flameEmitted = 0;
        int smokeEmitted = 0;
        int burningCount = 0;

        for (int i = 0; i < _stepKeysScratch.Count; i++)
        {
            VoxelCoord coord = _stepKeysScratch[i];
            if (!_states.TryGetValue(coord, out ActiveFireState st))
            {
                _removeScratch.Add(coord);
                continue;
            }

            VoxelCell cell = world.GetVoxel(coord);
            if (!cell.IsSolid)
            {
                _removeScratch.Add(coord);
                continue;
            }

            ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(cell.Material);

            if (cell.IsBurning && props.Flammability > 0f)
            {
                burningCount++;
                if (st.TotalBurnDurationSec <= 0.1f)
                {
                    st.TotalBurnDurationSec = MathF.Max(1.0f, props.BurnTimeSec);
                }

                st.Heat = MathF.Min(255f, MathF.Max(st.Heat, 215f) + 20f * safeDt);
                float windFan = 1.0f + MathF.Min(clampedWind * 0.025f, 0.45f);
                st.BurnElapsedSec += safeDt * windFan;

                // Burned completely to ash -> remove voxel with rewind logging!
                if (st.BurnElapsedSec >= st.TotalBurnDurationSec)
                {
                    world.SetVoxel(coord, VoxelCell.Air, recordMutation: true, simTime);
                    _removeScratch.Add(coord);
                    outBurnedOutCoords.Add(coord);
                    burningCount--;

                    if (smokeEmitted < MaxSmokeEmitsPerStep)
                    {
                        outSmokeEmitPositions.Add(VoxelConstants.VoxelCenterToWorld(coord));
                        smokeEmitted++;
                    }
                    continue;
                }

                // Ramp CharLevel 0..15 and convert timber to CharredWood past level 11!
                float progress = Math.Clamp(st.BurnElapsedSec / st.TotalBurnDurationSec, 0f, 1f);
                int targetChar = Math.Clamp((int)MathF.Floor(progress * 16f), 0, 15);
                byte targetHp = (byte)Math.Clamp((int)MathF.Round((1.0f - progress) * 255f), 1, 255);
                byte targetHeatByte = (byte)Math.Clamp((int)MathF.Round(st.Heat), 0, 255);

                bool visualChanged = false;
                VoxelCell updated = cell;
                if (targetChar > updated.CharLevel)
                {
                    updated.CharLevel = targetChar;
                    visualChanged = true;
                }

                if (targetChar >= CharredWoodConversionLevel && updated.Material != VoxelMaterial.CharredWood)
                {
                    updated.Material = VoxelMaterial.CharredWood;
                    visualChanged = true;
                }

                updated.Hp = targetHp;
                updated.Heat = targetHeatByte;
                if (targetHp < 140) updated.IsStressed = true;

                if (visualChanged)
                {
                    world.SetVoxel(coord, updated, recordMutation: true, simTime);
                }
                else if (updated.Hp != cell.Hp || updated.Heat != cell.Heat || updated.IsStressed != cell.IsStressed)
                {
                    world.SetVoxel(coord, updated, recordMutation: false);
                }

                // Propagate heat upward & downwind to neighboring voxels!
                for (int n = 0; n < HeatSpreadOffsets.Length; n++)
                {
                    VoxelCoord off = HeatSpreadOffsets[n];
                    VoxelCoord nCoord = coord + off;
                    VoxelCell nCell = world.GetVoxel(nCoord);
                    if (!nCell.IsSolid) continue;

                    float dirWeight = ComputeDirectionalSpreadWeight(off, windNorm, clampedWind);
                    ref readonly VoxelMaterialProps nProps = ref VoxelMaterialTable.Get(nCell.Material);

                    if (nProps.Flammability > 0f)
                    {
                        float heatAdd = 58.0f * nProps.Flammability * (0.40f + nProps.ThermalConductivity) * dirWeight * safeDt;
                        if (heatAdd > 0.01f)
                        {
                            _pendingHeatAdds.Add((nCoord, heatAdd));
                        }
                    }
                    else if (CanGainSoot(nCell.Material))
                    {
                        float heatAdd = 22.0f * dirWeight * safeDt;
                        if (heatAdd > 0.01f)
                        {
                            _pendingHeatAdds.Add((nCoord, heatAdd));
                        }
                    }
                }

                // Emit flame & smoke positions ONLY from exposed surface voxels (never wasted inside solid cores).
                st.FlameEmitTimer -= safeDt;
                st.SmokeEmitTimer -= safeDt;

                if ((st.FlameEmitTimer <= 0f && flameEmitted < MaxFlameEmitsPerStep) ||
                    (st.SmokeEmitTimer <= 0f && smokeEmitted < MaxSmokeEmitsPerStep))
                {
                    if (HasExposedFace(world, coord))
                    {
                        Vector3 worldCenter = VoxelConstants.VoxelCenterToWorld(coord);
                        if (st.FlameEmitTimer <= 0f && flameEmitted < MaxFlameEmitsPerStep)
                        {
                            outFlameEmitPositions.Add(worldCenter);
                            flameEmitted++;
                            st.FlameEmitTimer = 0.08f + (VoxelDestructionSolver.HashUInt(coord) & 31u) * 0.0025f;
                        }

                        if (st.SmokeEmitTimer <= 0f && smokeEmitted < MaxSmokeEmitsPerStep)
                        {
                            outSmokeEmitPositions.Add(worldCenter + new Vector3(0f, VoxelConstants.VoxelSize * 0.6f, 0f));
                            smokeEmitted++;
                            st.SmokeEmitTimer = 0.13f + ((VoxelDestructionSolver.HashUInt(coord) >> 5) & 31u) * 0.003f;
                        }
                    }
                    else
                    {
                        st.FlameEmitTimer = 0.20f;
                        st.SmokeEmitTimer = 0.25f;
                    }
                }

                _states[coord] = st;
            }
            else
            {
                // Heated but not yet burning: check ignition or cool naturally.
                if (props.Flammability > 0f && st.Heat >= IgnitionHeatThreshold)
                {
                    cell.IsBurning = true;
                    cell.Heat = (byte)Math.Clamp((int)MathF.Round(st.Heat), 0, 255);
                    world.SetVoxel(coord, cell, recordMutation: true, simTime);
                    st.TotalBurnDurationSec = MathF.Max(1.0f, props.BurnTimeSec);
                    st.FlameEmitTimer = 0f;
                    st.SmokeEmitTimer = 0f;
                    _states[coord] = st;
                    burningCount++;
                }
                else
                {
                    st.Heat = MathF.Max(0f, st.Heat - 14.0f * safeDt);
                    byte heatByte = (byte)Math.Clamp((int)MathF.Round(st.Heat), 0, 255);

                    if (st.Heat <= 1.0f)
                    {
                        if (cell.Heat != 0)
                        {
                            cell.Heat = 0;
                            world.SetVoxel(coord, cell, recordMutation: false);
                        }
                        _removeScratch.Add(coord);
                    }
                    else
                    {
                        if (cell.Heat != heatByte)
                        {
                            cell.Heat = heatByte;
                            world.SetVoxel(coord, cell, recordMutation: false);
                        }
                        _states[coord] = st;
                    }
                }
            }
        }

        // Apply deferred heat transfers to neighboring voxels (ignition & masonry soot).
        for (int i = 0; i < _pendingHeatAdds.Count; i++)
        {
            (VoxelCoord nCoord, float heatAdd) = _pendingHeatAdds[i];
            VoxelCell nCell = world.GetVoxel(nCoord);
            if (!nCell.IsSolid) continue;

            ref readonly VoxelMaterialProps nProps = ref VoxelMaterialTable.Get(nCell.Material);
            if (nProps.Flammability > 0f)
            {
                bool newlyIgnited = ApplyHeatToFlammable(world, nCoord, nCell, nProps, heatAdd, simTime);
                if (newlyIgnited) burningCount++;
            }
            else if (CanGainSoot(nCell.Material))
            {
                ApplyHeatAndSootToMasonry(world, nCoord, nCell, heatAdd, simTime);
            }
        }

        for (int i = 0; i < _removeScratch.Count; i++)
        {
            VoxelCoord c = _removeScratch[i];
            _states.Remove(c);
            _activeCoords.Remove(c);
        }

        BurningVoxelCount = Math.Max(0, burningCount);
    }

    /// <summary>
    /// Clears all tracked fire &amp; heat state.
    /// </summary>
    public void Clear()
    {
        _activeCoords.Clear();
        _states.Clear();
        BurningVoxelCount = 0;
    }

    /// <summary>
    /// Rebuilds the active heated/burning voxel set cleanly from <paramref name="world"/> after a
    /// Time Rewind scrub or commit so fire state stays 100% synchronized with rewound voxels.
    /// </summary>
    public void RewindSync(VoxelWorldCore world)
    {
        Clear();
        int burning = 0;

        foreach (VoxelChunk chunk in world.Chunks.Values)
        {
            if (chunk.SolidCount <= 0) continue;

            int minY = chunk.MinLocalY;
            int maxY = chunk.MaxLocalY;
            int baseX = chunk.Coord.X << VoxelConstants.ChunkShift;
            int baseY = chunk.Coord.Y << VoxelConstants.ChunkShift;
            int baseZ = chunk.Coord.Z << VoxelConstants.ChunkShift;
            VoxelCell[] cells = chunk.Cells;

            for (int lz = 0; lz < VoxelConstants.ChunkSize; lz++)
            {
                int zBase = lz << (VoxelConstants.ChunkShift * 2);
                for (int ly = minY; ly <= maxY; ly++)
                {
                    int yBase = zBase | (ly << VoxelConstants.ChunkShift);
                    for (int lx = 0; lx < VoxelConstants.ChunkSize; lx++)
                    {
                        VoxelCell cell = cells[yBase | lx];
                        if (!cell.IsSolid) continue;
                        if (!cell.IsBurning && cell.Heat <= 2) continue;

                        var coord = new VoxelCoord(baseX + lx, baseY + ly, baseZ + lz);
                        ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(cell.Material);
                        float burnDur = props.BurnTimeSec > 0.1f ? props.BurnTimeSec : 5.5f;
                        float elapsed = (cell.CharLevel / 16.0f) * burnDur;

                        _activeCoords.Add(coord);
                        _states[coord] = new ActiveFireState
                        {
                            Heat = cell.IsBurning ? MathF.Max(cell.Heat, 210f) : cell.Heat,
                            BurnElapsedSec = elapsed,
                            TotalBurnDurationSec = burnDur,
                            FlameEmitTimer = 0f,
                            SmokeEmitTimer = 0f
                        };

                        if (cell.IsBurning) burning++;
                    }
                }
            }
        }

        BurningVoxelCount = burning;
    }

    private bool ApplyHeatToFlammable(
        VoxelWorldCore world,
        VoxelCoord coord,
        VoxelCell cell,
        in VoxelMaterialProps props,
        float heatAdd,
        float simTime)
    {
        bool hadState = _states.TryGetValue(coord, out ActiveFireState st);
        if (!hadState)
        {
            st = new ActiveFireState
            {
                Heat = cell.Heat,
                BurnElapsedSec = (cell.CharLevel / 16.0f) * MathF.Max(1.0f, props.BurnTimeSec),
                TotalBurnDurationSec = MathF.Max(1.0f, props.BurnTimeSec)
            };
        }

        st.Heat = MathF.Min(255f, st.Heat + heatAdd);
        bool newlyIgnited = false;

        if (!cell.IsBurning && st.Heat >= IgnitionHeatThreshold)
        {
            cell.IsBurning = true;
            newlyIgnited = true;
            st.TotalBurnDurationSec = MathF.Max(1.0f, props.BurnTimeSec);
        }

        byte oldHeat = cell.Heat;
        byte heatByte = (byte)Math.Clamp((int)MathF.Round(st.Heat), 0, 255);
        cell.Heat = heatByte;

        // Record rewind mutation on first heat rise (0 -> >0) or ignition so Time Rewind cleanly restores pre-fire state!
        bool record = newlyIgnited || (oldHeat == 0 && heatByte > 0);
        world.SetVoxel(coord, cell, recordMutation: record, simTime);

        _activeCoords.Add(coord);
        _states[coord] = st;
        return newlyIgnited;
    }

    private void ApplyHeatAndSootToMasonry(
        VoxelWorldCore world,
        VoxelCoord coord,
        VoxelCell cell,
        float heatAdd,
        float simTime)
    {
        bool hadState = _states.TryGetValue(coord, out ActiveFireState st);
        if (!hadState)
        {
            st = new ActiveFireState { Heat = cell.Heat };
        }

        st.Heat = MathF.Min(230f, st.Heat + heatAdd);
        int targetSoot = st.Heat >= 185f ? 3 : (st.Heat >= 125f ? 2 : (st.Heat >= 65f ? 1 : 0));
        bool sootIncreased = targetSoot > cell.SootLevel;

        if (sootIncreased)
        {
            cell.SootLevel = targetSoot;
        }

        byte oldHeat = cell.Heat;
        byte heatByte = (byte)Math.Clamp((int)MathF.Round(st.Heat), 0, 255);
        cell.Heat = heatByte;
        // Never ignite masonry/concrete; record rewind mutation on soot increase or first heat rise!
        bool record = sootIncreased || (oldHeat == 0 && heatByte > 0);
        world.SetVoxel(coord, cell, recordMutation: record, simTime);

        _activeCoords.Add(coord);
        _states[coord] = st;
    }

    private void RecountBurning(VoxelWorldCore world)
    {
        int count = 0;
        foreach (VoxelCoord c in _activeCoords)
        {
            if (world.GetVoxel(c).IsBurning) count++;
        }
        BurningVoxelCount = count;
    }

    private static float ComputeDirectionalSpreadWeight(VoxelCoord off, Vector3 windNorm, float windSpeed)
    {
        float baseWeight;
        if (off.Y == 2)
        {
            baseWeight = 0.95f; // Rising thermal plume.
        }
        else if (off.Y == 1)
        {
            baseWeight = (off.X == 0 && off.Z == 0) ? 2.45f : 1.25f; // Strong upward buoyancy!
        }
        else if (off.Y == -1)
        {
            baseWeight = 0.38f; // Fire spreads slower downward.
        }
        else
        {
            baseWeight = 1.0f;
        }

        if (windSpeed > 0.05f && windNorm.LengthSquared() > 1e-5f)
        {
            Vector3 dir = Vector3.Normalize(new Vector3(off.X, off.Y * 0.35f, off.Z));
            float alignment = Vector3.Dot(dir, windNorm);
            if (alignment > 0f)
            {
                baseWeight *= 1.0f + alignment * windSpeed * 0.16f;
            }
            else if (alignment < 0f)
            {
                baseWeight *= MathF.Max(0.45f, 1.0f + alignment * windSpeed * 0.04f);
            }
        }

        return baseWeight;
    }

    private static bool HasExposedFace(VoxelWorldCore world, VoxelCoord coord)
    {
        for (int i = 0; i < SixNeighbors.Length; i++)
        {
            VoxelCell n = world.GetVoxel(coord + SixNeighbors[i]);
            if (n.IsAir || n.IsTransparent) return true;
        }
        return false;
    }

    private static bool CanGainSoot(VoxelMaterial mat) => mat is
        VoxelMaterial.Brick or
        VoxelMaterial.Mortar or
        VoxelMaterial.Stone or
        VoxelMaterial.Concrete or
        VoxelMaterial.ConcreteInterior or
        VoxelMaterial.Asphalt or
        VoxelMaterial.SheetMetal;
}
