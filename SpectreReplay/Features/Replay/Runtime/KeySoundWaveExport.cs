using System;
using System.IO;

namespace SpectreReplay.Features.Replay;

// 主线程冻结当前回放与音色。后台只消费这一份按键副本，不依赖游戏音频设备或播放游标。
internal sealed class KeySoundWaveExport
{
    private const int Hz = KeySoundSynth.SampleRate;
    private const int Channels = 2;
    private const int BlockFrames = 4096;
    private readonly string folder, name;
    private readonly KeySoundSynth synth;
    private readonly double rate, start;
    private readonly int frames;
    private readonly float volume;

    internal KeySoundWaveExport(ReplayData source, string root)
    {
        folder = Path.Combine(root, "keybdsound");
        string stem = ReplayManager.RemoveInvalidPathChars(source.FileName);
        name = (string.IsNullOrEmpty(stem) ? "replay" : stem) + "_simulated";
        var keys = ReplayData.PlaybackKeys(source.KeyEvents);
        var settings = new KeySoundPlayer.ExportSettings(keyboardOnly: source);
        volume = settings.Volume;
        double pitch = source.IsOfficialLevel == true || !(source.Pitch > 0) ? 1.0 : source.Pitch.Value / 100.0;
        rate = (float)(pitch * source.RecordedSpeed());
        if (!(rate > 0) || double.IsInfinity(rate)) throw new InvalidDataException("Invalid playback rate");

        // 保留歌曲零点前的预备按键。偏移按实时间隔计算，提前的第一击也要完整保留。
        double delay = settings.OffsetMs / 1000.0;
        double origin = Math.Min(0, keys[0].SongPosition / rate + Math.Min(0, delay));
        start = (origin - delay) * rate;
        double length = (keys[keys.Count - 1].SongPosition - start) / rate * Hz;
        if (!(length >= 0) || length > int.MaxValue / (Channels * 2) - Hz)
            throw new InvalidDataException("Invalid keyboard WAV duration");
        frames = (int)Math.Round(length) + 1;
        synth = settings.Create(keys, 0, rate);
    }

    internal string Write()
    {
        if (volume <= 0f) return null;
        Directory.CreateDirectory(folder);
        string pending = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!Render(file)) return null;
            }
            for (int i = 1; ; i++)
            {
                string suffix = i == 1 ? "" : "_" + i;
                string path = Path.Combine(folder, name + suffix + ".wav");
                try
                {
                    File.Move(pending, path);
                    return path;
                }
                catch (IOException) when (File.Exists(path)) { }
            }
        }
        finally
        {
            if (File.Exists(pending)) File.Delete(pending);
        }
    }

    private bool Render(Stream file)
    {
        var samples = new float[BlockFrames * Channels];
        var pcm = new byte[samples.Length * 2];
        var header = new byte[44];
        file.Write(header, 0, header.Length);
        int written = 0;
        bool audible = false;
        while (written < frames || synth.HasTail)
        {
            int count = written < frames ? Math.Min(BlockFrames, frames - written) : BlockFrames;
            Array.Clear(samples, 0, count * Channels);
            synth.Mix(samples, count, Channels, Hz, start + written / (double)Hz * rate, rate, volume);
            KeybdAudioCodec.WritePcm16(pcm, 0, samples, count * Channels);
            int bytes = count * Channels * 2;
            if (!audible) audible = Array.FindIndex(pcm, 0, bytes, b => b != 0) >= 0;
            file.Write(pcm, 0, bytes);
            written += count;
        }
        if (!audible) return false;
        KeybdAudioCodec.WritePcm16Header(header, Hz, Channels, written * Channels * 2);
        file.Position = 0;
        file.Write(header, 0, header.Length);
        return true;
    }
}
