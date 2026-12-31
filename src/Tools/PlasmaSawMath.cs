using System;
using System.Numerics;
using DestructionSandbox.Voxel;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# deterministic physics &amp; thermal cutting formulas for Tool [0] Plasma Saw.
/// Computes material-calibrated plasma ablation energy (so Glass slices instantaneously, Wood chars &amp; ignites,
/// Brick/Concrete spark heavily, and even Structural Steel can be severed with sustained heat),
/// capsule-segment kerf geometry, and straight Laser Plane Slice sweep sampling.
/// </summary>
public static class PlasmaSawMath
{
    public const float PrecisionKerfRadiusMeters = 0.22f; // ~0.44m surgical slit (3–4 voxels wide)
    public const float HeavyKerfRadiusMeters = 0.36f;     // ~0.72m heavy demolition kerf (5–6 voxels wide)
    public const float DefaultPlungeDepthMeters = 2.65f;  // Deep enough to slice cleanly through thick walls, beams & columns!
    public const float LaserSlicePlungeDepthMeters = 3.85f;
    public const float BasePlasmaPowerPerSec = 1480.0f;   // Thermal ablation energy per second of beam contact
    public const float LaserSlicePowerPerPass = 520.0f;   // Concentrated sweeping plane slice energy per pass
    public const float ScorchBorderExtraMeters = 0.20f;   // Halo width of glowing char/soot on surviving kerf rim
    public const float MinDragSampleSpacingMeters = 0.14f;
    public const float LaserSliceMaxLengthMeters = 16.0f;
    public const float LaserSliceSweepSpeedMps = 11.5f;   // Sweeping plasma arc travel speed along straight slice line

    /// <summary>
    /// Normalized thermal cutting resistance per voxel material (higher = slower cut, brighter molten sparks).
    /// Guaranteed monotonic hierarchy:
    /// Glass &lt; LeafFoliage &lt; WoodPlank/Dirt/Grass &lt; WoodBeam/Bark &lt; Brick/Mortar &lt; Concrete/Stone &lt; RebarSteel &lt; StructuralSteel.
    /// Even StructuralSteel is cuttable with sustained plasma heat!
    /// </summary>
    public static float GetThermalCutResistance(VoxelMaterial mat) => mat switch
    {
        VoxelMaterial.Air => 0f,
        VoxelMaterial.Glass => 18f,
        VoxelMaterial.LeafFoliage => 24f,
        VoxelMaterial.CharredWood => 30f,
        VoxelMaterial.GrassTop => 38f,
        VoxelMaterial.DirtSoil => 42f,
        VoxelMaterial.WoodPlank => 48f,
        VoxelMaterial.RoofShingle => 56f,
        VoxelMaterial.TreeBark => 64f,
        VoxelMaterial.WoodBeam => 76f,
        VoxelMaterial.Mortar => 85f,
        VoxelMaterial.Brick => 112f,
        VoxelMaterial.Asphalt => 118f,
        VoxelMaterial.ConcreteInterior => 132f,
        VoxelMaterial.SheetMetal => 148f,
        VoxelMaterial.Stone => 176f,
        VoxelMaterial.MossyStone => 176f,
        VoxelMaterial.Concrete => 195f,
        VoxelMaterial.RebarSteel => 255f,
        VoxelMaterial.StructuralSteel => 340f,
        _ => 120f
    };

    /// <summary>
    /// Converts plasma contact energy into normalized 0..255 voxel HP damage for a given material.
    /// Returns values &gt;= 255 when the voxel vaporizes cleanly in a single cut step.
    /// </summary>
    public static int ComputeVoxelHpDamage(VoxelMaterial mat, float plasmaEnergy, float radialFalloff01)
    {
        if (mat == VoxelMaterial.Air || plasmaEnergy <= 0f || radialFalloff01 <= 0f)
            return 0;

        float resist = GetThermalCutResistance(mat);
        float ratio = (plasmaEnergy * radialFalloff01) / MathF.Max(12f, resist);
        int dmg = (int)MathF.Ceiling(ratio * 255.0f);
        return Math.Clamp(dmg, 1, 255);
    }

    /// <summary>
    /// Returns true if cutting this material emits intense molten orange-white metal/masonry sparks.
    /// </summary>
    public static bool IsHighSparkMaterial(VoxelMaterial mat) => mat is
        VoxelMaterial.StructuralSteel or
        VoxelMaterial.RebarSteel or
        VoxelMaterial.SheetMetal or
        VoxelMaterial.Concrete or
        VoxelMaterial.Stone or
        VoxelMaterial.MossyStone or
        VoxelMaterial.Brick;

    /// <summary>
    /// Returns true if the superheated plasma kerf should ignite surviving adjacent voxels of this material.
    /// </summary>
    public static bool ShouldPlasmaIgnite(VoxelMaterial mat) => mat is
        VoxelMaterial.WoodPlank or
        VoxelMaterial.WoodBeam or
        VoxelMaterial.RoofShingle or
        VoxelMaterial.TreeBark or
        VoxelMaterial.LeafFoliage or
        VoxelMaterial.CharredWood;

    /// <summary>
    /// Closest squared distance from point <paramref name="p"/> to line segment [<paramref name="a"/>, <paramref name="b"/>].
    /// </summary>
    public static float DistancePointToSegmentSq(Vector3 p, Vector3 a, Vector3 b, out float t)
    {
        Vector3 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-8f)
        {
            t = 0f;
            return (p - a).LengthSquared();
        }

        t = Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f);
        Vector3 closest = a + ab * t;
        return (p - closest).LengthSquared();
    }

    /// <summary>
    /// Computes the number of evenly spaced sub-steps needed to slice smoothly along a segment
    /// without leaving un-cut voxel bridges between frames or along a Laser Plane Slice.
    /// </summary>
    public static int ComputeSweepSteps(Vector3 start, Vector3 end, float stepSpacingMeters = MinDragSampleSpacingMeters)
    {
        float dist = Vector3.Distance(start, end);
        float step = MathF.Max(0.08f, stepSpacingMeters);
        return Math.Clamp((int)MathF.Ceiling(dist / step), 1, 96);
    }
}
