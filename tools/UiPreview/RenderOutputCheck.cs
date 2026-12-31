using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Diagnostics;
using System.Threading;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SpectreReplay;
using SpectreReplay.Features.VideoRender;

namespace UiPreview;

internal static class RenderOutputCheck
{
    internal static int Run()
    {
        int failures = 0;
        void Check(bool ok, string name) { Console.WriteLine("    " + (ok ? "✓ " : "✗ ") + name); if (!ok) failures++; }
        Settings.RenderOutputProfile = 1; Settings.RenderBga = true; Settings.RenderGainDb = -6;
        Settings.RenderHardware = 1; Settings.RenderOutputFormat = 2; Settings.RenderHdr10 = true;
        Settings.Render10Bit = false; Settings.RenderCursorOn = true;
        var frozen = new RenderEncodingSettings();
        Settings.RenderOutputProfile = 0; Settings.RenderBga = false; Settings.RenderGainDb = 12;
        Check(frozen.Master && frozen.Bga && frozen.GainDb == -6 && frozen.Container == 3
            && frozen.Hardware == VideoEncoder.HardwareBackend.Cpu && !frozen.Hdr10 && !frozen.TenBit
            && frozen.Surface == 0 && !frozen.Cursor,
            "RO01 master/BGA/gain freeze effective parameters without retaining incompatible HDR/hardware/container");
        Settings.RenderGainDb = 0; Settings.RenderHardware = 4; Settings.RenderOutputFormat = 0;
        Settings.RenderHdr10 = false; Settings.RenderCursorOn = false;
        using (var encoder = new VideoEncoder("unused", "unused.mov", "output.mov", 640, 480, 30,
            VideoEncoder.Quality.Balanced, 1, false, master: true))
        {
            string Call(string name) => (string)typeof(VideoEncoder).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(encoder, null);
            Check(Call("EncoderArguments") == "-c:v prores_ks -profile:v 3 -alpha_bits 0"
                && Call("TargetFormat") == "yuv422p10le" && Call("PixelFormat") == "rgba",
                "RO02 real master encoder emits ProRes HQ/422 10bit without inventing source precision");
        }
        var names = new HashSet<string>();
        typeof(EncoderCatalog).GetMethod("ParseEncoders", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { " VFS... prores_ks ProRes\n A....D pcm_s24le PCM\n S..... text subtitles", names });
        Check(names.SetEquals(new[] { "prores_ks", "pcm_s24le" }), "RO03 encoder catalog retains software video and PCM audio capabilities");
        string normal = RenderMuxPolicy.Arguments("video.mp4", "audio.wav", "out.mp4", 0);
        Check(normal == "-y -i \"video.mp4\" -i \"audio.wav\" -map 0:v:0 -map 1:a:0 -c:v copy -c:a aac -b:a 320k -af \"apad\" -ac 2 -shortest \"out.mp4\"",
            "RO04 ordinary zero-gain mux pads short audio before shortest stops at the video end");
        string master = RenderMuxPolicy.Arguments("video.mov", "audio.wav", "out.mov", -0.125, true, -6, false);
        Check(master == "-n -itsoffset 0.125 -i \"video.mov\" -i \"audio.wav\" -map 0:v:0 -map 1:a:0 -c:v copy -c:a pcm_s24le -af \"volume=-6dB,apad\" -ac 2 -shortest \"out.mov\"",
            "RO05 master mux combines PCM24, a single final gain and audio padding with negative video-side offset");
        Check(RenderMuxPolicy.Arguments("video.mkv", "audio.wav", "out.webm", 0.125, gainDb: 6)
            == "-y -i \"video.mkv\" -itsoffset 0.125 -i \"audio.wav\" -map 0:v:0 -map 1:a:0 -c:v copy -c:a libopus -b:a 192k -ar 48000 -af \"volume=6dB,apad\" -ac 2 -shortest \"out.webm\"",
            "RO06 WebM retains Opus and positive audio-side offset alongside final gain and audio padding");
        bool invalid = false;
        try { RenderMuxPolicy.Arguments("v", "a", "out.mov", double.NaN, true); } catch (InvalidDataException) { invalid = true; }
        bool range = false;
        try { RenderMuxPolicy.Arguments("v", "a", "out.mov", 0, true, 13); } catch (InvalidDataException) { range = true; }
        bool container = false;
        try { RenderMuxPolicy.Arguments("v", "a", "out.mp4", 0, true); } catch (InvalidDataException) { container = true; }
        Check(invalid && range && container, "RO07 mux rejects non-finite offset, out-of-range gain and non-MOV master");
        long hd = RenderDiskBudget.MasterVideoBytes(60, 1920, 1080, 60);
        long uhd = RenderDiskBudget.MasterVideoBytes(60, 3840, 2160, 60);
        long tenMinutes = RenderDiskBudget.MasterVideoBytes(600, 1920, 1080, 30);
        Check(uhd > hd * 3 && Math.Abs(RenderDiskBudget.MasterVideoBytes(60, 1920, 1080, 120) - hd * 2) <= 1
            && hd > RenderDiskBudget.VideoBytes(60, 1920, 1080, 60, 160, 0)
            && tenMinutes >= 220L * 125000 * 600 && tenMinutes <= 25L * 1024 * 1024 * 1024,
            "RO08 master disk budget scales with pixels/FPS and budgets 1080p30 ten minutes within 25 GiB, above the HQ target");
        string root = Path.Combine(Path.GetTempPath(), "SR_Output_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string occupied = Path.Combine(root, "occupied.mp4");
            string occupiedSuffix = Path.Combine(root, "occupied_1.mp4");
            string staging = RenderOutputCommit.CreateStagingPath(occupied);
            File.WriteAllBytes(occupied, new byte[] { 1, 2 });
            File.WriteAllBytes(occupiedSuffix, new byte[] { 3 });
            File.WriteAllBytes(staging, new byte[] { 4, 5, 6 });
            string published = RenderOutputCommit.PublishWithoutOverwrite(staging, occupied);
            Check(published == Path.Combine(root, "occupied_2.mp4")
                && File.ReadAllBytes(occupied).SequenceEqual(new byte[] { 1, 2 })
                && File.ReadAllBytes(occupiedSuffix).SequenceEqual(new byte[] { 3 })
                && File.ReadAllBytes(published).SequenceEqual(new byte[] { 4, 5, 6 })
                && !File.Exists(staging),
                "RO14 render publish preserves destinations created during capture and advances to a free suffix");

            string mixedOccupied = Path.Combine(root, "mixed.mp4");
            string mixedDirectory = Path.Combine(root, "mixed_1.mp4");
            string mixedStaging = RenderOutputCommit.CreateStagingPath(mixedOccupied);
            File.WriteAllText(mixedOccupied, "existing file");
            Directory.CreateDirectory(mixedDirectory);
            File.WriteAllText(mixedStaging, "new render");
            string mixedAvailable = RenderOutputCommit.FindAvailablePath(mixedOccupied, "_");
            string mixedPublished = null;
            try { mixedPublished = RenderOutputCommit.PublishWithoutOverwrite(mixedStaging, mixedOccupied); }
            catch (IOException) { }
            Check(mixedAvailable == Path.Combine(root, "mixed_2.mp4")
                && mixedPublished == mixedAvailable
                && File.ReadAllText(mixedOccupied) == "existing file"
                && Directory.Exists(mixedDirectory) && File.ReadAllText(mixedPublished) == "new render",
                "RO21 output selection and atomic publish skip both occupied files and same-name directories");

            string recoveryDir = Path.Combine(root, "DirectoryCollisionRecovery");
            Directory.CreateDirectory(recoveryDir);
            string recoveryVideo = Path.Combine(recoveryDir, "video.mov");
            string recoveryAudio = Path.Combine(recoveryDir, "audio.wav");
            string recoveryOutput = Path.Combine(recoveryDir, "protected.mp4");
            File.WriteAllText(recoveryVideo, "video");
            File.WriteAllText(recoveryAudio, "audio");
            Directory.CreateDirectory(recoveryOutput);
            RenderRecovery.Save(recoveryDir, recoveryVideo, recoveryAudio, recoveryOutput, 0);
            string recoveredOutput = null;
            try
            {
                recoveredOutput = RenderRecovery.Recover(Path.Combine(recoveryDir, RenderRecovery.Marker),
                    (arguments, path) => File.WriteAllText(path, "recovered render"));
            }
            catch (IOException) { }
            Check(recoveredOutput == Path.Combine(recoveryDir, "protected_recovered_1.mp4")
                && Directory.Exists(recoveryOutput) && File.ReadAllText(recoveredOutput) == "recovered render",
                "RO22 recovery publishes to a free suffix when the original output name is a directory");

            string fileRecoveryDir = Path.Combine(root, "FileCollisionRecovery");
            Directory.CreateDirectory(fileRecoveryDir);
            string fileRecoveryVideo = Path.Combine(fileRecoveryDir, "video.mov");
            string fileRecoveryAudio = Path.Combine(fileRecoveryDir, "audio.wav");
            string fileRecoveryOutput = Path.Combine(fileRecoveryDir, "protected.mp4");
            File.WriteAllText(fileRecoveryVideo, "video");
            File.WriteAllText(fileRecoveryAudio, "audio");
            File.WriteAllText(fileRecoveryOutput, "existing output");
            RenderRecovery.Save(fileRecoveryDir, fileRecoveryVideo, fileRecoveryAudio, fileRecoveryOutput, 0);
            string fileRecoveredOutput = null;
            try
            {
                fileRecoveredOutput = RenderRecovery.Recover(Path.Combine(fileRecoveryDir, RenderRecovery.Marker),
                    (arguments, path) => File.WriteAllText(path, "recovered render"));
            }
            catch (IOException) { }
            Check(fileRecoveredOutput == Path.Combine(fileRecoveryDir, "protected_recovered_1.mp4")
                && File.ReadAllText(fileRecoveryOutput) == "existing output"
                && File.ReadAllText(fileRecoveredOutput) == "recovered render",
                "RO23 recovery preserves an existing output file and publishes its recovery under a suffix");

            var convertError = VideoConverter.Start(Path.Combine(root, "missing-conversion-directory"),
                VideoEncoder.OutContainer.Mp4, "unused");
            DateTime convertDeadline = DateTime.UtcNow.AddSeconds(5);
            while (convertError.Running && DateTime.UtcNow < convertDeadline) Thread.Sleep(1);
            Check(!convertError.Running && convertError.Error != null && convertError.Total == 0,
                "RO24 conversion directory enumeration failure reaches the completed UI state as an error");
            string renderPage = SrcUtil.Source(Driver.ProjectDir, "Pages/RenderPage.cs");
            Check(renderPage.Contains("string summary = st.Error != null", StringComparison.Ordinal)
                && renderPage.Contains("? st.Error.Message", StringComparison.Ordinal)
                && renderPage.Contains("Loc.F(\"convert.done\"", StringComparison.Ordinal),
                "RO25 conversion errors reach the UI without the success summary");

            string convertDir = Path.Combine(root, "ConverterDirectoryCollision");
            Directory.CreateDirectory(convertDir);
            string sourceVideo = Path.Combine(convertDir, "source.mkv");
            File.WriteAllText(sourceVideo, "source");
            Directory.CreateDirectory(Path.Combine(convertDir, "source.mp4"));
            var convertCollision = VideoConverter.Start(convertDir, VideoEncoder.OutContainer.Mp4, "unused");
            DateTime collisionDeadline = DateTime.UtcNow.AddSeconds(5);
            while (convertCollision.Running && DateTime.UtcNow < collisionDeadline) Thread.Sleep(1);
            Check(!convertCollision.Running && convertCollision.Failed > 0,
                "RO26 batch conversion reports a same-name directory collision as a handled failure");

            string video = Path.Combine(root, "v.mov"), audio = Path.Combine(root, "a.wav"), output = Path.Combine(root, "out.mov");
            File.WriteAllBytes(video, new byte[] { 1 }); File.WriteAllBytes(audio, new byte[] { 1 });
            string protectedOutput = Path.Combine(root, "protected.mov");
            File.WriteAllBytes(protectedOutput, new byte[] { 9, 8, 7 });
            using (var failingEncoder = new VideoEncoder(Path.Combine(root, "missing-encoder.exe"), video,
                protectedOutput, 640, 480, 30, VideoEncoder.Quality.Balanced, 1, false, master: true))
            {
                bool failed = false, canceled = false;
                try { failingEncoder.MuxWith(audio, 0); }
                catch { failed = true; }
                try { failingEncoder.MuxWith(audio, 0, () => true); }
                catch (OperationCanceledException) { canceled = true; }
                Check(failed && canceled && File.Exists(protectedOutput)
                    && File.ReadAllBytes(protectedOutput).SequenceEqual(new byte[] { 9, 8, 7 })
                    && Directory.GetFiles(root, ".srm*").Length == 0,
                    "RO15 real MuxWith startup failure and cancellation preserve an existing destination and clean only private staging");
            }
            string marker = Path.Combine(root, RenderRecovery.Marker);
            RenderRecovery.Save(root, video, audio, output, -0.125, master: true, gainDb: -6);
            var record = RenderRecovery.Load(marker);
            Check(record.Version == 2 && record.Master && record.GainDb == -6
                && RenderRecovery.Arguments(record, output) == RenderMuxPolicy.Arguments(video, audio, output, -0.125, true, -6, false),
                "RO09 durable recovery preserves master/gain and uses exactly the normal mux audio policy");
            RenderRecovery.Save(root, video, audio, output, 0, false, true, -6);
            var json = JObject.Parse(File.ReadAllText(marker)); json.Remove("GainDb"); File.WriteAllText(marker, json.ToString());
            bool rejected = false;
            try { RenderRecovery.Load(marker); } catch (InvalidDataException) { rejected = true; }
            Check(rejected && RenderRecovery.RetainWorkspace(root), "RO10 incomplete V2 metadata is rejected but keeps its recovery lease");
            json["Version"] = 1; json["Complete"] = true; json.Remove("Master"); File.WriteAllText(marker, json.ToString());
            record = RenderRecovery.Load(marker);
            Check(!record.Master && record.GainDb == 0 && RenderRecovery.Arguments(record, output).Contains("-c:a aac -b:a 320k", StringComparison.Ordinal),
                "RO11 legacy V1 MOV remains AAC/zero gain rather than silently becoming an editing master");
            failures += RecoveryRecordBoundary(root);
        }
        finally { Directory.Delete(root, true); }
        failures += RenderRepairCheck.RunFixture("OutputFinalization", FinalizationSource(), FinalizationFixture);
        failures += CheckStagingRecovery();
        failures += CheckMuxCleanup();
        failures += CheckStagingRetention();
        return failures;
    }

    internal static int HoldStaging(string workspace, string output)
    {
        using var lease = RenderOutputCommit.BeginStaging(output, workspace);
        File.WriteAllText(lease.Path, "interrupted mux");
        Console.WriteLine(lease.Path);
        Console.Out.Flush();
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    private static int CheckStagingRetention()
    {
        var methods = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir,
            "Features/VideoRender/Pipeline/VideoRenderJob.cs")).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>().ToArray();
        var immediate = methods.Single(method => method.Identifier.ValueText == "TearDown")
            .DescendantNodes().OfType<IfStatementSyntax>().Single(statement => statement.Condition.ToString()
                .StartsWith("canDeleteTempNow &&", StringComparison.Ordinal)).Condition;
        var deferred = methods.Single(method => method.Identifier.ValueText == "DeferCleanupAfterWorker")
            .DescendantNodes().OfType<InvocationExpressionSyntax>().Single(call => call.Expression.ToString()
                == "EncoderPreStartOwnership<VideoEncoder>.FinishDeferredCleanup").ArgumentList.Arguments[5].Expression;
        string prune = methods.Single(method => method.Identifier.ValueText == "PruneStaleRenderTemps").ToString();
        return RenderRepairCheck.RunFixture("StagingRetention", RetentionFixture
            .Replace("__IMMEDIATE__", immediate.ToString(), StringComparison.Ordinal)
            .Replace("__DEFERRED__", deferred.ToString(), StringComparison.Ordinal)
            .Replace("__PRUNE__", prune, StringComparison.Ordinal));
    }

    private const string RetentionFixture = """
using System;
using System.IO;
using System.Collections.Generic;
public class RenderRepairFixture_StagingRetention
{
    static class RenderOutputCommit { internal const string StagingRecordName = "mux-staging.json"; }
    static class RenderRecovery { internal static bool RetainWorkspace(string directory) => false; }
    static class Debug { internal static void Log(string message) { } }
    __PRUNE__
    public static string[] Run()
    {
        var results = new List<string>();
        string root = Path.Combine(Path.GetTempPath(), "SR_StagingRetention_" + Guid.NewGuid().ToString("N"));
        string tempDir = Path.Combine(root, "job");
        Directory.CreateDirectory(tempDir);
        try
        {
            string marker = Path.Combine(tempDir, RenderOutputCommit.StagingRecordName);
            File.WriteAllText(marker, "pending staging cleanup");
            bool canDeleteTempNow = true, preserveWorkspace = false;
            bool allowed = __IMMEDIATE__;
            Action<string> delete = __DEFERRED__;
            bool refused = false;
            try { delete(tempDir); } catch (IOException) { refused = true; }
            if (Directory.Exists(tempDir)) Directory.SetLastWriteTimeUtc(tempDir, DateTime.UtcNow.AddDays(-2));
            PruneStaleRenderTemps(root);
            bool retained = !allowed && refused && File.Exists(marker);
            results.Add((retained ? "✓ " : "✗ ") + "RO20 immediate, deferred and stale cleanup retain pending staging records");
            if (File.Exists(marker)) File.Delete(marker);
            if (Directory.Exists(tempDir)) delete(tempDir);
            results.Add((!Directory.Exists(tempDir) ? "✓ " : "✗ ") + "RO20 workspace cleanup proceeds after staging is resolved");
        }
        finally { Directory.Delete(root, true); }
        return results.ToArray();
    }
}
""";

    private static int CheckStagingRecovery()
    {
        int failures = 0;
        void Check(bool ok, string name) { Console.WriteLine("    " + (ok ? "✓ " : "✗ ") + name); if (!ok) failures++; }
        string root = Path.Combine(Path.GetTempPath(), "SR_MuxCrash_" + Guid.NewGuid().ToString("N"));
        string workspace = Path.Combine(root, "RenderTemp", "job");
        string output = Path.Combine(root, "published.mp4");
        Directory.CreateDirectory(workspace);
        File.WriteAllText(output, "existing output");
        string video = Path.Combine(workspace, "video.mp4"), audio = Path.Combine(workspace, "audio.wav");
        File.WriteAllText(video, "video");
        File.WriteAllText(audio, "audio");
        RenderRecovery.Save(workspace, video, audio, output, 0);
        var start = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Driver).Assembly.Location);
        start.ArgumentList.Add("--hold-mux-staging");
        start.ArgumentList.Add(workspace);
        start.ArgumentList.Add(output);
        using var child = Process.Start(start);
        try
        {
            var ready = child.StandardOutput.ReadLineAsync();
            if (!ready.Wait(10000) || string.IsNullOrEmpty(ready.Result)) throw new Exception("Staging child did not become ready");
            string staging = ready.Result;
            string recordPath = Path.Combine(workspace, RenderOutputCommit.StagingRecordName);
            void Refresh()
            {
                RenderRecovery.Refresh(Path.GetDirectoryName(workspace));
                if (!SpinWait.SpinUntil(() => !RenderRecovery.Busy, 10000)) throw new Exception("Recovery refresh timed out");
            }
            Refresh();
            Check(File.Exists(staging) && File.Exists(recordPath), "RO17 recovery scan skips a live mux owned by another process");
            child.Kill(true);
            if (!child.WaitForExit(10000)) throw new Exception("Staging child did not stop");
            Refresh();
            Check(!File.Exists(staging) && !File.Exists(recordPath) && File.ReadAllText(output) == "existing output"
                && File.ReadAllText(video) == "video" && File.ReadAllText(audio) == "audio"
                && RenderRecovery.Available.Contains(Path.Combine(workspace, RenderRecovery.Marker)),
                "RO17 recovery scan after process termination removes private staging and retains recoverable tracks and existing output");
            string main = SrcUtil.Source(Driver.ProjectDir, "Main.cs");
            var enable = CSharpSyntaxTree.ParseText(main).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(method => method.Identifier.ValueText == "OnToggle");
            Check(enable.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(call => call.ToString()
                == "Features.VideoRender.RenderRecovery.Refresh(Path.Combine(loader.Path, \"RenderTemp\"))"),
                "RO17 mod enable schedules the recovery scan");

            string malformed = Path.Combine(root, "malformed");
            Directory.CreateDirectory(malformed);
            string badRecord = Path.Combine(malformed, RenderOutputCommit.StagingRecordName);
            File.WriteAllText(badRecord, JsonConvert.SerializeObject(new { Output = output, Staging = output }));
            bool rejected = false;
            try { RenderOutputCommit.CleanupAbandonedStaging(malformed); } catch (InvalidDataException) { rejected = true; }
            Check(rejected && File.Exists(output) && File.ReadAllText(output) == "existing output" && File.Exists(badRecord),
                "RO18 invalid staging records cannot delete the published destination");

            string retained = RenderOutputCommit.CreateStagingPath(output);
            File.WriteAllText(retained, "locked staging");
            File.WriteAllText(recordPath, JsonConvert.SerializeObject(new { Output = output, Staging = retained }));
            using (var writer = new FileStream(retained, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Refresh();
                Check(File.Exists(retained) && File.Exists(recordPath) && RenderRecovery.Result.Contains("cleanup failed", StringComparison.Ordinal),
                    "RO18 failed staging cleanup retains the record and reports an error");
            }
            Refresh();
            Check(!File.Exists(retained) && !File.Exists(recordPath), "RO18 staging cleanup retries successfully after the writer releases the file");
            Check(string.IsNullOrEmpty(RenderRecovery.Result), "RO18 successful staging cleanup clears the previous error");
        }
        finally
        {
            if (!child.HasExited) { child.Kill(true); child.WaitForExit(10000); }
            Directory.Delete(root, true);
        }
        return failures;
    }

    private static int CheckMuxCleanup()
    {
        var method = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir,
            "Features/VideoRender/Pipeline/VideoEncoder.cs")).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>().Single(member => member.Identifier.ValueText == "MuxWith");
        return RenderRepairCheck.RunFixture("MuxCleanup",
            SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Pipeline/RenderOutputCommit.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Pipeline/RenderMuxPolicy.cs"),
            MuxCleanupFixture.Replace("__MUX__", method.ToString(), StringComparison.Ordinal));
    }

    private const string MuxCleanupFixture = """
using System;
using System.IO;
using System.Collections.Generic;
using SpectreReplay.Features.VideoRender;
public class RenderRepairFixture_MuxCleanup
{
    private string rawVideoPath, finalVideoPath, exePath;
    private bool master, canceled;
    private string mode;
    private static class Debug { public static void Log(string text) { } }
    private void RunAndWait(string exe, string arguments, Func<bool> cancellation, TimeSpan? timeout)
    {
        string staging = arguments.Substring(arguments.LastIndexOf('"', arguments.Length - 2) + 1).TrimEnd('"');
        if (mode != "empty") File.WriteAllText(staging, "complete mux bytes");
        if (mode == "fail") throw new IOException("failure after writing staging");
        if (mode == "cancel") canceled = true;
    }
    __MUX__
    public static string[] Run()
    {
        var results = new List<string>();
        string root = Path.Combine(Path.GetTempPath(), "SR_MuxBoundary_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string output = Path.Combine(root, "output.mp4"), audio = Path.Combine(root, "audio.wav");
        File.WriteAllText(output, "existing"); File.WriteAllText(audio, "audio");
        try
        {
            foreach (string mode in new[] { "fail", "cancel", "empty", "success" })
            {
                var encoder = new RenderRepairFixture_MuxCleanup { mode = mode, rawVideoPath = Path.Combine(root, "video.mp4"), finalVideoPath = output };
                bool rejected = false; string published = null;
                try { published = encoder.MuxWith(audio, 0, () => encoder.canceled); }
                catch (InvalidDataException) { rejected = true; }
                catch (IOException) { rejected = true; }
                catch (OperationCanceledException) { rejected = true; }
                bool correct = mode == "success" ? published != output && File.ReadAllText(published) == "complete mux bytes" : rejected;
                correct &= File.Exists(output) && File.ReadAllText(output) == "existing" && Directory.GetFiles(root, ".srm*").Length == 0
                    && !File.Exists(Path.Combine(root, RenderOutputCommit.StagingRecordName));
                results.Add((correct ? "✓ " : "✗ ") + "RO19 actual MuxWith cleans written staging and preserves output, mode=" + mode);
            }
        }
        finally { Directory.Delete(root, true); }
        return results.ToArray();
    }
}
""";

    private static string FinalizationSource()
    {
        var job = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir,
            "Features/VideoRender/Pipeline/VideoRenderJob.cs")).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>().Single(type => type.Identifier.ValueText == "VideoRenderJob");
        var methods = job.Members.OfType<MethodDeclarationSyntax>().ToArray();
        var statements = methods.Single(method => method.Identifier.ValueText == "Phases").Body.Statements;
        int first = Enumerable.Range(0, statements.Count).Single(index => statements[index].ToString()
            .StartsWith("if (!string.IsNullOrEmpty(finalizedOutputPath))", StringComparison.Ordinal));
        int last = Enumerable.Range(first, statements.Count - first).First(index => statements[index].ToString() == "ConsumeLoadedReplay();");
        var report = statements.Single(statement => statement.ToString() == "ReportEnd(SpectreAPI.RenderEndStatus.Completed, outputPath, null);");
        return "using System; using System.Collections; public partial class RenderRepairFixture_OutputFinalization { "
            + string.Join("\n", methods.Where(method => method.Identifier.ValueText == "ReportEnd"
                || method.Identifier.ValueText == "NotifyCanceled"))
            + " private IEnumerator Complete() { " + string.Join("\n", statements.Skip(first).Take(last - first + 1))
            + report + " yield break; } }";
    }

    private const string FinalizationFixture = """
using System;
using System.Collections.Generic;
using System.Diagnostics;
public partial class RenderRepairFixture_OutputFinalization
{
    private bool cancelRequested, consumeReplay, endDetermined;
    private string playbackFailure;
    private string finalizedOutputPath, outputPath = "requested.mp4", endOutput, endError;
    private Exception finalizeError;
    private bool finalizeErrorFromMux;
    private SpectreAPI.RenderEndStatus endStatus;
    private Stopwatch captureClock;
    private static class SpectreAPI { public enum RenderEndStatus { Completed, Failed, Canceled } }
    private static class VideoRender
    {
        public enum Outcome { Completed, Failed, Canceled }
        public static Snapshot Current = new();
        public class Snapshot { public double CaptureSeconds; public Outcome Result; public string Error, Output; }
    }
    private static class LocalizationManager { public static string GetLocalizedText(string key) => key; }
    private void NotifyFailed(string reason) => ReportEnd(SpectreAPI.RenderEndStatus.Failed, null, reason);
    private enum NotifType { Warning }
    private void TriggerMessage(string message, float extra = 0, NotifType type = default) { }
    private void RescueMuxFailure(Exception error) { }
    private void ConsumeLoadedReplay() { }
    private void Finish() { var routine = Complete(); while (routine.MoveNext()) { } }
    public static string[] Run()
    {
        var results = new List<string>();
        foreach (bool canceled in new[] { false, true })
        {
            var job = new RenderRepairFixture_OutputFinalization { cancelRequested = canceled, finalizedOutputPath = "published_1.mp4" };
            job.Finish();
            bool completed = job.endDetermined && job.endStatus == SpectreAPI.RenderEndStatus.Completed
                && job.endOutput == "published_1.mp4" && VideoRender.Current.Output == job.endOutput && job.consumeReplay;
            results.Add((completed ? "✓ " : "✗ ") + "RO16 published output reports completion and its actual path, lateCancel=" + canceled);
        }
        var pending = new RenderRepairFixture_OutputFinalization { cancelRequested = true };
        pending.Finish();
        results.Add((pending.endStatus == SpectreAPI.RenderEndStatus.Canceled && !pending.consumeReplay
            && string.IsNullOrEmpty(VideoRender.Current.Output) ? "✓ " : "✗ ") + "RO16 cancellation before publish preserves cancellation semantics");
        return results.ToArray();
    }
}
""";

    private static int RecoveryRecordBoundary(string root)
    {
        int failures = 0;
        void Check(bool ok, string name) { Console.WriteLine("    " + (ok ? "✓ " : "✗ ") + name); if (!ok) failures++; }
        bool Reject(Action action) { try { action(); return false; } catch { return true; } }
        (string directory, string marker, string video, string audio, string output, JObject json) Prepare(int version)
        {
            string directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string video = Path.Combine(directory, "v.mov"), audio = Path.Combine(directory, "a.wav"), output = Path.Combine(directory, "out.mov");
            File.WriteAllBytes(video, new byte[] { 1, 2 }); File.WriteAllBytes(audio, new byte[] { 3, 4 });
            RenderRecovery.Save(directory, video, audio, output, 0, complete: false, master: version == 2, gainDb: version == 2 ? -6 : 0);
            string marker = Path.Combine(directory, RenderRecovery.Marker);
            JObject json = JObject.Parse(File.ReadAllText(marker));
            json["Version"] = version;
            if (version == 1) { json.Remove("Master"); json.Remove("GainDb"); }
            return (directory, marker, video, audio, output, json);
        }
        foreach (int version in new[] { 1, 2 })
        foreach (double offset in new[] { 0, 0.125, -0.125 })
        {
            var fixture = Prepare(version);
            fixture.json["Complete"] = true;
            fixture.json["AudioOffset"] = offset == 0 ? new JValue(0) : new JValue(offset);
            File.WriteAllText(fixture.marker, fixture.json.ToString());
            RenderRecoveryRecord loaded = RenderRecovery.Load(fixture.marker);
            int calls = 0;
            string actualArguments = null, actualStaging = null;
            string recovered = RenderRecovery.Recover(fixture.marker, (arguments, staging) => {
                calls++; actualArguments = arguments; actualStaging = staging;
                File.WriteAllBytes(staging, new byte[] { 5, 6 });
            });
            Check(loaded.Version == version && loaded.AudioOffset == offset
                && loaded.Master == (version == 2) && loaded.GainDb == (version == 2 ? -6 : 0)
                && calls == 1 && recovered == fixture.output && new FileInfo(recovered).Length == 2
                && actualArguments == RenderMuxPolicy.Arguments(fixture.video, fixture.audio, actualStaging, offset,
                    master: version == 2, gainDb: version == 2 ? -6 : 0, overwrite: false)
                && !File.Exists(fixture.marker) && !File.Exists(actualStaging)
                && File.ReadAllBytes(fixture.video).SequenceEqual(new byte[] { 1, 2 })
                && File.ReadAllBytes(fixture.audio).SequenceEqual(new byte[] { 3, 4 }),
                "RO12 V" + version + " offset=" + offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " loads and recovers with exact offset/master/gain policy before success cleanup");
        }
        var invalidOffsets = new (string name, JToken token)[] {
            ("missing", null), ("null", JValue.CreateNull()), ("numeric-string", new JValue("0")),
            ("boolean", new JValue(true)), ("NaN", new JValue(double.NaN)),
            ("positive-infinity", new JValue(double.PositiveInfinity)), ("negative-infinity", new JValue(double.NegativeInfinity))
        };
        foreach (int version in new[] { 1, 2 })
        foreach (var invalid in invalidOffsets)
        {
            var fixture = Prepare(version);
            if (invalid.token == null) fixture.json.Remove("AudioOffset");
            else fixture.json["AudioOffset"] = invalid.token.DeepClone();
            // Symbol spelling deliberately exercises Float tokens, not just the quoted string rejection path.
            string Serialize() => JsonConvert.SerializeObject(fixture.json, new JsonSerializerSettings { FloatFormatHandling = FloatFormatHandling.Symbol });
            File.WriteAllText(fixture.marker, Serialize());
            bool retainIncomplete = RenderRecovery.RetainWorkspace(fixture.directory);
            fixture.json["Complete"] = true;
            string badRecord = Serialize();
            File.WriteAllText(fixture.marker, badRecord);
            int muxCalls = 0;
            bool rejectsLoad = Reject(() => RenderRecovery.Load(fixture.marker));
            bool rejectsRecover = Reject(() => RenderRecovery.Recover(fixture.marker, (arguments, staging) => {
                muxCalls++; File.WriteAllBytes(staging, new byte[] { 5, 6 });
            }));
            Check(retainIncomplete && rejectsLoad && rejectsRecover && muxCalls == 0
                && RenderRecovery.RetainWorkspace(fixture.directory) && File.Exists(fixture.marker)
                && File.ReadAllText(fixture.marker) == badRecord && !File.Exists(fixture.output)
                && File.ReadAllBytes(fixture.video).SequenceEqual(new byte[] { 1, 2 })
                && File.ReadAllBytes(fixture.audio).SequenceEqual(new byte[] { 3, 4 })
                && File.ReadAllBytes(Path.Combine(fixture.directory, RenderRecovery.Completion))[0] == 0,
                "RO13 V" + version + " rejects " + invalid.name + " offset and retains marker/tracks without mux or success cleanup");
        }
        return failures;
    }
}
