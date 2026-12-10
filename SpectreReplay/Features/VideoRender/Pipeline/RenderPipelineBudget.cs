using System;

namespace SpectreReplay.Features.VideoRender;

// 托管帧容量上界，不含 Unity RT/GPU staging、驱动或 ffmpeg 的内存。
// 同一个缓冲可能兼任 held/queued 等角色，重复计数是有意的保守预留。
internal sealed class RenderPipelineBudget
{
    internal const long MiB = 1024 * 1024;
    internal int FrameBytes { get; }
    internal int MaxInFlight { get; }
    internal int QueueCapacity { get; }
    internal int SpareCapacity { get; }
    internal long ScratchBytes { get; }
    internal long TargetBytes { get; }
    internal long LimitBytes { get; }
    internal long PlannedBytes { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal int BytesPerPixel { get; }
    internal bool Hdr10 { get; }

    private RenderPipelineBudget(int width, int height, int bytesPerPixel, bool hdr10)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (bytesPerPixel != 4 && bytesPerPixel != 8 || hdr10 && bytesPerPixel != 8)
            throw new ArgumentOutOfRangeException(nameof(bytesPerPixel));
        long pixels = (long)width * height;
        long size = checked(pixels * bytesPerPixel);
        long scratch = hdr10 ? checked(pixels * 12) : 0;
        if (size > int.MaxValue || scratch > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(width), "Render frame exceeds array size limit");
        FrameBytes = (int)size;
        Width = width;
        Height = height;
        BytesPerPixel = bytesPerPixel;
        Hdr10 = hdr10;
        ScratchBytes = scratch;
        int limit = pixels >= 7_500_000 ? 3 : pixels >= 3_500_000 ? 4 : 6;
        if (bytesPerPixel == 8) limit = Math.Max(2, limit - 1);
        MaxInFlight = limit;
        TargetBytes = (bytesPerPixel == 8 ? 768 : 512) * MiB;
        // pending、正在写管道、held、blackout 各预留一帧；至少两帧编码队列及一帧空闲池。
        LimitBytes = Math.Max(TargetBytes, (MaxInFlight + 7L) * FrameBytes + ScratchBytes);
        long slots = (LimitBytes - ScratchBytes) / FrameBytes;
        int preferredQueue = (int)Math.Min(64, 256 * MiB / FrameBytes);
        QueueCapacity = (int)Math.Max(2, Math.Min(preferredQueue, (slots - 4 - 2 * MaxInFlight) / 2));
        SpareCapacity = (int)Math.Max(1, Math.Min(QueueCapacity + MaxInFlight, slots - MaxInFlight - QueueCapacity - 4));
        PlannedBytes = (MaxInFlight + QueueCapacity + SpareCapacity + 4L) * FrameBytes + ScratchBytes;
    }

    internal static RenderPipelineBudget Create(int width, int height, int bytesPerPixel, bool hdr10)
        => new RenderPipelineBudget(width, height, bytesPerPixel, hdr10);

    internal void EnsureCompatible(RenderPipelineBudget other)
    {
        if (other == null || Width != other.Width || Height != other.Height
            || BytesPerPixel != other.BytesPerPixel || Hdr10 != other.Hdr10)
            throw new InvalidOperationException("Render frame and encoder budgets do not match (frame="
                + this + "; encoder=" + (other?.ToString() ?? "null") + ")");
    }

    public override string ToString()
        => FormattableString.Invariant($"size={Width}x{Height}, bytes_per_pixel={BytesPerPixel}, hdr={Hdr10}, managed_buffers_mib={PlannedBytes / (double)MiB:F1}/{LimitBytes / (double)MiB:F1}, target_mib={TargetBytes / MiB}, readbacks={MaxInFlight}, queue={QueueCapacity}, spares={SpareCapacity}, minimum_raised={LimitBytes > TargetBytes}");
}
