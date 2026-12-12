using System;
using System.IO;
using System.Linq;
using MelonLoader;
using SpectreReplay.Loader;

[assembly: MelonInfo(typeof(SpectreReplay.Loader.Melon.SpectreReplayMelon), "Spectre Replay", "0.3.10", "HitMargin")]
[assembly: MelonGame("7th Beat Games", "A Dance of Fire and Ice")]

namespace SpectreReplay.Loader.Melon
{
    public sealed class SpectreReplayMelon : MelonMod
    {
        private bool initialized;
        private bool sceneInitialized;
        private MelonPreferences_Entry<bool> enabledPreference;
        private float nextEnableRetry;

        public override void OnInitializeMelon()
        {
            try
            {
                var category = MelonPreferences.CreateCategory("SpectreReplay", "Spectre Replay");
                enabledPreference = category.CreateEntry("Enabled", true, "Enable Spectre Replay");

                string loaderDirectory = Path.GetDirectoryName(typeof(SpectreReplayMelon).Assembly.Location);
                string dataDirectory = Path.Combine(loaderDirectory, "SpectreReplay");
                try { MigrateLegacyDataDirectory(loaderDirectory, dataDirectory); }
                catch (Exception migrationError)
                {
                    MelonLogger.Warning("[SpectreReplay] Could not migrate legacy data directory: " + migrationError);
                }
                var host = new MelonHost(dataDirectory);
                initialized = Main.Initialize(host);
            }
            catch (Exception ex)
            {
                MelonLogger.Error("[SpectreReplay] MelonLoader initialization failed: " + ex);
                initialized = false;
            }
        }

        public override void OnSceneWasInitialized(int buildIndex, string sceneName)
        {
            sceneInitialized = true;
            if (initialized && enabledPreference != null && enabledPreference.Value && !Main.IsEnabled)
                TryEnable();
        }

        public override void OnUpdate()
        {
            if (!initialized || !sceneInitialized || enabledPreference == null) return;

            if (enabledPreference.Value)
            {
                if (!Main.IsEnabled && UnityEngine.Time.realtimeSinceStartup >= nextEnableRetry)
                    TryEnable();
                return;
            }

            if (!Main.IsEnabled) return;
            if (!Main.SetEnabled(false))
            {
                enabledPreference.Value = true;
                MelonPreferences.Save();
                MelonLogger.Warning("[SpectreReplay] The current editor state prevented disabling the mod. It remains enabled.");
            }
        }

        public override void OnDeinitializeMelon()
        {
            if (!initialized) return;
            try
            {
                if (!Main.ShutdownForMelonUnload())
                    MelonLogger.Error("[SpectreReplay] MelonLoader cannot cancel unregister and the emergency save guard could not be confirmed. Avoid saving the currently edited level.");
            }
            catch (Exception ex)
            {
                MelonLogger.Error("[SpectreReplay] Forced shutdown failed during MelonLoader unregister: " + ex);
            }
            finally
            {
                initialized = false;
            }
        }

        private void TryEnable()
        {
            nextEnableRetry = UnityEngine.Time.realtimeSinceStartup + 5f;
            if (!Main.SetEnabled(true))
                MelonLogger.Warning("[SpectreReplay] Enable failed. The loader will retry shortly.");
        }

        private static void MigrateLegacyDataDirectory(string loaderDirectory, string dataDirectory)
        {
            string legacyRoot = Path.GetFullPath(Path.Combine(loaderDirectory, "SpectreReplay-melon"));
            string dataRoot = Path.GetFullPath(dataDirectory);
            string legacyPrefix = legacyRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (string.Equals(legacyRoot, dataRoot, StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(legacyRoot)) return;

            Directory.CreateDirectory(dataRoot);
            int copied = 0;
            int keptExisting = 0;
            foreach (string sourceFile in Directory.GetFiles(legacyRoot, "*", SearchOption.AllDirectories))
            {
                string fullSource = Path.GetFullPath(sourceFile);
                string relativePath = fullSource.Substring(legacyPrefix.Length);
                if (IsLegacyLoaderBinary(relativePath)) continue;

                string destination = Path.Combine(dataRoot, relativePath);
                if (File.Exists(destination))
                {
                    keptExisting++;
                    continue;
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    File.Move(fullSource, destination);
                    copied++;
                }
                catch (Exception copyError)
                {
                    MelonLogger.Warning("[SpectreReplay] Could not migrate " + relativePath + ": " + copyError.Message);
                }
            }

            MelonLogger.Msg("[SpectreReplay] Legacy data migration moved " + copied + " file(s) to " + dataRoot
                + (keptExisting > 0 ? " and kept " + keptExisting + " existing file(s) unchanged." : "."));
        }

        private static bool IsLegacyLoaderBinary(string relativePath)
        {
            if (relativePath.IndexOf(Path.DirectorySeparatorChar) >= 0
                || relativePath.IndexOf(Path.AltDirectorySeparatorChar) >= 0) return false;

            return string.Equals(relativePath, "SpectreReplay.dll", StringComparison.OrdinalIgnoreCase)
                || string.Equals(relativePath, "SpectreReplay.Loader.Melon.dll", StringComparison.OrdinalIgnoreCase)
                || string.Equals(relativePath, "SpectreReplay.pdb", StringComparison.OrdinalIgnoreCase)
                || string.Equals(relativePath, "SpectreReplay.Loader.Melon.pdb", StringComparison.OrdinalIgnoreCase)
                || relativePath.StartsWith("SpectreReplay.dll.", StringComparison.OrdinalIgnoreCase)
                || relativePath.StartsWith("SpectreReplay.Loader.Melon.dll.", StringComparison.OrdinalIgnoreCase)
                || relativePath.StartsWith("SpectreReplay.pdb.", StringComparison.OrdinalIgnoreCase)
                || relativePath.StartsWith("SpectreReplay.Loader.Melon.pdb.", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed class MelonHost : IModLoaderHost
    {
        private const string ModId = "com.spectre.replay";
        private readonly string path;

        internal MelonHost(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                throw new InvalidOperationException("MelonLoader did not provide a plugin assembly directory.");
            path = System.IO.Path.GetFullPath(directory);
            Directory.CreateDirectory(path);
        }

        public string LoaderName => "MelonLoader";
        public string Id => ModId;
        public string Name => "Spectre Replay";
        public string Author => "HitMargin";
        public string Path => path;
        public string HomePage => "https://github.com/adofaiex/SpectreReplay";
        public Version CurrentVersion => new Version("0.3.10");
        public bool HasNativeSettingsWindow => false;
        public bool NativeSettingsWindowOpen => false;
        public ModUpdateStatus UpdateStatus => null;

        public string[] LoadedMods
        {
            get
            {
                try
                {
                    return MelonMod.RegisteredMelons.Select(mod =>
                    {
                        var info = mod.Info;
                        return "[" + (info.Name ?? "?") + "] v" + (info.Version ?? "?")
                            + " by " + (info.Author ?? "?") + " : Enabled";
                    }).ToArray();
                }
                catch (Exception ex)
                {
                    LogWarning("[SpectreReplay] Could not read the MelonLoader mod list: " + ex.Message);
                    return Array.Empty<string>();
                }
            }
        }

        public void SetNativeSettingsWindowOpen(bool open) { }
        public void BindCallbacks(ModLoaderCallbacks callbacks) { }
        public void Log(string message) => MelonLogger.Msg(message);
        public void LogWarning(string message) => MelonLogger.Warning(message);
        public void LogError(string message) => MelonLogger.Error(message);
    }
}
