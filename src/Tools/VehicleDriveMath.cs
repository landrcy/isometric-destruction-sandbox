using System;
using System.Numerics;
using DestructionSandbox.Data;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# vehicle driving kinematics, destructive ramming energy scaling, and Minecraft-F5-style
/// third-person follow camera pose math for drivable micro-voxel cars and trucks (Sedan, Pickup, Fuel Tanker).
/// Shared identically by InteractTool, IsoCameraRig, and headless unit tests.
/// </summary>
public static class VehicleDriveMath
{
    public readonly struct VehicleSpec
    {
        public string DisplayName { get; init; }
        public float MaxForwardSpeedMps { get; init; }
        public float MaxReverseSpeedMps { get; init; }
        public float AccelMps2 { get; init; }
        public float BrakeDecelMps2 { get; init; }
        public float CoastDragPerSec { get; init; }
        public float LateralTireGripPerSec { get; init; }
        public float TurnRateRadPerSec { get; init; }
        public float RamPowerMultiplier { get; init; }
        public float FrontBumperReachMeters { get; init; }
        public float FrontBumperHalfWidthMeters { get; init; }
        public float FollowCamDistanceMeters { get; init; }
        public float FollowCamHeightMeters { get; init; }
        public float FollowCamLookAheadMeters { get; init; }
        public float HighlightRadiusMeters { get; init; }
    }

    public static VehicleSpec GetSpec(VoxelVehicleKind kind)
    {
        return kind switch
        {
            VoxelVehicleKind.Pickup => new VehicleSpec
            {
                DisplayName = "Blue Pickup Truck",
                MaxForwardSpeedMps = 19.5f,
                MaxReverseSpeedMps = 8.5f,
                AccelMps2 = 15.0f,
                BrakeDecelMps2 = 24.0f,
                CoastDragPerSec = 1.65f,
                LateralTireGripPerSec = 8.5f,
                TurnRateRadPerSec = 1.85f,
                RamPowerMultiplier = 1.55f,
                FrontBumperReachMeters = 2.95f,
                FrontBumperHalfWidthMeters = 1.05f,
                FollowCamDistanceMeters = 9.4f,
                FollowCamHeightMeters = 4.35f,
                FollowCamLookAheadMeters = 5.0f,
                HighlightRadiusMeters = 3.1f
            },
            VoxelVehicleKind.FuelTanker => new VehicleSpec
            {
                DisplayName = "Fuel Tanker Semi",
                MaxForwardSpeedMps = 15.5f,
                MaxReverseSpeedMps = 6.5f,
                AccelMps2 = 10.8f,
                BrakeDecelMps2 = 18.0f,
                CoastDragPerSec = 1.35f,
                LateralTireGripPerSec = 7.2f,
                TurnRateRadPerSec = 1.25f,
                RamPowerMultiplier = 2.75f,
                FrontBumperReachMeters = 5.65f,
                FrontBumperHalfWidthMeters = 1.20f,
                FollowCamDistanceMeters = 14.5f,
                FollowCamHeightMeters = 6.20f,
                FollowCamLookAheadMeters = 6.8f,
                HighlightRadiusMeters = 5.8f
            },
            _ => new VehicleSpec
            {
                DisplayName = "Red Sport Sedan",
                MaxForwardSpeedMps = 23.0f,
                MaxReverseSpeedMps = 9.5f,
                AccelMps2 = 18.5f,
                BrakeDecelMps2 = 28.0f,
                CoastDragPerSec = 1.75f,
                LateralTireGripPerSec = 9.6f,
                TurnRateRadPerSec = 2.15f,
                RamPowerMultiplier = 1.15f,
                FrontBumperReachMeters = 2.45f,
                FrontBumperHalfWidthMeters = 1.00f,
                FollowCamDistanceMeters = 8.4f,
                FollowCamHeightMeters = 3.85f,
                FollowCamLookAheadMeters = 4.8f,
                HighlightRadiusMeters = 2.6f
            }
        };
    }

    public static VoxelVehicleKind ParseVehicleKind(string? vehicleKind)
    {
        string k = (vehicleKind ?? "sedan").Trim().ToLowerInvariant();
        return k switch
        {
            "pickup" or "vehicle_pickup" or "truck" => VoxelVehicleKind.Pickup,
            "tanker" or "fuel_tanker" or "vehicle_tanker" or "semi" => VoxelVehicleKind.FuelTanker,
            _ => VoxelVehicleKind.Sedan
        };
    }

    public const float TurboSpeedMultiplier = 1.55f;
    public const float TurboAccelMultiplier = 1.65f;
    public const float ClimbStepUpSpeedMps = 5.4f;

    /// <summary>
    /// Computes planar forward/reverse speed, crisp tire grip lateral damping, and Ackermann-style
    /// yaw turning rate for a single physics step (preserving vertical gravity velocity Y!).
    /// </summary>
    public static void StepPlanarDriveKinematics(
        Vector3 currentVel,
        Vector3 flatForward,
        float throttleInput,
        float steerInput,
        bool handbrake,
        float dt,
        in VehicleSpec spec,
        out Vector3 nextVel,
        out float yawRateRadPerSec)
    {
        StepPlanarDriveKinematics(
            currentVel,
            flatForward,
            throttleInput,
            steerInput,
            handbrake,
            boost: false,
            dt,
            spec,
            out nextVel,
            out yawRateRadPerSec);
    }

    /// <summary>
    /// Full ground-vehicle planar driving kinematics with optional SHIFT turbo boost (1.55x top speed &amp; accel)
    /// and SPACE handbrake drift control.
    /// </summary>
    public static void StepPlanarDriveKinematics(
        Vector3 currentVel,
        Vector3 flatForward,
        float throttleInput,
        float steerInput,
        bool handbrake,
        bool boost,
        float dt,
        in VehicleSpec spec,
        out Vector3 nextVel,
        out float yawRateRadPerSec)
    {
        float safeDt = Math.Clamp(dt, 0.001f, 0.05f);
        Vector3 fwd = new(flatForward.X, 0f, flatForward.Z);
        fwd = fwd.LengthSquared() > 1e-6f ? Vector3.Normalize(fwd) : Vector3.UnitX;
        // Right vector in Godot right-handed coordinates: forward x Up
        Vector3 right = new(-fwd.Z, 0f, fwd.X);

        float fwdSpeed = Vector3.Dot(currentVel, fwd);
        float latSpeed = Vector3.Dot(currentVel, right);

        float clampedThrottle = Math.Clamp(throttleInput, -1f, 1f);
        float clampedSteer = Math.Clamp(steerInput, -1f, 1f);

        float maxFwd = spec.MaxForwardSpeedMps * (boost ? TurboSpeedMultiplier : 1.0f);
        float accelBase = spec.AccelMps2 * (boost ? TurboAccelMultiplier : 1.0f);

        if (handbrake)
        {
            float brakeStep = spec.BrakeDecelMps2 * 1.35f * safeDt;
            fwdSpeed = MoveToward(fwdSpeed, 0f, brakeStep);
        }
        else if (MathF.Abs(clampedThrottle) > 0.01f)
        {
            bool braking = (clampedThrottle > 0f && fwdSpeed < -0.5f) ||
                           (clampedThrottle < 0f && fwdSpeed > 0.5f);
            float accel = braking ? spec.BrakeDecelMps2 : accelBase;
            fwdSpeed += clampedThrottle * accel * safeDt;
        }
        else
        {
            fwdSpeed *= MathF.Exp(-spec.CoastDragPerSec * safeDt);
            if (MathF.Abs(fwdSpeed) < 0.06f) fwdSpeed = 0f;
        }

        fwdSpeed = Math.Clamp(fwdSpeed, -spec.MaxReverseSpeedMps, maxFwd);

        // Strong lateral tire grip eliminates ice-skating while allowing crisp controllable drifts on handbrake
        float grip = handbrake ? spec.LateralTireGripPerSec * 0.42f : spec.LateralTireGripPerSec;
        latSpeed *= MathF.Exp(-grip * safeDt);

        nextVel = fwd * fwdSpeed + right * latSpeed + new Vector3(0f, currentVel.Y, 0f);

        // Speed-scaled steering (smooth ramp from 0 -> full authority by 2.2 m/s; reverses cleanly when backing up)
        float absSpeed = MathF.Abs(fwdSpeed);
        float steerAuthority = Math.Clamp(absSpeed / 2.2f, 0f, 1f);
        float highSpeedFactor = 1.0f - 0.25f * Math.Clamp((absSpeed - 10f) / 16f, 0f, 1f);
        float dirSign = fwdSpeed >= -0.15f ? 1.0f : -1.0f;
        // Positive steerInput = A (left turn = +Y yaw in Godot right-handed space); D = right turn = -Y yaw
        yawRateRadPerSec = clampedSteer * spec.TurnRateRadPerSec * steerAuthority * highSpeedFactor * dirSign;
    }

    /// <summary>
    /// Computes active wheel-height step-up climb velocity when driving forward into low curbs, wall sills,
    /// or fallen rubble piles (&lt;= 0.85 m) so ground vehicles roll smoothly OVER debris without snagging.
    /// </summary>
    public static float ComputeClimbStepUpSpeed(
        float currentVelY,
        bool grounded,
        bool lowObstacleAhead,
        float forwardThrottle,
        bool boostHeld)
    {
        if (grounded && lowObstacleAhead && forwardThrottle > 0.10f)
            return MathF.Max(currentVelY, ClimbStepUpSpeedMps * (boostHeld ? 1.18f : 1.0f));
        return currentVelY;
    }

    /// <summary>
    /// Computes the Minecraft F5-style third-person trailing camera position &amp; look-at target
    /// smoothly behind the vehicle's rear bumper looking over the hood ahead.
    /// </summary>
    public static void ComputeThirdPersonFollowPose(
        Vector3 vehiclePos,
        Vector3 flatForward,
        in VehicleSpec spec,
        out Vector3 camPos,
        out Vector3 lookTarget)
    {
        Vector3 fwd = new(flatForward.X, 0f, flatForward.Z);
        fwd = fwd.LengthSquared() > 1e-6f ? Vector3.Normalize(fwd) : Vector3.UnitX;

        camPos = vehiclePos - fwd * spec.FollowCamDistanceMeters + new Vector3(0f, spec.FollowCamHeightMeters, 0f);
        lookTarget = vehiclePos + fwd * spec.FollowCamLookAheadMeters + new Vector3(0f, 0.35f, 0f);
    }

    /// <summary>
    /// Computes kinetic ramming pressure (kPa) delivered to static voxel walls/buildings by a driving vehicle.
    /// </summary>
    public static float ComputeRamImpactPressureKpa(float massKg, float speedMps, float ramPowerMultiplier)
    {
        if (speedMps < 3.5f) return 0f;
        float speedFactor = (speedMps - 2.5f) * (speedMps - 2.5f);
        float massScale = Math.Clamp(MathF.Sqrt(MathF.Max(400f, massKg) / 1400f), 0.7f, 2.8f);
        return Math.Clamp(speedFactor * 2.85f * massScale * ramPowerMultiplier, 0f, 1150f);
    }

    /// <summary>
    /// Returns the unit local forward vector of a stamped voxel vehicle given its 90°-stepped yaw angle.
    /// </summary>
    public static Vector3 ComputeStampedForwardDir(float yawDeg)
    {
        int rotSteps = ((int)MathF.Round(yawDeg / 90f) % 4 + 4) % 4;
        return rotSteps switch
        {
            1 => new Vector3(0f, 0f, 1f),
            2 => new Vector3(-1f, 0f, 0f),
            3 => new Vector3(0f, 0f, -1f),
            _ => new Vector3(1f, 0f, 0f)
        };
    }

    private static float MoveToward(float current, float target, float maxDelta)
    {
        if (MathF.Abs(target - current) <= maxDelta)
            return target;
        return current + MathF.Sign(target - current) * maxDelta;
    }
}
