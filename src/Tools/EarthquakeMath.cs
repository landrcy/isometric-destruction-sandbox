using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure C# kinematics &amp; voxel-quantized jagged fault geometry for the Earthquake Ravine tool.
/// Shared identically by the baseplate shader, 3D voxel chasm walls, physics split colliders,
/// static voxel fault carving, and unit tests so every layer matches on the exact 0.125m grid.
/// </summary>
public static class EarthquakeMath
{
    public const float VoxelStepMeters = 0.125f;
    public const float RavineHalfLengthMeters = 9.5f;      // 19.0m jagged fault chasm
    public const float RavineMaxHalfWidthMeters = 1.75f;   // 3.5m wide at peak opening
    public const float RavineDepthMeters = 5.25f;          // 42 micro-voxels deep

    public const float OpenDurationSec = 1.25f;
    public const float DwellDurationSec = 1.85f;
    public const float CloseDurationSec = 1.45f;
    public const float TotalDurationSec = OpenDurationSec + DwellDurationSec + CloseDurationSec; // 4.55s

    /// <summary>
    /// Normalized ravine opening fraction [0..1]:
    ///  - 0.00..1.25s: tears smoothly open (0 -> 1)
    ///  - 1.25..3.10s: stays dramatically wide open (1.0) as walls &amp; debris tumble in
    ///  - 3.10..4.55s: tectonically slides back shut (1 -> 0), restoring the ground!
    /// </summary>
    public static float EvaluateOpenFraction(float ageSec)
    {
        if (ageSec <= 0f || ageSec >= TotalDurationSec)
            return 0f;

        if (ageSec < OpenDurationSec)
        {
            float u = Math.Clamp(ageSec / OpenDurationSec, 0f, 1f);
            // Crisp seismic snap open (fast ease-out)
            float inv = 1.0f - u;
            return 1.0f - inv * inv * inv;
        }

        if (ageSec < OpenDurationSec + DwellDurationSec)
            return 1.0f;

        float cu = Math.Clamp((ageSec - (OpenDurationSec + DwellDurationSec)) / CloseDurationSec, 0f, 1f);
        // Smooth tectonic slam shut (ease-in-out)
        float smooth = cu * cu * (3.0f - 2.0f * cu);
        return 1.0f - smooth;
    }

    /// <summary>Returns [0..1] closure progress during the closing phase, 0 before closing, 1 after.</summary>
    public static float EvaluateCloseProgress(float ageSec)
    {
        float closeStart = OpenDurationSec + DwellDurationSec;
        if (ageSec <= closeStart) return 0f;
        return Math.Clamp((ageSec - closeStart) / CloseDurationSec, 0f, 1f);
    }

    /// <summary>Quantizes a scalar distance cleanly to the 0.125m micro-voxel grid.</summary>
    public static float QuantizeVoxel(float meters) =>
        MathF.Floor(meters * 8.0f + 0.5f) * VoxelStepMeters;

    /// <summary>
    /// Deterministic voxel-stepped jagged tectonic zigzag offset perpendicular to the fault line.
    /// Identical formula is replicated in baseplate_grid.gdshader so cutout &amp; 3D walls align perfectly.
    /// </summary>
    public static float EvaluateZigzagOffset(float alongMeters, float seed)
    {
        float qAlong = MathF.Floor(alongMeters * 4.0f) * 0.25f; // 2-voxel blocky fault steps
        float raw = MathF.Sin(qAlong * 0.85f + seed) * 0.58f
                  + MathF.Sin(qAlong * 2.15f - seed * 1.7f) * 0.26f;
        return QuantizeVoxel(raw);
    }

    /// <summary>
    /// Half-width of the jagged ravine at distance <paramref name="alongMeters"/> from center,
    /// tapering cleanly to sharp fault tips at ±<paramref name="halfLen"/>.
    /// </summary>
    public static float EvaluateHalfWidthAt(float alongMeters, float halfLen, float currentMaxHalfWidth)
    {
        if (currentMaxHalfWidth <= 0.01f || halfLen <= 0.05f)
            return 0f;

        float norm = MathF.Abs(alongMeters) / halfLen;
        if (norm >= 1.0f)
            return 0f;

        float taper = norm <= 0.62f ? 1.0f : 1.0f - SmoothStep(0.62f, 1.0f, norm);
        float w = currentMaxHalfWidth * taper;
        return w < 0.06f ? 0f : QuantizeVoxel(w);
    }

    public static bool IsInsideRavineCorridor(
        Vector2 pointXZ,
        Vector2 centerXZ,
        Vector2 faultDirXZ,
        float halfLen,
        float currentMaxHalfWidth,
        float seed)
    {
        if (currentMaxHalfWidth <= 0.01f)
            return false;

        Vector2 dir = faultDirXZ.LengthSquared() > 1e-6f ? Vector2.Normalize(faultDirXZ) : Vector2.UnitX;
        Vector2 perp = new(-dir.Y, dir.X);
        Vector2 rel = pointXZ - centerXZ;
        float along = Vector2.Dot(rel, dir);
        float across = Vector2.Dot(rel, perp);

        float halfW = EvaluateHalfWidthAt(along, halfLen, currentMaxHalfWidth);
        if (halfW <= 0f)
            return false;

        float zig = EvaluateZigzagOffset(along, seed);
        return MathF.Abs(across - zig) <= halfW;
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3.0f - 2.0f * t);
    }
}
