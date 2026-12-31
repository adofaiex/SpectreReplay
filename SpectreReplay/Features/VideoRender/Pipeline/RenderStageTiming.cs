using System;
using System.Diagnostics;
using System.Threading;

namespace SpectreReplay.Features.VideoRender;

// 固定大小的跨线程累计量，不保存逐帧历史。墙钟统计只用于诊断，不参与模拟时钟。
internal sealed class RenderStageTiming
{
    private readonly object gate = new object();
    private long samples;
    private long totalTicks;
    private long maxTicks;

    internal readonly struct Statistics
    {
        internal readonly long Samples;
        internal readonly long TotalTicks;
        internal readonly long MaxTicks;
        internal double TotalMilliseconds => TotalTicks * 1000.0 / Stopwatch.Frequency;
        internal double MaxMilliseconds => MaxTicks * 1000.0 / Stopwatch.Frequency;

        internal Statistics(long samples, long totalTicks, long maxTicks)
        {
            Samples = samples;
            TotalTicks = totalTicks;
            MaxTicks = maxTicks;
        }

        public override string ToString()
            => FormattableString.Invariant($"n={Samples}, total_ms={TotalMilliseconds:F2}, avg_ms={(Samples == 0 ? 0 : TotalMilliseconds / Samples):F2}, max_ms={MaxMilliseconds:F2}");
    }

    // Diagnostics can be requested while the encoder pump is recording. Return one
    // coherent set instead of independently sampled counters from different instants.
    internal Statistics Capture()
    {
        lock (gate)
            return new Statistics(samples, totalTicks, maxTicks);
    }

    internal long Samples => Capture().Samples;
    internal double TotalMilliseconds => Capture().TotalMilliseconds;
    internal double MaxMilliseconds => Capture().MaxMilliseconds;

    internal void Record(long started, long finished)
    {
        long elapsed = Math.Max(0, finished - started);
        lock (gate)
        {
            totalTicks += elapsed;
            if (elapsed > maxTicks) maxTicks = elapsed;
            samples++;
        }
    }

    internal static void ObserveMaximum(ref long maximum, long value)
    {
        long previous = Interlocked.Read(ref maximum);
        while (value > previous)
        {
            long observed = Interlocked.CompareExchange(ref maximum, value, previous);
            if (observed == previous) break;
            previous = observed;
        }
    }

    public override string ToString()
        => Capture().ToString();
}

// 主线程调用。一次等待可以跨多个 Unity 帧；重复轮询不能重置起点或重复累计。
internal sealed class RenderBackpressureTiming
{
    internal readonly RenderStageTiming Readback = new RenderStageTiming();
    internal readonly RenderStageTiming Encoder = new RenderStageTiming();
    private bool waiting;
    internal bool Waiting => waiting;
    private bool encoderQueue;
    private long started;

    internal bool ReadbackTimedOut(long now)
        => waiting && !encoderQueue && now - started >= 5L * System.Diagnostics.Stopwatch.Frequency;

    internal void Begin(bool forEncoder, long now)
    {
        if (waiting && encoderQueue == forEncoder) return;
        End(now);
        waiting = true;
        encoderQueue = forEncoder;
        started = now;
    }

    internal void End(long now)
    {
        if (!waiting) return;
        (encoderQueue ? Encoder : Readback).Record(started, now);
        waiting = false;
    }

    public override string ToString() => "readback_wait={" + Readback + "}, encoder_wait={" + Encoder + "}";
}
