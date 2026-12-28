using System;
using System.IO;
using System.Threading.Tasks;
using SpectreReplay.Features.Replay;
using SpectreReplay.Ui;
using UnityEngine;
using UnityFileDialog;
using static SpectreReplay.Settings;

namespace SpectreReplay.Pages;

internal static partial class Pages
{
    // 保留旧配置中段落轴 0、自定义 4 的编号。
    private static readonly string[] SoundLabels = { "keysound.tactile", "keysound.blue", "keysound.thock",
        "keysound.membrane", "keysound.custom", "keysound.red", "keysound.black" };
    private static bool CanPreview => !SpectreState.is_recording && !Features.VideoRender.VideoRender.ReplayInputInUse && !KeySoundCapture.Active;
    private static bool CanSample => CanPreview && !SpectreState.is_playing;
    private static int _soundPickVersion;
    private static string _soundDirectory;
    private static string _newSoundProfile = "";
    private static Task<string> _waveExport;

    internal static void DrawKeySounds()
    {
        Gui.Section("page.keysound", Gui.SettingsAccent, () =>
        {
            string[] modes = { Loc.T("keysound.off"), Loc.T("keysound.auto"), Loc.T("keysound.always") };
            OnGui.RowDropdown("keysound.mode", modes, KeySoundMode, n =>
            {
                KeySoundMode = n;
                KeySoundPlayer.RefreshPlayback();
                CommitSound();
            });
            string[] names = KeySoundProfiles.Names;
            string[] labels = Array.ConvertAll(names, name => name.Length == 0 ? Loc.T("keysound.default") : name);
            Gui.Dim(!CanSample, () => OnGui.RowDropdown("keysound.profile", labels,
                Array.IndexOf(names, KeySoundProfiles.Name), i => ChangeProfile(() => KeySoundProfiles.Select(names[i]))));
            Gui.Dim(KeySoundCapture.Active, () => OnGui.RowDropdown("keysound.style", Array.ConvertAll(SoundLabels, Loc.T),
                KeySoundStyle, n => { KeySoundPlayer.StopPreview(); KeySoundStyle = n; CommitSound(); }));
            OnGui.RowSlider("keysound.offset", KeySoundOffsetMs, -500, 500,
                n => Mathf.RoundToInt(n).ToString("+0;-0;0") + " ms",
                n => { KeySoundOffsetMs = Mathf.RoundToInt(n); CommitSound(); });
            OnGui.RowSlider("keysound.volume", KeySoundVolume, 0, 100, Percent, n =>
            {
                KeySoundVolume = Mathf.RoundToInt(n);
                KeySoundPlayer.RefreshPlayback();
                CommitSound();
            });
            OnGui.RowSlider("keysound.strength", KeySoundStrength, 0, 100, Percent,
                n => { KeySoundStrength = Mathf.RoundToInt(n); CommitSound(); });
            OnGui.RowSlider("keysound.dynamics", KeySoundDynamics, 0, 100, Percent,
                n => { KeySoundDynamics = Mathf.RoundToInt(n); CommitSound(); });
            OnGui.RowSlider("keysound.recovery", KeySoundRecoveryMs, 10, 1000, n => Mathf.RoundToInt(n) + " ms",
                n => { KeySoundRecoveryMs = Mathf.RoundToInt(n); CommitSound(); });
            OnGui.RowSlider("keysound.release", KeySoundRelease, 0, 100, Percent,
                n => { KeySoundRelease = Mathf.RoundToInt(n); CommitSound(); });
            OnGui.RowSlider("keysound.interval", KeySoundInterval, 35, 450, n => Mathf.RoundToInt(n) + " ms",
                n => { KeySoundInterval = Mathf.RoundToInt(n); CommitSound(); });
            if (!Gui.ModernMode) OnGui.Button("keysound.preview", PreviewKeySounds, true, CanPreview);
            DrawSimulatedExport();
        });
        Gui.Section("keysound.library", Gui.SettingsAccent, () =>
        {
            OnGui.RowTextField("keysound.name", _newSoundProfile, value => _newSoundProfile = value);
            Gui.Dim(!CanSample, () => OnGui.Button("keysound.create", () =>
                ChangeProfile(() => KeySoundProfiles.Create(_newSoundProfile.Trim())), false, CanSample));
            DrawSoundFolder();
            DrawSamples();
        });

        static string Percent(float n) => Mathf.RoundToInt(n) + " %";
    }

    private static void DrawSimulatedExport()
    {
        if (!SpectreState.PlayMode || SpectreState.data?.KeyEvents?.Count is not > 0) return;
        OnGui.Button("keysound.export", ExportSimulatedSound, false, CanPreview && _waveExport?.IsCompleted != false);
        OnGui.Note("keysound.export.tip");
    }

    private static void ExportSimulatedSound()
    {
        if (_waveExport?.IsCompleted == false) return;
        if (string.IsNullOrWhiteSpace(SavePath))
        {
            Status.Warn("playback.keybd.export.fail", Loc.T("playback.keybd.export.nodir"));
            return;
        }
        try
        {
            var job = new KeySoundWaveExport(SpectreState.data, SavePath);
            _waveExport = Task.Run(job.Write);
            _waveExport.ContinueWith(task => MainThread.Run(() =>
            {
                if (task.IsFaulted) WaveExportFailed(task.Exception.GetBaseException());
                else if (task.Result == null) Status.Warn("keysound.export.silent");
                else Status.Say("playback.keybd.export.ok", task.Result);
            }), TaskScheduler.Default);
        }
        catch (Exception ex) { WaveExportFailed(ex); }
    }

    private static void WaveExportFailed(Exception ex)
    {
        Debug.LogWarning("[SpectreReplay] Keyboard WAV: " + ex);
        Status.Warn("playback.keybd.export.fail", Loc.T("playback.keybd.export.writefail"));
    }

    private static void CommitSound()
    {
        KeySoundProfiles.Dirty = true;
        Commit();
    }

    private static void SaveSoundChanges(bool restored = false)
    {
        try { KeySoundProfiles.SaveChanges(restored); }
        catch (Exception ex) { SoundProfileError(ex); }
    }

    private static void SoundProfileError(Exception ex)
    {
        Debug.LogWarning("[SpectreReplay] Keyboard profile: " + ex.Message);
        Status.Warn("keysound.profile.error");
    }

    private static void ChangeProfile(Action action)
    {
        if (!CanSample) return;
        OnGui.CommitText();
        try
        {
            action();
            _soundPickVersion++;
            _soundDirectory = null;
            _newSoundProfile = "";
            KeySoundPlayer.Stop();
            Commit();
        }
        catch (Exception ex) { SoundProfileError(ex); }
    }

    private static void DrawSoundFolder()
    {
        bool enabled = GUI.enabled;
        try
        {
            if (Gui.ModernMode) Gui.BeginModernRow();
            GUILayout.BeginHorizontal();
            GUILayout.Label(Loc.T("keysound.folder"), Gui.ModernMode ? Gui.ModernTitleStyle : Gui.BoldWrapStyle,
                GUILayout.ExpandWidth(true));
            GUI.enabled = enabled && CanSample;
            if (KeySoundProfiles.Root != KeySoundProfiles.DefaultRoot && SampleButton(Loc.T("keysound.default")))
                ChangeProfile(() => KeySoundProfiles.ChangeRoot(KeySoundProfiles.DefaultRoot));
            if (SampleButton(Loc.T("record.changedir"))) ChooseSoundFolder();
            GUILayout.EndHorizontal();
            GUI.enabled = enabled;
            GUILayout.Label(KeySoundProfiles.Root, Gui.ModernMode ? Gui.ModernDescStyle : Gui.SmallWrapStyle);
            if (Gui.ModernMode) Gui.EndModernRow();
        }
        finally { GUI.enabled = enabled; }
    }

    private static void ChooseSoundFolder()
    {
        OnGui.CommitText();
        int version = ++_soundPickVersion;
        MainThread.Defer(() => PickSoundFolderDeferred(version));
    }

    private static void PickSoundFolderDeferred(int version)
    {
        if (version != _soundPickVersion || !CanSample) return;
        try
        {
            string root = FolderPicker.PickFolder(KeySoundProfiles.Root, Loc.T("keysound.folder"));
            if (version == _soundPickVersion && !string.IsNullOrEmpty(root))
                ChangeProfile(() => KeySoundProfiles.ChangeRoot(root));
        }
        catch (Exception ex) { SoundProfileError(ex); }
    }

    private static bool SampleButton(string label) => GUILayout.Button(label, Gui.ButtonStyle,
        GUILayout.Width(Gui.ButtonW(label, Gui.ButtonStyle, 96f)), GUILayout.Height(32f));

    private static void DrawSamples()
    {
        var bank = KeySoundBank.Custom;
        bool enabled = GUI.enabled;
        try
        {
            if (Gui.ModernMode) Gui.BeginModernRow();
            GUILayout.BeginHorizontal();
            GUILayout.Label(Loc.T("keysound.import"), Gui.ModernMode ? Gui.ModernTitleStyle : Gui.BoldWrapStyle,
                GUILayout.ExpandWidth(true));
            GUI.enabled = enabled && CanSample;
            if (SampleButton(Loc.F("keysound.down", bank?.Press.Length ?? 0))) ChooseSamples(false);
            if (SampleButton(Loc.F("keysound.up", bank?.Release.Length ?? 0))) ChooseSamples(true);
            GUILayout.EndHorizontal();
            GUI.enabled = enabled;
            GUILayout.Label(Loc.T("keysound.import.tip"), Gui.ModernMode ? Gui.ModernDescStyle : Gui.SmallWrapStyle);
            if (Gui.ModernMode) Gui.EndModernRow();

            if (Gui.ModernMode) Gui.BeginModernRow();
            GUILayout.BeginHorizontal();
            bool active = KeySoundCapture.Active;
            string title = active ? Loc.F("keysound.recording", KeySoundCapture.Remaining) : Loc.T("keysound.record");
            GUILayout.Label(title, Gui.ModernMode ? Gui.ModernTitleStyle : Gui.BoldWrapStyle, GUILayout.ExpandWidth(true));
            GUI.enabled = enabled && (active || CanSample);
            if (SampleButton(Loc.T(active ? "keysound.cancel" : "keysound.begin")))
            {
                if (active) KeySoundCapture.Cancel();
                else RecordSamples();
            }
            GUILayout.EndHorizontal();
            GUI.enabled = enabled;
            GUILayout.Label(Loc.T("keysound.record.tip"), Gui.ModernMode ? Gui.ModernDescStyle : Gui.SmallWrapStyle);
            if (Gui.ModernMode) Gui.EndModernRow();
        }
        finally { GUI.enabled = enabled; }
    }

    private static void CancelKeySoundActions()
    {
        _soundPickVersion++;
        KeySoundCapture.Cancel();
        KeySoundPlayer.StopPreview();
    }

    private static void ChooseSamples(bool release)
    {
        OnGui.CommitText();
        KeySoundPlayer.StopPreview();
        int version = ++_soundPickVersion;
        MainThread.Defer(() =>
        {
            if (version != _soundPickVersion || !CanSample) return;
            try
            {
                string title = Loc.T("keysound.import");
                string start = _soundDirectory ?? KeySoundProfiles.Root;
                var paths = FileBrowser.PickFiles(Directory.Exists(start) ? start : Main.Loader.Path, "WAV", new[] { "wav" }, title);
                if (version != _soundPickVersion || !CanSample || paths == null || paths.Length == 0
                    || string.IsNullOrWhiteSpace(paths[0])) return;
                KeySoundBank.Import(paths, release);
                _soundDirectory = Path.GetDirectoryName(paths[0]);
                SelectCustomSound();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpectreReplay] Key sample import: " + ex.Message);
                Status.Warn("keysound.invalid");
            }
        });
    }

    private static void RecordSamples()
    {
        OnGui.CommitText();
        try
        {
            KeySoundCapture.Begin(saved =>
            {
                if (saved) SelectCustomSound();
                else Status.Warn("keysound.retry");
            });
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SpectreReplay] Key sample microphone: " + ex.Message);
            Status.Warn("keysound.mic");
        }
    }

    private static void SelectCustomSound()
    {
        KeySoundPlayer.Stop();
        KeySoundStyle = KeySoundBank.CustomStyle;
        CommitSound();
    }

    internal static void DrawKeySoundFooter(Rect area)
    {
        string action = Loc.T("keysound.preview");
        float width = Mathf.Min(area.width * 0.45f, Gui.ButtonW(action, Gui.PrimaryButtonStyle, 140f));
        var button = new Rect(area.xMax - width, area.y + 4f, width, area.height - 8f);
        string profile = KeySoundProfiles.Name.Length > 0 ? KeySoundProfiles.Name : Loc.T("keysound.default");
        string summary = profile + "   ·   " + Loc.T(SoundLabels[KeySoundStyle]) + "   ·   " + KeySoundInterval + " ms";
        GUI.Label(new Rect(area.x, area.y, area.width - width - 8f, area.height), summary, Gui.LabelStyle);
        bool enabled = GUI.enabled;
        try
        {
            GUI.enabled = enabled && CanPreview;
            if (GUI.Button(button, action, Gui.PrimaryButtonStyle)) PreviewKeySounds();
        }
        finally { GUI.enabled = enabled; }
    }

    private static void PreviewKeySounds()
    {
        OnGui.CommitText();
        try { KeySoundPlayer.Preview(); }
        catch (Exception ex)
        {
            Debug.LogException(ex);
            Status.Warn("keysound.failed");
        }
    }
}
