using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

public enum GravityWellMode : byte
{
    Lift = 0,
    Crush = 1
}

/// <summary>
/// Pure C# physics &amp; field kinematics for the dual-mode Gravity Well tool:
///  - LIFT (Up): pure 2× anti-gravity straight UP (adds +3g = +29.43 m/s² on top of -1g Earth gravity -> net +2g = +19.62 m/s² straight UP, zero sideways push!).
///  - CRUSH (Down): pure 3× gravity straight DOWN (adds -2g = -19.62 m/s² on top of -1g Earth gravity -> net -3g = -29.43 m/s² straight DOWN, zero sideways push!).
/// </summary>
public static class GravityWellMath
{
    public const float EarthGravityMps2 = 9.81f;
    public const float FieldRadiusMeters = 7.8f;
    public const float FieldHeightMeters = 18.0f;
    public const float DurationSec = 5.4f;
    public const int MaxConcurrentWells = 3;

    // Exact requested multipliers:
    // Lift = 2× anti-gravity straight UP -> net +2g => applied extra vertical accel = +3g (+29.43 m/s²)
    // Crush = 3× gravity straight DOWN   -> net -3g => applied extra vertical accel = -2g (-19.62 m/s²)
    public const float LiftNetGravityMultiplier = 2.0f;
    public const float CrushNetGravityMultiplier = 3.0f;
    public const float LiftAppliedUpAccelMps2 = (LiftNetGravityMultiplier + 1.0f) * EarthGravityMps2;     // +29.43 m/s²
    public const float CrushAppliedDownAccelMps2 = (CrushNetGravityMultiplier - 1.0f) * EarthGravityMps2; // -19.62 m/s²

    /// <summary>
    /// Computes the strictly vertical 3D acceleration vector (m/s²) applied to a dynamic body inside the Gravity Well.
    /// Zero X/Z sideways drift — purely straight UP (2× anti-gravity) or purely straight DOWN (3× gravity).
    /// Returns Vector3.Zero outside the cylindrical well envelope.
    /// </summary>
    public static Vector3 ComputeFieldAcceleration(
        Vector3 wellCenter,
        Vector3 bodyPos,
        Vector3 bodyVel,
        GravityWellMode mode,
        float radiusMeters = FieldRadiusMeters)
    {
        float dx = bodyPos.X - wellCenter.X;
        float dz = bodyPos.Z - wellCenter.Z;
        if (dx * dx + dz * dz > radiusMeters * radiusMeters)
            return Vector3.Zero;

        float dy = bodyPos.Y - wellCenter.Y;
        if (dy < -1.5f || dy > FieldHeightMeters)
            return Vector3.Zero;

        if (mode == GravityWellMode.Lift)
        {
            // Pure 2× anti-gravity straight UP (+3g applied -> cancels -1g Earth gravity for net +2g = +19.62 m/s² UP!)
            return new Vector3(0f, LiftAppliedUpAccelMps2, 0f);
        }
        else
        {
            // Pure 3× gravity straight DOWN (-2g extra applied -> on top of -1g Earth gravity for net -3g = -29.43 m/s² DOWN!)
            return new Vector3(0f, -CrushAppliedDownAccelMps2, 0f);
        }
    }
}
