using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# deterministic nuclear detonation physics, thermal vaporization, progressive
/// decay-fade-to-dust timing, shockwave propagation, and realistic mushroom cloud kinematics
/// for Tool [N] Tactical Nuke.
/// </summary>
public static class NukeMath
{
    /// <summary>Warhead drop start altitude above target (m).</summary>
    public const float DropStartAltitudeMeters = 38.0f;

    /// <summary>Warhead terminal descent speed (m/s) — ~0.95s crisp visible streak to ground zero.</summary>
    public const float WarheadDescentSpeedMps = 40.0f;

    /// <summary>Airburst altitude offset above ground zero when Right-Click Airburst mode is enabled (m).</summary>
    public const float AirburstAltitudeMeters = 3.20f;

    /// <summary>Inner thermal vaporization core radius (m): instantly vaporizes voxels into incandescent ash &amp; crater.</summary>
    public const float VaporizeCoreRadiusMeters = 5.40f;

    /// <summary>Mid-zone blast &amp; nuclear decay-to-dust radius (m): shatters buildings and decays/fades chunks into drifting dust!</summary>
    public const float DecayDustRadiusMeters = 14.50f;

    /// <summary>Outer Mach-stem shockwave &amp; thermal scorch radius (m): shatters glass, chars/ignites wood, knocks walls outward.</summary>
    public const float ShockwaveMaxRadiusMeters = 26.50f;

    /// <summary>Horizontal supersonic blast-wind radius (m) that shears roofs &amp; top stories cleanly off nearby houses!</summary>
    public const float RoofBlowOffRadiusMeters = 28.00f;

    /// <summary>Minimum world altitude (m) targeted by horizontal roof/top-story aerodynamic lift shear.</summary>
    public const float RoofShearMinAltitudeMeters = 2.15f;

    /// <summary>Duration of the expanding supersonic Mach-stem shockwave sweep across the arena (seconds).</summary>
    public const float ShockwaveSweepDurationSec = 1.55f;

    /// <summary>Duration of progressive static-edge thermal erosion into drifting ash/dust (seconds).</summary>
    public const float ThermalErosionDurationSec = 3.40f;

    /// <summary>Total mushroom cloud evolution &amp; linger lifetime before slow high-altitude dissipation (seconds).</summary>
    public const float CloudLifetimeSec = 17.50f;

    /// <summary>Peak shockwave push velocity for chunks caught near the inner blast rim (m/s).</summary>
    public const float PeakShockwavePushSpeedMps = 19.5f;

    /// <summary>
    /// Evaluates the expanding supersonic shockwave radius (m) at elapsed detonation time <paramref name="ageSec"/>.
    /// Fast initial Mach-stem expansion that smoothly decelerates toward <see cref="ShockwaveMaxRadiusMeters"/>.
    /// </summary>
    public static float EvaluateShockwaveRadius(float ageSec)
    {
        if (ageSec <= 0f) return VaporizeCoreRadiusMeters * 0.45f;
        float u = Math.Clamp(ageSec / ShockwaveSweepDurationSec, 0f, 1f);
        float ease = 1.0f - MathF.Pow(1.0f - u, 2.35f);
        return VaporizeCoreRadiusMeters * 0.45f + (ShockwaveMaxRadiusMeters - VaporizeCoreRadiusMeters * 0.45f) * ease;
    }

    /// <summary>
    /// Evaluates the rising mushroom cap center altitude (m) above ground zero:
    /// buoyant fireball lifts rapidly from 1.6m -> 16.5m and drifts higher as the stem stretches.
    /// </summary>
    public static float EvaluateCapAltitude(float ageSec)
    {
        if (ageSec <= 0f) return 1.5f;
        float rise = 1.0f - MathF.Exp(-ageSec * 0.52f);
        return 1.5f + 13.8f * rise + ageSec * 0.28f;
    }

    /// <summary>
    /// Evaluates the toroidal mushroom cap outer radius (m) as it blooms from compact fireball (2.1m)
    /// into a massive overhanging cauliflower anvil (~10.4m).
    /// </summary>
    public static float EvaluateCapRadius(float ageSec)
    {
        if (ageSec <= 0f) return 1.8f;
        float bloom = 1.0f - MathF.Exp(-ageSec * 0.68f);
        return 1.8f + 7.8f * bloom + MathF.Min(ageSec, 10.0f) * 0.14f;
    }

    /// <summary>
    /// Evaluates the central stem column radius (m) as ground dust and fire get sucked up into the cap.
    /// </summary>
    public static float EvaluateStemRadius(float ageSec)
    {
        if (ageSec <= 0f) return 1.3f;
        float u = Math.Clamp(ageSec / 4.0f, 0f, 1f);
        return 1.3f + 1.55f * (1.0f - MathF.Pow(1.0f - u, 2.0f));
    }

    /// <summary>
    /// Evaluates the expanding ground base-surge dust skirt radius (m) racing outward along the ground.
    /// </summary>
    public static float EvaluateBaseSurgeRadius(float ageSec)
    {
        if (ageSec <= 0f) return 2.2f;
        float u = 1.0f - MathF.Exp(-ageSec * 0.72f);
        return 2.2f + 12.6f * u;
    }

    /// <summary>
    /// Evaluates the nuclear blackbody incandescence [0..1] of the mushroom cap:
    /// blinding white-yellow at t=0..0.9s, roaring magma orange through dark ash cracks at t=1..4.5s,
    /// cooling naturally to glowing deep embers &amp; sunlit volcanic ash smoke by t=7..12s.
    /// </summary>
    public static float EvaluateIncandescence(float ageSec)
    {
        if (ageSec <= 0f) return 1.0f;
        if (ageSec < 0.85f) return 1.0f;
        float coolT = (ageSec - 0.85f) / 6.2f;
        return Math.Clamp(MathF.Exp(-coolT * 1.55f), 0.0f, 1.0f);
    }

    /// <summary>
    /// Computes the progressive decay-fade-to-dust duration (seconds) for a chunk at distance
    /// <paramref name="distMeters"/> from ground zero. Closer debris turns to ash faster (~0.95s);
    /// outer debris tumbles and fades into drifting dust over ~1.8–2.8s.
    /// Returns 0 if outside <see cref="DecayDustRadiusMeters"/>.
    /// </summary>
    public static float ComputeNuclearDecayDurationSec(float distMeters)
    {
        if (distMeters >= DecayDustRadiusMeters)
            return 0f;
        float t = Math.Clamp(distMeters / DecayDustRadiusMeters, 0f, 1f);
        return 0.90f + 1.85f * t;
    }

    /// <summary>
    /// Computes the outward nuclear blast wind velocity (m/s) for chunks &amp; props at <paramref name="bodyPos"/>.
    /// </summary>
    public static Vector3 ComputeNuclearPushVelocity(Vector3 origin, Vector3 bodyPos)
    {
        Vector3 delta = bodyPos - origin;
        float dist = delta.Length();
        if (dist >= ShockwaveMaxRadiusMeters)
            return Vector3.Zero;

        float t = Math.Clamp(1.0f - dist / ShockwaveMaxRadiusMeters, 0f, 1f);
        float falloff = MathF.Pow(t, 0.95f);
        Vector3 dir = dist > 0.05f ? delta / dist : Vector3.UnitY;
        Vector3 launch = Vector3.Normalize(dir + new Vector3(0f, 0.28f, 0f));
        return launch * (PeakShockwavePushSpeedMps * falloff);
    }

    /// <summary>
    /// Computes the strong horizontal + aerodynamic upward-lift blow-off velocity (m/s) that
    /// rips roofs and upper stories off nearby houses and sends them tumbling away from Ground Zero!
    /// </summary>
    public static Vector3 ComputeRoofBlowOffVelocity(Vector3 origin, Vector3 roofClusterPos)
    {
        Vector3 horiz = new(roofClusterPos.X - origin.X, 0f, roofClusterPos.Z - origin.Z);
        float dist = horiz.Length();
        if (dist >= RoofBlowOffRadiusMeters)
            return Vector3.Zero;

        float t = Math.Clamp(1.0f - dist / RoofBlowOffRadiusMeters, 0f, 1f);
        // Strong sustained horizontal Mach-stem gust even at 12..22m so nearby roofs truly lift and fly off!
        float speed = 11.5f + 11.5f * MathF.Pow(t, 0.65f);
        Vector3 outDir = dist > 0.1f ? horiz / dist : Vector3.UnitX;
        Vector3 liftDir = Vector3.Normalize(outDir + new Vector3(0f, 0.36f, 0f));
        return liftDir * speed;
    }
}
