using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Audio;

/// <summary>
/// Clean, restrained audio engine keeping ONLY warm, low-passed explosions and heavy structural thuds.
/// All harsh procedural oscillator synths, high-frequency static loops (water/fire/steam/skitter),
/// UI click spam, C4 alarm beeps, cartoon boings, and piercing glass sine pings have been removed.
/// </summary>
public partial class DynamicAudioEngine : Node3D, IAudioEngine
{
    private const string AudioDir = "res://assets/audio";

    private const int BlastPoolSize = 3;
    private const int CleanImpactVoiceCap = 4;
    private const ulong CleanImpactCooldownMs = 95;
    private const float CleanImpactMinEnergy = 24.0f;

    // Orthographic isometric camera sits ~180m from the focus point; tune 3D attenuation
    // so sounds at the arena center play cleanly with subtle stereo panning.
    private const float IsoUnitSize = 175.0f;
    private const float IsoMaxDistance = 440.0f;

    private sealed class ImpactVoiceSlot
    {
        public required AudioStreamPlayer3D Player;
        public ulong StartTimeMsec;
        public float Energy;
        public bool IsShatter;
        public float BasePitch = 1.0f;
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

    private readonly ImpactVoiceSlot[] _impactPool = new ImpactVoiceSlot[CleanImpactVoiceCap];
    private readonly PitchedVoiceSlot[] _blastPool = new PitchedVoiceSlot[BlastPoolSize];

    private bool _audioUnavailable;
    private bool _muted;

    private float _smoothedTimePitch = 1.0f;
    private float _targetTimeScale = 1.0f;

    public bool IsMuted => _muted;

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

        EnsureWarmMasterBus();
        PreloadCleanBanks();
        BuildVoicePools();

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

    public void SetMuted(bool muted)
    {
        _muted = muted;
        if (!_audioUnavailable)
        {
            int busIdx = AudioServer.GetBusIndex("Master");
            if (busIdx >= 0)
                AudioServer.SetBusMute(busIdx, _muted);
        }
    }

    public bool ToggleMuted()
    {
        SetMuted(!_muted);
        return _muted;
    }

    public override void _Process(double delta)
    {
        float rawDt = (float)delta;
        float engineScale = (float)Engine.TimeScale;
        float unscaledDt = engineScale > 0.01f ? rawDt / engineScale : rawDt;
        unscaledDt = Math.Clamp(unscaledDt, 0.001f, 0.1f);

        float effectiveScale = Math.Clamp(engineScale > 0.01f ? engineScale : _targetTimeScale, 0.04f, 2.0f);
        float targetTimePitch = AudioMixMath.ComputeTimeScalePitchFactor(effectiveScale);
        _smoothedTimePitch = AudioMixMath.SmoothApproach(_smoothedTimePitch, targetTimePitch, 14.0f, unscaledDt);

        UpdateActiveVoicePitches();
    }

    // -------------------------------------------------------------------------
    // IAudioEngine Implementation — Clean, Restrained Impact & Blast Audio Only
    // -------------------------------------------------------------------------

    public void PlayImpact(ImpactAudioEvent evt)
    {
        if (!IsInsideTree() || _muted) return;
        // Skip tiny rubble taps and harsh chatter; only play warm low thuds on substantial heavy impacts
        if (evt.ImpulseEnergy < CleanImpactMinEnergy)
            return;

        string rawBank = AudioMixMath.NormalizeBankId(evt.AudioBankId, evt.IsShatter);
        // Route only to clean warm low-frequency banks (concrete/wood); skip harsh screechy glass/brick/steel banks
        if (rawBank == "glass")
            return;

        string bankKey = rawBank == "wood" ? "wood" : "concrete";
        ulong nowMsec = Time.GetTicksMsec();

        if (_lastMaterialPlayMsec.TryGetValue(bankKey, out ulong lastMsec) &&
            AudioMixMath.IsWithinCooldown(nowMsec, lastMsec, CleanImpactCooldownMs))
        {
            return;
        }

        AudioStream? stream = PickImpactStream(bankKey);
        if (stream == null) return;

        ImpactVoiceSlot? slot = AcquireImpactVoiceSlot(nowMsec, evt.ImpulseEnergy, evt.IsShatter, out int activeCount);
        if (slot == null) return;

        _lastMaterialPlayMsec[bankKey] = nowMsec;

        float baseVolumeDb = AudioMixMath.MapEnergyToVolumeDb(evt.ImpulseEnergy, false) - 7.5f;
        float polyDuckDb = AudioMixMath.ComputePolyphonyDuckDb(activeCount + 1);
        float finalDb = Math.Clamp(baseVolumeDb + polyDuckDb, -26.0f, -7.0f);

        float basePitch = AudioMixMath.ComputeImpactBasePitch(evt.ImpulseEnergy, false, _rng.NextDouble());
        float finalPitch = Math.Clamp(basePitch * _smoothedTimePitch, 0.25f, 1.35f);

        var pos = new Vector3(evt.WorldPos.X, evt.WorldPos.Y, evt.WorldPos.Z);

        slot.StartTimeMsec = nowMsec;
        slot.Energy = evt.ImpulseEnergy;
        slot.IsShatter = false;
        slot.BasePitch = basePitch;
        slot.InUse = true;

        var player = slot.Player;
        if (player.Playing) player.Stop();
        player.GlobalPosition = pos;
        player.Stream = stream;
        player.VolumeDb = finalDb;
        player.PitchScale = finalPitch;
        SafePlay3D(player);

        if (evt.ImpulseEnergy >= 72.0f)
        {
            float trauma = Math.Clamp((evt.ImpulseEnergy - 65.0f) / 380.0f, 0.015f, 0.14f);
            SandboxServices.Instance?.Camera?.AddTrauma(trauma);
        }
    }

    public void PlayBlast(Vector3 worldPos, float radius)
    {
        if (!IsInsideTree() || _muted || _blastStreams.Length == 0) return;

        int variant = AudioMixMath.PickNonRepeatingVariant(_blastStreams.Length, _lastBlastVariant, _rng);
        _lastBlastVariant = variant;
        AudioStream stream = _blastStreams[variant];
        if (stream == null) return;

        PitchedVoiceSlot? slot = AcquirePitchedSlot(_blastPool);
        if (slot == null) return;

        float radiusNorm = Math.Clamp((radius - 2.5f) / 10.0f, 0.0f, 1.0f);
        float volumeDb = Mathf.Lerp(-10.5f, -4.5f, radiusNorm);
        float basePitch = Mathf.Lerp(1.06f, 0.80f, radiusNorm) + (float)(_rng.NextDouble() * 0.06 - 0.03);
        basePitch = Math.Clamp(basePitch, 0.74f, 1.12f);

        slot.BasePitch = basePitch;
        slot.StartTimeMsec = Time.GetTicksMsec();

        var player = slot.Player;
        if (player.Playing) player.Stop();
        player.GlobalPosition = worldPos;
        player.Stream = stream;
        player.VolumeDb = volumeDb;
        player.PitchScale = Math.Clamp(basePitch * _smoothedTimePitch, 0.28f, 1.6f);
        SafePlay3D(player);
    }

    // All annoying/harsh UI click spam, alarm beeps, buzzers, white-noise loops & synth contraption SFX removed:
    public void PlayUiClick(float pitch = 1.0f) { }
    public void PlayBuildSnap(bool overloaded) { }
    public void PlayC4Beep(Vector3 worldPos) { }
    public void PlayFuelSkitter(Vector3 worldPos) { }
    public void SetGodHandTension(float normalizedTension, Vector3 worldPos) { }
    public void PlayWeldArc(Vector3 worldPos) { }
    public void PlaySpringTwang(Vector3 worldPos, float tensionRatio = 1.0f) { }
    public void PlayPistonActuate(Vector3 worldPos, bool extending) { }
    public void PlayBalloonPop(Vector3 worldPos) { }
    public void PlaySculptPulse(Vector3 worldPos, SculptBrushMode mode) { }
    public void PlayFreezeToggle(bool frozen) { }
    public void SetContraptionAmbience(float thrusterIntensity01, float motorIntensity01) { }

    public void UpdateContinuousMix(
        int burningNodes,
        int activeWaterParticles,
        float steamActivity,
        bool isRewinding,
        float timeScale)
    {
        // Track time-scale only for slow-mo pitch warping; continuous white-noise loops are intentionally disabled.
        _targetTimeScale = Math.Clamp(timeScale, 0.04f, 2.0f);
    }

    // -------------------------------------------------------------------------
    // Warm Master Bus + Clean Bank Loading
    // -------------------------------------------------------------------------

    private void EnsureWarmMasterBus()
    {
        if (_audioUnavailable) return;
        try
        {
            int busIdx = AudioServer.GetBusIndex("Master");
            if (busIdx < 0) return;

            bool hasLowPass = false;
            bool hasLimiter = false;
            int effectCount = AudioServer.GetBusEffectCount(busIdx);
            for (int i = 0; i < effectCount; i++)
            {
                var eff = AudioServer.GetBusEffect(busIdx, i);
                if (eff is AudioEffectLowPassFilter) hasLowPass = true;
                if (eff is AudioEffectHardLimiter) hasLimiter = true;
            }

            // Gentle 2.4 kHz low-pass rolls off any harsh digital treble so impacts & blasts stay warm & smooth
            if (!hasLowPass)
            {
                AudioServer.AddBusEffect(busIdx, new AudioEffectLowPassFilter
                {
                    CutoffHz = 2400.0f,
                    Resonance = 0.5f
                });
            }

            if (!hasLimiter)
            {
                AudioServer.AddBusEffect(busIdx, new AudioEffectHardLimiter
                {
                    CeilingDb = -1.2f,
                    PreGainDb = 0.0f,
                    Release = 0.08f
                });
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[DynamicAudioEngine] Skipping Master bus FX setup: {ex.Message}");
        }
    }

    private void PreloadCleanBanks()
    {
        // Load ONLY warm low-frequency impact thuds and deep blasts (skip harsh high-ZCR static/beeps/loops)
        _impactBanks["wood"] = LoadBank("wood_impact", 3);
        _impactBanks["concrete"] = LoadBank("concrete_impact", 3);
        _blastStreams = LoadBank("blast_heavy", 2);
    }

    private AudioStream[] LoadBank(string prefix, int count)
    {
        var loaded = new List<AudioStream>(count);
        for (int i = 0; i < count; i++)
        {
            var stream = LoadAudioStream($"{AudioDir}/{prefix}_{i}.wav");
            if (stream != null)
            {
                loaded.Add(stream);
            }
        }
        return loaded.ToArray();
    }

    private static AudioStream? LoadAudioStream(string resPath)
    {
        try
        {
            AudioStream? stream = null;

            if (Godot.FileAccess.FileExists(resPath + ".import") && ResourceLoader.Exists(resPath))
            {
                stream = ResourceLoader.Load<AudioStream>(resPath);
            }

            if (stream == null && Godot.FileAccess.FileExists(resPath))
            {
                stream = AudioStreamWav.LoadFromFile(resPath);
            }

            if (stream == null && Godot.FileAccess.FileExists(resPath))
            {
                byte[] raw = Godot.FileAccess.GetFileAsBytes(resPath);
                stream = ParsePcmWavFallback(raw);
            }

            return stream;
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[DynamicAudioEngine] Failed loading '{resPath}': {ex.Message}");
            return null;
        }
    }

    private static AudioStreamWav? ParsePcmWavFallback(byte[] raw)
    {
        if (raw == null || raw.Length < 44) return null;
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
            var p = Create3DPlayer($"ImpactVoice_{i}", IsoUnitSize, IsoMaxDistance, maxDb: -4.0f, panStrength: 0.75f);
            AddChild(p);
            _impactPool[i] = new ImpactVoiceSlot { Player = p };
        }

        for (int i = 0; i < _blastPool.Length; i++)
        {
            var p = Create3DPlayer($"BlastVoice_{i}", IsoUnitSize * 1.25f, IsoMaxDistance * 1.25f, maxDb: -1.5f, panStrength: 0.65f);
            AddChild(p);
            _blastPool[i] = new PitchedVoiceSlot { Player = p };
        }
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
            AttenuationFilterCutoffHz = 3600.0f,
            AttenuationFilterDb = -6.0f,
            DopplerTracking = AudioStreamPlayer3D.DopplerTrackingEnum.Disabled
        };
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

    private void UpdateActiveVoicePitches()
    {
        for (int i = 0; i < _impactPool.Length; i++)
        {
            var slot = _impactPool[i];
            if (slot == null || slot.Player == null) continue;
            if (slot.Player.Playing)
            {
                slot.Player.PitchScale = Math.Clamp(slot.BasePitch * _smoothedTimePitch, 0.25f, 1.5f);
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
                slot.Player.PitchScale = Math.Clamp(slot.BasePitch * _smoothedTimePitch, 0.28f, 1.6f);
            }
        }
    }

    private void SafePlay3D(AudioStreamPlayer3D player)
    {
        if (_audioUnavailable || _muted || player.Stream == null || !player.IsInsideTree()) return;
        try
        {
            player.Play();
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[DynamicAudioEngine] SafePlay3D suppressed error: {ex.Message}");
        }
    }
}
