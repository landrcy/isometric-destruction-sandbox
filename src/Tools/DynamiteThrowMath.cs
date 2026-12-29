using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# ballistic throw solver, fuse burn progression, and tuning constants for
/// Tool 6: Throwable Dynamite (2.0s burning fuse, dynamic Jolt bounce/collisions,
/// and compact surgical demolition blast).
/// Zero Godot dependency so standalone .NET 8 unit tests exercise exact physics trajectories.
/// </summary>
public static class DynamiteThrowMath
{
    public const float DefaultFuseDurationSec = 2.0f;
    public const float BlastRadiusMeters = 2.15f;
    public const float BlastImpulse = 155.0f;
    public const float StructuralDamage = 175.0f;
    public const float FireSplashRadius = 0.65f;
    public const float StickMassKg = 2.8f;
    public const float GlassBreakSpeedMps = 7.2f;
    public const float DefaultGravityMps2 = 9.8f;

    /// <summary>
    /// Computes a natural foreground camera-side throw origin relative to the aimed 3D target point.
    /// Places the stick cleanly along the camera-to-target horizontal sightline so every throw arcs
    /// visibly into frame without clipping off-screen or behind the camera.
    /// </summary>
    public static Vector3 ComputeThrowOrigin(Vector3 targetWorld, Vector3 cameraWorld, bool shortLob)
    {
        Vector3 toCam = cameraWorld - targetWorld;
        Vector3 flatToCam = new(toCam.X, 0f, toCam.Z);
        float flatLen = flatToCam.Length();
        Vector3 backDir = flatLen > 1e-4f
            ? flatToCam / flatLen
            : Vector3.Normalize(new Vector3(0.7071f, 0f, 0.7071f));

        // Slight right-handed offset perpendicular to sightline for natural side-arm arc readability
        Vector3 rightDir = new(-backDir.Z, 0f, backDir.X);

        float backDist = shortLob ? 3.2f : 7.4f;
        float heightOffset = shortLob ? 2.35f : 3.55f;
        float sideOffset = shortLob ? 0.35f : 0.75f;

        Vector3 origin = targetWorld + backDir * backDist + rightDir * sideOffset + new Vector3(0f, heightOffset, 0f);
        if (origin.Y < 1.35f)
            origin.Y = 1.35f;
        return origin;
    }

    /// <summary>
    /// Solves the exact closed-form parabolic throw velocity that carries a dynamite stick from
    /// <paramref name="origin"/> to <paramref name="target"/> under uniform downward gravity,
    /// leaving 1.2s–1.6s of live fuse sizzle &amp; bounce time after impact before the 2.0s detonation.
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

        // Crisp readable flight duration (~0.45s..0.76s) so you see the sparking arc AND still have ~1.3s bounce/fuse!
        float baseSpeed = shortLob ? 8.2f : 12.8f;
        float rawTime = horizDist / baseSpeed + (shortLob ? 0.16f : 0.08f);
        flightTimeSec = Math.Clamp(rawTime, 0.38f, shortLob ? 0.72f : 0.80f);

        float vx = delta.X / flightTimeSec;
        float vz = delta.Z / flightTimeSec;
        float vy = (delta.Y + 0.5f * g * flightTimeSec * flightTimeSec) / flightTimeSec;

        Vector3 vel = new(vx, vy, vz);
        float maxSpeed = shortLob ? 18.0f : 28.0f;
        float speed = vel.Length();
        if (speed > maxSpeed && speed > 1e-4f)
            vel *= maxSpeed / speed;

        return vel;
    }

    /// <summary>
    /// Evaluates the exact world position along a ballistic throw arc at time <paramref name="tSec"/>.
    /// </summary>
    public static Vector3 SampleArcPoint(
        Vector3 origin,
        Vector3 initialVelocity,
        float tSec,
        float gravity = DefaultGravityMps2)
    {
        float t = MathF.Max(0f, tSec);
        return new Vector3(
            origin.X + initialVelocity.X * t,
            origin.Y + initialVelocity.Y * t - 0.5f * gravity * t * t,
            origin.Z + initialVelocity.Z * t);
    }

    /// <summary>
    /// Returns normalized remaining fuse length in [0..1] (1 = freshly lit, 0 = detonation).
    /// </summary>
    public static float EvaluateFuseFraction(float remainingSec, float durationSec = DefaultFuseDurationSec)
    {
        if (durationSec <= 1e-4f)
            return 0f;
        return Math.Clamp(remainingSec / durationSec, 0f, 1f);
    }
}
