using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# drop kinematics, radius tiers, and WorldBox-inspired black-violet singularity vortex
/// envelopes for Tool 7: Antimatter Bomb (zero Godot dependency so standalone .NET 8 unit tests
/// exercise exact drop trajectories, implosion scale curves, and rapidly shrinking void particles).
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

    /// <summary>Total lifetime of the super-black violet singularity vortex &amp; shrinking black particles.</summary>
    public const float VortexDurationSec = 0.96f;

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
    ///   - 0.00..0.16 normalized: starts ALREADY covering 100% of the deletion radius (1.00 -&gt; 1.06 * R) at impact/erasure
    ///   - 0.16..0.58 normalized: holds full-coverage gravity well over the erased area before starting to contract (1.06 -&gt; 0.78 * R)
    ///   - 0.58..1.00 normalized: rapid vacuum implosion collapse straight down to 0.0, unveiling the razor-clean carved void
    /// </summary>
    public static float EvaluateVortexCoreScale(float elapsedSec, float radiusMeters, float durationSec = VortexDurationSec)
    {
        if (radiusMeters <= 0.01f || durationSec <= 1e-4f)
            return 0f;

        float u = elapsedSec / durationSec;
        if (u <= 0f) return radiusMeters * 1.00f;
        if (u >= 1f) return 0f;

        if (u < 0.16f)
        {
            float t = u / 0.16f;
            float easeOut = 1f - MathF.Pow(1f - t, 2.6f);
            return radiusMeters * (1.00f + 0.06f * easeOut);
        }

        if (u < 0.58f)
        {
            float t = (u - 0.16f) / 0.42f;
            float pulse = MathF.Sin(t * MathF.PI * 4.0f) * 0.018f;
            float hold = 1.06f - 0.28f * (t * t);
            return radiusMeters * MathF.Max(0.1f, hold + pulse);
        }

        float collapseT = (u - 0.58f) / 0.42f;
        float snap = 1f - MathF.Pow(collapseT, 2.15f);
        return radiusMeters * 0.78f * MathF.Max(0f, snap);
    }

    /// <summary>
    /// Evaluates the electric-violet rim &amp; flash intensity (sharp ignition spike + final collapse snap).
    /// </summary>
    public static float EvaluateVortexRimIntensity(float elapsedSec, float durationSec = VortexDurationSec)
    {
        if (durationSec <= 1e-4f) return 0f;
        float u = elapsedSec / durationSec;
        if (u <= 0f || u >= 1f) return 0f;

        if (u < 0.14f)
        {
            float t = u / 0.14f;
            return 0.75f + 0.85f * MathF.Sin(t * MathF.PI);
        }

        if (u < 0.70f)
        {
            return 0.85f;
        }

        float endT = (u - 0.70f) / 0.30f;
        float snapSpike = endT < 0.45f
            ? 0.85f + 0.65f * (endT / 0.45f)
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

        // Brief crisp full-size pop, then rapid non-linear shrink straight to zero
        if (normalizedAge < 0.14f)
            return 0.82f + 0.18f * (normalizedAge / 0.14f);

        float t = (normalizedAge - 0.14f) / 0.86f;
        return MathF.Max(0f, MathF.Pow(1f - t, 1.75f));
    }
}
