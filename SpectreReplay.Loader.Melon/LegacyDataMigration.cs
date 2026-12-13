using System;
using System.IO;

namespace SpectreReplay.Loader.Melon;

internal static class LegacyDataMigration
{
    private readonly struct MoveRecord
    {
        internal readonly string Source, Destination;
        internal readonly bool Directory;
        internal MoveRecord(string source, string destination, bool directory)
            => (Source, Destination, Directory) = (source, destination, directory);
    }

    // Only relocate saved paths when the roots refer to the mod's own directories.
    internal static bool Move(string legacyRoot, string dataRoot, Action<string> warn)
    {
        if (IsLinkedDirectory(legacyRoot) || IsLinkedDirectory(dataRoot))
        {
            warn("[SpectreReplay] Skipped migration through a linked data directory: " + legacyRoot + " -> " + dataRoot);
            return false;
        }
        // An earlier upgrade may have moved all files without updating absolute paths.
        if (!Directory.Exists(legacyRoot)) return true;
        var moved = new System.Collections.Generic.List<MoveRecord>();
        bool complete = true;
        MoveContents(legacyRoot, dataRoot, root: true, workspaces: false);
        if (complete) return true;

        for (int i = moved.Count - 1; i >= 0; i--)
        {
            MoveRecord item = moved[i];
            try
            {
                if (item.Directory)
                {
                    if (!Directory.Exists(item.Source) && Directory.Exists(item.Destination))
                        Directory.Move(item.Destination, item.Source);
                }
                else if (!File.Exists(item.Source) && File.Exists(item.Destination))
                {
                    File.Move(item.Destination, item.Source);
                }
            }
            catch (Exception ex) { warn("[SpectreReplay] Could not roll back " + item.Destination + ": " + ex.Message); }
        }
        return false;

        void MoveContents(string source, string target, bool root, bool workspaces)
        {
            try { Directory.CreateDirectory(target); }
            catch (Exception ex)
            {
                complete = false;
                warn("[SpectreReplay] Could not create migration directory " + target + ": " + ex.Message);
                return;
            }

            string[] entries;
            try { entries = Directory.GetFileSystemEntries(source); }
            catch (Exception ex)
            {
                complete = false;
                warn("[SpectreReplay] Could not read migration directory " + source + ": " + ex.Message);
                return;
            }

            foreach (string entry in entries)
            {
                string name = Path.GetFileName(entry);
                if (root && IsLegacyLoaderBinary(name)) continue;
                string destination = Path.Combine(target, name);
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        complete = false;
                        warn("[SpectreReplay] Could not migrate a linked entry; the legacy data directory will remain active: " + entry);
                        continue;
                    }
                    bool directory = (attributes & FileAttributes.Directory) != 0;
                    if (File.Exists(destination) || (Directory.Exists(destination)
                        && (!directory || workspaces || (File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)))
                    {
                        warn("[SpectreReplay] Migration conflict, kept both copies of " + entry);
                        continue;
                    }
                    if (!directory)
                    {
                        File.Move(entry, destination);
                        moved.Add(new MoveRecord(entry, destination, false));
                    }
                    // Never mix a marker or track with a namesake from another render.
                    else if (workspaces)
                    {
                        Directory.Move(entry, destination);
                        moved.Add(new MoveRecord(entry, destination, true));
                    }
                    else MoveContents(entry, destination, false, root && name.Equals("RenderTemp", StringComparison.OrdinalIgnoreCase));
                }
                catch (Exception ex)
                {
                    complete = false;
                    warn("[SpectreReplay] Could not migrate " + entry + ": " + ex.Message);
                }
            }
        }
    }

    internal static bool IsLinkedDirectory(string path) => Directory.Exists(path)
        && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsLegacyLoaderBinary(string name)
    {
        foreach (string binary in new[] { "SpectreReplay.dll", "SpectreReplay.Loader.Melon.dll", "SpectreReplay.pdb", "SpectreReplay.Loader.Melon.pdb" })
            if (name.Equals(binary, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(binary + ".", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
