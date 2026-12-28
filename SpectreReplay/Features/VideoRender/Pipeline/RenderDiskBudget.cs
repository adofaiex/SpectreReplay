using System;
using System.Collections.Generic;
using System.IO;

namespace SpectreReplay.Features.VideoRender;

internal static class RenderDiskBudget
{
    internal const long Reserve = 512L * 1024 * 1024;

    internal static double DurationSeconds(double endSongPosition, double startSongPosition, double playbackPitch, double tailSeconds)
    {
        if (!(playbackPitch > 0) || double.IsInfinity(playbackPitch)) playbackPitch = 1;
        // 六秒谱面时间覆盖倒计时/起点预卷，尾帧则是成片时间，不随歌曲倍速缩放。
        return Math.Max(1, (Math.Max(0, endSongPosition - startSongPosition) + 6) / playbackPitch
            + Math.Max(0, Math.Min(15, tailSeconds)));
    }

    internal static long VideoBytes(double seconds, int width, int height, int fps, int bitrate, int rateControl, int qualityTier = 3)
    {
        double scale = qualityTier == 0 ? 0.5 : qualityTier == 2 ? 1.6 : qualityTier == 3 ? 2.4 : 1;
        double target = Math.Round(width * (double)height / 100000.0 * scale);
        if (fps <= 30) target = (int)target * 3 / 4;
        else if (fps > 60) target = (int)target * fps / 60;
        target = Math.Max(qualityTier == 0 ? 4 : 8, Math.Min(qualityTier == 3 ? 160 : 100, target));
        double mbps = (bitrate > 0 ? bitrate : target) * 1.5;
        // CRF/CQP has no size guarantee. This is a conservative estimate, not a quota.
        if (rateControl == 1 || rateControl == 2) mbps = Math.Max(160, mbps * 2);
        return checked((long)Math.Ceiling(seconds * mbps * 125000));
    }

    internal static long MasterVideoBytes(double seconds, int width, int height, int fps)
    {
        // ProRes 422 HQ 按 1080p30 约 220 Mbps 随像素数和帧率缩放，再留 1.5 倍余量；这是预估值，不是输出上限。
        double mbps = 220 * (width * (double)height / (1920 * 1080)) * (fps / 30.0) * 1.5;
        return checked((long)Math.Ceiling(seconds * mbps * 125000));
    }

    internal static Dictionary<string, long> Demand(string temporary, string output, long tempBytes, long outputBytes)
    {
        var volumes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        Add(temporary, tempBytes);
        Add(output, outputBytes);
        return volumes;
        void Add(string path, long bytes)
        {
            string root = Path.GetPathRoot(Path.GetFullPath(path));
            if (!volumes.ContainsKey(root)) volumes[root] = Reserve;
            volumes[root] = checked(volumes[root] + bytes);
        }
    }

    internal static string Check(Dictionary<string, long> demand, Func<string, long> capacity = null)
    {
        string warnings = "";
        foreach (var item in demand)
        {
            long free;
            try { free = capacity != null ? capacity(item.Key) : new DriveInfo(item.Key).AvailableFreeSpace; }
            catch (Exception ex) { warnings += item.Key + ": " + ex.Message + "\n"; continue; }
            if (free < item.Value)
                throw new IOException(Ui.Loc.F("render.disk.insufficient", item.Key,
                    (item.Value / 1048576L).ToString(), (free / 1048576L).ToString()));
        }
        return warnings;
    }

    internal static void CheckRecovery(string video, string audio, string output, string keyboard = null)
    {
        long bytes = checked(new FileInfo(video).Length + new FileInfo(audio).Length
            + (keyboard == null ? 0 : new FileInfo(keyboard).Length));
        string warning = Check(Demand(output, output, 0, bytes));
        if (warning.Length > 0) throw new IOException(warning);
    }
}
