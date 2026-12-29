using System;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace SpectreReplay.Features.VideoRender;

internal static class RenderOutputCommit
{
    internal const string StagingRecordName = "mux-staging.json";
    private const string StagingLockName = "mux-staging.lock";

    private sealed class StagingRecord
    {
        public string Output, Staging;
    }

    internal sealed class StagingLease : IDisposable
    {
        internal string Path { get; }
        private readonly string recordPath;
        private FileStream ownership;

        internal StagingLease(string path, string recordPath, FileStream ownership)
        {
            Path = path;
            this.recordPath = recordPath;
            this.ownership = ownership;
        }

        public void Dispose()
        {
            if (ownership == null) return;
            try
            {
                File.Delete(Path);
                File.Delete(recordPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                ownership.Dispose();
                ownership = null;
            }
        }
    }

    internal static StagingLease BeginStaging(string outputPath, string workspace)
    {
        Directory.CreateDirectory(workspace);
        string recordPath = Path.Combine(workspace, StagingRecordName);
        var ownership = OpenStagingLock(workspace);
        try
        {
            CleanupStagingRecord(recordPath);
            string staging = CreateStagingPath(outputPath);
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new StagingRecord
            {
                Output = Path.GetFullPath(outputPath), Staging = staging
            }));
            using (var record = new FileStream(recordPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                record.Write(bytes, 0, bytes.Length);
                record.Flush(true);
            }
            return new StagingLease(staging, recordPath, ownership);
        }
        catch
        {
            ownership.Dispose();
            throw;
        }
    }

    internal static void CleanupAbandonedStaging(string workspace)
    {
        string recordPath = Path.Combine(workspace, StagingRecordName);
        FileStream ownership;
        if (!File.Exists(recordPath)) return;
        try { ownership = OpenStagingLock(workspace); }
        catch (DirectoryNotFoundException) { return; }
        catch (IOException error) when ((error.HResult & 0xffff) == 32 || (error.HResult & 0xffff) == 33) { return; }
        using (ownership)
            CleanupStagingRecord(recordPath);
    }

    private static FileStream OpenStagingLock(string workspace)
        => new FileStream(Path.Combine(workspace, StagingLockName), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    private static void CleanupStagingRecord(string recordPath)
    {
        if (!File.Exists(recordPath)) return;
        using (var recordStream = new FileStream(recordPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (recordStream.Length > 65536) throw new InvalidDataException("Mux staging record is too large");
            using var reader = new StreamReader(recordStream, Encoding.UTF8, true, 1024, true);
            var record = JsonConvert.DeserializeObject<StagingRecord>(reader.ReadToEnd());
            if (string.IsNullOrEmpty(record?.Output) || string.IsNullOrEmpty(record.Staging))
                throw new InvalidDataException("Mux staging record is incomplete");
            string output = Path.GetFullPath(record.Output);
            string staging = Path.GetFullPath(record.Staging);
            string stem = Path.GetFileNameWithoutExtension(staging);
            if (!string.Equals(Path.GetDirectoryName(output), Path.GetDirectoryName(staging), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetExtension(output), Path.GetExtension(staging), StringComparison.OrdinalIgnoreCase)
                || string.Equals(output, staging, StringComparison.OrdinalIgnoreCase)
                || !stem.StartsWith(".srm", StringComparison.Ordinal) || stem.Length != 36
                || !Guid.TryParseExact(stem.Substring(4), "N", out _))
                throw new InvalidDataException("Mux staging path does not match its output directory");
            File.Delete(staging);
        }
        File.Delete(recordPath);
    }

    internal static string CreateStagingPath(string outputPath)
    {
        if (string.IsNullOrEmpty(outputPath)) throw new ArgumentException("output path is empty", nameof(outputPath));
        string fullPath = Path.GetFullPath(outputPath);
        string directory = Path.GetDirectoryName(fullPath);
        string extension = Path.GetExtension(fullPath);
        string token = Guid.NewGuid().ToString("N");
        return Path.Combine(directory, ".srm" + token + extension);
    }

    // Both producers retain the real container extension while writing. Reserve only
    // their GUID-shaped names; a user's video containing 'partial' is still an input.
    internal static bool IsStagingPath(string path)
    {
        string stem = Path.GetFileNameWithoutExtension(path);
        if (stem.StartsWith(".srm", StringComparison.OrdinalIgnoreCase) && stem.Length == 36
            && Guid.TryParseExact(stem.Substring(4), "N", out _))
            return true;
        const string marker = ".partial.";
        int partial = stem.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        return partial >= 0 && Guid.TryParseExact(stem.Substring(partial + marker.Length), "N", out _);
    }

    // File.Move does not overwrite files, and a directory with the same name
    // also occupies a destination even though File.Exists returns false.
    internal static bool PathOccupied(string path) => File.Exists(path) || Directory.Exists(path);

    internal static string FindAvailablePath(string outputPath, string suffixMarker)
    {
        if (string.IsNullOrEmpty(outputPath)) throw new ArgumentException("output path is empty", nameof(outputPath));
        if (suffixMarker == null) throw new ArgumentNullException(nameof(suffixMarker));

        string fullOutput = Path.GetFullPath(outputPath);
        string directory = Path.GetDirectoryName(fullOutput);
        string extension = Path.GetExtension(fullOutput);
        string stem = Path.GetFileNameWithoutExtension(fullOutput);
        for (int suffix = 0; suffix < 10000; suffix++)
        {
            string candidate = suffix == 0
                ? fullOutput
                : Path.Combine(directory, stem + suffixMarker + suffix.ToString(CultureInfo.InvariantCulture) + extension);
            if (!PathOccupied(candidate)) return candidate;
        }
        throw new IOException("No unused render output path is available for " + outputPath);
    }

    internal static string PublishWithoutOverwrite(string stagingPath, string outputPath)
    {
        if (string.IsNullOrEmpty(stagingPath)) throw new ArgumentException("staging path is empty", nameof(stagingPath));
        if (string.IsNullOrEmpty(outputPath)) throw new ArgumentException("output path is empty", nameof(outputPath));

        string fullOutput = Path.GetFullPath(outputPath);
        string directory = Path.GetDirectoryName(fullOutput);
        string extension = Path.GetExtension(fullOutput);
        string stem = Path.GetFileNameWithoutExtension(fullOutput);
        for (int suffix = 0; suffix < 10000; suffix++)
        {
            string candidate = suffix == 0
                ? fullOutput
                : Path.Combine(directory, stem + "_" + suffix + extension);
            try
            {
                File.Move(stagingPath, candidate);
                return candidate;
            }
            catch (IOException) when (PathOccupied(candidate) && File.Exists(stagingPath))
            {
            }
        }
        throw new IOException("No unused render output path is available for " + outputPath);
    }
}
