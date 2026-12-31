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
    /// <summary>Snappy 1.20-second fuse on Left-Click bouncing throw (Right-Click detonates instantly on impact).</summary>
    public const float DefaultFuseDurationSec = 1.20f;

    /// <summary>Grenade rigid-body mass (kg) for lively ballistic throw arcs &amp; bounces.</summary>
    public const float GrenadeMassKg = 1.35f;

    /// <summary>Voxel structural concussion break radius (m) — cracks walls &amp; shatters glass cleanly without fire/soot.</summary>
    public const float StructuralBreakRadiusMeters = 4.60f;

    /// <summary>Peak pure-kinetic shockwave overpressure (kPa) — shatters glass, blows open wood/brick/concrete slabs.</summary>
    public const float StructuralPressureKpa = 680.0f;

    /// <summary>Wide radial knockback radius (m) forcing ALL dynamic chunks, props, barrels &amp; water swiftly away!</summary>
    public const float ForcePushRadiusMeters = 12.50f;

    /// <summary>Peak outward launch velocity (m/s) imparted at close range to flung voxel chunks &amp; props.</summary>
    public const float PeakLaunchSpeedMps = 36.0f;

    /// <summary>Upward lift bias mixed into the radial outward vector so flung debris sails cleanly off the floor.</summary>
    public const float UpwardLiftBias = 0.38f;

    /// <summary>Duration of the crisp blinding concussive flash sphere (seconds) — zero lingering smoke.</summary>
    public const float FlashDurationSec = 0.16f;

    /// <summary>Duration of the rapidly expanding translucent 3D shockwave shell (seconds).</summary>
    public const float WaveExpandDurationSec = 0.28f;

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

        // Sharp, punchy near-field falloff so everything inside the shockwave flies away instantaneously
        float t = Math.Clamp(1.0f - dist / radius, 0f, 1f);
        float falloff = MathF.Pow(t, 0.72f);

        Vector3 horizontalDir = dist > 0.05f ? delta / dist : Vector3.UnitY;
        Vector3 launchDir = Vector3.Normalize(horizontalDir + new Vector3(0f, UpwardLiftBias, 0f));
        return launchDir * (peakSpeedMps * falloff);
    }

    /// <summary>
    /// Computes the visual shockwave dome radius (m) at <paramref name="ageSec"/> using a fast
    /// ease-out supersonic expansion curve from 0.35m to <paramref name="maxRadiusMeters"/>.
    /// </summary>
    public static float EvaluateWaveRadius(float ageSec, float maxRadiusMeters = ForcePushRadiusMeters * 0.85f)
    {
        float u = Math.Clamp(ageSec / WaveExpandDurationSec, 0f, 1f);
        float easeOut = 1.0f - MathF.Pow(1.0f - u, 3.0f);
        return 0.35f + (maxRadiusMeters - 0.35f) * easeOut;
    }
}
