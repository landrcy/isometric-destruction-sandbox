using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure C# swing kinematics &amp; material-calibrated impact specs for the 3D Sledgehammer tool.
/// </summary>
public static class SledgeMath
{
    public const float NormalRadiusMeters = 0.82f;
    public const float HeavyRadiusMeters = 1.24f;

    public const float NormalPressureKpa = 320f;
    public const float HeavyPressureKpa = 580f;

    public const float NormalKnockbackMps = 10.5f;
    public const float HeavyKnockbackMps = 17.5f;

    public const float NormalSwingDurationSec = 0.34f;
    public const float HeavySwingDurationSec = 0.50f;
    public const float ImpactNormalizedTime = 0.40f;

    /// <summary>
    /// Evaluates the 3D hammer swing pitch angle (degrees) across normalized swing progress u in [0..1]:
    ///  - 0.00..0.28: crisp back-swing windup (0° -> -62°)
    ///  - 0.28..0.40: explosive downward/forward strike (-62° -> +26°)
    ///  - 0.40..0.55: crunchy impact rebound (+26° -> +12°)
    ///  - 0.55..1.00: smooth recovery to ready pose (+12° -> 0°)
    /// </summary>
    public static float EvaluateSwingAngleDeg(float u)
    {
        u = Math.Clamp(u, 0f, 1f);
        if (u < 0.28f)
        {
            float t = u / 0.28f;
            float ease = t * t * (3f - 2f * t);
            return -62.0f * ease;
        }
        if (u < ImpactNormalizedTime)
        {
            float t = (u - 0.28f) / (ImpactNormalizedTime - 0.28f);
            float snap = t * t;
            return -62.0f + 88.0f * snap; // -> +26°
        }
        if (u < 0.56f)
        {
            float t = (u - ImpactNormalizedTime) / (0.56f - ImpactNormalizedTime);
            return 26.0f - 14.0f * t; // -> +12°
        }
        float rec = (u - 0.56f) / 0.44f;
        float recEase = rec * rec * (3f - 2f * rec);
        return 12.0f * (1.0f - recEase);
    }

    public static Vector3 ComputeKnockbackVelocity(Vector3 swingDir, bool isHeavy)
    {
        Vector3 dir = swingDir.LengthSquared() > 1e-6f ? Vector3.Normalize(swingDir) : Vector3.UnitZ;
        float spd = isHeavy ? HeavyKnockbackMps : NormalKnockbackMps;
        Vector3 lifted = Vector3.Normalize(new Vector3(dir.X, MathF.Max(0.24f, dir.Y + 0.28f), dir.Z));
        return lifted * spd;
    }
}
