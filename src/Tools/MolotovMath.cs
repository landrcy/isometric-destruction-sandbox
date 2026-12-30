using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# ballistic throw solver, glass-shatter thresholds, burning gasoline splash pattern,
/// and thermal drip math for Tool 9: Molotov Cocktail.
/// Zero Godot dependency so standalone .NET 8 unit tests exercise exact Molotov physics invariants.
/// </summary>
public static class MolotovMath
{
    public const float BottleMassKg = 1.45f;
    public const float MinShatterSpeedMps = 2.4f;
    public const float GlassPaneCrashSpeedMps = 5.5f;
    public const float MaxFlightSafetySec = 5.0f;

    public const float FuelSplashRadiusMeters = 1.15f;
    public const float InitialVoxelIgniteRadiusMeters = 1.10f;
    public const float VoxelIgniteRadiusMeters = 2.75f;
    public const float VoxelHeatIntensity = 3.2f;
    public const float InitialOilRadiusMeters = 0.48f;
    public const float TargetOilRadiusMeters = 2.65f;
    public const float OilSpreadDurationSec = 3.20f;
    public const float FuelPuddleRadiusMeters = TargetOilRadiusMeters;
    public const float FuelPuddleDurationSec = 16.0f;
    public const float PropHeatRadiusMeters = 3.20f;
    public const float PropHeatAmount = 3.2f;
    public const float DripPuddleHeightThresholdMeters = 0.65f;
    public const float DefaultGravityMps2 = 9.8f;

    /// <summary>
    /// Computes a crisp foreground camera-side throw origin relative to the aimed 3D target point.
    /// </summary>
    public static Vector3 ComputeThrowOrigin(Vector3 targetWorld, Vector3 cameraWorld, bool shortLob)
    {
        return DynamiteThrowMath.ComputeThrowOrigin(targetWorld, cameraWorld, shortLob);
    }

    /// <summary>
    /// Solves the exact parabolic throw velocity carrying a flaming Molotov bottle from
    /// <paramref name="origin"/> to <paramref name="target"/> under uniform downward gravity.
    /// </summary>
    public static Vector3 SolveBallisticThrow(
        Vector3 origin,
        Vector3 target,
        bool shortLob,
        out float flightTimeSec,
        float gravity = DefaultGravityMps2)
    {
        float g = MathF.Max(0.1f, gravity);
        Vector3 delta = target - origin;
        float horizDist = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);

        float baseSpeed = shortLob ? 8.6f : 13.4f;
        float rawTime = horizDist / baseSpeed + (shortLob ? 0.14f : 0.08f);
        flightTimeSec = Math.Clamp(rawTime, 0.36f, shortLob ? 0.70f : 0.78f);

        float vx = delta.X / flightTimeSec;
        float vz = delta.Z / flightTimeSec;
        float vy = (delta.Y + 0.5f * g * flightTimeSec * flightTimeSec) / flightTimeSec;

        Vector3 vel = new(vx, vy, vz);
        float maxSpeed = shortLob ? 18.5f : 29.0f;
        float speed = vel.Length();
        if (speed > maxSpeed && speed > 1e-4f)
            vel *= maxSpeed / speed;

        return vel;
    }

    /// <summary>
    /// Samples the exact parabolic arc position at elapsed time <paramref name="tSec"/>.
    /// </summary>
    public static Vector3 SampleArcPoint(
        Vector3 origin,
        Vector3 initialVelocity,
        float tSec,
        float gravity = DefaultGravityMps2)
    {
        return DynamiteThrowMath.SampleArcPoint(origin, initialVelocity, tSec, gravity);
    }

    /// <summary>
    /// Evaluates whether a Molotov bottle contact should shatter the glass bottle and ignite fuel.
    /// </summary>
    public static bool ShouldShatterOnImpact(float impactSpeedMps, float flightAgeSec)
    {
        if (flightAgeSec < 0.05f)
            return false;
        return impactSpeedMps >= MinShatterSpeedMps || flightAgeSec >= 0.25f;
    }

    /// <summary>
    /// Computes the burning gasoline splash footprint when a Molotov shatters against a surface:
    /// always ignites at the impact point, and when shattering high on a vertical wall, also
    /// produces a dripping secondary burning fuel puddle at the base of the wall.
    /// </summary>
    public static void ComputeSplashPattern(
        Vector3 hitPos,
        Vector3 hitNormal,
        out Vector3 primaryCenter,
        out Vector3 dripFloorCenter,
        out bool hasDripPuddle)
    {
        Vector3 n = hitNormal.LengthSquared() > 1e-4f ? Vector3.Normalize(hitNormal) : Vector3.UnitY;
        primaryCenter = hitPos + n * 0.10f;

        bool isVerticalSurface = MathF.Abs(n.Y) < 0.65f;
        if (isVerticalSurface && hitPos.Y >= DripPuddleHeightThresholdMeters)
        {
            hasDripPuddle = true;
            dripFloorCenter = new Vector3(
                hitPos.X + n.X * 0.42f,
                0.06f,
                hitPos.Z + n.Z * 0.42f);
        }
        else
        {
            hasDripPuddle = false;
            dripFloorCenter = primaryCenter;
        }
    }
}
