using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

public enum LaserBombVariant
{
    RedPlasma = 0,
    CryoFreeze = 1
}

public enum LaserBombPhase
{
    Arming = 0,
    Firing = 1,
    CoolingDown = 2,
    Spent = 3
}

/// <summary>
/// Pure-C# deterministic math, radial spigot layout, timing state machine, and beam
/// kinematics for Tool [L] Laser Bomb (both Red Plasma-Saw and Cryo Freeze variants).
/// </summary>
public static class LaserBombMath
{
    /// <summary>Exact 2.0-second arming/countdown before all radial spigots fire.</summary>
    public const float ArmDurationSec = 2.0f;

    /// <summary>Exact 2.0-second continuous radial laser firing duration.</summary>
    public const float FireDurationSec = 2.0f;

    /// <summary>Brief power-down fade after the 2.0-second laser firing window ends.</summary>
    public const float CooldownDurationSec = 0.25f;

    /// <summary>Total active lifecycle duration before retirement.</summary>
    public const float TotalLifecycleSec = ArmDurationSec + FireDurationSec + CooldownDurationSec;

    /// <summary>Physical bomb mass (kg) for throw arcs, bounces, and God Hand grabs.</summary>
    public const float BombMassKg = 4.2f;

    /// <summary>Sphere hull radius (m) before radial spigot nozzles protrude outward.</summary>
    public const float SphereRadiusMeters = 0.34f;

    /// <summary>Length of each radial emitter spigot sticking out from the sphere surface (m).</summary>
    public const float SpigotProtrusionMeters = 0.22f;

    /// <summary>Distance from sphere center to each spigot's optical firing tip (m).</summary>
    public const float SpigotTipRadiusMeters = SphereRadiusMeters + SpigotProtrusionMeters;

    /// <summary>Effectively infinite laser reach (160m across the entire arena) unless blocked by solid geometry.</summary>
    public const float LaserRangeMeters = 160.0f;

    /// <summary>Hover stabilization lift above resting floor before locking still (m) so equatorial beams clear the ground.</summary>
    public const float FiringHoverLiftMeters = 0.56f;

    /// <summary>Zero spin while firing: the Laser Bomb stays completely still with rock-steady locked beams.</summary>
    public const float FiringSpinYawRadPerSec = 0.0f;

    /// <summary>Zero pitch wobble while firing so all 12 lasers remain completely steady.</summary>
    public const float FiringPitchWobbleAmpRad = 0.0f;

    /// <summary>Red Laser Bomb kerf radius per beam (matches Plasma Saw surgical kerf).</summary>
    public const float RedLaserKerfRadiusMeters = 0.24f;

    /// <summary>Red Laser Bomb thermal ablation power per second per beam (cuts Brick, Wood, Concrete, Glass, Steel).</summary>
    public const float RedLaserPowerPerSec = 2100.0f;

    /// <summary>Red Laser Bomb plunge depth beyond first contact voxel (tight so beam never ghosts behind intact walls).</summary>
    public const float RedLaserPlungeDepthMeters = 0.36f;

    /// <summary>Freeze Laser Bomb freeze radius at each laser hit point (turns structures into glass-brittle CryoIce).</summary>
    public const float FreezeLaserRadiusMeters = 0.68f;

    /// <summary>Number of radial emitter spigots protruding from the sphere.</summary>
    public const int SpigotCount = 12;

    /// <summary>
    /// 12 balanced 3D radial spigot unit directions protruding from the bomb sphere:
    /// - 6 equatorial spigots (60° spacing, +4° tilt so steady beams strike walls, columns &amp; vehicles)
    /// - 4 upper-mid spigots (90° spacing, +32° elevation for upper walls, roofs &amp; second stories)
    /// - 2 crown spigots (180° spacing, +62° elevation for high ceilings &amp; skyward spectacle)
    /// </summary>
    public static readonly Vector3[] LocalSpigotDirections = BuildSpigotDirections();

    private static Vector3[] BuildSpigotDirections()
    {
        var dirs = new Vector3[SpigotCount];
        int idx = 0;

        // 6 equatorial spigots (+4 deg upward tilt)
        float eqElev = 4.0f * MathF.PI / 180.0f;
        float eqCos = MathF.Cos(eqElev);
        float eqSin = MathF.Sin(eqElev);
        for (int i = 0; i < 6; i++)
        {
            float yaw = i * (MathF.PI * 2.0f / 6.0f);
            dirs[idx++] = Vector3.Normalize(new Vector3(MathF.Cos(yaw) * eqCos, eqSin, MathF.Sin(yaw) * eqCos));
        }

        // 4 upper-mid spigots (+32 deg elevation, 45 deg offset from equator)
        float midElev = 32.0f * MathF.PI / 180.0f;
        float midCos = MathF.Cos(midElev);
        float midSin = MathF.Sin(midElev);
        for (int i = 0; i < 4; i++)
        {
            float yaw = (i * 0.5f + 0.25f) * MathF.PI;
            dirs[idx++] = Vector3.Normalize(new Vector3(MathF.Cos(yaw) * midCos, midSin, MathF.Sin(yaw) * midCos));
        }

        // 2 high-crown spigots (+62 deg elevation)
        float topElev = 62.0f * MathF.PI / 180.0f;
        float topCos = MathF.Cos(topElev);
        float topSin = MathF.Sin(topElev);
        for (int i = 0; i < 2; i++)
        {
            float yaw = i * MathF.PI + MathF.PI * 0.16f;
            dirs[idx++] = Vector3.Normalize(new Vector3(MathF.Cos(yaw) * topCos, topSin, MathF.Sin(yaw) * topCos));
        }

        return dirs;
    }

    /// <summary>
    /// Evaluates the deterministic phase and normalized [0..1] progress within that phase
    /// for a Laser Bomb at <paramref name="elapsedSec"/> since launch/spawn.
    /// </summary>
    public static LaserBombPhase EvaluatePhase(
        float elapsedSec,
        out float phaseProgress01,
        out float beamIntensity01,
        float armDurationSec = ArmDurationSec,
        float fireDurationSec = FireDurationSec)
    {
        float arm = MathF.Max(0.1f, armDurationSec);
        float fire = MathF.Max(0.1f, fireDurationSec);

        if (elapsedSec < arm)
        {
            phaseProgress01 = Math.Clamp(elapsedSec / arm, 0f, 1f);
            beamIntensity01 = 0f;
            return LaserBombPhase.Arming;
        }

        float fireElapsed = elapsedSec - arm;
        if (fireElapsed < fire)
        {
            phaseProgress01 = Math.Clamp(fireElapsed / fire, 0f, 1f);
            // Snappy 0.08s ramp-up and full-power sustain across the entire 2.0s firing burst
            float rampIn = Math.Clamp(fireElapsed / 0.08f, 0f, 1f);
            beamIntensity01 = 0.25f + 0.75f * rampIn;
            return LaserBombPhase.Firing;
        }

        float coolElapsed = fireElapsed - fire;
        if (coolElapsed < CooldownDurationSec)
        {
            phaseProgress01 = Math.Clamp(coolElapsed / CooldownDurationSec, 0f, 1f);
            beamIntensity01 = Math.Clamp(1.0f - phaseProgress01, 0f, 1f);
            return LaserBombPhase.CoolingDown;
        }

        phaseProgress01 = 1f;
        beamIntensity01 = 0f;
        return LaserBombPhase.Spent;
    }

    /// <summary>
    /// Computes the world-space rotation offsets (yaw, pitch) during firing — completely still (0, 0).
    /// </summary>
    public static (float YawRad, float PitchRad) ComputeFiringRotation(float fireElapsedSec)
    {
        float t = MathF.Max(0f, fireElapsedSec);
        float yaw = t * FiringSpinYawRadPerSec;
        float pitch = MathF.Sin(t * MathF.PI * 2.0f) * FiringPitchWobbleAmpRad;
        return (yaw, pitch);
    }

    /// <summary>
    /// Rotates a local spigot unit direction by yaw (around +Y) and pitch (around +X).
    /// </summary>
    public static Vector3 TransformSpigotDirection(Vector3 localDir, float yawRad, float pitchRad)
    {
        // Pitch around X
        float cp = MathF.Cos(pitchRad);
        float sp = MathF.Sin(pitchRad);
        float py = localDir.Y * cp - localDir.Z * sp;
        float pz = localDir.Y * sp + localDir.Z * cp;
        float px = localDir.X;

        // Yaw around Y
        float cy = MathF.Cos(yawRad);
        float sy = MathF.Sin(yawRad);
        float rx = px * cy + pz * sy;
        float rz = -px * sy + pz * cy;

        return Vector3.Normalize(new Vector3(rx, py, rz));
    }
}
