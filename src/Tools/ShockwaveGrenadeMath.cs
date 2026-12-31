using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# deterministic physics, concussion impulse falloff, and timing math
/// for Tool [K] Shockwave Grenade:
/// - ZERO smoke, ZERO fire, ZERO soot!
/// - Blinding pure-white/electric-cyan concussive flash + rapid 3D shockwave dome
/// - Immediately flings every loose chunk, dynamic prop, barrel, water particle, and newly
///   fractured building slab violently outward away from the blast center!
/// </summary>
public static class ShockwaveGrenadeMath
{
    /// <summary>1.60-second timed fuse (bounces/settles and counts down with an accelerating strobe before flashing).</summary>
    public const float DefaultFuseDurationSec = 1.60f;

    /// <summary>Grenade rigid-body mass (kg) for lively ballistic throw arcs &amp; bounces.</summary>
    public const float GrenadeMassKg = 1.35f;

    /// <summary>Voxel structural concussion break radius (m) — cracks walls &amp; shatters glass cleanly without fire/soot.</summary>
    public const float StructuralBreakRadiusMeters = 4.10f;

    /// <summary>Peak pure-kinetic shockwave overpressure (kPa) — shatters glass, cracks wood/brick/concrete cleanly.</summary>
    public const float StructuralPressureKpa = 540.0f;

    /// <summary>Controlled radial knockback radius (m) pushing nearby dynamic chunks, props &amp; debris swiftly outward.</summary>
    public const float ForcePushRadiusMeters = 9.00f;

    /// <summary>Controlled peak outward launch velocity (m/s) so chunks push sharply away without launching into orbit.</summary>
    public const float PeakLaunchSpeedMps = 14.5f;

    /// <summary>Modest upward lift bias mixed into the radial outward vector so debris skids &amp; tumbles cleanly outward.</summary>
    public const float UpwardLiftBias = 0.22f;

    /// <summary>Duration of the dazzling pure-white concussive flash burst (seconds) — zero lingering smoke.</summary>
    public const float FlashDurationSec = 0.28f;

    /// <summary>Duration of the brief faint air-shimmer pulse (seconds).</summary>
    public const float WaveExpandDurationSec = 0.22f;

    /// <summary>
    /// Computes the immediate radial outward velocity impulse (m/s) for a body at
    /// <paramref name="bodyPos"/> when a Shockwave Grenade flashes at <paramref name="origin"/>.
    /// Returns Vector3.Zero outside <see cref="ForcePushRadiusMeters"/>.
    /// </summary>
    public static Vector3 ComputeOutwardLaunchVelocity(
        Vector3 origin,
        Vector3 bodyPos,
        float forceRadiusMeters = ForcePushRadiusMeters,
        float peakSpeedMps = PeakLaunchSpeedMps)
    {
        float radius = MathF.Max(0.5f, forceRadiusMeters);
        Vector3 delta = bodyPos - origin;
        float dist = delta.Length();
        if (dist >= radius)
            return Vector3.Zero;

        // Smooth near-field falloff so nearby rubble pushes sharply outward without flying across the whole map
        float t = Math.Clamp(1.0f - dist / radius, 0f, 1f);
        float falloff = MathF.Pow(t, 1.10f);

        Vector3 horizontalDir = dist > 0.05f ? delta / dist : Vector3.UnitY;
        Vector3 launchDir = Vector3.Normalize(horizontalDir + new Vector3(0f, UpwardLiftBias, 0f));
        return launchDir * (peakSpeedMps * falloff);
    }

    /// <summary>
    /// Computes the subtle flash/shimmer expansion radius (m) at <paramref name="ageSec"/> using a fast
    /// ease-out expansion curve from 0.45m to <paramref name="maxRadiusMeters"/>.
    /// </summary>
    public static float EvaluateWaveRadius(float ageSec, float maxRadiusMeters = ForcePushRadiusMeters * 0.65f)
    {
        float u = Math.Clamp(ageSec / WaveExpandDurationSec, 0f, 1f);
        float easeOut = 1.0f - MathF.Pow(1.0f - u, 3.0f);
        return 0.45f + (maxRadiusMeters - 0.45f) * easeOut;
    }
}
