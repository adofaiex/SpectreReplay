using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using SpectreReplay.Loader;
using UnityEngine;
using UnityModManagerNet;
using ModEntry = UnityModManagerNet.UnityModManager.ModEntry;

namespace SpectreReplay.Loader.UMM
{
    public static class UmmEntry
    {
        public static bool Load(ModEntry entry)
        {
            UnityEngine.Debug.Log("[SpectreReplay] UMM Load() 进入");
            if (entry == null) return false;
            return Main.Initialize(new UmmHost(entry));
        }
    }

    internal sealed class UmmHost : IModLoaderHost
    {
        private readonly ModEntry entry;

        internal UmmHost(ModEntry entry)
        {
            this.entry = entry ?? throw new ArgumentNullException(nameof(entry));
        }

        public string LoaderName => "UMM";
        public string Id => entry.Info.Id;
        public string Name => entry.Info.DisplayName;
        public string Author => entry.Info.Author;
        public string Path => System.IO.Path.GetFullPath(entry.Path);
        public string HomePage => entry.Info.HomePage ?? "";
        public Version CurrentVersion => entry.Version;
        public bool HasNativeSettingsWindow => true;
        public bool NativeSettingsWindowOpen => UnityModManager.UI.Instance != null
            && UnityModManager.UI.Instance.Opened;

        public ModUpdateStatus UpdateStatus => new ModUpdateStatus
        {
            Current = entry.Version,
            Latest = entry.NewestVersion,
            CheckPerformed = LastUpdateCheckSeen()
        };

        public string[] LoadedMods
        {
            get
            {
                try
                {
                    var mods = UnityModManager.modEntries;
                    if (mods == null) return Array.Empty<string>();
                    return mods.Where(mod => mod != null).Select(FormatMod).ToArray();
                }
                catch (Exception ex)
                {
                    LogWarning("[SpectreReplay] 读取 UMM 模组列表失败：" + ex.Message);
                    return Array.Empty<string>();
                }
            }
        }

        public void SetNativeSettingsWindowOpen(bool open)
        {
            var manager = UnityModManager.UI.Instance;
            if (manager != null && manager.Opened != open) manager.ToggleWindow(open);
        }

        public void BindCallbacks(ModLoaderCallbacks callbacks)
        {
            if (callbacks == null) throw new ArgumentNullException(nameof(callbacks));
            entry.OnToggle = (mod, enabled) => callbacks.Toggle != null && callbacks.Toggle(enabled);
            entry.OnGUI = mod => callbacks.SettingsGUI?.Invoke();
            entry.OnShowGUI = mod => callbacks.SettingsShown?.Invoke();
            entry.OnHideGUI = mod => callbacks.SettingsHidden?.Invoke();
            entry.OnSaveGUI = mod => callbacks.SettingsSaved?.Invoke();
        }

        public void Log(string message)
        {
            try { entry.Logger?.Log(message); } catch { }
            Debug.Log(message);
        }

        public void LogWarning(string message)
        {
            try { entry.Logger?.Log(message); } catch { }
            Debug.LogWarning(message);
        }

        public void LogError(string message)
        {
            try { entry.Logger?.Log(message); } catch { }
            Debug.LogError(message);
        }

        private static string FormatMod(ModEntry mod)
        {
            try
            {
                return "[" + mod.Info.Id + "] " + mod.Info.DisplayName + " v" + mod.Info.Version
                    + " by " + mod.Info.Author + " : " + (mod.Active ? "Enabled" : "Disabled");
            }
            catch
            {
                return "[?] " + (mod.Info != null ? mod.Info.Id : "?");
            }
        }

        private static bool LastUpdateCheckSeen()
        {
            try
            {
                var umm = typeof(UnityModManager);
                var property = umm.GetProperty("Params", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                object parameters = property != null ? property.GetValue(null, null) : null;
                if (parameters == null) return false;
                var field = parameters.GetType().GetField("LastUpdateCheck",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return field != null && field.GetValue(parameters) is DateTime checkedAt && checkedAt.Year > 2000;
            }
            catch { return false; }
        }
    }
}
