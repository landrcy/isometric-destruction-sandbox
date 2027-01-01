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
    public const float JumpImpulseMps = 8.2f;
    public const float FlightThrustAccelMps2 = 22.0f;
    public const float MaxClimbSpeedMps = 8.8f;
    public const float MaxFlightAltitudeMeters = 24.0f;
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
            isAirborne: false,
            dt,
            spec,
            out nextVel,
            out yawRateRadPerSec);
    }

    /// <summary>
    /// Full planar + mid-air steering &amp; turbo-boost kinematics for drivable &amp; flyable vehicles.
    /// Supports full WASD air-thrust &amp; air-steering while flying and 1.55x turbo boost on SHIFT.
    /// </summary>
    public static void StepPlanarDriveKinematics(
        Vector3 currentVel,
        Vector3 flatForward,
        float throttleInput,
        float steerInput,
        bool handbrake,
        bool boost,
        bool isAirborne,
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

        if (handbrake && !isAirborne)
        {
            float brakeStep = spec.BrakeDecelMps2 * 1.35f * safeDt;
            fwdSpeed = MoveToward(fwdSpeed, 0f, brakeStep);
        }
        else if (MathF.Abs(clampedThrottle) > 0.01f)
        {
            bool braking = (clampedThrottle > 0f && fwdSpeed < -0.5f) ||
                           (clampedThrottle < 0f && fwdSpeed > 0.5f);
            float accel = braking ? spec.BrakeDecelMps2 : accelBase;
            if (isAirborne) accel *= 0.85f;
            fwdSpeed += clampedThrottle * accel * safeDt;
        }
        else
        {
            float drag = isAirborne ? spec.CoastDragPerSec * 0.42f : spec.CoastDragPerSec;
            fwdSpeed *= MathF.Exp(-drag * safeDt);
            if (MathF.Abs(fwdSpeed) < 0.06f) fwdSpeed = 0f;
        }

        fwdSpeed = Math.Clamp(fwdSpeed, -spec.MaxReverseSpeedMps, maxFwd);

        // Strong lateral tire grip on ground; smooth aerodynamic side-damping while flying
        float grip = isAirborne
            ? spec.LateralTireGripPerSec * 0.40f
            : (handbrake ? spec.LateralTireGripPerSec * 0.42f : spec.LateralTireGripPerSec);
        latSpeed *= MathF.Exp(-grip * safeDt);

        nextVel = fwd * fwdSpeed + right * latSpeed + new Vector3(0f, currentVel.Y, 0f);

        // Speed-scaled steering on ground; responsive yaw thrusters even while hovering/flying!
        float absSpeed = MathF.Abs(fwdSpeed);
        float steerAuthority = isAirborne
            ? Math.Clamp(0.68f + absSpeed / 4.5f, 0.68f, 1.0f)
            : Math.Clamp(absSpeed / 2.2f, 0f, 1.0f);
        float highSpeedFactor = 1.0f - 0.22f * Math.Clamp((absSpeed - 12f) / 18f, 0f, 1f);
        float dirSign = (!isAirborne && fwdSpeed < -0.15f) ? -1.0f : 1.0f;
        // Positive steerInput = A (left turn = +Y yaw in Godot right-handed space); D = right turn = -Y yaw
        yawRateRadPerSec = clampedSteer * spec.TurnRateRadPerSec * steerAuthority * highSpeedFactor * dirSign;
    }

    /// <summary>
    /// Computes vertical velocity for rubble/curb climbing, SPACE tap-to-jump, and SPACE hold-to-fly rocket thrusters.
    /// </summary>
    public static float StepVerticalFlightAndClimb(
        float currentVelY,
        float currentAltMeters,
        bool grounded,
        bool jumpJustPressed,
        bool flyHeld,
        bool boostHeld,
        bool lowObstacleAhead,
        float forwardThrottle,
        float dt,
        out bool thrustersFiring)
    {
        float safeDt = Math.Clamp(dt, 0.001f, 0.05f);
        thrustersFiring = false;
        float nextVy = currentVelY;

        if (jumpJustPressed && grounded)
        {
            nextVy = MathF.Max(nextVy, JumpImpulseMps * (boostHeld ? 1.18f : 1.0f));
            thrustersFiring = true;
            return nextVy;
        }

        if (flyHeld)
        {
            thrustersFiring = true;
            if (currentAltMeters < MaxFlightAltitudeMeters)
            {
                float thrust = FlightThrustAccelMps2 * (boostHeld ? 1.24f : 1.0f);
                float maxClimb = MaxClimbSpeedMps * (boostHeld ? 1.20f : 1.0f);
                // Arrest downward falls snappily so players can recover & hover cleanly mid-air
                if (nextVy < 0f)
                    nextVy = MathF.Min(nextVy + thrust * 1.45f * safeDt, maxClimb);
                else
                    nextVy = MathF.Min(nextVy + thrust * safeDt, maxClimb);
            }
            else
            {
                nextVy = MathF.Min(nextVy, 0.4f);
            }
            return nextVy;
        }

        if (grounded && lowObstacleAhead && forwardThrottle > 0.10f)
        {
            // Active rubble / curb / fallen-chunk step-up climb so vehicles roll smoothly OVER obstacles!
            nextVy = MathF.Max(nextVy, ClimbStepUpSpeedMps * (boostHeld ? 1.18f : 1.0f));
        }

        return nextVy;
    }

    /// <summary>
    /// Computes the Minecraft F5-style third-person trailing camera position &amp; look-at target
    /// smoothly behind the vehicle's rear bumper looking over the hood ahead (tracks cleanly into the sky too!).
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
    /// Computes kinetic roof-crushing pressure (kPa) when a flying vehicle slams downward onto a building roof!
    /// </summary>
    public static float ComputeSkySlamPressureKpa(float massKg, float downwardSpeedMps, float ramPowerMultiplier)
    {
        if (downwardSpeedMps < 5.5f) return 0f;
        float speedFactor = (downwardSpeedMps - 3.0f) * (downwardSpeedMps - 3.0f);
        float massScale = Math.Clamp(MathF.Sqrt(MathF.Max(400f, massKg) / 1400f), 0.75f, 3.0f);
        return Math.Clamp(speedFactor * 3.45f * massScale * ramPowerMultiplier, 0f, 1380f);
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
