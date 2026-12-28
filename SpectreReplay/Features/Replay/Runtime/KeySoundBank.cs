using System;
using System.Collections.Generic;
using System.IO;

namespace SpectreReplay.Features.Replay;

// 同一音色的一次按下和随后的抬起共用采样编号。只在载入或更换时解码 WAV。
internal sealed class KeySoundBank
{
    internal const int CustomStyle = 4;
    internal const int MaxTakes = 8;
    private const int Rate = KeySoundSynth.SampleRate;
    private const int Slot = Rate / 5;
    private const int MaxBytes = 8 * 1024 * 1024;
    private static readonly KeySoundBank[] banks = new KeySoundBank[7];
    internal static KeySoundBank Custom { get; set; }
    private byte[] original;
    internal readonly float[][] Press, Release;

    private KeySoundBank(float[][] press, float[][] release)
    {
        Press = press;
        Release = release;
    }

    internal static KeySoundBank Get(int style)
    {
        if (style == CustomStyle) return Custom ?? Get(1);
        if (banks[style] != null) return banks[style];
        string name = style switch
        {
            1 => "Clicky",
            3 => "Membrane",
            5 => "Red",
            6 => "Black",
            _ => "Tactile"
        };
        using var stream = typeof(KeySoundBank).Assembly.GetManifestResourceStream("SpectreReplay.KeySounds." + name + ".wav");
        if (stream == null) throw new FileNotFoundException(name);
        return banks[style] = Unpack(ReadWav(stream), Rate / 10);
    }

    private static float[] ReadWav(Stream stream)
    {
        if (stream.Length > MaxBytes) throw new InvalidDataException("WAV exceeds 8 MiB");
        using var reader = new BinaryReader(stream);
        return KeybdAudioCodec.ReadKeySample(reader.ReadBytes((int)stream.Length), 8, Rate);
    }

    // 一份本地文件同时保存两组声音，空槽用零填充。更新失败时继续用旧采样。
    private static KeySoundBank Unpack(float[] pcm, int slot)
    {
        if (pcm.Length != slot * 2 * MaxTakes) throw new InvalidDataException("Invalid keyboard bank");
        float[][] ReadSide(int side)
        {
            var clips = new List<float[]>();
            for (int i = 0; i < MaxTakes; ++i)
            {
                int first = (2 * i + side) * slot;
                int end = first + slot;
                while (end > first && pcm[end - 1] == 0f) --end;
                if (end == first) continue;
                var clip = new float[end - first + 1];
                Array.Copy(pcm, first, clip, 0, clip.Length - 1);
                clips.Add(clip);
            }
            return clips.ToArray();
        }
        var bank = new KeySoundBank(ReadSide(0), ReadSide(1));
        if (bank.Press.Length == 0 && bank.Release.Length == 0) throw new InvalidDataException("Silent keyboard bank");
        return bank;
    }

    internal const string FileName = "Custom.wav";

    internal static KeySoundBank ReadCustom(string directory)
    {
        string path = Path.Combine(directory, FileName);
        if (!File.Exists(path)) return null;
        using var reader = new BinaryReader(File.OpenRead(path));
        if (reader.BaseStream.Length > MaxBytes) throw new InvalidDataException("Keyboard bank exceeds 8 MiB");
        var bytes = reader.ReadBytes((int)reader.BaseStream.Length);
        var bank = Unpack(KeybdAudioCodec.ReadKeySample(bytes, 8, Rate), Slot);
        bank.original = bytes;
        return bank;
    }

    internal void CopyTo(string directory)
    {
        if (!AtomicFile.WriteNewAllBytes(Path.Combine(directory, FileName), original))
            throw new IOException("Keyboard sample already exists");
    }

    internal void DiscardCopy(string directory)
        => AtomicFile.DiscardIfUnchanged(Path.Combine(directory, FileName), original);

    private static void Save(float[][] down, float[][] up)
    {
        var pcm = new float[MaxTakes * 2 * Slot];
        for (int i = 0; i < down.Length; ++i) Array.Copy(down[i], 0, pcm, i * 2 * Slot, Math.Min(Slot, down[i].Length));
        for (int i = 0; i < up.Length; ++i) Array.Copy(up[i], 0, pcm, (i * 2 + 1) * Slot, Math.Min(Slot, up[i].Length));
        byte[] wav = KeybdAudioCodec.BuildWav(pcm, Rate);
        var bank = Unpack(KeybdAudioCodec.ReadKeySample(wav, 8, Rate), Slot);
        bank.original = wav;
        string directory = KeySoundProfiles.ActiveDirectory;
        if (Custom == null) bank.CopyTo(directory);
        else if (!AtomicFile.TryReplaceUnchanged(Path.Combine(directory, FileName), Custom.original, wav))
            throw new IOException("Keyboard sample changed on disk");
        Custom = bank;
    }

    internal static void Import(string[] paths, bool release)
    {
        if (paths.Length is < 1 or > MaxTakes) throw new InvalidDataException("Choose 1–8 WAVs");
        var clips = new List<float[]>();
        foreach (string path in paths)
        {
            if (!string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Expected WAV");
            using var file = File.OpenRead(path);
            var edges = Split(ReadWav(file), paired: false);
            if (edges.Count == 0 || clips.Count + edges.Count > MaxTakes)
                throw new InvalidDataException("Expected 1–8 separate key sounds");
            clips.AddRange(edges);
        }
        var imported = clips.ToArray();
        if (release) Save(Custom?.Press ?? Array.Empty<float[]>(), imported);
        else Save(imported, Custom?.Release ?? Array.Empty<float[]>());
    }

    internal static void SaveRecording(float[] mono, int rate)
    {
        var pcm = rate == Rate ? mono : KeybdAudioCodec.ReadKeySample(KeybdAudioCodec.BuildWav(mono, rate), 8, Rate);
        var edges = Split(pcm, paired: true);
        if (edges.Count < 2 || edges.Count % 2 != 0 || edges.Count > 2 * MaxTakes)
            throw new InvalidDataException("Expected separate down and up sounds");
        var down = new float[edges.Count / 2][];
        var up = new float[down.Length][];
        for (int i = 0; i < down.Length; i++)
        {
            down[i] = edges[i * 2];
            up[i] = edges[i * 2 + 1];
        }
        Save(down, up);
    }

    // 先去直流，再看每 2 ms 的峰值。连续静音才分段，保留一次击键内部的段落声和触底声。
    private static List<float[]> Split(float[] pcm, bool paired)
    {
        const int step = Rate / 500;
        var peaks = new float[(pcm.Length + step - 1) / step];
        float dc = 0f, peak = 0f;
        for (int i = 0; i < pcm.Length; ++i)
        {
            dc += 0.009f * (pcm[i] - dc);
            pcm[i] -= dc;
            peaks[i / step] = Math.Max(peaks[i / step], Math.Abs(pcm[i]));
            peak = Math.Max(peak, peaks[i / step]);
        }
        if (peak < 0.0005f) throw new InvalidDataException("Silent sample");
        var sorted = (float[])peaks.Clone();
        Array.Sort(sorted);
        float floor = sorted[sorted.Length / 5];
        if (paired && floor * 4f > peak) throw new InvalidDataException("Background too loud");
        float threshold = Math.Max(peak * 0.055f, Math.Min(peak * 0.4f, floor * 4f));
        int last = -1;
        var starts = new List<int>();
        for (int block = 0; block < peaks.Length; ++block)
        {
            if (peaks[block] < threshold) continue;
            bool separate = last < 0 || block - last >= (paired ? 32 : 90);
            last = block;
            if (!separate) continue;
            if (starts.Count == 2 * MaxTakes) throw new InvalidDataException("Too many sounds");
            int start = block * step;
            while (start < pcm.Length && Math.Abs(pcm[start]) < threshold) ++start;
            starts.Add(Math.Max(0, start - 24));
        }
        var clips = new List<float[]>(starts.Count);
        for (int i = 0; i < starts.Count; ++i)
        {
            int start = starts[i];
            int end = i + 1 < starts.Count ? starts[i + 1] : pcm.Length;
            int length = Math.Min(paired ? Rate / 8 : Slot, end - start);
            if (length < 2) throw new InvalidDataException("Truncated sound");
            var clip = new float[length];
            float top = 0;
            for (int n = 0; n < length; n++)
            {
                float fade = Math.Min(1f, Math.Min((n + 1) / 12f, (length - n) / 600f));
                clip[n] = pcm[start + n] * fade;
                top = Math.Max(top, Math.Abs(clip[n]));
            }
            if (top < 0.0001f) throw new InvalidDataException("Silent sound");
            for (int n = 0; n < length; ++n) clip[n] *= 0.78f / top;
            clips.Add(clip);
        }
        return clips;
    }
}
