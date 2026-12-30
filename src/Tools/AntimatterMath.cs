using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# drop kinematics, radius tiers, progressive small-start-to-full-radius growth curve,
/// gravitational collapse suction curve, and rapidly shrinking void particle envelopes for
/// Tool 7: Antimatter Bomb (zero Godot dependency so standalone .NET 8 unit tests verify all math).
/// </summary>
public static class AntimatterMath
{
    public const float SmallRadiusMeters = 2.60f;
    public const float DefaultRadiusMeters = 4.25f;
    public const float LargeRadiusMeters = 6.20f;

    public const float MinDropClearanceMeters = 10.5f;
    public const float MinDropAltitudeMeters = 17.5f;
    public const float InitialDropSpeedMps = 7.5f;
    public const float DropGravityMps2 = 24.0f;

    /// <summary>Total lifetime of the growing-then-collapsing 3D Antimatter singularity sphere.</summary>
    public const float VortexDurationSec = 1.08f;

    /// <summary>Normalized lifetime when the sphere finishes expanding from smallish (0.22R) to full radius (1.015R).</summary>
    public const float GrowthPeakNormalized = 0.28f;

    /// <summary>Normalized lifetime when the gravitational collapse &amp; inward suction kicks in.</summary>
    public const float CollapseStartNormalized = 0.40f;

    /// <summary>Multiplier of deletion radius over which the collapsing black hole pulls debris &amp; props inward.</summary>
    public const float GravityPullRadiusMultiplier = 3.25f;

    public static readonly float[] RadiusTiers = [SmallRadiusMeters, DefaultRadiusMeters, LargeRadiusMeters];
    public static readonly string[] RadiusTierLabels = ["Compact (2.6m)", "Standard (4.25m)", "Singularity (6.2m)"];
    public const int DefaultTierIndex = 1;

    /// <summary>
    /// Overhead release altitude for a WorldBox-style sky-dropped Antimatter Bomb.
    /// </summary>
    public static float ComputeDropAltitude(float targetY)
    {
        return MathF.Max(targetY + MinDropClearanceMeters, MinDropAltitudeMeters);
    }

    /// <summary>
    /// Evaluates the exact vertical drop position at <paramref name="elapsedSec"/> seconds after release.
    /// </summary>
    public static Vector3 EvaluateDropPosition(Vector3 spawnPos, float elapsedSec)
    {
        float t = MathF.Max(0f, elapsedSec);
        float dropDist = InitialDropSpeedMps * t + 0.5f * DropGravityMps2 * t * t;
        return new Vector3(spawnPos.X, spawnPos.Y - dropDist, spawnPos.Z);
    }

    /// <summary>
    /// Evaluates the true-3D pitch-black Antimatter sphere radius over time:
    ///   - 0.00..0.28 normalized: starts smallish (0.22 * R) and swells smoothly to full deletion coverage (1.015 * R),
    ///     progressively breaking &amp; erasing everything the growing black surface touches 1:1 in real time.
    ///   - 0.28..0.40 normalized: brief ominous full-radius gravity hold (1.015 -&gt; 1.00 * R).
    ///   - 0.40..1.00 normalized: smooth gravitational implosion straight down to 0.0 while pulling nearby objects inward.
    /// </summary>
    public static float EvaluateVortexCoreScale(float elapsedSec, float radiusMeters, float durationSec = VortexDurationSec)
    {
        if (radiusMeters <= 0.01f || durationSec <= 1e-4f)
            return 0f;

        float u = elapsedSec / durationSec;
        if (u <= 0f) return radiusMeters * 0.22f;
        if (u >= 1f) return 0f;

        if (u < GrowthPeakNormalized)
        {
            float t = u / GrowthPeakNormalized;
            float easeOut = 1f - MathF.Pow(1f - t, 2.05f);
            return radiusMeters * (0.22f + 0.795f * easeOut);
        }

        if (u < CollapseStartNormalized)
        {
            float t = (u - GrowthPeakNormalized) / (CollapseStartNormalized - GrowthPeakNormalized);
            float pulse = MathF.Sin(t * MathF.PI * 2.5f) * 0.012f;
            float hold = 1.015f - 0.015f * t;
            return radiusMeters * MathF.Max(0.1f, hold + pulse);
        }

        float collapseT = (u - CollapseStartNormalized) / (1f - CollapseStartNormalized);
        float snap = 1f - MathF.Pow(collapseT, 1.22f);
        return radiusMeters * 1.00f * MathF.Max(0f, snap);
    }

    /// <summary>
    /// Evaluates the gravitational inward suction strength [0..1]:
    ///   - 0.0 during early growth (0.00..0.33) so the sphere expands cleanly first,
    ///   - ramps rapidly up across 0.33..0.46 as collapse begins,
    ///   - pulls powerfully inward during collapse (0.46..0.90), then tapers cleanly to 0 at 0.99.
    /// </summary>
    public static float EvaluateCollapsePullStrength(float elapsedSec, float durationSec = VortexDurationSec)
    {
        if (durationSec <= 1e-4f) return 0f;
        float u = elapsedSec / durationSec;
        if (u <= 0.33f || u >= 0.99f) return 0f;

        if (u < 0.46f)
        {
            float t = (u - 0.33f) / 0.13f;
            return t * t * (3f - 2f * t);
        }

        if (u < 0.90f)
        {
            float t = (u - 0.46f) / 0.44f;
            return 1.0f - 0.15f * t;
        }

        float endT = (u - 0.90f) / 0.09f;
        return MathF.Max(0f, 0.85f * (1f - endT));
    }

    /// <summary>
    /// Computes the inward gravitational pull acceleration vector (m/s^2) pulling a dynamic body
    /// toward <paramref name="voidCenter"/> during Antimatter collapse, with mild upward lift so
    /// grounded barrels and voxel slabs unstick from concrete friction and tumble cleanly inward.
    /// </summary>
    public static Vector3 ComputeGravityPullAcceleration(
        Vector3 bodyPos,
        Vector3 voidCenter,
        float pullRadiusMeters,
        float pullStrength,
        float maxAccelMps2 = 58.0f)
    {
        if (pullStrength <= 0.001f || pullRadiusMeters <= 0.1f)
            return Vector3.Zero;

        Vector3 toVoid = voidCenter - bodyPos;
        float dist = toVoid.Length();
        if (dist <= 0.08f || dist >= pullRadiusMeters)
            return Vector3.Zero;

        Vector3 dir = toVoid / dist;
        // Stronger pull closer to the collapsing singularity, still noticeable out near pullRadius
        float normDist = dist / pullRadiusMeters;
        float falloff = MathF.Pow(1f - normDist, 1.15f);
        float mag = maxAccelMps2 * pullStrength * (0.28f + 0.72f * falloff);

        // Gentle upward unsticking lift for low/grounded objects so barrels & slabs drag smoothly toward the void
        Vector3 accel = dir * mag;
        if (bodyPos.Y < voidCenter.Y + 0.6f)
            accel.Y += mag * 0.24f;
        return accel;
    }

    /// <summary>
    /// Evaluates the electric-violet rim &amp; lightning intensity envelope across growth and collapse.
    /// </summary>
    public static float EvaluateVortexRimIntensity(float elapsedSec, float durationSec = VortexDurationSec)
    {
        if (durationSec <= 1e-4f) return 0f;
        float u = elapsedSec / durationSec;
        if (u <= 0f || u >= 1f) return 0f;

        if (u < 0.18f)
        {
            float t = u / 0.18f;
            return 0.70f + 0.80f * MathF.Sin(t * MathF.PI);
        }

        if (u < 0.74f)
            return 0.88f;

        float endT = (u - 0.74f) / 0.26f;
        float snapSpike = endT < 0.45f
            ? 0.88f + 0.62f * (endT / 0.45f)
            : 1.50f * MathF.Pow(1f - (endT - 0.45f) / 0.55f, 1.8f);
        return MathF.Max(0f, snapSpike);
    }

    /// <summary>
    /// Rapidly shrinks each black antimatter void particle from full crisp size (1.0) straight down to 0.0
    /// so particles visibly contract and vanish into the singularity.
    /// </summary>
    public static float EvaluateShrinkingParticleScale(float normalizedAge)
    {
        if (normalizedAge <= 0f) return 1f;
        if (normalizedAge >= 1f) return 0f;

        if (normalizedAge < 0.14f)
            return 0.82f + 0.18f * (normalizedAge / 0.14f);

        float t = (normalizedAge - 0.14f) / 0.86f;
        return MathF.Max(0f, MathF.Pow(1f - t, 1.75f));
    }
}
