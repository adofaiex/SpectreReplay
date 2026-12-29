using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;
using static SpectreReplay.SpectreState;

namespace SpectreReplay.Features.Replay;

internal static class KeySoundPlayer
{
    // 平时只提前两块。末键后输入泵会停，要容纳延迟的末击以及降调后的采样尾音。
    private const int BlockSize = 2400;
    private const int Channels = 2;
    private const double BlockSeconds = BlockSize / (double)KeySoundSynth.SampleRate;
    private const double MaxDelay = 1.0;
    private static readonly AudioSource[] sources = new AudioSource[(int)(MaxDelay / BlockSeconds) + 9];
    private static readonly float[] buffer = new float[BlockSize * Channels];
    private static readonly Dictionary<AudioSource, SourceSamples> sourceSamples = new();
    private sealed class SourceSamples
    {
        internal readonly float[] Original, Boosted;
        internal float Boost;
        internal SourceSamples(int length)
        {
            Original = new float[length];
            Boosted = new float[length];
        }
    }
    private static AudioSource preview;
    private static KeySoundSynth synth;
    private static double nextDsp, nextSong, speed;
    private static int slot, firstLiveKey;
    private static double liveCorrection, playedUntil;
    private static bool failed;
    private static (int Style, int Strength, int Dynamics, int Release, int RecoveryMs) tone;

    private static (int, int, int, int, int) Tone => (Settings.KeySoundStyle, Settings.KeySoundStrength,
        Settings.KeySoundDynamics, Settings.KeySoundRelease, Settings.KeySoundRecoveryMs);

    internal static bool UseSynth
    {
        get
        {
            if (VideoRender.VideoRender.ReplayInputInUse && VideoRender.VideoRender.Job?.UseKeySounds is bool use)
                return use;
            bool recorded = HasKeybdSound && WavLoader.loaded_clip != null && WavLoader.musicSource != null
                && data?.KeybdSoundStartTick is double start && !double.IsNaN(start);
            return Settings.KeySoundMode == 2 || (Settings.KeySoundMode == 1 && !recorded);
        }
    }

    // 入队时固定模拟轨的音色、键位和电平，渲染重锚或重试时复用同一份采样。
    internal sealed class ExportSettings
    {
        internal readonly bool Enabled;
        internal readonly float Volume;
        internal readonly int OffsetMs = Settings.KeySoundOffsetMs;
        private readonly (int Style, int Strength, int Dynamics, int Release, int RecoveryMs) sound = Tone;
        private readonly KeySoundBank bank;
        private readonly bool[] included = new bool[256];

        internal ExportSettings(ReplayData keyboardOnly = null)
        {
            Enabled = keyboardOnly != null || UseSynth;
            var source = keyboardOnly ?? data;
            if (!Enabled || source?.KeyEvents == null) return;
            Volume = ReplayVolume(source);
            if (Volume <= 0f) return;
            bank = KeySoundBank.Get(sound.Style);
            for (int key = 1; key < included.Length; key++) included[key] = key != 27 && IncludeKey(key);
        }

        internal KeySoundSynth Create(IReadOnlyList<KeyEvent> events, int first, double rate)
            => new KeySoundSynth(events, first, sound.Style, sound.Strength, sound.Dynamics,
                sound.Release, key => included[key], rate, bank, sound.RecoveryMs);
    }

    internal static float ReplayVolumePercent(ReplayData source, bool useSynth)
    {
        KeybdPrefs prefs = source.KeybdPrefs;
        return prefs.HasVolume ? Mathf.Clamp(prefs.Volume, 0, 20) * 10f
            : useSynth ? Mathf.Clamp(Settings.KeySoundVolume, 0, 200)
            : Mathf.Clamp(Settings.KeybdSoundVolume, 0, 20) * 10f;
    }

    private static float ReplayVolume(ReplayData source)
    {
        KeybdPrefs prefs = source.KeybdPrefs;
        float level = ReplayVolumePercent(source, true) * 0.01f;
        return prefs.IsMuted ? 0f : level;
    }

    internal static bool HasScheduledAudio => synth != null && nextDsp > AudioSettings.dspTime;

    internal static void RefreshPlayback()
    {
        try
        {
            if (preview != null) SetSourceVolume(preview, Settings.KeySoundVolume * 0.01f);
            if (synth == null) return;
            if (data == null || !UseSynth)
            {
                StopLive();
                return;
            }
            SetVolume(ReplayVolume(data));
        }
        catch (Exception ex) { Fail(ex); }
    }

    private static void SetVolume(float volume)
    {
        foreach (var source in sources)
            if (source != null) SetSourceVolume(source, volume);
    }

    private static void Fail(Exception ex)
    {
        StopLive();
        StopPreview();
        failed = true;
        Debug.LogWarning("[SpectreReplay] Key sound playback failed: " + ex);
    }

    private static bool IncludeKey(int key)
    {
        ushort mapped = Settings.key_code_convert[key];
        return mapped != 0 && mapped != 27 && !ManagedInput.IsModHotkey(mapped);
    }

    private static KeySoundSynth Create(IReadOnlyList<KeyEvent> events, int first, double rate, bool previewing = false)
        => new KeySoundSynth(events, first, Settings.KeySoundStyle, Settings.KeySoundStrength,
            Settings.KeySoundDynamics, Settings.KeySoundRelease, previewing ? null : IncludeKey, rate,
            recoveryMs: Settings.KeySoundRecoveryMs);

    // 输入时钟已扣除游戏校准。把模拟音放回歌曲的音频时钟，再按用户指定的真实毫秒延后。
    // 麦克风和单份录音的偏移只用于原声轨。
    private static double Correction(double calibration, int offsetMs)
        => Math.Max(-MaxDelay, calibration - offsetMs / 1000.0);

    internal static void Pump(double position, scrConductor conductor)
    {
        if (failed || (Settings.KeySoundMode == 0 && synth == null)) return;
        try
        {
            if (VideoRender.VideoRender.ReplayInputInUse || !UseSynth || conductor.song.pitch <= 0f)
            {
                if (synth != null) StopLive();
                return;
            }
            if (AudioListener.pause) return; // Unity 会同时冻结 DSP 和已排程的音源。
            double now = AudioSettings.dspTime;
            double rate = conductor.song.pitch;
            bool legacy = GCS.d_oldConductor || GCS.d_webglConductor;
            double correction = Correction(legacy ? scrConductor.calibration_i / rate : scrConductor.calibration_i,
                Settings.KeySoundOffsetMs);
            double inputPosition = position;
            // 游戏在两次 DSP 更新之间会对 conductor.dspTime 做插值，排程则使用 Unity 的原始 DSP。
            position += (correction + (legacy ? 0 : now - conductor.dspTime)) * rate;
            if (synth == null || tone != Tone || speed != rate || liveCorrection != correction
                || Math.Abs((nextSong - position) / rate - (nextDsp - now)) > 0.025)
            {
                if (synth == null)
                {
                    firstLiveKey = KeyEventIndex;
                    playedUntil = position;
                }
                else
                {
                    // 连续往后拖动时保留已经播放过的时间下界，未来排程可以重建。
                    double previous = nextSong - Math.Max(0, nextDsp - now) * speed;
                    playedUntil = Math.Max(playedUntil, Math.Max(position, previous));
                }
                StopLive();
                tone = Tone;
                speed = rate;
                liveCorrection = correction;
                synth = Create(data.KeyEvents, firstLiveKey, rate);
                synth.SkipBefore(playedUntil, rate);
                nextDsp = now;
                nextSong = position;
            }
            else if (nextDsp < now)
            {
                // 输入可能还在追赶上一帧。继续用音频游标，避免补播已经响过的键。
                synth.SkipBefore(position - BlockSeconds * rate, rate);
                nextDsp = now;
                nextSong = position;
            }
            float volume = ReplayVolume(data);
            SetVolume(volume);
            double until = now + 2 * BlockSeconds;
            var keys = data.KeyEvents;
            if (keys.Count > 0 && keys[keys.Count - 1].SongPosition <= inputPosition)
            {
                double remaining = (keys[keys.Count - 1].SongPosition - position) / rate;
                until = Math.Max(until, now + Math.Min(MaxDelay, remaining) + BlockSeconds);
            }
            while (nextDsp < until || synth.HasTail)
            {
                if (sources[slot] == null) sources[slot] = NewSource(BlockSize);
                AudioSource source = sources[slot];
                Array.Clear(buffer, 0, buffer.Length);
                synth.Mix(buffer, BlockSize, Channels, KeySoundSynth.SampleRate, nextSong, rate, 1f);
                WriteSamples(source, buffer, volume);
                source.PlayScheduled(nextDsp);
                nextDsp += BlockSeconds;
                nextSong += BlockSeconds * rate;
                slot = (slot + 1) % sources.Length;
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    // 导出时 dspTime 被钉扎，音频采样数又按 DSP 块量化。用实际写入的样本数定位，
    // 不按每帧取整，也不再经过实时 AudioSource，避免重复混音和跨帧漂移。
    internal static Action<float[], int, double> ForExport(int first, double start, double rate, int sampleRate, int channels)
    {
        if (data?.KeyEvents == null || rate <= 0) return null;
        var settings = VideoRender.VideoRender.Job?.KeySounds ?? new ExportSettings();
        var track = settings.Create(data.KeyEvents, first, rate);
        double calibratedStart = start + Correction(scrConductor.calibration_i, settings.OffsetMs) * rate;
        bool aligned = false;
        return (samples, frames, seconds) =>
        {
            double position = calibratedStart + seconds * rate;
            if (!aligned) track.SkipBefore(position, rate);
            aligned = true;
            track.Mix(samples, frames, channels, sampleRate, position, rate, settings.Volume);
        };
    }

    internal static void Preview()
    {
        StopPreview();
        var keys = KeySoundSynth.PreviewKeys(Settings.KeySoundInterval);
        int length = (int)((keys[keys.Count - 1].SongPosition + 0.3) * KeySoundSynth.SampleRate);
        var samples = new float[length * Channels];
        Create(keys, 0, 1, previewing: true).Mix(samples, length, Channels, KeySoundSynth.SampleRate, 0, 1, 1f);
        preview = NewSource(length);
        try
        {
            WriteSamples(preview, samples, Settings.KeySoundVolume * 0.01f);
            preview.ignoreListenerPause = true;
            preview.Play();
        }
        catch
        {
            StopPreview();
            throw;
        }
    }

    private static AudioSource NewSource(int length)
    {
        var owner = new GameObject("Spectre_KeySound") { hideFlags = HideFlags.HideAndDontSave };
        try
        {
            Object.DontDestroyOnLoad(owner);
            var source = owner.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.clip = AudioClip.Create("KeySound", length, Channels, KeySoundSynth.SampleRate, false);
            return source;
        }
        catch
        {
            Object.Destroy(owner);
            throw;
        }
    }

    private static void WriteSamples(AudioSource source, float[] samples, float volume)
    {
        if (!sourceSamples.TryGetValue(source, out var cached) || cached.Original.Length != samples.Length)
            sourceSamples[source] = cached = new SourceSamples(samples.Length);
        Array.Copy(samples, cached.Original, samples.Length);
        SetSourceVolume(source, volume, true);
    }

    private static void SetSourceVolume(AudioSource source, float volume, bool changed = false)
    {
        float boost = Math.Max(1f, volume);
        if (sourceSamples.TryGetValue(source, out var cached) && (changed || cached.Boost != boost))
        {
            float[] samples = cached.Original;
            if (boost > 1f)
            {
                for (int i = 0; i < samples.Length; ++i)
                    cached.Boosted[i] = KeySoundSynth.ApplyVolume(samples[i], boost);
                samples = cached.Boosted;
            }
            if (source.clip == null || !source.clip.SetData(samples, 0))
                throw new InvalidOperationException("KeySound AudioClip.SetData failed");
            cached.Boost = boost;
        }
        // Unity 音源只接收 0–1；额外增益写进 PCM，更新时沿用原采样和播放时刻。
        source.volume = Mathf.Clamp01(volume);
    }

    internal static void Stop()
    {
        failed = false;
        KeySoundCapture.Cancel();
        StopPreview();
        StopLive();
    }

    private static void StopLive()
    {
        synth = null;
        foreach (var source in sources) if (source != null) source.Stop();
    }

    private static void Release(ref AudioSource source)
    {
        if (source == null) return;
        sourceSamples.Remove(source);
        source.Stop();
        Object.Destroy(source.clip);
        Object.Destroy(source.gameObject);
        source = null;
    }

    internal static void StopPreview() => Release(ref preview);

    internal static void Dispose()
    {
        Stop();
        for (int i = 0; i < sources.Length; i++) Release(ref sources[i]);
    }
}
