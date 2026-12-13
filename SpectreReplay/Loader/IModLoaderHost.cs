using System;

namespace SpectreReplay.Loader
{
    /// <summary>Called only after this host has acquired the shared loader slot.</summary>
    public interface ILegacyDataHost
    {
        /// <summary>Source root for path relocation, or null when migration is unsafe.</summary>
        string LegacyDataDirectory { get; }
        void MigrateLegacyDataDirectory();
    }

    /// <summary>Loader callbacks expressed without loader-specific API types.</summary>
    public sealed class ModLoaderCallbacks
    {
        public Func<bool, bool> Toggle { get; set; }
        public Action SettingsShown { get; set; }
        public Action SettingsHidden { get; set; }
        public Action SettingsSaved { get; set; }
        public Action SettingsGUI { get; set; }
    }

    /// <summary>Update information available from a loader's own update service.</summary>
    public sealed class ModUpdateStatus
    {
        public bool CheckPerformed { get; set; }
        public Version Current { get; set; }
        public Version Latest { get; set; }
    }

    /// <summary>
    /// The small host boundary shared by the UMM and MelonLoader entry assemblies.
    /// Paths and metadata are captured by the adapter so gameplay code never needs loader types.
    /// </summary>
    public interface IModLoaderHost
    {
        string LoaderName { get; }
        string Id { get; }
        string Name { get; }
        string Author { get; }
        string Path { get; }
        string HomePage { get; }
        Version CurrentVersion { get; }
        bool HasNativeSettingsWindow { get; }
        bool NativeSettingsWindowOpen { get; }
        ModUpdateStatus UpdateStatus { get; }
        string[] LoadedMods { get; }

        void SetNativeSettingsWindowOpen(bool open);
        void BindCallbacks(ModLoaderCallbacks callbacks);
        void Log(string message);
        void LogWarning(string message);
        void LogError(string message);
    }
}
