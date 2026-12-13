using System;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SpectreReplay.Features.VideoRender;

internal sealed class RenderRecoveryRecord
{
    public int Version = 1;
    public string Video, Audio, Output;
    public double AudioOffset;
    public bool Complete;
    public bool Master;
    public int GainDb;
}

// The marker lives alongside the original tracks. Both normal and stale cleanup
// treat it as a retention lease, so recovery does not require another full copy.
internal static class RenderRecovery
{
    internal const string Marker = "recovery.json";
    internal const string Completion = "encoded.complete";
    internal static volatile bool Busy;
    internal static volatile string Result = "";
    internal static volatile string[] Available = Array.Empty<string>();
    private static int operation;

    internal static void Save(string directory, string video, string audio, string output, double offset, bool complete = true,
        bool master = false, int gainDb = 0)
    {
        RenderMuxPolicy.Validate(offset, master, gainDb, output);
        var record = new RenderRecoveryRecord {
            Version = 2, Master = master, GainDb = gainDb,
            Video = Path.GetFullPath(video), Audio = Path.GetFullPath(audio),
            Output = Path.GetFullPath(output), AudioOffset = offset, Complete = complete
        };
        AtomicFile.WriteAllText(Path.Combine(directory, Marker), JsonConvert.SerializeObject(record));
        if (!complete) File.WriteAllBytes(Path.Combine(directory, Completion), new byte[] { 0 });
    }

    // Reserve this byte before capture. Completing an encode updates an existing
    // allocation, so a full disk does not require another JSON file or backup.
    internal static void MarkComplete(string directory)
    {
        using var stream = new FileStream(Path.Combine(directory, Completion), FileMode.Open, FileAccess.Write, FileShare.Read);
        stream.WriteByte(1);
        stream.Flush(true);
    }

    private static bool Completed(string marker)
    {
        string path = Path.Combine(Path.GetDirectoryName(marker), Completion);
        return File.Exists(path) && new FileInfo(path).Length == 1 && File.ReadAllBytes(path)[0] == 1;
    }

    internal static RenderRecoveryRecord Load(string marker)
    {
        if (new FileInfo(marker).Length > 65536) throw new InvalidDataException("Recovery record too large");
        var json = JObject.Parse(File.ReadAllText(marker));
        var record = json.ToObject<RenderRecoveryRecord>();
        if (Main.LegacyPaths is LegacyDataPaths paths)
        {
            record.Video = paths.RelocateTrack(marker, record.Video);
            record.Audio = paths.RelocateTrack(marker, record.Audio);
            record.Output = paths.Relocate(record.Output);
        }
        if (json["Version"]?.Type != JTokenType.Integer || (record.Version != 1 && record.Version != 2)
            || (json["AudioOffset"]?.Type != JTokenType.Float && json["AudioOffset"]?.Type != JTokenType.Integer)
            || (record.Version == 2 && (json["Master"]?.Type != JTokenType.Boolean || json["GainDb"]?.Type != JTokenType.Integer))
            || (!record.Complete && !Completed(marker)) || string.IsNullOrEmpty(record.Output)
            || !File.Exists(record.Video) || !File.Exists(record.Audio)
            || double.IsNaN(record.AudioOffset) || double.IsInfinity(record.AudioOffset))
            throw new InvalidDataException("Recovery record or input tracks are invalid");
        if (record.Version == 1) { record.Master = false; record.GainDb = 0; }
        RenderMuxPolicy.Validate(record.AudioOffset, record.Master, record.GainDb, record.Output);
        string extension = Path.GetExtension(record.Output).ToLowerInvariant();
        if (extension != ".mp4" && extension != ".mkv" && extension != ".webm" && extension != ".mov")
            throw new InvalidDataException("Unsupported recovery container");
        return record;
    }

    // Only a known, unfinished allocation can expire. Complete tracks and
    // unreadable/unknown records retain their lease to avoid deleting recoverable work.
    internal static bool RetainWorkspace(string directory)
    {
        string marker = Path.Combine(directory, Marker);
        if (!File.Exists(marker)) return false;
        try
        {
            if (Completed(marker) || new FileInfo(marker).Length > 65536) return true;
            var json = JObject.Parse(File.ReadAllText(marker));
            long version = json.Value<long?>("Version") ?? 0;
            if (json["Version"]?.Type != JTokenType.Integer || (version != 1 && version != 2)
                || (version == 2 && (json["Master"]?.Type != JTokenType.Boolean || json["GainDb"]?.Type != JTokenType.Integer))
                || json["Complete"]?.Type != JTokenType.Boolean || json.Value<bool>("Complete")
                || (json["AudioOffset"]?.Type != JTokenType.Float && json["AudioOffset"]?.Type != JTokenType.Integer)
                || new[] { "Video", "Audio", "Output" }.Any(name => json[name]?.Type != JTokenType.String
                    || string.IsNullOrEmpty(json.Value<string>(name)) || !Path.IsPathRooted(json.Value<string>(name))))
                return true;
            var record = json.ToObject<RenderRecoveryRecord>();
            if (version == 1) { record.Master = false; record.GainDb = 0; }
            RenderMuxPolicy.Validate(record.AudioOffset, record.Master, record.GainDb, record.Output);
            string completion = Path.Combine(directory, Completion);
            return double.IsNaN(record.AudioOffset) || double.IsInfinity(record.AudioOffset)
                || !File.Exists(completion) || new FileInfo(completion).Length != 1
                || File.ReadAllBytes(completion)[0] != 0;
        }
        catch { return true; }
    }

    internal static string Arguments(RenderRecoveryRecord record, string staging)
        => RenderMuxPolicy.Arguments(record.Video, record.Audio, staging, record.AudioOffset,
            record.Master, record.GainDb, false);

    internal static string Recover(string marker, Action<string, string> mux)
    {
        var record = Load(marker);
        string directory = Path.GetDirectoryName(Path.GetFullPath(record.Output));
        Directory.CreateDirectory(directory);
        using var stagingLease = RenderOutputCommit.BeginStaging(record.Output, Path.GetDirectoryName(Path.GetFullPath(marker)));
        string staging = stagingLease.Path;
        try
        {
            mux(Arguments(record, staging), staging);
            if (!File.Exists(staging) || new FileInfo(staging).Length == 0)
                throw new InvalidDataException("Recovered output is empty");
            string output = record.Output;
            int suffix = 1;
            while (true)
            {
                if (File.Exists(output))
                    output = Path.Combine(directory, Path.GetFileNameWithoutExtension(record.Output)
                        + "_recovered_" + suffix++ + Path.GetExtension(record.Output));
                try { File.Move(staging, output); break; }
                catch (IOException) when (File.Exists(output)) { }
            }
            // The video has been committed; failure to remove a marker must not
            // turn a successful recovery into a failure or remove its output.
            try { File.Delete(marker); } catch { }
            return output;
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }

    internal static void Refresh(string root)
    {
        if (Interlocked.CompareExchange(ref operation, 1, 0) != 0) return;
        Busy = true;
        Result = "";
        ThreadPool.QueueUserWorkItem(_ => {
            try
            {
                string[] directories = Directory.Exists(root) ? Directory.GetDirectories(root) : Array.Empty<string>();
                foreach (string directory in directories)
                {
                    try { RenderOutputCommit.CleanupAbandonedStaging(directory); }
                    catch (Exception ex) { Result = "Mux staging cleanup failed: " + directory + ": " + ex.Message; }
                }
                Available = directories.Select(directory => Path.Combine(directory, Marker)).Where(IsRecoverable).ToArray();
            }
            catch (Exception ex) { Result = ex.Message; }
            finally { Busy = false; Interlocked.Exchange(ref operation, 0); }
        });
    }

    internal static void Start(string marker, string encoder)
    {
        if (VideoRender.Active) return;
        if (Interlocked.CompareExchange(ref operation, 1, 0) != 0) return;
        Busy = true;
        Result = "";
        ThreadPool.QueueUserWorkItem(_ => {
            try {
                var record = Load(marker);
                RenderDiskBudget.CheckRecovery(record.Video, record.Audio, record.Output);
                Result = Recover(marker, (args, _) => CancellableProcessRunner.RunAndWait(encoder, args));
                Available = Available.Where(p => p != marker).ToArray();
            }
            catch (Exception ex) { Result = ex.Message; }
            finally { Busy = false; Interlocked.Exchange(ref operation, 0); }
        });
    }

    private static bool IsRecoverable(string marker)
    {
        try { Load(marker); return true; }
        catch { return false; }
    }

}
