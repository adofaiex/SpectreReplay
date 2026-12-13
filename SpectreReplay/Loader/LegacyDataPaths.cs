using System;
using System.IO;

namespace SpectreReplay;

// The old absolute paths can outlive the directory itself, including in a restored config.
internal sealed class LegacyDataPaths
{
    private static readonly StringComparison Comparison = Path.DirectorySeparatorChar == '\\'
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly string oldRoot, newRoot;

    internal LegacyDataPaths(string legacyDirectory, string dataDirectory)
    {
        oldRoot = Normalize(legacyDirectory);
        newRoot = Normalize(dataDirectory);
    }

    private static string Normalize(string path) => Path.GetFullPath(path)
        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    internal string Relocate(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        try
        {
            if (!Path.IsPathFullyQualified(path)) return path;
            string full = Normalize(path);
            if (full.Equals(oldRoot, Comparison)) return newRoot;
            return full.StartsWith(oldRoot + Path.DirectorySeparatorChar, Comparison)
                ? Path.Combine(newRoot, full.Substring(oldRoot.Length + 1)) : path;
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is IOException)
        {
            return path;
        }
    }

    internal string RelocateTrack(string marker, string path)
    {
        string moved = Relocate(path);
        if (moved == path) return path;
        // Only pair a moved track with its own marker. A leftover source and a
        // namesake in the destination cannot be identified as the same recording.
        if (!string.Equals(Path.GetDirectoryName(moved), Path.GetDirectoryName(Path.GetFullPath(marker)), Comparison))
            throw new InvalidDataException("Ambiguous legacy render track: " + path);
        if (File.Exists(path)) throw new InvalidDataException("Ambiguous legacy render track: " + path);
        return moved;
    }
}
