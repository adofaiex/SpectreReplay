using System;
using System.Collections.Generic;

namespace SpectreReplay.Features.Replay;

// 输入是回放已经排好序的原始键沿。游标和发声中的尾音跨缓冲区保留，
// 同一帧里的两个按键仍然可以相隔几个采样点。
internal sealed class KeySoundSynth
{
    internal const int SampleRate = 48000;
    private const int MaxVoices = 32;
    // 键盘采样的瞬态峰值高、平均电平低。先补偿约 6 dB，再软限幅，
    // 让试听、回放与导出共用音量补偿，同时保留连按轻重并限制双押峰值。
    private const float OutputGain = 2f;
    private readonly IReadOnlyList<KeyEvent> events;
    private readonly Func<int, bool> includeKey;
    private readonly double?[] lastPress = new double?[256];
    private readonly bool[] held = new bool[256];
    private readonly Voice[] voices = new Voice[MaxVoices];
    private readonly float[][] down, up;
    private readonly int[] take = new int[256];
    private readonly float[] forceByKey = new float[256];
    private readonly int style;
    private int stroke;
    private double chordTime = double.NegativeInfinity;
    private int chordSize;
    private readonly float strength, dynamics, release;
    private int next, count;
    private readonly double recoverySeconds;
    private const float MinimumRepeatForce = 0.35f;
    internal bool HasTail => next == events.Count && count > 0;

    private struct Voice
    {
        internal float[] Samples;
        internal float Position, Step, Gain, Pan, Brightness, Filtered;
    }

    internal KeySoundSynth(IReadOnlyList<KeyEvent> events, int first, int style, int strength, int dynamics, int release,
        Func<int, bool> includeKey = null, double speed = 1.0, KeySoundBank samples = null, int recoveryMs = 240)
    {
        this.events = events;
        this.includeKey = includeKey;
        this.style = style;
        this.strength = strength * 0.01f;
        this.dynamics = dynamics * 0.01f;
        recoverySeconds = recoveryMs / 1000.0;
        this.release = release * 0.01f;
        var bank = samples ?? KeySoundBank.Get(style);
        down = bank.Press.Length > 0 ? bank.Press : KeySoundBank.Get(1).Press;
        up = bank.Release.Length > 0 ? bank.Release : KeySoundBank.Get(1).Release;
        while (next < first) Track(events[next++], speed);
    }

    private bool Track(KeyEvent edge, double speed)
    {
        int key = edge.KeyCode;
        if (key == 0 || key >= held.Length || key == 27 || held[key] == edge.IsPressed) return false;
        if (edge.IsPressed && includeKey != null && !includeKey(key)) return false;
        held[key] = edge.IsPressed;
        if (!edge.IsPressed) return true;

        double gap = (edge.SongPosition - (lastPress[key] ?? double.NegativeInfinity)) / speed;
        forceByKey[key] = LinearForce(strength, dynamics, gap, recoverySeconds);
        lastPress[key] = edge.SongPosition;
        // 同一批按下优先轮换不同实录。即便力度固定也保留不同键帽的细节。
        if (edge.SongPosition != chordTime)
        {
            chordTime = edge.SongPosition;
            chordSize = 0;
        }
        chordSize++;
        take[key] = stroke++;
        return true;
    }

    internal static float LinearForce(float configuredStrength, float variation, double gapSeconds, double recoverySeconds)
    {
        if (double.IsNaN(gapSeconds) || gapSeconds <= 0.0)
            return configuredStrength * (MinimumRepeatForce + (1f - MinimumRepeatForce) * (1f - variation));
        float recovery = (float)Math.Min(1.0, gapSeconds / recoverySeconds);
        return configuredStrength * (MinimumRepeatForce
            + (1f - MinimumRepeatForce) * (1f - variation + variation * recovery));
    }

    private static float Pan(int key)
    {
        const string left = "QWERTASDFGZXCVB12345";
        const string right = "YUIOPHJKLNM67890";
        if (left.IndexOf((char)key) >= 0 || key == 160) return -0.24f;
        if (right.IndexOf((char)key) >= 0 || key is 8 or 13 or 161 or 187 or 189) return 0.24f;
        return 0f;
    }

    private void Strike(KeyEvent edge, double speed, int outputRate)
    {
        if (!Track(edge, speed) || (!edge.IsPressed && release == 0f)) return;
        int key = edge.KeyCode;
        float force = forceByKey[key];
        var pool = edge.IsPressed ? down : up;
        int variant = take[key] % pool.Length;
        float size = key == 32 ? 0.78f : key is 8 or 13 or 16 or 160 or 161 ? 0.91f : 1f;
        float variation = ((take[key] * 7 + key * 11) % 19 - 9) * 0.0025f;
        float pitch = size * (style == 2 ? 0.73f : 1f) * (0.98f + force * 0.04f + variation);
        float brightness = (style == 2 ? 0.31f : 0.61f) + force * 0.39f;
        float gain = (0.2f + force * 0.76f) * (edge.IsPressed ? 1f : release);
        if (edge.IsPressed && chordSize > 1) gain *= 0.87f;
        int slot = count;
        if (count < MaxVoices) count++;
        else
        {
            // 密集和弦优先回收已衰减最久的尾音。
            slot = 0;
            for (int i = 1; i < count; i++)
                if (voices[i].Position > voices[slot].Position) slot = i;
        }
        voices[slot] = new Voice
        {
            Samples = pool[variant],
            Step = pitch * SampleRate / outputRate,
            Gain = gain,
            Pan = Pan(key),
            Brightness = brightness
        };
    }

    // 跳转或开局太晚时静默恢复按住状态，保留跨越起点的松键声和连打力度。
    internal void SkipBefore(double position, double speed)
    {
        count = 0;
        while (next < events.Count && events[next].SongPosition < position) Track(events[next++], speed);
    }

    // position 是本缓冲第一个样本的曲中秒数，speed 将曲中间隔还原为实时间隔。
    internal void Mix(float[] output, int frames, int channels, int outputRate, double position, double speed, float volume)
    {
        int frame = 0;
        while (frame < frames)
        {
            int end = frames;
            if (next < events.Count)
            {
                double at = Math.Round((events[next].SongPosition - position) * outputRate / speed);
                if (at <= frame || double.IsNaN(at))
                {
                    Strike(events[next], speed, outputRate);
                    next++;
                    continue;
                }
                if (at < frames) end = (int)at;
            }
            for (; frame < end && count > 0; ++frame)
            {
                float sum = 0f, side = 0f;
                for (int i = count - 1; i >= 0; --i)
                {
                    ref Voice voice = ref voices[i];
                    int p = (int)voice.Position;
                    float sample = voice.Samples[p];
                    sample += (voice.Samples[p + 1] - sample) * (voice.Position - p);
                    voice.Filtered += voice.Brightness * (sample - voice.Filtered);
                    float value = voice.Gain * voice.Filtered;
                    sum += value;
                    if (channels > 1) side += value * voice.Pan;
                    voice.Position += voice.Step;
                    if (voice.Position >= voice.Samples.Length - 1) voices[i] = voices[--count];
                }
                if (volume <= 0f) continue;
                // 环绕声布局只混入前置左右声道，保留中置、低频与后置原轨。
                for (int c = 0; c < Math.Min(2, channels); c++)
                {
                    float value = (c == 0 ? sum - side : sum + side) * OutputGain;
                    float sound = ApplyVolume(value / (float)Math.Sqrt(1f + value * value), volume);
                    int p = frame * channels + c;
                    output[p] += sound * (1f - Math.Min(1f, Math.Abs(output[p])));
                }
            }
            frame = end;
        }
    }

    // 超过 100% 时提升限幅前的等效增益。输入已经软限幅，转换后仍保持在满量程内。
    internal static float ApplyVolume(float sample, float volume)
        => volume <= 1f ? sample * volume
            : sample * volume / (float)Math.Sqrt(1f + (volume * volume - 1f) * sample * sample);

    internal static List<KeyEvent> PreviewKeys(int intervalMs)
    {
        ushort[] keys = { 70, 70, 70, 74, 68, 75, 70, 32 };
        double interval = intervalMs / 1000.0;
        var result = new List<KeyEvent>(keys.Length * 2 + 2);
        for (int i = 0; i < keys.Length; ++i)
        {
            double at = i * interval;
            result.Add(new KeyEvent { KeyCode = keys[i], IsPressed = true, SongPosition = at });
            if (i == 6) result.Add(new KeyEvent { KeyCode = 74, IsPressed = true, SongPosition = at });
            double upAt = at + Math.Min(0.085, interval * 0.6);
            result.Add(new KeyEvent { KeyCode = keys[i], SongPosition = upAt });
            if (i == 6) result.Add(new KeyEvent { KeyCode = 74, SongPosition = upAt });
        }
        return result;
    }
}
