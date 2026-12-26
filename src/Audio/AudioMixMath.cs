using System;

namespace DestructionSandbox.Audio;

/// <summary>
/// Pure-C# velocity mapping, slow-mo pitch curve, per-material cooldown,
/// and 10-voice priority stealing math for DynamicAudioEngine.
/// Separated from Godot Nodes so math & voice-stealing invariants remain deterministic
/// and testable independently of runtime audio drivers.
/// </summary>
public static class AudioMixMath
{
    public const int MaxImpactVoices = 10;
    public const ulong MaterialCooldownMs = 45;

    public const float MinImpactEnergyFloor = 0.12f;
    public const float MinImpactDb = -24.0f;
    public const float MaxImpactDb = 2.0f;

    public const float MinRandomPitch = 0.84f;
    public const float MaxRandomPitch = 1.18f;

    public const float ReferencePeakEnergy = 350.0f;

    private static readonly float LogDenom = MathF.Log10(1.0f + ReferencePeakEnergy * 0.25f);

    /// <summary>
    /// Normalizes a raw material/audio bank ID to one of the 5 synthesized banks.
    /// </summary>
    public static string NormalizeBankId(string? rawBankId, bool isShatter)
    {
        if (string.IsNullOrWhiteSpace(rawBankId))
            return isShatter ? "glass" : "concrete";

        string key = rawBankId.Trim().ToLowerInvariant();
        return key switch
        {
            "wood" or "timber" or "plank" => "wood",
            "brick" or "masonry" or "clay" => "brick",
            "concrete" or "stone" or "slab" or "rubble" => "concrete",
            "steel" or "metal" or "iron" => "steel",
            "glass" or "window" or "pane" => "glass",
            _ => key.Contains("glass", StringComparison.Ordinal) ? "glass"
               : key.Contains("wood", StringComparison.Ordinal) ? "wood"
               : key.Contains("brick", StringComparison.Ordinal) ? "brick"
               : key.Contains("steel", StringComparison.Ordinal) || key.Contains("metal", StringComparison.Ordinal) ? "steel"
               : "concrete"
        };
    }

    /// <summary>
    /// Compresses physical ImpulseEnergy logarithmically into [0, 1].
    /// </summary>
    public static float NormalizeEnergy(float impulseEnergy, bool isShatter)
    {
        float clamped = MathF.Max(0.0f, impulseEnergy);
        float t = Math.Clamp(MathF.Log10(1.0f + clamped * 0.25f) / LogDenom, 0.0f, 1.0f);
        if (isShatter)
        {
            t = Math.Clamp(MathF.Max(t + 0.14f, 0.30f), 0.0f, 1.0f);
        }
        return t;
    }

    /// <summary>
    /// Smoothly maps physical ImpulseEnergy to volume in dB within [-24 dB, +2 dB].
    /// </summary>
    public static float MapEnergyToVolumeDb(float impulseEnergy, bool isShatter)
    {
        float t = NormalizeEnergy(impulseEnergy, isShatter);
        return MinImpactDb + (MaxImpactDb - MinImpactDb) * t;
    }

    /// <summary>
    /// Computes randomized base pitch strictly inside [0.84, 1.18],
    /// slightly deeper for massive impacts and crisper for light/shatter hits.
    /// </summary>
    public static float ComputeImpactBasePitch(float impulseEnergy, bool isShatter, double unitRandom01)
    {
        float t = NormalizeEnergy(impulseEnergy, isShatter);
        float center = 1.05f - 0.12f * t + (isShatter ? 0.04f : 0.0f);
        float jitter = ((float)Math.Clamp(unitRandom01, 0.0, 1.0) * 2.0f - 1.0f) * 0.14f;
        return Math.Clamp(center + jitter, MinRandomPitch, MaxRandomPitch);
    }

    /// <summary>
    /// Natural perceptual pitch multiplier for Engine.TimeScale:
    /// 1.0x -> 1.00, 0.25x Slow-Mo -> 0.50 (one octave down), micro-hitstop clamped cleanly.
    /// </summary>
    public static float ComputeTimeScalePitchFactor(float timeScale)
    {
        float ts = Math.Clamp(timeScale, 0.04f, 2.0f);
        return Math.Clamp(MathF.Pow(ts, 0.50f), 0.32f, 1.40f);
    }

    /// <summary>
    /// Gentle bus headroom compensation when 4..10 impact voices fire simultaneously
    /// during massive multi-piece collapses so the mix stays thunderous without clipping.
    /// </summary>
    public static float ComputePolyphonyDuckDb(int activeImpactVoices)
    {
        int excess = Math.Max(0, activeImpactVoices - 3);
        return Math.Clamp(-0.75f * excess, -5.5f, 0.0f);
    }

    /// <summary>
    /// Returns true if a material bank is currently within its 45ms per-material cooldown window.
    /// </summary>
    public static bool IsWithinCooldown(ulong nowMsec, ulong lastPlayedMsec, ulong cooldownMs = MaterialCooldownMs)
    {
        if (lastPlayedMsec == 0 || nowMsec < lastPlayedMsec)
            return false;
        return (nowMsec - lastPlayedMsec) < cooldownMs;
    }

    /// <summary>
    /// Priority score for voice stealing: prefers preserving recent high-energy impacts
    /// while rapidly aging out decaying rubble tails.
    /// </summary>
    public static float ComputeVoicePriority(float energy, bool isShatter, ulong ageMsec)
    {
        float baseScore = MathF.Max(0.5f, energy) * (isShatter ? 1.35f : 1.0f);
        float ageSec = ageMsec * 0.001f;
        return baseScore * MathF.Exp(-ageSec * 2.6f);
    }

    /// <summary>
    /// Picks a variant index in [0, variantCount) avoiding immediate back-to-back repeats.
    /// </summary>
    public static int PickNonRepeatingVariant(int variantCount, int lastIndex, Random rng)
    {
        if (variantCount <= 1) return 0;
        int idx = rng.Next(variantCount);
        if (idx == lastIndex)
            idx = (idx + 1 + rng.Next(variantCount - 1)) % variantCount;
        return idx;
    }

    /// <summary>
    /// Exponential frame-rate-independent smoothing helper.
    /// </summary>
    public static float SmoothApproach(float current, float target, float ratePerSec, float dt)
    {
        float alpha = 1.0f - MathF.Exp(-MathF.Max(0.0f, ratePerSec) * MathF.Max(0.0f, dt));
        return current + (target - current) * alpha;
    }
}
