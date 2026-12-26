using System;
using DestructionSandbox.Data;

namespace DestructionSandbox.Core;

/// <summary>
/// Pure-C# 33.3ms (30 FPS floor) rolling frame-time governor and graphical/simulation
/// tier controller. Tested standalone in .NET unit tests and driven by SandboxServices.
/// </summary>
public sealed class QualityGovernorCore
{
    public const float HardFloorFrameMs = 33.33f;  // 30 FPS minimum floor
    public const float RecoveryFrameMs = 27.50f;   // Hysteresis recovery threshold (~36 FPS)
    public const float OverloadHoldSec = 0.50f;
    public const float RecoveryHoldSec = 1.50f;

    private readonly float[] _frameWindowMs = new float[12];
    private int _cursor;
    private int _count;
    private float _overloadTimer;
    private float _recoveryTimer;

    public QualityTier ActiveTier { get; private set; } = QualityTier.High;
    public bool IsThrottling { get; private set; }
    public float RollingAvgFrameMs { get; private set; } = 16.67f;
    public float RollingFps => RollingAvgFrameMs > 0.01f ? 1000f / RollingAvgFrameMs : 60f;
    public bool AutoGovernorEnabled { get; set; } = true;

    public event Action<bool>? ThrottlingChanged;

    public void SetTier(QualityTier tier)
    {
        ActiveTier = tier;
        _overloadTimer = 0f;
        _recoveryTimer = 0f;
        if (IsThrottling)
        {
            IsThrottling = false;
            ThrottlingChanged?.Invoke(false);
        }
    }

    public bool RecordFrame(float deltaSec)
    {
        float ms = Math.Clamp(deltaSec * 1000f, 1.0f, 250.0f);
        _frameWindowMs[_cursor] = ms;
        _cursor = (_cursor + 1) % _frameWindowMs.Length;
        if (_count < _frameWindowMs.Length) _count++;

        float sum = 0f;
        for (int i = 0; i < _count; i++) sum += _frameWindowMs[i];
        RollingAvgFrameMs = sum / Math.Max(1, _count);

        if (!AutoGovernorEnabled)
        {
            if (IsThrottling)
            {
                IsThrottling = false;
                ThrottlingChanged?.Invoke(false);
                return true;
            }
            return false;
        }

        if (!IsThrottling)
        {
            if (RollingAvgFrameMs > HardFloorFrameMs)
            {
                _overloadTimer += deltaSec;
                if (_overloadTimer >= OverloadHoldSec)
                {
                    IsThrottling = true;
                    _overloadTimer = 0f;
                    _recoveryTimer = 0f;
                    ThrottlingChanged?.Invoke(true);
                    return true;
                }
            }
            else
            {
                _overloadTimer = MathF.Max(0f, _overloadTimer - deltaSec * 2f);
            }
        }
        else
        {
            if (RollingAvgFrameMs < RecoveryFrameMs)
            {
                _recoveryTimer += deltaSec;
                if (_recoveryTimer >= RecoveryHoldSec)
                {
                    IsThrottling = false;
                    _recoveryTimer = 0f;
                    ThrottlingChanged?.Invoke(false);
                    return true;
                }
            }
            else
            {
                _recoveryTimer = 0f;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns effective runtime budgets after applying optional emergency 33ms throttling.
    /// </summary>
    public static QualityPreset ComputeEffectiveBudget(QualityPreset basePreset, bool throttling)
    {
        if (!throttling) return basePreset;

        return new QualityPreset
        {
            Tier = basePreset.Tier,
            MaxWaterParticles = (int)(basePreset.MaxWaterParticles * 0.72f),
            WaterSolverIterations = Math.Max(2, basePreset.WaterSolverIterations - 1),
            WaterBlurPasses = Math.Max(1, basePreset.WaterBlurPasses - 1),
            WaterRefraction = basePreset.WaterRefraction,
            WaterFoam = false,
            WaterCaustics = false,
            MaxActiveShards = (int)(basePreset.MaxActiveShards * 0.65f),
            MaxStaticRubble = (int)(basePreset.MaxStaticRubble * 0.75f),
            MaxFireSmokeParticles = (int)(basePreset.MaxFireSmokeParticles * 0.50f),
            MaxDynamicFireLights = Math.Max(0, basePreset.MaxDynamicFireLights / 2),
            ShadowCastingFireLights = 0,
            ShadowMapSize = basePreset.ShadowMapSize,
            ShadowCascades = Math.Max(2, basePreset.ShadowCascades - 1),
            EnableSsao = basePreset.EnableSsao,
            EnableSsil = false,
            EnableTaa = basePreset.EnableTaa,
            EnableGlow = basePreset.EnableGlow
        };
    }
}
