using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

public enum GravityWellMode : byte
{
    Lift = 0,
    Crush = 1
}

/// <summary>
/// Pure C# physics &amp; field kinematics for the dual-mode Gravity Well tool (Lift vs Crush).
/// </summary>
public static class GravityWellMath
{
    public const float FieldRadiusMeters = 7.8f;
    public const float DurationSec = 5.4f;
    public const int MaxConcurrentWells = 3;

    // Lift (Anti-Gravity) parameters: smoothly counters Earth gravity (9.81 m/s²) and levitates debris into a spinning vortex!
    public const float LiftTargetAltitudeOffsetMeters = 6.2f;
    public const float LiftUpAccelMps2 = 25.5f;
    public const float LiftSwirlAccelMps2 = 10.5f;
    public const float LiftInwardCenteringMps2 = 7.2f;

    // Crush (Hyper-Gravity) parameters: slams debris & standing roofs violently downward & inward!
    public const float CrushDownAccelMps2 = 54.0f;
    public const float CrushInwardAccelMps2 = 18.0f;

    /// <summary>
    /// Computes the 3D acceleration vector (m/s²) applied to a dynamic body inside the Gravity Well.
    /// Returns Vector3.Zero outside <paramref name="radiusMeters"/>.
    /// </summary>
    public static Vector3 ComputeFieldAcceleration(
        Vector3 wellCenter,
        Vector3 bodyPos,
        Vector3 bodyVel,
        GravityWellMode mode,
        float radiusMeters = FieldRadiusMeters)
    {
        Vector3 delta = bodyPos - wellCenter;
        Vector2 horiz = new(delta.X, delta.Z);
        float horizDist = horiz.Length();
        float vertDist = MathF.Abs(delta.Y);

        // Tall cylindrical-spherical influence envelope so tall roofs & lifted debris stay captured!
        float effDist = MathF.Sqrt(horizDist * horizDist + (vertDist * 0.55f) * (vertDist * 0.55f));
        if (effDist > radiusMeters)
            return Vector3.Zero;

        float falloff = Math.Clamp(1.0f - effDist / radiusMeters, 0.15f, 1.0f);
        Vector3 radialIn = horizDist > 0.08f
            ? new Vector3(-horiz.X / horizDist, 0f, -horiz.Y / horizDist)
            : Vector3.Zero;

        if (mode == GravityWellMode.Lift)
        {
            // Counter Earth gravity + spring smoothly toward levitation ceiling + orbital swirl!
            float targetY = wellCenter.Y + LiftTargetAltitudeOffsetMeters;
            float heightErr = targetY - bodyPos.Y;
            float verticalAccel = 9.81f + Math.Clamp(heightErr * 3.8f, -6.5f, LiftUpAccelMps2) - bodyVel.Y * 1.45f;

            Vector3 tangent = horizDist > 0.08f
                ? new Vector3(-horiz.Y / horizDist, 0f, horiz.X / horizDist)
                : new Vector3(1f, 0f, 0f);

            // Gentle centering pull so chunks orbit near r ~ 2.2m instead of flying outside the cylinder
            float orbitErr = horizDist - 2.2f;
            Vector3 centering = radialIn * Math.Clamp(orbitErr * 2.8f, -4.0f, LiftInwardCenteringMps2);

            return new Vector3(0f, verticalAccel * (0.45f + 0.55f * falloff), 0f)
                 + tangent * (LiftSwirlAccelMps2 * falloff)
                 + centering * falloff;
        }
        else
        {
            // CRUSH mode: violent downward hyper-gravity slam + inward compression toward ground center!
            float downAccel = -CrushDownAccelMps2 * (0.45f + 0.55f * falloff);
            Vector3 inward = radialIn * (CrushInwardAccelMps2 * falloff);
            return new Vector3(inward.X, downAccel, inward.Z);
        }
    }
}
