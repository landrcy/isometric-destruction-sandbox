using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# deterministic ballistic, steering &amp; thermal formulas for:
///   - Tool [I] Orbital Ion Cannon (sky-to-ground charge + column crater + beam sweep)
///   - Tool [C] Cryo Freeze Ray / Cryo Bomb (flash-freeze sphere + parabolic canister throw)
///   - Tool [M] Guided Missile / 3-Missile Carpet Airstrike (proportional steering + salvo spread)
/// </summary>
public static class SuperWeaponMath
{
    // Orbital Ion Cannon
    public const float IonChargeDurationSec = 0.78f;
    public const float IonFireDurationSec = 1.65f;
    public const float IonDefaultCoreRadiusMeters = 2.15f;
    public const float IonBeamSkyHeightMeters = 42.0f;
    public const float IonSweepMaxSpeedMps = 4.2f;

    // Cryo Freeze Laser / Cryo Bomb (Plasma-Saw-style laser to cursor + optional quick RMB bomb)
    public const float CryoPrecisionRadiusMeters = 0.62f;
    public const float CryoWideRadiusMeters = 1.25f;
    public const float CryoRayRadiusMeters = 0.95f;
    public const float CryoBombRadiusMeters = 3.65f;
    public const float CryoGravityMps2 = 22.0f;

    // Guided Missile (LMB) & 4x Stronger Heavy Carpet Airstrike (RMB)
    public const float MissileLaunchHeightMeters = 26.0f;
    public const float MissileLaunchBackOffsetMeters = 14.0f;
    public const float MissileSpeedMps = 26.5f;
    public const float MissileTurnRateRadPerSec = 5.4f;
    public const float MissileBlastRadiusMeters = 3.35f;
    public const float MissileBlastPressureKpa = 880.0f;
    public const float MissileBlastImpulse = 26.0f;
    public const int AirstrikeSalvoCount = 3;
    public const float AirstrikeSpacingMeters = 4.6f;
    public const float AirstrikePowerMultiplier = 4.0f;
    public const float AirstrikeBlastRadiusMeters = 5.50f;
    public const float AirstrikeBlastPressureKpa = MissileBlastPressureKpa * AirstrikePowerMultiplier; // 3,520 kPa (4x stronger!)
    public const float AirstrikeBlastImpulse = MissileBlastImpulse * 2.4f; // 62.4 impulse

    /// <summary>
    /// Computes normalized 0..1 Orbital Ion charge intensity (smooth ramp with peak lock flare).
    /// </summary>
    public static float EvaluateIonChargeProgress(float elapsedSec)
    {
        if (elapsedSec <= 0f) return 0f;
        return Math.Clamp(elapsedSec / IonChargeDurationSec, 0f, 1f);
    }

    /// <summary>
    /// Computes instantaneous beam radius during the main Orbital Ion firing window (rapid snap-open, sustained roar, clean collapse).
    /// </summary>
    public static float EvaluateIonBeamRadius(float fireElapsedSec, float maxRadiusMeters = IonDefaultCoreRadiusMeters)
    {
        if (fireElapsedSec <= 0f || fireElapsedSec >= IonFireDurationSec) return 0f;
        float u = fireElapsedSec / IonFireDurationSec;
        if (u < 0.12f)
            return maxRadiusMeters * (0.35f + 0.65f * (u / 0.12f));
        if (u > 0.82f)
            return maxRadiusMeters * Math.Clamp((1.0f - u) / 0.18f, 0f, 1f);
        return maxRadiusMeters;
    }

    /// <summary>
    /// Proportional-navigation steering step for a live Guided Missile curving toward a moving target cursor.
    /// </summary>
    public static Vector3 SteerMissileVelocity(
        Vector3 missilePos,
        Vector3 currentVelocity,
        Vector3 targetPos,
        float dt,
        float speedMps = MissileSpeedMps,
        float turnRateRad = MissileTurnRateRadPerSec)
    {
        Vector3 toTarget = targetPos - missilePos;
        if (toTarget.LengthSquared() < 1e-4f)
            return currentVelocity.LengthSquared() > 1e-4f
                ? Vector3.Normalize(currentVelocity) * speedMps
                : -Vector3.UnitY * speedMps;

        Vector3 desiredDir = Vector3.Normalize(toTarget);
        Vector3 currDir = currentVelocity.LengthSquared() > 1e-4f
            ? Vector3.Normalize(currentVelocity)
            : desiredDir;

        float dot = Math.Clamp(Vector3.Dot(currDir, desiredDir), -1f, 1f);
        float angle = MathF.Acos(dot);
        float maxStep = MathF.Max(0.01f, turnRateRad * MathF.Max(0f, dt));
        if (angle <= maxStep || angle < 1e-4f)
            return desiredDir * speedMps;

        float t = maxStep / angle;
        Vector3 steered = Vector3.Normalize(Vector3.Lerp(currDir, desiredDir, t));
        return steered * speedMps;
    }

    /// <summary>
    /// Computes the 3 evenly spaced ground impact points for a Carpet Airstrike salvo centered on <paramref name="center"/>.
    /// </summary>
    public static Vector3[] ComputeAirstrikeSalvoTargets(Vector3 center, Vector3 runDirection, int count = AirstrikeSalvoCount, float spacingMeters = AirstrikeSpacingMeters)
    {
        count = Math.Clamp(count, 1, 7);
        Vector3 dir = new(runDirection.X, 0f, runDirection.Z);
        dir = dir.LengthSquared() > 1e-4f ? Vector3.Normalize(dir) : Vector3.UnitX;

        var result = new Vector3[count];
        float halfSpan = (count - 1) * 0.5f;
        for (int i = 0; i < count; i++)
        {
            result[i] = center + dir * ((i - halfSpan) * spacingMeters);
        }
        return result;
    }

    /// <summary>
    /// Solves a crisp parabolic throw velocity for a Cryo Bomb canister.
    /// </summary>
    public static Vector3 SolveCryoBombThrow(Vector3 origin, Vector3 target, out float flightTimeSec)
    {
        float horizDist = MathF.Sqrt((target.X - origin.X) * (target.X - origin.X) + (target.Z - origin.Z) * (target.Z - origin.Z));
        flightTimeSec = Math.Clamp(0.42f + horizDist * 0.042f, 0.38f, 1.35f);
        float invT = 1.0f / flightTimeSec;
        return new Vector3(
            (target.X - origin.X) * invT,
            (target.Y - origin.Y + 0.5f * CryoGravityMps2 * flightTimeSec * flightTimeSec) * invT,
            (target.Z - origin.Z) * invT);
    }
}
