using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Audio;

/// <summary>
/// Custom Engine #5: Dynamic Velocity-Mapped Foley Audio Engine.
/// - Pre-loads all 27 procedural 16-bit 44.1 kHz mono WAV banks with safe fallbacks
///   for unimported assets and headless/dummy audio drivers.
/// - Pooled AudioStreamPlayer3D voice-stealing mixer hard-capped at 10 simultaneous impact
///   streams with a 45ms per-material cooldown so 200-piece collapses stay thunderous & clip-free.
/// - Maps ImpulseEnergy smoothly to [-24 dB, +2 dB] and randomized pitch [0.84, 1.18],
///   dynamically warped by Engine.TimeScale during 0.25x Slow-Mo and micro-hitstop.
/// - Drives continuous seamless loops for fire roar, water rush, steam hiss, God-Hand
///   structural tension creak (3D), and hypnotic reverse rewind sweep.
/// </summary>
public partial class DynamicAudioEngine : Node3D, IAudioEngine
{
    private const string AudioDir = "res://assets/audio";

    private const int BlastPoolSize = 3;
    private const int Utility3DPoolSize = 4;
    private const int Ui2DPoolSize = 3;

    // Orthographic isometric camera sits ~180m from the focus point; tune 3D attenuation
    // so sounds at the arena center play near unity gain while preserving stereo panning.
    private const float IsoUnitSize = 175.0f;
    private const float IsoMaxDistance = 440.0f;

    private const float SilentDb = -60.0f;
    private const float LoopStartThreshold = 0.015f;
    private const float LoopStopThreshold = 0.008f;

    private sealed class ImpactVoiceSlot
    {
        public required AudioStreamPlayer3D Player;
        public ulong StartTimeMsec;
        public float Energy;
        public bool IsShatter;
        public float BasePitch = 1.0f;
        public float BaseVolumeDb = -12.0f;
        public string MaterialKey = "concrete";
        public bool InUse;
    }

    private sealed class PitchedVoiceSlot
    {
        public required AudioStreamPlayer3D Player;
        public float BasePitch = 1.0f;
        public ulong StartTimeMsec;
    }

    private readonly Random _rng = new(unchecked((int)DateTime.UtcNow.Ticks));

    private readonly Dictionary<string, AudioStream[]> _impactBanks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ulong> _lastMaterialPlayMsec = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _lastBankVariant = new(StringComparer.OrdinalIgnoreCase);

    private AudioStream[] _blastStreams = Array.Empty<AudioStream>();
    private int _lastBlastVariant = -1;

    private AudioStream? _c4BeepStream;
    private AudioStream? _buildSnapStream;
    private AudioStream? _buildOverloadStream;
    private AudioStream? _uiClickStream;
    private AudioStream? _fuelSkitterStream;

    private AudioStream? _creakLoopStream;
    private AudioStream? _fireRoarLoopStream;
    private AudioStream? _waterHoseLoopStream;
    private AudioStream? _steamHissLoopStream;
    private AudioStream? _rewindSweepLoopStream;

    // Procedural in-memory 16-bit 44.1 kHz SFX banks for Contraptions, Sculpting, Freeze Time & Impact Juice
    private AudioStreamWav? _weldArcStream;
    private AudioStreamWav? _springTwangStream;
    private AudioStreamWav? _pistonActuateStream;
    private AudioStreamWav? _balloonPopStream;
    private AudioStreamWav? _sculptAddStream;
    private AudioStreamWav? _sculptCarveStream;
    private AudioStreamWav? _sculptPaintStream;
    private AudioStreamWav? _freezeOnStream;
    private AudioStreamWav? _freezeOffStream;
    private AudioStreamWav? _glassCascadeSparkleStream;
    private AudioStreamWav? _thrusterRoarLoopStream;
    private AudioStreamWav? _motorWhirLoopStream;

    private readonly ImpactVoiceSlot[] _impactPool = new ImpactVoiceSlot[AudioMixMath.MaxImpactVoices];
    private readonly PitchedVoiceSlot[] _blastPool = new PitchedVoiceSlot[BlastPoolSize];
    private readonly PitchedVoiceSlot[] _utility3DPool = new PitchedVoiceSlot[Utility3DPoolSize];
    private readonly AudioStreamPlayer[] _ui2DPool = new AudioStreamPlayer[Ui2DPoolSize];
    private int _ui2DCursor;

    private AudioStreamPlayer? _fireLoopPlayer;
    private AudioStreamPlayer? _waterLoopPlayer;
    private AudioStreamPlayer? _steamLoopPlayer;
    private AudioStreamPlayer? _rewindLoopPlayer;
    private AudioStreamPlayer? _thrusterLoopPlayer;
    private AudioStreamPlayer? _motorLoopPlayer;
    private AudioStreamPlayer3D? _creakLoopPlayer;

    private bool _audioUnavailable;

    // Continuous mix envelopes & smoothed parameters
    private float _smoothedTimePitch = 1.0f;
    private float _targetTimeScale = 1.0f;

    private float _fireTarget;
    private float _fireEnv;

    private float _waterTarget;
    private float _waterEnv;

    private float _latchedSteamActivity;
    private float _steamEnv;

    private bool _isRewinding;
    private float _rewindEnv;

    private float _godHandTargetTension;
    private float _creakEnv;
    private float _godHandHoldRemaining;
    private Vector3 _godHandWorldPos;

    private float _thrusterTarget;
    private float _thrusterEnv;
    private float _motorTarget;
    private float _motorEnv;

    public int ActiveImpactVoiceCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _impactPool.Length; i++)
            {
                var slot = _impactPool[i];
                if (slot != null && slot.Player != null && slot.Player.Playing)
                    count++;
            }
            return count;
        }
    }

    public override void _Ready()
    {
        Name = "DynamicAudioEngine";
        ProcessMode = ProcessModeEnum.Always;

        string driver = AudioServer.GetDriverName();
        _audioUnavailable = string.IsNullOrEmpty(driver) ||
                            string.Equals(driver, "Dummy", StringComparison.OrdinalIgnoreCase);

        EnsureMasterLimiter();
        PreloadAllBanks();
        SynthesizeProceduralContraptionBanks();
        BuildVoicePools();
        BuildContinuousPlayers();

        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.Audio = this;
        }
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance != null && ReferenceEquals(SandboxServices.Instance.Audio, this))
        {
            SandboxServices.Instance.Audio = null;
        }
    }

    public override void _Process(double delta)
    {
        float rawDt = (float)delta;
        float engineScale = (float)Engine.TimeScale;
        float unscaledDt = engineScale > 0.01f ? rawDt / engineScale : rawDt;
        unscaledDt = Math.Clamp(unscaledDt, 0.001f, 0.1f);

        // Track Engine.TimeScale continuously even if UpdateContinuousMix isn't called yet
        float effectiveScale = Math.Clamp(engineScale > 0.01f ? engineScale : _targetTimeScale, 0.04f, 2.0f);
        float targetTimePitch = AudioMixMath.ComputeTimeScalePitchFactor(effectiveScale);
        _smoothedTimePitch = AudioMixMath.SmoothApproach(_smoothedTimePitch, targetTimePitch, 14.0f, unscaledDt);

        // Update active 3D voices for live slow-mo pitch warping & finish bookkeeping
        UpdateActiveVoicePitches();

        // Decay momentary steam peak and God-Hand tension watchdog
        if (_latchedSteamActivity > 0.0f)
        {
            _latchedSteamActivity = MathF.Max(0.0f, _latchedSteamActivity - unscaledDt * 2.8f);
        }

        if (_godHandHoldRemaining > 0.0f)
        {
            _godHandHoldRemaining -= unscaledDt;
            if (_godHandHoldRemaining <= 0.0f)
            {
                _godHandHoldRemaining = 0.0f;
                _godHandTargetTension = 0.0f;
            }
        }

        // Smoothly drive continuous ambience/action loops
        _rewindEnv = AudioMixMath.SmoothApproach(_rewindEnv, _isRewinding ? 1.0f : 0.0f, _isRewinding ? 9.5f : 7.5f, unscaledDt);
        _fireEnv = AudioMixMath.SmoothApproach(_fireEnv, _fireTarget, _fireTarget > _fireEnv ? 4.5f : 2.8f, unscaledDt);
        _waterEnv = AudioMixMath.SmoothApproach(_waterEnv, _waterTarget, _waterTarget > _waterEnv ? 7.0f : 4.2f, unscaledDt);
        _steamEnv = AudioMixMath.SmoothApproach(_steamEnv, Math.Clamp(_latchedSteamActivity, 0.0f, 1.0f), 6.0f, unscaledDt);
        _creakEnv = AudioMixMath.SmoothApproach(_creakEnv, _godHandTargetTension, _godHandTargetTension > _creakEnv ? 10.0f : 8.0f, unscaledDt);

        bool isPaused = SandboxServices.Instance?.IsPaused ?? false;
        float thrusterDesired = isPaused ? 0.0f : _thrusterTarget;
        float motorDesired = isPaused ? 0.0f : _motorTarget;
        _thrusterEnv = AudioMixMath.SmoothApproach(_thrusterEnv, thrusterDesired, thrusterDesired > _thrusterEnv ? 9.0f : 6.0f, unscaledDt);
        _motorEnv = AudioMixMath.SmoothApproach(_motorEnv, motorDesired, motorDesired > _motorEnv ? 8.5f : 5.5f, unscaledDt);

        float rewindDuckDb = -6.5f * _rewindEnv;
        float pauseDuckDb = isPaused ? -28.0f : 0.0f;

        ApplyLoop2D(
            _fireLoopPlayer,
            _fireRoarLoopStream,
            isPaused ? 0.0f : _fireEnv,
            Mathf.Lerp(-34.0f, -4.0f, _fireEnv) + rewindDuckDb + pauseDuckDb,
            Mathf.Lerp(1.06f, 0.88f, _fireEnv) * _smoothedTimePitch
        );

        ApplyLoop2D(
            _waterLoopPlayer,
            _waterHoseLoopStream,
            isPaused ? 0.0f : _waterEnv,
            Mathf.Lerp(-34.0f, -5.0f, _waterEnv) + rewindDuckDb + pauseDuckDb,
            Mathf.Lerp(0.92f, 1.15f, _waterEnv) * _smoothedTimePitch
        );

        ApplyLoop2D(
            _steamLoopPlayer,
            _steamHissLoopStream,
            isPaused ? 0.0f : _steamEnv,
            Mathf.Lerp(-32.0f, -4.5f, _steamEnv) + rewindDuckDb + pauseDuckDb,
            Mathf.Lerp(0.94f, 1.16f, _steamEnv) * _smoothedTimePitch
        );

        ApplyLoop2D(
            _rewindLoopPlayer,
            _rewindSweepLoopStream,
            _rewindEnv,
            Mathf.Lerp(-36.0f, -4.5f, _rewindEnv),
            Mathf.Lerp(0.92f, 1.12f, _rewindEnv)
        );

        ApplyLoop2D(
            _thrusterLoopPlayer,
            _thrusterRoarLoopStream,
            _thrusterEnv,
            Mathf.Lerp(-32.0f, -3.5f, _thrusterEnv) + rewindDuckDb,
            Mathf.Lerp(0.92f, 1.14f, _thrusterEnv) * _smoothedTimePitch
        );

        ApplyLoop2D(
            _motorLoopPlayer,
            _motorWhirLoopStream,
            _motorEnv,
            Mathf.Lerp(-34.0f, -7.5f, _motorEnv) + rewindDuckDb,
            Mathf.Lerp(0.88f, 1.18f, _motorEnv) * _smoothedTimePitch
        );

        ApplyLoop3D(
            _creakLoopPlayer,
            _creakLoopStream,
            isPaused ? 0.0f : _creakEnv,
            _godHandWorldPos,
            Mathf.Lerp(-30.0f, 1.0f, _creakEnv) + rewindDuckDb,
            Mathf.Lerp(0.72f, 1.48f, _creakEnv) * _smoothedTimePitch
        );
    }

    // -------------------------------------------------------------------------
    // IAudioEngine Implementation
    // -------------------------------------------------------------------------

    public void PlayImpact(ImpactAudioEvent evt)
    {
        if (!IsInsideTree()) return;
        if (!evt.IsShatter && evt.ImpulseEnergy < AudioMixMath.MinImpactEnergyFloor)
            return;

        string bankKey = AudioMixMath.NormalizeBankId(evt.AudioBankId, evt.IsShatter);
        ulong nowMsec = Time.GetTicksMsec();

        // Enforce 45ms per-material cooldown so 200-piece collapses never clip or buzz
        if (_lastMaterialPlayMsec.TryGetValue(bankKey, out ulong lastMsec) &&
            AudioMixMath.IsWithinCooldown(nowMsec, lastMsec, AudioMixMath.MaterialCooldownMs))
        {
            return;
        }

        AudioStream? stream = PickImpactStream(bankKey);
        if (stream == null) return;

        // Acquire free voice or steal lowest-priority voice within the hard 10-voice cap
        ImpactVoiceSlot? slot = AcquireImpactVoiceSlot(nowMsec, evt.ImpulseEnergy, evt.IsShatter, out int activeCount);
        if (slot == null) return;

        _lastMaterialPlayMsec[bankKey] = nowMsec;

        float baseVolumeDb = AudioMixMath.MapEnergyToVolumeDb(evt.ImpulseEnergy, evt.IsShatter);
        float polyDuckDb = AudioMixMath.ComputePolyphonyDuckDb(activeCount + 1);
        float finalDb = Math.Clamp(baseVolumeDb + polyDuckDb, AudioMixMath.MinImpactDb - 4.0f, AudioMixMath.MaxImpactDb);

        float basePitch = AudioMixMath.ComputeImpactBasePitch(evt.ImpulseEnergy, evt.IsShatter, _rng.NextDouble());
        float finalPitch = Math.Clamp(basePitch * _smoothedTimePitch, 0.25f, 2.2f);

        var pos = new Vector3(evt.WorldPos.X, evt.WorldPos.Y, evt.WorldPos.Z);

        slot.StartTimeMsec = nowMsec;
        slot.Energy = evt.ImpulseEnergy;
        slot.IsShatter = evt.IsShatter;
        slot.BasePitch = basePitch;
        slot.BaseVolumeDb = baseVolumeDb;
        slot.MaterialKey = bankKey;
        slot.InUse = true;

        var player = slot.Player;
        if (player.Playing) player.Stop();
        player.GlobalPosition = pos;
        player.Stream = stream;
        player.VolumeDb = finalDb;
        player.PitchScale = finalPitch;
        SafePlay3D(player);

        // Impact Juice Upgrade: crystalline glass cascade tinkle overlay + tactile micro-camera trauma on massive collapses
        if (bankKey == "glass" && _glassCascadeSparkleStream != null && (evt.IsShatter || evt.ImpulseEnergy >= 24.0f))
        {
            PlayUtility3D(_glassCascadeSparkleStream, pos, Math.Clamp(finalDb - 4.5f, -24.0f, -2.0f), 0.92f + (float)_rng.NextDouble() * 0.28f);
        }
        else if (evt.ImpulseEnergy >= 72.0f)
        {
            float trauma = Math.Clamp((evt.ImpulseEnergy - 65.0f) / 380.0f, 0.015f, 0.14f);
            SandboxServices.Instance?.Camera?.AddTrauma(trauma);
        }
    }

    public void PlayBlast(Vector3 worldPos, float radius)
    {
        if (!IsInsideTree() || _blastStreams.Length == 0) return;

        int variant = AudioMixMath.PickNonRepeatingVariant(_blastStreams.Length, _lastBlastVariant, _rng);
        _lastBlastVariant = variant;
        AudioStream stream = _blastStreams[variant];
        if (stream == null) return;

        PitchedVoiceSlot? slot = AcquirePitchedSlot(_blastPool);
        if (slot == null) return;

        float radiusNorm = Math.Clamp((radius - 2.5f) / 10.0f, 0.0f, 1.0f);
        float volumeDb = Mathf.Lerp(-5.0f, 3.0f, radiusNorm);
        // Larger blasts sound heavier & deeper
        float basePitch = Mathf.Lerp(1.12f, 0.84f, radiusNorm) + (float)(_rng.NextDouble() * 0.08 - 0.04);
        basePitch = Math.Clamp(basePitch, 0.78f, 1.18f);

        slot.BasePitch = basePitch;
        slot.StartTimeMsec = Time.GetTicksMsec();

        var player = slot.Player;
        if (player.Playing) player.Stop();
        player.GlobalPosition = worldPos;
        player.Stream = stream;
        player.VolumeDb = volumeDb;
        player.PitchScale = Math.Clamp(basePitch * _smoothedTimePitch, 0.28f, 2.0f);
        SafePlay3D(player);
    }

    public void PlayUiClick(float pitch = 1.0f)
    {
        if (!IsInsideTree() || _uiClickStream == null) return;

        float clampedPitch = Math.Clamp(pitch, 0.5f, 2.0f);
        PlayOn2DPool(_uiClickStream, -8.5f, clampedPitch);
    }

    public void PlayBuildSnap(bool overloaded)
    {
        if (!IsInsideTree()) return;

        AudioStream? stream = overloaded ? _buildOverloadStream : _buildSnapStream;
        if (stream == null) return;

        float jitter = (float)(_rng.NextDouble() * 0.08 - 0.04);
        float pitch = overloaded ? (0.98f + jitter) : (1.0f + jitter);
        float volumeDb = overloaded ? -2.5f : -5.0f;
        PlayOn2DPool(stream, volumeDb, Math.Clamp(pitch, 0.85f, 1.15f));
    }

    public void PlayC4Beep(Vector3 worldPos)
    {
        if (!IsInsideTree() || _c4BeepStream == null) return;

        PitchedVoiceSlot? slot = AcquirePitchedSlot(_utility3DPool);
        if (slot == null) return;

        float basePitch = 1.0f + (float)(_rng.NextDouble() * 0.04 - 0.02);
        slot.BasePitch = basePitch;
        slot.StartTimeMsec = Time.GetTicksMsec();

        var player = slot.Player;
        if (player.Playing) player.Stop();
        player.GlobalPosition = worldPos;
        player.Stream = _c4BeepStream;
        player.VolumeDb = -4.0f;
        player.PitchScale = Math.Clamp(basePitch * Math.Max(0.65f, _smoothedTimePitch), 0.5f, 1.5f);
        SafePlay3D(player);
    }

    public void PlayFuelSkitter(Vector3 worldPos)
    {
        if (!IsInsideTree() || _fuelSkitterStream == null) return;

        PitchedVoiceSlot? slot = AcquirePitchedSlot(_utility3DPool);
        if (slot == null) return;

        float basePitch = 0.94f + (float)(_rng.NextDouble() * 0.14);
        slot.BasePitch = basePitch;
        slot.StartTimeMsec = Time.GetTicksMsec();

        var player = slot.Player;
        if (player.Playing) player.Stop();
        player.GlobalPosition = worldPos;
        player.Stream = _fuelSkitterStream;
        player.VolumeDb = -2.0f;
        player.PitchScale = Math.Clamp(basePitch * _smoothedTimePitch, 0.32f, 1.8f);
        SafePlay3D(player);
    }

    public void SetGodHandTension(float normalizedTension, Vector3 worldPos)
    {
        float clamped = Math.Clamp(normalizedTension, 0.0f, 1.0f);
        _godHandTargetTension = clamped;
        _godHandWorldPos = worldPos;
        _godHandHoldRemaining = clamped > 0.01f ? 0.18f : 0.0f;
    }

    public void UpdateContinuousMix(
        int burningNodes,
        int activeWaterParticles,
        float steamActivity,
        bool isRewinding,
        float timeScale)
    {
        _targetTimeScale = Math.Clamp(timeScale, 0.04f, 2.0f);
        _isRewinding = isRewinding;

        if (burningNodes <= 0)
        {
            _fireTarget = 0.0f;
        }
        else
        {
            float norm = MathF.Log10(1.0f + burningNodes * 0.7f) / MathF.Log10(1.0f + 24.0f * 0.7f);
            _fireTarget = Math.Clamp(norm, 0.18f, 1.0f);
        }

        if (activeWaterParticles <= 0)
        {
            _waterTarget = 0.0f;
        }
        else
        {
            float norm = MathF.Log10(1.0f + activeWaterParticles * 0.015f) / MathF.Log10(1.0f + 16000.0f * 0.015f);
            _waterTarget = Math.Clamp(norm, 0.14f, 1.0f);
        }

        if (steamActivity > 0.001f)
        {
            _latchedSteamActivity = MathF.Max(_latchedSteamActivity, Math.Clamp(steamActivity, 0.0f, 1.25f));
        }
    }

    public void PlayWeldArc(Vector3 worldPos)
    {
        if (!IsInsideTree() || _weldArcStream == null) return;
        float pitch = 0.92f + (float)_rng.NextDouble() * 0.22f;
        PlayUtility3D(_weldArcStream, worldPos, -2.5f, pitch);
    }

    public void PlaySpringTwang(Vector3 worldPos, float tensionRatio = 1.0f)
    {
        if (!IsInsideTree() || _springTwangStream == null) return;
        float clamped = Math.Clamp(tensionRatio, 0.3f, 2.0f);
        float pitch = Mathf.Lerp(0.78f, 1.38f, (clamped - 0.3f) / 1.7f) + (float)(_rng.NextDouble() * 0.08 - 0.04);
        PlayUtility3D(_springTwangStream, worldPos, -3.0f, pitch);
    }

    public void PlayPistonActuate(Vector3 worldPos, bool extending)
    {
        if (!IsInsideTree() || _pistonActuateStream == null) return;
        float pitch = (extending ? 1.08f : 0.86f) + (float)(_rng.NextDouble() * 0.08 - 0.04);
        PlayUtility3D(_pistonActuateStream, worldPos, -2.0f, pitch);
    }

    public void PlayBalloonPop(Vector3 worldPos)
    {
        if (!IsInsideTree() || _balloonPopStream == null) return;
        float pitch = 0.92f + (float)_rng.NextDouble() * 0.24f;
        PlayUtility3D(_balloonPopStream, worldPos, -2.5f, pitch);
    }

    public void PlaySculptPulse(Vector3 worldPos, SculptBrushMode mode)
    {
        if (!IsInsideTree()) return;
        AudioStream? stream = mode switch
        {
            SculptBrushMode.Carve => _sculptCarveStream,
            SculptBrushMode.Paint => _sculptPaintStream,
            _ => _sculptAddStream
        };
        if (stream == null) return;
        float pitch = 0.90f + (float)_rng.NextDouble() * 0.24f;
        PlayUtility3D(stream, worldPos, -7.0f, pitch);
    }

    public void PlayFreezeToggle(bool frozen)
    {
        if (!IsInsideTree()) return;
        AudioStream? stream = frozen ? _freezeOnStream : _freezeOffStream;
        if (stream == null) return;
        PlayOn2DPool(stream, -3.5f, 1.0f);
    }

    public void SetContraptionAmbience(float thrusterIntensity01, float motorIntensity01)
    {
        _thrusterTarget = Math.Clamp(thrusterIntensity01, 0.0f, 1.0f);
        _motorTarget = Math.Clamp(motorIntensity01, 0.0f, 1.0f);
    }

    private void PlayUtility3D(AudioStream stream, Vector3 worldPos, float volumeDb, float basePitch)
    {
        PitchedVoiceSlot? slot = AcquirePitchedSlot(_utility3DPool);
        if (slot == null) return;

        float clampedPitch = Math.Clamp(basePitch, 0.45f, 2.0f);
        slot.BasePitch = clampedPitch;
        slot.StartTimeMsec = Time.GetTicksMsec();

        var player = slot.Player;
        if (player.Playing) player.Stop();
        player.GlobalPosition = worldPos;
        player.Stream = stream;
        player.VolumeDb = volumeDb;
        player.PitchScale = Math.Clamp(clampedPitch * _smoothedTimePitch, 0.30f, 2.1f);
        SafePlay3D(player);
    }

    // -------------------------------------------------------------------------
    // Voice Pool & Mixer Helpers
    // -------------------------------------------------------------------------

    private void EnsureMasterLimiter()
    {
        if (_audioUnavailable) return;
        try
        {
            int busIdx = AudioServer.GetBusIndex("Master");
            if (busIdx < 0) return;

            int effectCount = AudioServer.GetBusEffectCount(busIdx);
            for (int i = 0; i < effectCount; i++)
            {
                if (AudioServer.GetBusEffect(busIdx, i) is AudioEffectHardLimiter)
                    return;
            }

            var limiter = new AudioEffectHardLimiter
            {
                CeilingDb = -0.6f,
                PreGainDb = 0.0f,
                Release = 0.08f
            };
            AudioServer.AddBusEffect(busIdx, limiter);
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[DynamicAudioEngine] Skipping Master bus limiter setup: {ex.Message}");
        }
    }

    private void PreloadAllBanks()
    {
        _impactBanks["wood"] = LoadBank("wood_impact", 3);
        _impactBanks["brick"] = LoadBank("brick_impact", 3);
        _impactBanks["concrete"] = LoadBank("concrete_impact", 3);
        _impactBanks["steel"] = LoadBank("steel_impact", 3);
        _impactBanks["glass"] = LoadBank("glass_shatter", 3);

        _blastStreams = LoadBank("blast_heavy", 2);

        _c4BeepStream = LoadAudioStream($"{AudioDir}/c4_beep.wav", loop: false);
        _buildSnapStream = LoadAudioStream($"{AudioDir}/build_snap.wav", loop: false);
        _buildOverloadStream = LoadAudioStream($"{AudioDir}/build_overload.wav", loop: false);
        _uiClickStream = LoadAudioStream($"{AudioDir}/ui_click.wav", loop: false);
        _fuelSkitterStream = LoadAudioStream($"{AudioDir}/fuel_skitter.wav", loop: false);

        _creakLoopStream = LoadAudioStream($"{AudioDir}/creak_loop.wav", loop: true);
        _fireRoarLoopStream = LoadAudioStream($"{AudioDir}/fire_roar_loop.wav", loop: true);
        _waterHoseLoopStream = LoadAudioStream($"{AudioDir}/water_hose_loop.wav", loop: true);
        _steamHissLoopStream = LoadAudioStream($"{AudioDir}/steam_hiss_loop.wav", loop: true);
        _rewindSweepLoopStream = LoadAudioStream($"{AudioDir}/rewind_sweep_loop.wav", loop: true);
    }

    private AudioStream[] LoadBank(string prefix, int count)
    {
        var loaded = new List<AudioStream>(count);
        for (int i = 0; i < count; i++)
        {
            var stream = LoadAudioStream($"{AudioDir}/{prefix}_{i}.wav", loop: false);
            if (stream != null)
            {
                loaded.Add(stream);
            }
        }
        return loaded.ToArray();
    }

    private static AudioStream? LoadAudioStream(string resPath, bool loop)
    {
        try
        {
            AudioStream? stream = null;

            // Prefer imported Godot resource when .import exists (exported builds & editor runs)
            if (Godot.FileAccess.FileExists(resPath + ".import") && ResourceLoader.Exists(resPath))
            {
                stream = ResourceLoader.Load<AudioStream>(resPath);
            }

            // Fallback: load raw WAV directly (works seamlessly in unimported / headless runs)
            if (stream == null && Godot.FileAccess.FileExists(resPath))
            {
                stream = AudioStreamWav.LoadFromFile(resPath);
            }

            // Final fallback: manual PCM RIFF parse into AudioStreamWav
            if (stream == null && Godot.FileAccess.FileExists(resPath))
            {
                byte[] raw = Godot.FileAccess.GetFileAsBytes(resPath);
                stream = ParsePcmWavFallback(raw);
            }

            if (stream == null)
            {
                GD.PushWarning($"[DynamicAudioEngine] Audio file missing or unreadable: {resPath}");
                return null;
            }

            if (loop && stream is AudioStreamWav wav)
            {
                if (wav.Duplicate() is AudioStreamWav dup)
                    wav = dup;
                ConfigureLoopRange(wav);
                return wav;
            }

            return stream;
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[DynamicAudioEngine] Failed loading '{resPath}': {ex.Message}");
            return null;
        }
    }

    private static void ConfigureLoopRange(AudioStreamWav wav)
    {
        wav.LoopMode = AudioStreamWav.LoopModeEnum.Forward;
        wav.LoopBegin = 0;

        byte[] data = wav.Data;
        int bytesPerSample = wav.Format == AudioStreamWav.FormatEnum.Format16Bits ? 2 : 1;
        int channels = wav.Stereo ? 2 : 1;
        int frameBytes = bytesPerSample * channels;
        if (data != null && frameBytes > 0 && data.Length >= frameBytes)
        {
            wav.LoopEnd = data.Length / frameBytes;
        }
    }

    private static AudioStreamWav? ParsePcmWavFallback(byte[] raw)
    {
        if (raw == null || raw.Length < 44) return null;
        // Validate "RIFF" ... "WAVE"
        if (raw[0] != (byte)'R' || raw[1] != (byte)'I' || raw[2] != (byte)'F' || raw[3] != (byte)'F')
            return null;
        if (raw[8] != (byte)'W' || raw[9] != (byte)'A' || raw[10] != (byte)'V' || raw[11] != (byte)'E')
            return null;

        int pos = 12;
        int channels = 1;
        int sampleRate = 44100;
        int bitsPerSample = 16;
        byte[]? pcmData = null;

        while (pos + 8 <= raw.Length)
        {
            uint chunkSize = BitConverter.ToUInt32(raw, pos + 4);
            int dataStart = pos + 8;
            if (dataStart + chunkSize > raw.Length) break;

            bool isFmt = raw[pos] == (byte)'f' && raw[pos + 1] == (byte)'m' && raw[pos + 2] == (byte)'t' && raw[pos + 3] == (byte)' ';
            bool isData = raw[pos] == (byte)'d' && raw[pos + 1] == (byte)'a' && raw[pos + 2] == (byte)'t' && raw[pos + 3] == (byte)'a';

            if (isFmt && chunkSize >= 16)
            {
                channels = BitConverter.ToUInt16(raw, dataStart + 2);
                sampleRate = (int)BitConverter.ToUInt32(raw, dataStart + 4);
                bitsPerSample = BitConverter.ToUInt16(raw, dataStart + 14);
            }
            else if (isData)
            {
                pcmData = new byte[chunkSize];
                Buffer.BlockCopy(raw, dataStart, pcmData, 0, (int)chunkSize);
                break;
            }

            pos = dataStart + (int)chunkSize + ((chunkSize & 1) == 1 ? 1 : 0);
        }

        if (pcmData == null || pcmData.Length == 0) return null;

        return new AudioStreamWav
        {
            Format = bitsPerSample == 8
                ? AudioStreamWav.FormatEnum.Format8Bits
                : AudioStreamWav.FormatEnum.Format16Bits,
            MixRate = sampleRate,
            Stereo = channels > 1,
            Data = pcmData
        };
    }

    private void BuildVoicePools()
    {
        for (int i = 0; i < _impactPool.Length; i++)
        {
            var p = Create3DPlayer($"ImpactVoice_{i}", IsoUnitSize, IsoMaxDistance, maxDb: 3.0f, panStrength: 0.85f);
            AddChild(p);
            _impactPool[i] = new ImpactVoiceSlot { Player = p };
        }

        for (int i = 0; i < _blastPool.Length; i++)
        {
            var p = Create3DPlayer($"BlastVoice_{i}", IsoUnitSize * 1.25f, IsoMaxDistance * 1.25f, maxDb: 6.0f, panStrength: 0.70f);
            AddChild(p);
            _blastPool[i] = new PitchedVoiceSlot { Player = p };
        }

        for (int i = 0; i < _utility3DPool.Length; i++)
        {
            var p = Create3DPlayer($"Utility3DVoice_{i}", IsoUnitSize, IsoMaxDistance, maxDb: 3.0f, panStrength: 0.85f);
            AddChild(p);
            _utility3DPool[i] = new PitchedVoiceSlot { Player = p };
        }

        for (int i = 0; i < _ui2DPool.Length; i++)
        {
            var p = new AudioStreamPlayer
            {
                Name = $"UiVoice_{i}",
                Bus = "Master"
            };
            AddChild(p);
            _ui2DPool[i] = p;
        }
    }

    private void BuildContinuousPlayers()
    {
        _fireLoopPlayer = CreateLoop2DPlayer("FireRoarLoop", _fireRoarLoopStream);
        _waterLoopPlayer = CreateLoop2DPlayer("WaterHoseLoop", _waterHoseLoopStream);
        _steamLoopPlayer = CreateLoop2DPlayer("SteamHissLoop", _steamHissLoopStream);
        _rewindLoopPlayer = CreateLoop2DPlayer("RewindSweepLoop", _rewindSweepLoopStream);
        _thrusterLoopPlayer = CreateLoop2DPlayer("ThrusterRoarLoop", _thrusterRoarLoopStream);
        _motorLoopPlayer = CreateLoop2DPlayer("MotorWhirLoop", _motorWhirLoopStream);

        _creakLoopPlayer = Create3DPlayer("GodHandCreakLoop", IsoUnitSize, IsoMaxDistance, maxDb: 2.0f, panStrength: 0.75f);
        _creakLoopPlayer.Stream = _creakLoopStream;
        _creakLoopPlayer.VolumeDb = SilentDb;
        AddChild(_creakLoopPlayer);
    }

    // -------------------------------------------------------------------------
    // Procedural 16-Bit 44.1 kHz SFX Synthesizers (Contraptions, Sculpt, Freeze)
    // -------------------------------------------------------------------------

    private void SynthesizeProceduralContraptionBanks()
    {
        const int sr = 44100;
        var rng = new Random(20270101);

        // 1. Electric Arc Weld Crackle + Metallic Spark Ping (0.42s)
        _weldArcStream = SynthesizeMono16(sr, 0.42f, loop: false, (i, n) =>
        {
            float t = (float)i / sr;
            float env = MathF.Min(1f, t / 0.008f) * MathF.Exp(-t * 6.2f);
            float buzz = MathF.Sin(2f * MathF.PI * 120f * t) * 0.25f + MathF.Sin(2f * MathF.PI * 240f * t) * 0.14f;
            float noise = (float)(rng.NextDouble() * 2.0 - 1.0);
            float crackle = MathF.Abs(noise) > 0.72f ? noise * 1.45f : noise * 0.35f;
            float sparkPing = MathF.Sin(2f * MathF.PI * (2450f + MathF.Sin(t * 95f) * 320f) * t) * MathF.Exp(-t * 14f) * 0.30f;
            return (buzz + crackle * 0.65f + sparkPing) * env * 0.72f;
        });

        // 2. Elastic Coil Spring Twang (0.52s frequency-modulated metallic boing)
        float springPhase = 0f;
        _springTwangStream = SynthesizeMono16(sr, 0.52f, loop: false, (i, n) =>
        {
            float t = (float)i / sr;
            float env = MathF.Min(1f, t / 0.004f) * MathF.Exp(-t * 5.8f);
            float freq = 155f + 105f * MathF.Exp(-t * 11f) + 22f * MathF.Sin(2f * MathF.PI * 16f * t) * MathF.Exp(-t * 4f);
            springPhase += 2f * MathF.PI * freq / sr;
            float body = MathF.Sin(springPhase) * 0.62f
                       + MathF.Sin(springPhase * 2.84f) * 0.26f * MathF.Exp(-t * 8f)
                       + MathF.Sin(springPhase * 5.10f) * 0.14f * MathF.Exp(-t * 14f);
            return body * env * 0.80f;
        });

        // 3. Hydraulic Piston Hiss + Heavy Steel Clunk (0.36s)
        float pLp = 0f;
        _pistonActuateStream = SynthesizeMono16(sr, 0.36f, loop: false, (i, n) =>
        {
            float t = (float)i / sr;
            float hissEnv = MathF.Min(1f, t / 0.015f) * MathF.Exp(-t * 8.5f);
            float white = (float)(rng.NextDouble() * 2.0 - 1.0);
            pLp = pLp * 0.65f + white * 0.35f;
            float hiss = (white - pLp) * hissEnv * 0.55f;
            float clunkT = MathF.Max(0f, t - 0.055f);
            float clunkEnv = t >= 0.055f ? MathF.Exp(-clunkT * 26f) : 0f;
            float clunk = (MathF.Sin(2f * MathF.PI * (115f * MathF.Exp(-clunkT * 9f) + 52f) * clunkT) * 0.72f
                         + MathF.Sin(2f * MathF.PI * 410f * clunkT) * 0.22f * MathF.Exp(-clunkT * 35f)) * clunkEnv;
            return (hiss + clunk) * 0.82f;
        });

        // 4. Crisp Rubber Balloon Pop (0.14s ultra-tight pressure crack)
        _balloonPopStream = SynthesizeMono16(sr, 0.14f, loop: false, (i, n) =>
        {
            float t = (float)i / sr;
            float crack = MathF.Exp(-t * 95f) * MathF.Sin(2f * MathF.PI * 720f * t) * 0.85f;
            float snap = MathF.Exp(-t * 36f) * (float)(rng.NextDouble() * 2.0 - 1.0) * 0.75f;
            return (crack + snap) * 0.85f;
        });

        // 5. Voxel Sculpt Add / Carve / Paint tactile pulses (0.11s each)
        _sculptAddStream = SynthesizeMono16(sr, 0.11f, loop: false, (i, n) =>
        {
            float t = (float)i / sr;
            float env = MathF.Min(1f, t / 0.003f) * MathF.Exp(-t * 36f);
            return (MathF.Sin(2f * MathF.PI * (340f + t * 520f) * t) * 0.65f
                  + MathF.Sin(2f * MathF.PI * 980f * t) * 0.25f) * env * 0.70f;
        });

        _sculptCarveStream = SynthesizeMono16(sr, 0.11f, loop: false, (i, n) =>
        {
            float t = (float)i / sr;
            float env = MathF.Min(1f, t / 0.003f) * MathF.Exp(-t * 32f);
            float grit = (float)(rng.NextDouble() * 2.0 - 1.0) * 0.55f;
            float chip = MathF.Sin(2f * MathF.PI * (520f - t * 900f) * t) * 0.45f;
            return (grit + chip) * env * 0.68f;
        });

        _sculptPaintStream = SynthesizeMono16(sr, 0.11f, loop: false, (i, n) =>
        {
            float t = (float)i / sr;
            float env = MathF.Min(1f, t / 0.008f) * MathF.Exp(-t * 28f);
            float spray = (float)(rng.NextDouble() * 2.0 - 1.0) * 0.48f;
            float shimmer = MathF.Sin(2f * MathF.PI * 1480f * t) * 0.24f;
            return (spray + shimmer) * env * 0.62f;
        });

        // 6. Freeze Time ON (sub-bass time-stop drop + ice crystal harmonics, 0.48s)
        float freezeOnPhase = 0f;
        _freezeOnStream = SynthesizeMono16(sr, 0.48f, loop: false, (i, n) =>
        {
            float t = (float)i / sr;
            float env = MathF.Min(1f, t / 0.008f) * MathF.Exp(-t * 4.8f);
            float bassFreq = 165f * MathF.Exp(-t * 6.5f) + 38f;
            freezeOnPhase += 2f * MathF.PI * bassFreq / sr;
            float bass = MathF.Sin(freezeOnPhase) * 0.62f;
            float crystal = (MathF.Sin(2f * MathF.PI * 1760f * t) * 0.22f
                           + MathF.Sin(2f * MathF.PI * 2637f * t) * 0.16f) * MathF.Exp(-t * 9.5f);
            return (bass + crystal) * env * 0.78f;
        });

        // 7. Freeze Time OFF (crisp upward resume sweep + chime, 0.36s)
        float freezeOffPhase = 0f;
        _freezeOffStream = SynthesizeMono16(sr, 0.36f, loop: false, (i, n) =>
        {
            float t = (float)i / sr;
            float env = MathF.Min(1f, t / 0.010f) * MathF.Exp(-t * 6.8f);
            float freq = 58f + 195f * (1f - MathF.Exp(-t * 8.5f));
            freezeOffPhase += 2f * MathF.PI * freq / sr;
            float rise = MathF.Sin(freezeOffPhase) * 0.52f;
            float chime = (MathF.Sin(2f * MathF.PI * 1318f * t) * 0.24f
                         + MathF.Sin(2f * MathF.PI * 1975f * t) * 0.18f) * MathF.Exp(-t * 11f);
            return (rise + chime) * env * 0.76f;
        });

        // 8. Glass Cascade Crystalline Shimmer Overlay (0.28s)
        _glassCascadeSparkleStream = SynthesizeMono16(sr, 0.28f, loop: false, (i, n) =>
        {
            float t = (float)i / sr;
            float env = MathF.Min(1f, t / 0.002f) * MathF.Exp(-t * 13f);
            float s = MathF.Sin(2f * MathF.PI * 3120f * t) * 0.34f
                    + MathF.Sin(2f * MathF.PI * 4680f * t) * 0.28f * MathF.Exp(-t * 16f)
                    + MathF.Sin(2f * MathF.PI * 6290f * t) * 0.18f * MathF.Exp(-t * 22f);
            return s * env * 0.72f;
        });

        // 9. Seamless Rocket Thruster Roar Loop (1.5s)
        float lp1 = 0f, lp2 = 0f;
        _thrusterRoarLoopStream = SynthesizeMono16(sr, 1.50f, loop: true, (i, n) =>
        {
            float white = (float)(rng.NextDouble() * 2.0 - 1.0);
            lp1 = lp1 * 0.92f + white * 0.08f; // deep jet rumble
            lp2 = lp2 * 0.58f + white * 0.42f; // mid roar
            float t = (float)i / sr;
            float pulse = 0.88f + 0.12f * MathF.Sin(2f * MathF.PI * 14f * t);
            float val = (lp1 * 1.45f + lp2 * 0.55f + (white - lp2) * 0.22f) * pulse;
            return Math.Clamp(val * 0.72f, -0.95f, 0.95f);
        });

        // 10. Seamless Electric Motor Whir Loop (1.0s exact integer cycles)
        _motorWhirLoopStream = SynthesizeMono16(sr, 1.00f, loop: true, (i, n) =>
        {
            float t = (float)i / sr;
            float hum = MathF.Sin(2f * MathF.PI * 160f * t) * 0.42f
                      + MathF.Sin(2f * MathF.PI * 320f * t) * 0.24f
                      + MathF.Sin(2f * MathF.PI * 480f * t) * 0.14f
                      + MathF.Sin(2f * MathF.PI * 960f * t) * 0.07f;
            float mod = 0.90f + 0.10f * MathF.Sin(2f * MathF.PI * 8f * t);
            float brush = (float)(rng.NextDouble() * 2.0 - 1.0) * 0.05f;
            return (hum * mod + brush) * 0.65f;
        });
    }

    private static AudioStreamWav SynthesizeMono16(int sampleRate, float durationSec, bool loop, Func<int, int, float> generator)
    {
        int sampleCount = Math.Max(64, (int)(sampleRate * durationSec));
        float[] samples = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
            samples[i] = Math.Clamp(generator(i, sampleCount), -0.98f, 0.98f);

        // Crossfade loop seam (last 4% blended with start) so looping rocket/motor sounds have zero click
        if (loop && sampleCount > 512)
        {
            int fade = Math.Min(sampleCount / 16, 2048);
            for (int i = 0; i < fade; i++)
            {
                float alpha = (float)i / fade;
                int tailIdx = sampleCount - fade + i;
                samples[tailIdx] = samples[tailIdx] * (1f - alpha) + samples[i] * alpha;
            }
        }

        byte[] pcm = new byte[sampleCount * 2];
        for (int i = 0; i < sampleCount; i++)
        {
            short s16 = (short)Math.Clamp((int)(samples[i] * 32767f), short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)(s16 & 0xFF);
            pcm[i * 2 + 1] = (byte)((s16 >> 8) & 0xFF);
        }

        var wav = new AudioStreamWav
        {
            Format = AudioStreamWav.FormatEnum.Format16Bits,
            MixRate = sampleRate,
            Stereo = false,
            Data = pcm
        };
        if (loop)
            ConfigureLoopRange(wav);
        return wav;
    }

    private static AudioStreamPlayer3D Create3DPlayer(
        string name,
        float unitSize,
        float maxDistance,
        float maxDb,
        float panStrength)
    {
        return new AudioStreamPlayer3D
        {
            Name = name,
            Bus = "Master",
            AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance,
            UnitSize = unitSize,
            MaxDistance = maxDistance,
            MaxDb = maxDb,
            PanningStrength = panStrength,
            AttenuationFilterCutoffHz = 18000.0f,
            AttenuationFilterDb = -4.0f,
            DopplerTracking = AudioStreamPlayer3D.DopplerTrackingEnum.Disabled
        };
    }

    private AudioStreamPlayer CreateLoop2DPlayer(string name, AudioStream? stream)
    {
        var p = new AudioStreamPlayer
        {
            Name = name,
            Bus = "Master",
            Stream = stream,
            VolumeDb = SilentDb
        };
        AddChild(p);
        return p;
    }

    private AudioStream? PickImpactStream(string bankKey)
    {
        if (!_impactBanks.TryGetValue(bankKey, out var streams) || streams.Length == 0)
        {
            if (!_impactBanks.TryGetValue("concrete", out streams) || streams.Length == 0)
                return null;
            bankKey = "concrete";
        }

        _lastBankVariant.TryGetValue(bankKey, out int lastIdx);
        if (!_lastBankVariant.ContainsKey(bankKey)) lastIdx = -1;

        int picked = AudioMixMath.PickNonRepeatingVariant(streams.Length, lastIdx, _rng);
        _lastBankVariant[bankKey] = picked;
        return streams[picked];
    }

    private ImpactVoiceSlot? AcquireImpactVoiceSlot(ulong nowMsec, float incomingEnergy, bool incomingShatter, out int activeCount)
    {
        activeCount = 0;
        ImpactVoiceSlot? freeSlot = null;
        ImpactVoiceSlot? weakestSlot = null;
        float weakestPriority = float.MaxValue;
        ulong weakestAgeMsec = 0;

        for (int i = 0; i < _impactPool.Length; i++)
        {
            var slot = _impactPool[i];
            if (slot == null) continue;

            bool playing = slot.Player != null && slot.Player.Playing;
            if (!playing)
            {
                slot.InUse = false;
                freeSlot ??= slot;
                continue;
            }

            activeCount++;
            ulong ageMsec = nowMsec >= slot.StartTimeMsec ? (nowMsec - slot.StartTimeMsec) : 0;
            float priority = AudioMixMath.ComputeVoicePriority(slot.Energy, slot.IsShatter, ageMsec);
            if (priority < weakestPriority)
            {
                weakestPriority = priority;
                weakestSlot = slot;
                weakestAgeMsec = ageMsec;
            }
        }

        if (freeSlot != null)
            return freeSlot;

        if (weakestSlot == null)
            return null;

        // Protect fresh louder impacts from being stolen by tiny rubble taps
        float incomingPriority = AudioMixMath.ComputeVoicePriority(incomingEnergy, incomingShatter, 0);
        if (incomingPriority < weakestPriority && weakestAgeMsec < 90)
            return null;

        return weakestSlot;
    }

    private static PitchedVoiceSlot? AcquirePitchedSlot(PitchedVoiceSlot[] pool)
    {
        PitchedVoiceSlot? oldest = null;
        ulong oldestStart = ulong.MaxValue;

        for (int i = 0; i < pool.Length; i++)
        {
            var slot = pool[i];
            if (slot == null) continue;
            if (!slot.Player.Playing)
                return slot;
            if (slot.StartTimeMsec < oldestStart)
            {
                oldestStart = slot.StartTimeMsec;
                oldest = slot;
            }
        }
        return oldest;
    }

    private void PlayOn2DPool(AudioStream stream, float volumeDb, float pitch)
    {
        var player = _ui2DPool[_ui2DCursor];
        _ui2DCursor = (_ui2DCursor + 1) % _ui2DPool.Length;
        if (player == null) return;

        if (player.Playing) player.Stop();
        player.Stream = stream;
        player.VolumeDb = volumeDb;
        player.PitchScale = pitch;
        SafePlay2D(player);
    }

    private void UpdateActiveVoicePitches()
    {
        for (int i = 0; i < _impactPool.Length; i++)
        {
            var slot = _impactPool[i];
            if (slot == null || slot.Player == null) continue;
            if (slot.Player.Playing)
            {
                slot.Player.PitchScale = Math.Clamp(slot.BasePitch * _smoothedTimePitch, 0.25f, 2.2f);
            }
            else if (slot.InUse)
            {
                slot.InUse = false;
            }
        }

        for (int i = 0; i < _blastPool.Length; i++)
        {
            var slot = _blastPool[i];
            if (slot != null && slot.Player != null && slot.Player.Playing)
            {
                slot.Player.PitchScale = Math.Clamp(slot.BasePitch * _smoothedTimePitch, 0.28f, 2.0f);
            }
        }

        for (int i = 0; i < _utility3DPool.Length; i++)
        {
            var slot = _utility3DPool[i];
            if (slot != null && slot.Player != null && slot.Player.Playing)
            {
                slot.Player.PitchScale = Math.Clamp(slot.BasePitch * _smoothedTimePitch, 0.32f, 2.0f);
            }
        }
    }

    private void ApplyLoop2D(AudioStreamPlayer? player, AudioStream? stream, float env, float targetDb, float pitch)
    {
        if (player == null || stream == null) return;

        if (env >= LoopStartThreshold)
        {
            if (player.Stream == null) player.Stream = stream;
            player.VolumeDb = Math.Clamp(targetDb, SilentDb, 4.0f);
            player.PitchScale = Math.Clamp(pitch, 0.25f, 2.5f);
            if (!player.Playing)
                SafePlay2D(player);
        }
        else if (env <= LoopStopThreshold)
        {
            if (player.Playing)
                player.Stop();
            player.VolumeDb = SilentDb;
        }
        else if (player.Playing)
        {
            player.VolumeDb = Math.Clamp(targetDb, SilentDb, 4.0f);
            player.PitchScale = Math.Clamp(pitch, 0.25f, 2.5f);
        }
    }

    private void ApplyLoop3D(
        AudioStreamPlayer3D? player,
        AudioStream? stream,
        float env,
        Vector3 worldPos,
        float targetDb,
        float pitch)
    {
        if (player == null || stream == null || !IsInsideTree()) return;

        if (env >= LoopStartThreshold)
        {
            if (player.Stream == null) player.Stream = stream;
            player.GlobalPosition = worldPos;
            player.VolumeDb = Math.Clamp(targetDb, SilentDb, 4.0f);
            player.PitchScale = Math.Clamp(pitch, 0.25f, 2.5f);
            if (!player.Playing)
                SafePlay3D(player);
        }
        else if (env <= LoopStopThreshold)
        {
            if (player.Playing)
                player.Stop();
            player.VolumeDb = SilentDb;
        }
        else if (player.Playing)
        {
            player.GlobalPosition = worldPos;
            player.VolumeDb = Math.Clamp(targetDb, SilentDb, 4.0f);
            player.PitchScale = Math.Clamp(pitch, 0.25f, 2.5f);
        }
    }

    private void SafePlay3D(AudioStreamPlayer3D player)
    {
        if (_audioUnavailable || player.Stream == null || !player.IsInsideTree()) return;
        try
        {
            player.Play();
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[DynamicAudioEngine] SafePlay3D suppressed error: {ex.Message}");
        }
    }

    private void SafePlay2D(AudioStreamPlayer player)
    {
        if (_audioUnavailable || player.Stream == null || !player.IsInsideTree()) return;
        try
        {
            player.Play();
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[DynamicAudioEngine] SafePlay2D suppressed error: {ex.Message}");
        }
    }
}
