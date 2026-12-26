using System;
using System.IO;
using System.Linq;
using System.Reflection;
using MelonLoader;
using SpectreReplay.Loader;

[assembly: MelonInfo(typeof(SpectreReplay.Loader.Melon.SpectreReplayMelon), "Spectre Replay", "0.3.13", "HitMargin")]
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
            if (initialized) return;
            try
            {
                var category = MelonPreferences.CreateCategory("SpectreReplay", "Spectre Replay");
                // Melon preferences survive unregister. A new instance may also miss the
                // scene callback that was delivered to its predecessor.
                var existing = category.GetEntry<bool>("Enabled");
                enabledPreference = existing ?? category.CreateEntry("Enabled", true, "Enable Spectre Replay");
                sceneInitialized = existing != null && UnityEngine.SceneManagement.SceneManager.GetActiveScene().isLoaded;
                nextEnableRetry = 0f;

                string loaderDirectory = Path.GetDirectoryName(typeof(SpectreReplayMelon).Assembly.Location);
                string dataDirectory = Path.Combine(loaderDirectory, "SpectreReplay");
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
            if (initialized && enabledPreference != null && enabledPreference.Value && !Main.IsEnabled && !Main.CleanupPending)
                TryEnable();
        }

        public override void OnUpdate()
        {
            if (!initialized || !sceneInitialized || enabledPreference == null) return;

            if (Main.CleanupPending)
            {
                if (UnityEngine.Time.realtimeSinceStartup < nextEnableRetry) return;
                if (!Main.RetryPendingCleanup())
                {
                    nextEnableRetry = UnityEngine.Time.realtimeSinceStartup + 5f;
                    return;
                }
                nextEnableRetry = 0f;
            }

            if (enabledPreference.Value)
            {
                if (!Main.IsEnabled && UnityEngine.Time.realtimeSinceStartup >= nextEnableRetry)
                    TryEnable();
                return;
            }

            if (!Main.IsEnabled) return;
            if (!Main.SetEnabled(false))
            {
                // A partial teardown has already stopped services. Keep the user's
                // disabled preference while cleanup retries, even across restarts.
                if (Main.CleanupPending)
                {
                    nextEnableRetry = UnityEngine.Time.realtimeSinceStartup + 5f;
                    return;
                }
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
                    MelonLogger.Error("[SpectreReplay] MelonLoader cannot cancel unregister and cleanup or save protection could not be confirmed. Avoid saving the currently edited level.");
            }
            catch (Exception ex)
            {
                MelonLogger.Error("[SpectreReplay] Forced shutdown failed during MelonLoader unregister: " + ex);
            }
            finally
            {
                initialized = false;
                sceneInitialized = false;
                enabledPreference = null;
            }
        }

        private void TryEnable()
        {
            nextEnableRetry = UnityEngine.Time.realtimeSinceStartup + 5f;
            if (!Main.SetEnabled(true))
                MelonLogger.Warning("[SpectreReplay] Enable failed. The loader will retry shortly.");
        }
    }

    internal sealed class MelonHost : IModLoaderHost, ILegacyDataHost
    {
        private const string ModId = "com.spectre.replay";
        private string path;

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
        public string LegacyDataDirectory { get; private set; }
        public void MigrateLegacyDataDirectory()
        {
            string legacyRoot = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path), "SpectreReplay-melon");
            bool moved;
            try { moved = LegacyDataMigration.Move(legacyRoot, path, LogWarning); }
            catch
            {
                LegacyDataDirectory = null;
                if (Directory.Exists(legacyRoot)) path = legacyRoot;
                throw;
            }
            LegacyDataDirectory = moved ? legacyRoot : null;
            // Keep old storage active when safety checks or a partial migration reject the move.
            if (!moved && Directory.Exists(legacyRoot)) path = legacyRoot;
        }

        public string HomePage => "https://github.com/adofaiex/SpectreReplay";
        private static Version CurrentVersionValue()
        {
            var info = typeof(SpectreReplayMelon).Assembly
                .GetCustomAttribute<MelonInfoAttribute>();
            if (info == null || !Version.TryParse(info.Version, out var version))
                return new Version(0, 0, 0);
            return version;
        }

        private static readonly Version HostVersion = CurrentVersionValue();
        public Version CurrentVersion => HostVersion;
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
                            + " by " + (info.Author ?? "?")
                            + " : enabled state unknown (registered=" + mod.Registered + ")";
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
