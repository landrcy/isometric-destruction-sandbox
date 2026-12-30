using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# demolition tuning, 15-charge cap, physical impact-force trigger, and sympathetic
/// chain-detonation rules for Tool 8: Remote C4 (2x stronger than Throwable Dynamite / TNT).
/// Zero Godot dependency so standalone .NET 8 unit tests verify exact C4 physics invariants.
/// </summary>
public static class C4DemolitionMath
{
    public const int MaxPlacedCharges = 15;

    /// <summary>
    /// Exact 2x TNT (Dynamite) blast strength:
    /// - Dynamite: Damage=350, Impulse=310, Radius=2.15m, FireSplash=0.65m
    /// - C4:       Damage=700 (2.0x), Impulse=620 (2.0x), Radius=3.40m, FireSplash=1.30m (2.0x)
    /// Delivers ~1,015 kPa peak blast pressure (breaches Reinforced Concrete + Rebar AND Structural Steel!).
    /// </summary>
    public const float StrengthMultiplierVsDynamite = 2.0f;
    public const float BlastRadiusMeters = 3.40f;
    public const float BlastImpulse = DynamiteThrowMath.BlastImpulse * StrengthMultiplierVsDynamite;           // 620.0f
    public const float StructuralDamage = DynamiteThrowMath.StructuralDamage * StrengthMultiplierVsDynamite;   // 700.0f
    public const float FireSplashRadius = DynamiteThrowMath.FireSplashRadius * StrengthMultiplierVsDynamite;   // 1.30f

    /// <summary>Sympathetic explosion reach multiplier (nearby blast detonates planted C4).</summary>
    public const float SympatheticBlastRangeMultiplier = 1.35f;

    /// <summary>Minimum kinetic impact thresholds to force-detonate a planted C4 charge.</summary>
    public const float MinImpactSpeedMps = 3.2f;
    public const float MinImpactEnergyJoules = 45.0f;
    public const float HeavyCrushMassKg = 250.0f;
    public const float HeavyCrushSpeedMps = 1.15f;
    public const float HostShockDeltaSpeedMps = 4.8f;
    public const float DetachedWallShockSpeedMps = 3.4f;
    public const float ExternalForceTriggerThreshold = 55.0f;

    /// <summary>Returns true when another C4 charge can be placed within the hard 15-charge cap.</summary>
    public static bool CanPlaceAnotherCharge(int activeArmedCount) =>
        activeArmedCount >= 0 && activeArmedCount < MaxPlacedCharges;

    /// <summary>
    /// Evaluates whether physical force / impact striking a C4 charge (or jarring the body it is
    /// attached to) is strong enough to trigger detonation.
    /// </summary>
    public static bool ShouldDetonateFromImpact(
        float impactorMassKg,
        float relativeSpeedMps,
        float hostDeltaSpeedMps = 0f)
    {
        // Sudden shock jolt to the attached host body (e.g. slammed wall slab, dropped barrel, thrown chunk)
        if (hostDeltaSpeedMps >= HostShockDeltaSpeedMps)
            return true;

        float mass = MathF.Max(0f, impactorMassKg);
        float speed = MathF.Max(0f, relativeSpeedMps);

        // Heavy crushing weight (e.g. Metal Anvil or large concrete slab crushing the charge)
        if (mass >= HeavyCrushMassKg && speed >= HeavyCrushSpeedMps)
            return true;

        // General kinetic strike (flying brick/concrete chunk, barrel, God Hand flung debris, projectile)
        if (speed >= MinImpactSpeedMps)
        {
            float kineticEnergy = 0.5f * mass * speed * speed;
            if (kineticEnergy >= MinImpactEnergyJoules)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Computes whether a nearby explosion triggers sympathetic detonation on a C4 charge,
    /// returning a crisp shockwave propagation delay (0.05s–0.14s) for dramatic chain reactions.
    /// </summary>
    public static bool TryComputeSympatheticBlastDelay(
        Vector3 blastOrigin,
        float blastRadius,
        Vector3 chargePos,
        out float delaySec)
    {
        delaySec = 0f;
        float radius = MathF.Max(0.1f, blastRadius);
        float dist = Vector3.Distance(blastOrigin, chargePos);

        // Ignore the charge's own self-emitted blast at exact zero distance
        if (dist < 0.04f)
            return false;

        float reach = radius * SympatheticBlastRangeMultiplier;
        if (dist > reach)
            return false;

        delaySec = Math.Clamp(0.05f + dist * 0.022f, 0.05f, 0.14f);
        return true;
    }

    /// <summary>
    /// Evaluates whether a non-explosive impulse event (e.g. God Hand Telekinetic Shockwave Punch
    /// or heavy anvil shock) delivers enough force to trigger a planted C4 charge.
    /// </summary>
    public static bool ShouldDetonateFromForceEvent(
        Vector3 forceOrigin,
        float forceRadius,
        float forceStrength,
        Vector3 chargePos)
    {
        if (forceRadius <= 0.05f || forceStrength <= 0f)
            return false;

        float dist = Vector3.Distance(forceOrigin, chargePos);
        if (dist > forceRadius)
            return false;

        float falloff = Math.Clamp(1.0f - dist / forceRadius, 0.15f, 1.0f);
        return forceStrength * falloff >= ExternalForceTriggerThreshold;
    }
}
