using System;
using System.IO;
using System.Threading;
using SpectreReplay.Features.VideoRender;

namespace UiPreview;

internal static class SwarmRenderRepairCheck
{
    internal static int Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "SR_SwarmConvert_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        bool passed = false;
        string detail = string.Empty;
        try
        {
            string inputs = Path.Combine(root, "videos");
            Directory.CreateDirectory(inputs);
            string output = Path.Combine(inputs, "completed.mkv");
            using var staging = RenderOutputCommit.BeginStaging(output, Path.Combine(root, "workspace"));
            // Real producers keep a readable, growing video beside the published files.
            using (var muxWriter = new FileStream(staging.Path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
            using (var conversionWriter = new FileStream(
                Path.Combine(inputs, "converting.partial." + Guid.NewGuid().ToString("N") + ".mkv"),
                FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
            {
                muxWriter.WriteByte(1);
                muxWriter.Flush();
                conversionWriter.WriteByte(2);
                conversionWriter.Flush();
                string publishedMp4 = Path.Combine(inputs, "published.mp4");
                File.WriteAllText(publishedMp4, "already published");
                string noEncoder = Path.Combine(root, "missing-ffmpeg.exe");
                var during = VideoConverter.Start(inputs, VideoEncoder.OutContainer.Mp4, noEncoder);
                bool duringDone = Wait(during);
                passed = duringDone && during.Error == null && during.Total == 1 && during.Done == 1
                    && during.Skipped == 1 && during.Converted == 0 && during.Failed == 0;
                detail = "during: total=" + during.Total + ", skipped=" + during.Skipped + ", failed=" + during.Failed;
                muxWriter.Dispose();
                RenderOutputCommit.PublishWithoutOverwrite(staging.Path, output);
                File.Move(publishedMp4, Path.Combine(root, "published.mp4"));
                // Similar user names remain eligible, and the atomic publish makes the
                // former mux staging file eligible without a special in-memory registry.
                File.WriteAllText(Path.Combine(inputs, ".srm-not-a-guid.mkv"), "ordinary video");
                File.WriteAllText(Path.Combine(inputs, "user.partial.not-a-guid.mkv"), "ordinary video");
                var after = VideoConverter.Start(inputs, VideoEncoder.OutContainer.Mkv, noEncoder);
                passed &= Wait(after) && after.Error == null && after.Total == 3 && after.Done == 3
                    && after.Skipped == 3 && after.Converted == 0 && after.Failed == 0;
                detail += "; after: total=" + after.Total + ", skipped=" + after.Skipped + ", failed=" + after.Failed;
            }
        }
        catch (Exception error)
        {
            detail = error.ToString();
            passed = false;
        }
        finally
        {
            Directory.Delete(root, true);
        }
        Console.WriteLine("    " + (passed ? "✓ " : "✗ ")
            + "SWR01 converter excludes active mux/conversion staging but scans published and similar user filenames: " + detail);
        return passed ? 0 : 1;
    }

    private static bool Wait(VideoConverter.ConvertState state)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (state.Running && DateTime.UtcNow < deadline) Thread.Sleep(1);
        return !state.Running;
    }
}
