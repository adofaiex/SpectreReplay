using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// 用可控的 Unity 时钟、环形缓冲和播放源驱动实际录制线程、播放同步与误差分析。
internal static class ReplayFixCheck
{
    internal static int Run()
    {
        string Read(string path) => SrcUtil.Read(Driver.ProjectDir, path);
        string Method(string file, string name) => CSharpSyntaxTree.ParseText(Read(file)).GetRoot()
            .DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == name).ToString();
        const string patches = "Features/Replay/Patches/Patch_Playback.cs";
        const string player = "Features/Replay/Runtime/ReplayPlayer.cs";
        var members = CSharpSyntaxTree.ParseText(Read(patches)).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.Text == "Patch_PlayerControlUpdate").Members;
        var control = members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "Postfix").Body.Statements;
        // 保留实际收尾判断与下一帧的早退分支，跳过需要完整游戏关卡的命中推进。
        var inactive = control.OfType<IfStatementSyntax>().Single(i => i.Condition.ToString() == "!is_playing");
        var finish = control.SkipWhile(s => !s.ToString().StartsWith("Play_keybd_event("));
        string RecordSlider(string key) => CSharpSyntaxTree.ParseText(Read("Pages/RecordPage.cs")).GetRoot()
            .DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(i => i.Expression.ToString() == "OnGui.RowSlider" && i.ArgumentList.Arguments[0].ToString() == "\"" + key + "\"")
            .ArgumentList.Arguments[5].Expression.ToString();
        string code = Fixture
            .Replace("__FILE_NAME__", Method("Features/Replay/Runtime/ReplayManager.cs", "RemoveInvalidPathChars"))
            .Replace("__FORMAT_SPEED__", Method("Features/Replay/Data/ReplayFileInfo.cs", "FormatSpeed"))
            .Replace("__SIMULATED_EXPORT__", Method("Pages/KeySoundsPage.cs", "DrawSimulatedExport"))
            .Replace("__GLOBAL_VOLUME__", RecordSlider("record.keybd.volume"))
            .Replace("__GLOBAL_OFFSET__", RecordSlider("record.keybd.offset"))
            .Replace("__PLAYBACK_STATE__", Method("Pages/PlaybackPage.cs", "DrawPlaybackState"))
            .Replace("__PREFS_CONTROLS__", Method("Pages/PlaybackPage.cs", "DrawKeybdPrefsControls"))
            .Replace("__CONTROL_END__", inactive + "\n" + string.Join("\n", finish))
            .Replace("__EVENT__", Method(player, "PlayKeyboardEvent"))
            .Replace("__PLAYER_STOP__", Method(player, "Stop"))
            .Replace("__STOP_PLAYING__", Method("State/SpectreState.cs", "StopPlaying"))
            .Replace("__SYNC__", string.Join("\n", members.OfType<FieldDeclarationSyntax>()) + "\n"
                + Method(patches, "SyncKeyboardSound") + "\n" + Method(patches, "RefreshKeyboardTail"))
            .Replace("__PLAY__", Method("State/WavLoader.cs", "Play_keybdsound"))
            .Replace("__STOP__", Method("State/WavLoader.cs", "Stop_keybdsound"))
            .Replace("__WAV_VOLUME__", Method("State/WavLoader.cs", "SetKeyboardVolume"))
            .Replace("__WAV_RESET__", Method("State/WavLoader.cs", "reset"))
            .Replace("__RECORDED_FILTER__", CSharpSyntaxTree.ParseText(Read("State/WavLoader.cs")).GetRoot()
                .DescendantNodes().OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.Text == "RecordedKeybdGain").ToString());
        var sounds = Directory.GetFiles(Path.Combine(Driver.ProjectDir, "Features/Replay/KeySounds"), "*.wav")
            .Select(path => new Microsoft.CodeAnalysis.ResourceDescription("SpectreReplay.KeySounds." + Path.GetFileName(path),
                () => File.OpenRead(path), true));
        return RenderRepairCheck.RunFixtureWithResources("ReplayFix", new[] { typeof(Newtonsoft.Json.Linq.JObject).Assembly.Location }, sounds, code,
            Read("State/AtomicFile.cs"), Read("Features/Replay/Codec/KeybdAudioCodec.cs"),
            Read("Features/Replay/Codec/WavAudioTransform.cs"),
            Read("Features/Replay/Runtime/KeySoundProfiles.cs"),
            Read("Features/Replay/Runtime/KeySoundBank.cs"), Read("Features/Replay/Runtime/KeySoundCapture.cs"),
            Read("State/AudioRecorder.cs"), Read("State/RecordingStop.cs"),
            Read("Features/Replay/Codec/MicrophoneDevicePolicy.cs"), Read("Features/Replay/Codec/StableHash.cs"),
            Read("Features/Replay/Data/ReplayData.cs"), Read("Features/Replay/Data/KeybdPrefs.cs"),
            Read("Features/Replay/Data/KeybdAudioBlob.cs"), Read("Features/Replay/Data/HitSnapshot.cs"),
            Read("Features/Replay/Data/keyEvent.cs"), Read("Features/Replay/Data/CursorSample.cs"),
            Read("Features/Replay/Runtime/KeySoundSynth.cs"), Read("Features/Replay/Runtime/KeySoundPlayer.cs"),
            Read("Features/Replay/Runtime/KeySoundWaveExport.cs"),
            Read("Features/Replay/Runtime/ReplayAnalyzer.cs"));
    }

    private const string Fixture = """
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using SpectreReplay;
using SpectreReplay.Features.Compat;
using SpectreReplay.Features.Replay;
using UnityEngine;
using Object = UnityEngine.Object;
using static SpectreReplay.SpectreState;
using Features = SpectreReplay.Features;
using VideoRender = SpectreReplay.Features.VideoRender.VideoRender;

public static class RenderRepairFixture_ReplayFix
{
    static readonly List<string> results = new();
    static void Check(bool ok, string message) => results.Add((ok ? "✓ " : "✗ ") + message);
    static bool Near(double a, double b) => Math.Abs(a - b) < 0.0001;

    public static string[] Run()
    {
        CheckMicrophone();
        CheckPlayback();
        CheckEndOfPlayback();
        CheckRecordedVolume();
        CheckAnalyzer();
        CheckKeySounds();
        return results.ToArray();
    }

    static void CheckMicrophone()
    {
        string root = Directory.CreateTempSubdirectory("ReplayMic-").FullName;
        string temp = Path.Combine(root, "tmp.wav");
        var mic = AudioRecorder.Instance;
        var update = typeof(AudioRecorder).GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance);
        void Frame(int position)
        {
            Microphone.position = position;
            update.Invoke(mic, null);
        }
        void DrainCleanup()
        {
            if (!mic.IsCleanupPending) return;
            // 磁盘忙时录音线程会在 StopRecording 返回后才封头。模拟 Unity 的下一帧回收。
            var cleanup = GameObject.AudioCleanup;
            var tick = cleanup.GetType().GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (mic.IsCleanupPending)
            {
                if (elapsed.Elapsed.TotalSeconds > 30) throw new TimeoutException("Microphone cleanup timed out");
                System.Threading.Thread.Sleep(1);
                tick.Invoke(cleanup, null);
            }
        }
        string StopAndWait()
        {
            string hash = mic.StopRecording();
            if (!mic.IsCleanupPending) return hash;
            DrainCleanup();
            return mic.LastStop.Hash;
        }
        try
        {
            mic.startMicrophone("demo");
            Microphone.position = 1000;
            bool started = mic.StartRecording(temp, "demo");
            Frame(5410);
            Microphone.position = 45100;
            string hash = StopAndWait();
            string owned = mic.LastStop.AudioPath;
            Check(started && AudioClip.first == 1000 && new FileInfo(owned).Length == 44 + 44100 * 2
                && AudioRecorder.VerifyAudioFile(owned, hash) && !Microphone.active,
                "RFIX06 预热从样本 1000 起录，首帧间隔 100 ms 仍写满一秒并释放设备");

            Microphone.position = 440960;
            AudioClip.first = -1;
            mic.StartRecording(temp, "demo");
            Microphone.position = 80;
            StopAndWait();
            Check(AudioClip.first == 440960 && new FileInfo(mic.LastStop.AudioPath).Length == 44 + 120 * 2,
                "RFIX06 下一局首帧内停录跨环形缓冲末尾仍保留全部样本");

            data = new ReplayData { KeybdSoundStartTick = 0, KeybdSoundRequested = true };
            is_recording = true;
            Microphone.position = 0;
            mic.StartRecording(temp, "demo");
            Frame(11025);
            Settings.KeybdSoundRecordActive = false;
            Frame(11025);
            DrainCleanup();
            Frame(33075);
            bool off = !mic.IsRecording && !Microphone.active && data.KeybdSoundStartTick == null && !data.KeybdSoundRequested
                && Directory.GetFiles(root).Length == 0;
            Settings.KeybdSoundRecordActive = true;
            bool restarted = mic.StartRecording(temp, "demo");
            Microphone.position = 44100;
            StopAndWait();
            byte[] pcm = File.ReadAllBytes(mic.LastStop.AudioPath);
            bool clean = pcm.Length == 44 + 11025 * 2;
            for (int i = 44; clean && i < pcm.Length; i += 2) clean &= BitConverter.ToInt16(pcm, i) > 0;
            Check(off && restarted && clean, "RFIX01 关闭立即释放设备并清除旧时间戳，重新起录不含关闭区间的标记");

            mic.LastStop.SaveQueued = true;
            AudioRecorder.StopAllMicrophones();
            bool kept = File.Exists(mic.LastStop.AudioPath);
            mic.LastStop.SaveQueued = false;
            AudioRecorder.StopAllMicrophones();
            Check(kept && Directory.GetFiles(root).Length == 0, "RFIX05 退出仅清理未认领的独占 WAV");

            Microphone.position = 0;
            int failedReads = AudioClip.FailedReads;
            AudioClip.FailGetData = true;
            bool faultStarted = mic.StartRecording(temp, "demo");
            Frame(4096);
            string failedHash = StopAndWait();
            var failedTake = mic.LastStop;
            var faultField = typeof(AudioRecorder).GetField("processingFailed", BindingFlags.NonPublic | BindingFlags.Instance);
            bool discardedFailure = faultStarted && AudioClip.FailedReads > failedReads
                && (bool)faultField.GetValue(mic) && !mic.IsRecording && !mic.IsCleanupPending
                && failedTake.IsCompleted && failedHash == null && failedTake.Hash == null
                && failedTake.AudioPath == null && !File.Exists(temp)
                && Directory.GetFiles(root).Length == 0 && !Microphone.active;
            AudioClip.FailGetData = false;
            Microphone.position = 0;
            bool healthyStarted = mic.StartRecording(temp, "demo");
            Frame(4096);
            Microphone.position = 8192;
            string healthyHash = StopAndWait();
            string healthyPath = mic.LastStop.AudioPath;
            bool healthyAfterFailure = healthyStarted && !(bool)faultField.GetValue(mic)
                && mic.LastStop.IsCompleted && !string.IsNullOrEmpty(healthyHash)
                && !string.IsNullOrEmpty(healthyPath) && File.Exists(healthyPath)
                && new FileInfo(healthyPath).Length == 44 + 8192 * 2
                && AudioRecorder.VerifyAudioFile(healthyPath, healthyHash) && !Microphone.active;
            Check(discardedFailure && healthyAfterFailure,
                "AUDIT-GETDATA-FALSE 读样本返回 false 进入失败态、空哈希、删除 WAV 并释放设备，下一局健康录音可完成");
            AudioRecorder.StopAllMicrophones();

            Microphone.position = -1;
            Check(!mic.StartRecording(temp, "demo") && !Microphone.active && !File.Exists(temp),
                "RFIX06 无效起点不启动录音、不占用设备");

            // 设备已在录制，录音器却没有可读的 clip。失败时必须释放设备，下一次才能重新打开。
            Microphone.position = 0;
            Microphone.active = true;
            bool released = !mic.StartRecording(temp, "demo") && !Microphone.active;
            bool retry = mic.StartRecording(temp, "demo");
            Check(released && retry && mic.IsRecording, "RFIX06R 缺少录音 clip 时释放麦克风并允许再次起录");
            if (retry)
            {
                Microphone.position = 2048;
                is_recording = false;
                data.KeybdSoundStartTick = 0.75;
                data.KeybdSoundFileName = "pending.wav";
                data.KeybdSoundHash = StopAndWait();
                var stopped = data.KeybdSoundStop = mic.LastStop;
                string pending = stopped.AudioPath;
                stopped.SaveQueued = true;
                Settings.KeybdSoundRecordActive = false;
                AudioRecorder.DisableKeyboardRecording();
                bool claimed = File.Exists(pending) && data.KeybdSoundStop == stopped
                    && data.KeybdSoundHash == stopped.Hash && data.KeybdSoundStartTick == 0.75;
                stopped.SaveQueued = false;
                AudioRecorder.DisableKeyboardRecording();
                Check(claimed && !File.Exists(pending) && stopped.AudioPath == null
                    && data.KeybdSoundStop == null && data.KeybdSoundHash == null
                    && data.KeybdSoundFileName == null && data.KeybdSoundStartTick == null,
                    "RFIX01R 停录后关闭开关保留已排队录音，清除待保存 WAV 与回放引用");
            }
        }
        finally
        {
            AudioClip.FailGetData = false;
            AudioRecorder.StopAllMicrophones();
            DrainCleanup();
            Directory.Delete(root, true);
        }
    }

    static class Patch_PlayerControlUpdate
    {
        __SYNC__
        public static void Sync() => SyncKeyboardSound();
        public static void ControlFrame()
        {
            var hitSnapshots = data.HitSnapshots;
            __CONTROL_END__
        }
    }

    static class ReplayPlayer
    {
        static bool _mirrorUsedThisPlayback, IgnoreMarkFail;
        static bool? CachedNoFail;
        static Difficulty? CachedDifficulty;
        static byte[] CurrKeyState = new byte[256];
        static void ReleaseLeakedKey(ushort key) { }
        static bool IsExtendedKey(ushort key) => false;
        static void SyncEditorNoFailButton() { }
        static void SyncDifficultyLabel() { }
        static double CurrentSongPosition(scrConductor c, out bool ready) { ready = true; return c.songposition_minusi; }
        static void PumpInput(double time, scrConductor c) => KeyEventIndex = data.KeyEvents.Count;
        __PLAYER_STOP__
        __EVENT__
    }
    static class ManagedInput
    {
        public static bool held;
        public static List<ushort> SnapshotHeld(bool includePendingReleases) => new();
        public static void Clear() => held = false;
    }
    static class KeyboardSimulation
    {
        public struct INPUT { }
        public static INPUT MakeInput(byte key, bool pressed, bool extended) => default;
        public static void SendInputs(List<INPUT> inputs) { }
    }
    class scrController { public static scrController instance = new(); public bool noFail; }
    static class Persistence { public static int hitMarginLimit; }
    static class ReplayInputBridge { public static void Shutdown() { } }
    static class QuartzLiveBridge { public static void Shutdown() { } }
    static class SpectreAPI { public static int stops; public static void RaisePlaybackStopped() => stops++; }
    static class LocalizationManager { public static string GetLocalizedText(string key) => key; }
    static class PlayActions {
        public static void StopRecording() { }
        __STOP_PLAYING__
    }
    // 直接驱动回放页的分支和控件回调，避免直接调用内部 Stop 掩盖按钮消失。
    static class PlaybackPage
    {
        const bool PlayMode = true;
        static string _loadedPath;
        static int KeybdSoundVolume { get => Settings.KeybdSoundVolume; set => Settings.KeybdSoundVolume = value; }
        static int MicrophoneOffset { get => Settings.MicrophoneOffset; set => Settings.MicrophoneOffset = value; }
        static void Commit() { }
        public static readonly Action<float> GlobalVolume = __GLOBAL_VOLUME__;
        public static readonly Action<float> GlobalOffset = __GLOBAL_OFFSET__;
        static string action;
        static float value;
        static bool stopVisible;

        public static bool Draw(string key, float setting = 0)
        {
            action = key;
            value = setting;
            stopVisible = false;
            DrawPlaybackState();
            return stopVisible;
        }

        __PLAYBACK_STATE__
        __PREFS_CONTROLS__
        static void DrawFullRunBadge() { }
        static void DrawUnloadButton() { }
        static void DrawExportKeybdButton() { }
        public static bool ExportRequested;
        static bool CanPreview => true;
        static System.Threading.Tasks.Task<string> _waveExport;
        static void ExportSimulatedSound() => ExportRequested = true;
        __SIMULATED_EXPORT__
        static void DrawArmedHint() { }
        static void DrawTimingSummary() { }
        static void DrawOpenLevelRow() { }
        static void SaveKeybdPrefs() { }
        static class OnGui
        {
            public static void RowSlider(string key, float current, float min, float max, Func<float,string> label, Action<float> apply)
            {
                if (action == key) apply(value);
            }
            public static void Row(string key, bool current, Action<bool> apply)
            {
                if (action == key) apply(value != 0);
            }
            public static void Button(string key, Action apply, bool primary, bool enabled = true)
            {
                if (enabled && action == key) apply();
            }
            public static void Note(string key) { }
        }
        static class Loc
        {
            public static string T(string key) => key;
            public static string F(string key, string arg) => key;
        }
        static class Gui
        {
            public static bool ModernMode;
            public static int LabelStyle, ButtonStyle, BoldStyle, ModernDescStyle, NoteStyle, ModernRowPadX;
            public static float ButtonW(string label, int style, float width) => width;
            public static void Divider() { }
        }
        static class GUILayout
        {
            public static bool Button(string label, int style, params object[] options)
            {
                if (label == "playback.stop") stopVisible = true;
                return action == label;
            }
            public static void Label(string label, int style, params object[] options) { }
            public static void BeginHorizontal() { }
            public static void EndHorizontal() { }
            public static void FlexibleSpace() { }
            public static float Width(float n) => n;
            public static float Height(float n) => n;
            public static bool ExpandWidth(bool expand) => expand;
        }
        record struct Rect(float x, float y, float width, float height);
        static class GUILayoutUtility { public static Rect GetRect(params object[] args) => default; }
        static class GUI { public static void Label(Rect rect, string label, int style) { } }
    }
    static void TriggerMessage(string message) { }
    static void Play_keybd_event(bool flag) => ReplayPlayer.PlayKeyboardEvent(flag);

    static void CheckEndOfPlayback()
    {
        var source = WavLoader.musicSource;
        scrConductor.currentPreset.inputOffset = 0;
        Settings.MicrophoneOffset = 0;
        void Start(float length, double song)
        {
            source.Stop();
            WavLoader.loaded_clip = new AudioClip { length = length };
            data = new ReplayData { KeybdSoundStartTick = 0, KeybdPrefs = new KeybdPrefs { HasOffset = true, OffsetMs = 200 } };
            data.HitSnapshots.Add(new HitSnapshot());
            data.KeyEvents.Add(new KeyEvent { IsPressed = true });
            PlayIndex = 1;
            KeyEventIndex = 0;
            is_playing = HitLocked = ManagedInput.held = true;
            SpectreAPI.stops = 0;
            ADOBase.conductor.songposition_minusi = song;
        }
        foreach (string ending in new[] { "PlayerControl", "Won-before", "Won-after" })
        {
            Start(10, 9.95);
            Patch_PlayerControlUpdate.Sync();
            if (ending == "PlayerControl") Patch_PlayerControlUpdate.ControlFrame();
            else
            {
                if (ending == "Won-before") KeyEventIndex = 1;
                ReplayPlayer.PlayKeyboardEvent(true);
            }
            Patch_PlayerControlUpdate.ControlFrame();
            bool released = !is_playing && !HitLocked && !ManagedInput.held && SpectreAPI.stops == 1;
            source.Advance(0.2f);
            bool tail = source.isPlaying && Near(source.time, 9.95);
            source.Advance(0.051f);
            Check(released && tail && !source.isPlaying,
                $"RFIX09E {ending} 立即归还输入，+200 ms 的末击在 10.15 秒发声并自然结束，释放={released}，尾音={tail}");
        }
        Start(0.08f, 0.05);
        Patch_PlayerControlUpdate.ControlFrame();
        source.Advance(0.1f);
        bool waiting = !source.Audible;
        source.Advance(0.1f);
        bool delayed = source.Audible && Near(source.time, 0.05);
        PlayActions.StopPlaying();
        Check(waiting && delayed && !source.isPlaying && SpectreAPI.stops == 1,
            "RFIX09D 事件结束时尚未起播的 80 ms 短录音准时发声，主动停止可中断尾音");
        Start(10, 9.95);
        Patch_PlayerControlUpdate.Sync();
        PlayActions.StopPlaying();
        Check(!source.isPlaying && !is_playing && !HitLocked, "RFIX09S 手动停止立即停声并释放键盘");

        Start(40, 9.95);
        Patch_PlayerControlUpdate.ControlFrame();
        bool visible = PlaybackPage.Draw("playback.keybd.volume", 30);
        bool adjusted = Near(source.volume, 0.3);
        PlaybackPage.Draw("playback.keybd.mute", 1);
        source.Advance(15);
        bool muted = source.volume == 0 && data.KeybdPrefs.IsMuted;
        PlaybackPage.Draw("playback.keybd.mute", 0);
        bool resumed = Near(source.volume, 0.3) && Near(source.time, 24.75);
        PlaybackPage.Draw("playback.keybd.volume", 0);
        bool silent = source.volume == 0;
        PlaybackPage.Draw("playback.keybd.reset");
        Check(adjusted && muted && resumed && silent && Near(source.volume, 1) && !is_playing,
            $"RFIX09V 结算后尾音响应音量、静音、解除静音和重置，调音={adjusted}，静音={muted}");
        double tailPosition = source.time;
        PlaybackPage.Draw("playback.keybd.volume", 200);
        bool louderTail = source.volume == 1 && RecordedKeybdGain.Boost == 2f
            && data.KeybdPrefs.Volume == 20 && source.isPlaying && Near(source.time, tailPosition);
        PlaybackPage.Draw("playback.keybd.mute", 1);
        bool quietTail = source.volume == 0;
        PlaybackPage.Draw("playback.keybd.mute", 0);
        Check(louderTail && quietTail && RecordedKeybdGain.Boost == 2f && source.volume == 1
            && Near(source.time, tailPosition),
            "RK-VOLUME-TAIL 录音尾音支持200%、静音及恢复，调节音量保留播放进度");
        PlaybackPage.Draw("playback.stop");
        Check(visible && !source.isPlaying && !PlaybackPage.Draw(null) && SpectreAPI.stops == 1,
            "RFIX09U 回放页可停止长尾音且只归还一次输入");
        Start(0.08f, 0.05);
        Patch_PlayerControlUpdate.ControlFrame();
        bool canceled = PlaybackPage.Draw("playback.stop");
        source.Advance(0.2f);
        Check(canceled && !source.isPlaying && SpectreAPI.stops == 1,
            "RFIX09U 回放页可在短录音延迟起播前停止");

        foreach (bool mute in new[] { true, false })
        {
            Start(40, 9.95);
            Patch_PlayerControlUpdate.Sync();
            string control = mute ? "playback.keybd.mute" : "playback.keybd.volume";
            PlaybackPage.Draw(control, mute ? 1 : 0);
            Patch_PlayerControlUpdate.Sync();
            Patch_PlayerControlUpdate.ControlFrame();
            source.Advance(1f);
            bool quiet = !source.isPlaying || source.volume == 0;
            PlaybackPage.Draw(control, mute ? 0 : 100);
            Check(quiet && source.isPlaying && Near(source.time, 10.75) && Near(source.volume, 1)
                && !is_playing && !HitLocked && SpectreAPI.stops == 1,
                $"RFIX09M 末击前静音或归零，结算后恢复当前进度，静音={mute}，位置={source.time}");
        }
        Start(40, 9.95);
        Patch_PlayerControlUpdate.ControlFrame();
        PlaybackPage.Draw("playback.keybd.offset", 500);
        float shifted = source.time;
        source.Advance(1f);
        PlaybackPage.Draw("playback.keybd.reset");
        Check(Near(shifted, 9.45) && Near(source.time, 10.95) && source.isPlaying && !is_playing,
            $"RFIX09O 尾音调整偏移及恢复全局跟随音频时钟，调整后={shifted}，恢复后={source.time}");
        PlaybackPage.GlobalVolume(0);
        source.Advance(1f);
        bool silenced = source.isPlaying && source.volume == 0;
        PlaybackPage.GlobalVolume(80);
        PlaybackPage.GlobalOffset(100);
        bool followed = Near(source.volume, 0.8) && Near(source.time, 12.05);
        PlaybackPage.Draw("playback.keybd.volume", 30);
        PlaybackPage.Draw("playback.keybd.offset", 200);
        PlaybackPage.GlobalVolume(100);
        PlaybackPage.GlobalOffset(0);
        Check(silenced && followed && Near(source.volume, 0.3) && Near(source.time, 11.75),
            $"RFIX09G 录制页直接调整尾音并尊重回放覆盖，归零={silenced}，跟随全局={followed}");

        Start(10, 9.95);
        Patch_PlayerControlUpdate.ControlFrame();
        PlaybackPage.Draw("playback.keybd.offset", -500);
        source.Advance(0.05f);
        bool outsideSilent = source.volume == 0;
        PlaybackPage.Draw("playback.keybd.offset", 200);
        bool sameOffset = source.Audible && Near(source.volume, 1) && Near(source.time, 9.8);
        PlaybackPage.Draw("playback.keybd.offset", -500);
        PlaybackPage.Draw("playback.keybd.offset", 350);
        bool repositioned = source.Audible && Near(source.volume, 1) && Near(source.time, 9.65);
        PlaybackPage.Draw("playback.keybd.offset", -500);
        bool stopped = PlaybackPage.Draw("playback.stop");
        PlaybackPage.Draw("playback.keybd.offset", 500);
        bool stayedStopped = stopped && !source.isPlaying && SpectreAPI.stops == 1;

        Start(10, 9.95);
        Patch_PlayerControlUpdate.ControlFrame();
        PlaybackPage.Draw("playback.keybd.offset", -500);
        WavLoader.loaded_clip = new AudioClip { length = 20 };
        data = new ReplayData { KeybdSoundStartTick = 0 };
        PlaybackPage.Draw("playback.keybd.offset", 500);
        bool oldClipSilent = !source.isPlaying || source.volume == 0;

        Start(10, 9.95);
        Patch_PlayerControlUpdate.ControlFrame();
        PlaybackPage.Draw("playback.keybd.offset", -500);
        source.Advance(0.26f);
        PlaybackPage.Draw("playback.keybd.offset", 500);
        Check(outsideSilent && sameOffset && repositioned && stayedStopped && oldClipSilent && !source.isPlaying,
            $"RFIX09R 尾音偏移越界后可恢复，手动停止或自然播完后不复播，原偏移={sameOffset}，新偏移={repositioned}，停止={stayedStopped}");

        Start(0.08f, 0.05);
        Patch_PlayerControlUpdate.ControlFrame();
        source.Advance(0.05f);
        PlaybackPage.Draw("playback.keybd.offset", 300);
        source.Advance(0.16f);
        bool rescheduled = source.isPlaying && !source.Audible;
        source.Advance(0.06f);
        Check(rescheduled && source.Audible && Near(source.time, 0.02),
            $"RFIX09P 等待起播期间重新排程短录音，仍在等待={rescheduled}，位置={source.time}");
        PlayActions.StopPlaying();
    }

    static void CheckPlayback()
    {
        data = new ReplayData { KeybdSoundStartTick = 0 };
        var source = WavLoader.musicSource;
        var conductor = ADOBase.conductor;
        bool At(double song, double expected)
        {
            conductor.songposition_minusi = song;
            Patch_PlayerControlUpdate.Sync();
            return source.isPlaying && Near(source.time, expected);
        }
        WavLoader.loaded_clip = new AudioClip { length = 0.08f };
        bool shortClip = At(0.01, 0.01) && At(0.075, 0.075);
        At(0.08, 0);
        bool exactEnd = !source.isPlaying;
        WavLoader.loaded_clip = new AudioClip { length = 10 };
        bool tail = At(9.91, 9.91);
        source.Stop();
        source.time = 9.975f;
        bool resume = At(9.99, 9.99);
        At(10, 0);
        Check(shortClip && exactEnd && tail && resume && !source.isPlaying,
            "RFIX09 80 ms 短录音、末 100 ms 和恢复播放均定位到位，到实际结尾才停止");

        Settings.MicrophoneOffset = 65;
        data.KeybdPrefs = new KeybdPrefs { HasOffset = true, OffsetMs = 200 };
        bool delayed = At(1.2, 1);
        data.KeybdPrefs = new KeybdPrefs { HasOffset = true, OffsetMs = -200 };
        bool early = At(0.8, 1);
        scrConductor.currentPreset.inputOffset = 35;
        bool calibrated = At(0.765, 1);
        data.KeybdPrefs = default;
        Check(delayed && early && calibrated && At(0.9, 1),
            "RFIX10 单份偏移 +200/-200 ms 将一秒处的声音移到 1.2/0.8 秒，全局和输入校准各应用一次");
    }

    static void CheckKeySounds()
    {
        const int hz = 48000;
        static KeyEvent Edge(double t, bool down = true, ushort key = 70)
            => new KeyEvent { SongPosition = t, IsPressed = down, KeyCode = key };
        static double Energy(IEnumerable<float> samples) => samples.Sum(f => f * f);
        float[] Play(List<KeyEvent> keys, int style = 0, int strength = 75, int dynamics = 0, int release = 0)
        {
            var output = new float[hz / 2];
            new KeySoundSynth(keys, 0, style, strength, dynamics, release).Mix(output, output.Length, 1, hz, 0, 1, 1);
            return output;
        }
        var single = new List<KeyEvent> { Edge(0), Edge(0.2, false) };
        var levelBank = (KeySoundBank)typeof(KeySoundBank).GetConstructors(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Single()
            .Invoke(new object[] { new[] { Enumerable.Repeat(0.05f, 4800).ToArray() }, Array.Empty<float[]>() });
        var level = new float[512];
        new KeySoundSynth(new[] { Edge(0, key: 32) }, 0, 1, 100, 0, 0, samples: levelBank)
            .Mix(level, level.Length, 1, hz, 0, 1, 1);
        var dense = new float[1024];
        new KeySoundSynth(Enumerable.Range(65, 32).Select(k => Edge(0, key: (ushort)k)).ToArray(),
                0, 1, 100, 0, 0, samples: levelBank)
            .Mix(dense, dense.Length / 2, 2, hz, 0, 1, 1);
        Check(level[128] > 0.08f && level[128] < 0.10f
            && level.Concat(dense).All(f => float.IsFinite(f) && Math.Abs(f) < 1)
            && dense.Any(f => Math.Abs(f) > 0.5f),
            "KS-LEVEL 百分百音量提升轻采样电平，32键叠加仍保留安全峰值");
        var boosted = new float[level.Length];
        new KeySoundSynth(new[] { Edge(0, key: 32) }, 0, 1, 100, 0, 0, samples: levelBank)
            .Mix(boosted, boosted.Length, 1, hz, 0, 1, 2);
        Array.Clear(dense);
        new KeySoundSynth(Enumerable.Range(65, 32).Select(k => Edge(0, key: (ushort)k)).ToArray(),
                0, 1, 100, 0, 0, samples: levelBank)
            .Mix(dense, dense.Length / 2, 2, hz, 0, 1, 2);
        Check(Energy(boosted) > Energy(level) * 3
            && boosted.Concat(dense).All(f => float.IsFinite(f) && Math.Abs(f) < 1),
            "KS-VOLUME-BOOST 200% 实际增加采样能量，32键叠加仍保持软限幅");
        var voices = new[] { 0, 1, 2, 3, 5, 6 }.Select(i => Play(single, style: i)).ToArray();
        Check(voices.All(a => Energy(a) > 0 && a.All(f => float.IsFinite(f) && Math.Abs(f) < 1))
            && voices.Select(a => Energy(a)).Distinct().Count() == 6 && voices[0].SequenceEqual(Play(single))
            && Energy(Play(single, strength: 100)) > Energy(Play(single, strength: 20)) * 2,
            "KS-TONE 六种音色可重现，增大按键力度提升能量");
        var red = KeySoundBank.Get(5);
        var black = KeySoundBank.Get(6);
        Check(new[] { red, black }.All(b => b.Press.Length == 8 && b.Release.Length == 8)
            && Enumerable.Range(0, 8).All(i => !red.Press[i].SequenceEqual(black.Press[i])
                && !red.Release[i].SequenceEqual(black.Release[i]) && !red.Press[i].SequenceEqual(KeySoundBank.Get(0).Press[i])),
            "KS-MX 红轴和黑轴各有八对不同的按下与松开实录");
        var repeat = new List<KeyEvent> { Edge(0), Edge(0.025, false), Edge(0.15) };
        var fixedForce = Play(repeat);
        var softer = Play(repeat, dynamics: 100);
        var differentKey = Play(new List<KeyEvent> { Edge(0), Edge(0.025, false), Edge(0.15, key: 74) }, dynamics: 100);
        Check(Energy(softer.Skip(7200)) < Energy(fixedForce.Skip(7200)) * 0.8
            && Energy(differentKey.Skip(7200)) > Energy(softer.Skip(7200)) * 1.15,
            "KS-FORCE 同键快速连按才减力，零变化时固定力度");
        float forceStart = KeySoundSynth.LinearForce(1f, 1f, 0.0, 0.24);
        float forceMiddle = KeySoundSynth.LinearForce(1f, 1f, 0.12, 0.24);
        float forceEnd = KeySoundSynth.LinearForce(1f, 1f, 0.24, 0.24);
        Check(Near(forceMiddle, (forceStart + forceEnd) * 0.5)
            && Near(KeySoundSynth.LinearForce(0.73f, 0f, 0.0, 0.24), 0.73)
            && Near(forceEnd, 1.0),
            "KS-FORCE-LINEAR 间隔0至240毫秒按直线恢复力度，中点等于两端均值");
        var chord = new List<KeyEvent> { Edge(0), Edge(0, key: 74) };
        var stereo = new float[12000];
        new KeySoundSynth(chord, 0, 1, 75, 0, 0).Mix(stereo, stereo.Length / 2, 2, hz, 0, 1, 1);
        var left = stereo.Where((_, i) => i % 2 == 0).ToArray();
        var right = stereo.Where((_, i) => i % 2 == 1).ToArray();
        double dot = left.Zip(right, (a,b) => a * b).Sum();
        Check(KeySoundBank.Get(1).Press.Length == 8 && KeySoundBank.Get(1).Release.Length == 8
            && !fixedForce.Take(4000).SequenceEqual(fixedForce.Skip(7200).Take(4000))
            && dot / Math.Sqrt(Energy(left) * Energy(right)) < 0.97 && Energy(left.Take(120)) > 0 && Energy(right.Take(120)) > 0,
            "KS-CHORD 连打轮换八组实录，左右双押在同一时间产生不同声道波形");
        var withUp = Play(single, release: 100);
        var resumed = new float[hz / 4];
        new KeySoundSynth(single, 1, 0, 75, 0, 100).Mix(resumed, resumed.Length, 1, hz, 0.18, 1, 1);
        Check(Energy(voices[0].Skip(9600)) == 0 && Energy(withUp.Skip(9600)) > 0
            && resumed.SequenceEqual(withUp.Skip(8640).Take(resumed.Length))
            && Play(new List<KeyEvent> { Edge(0, false), Edge(0.1, key: 65535), Edge(0.2, key: 27) }, release: 90).All(f => f == 0),
            "KS-RELEASE 长按中途跳转保留回弹，零回弹、孤立抬起和无效键保持静音");
        var preview = KeySoundSynth.PreviewKeys(35);
        var slow = KeySoundSynth.PreviewKeys(450);
        Check(preview.Count == 18 && slow.Count == 18 && Near(preview[16].SongPosition, 0.245)
            && Near(slow[16].SongPosition, 3.15) && preview[16].KeyCode == 32 && !preview[17].IsPressed
            && preview[12].SongPosition == preview[13].SongPosition && preview[12].KeyCode != preview[13].KeyCode,
            "KS-PREVIEW 试听间隔决定八组按键时刻并包含双押和空格回弹");

        Settings.key_code_convert[70] = 70;
        Settings.key_code_convert[74] = 74;
        KeyEventIndex = 0;
        Settings.KeySoundMode = 1;
        data = new ReplayData { KeybdSoundStartTick = -0.2 };
        HasKeybdSound = true;
        WavLoader.loaded_clip = new AudioClip { length = 3 };
        ADOBase.conductor.songposition_minusi = 0;
        Patch_PlayerControlUpdate.Sync();
        bool actual = !KeySoundPlayer.UseSynth && WavLoader.musicSource.isPlaying;
        data.KeybdSoundStartTick = 0;
        actual &= !KeySoundPlayer.UseSynth;
        data.KeybdSoundStartTick = double.NaN;
        bool fallback = KeySoundPlayer.UseSynth;
        data.KeybdSoundStartTick = 0;
        Settings.KeySoundMode = 2;
        Patch_PlayerControlUpdate.Sync();
        bool forced = KeySoundPlayer.UseSynth && !WavLoader.musicSource.isPlaying && HasKeybdSound && WavLoader.loaded_clip != null;
        SpectreReplay.Features.VideoRender.VideoRender.Job = new() { UseKeySounds = true };
        Settings.KeySoundMode = 0;
        bool locked = KeySoundPlayer.UseSynth;
        SpectreReplay.Features.VideoRender.VideoRender.Job = null;
        Check(actual && fallback && forced && locked && !KeySoundPlayer.UseSynth,
            "KS-ROUTE 录音优先识别负值与零起点，无效基准补音，强制合成停录音且导出期间固定来源");

        Settings.KeySoundMode = 2;
        data.KeyEvents = new() { Edge(-0.2), Edge(-0.18, false), Edge(-0.16), Edge(-0.15, false), Edge(0.18, key: 74) };
        scrConductor.currentPreset.inputOffset = 100;
        var whole = new float[hz];
        KeySoundPlayer.ForExport(0, -0.6, 2, hz, 2)(whole, hz / 2, 0);
        var mix = KeySoundPlayer.ForExport(0, -0.6, 2, hz, 2);
        var split = new List<float>();
        for (int i = 0; i < hz / 2;)
        {
            int frames = Math.Min(257, hz / 2 - i);
            var block = new float[frames * 2];
            mix(block, frames, i / (double)hz);
            split.AddRange(block);
            i += frames;
        }
        var options = new KeySoundPlayer.ExportSettings();
        SpectreReplay.Features.VideoRender.VideoRender.Job = new() { UseKeySounds = options.Enabled, KeySounds = options };
        Settings.KeySoundOffsetMs = 125;
        Settings.key_code_convert[70] = 0;
        var queued = new float[hz];
        data.KeybdPrefs = new KeybdPrefs { IsMuted = true };
        KeySoundPlayer.ForExport(0, -0.6, 2, hz, 2)(queued, hz / 2, 0);
        SpectreReplay.Features.VideoRender.VideoRender.Job = null;
        Settings.KeySoundOffsetMs = 0;
        Settings.key_code_convert[70] = 70;
        Check(queued.SequenceEqual(whole), "KS-QUEUE 导出沿用入队时的键位、音量和偏移");
        var muted = new float[hz];
        data.KeybdPrefs = new KeybdPrefs { IsMuted = true };
        KeySoundPlayer.ForExport(0, -0.6, 2, hz, 2)(muted, hz / 2, 0);
        Check(whole.Take(9600).All(f => f == 0) && Energy(whole.Skip(9600).Take(20)) > 0
            && whole.SequenceEqual(split) && muted.All(f => f == 0) && KeyEventIndex == 0,
            "KS-EXPORT 负时间与双倍速下补偿一次输入校准，可变分块波形逐样本相同且服从静音");

        data.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 3 };
        data.KeyEvents = new() { Edge(0.12), Edge(0.8, false) };
        scrConductor.currentPreset.inputOffset = 0;
        AudioSettings.dspTime = 0;
        var conductor = new scrConductor();
        KeySoundPlayer.Pump(0, conductor);
        conductor.dspTime = AudioSettings.dspTime = 0.04;
        KeySoundPlayer.Pump(0.04, conductor);
        bool scheduled = AudioSource.Scheduled.Count == 3 && AudioSource.Scheduled.Count(a => a.Energy > 0) == 1
            && Near(AudioSource.Scheduled.Last().Dsp, 0.1) && Near(AudioSource.Scheduled.Last().Source.volume, 0.3);
        conductor.dspTime = AudioSettings.dspTime = 0.16;
        KeySoundPlayer.Pump(0.16, conductor);
        ReplayPlayer.Stop();
        Check(scheduled && AudioSource.Scheduled.Count >= 5 && AudioSource.Scheduled.Skip(3).All(a => a.Energy == 0)
            && AudioSource.Scheduled.All(a => !a.Source.isPlaying) && KeyEventIndex == 0,
            "KS-LIVE 卡顿后不重复已出声的键，停止清空所有排程且未移动回放游标");
        KeySoundPlayer.Dispose();
        CheckSoundOffset();
        CheckSoundVolume();
        CheckWaveExport();
        CheckSamples();
    }

    static void CheckSoundVolume()
    {
        const int hz = 48000;
        int oldVolume = Settings.KeySoundVolume, oldStyle = Settings.KeySoundStyle;
        try
        {
            Settings.KeySoundVolume = 100;
            Settings.KeySoundStyle = 1;
            Settings.KeySoundMode = 2;
            Settings.KeySoundOffsetMs = 0;
            scrConductor.currentPreset.inputOffset = 0;
            KeySoundPlayer.Preview();
            var preview = AudioSource.LastCreated;
            var normalPreview = (float[])preview.clip.Pcm.Clone();
            preview.time = 0.12f;
            Settings.KeySoundVolume = 200;
            KeySoundPlayer.RefreshPlayback();
            bool previewBoosted = preview.clip.Energy > normalPreview.Sum(f => f * f)
                && preview.clip.Pcm.All(f => float.IsFinite(f) && Math.Abs(f) < 1);
            Settings.KeySoundVolume = 100;
            KeySoundPlayer.RefreshPlayback();
            Check(previewBoosted && preview.clip.Pcm.SequenceEqual(normalPreview) && preview.volume == 1f
                && Near(preview.time, 0.12) && preview.isPlaying,
                "KS-VOLUME-PREVIEW 试听支持100↔200，恢复原采样且播放进度不重置");
            KeySoundPlayer.Stop();
            AudioSource.Scheduled.Clear();
            AudioSettings.dspTime = 0;
            KeyEventIndex = 0;
            data = new ReplayData { KeyEvents = new() {
                new KeyEvent { KeyCode = 70, IsPressed = true, SongPosition = 0.02 },
                new KeyEvent { KeyCode = 70, SongPosition = 0.04 }
            } };
            var conductor = new scrConductor();
            conductor.song.pitch = 1;
            KeySoundPlayer.Pump(0, conductor);
            var active = AudioSource.Scheduled.First(s => s.Energy > 0).Source;
            var normal = (float[])active.clip.Pcm.Clone();
            active.time = 0.01f;
            int count = AudioSource.Scheduled.Count;
            var exportNormal = KeySoundPlayer.ForExport(0, 0, 1, hz, 2);
            Settings.KeySoundVolume = 200;
            KeySoundPlayer.RefreshPlayback();
            var loud = (float[])active.clip.Pcm.Clone();
            var exportLoud = KeySoundPlayer.ForExport(0, 0, 1, hz, 2);
            Settings.KeySoundVolume = 50;
            KeySoundPlayer.RefreshPlayback();
            bool restored = active.clip.Pcm.SequenceEqual(normal) && active.volume == 0.5f;
            Settings.KeySoundVolume = 200;
            KeySoundPlayer.RefreshPlayback();
            Check(restored && active.clip.Pcm.SequenceEqual(loud) && loud.Sum(f => f * f) > normal.Sum(f => f * f)
                && active.volume == 1f && active.isPlaying && Near(active.time, 0.01)
                && AudioSource.Scheduled.Count == count,
                "KS-VOLUME-LIVE 回放中200↔50不累计增益，不重排音源且保留播放位置");
            var normalExport = new float[normal.Length];
            var loudExport = new float[normal.Length];
            exportNormal(normalExport, normalExport.Length / 2, 0);
            exportLoud(loudExport, loudExport.Length / 2, 0);
            Check(normalExport.SequenceEqual(normal) && loudExport.SequenceEqual(loud)
                && loudExport.All(f => float.IsFinite(f) && Math.Abs(f) < 1),
                "KS-VOLUME-EXPORT 200%导出沿用快照音量，与实时PCM逐样本一致");
        }
        finally
        {
            KeySoundPlayer.Dispose();
            Settings.KeySoundVolume = oldVolume;
            Settings.KeySoundStyle = oldStyle;
        }
    }

    __FORMAT_SPEED__
    static void CheckWaveExport()
    {
        const int hz = 48000;
        var source = new ReplayData { FileName = "../测试", SceneName = "scnGame", SpeedTrailMode = true,
            SpeedTrail = (double)1.2f, QuickPitched = true, PlaybackSpeed = 1.125, Pitch = 125 };
        bool precise = FormatSpeed(source.RecordedSpeed()) == "1.2";
        source.SceneName = "scnEditor";
        precise &= FormatSpeed(source.RecordedSpeed()) == "1.125";
        source.QuickPitched = false;
        Check(precise && FormatSpeed(source.RecordedSpeed()) == "1" && FormatSpeed(double.NaN) == "?",
            "RFIX-SPEED 飙速及编辑器倍速去掉浮点尾数，保留有效小数，关闭后显示一倍");
        source.SceneName = "scnGame";
        source.SpeedTrail = 1.6;
        source.KeyEvents = new() {
            new KeyEvent { SongPosition = -0.2, KeyCode = 70, IsPressed = true },
            new KeyEvent { SongPosition = -0.12, KeyCode = 70 },
            new KeyEvent { SongPosition = 0.04, KeyCode = 70, IsPressed = true },
            new KeyEvent { SongPosition = 0.6, KeyCode = 70 }
        };
        string dir = Directory.CreateTempSubdirectory("key-export-").FullName;
        try
        {
            data = source;
            HasKeybdSound = false;
            is_playing = is_recording = false;
            Settings.KeySoundMode = 0;
            Settings.KeySoundVolume = 200;
            Settings.KeySoundOffsetMs = 50;
            Settings.KeySoundRecoveryMs = 480;
            PlaybackPage.Draw("keysound.export");
            var job = new KeySoundWaveExport(source, dir);
            var expected = new float[hz * 2];
            new KeySoundSynth(source.KeyEvents, 0, Settings.KeySoundStyle, Settings.KeySoundStrength,
                Settings.KeySoundDynamics, Settings.KeySoundRelease, recoveryMs: 480)
                .Mix(expected, hz, 2, hz, -0.3, 2, Settings.KeySoundVolume * 0.01f);
            var slower = new float[hz * 2];
            new KeySoundSynth(source.KeyEvents, 0, Settings.KeySoundStyle, Settings.KeySoundStrength,
                Settings.KeySoundDynamics, Settings.KeySoundRelease, recoveryMs: 1000)
                .Mix(slower, hz, 2, hz, -0.3, 2, Settings.KeySoundVolume * 0.01f);
            Check(!slower.SequenceEqual(expected) && slower.Take(16320).SequenceEqual(expected.Take(16320))
                && Near(KeySoundSynth.LinearForce(1, 1, 0.24, 0.48), 0.675),
                "KS-RECOVERY-MS 延长恢复时间只影响同键后续力度，真实间隔一半时线性恢复一半");
            Settings.KeySoundRecoveryMs = 240;
            Settings.KeySoundOffsetMs = -50;
            var early = new KeySoundWaveExport(source, dir);
            source.KeyEvents.Clear();
            string saved = job.Write();
            var bytes = File.ReadAllBytes(saved);
            var earlyBytes = File.ReadAllBytes(early.Write());
            int samples = (bytes.Length - 44) / 2;
            bool matches = samples > 43200 && samples < expected.Length;
            for (int i = 0; i < samples && matches; ++i)
                matches &= BitConverter.ToInt16(bytes, 44 + 2 * i) == (short)Math.Round(expected[i] * 32768f);
            Check(PlaybackPage.ExportRequested && Path.GetDirectoryName(saved) == Path.Combine(dir, "keybdsound")
                && File.ReadAllBytes(saved).SequenceEqual(bytes) && Directory.GetFiles(Path.GetDirectoryName(saved)).Length == 2
                && BitConverter.ToInt32(bytes, 4) == bytes.Length - 8 && BitConverter.ToInt32(bytes, 40) == bytes.Length - 44
                && BitConverter.ToInt32(bytes, 24) == hz && BitConverter.ToInt16(bytes, 22) == 2 && matches
                && earlyBytes.Skip(44).Take(80).Any(b => b != 0) && bytes.Skip(44 + 21600 * 4).Any(b => b != 0),
                "KS-STANDALONE 无录音时可独立导出双声道，预备键、变速、偏移、回弹与整段合成相符，同名不覆盖");
        }
        finally
        {
            Settings.KeySoundMode = 2;
            Settings.KeySoundOffsetMs = 0;
            Directory.Delete(dir, true);
        }
    }

    static void CheckSoundOffset()
    {
        const int hz = 48000;
        var conductor = new scrConductor();
        double Onset(int offset, float rate, bool live, bool legacy = false)
        {
            KeySoundPlayer.Stop();
            AudioSource.Scheduled.Clear();
            Settings.KeySoundOffsetMs = offset;
            GCS.d_oldConductor = legacy;
            scrConductor.currentPreset.inputOffset = 125;
            conductor.song.pitch = rate;
            AudioSettings.dspTime = 0;
            double calibration = legacy ? 0.125 / rate : 0.125;
            double start = -rate * (0.75 + calibration);
            data.KeyEvents = new() { new KeyEvent { KeyCode = 70, IsPressed = true, SongPosition = 0 } };
            KeyEventIndex = 0;
            if (live)
            {
                for (int i = 0; i <= 110; i++)
                {
                    AudioSettings.dspTime = i / 100.0;
                    conductor.dspTime = AudioSettings.dspTime + (legacy ? 0 : 0.012);
                    double position = start + conductor.dspTime * rate;
                    KeySoundPlayer.Pump(position, conductor);
                    if (position >= 0) break;
                }
                ReplayPlayer.Stop(naturalEnd: true);
                var hit = AudioSource.Scheduled.FirstOrDefault(s => s.FirstFrame >= 0);
                return hit.Source == null ? -1 : hit.Dsp + hit.FirstFrame / (double)hz;
            }
            var samples = new float[hz * 2];
            KeySoundPlayer.ForExport(0, start, rate, hz, 1)(samples, samples.Length, 0);
            return Array.FindIndex(samples, f => Math.Abs(f) > 0.001f) / (double)hz;
        }

        bool aligned = true, tail = true;
        foreach (float rate in new[] { 0.5f, 1f, 2f })
        foreach (int offset in new[] { -500, -32, 0, 57, 500 })
        {
            double expected = 0.75 + offset / 1000.0;
            double exported = Onset(offset, rate, false);
            double live = Onset(offset, rate, true);
            double legacy = Onset(offset, rate, true, legacy: true);
            bool accurate = Math.Abs(live - expected) < 0.001 && Math.Abs(live - exported) < 1.1 / hz
                && Math.Abs(live - legacy) < 1.1 / hz && KeyEventIndex == 0;
            if (!accurate) Console.WriteLine($"    offset={offset} speed={rate} expected={expected} live={live} export={exported} legacy={legacy}");
            if (offset == 500) tail &= accurate;
            else aligned &= accurate;
        }
        Check(aligned, "KS-OFFSET 实时和导出同向按毫秒平移，0.5/1/2倍速及旧时钟仅补偿一次游戏校准");
        Check(tail, "KS-DELAY +500 ms 的末键在输入结束后仍按目标时间发声");
        KeySoundPlayer.Dispose();
        scrConductor.currentPreset.inputOffset = 0;
        GCS.d_oldConductor = false;
        conductor.song.pitch = 1;
        void PumpAt(double time, int offset)
        {
            conductor.dspTime = AudioSettings.dspTime = time;
            Settings.KeySoundOffsetMs = offset;
            KeySoundPlayer.Pump(time, conductor);
        }
        data.KeyEvents = new()
        {
            new KeyEvent { KeyCode = 70, IsPressed = true, SongPosition = 0.96 },
            new KeyEvent { KeyCode = 70, IsPressed = false, SongPosition = 2.0 }
        };
        PumpAt(0.92, 0);
        KeyEventIndex = 1;
        PumpAt(1.02, 200);
        PumpAt(1.04, 350);
        AudioSource.Scheduled.Clear();
        for (int i = 106; i < 140; i += 2) PumpAt(i / 100.0, 350);
        Check(AudioSource.Scheduled.All(a => a.Energy == 0), "KS-DRAG 连续增大延迟时已经响过的键不会重复");
        KeySoundPlayer.Stop();
        AudioSource.Scheduled.Clear();
        KeyEventIndex = 0;
        PumpAt(0.48, -500);
        Check(AudioSource.Scheduled.All(a => a.Energy == 0), "KS-CUT 负偏移早于播放起点的键不挤在首帧补播");
        KeySoundPlayer.Stop();
        AudioSource.Scheduled.Clear();
        PumpAt(2, 500);
        bool shown = PlaybackPage.Draw("playback.keybd.mute", 1);
        bool muted = AudioSource.Scheduled.All(s => s.Source.volume == 0);
        PlaybackPage.Draw("playback.keybd.mute", 0);
        bool playing = AudioSource.Scheduled.Any(s => s.Source.isPlaying && s.Source.volume > 0);
        PlaybackPage.Draw("playback.stop");
        Check(shown && muted && playing && !KeySoundPlayer.HasScheduledAudio && AudioSource.Scheduled.All(s => !s.Source.isPlaying),
            "KS-TAIL-CONTROL 延迟末键可用回放页静音、恢复和停止");
        KeySoundPlayer.Dispose();
        Settings.KeySoundOffsetMs = 0;
        AudioSettings.dspTime = 0;
    }

    static void CheckRecordedVolume()
    {
        var oldData = data;
        try
        {
            WavLoader.musicSource = null;
            GameObject.AddedComponents.Clear();
            WavLoader.reset();
            bool attached = GameObject.AddedComponents.Contains(typeof(RecordedKeybdGain));
            var source = WavLoader.musicSource;
            WavLoader.loaded_clip = new AudioClip { length = 2 };
            data = new ReplayData { KeybdSoundStartTick = 0 };
            HasKeybdSound = true;
            Settings.KeySoundMode = 0;
            Settings.MicrophoneOffset = 0;
            scrConductor.currentPreset.inputOffset = 0;
            ADOBase.conductor = new scrConductor { songposition_minusi = 0.2 };
            ADOBase.conductor.song.pitch = 1;
            PlaybackPage.GlobalVolume(200);
            Patch_PlayerControlUpdate.Sync();
            double position = source.time;
            var input = new[] { 0.1f, -0.2f, 0.8f, -1f, 1.5f, float.NaN };
            var filter = new RecordedKeybdGain();
            filter.OnAudioFilterRead(input, 2);
            bool boosted = RecordedKeybdGain.Boost == 2f && source.volume == 1 && source.isPlaying
                && input[0] > 0.19f && input[1] < -0.35f
                && input.All(f => float.IsFinite(f) && Math.Abs(f) <= 1f);
            PlaybackPage.GlobalVolume(100);
            Patch_PlayerControlUpdate.Sync();
            var original = new[] { 0.1f, -0.2f, 0.8f };
            var unchanged = (float[])original.Clone();
            filter.OnAudioFilterRead(unchanged, 1);
            bool normal = source.volume == 1 && RecordedKeybdGain.Boost == 1
                && unchanged.SequenceEqual(original) && Near(source.time, position);
            PlaybackPage.Draw("playback.keybd.volume", 50);
            Patch_PlayerControlUpdate.Sync();
            Check(attached && boosted && normal && source.volume == 0.5f && RecordedKeybdGain.Boost == 1
                && Near(source.time, position),
                "RK-VOLUME-LIVE 录音挂载音频滤波器，200%实际增响，100/50%保持旧行为且不重启音源");
        }
        finally
        {
            WavLoader.Stop_keybdsound();
            Settings.KeybdSoundVolume = 10;
            WavLoader.SetKeyboardVolume(1);
            data = oldData;
        }
    }

    static void CheckSamples()
    {
        string directory = Directory.CreateTempSubdirectory("key-samples-").FullName;
        Main.Loader.Path = directory;
        KeySoundProfiles.Load(directory);
        static float[] Strokes(int rate, int count)
        {
            var audio = new float[rate * 2];
            for (int i = 0; i < count; ++i)
            for (int n = 0; n < rate / 50; ++n)
                audio[rate / 8 + i * rate / 3 + n] = (float)(Math.Sin(n * (0.2 + 0.1 * i)) * Math.Exp(-n * 0.004));
            return audio;
        }
        try
        {
            string file = Path.Combine(directory, "按键.WAV");
            string file2 = Path.Combine(directory, "second.wav");
            File.WriteAllBytes(file, KeybdAudioCodec.BuildWav(Strokes(22050, 2), 22050));
            File.WriteAllBytes(file2, KeybdAudioCodec.BuildWav(Strokes(48000, 1), 48000));
            KeySoundBank.Import(new[] { file, file2 }, false);
            KeySoundBank.Import(new[] { file2 }, true);
            var custom = KeySoundBank.Custom;
            File.Delete(file);
            File.Delete(file2);
            KeySoundProfiles.Load(directory);
            var saved = KeySoundBank.Get(4);
            Check(custom.Press.Length == 3 && saved.Press.Length == 3 && saved.Release.Length == 1
                && saved.Press[0].Take(60).Any(f => Math.Abs(f) > 0.05) && saved.Press[0].SequenceEqual(custom.Press[0])
                && !saved.Press[0].SequenceEqual(saved.Press[1]),
                "KS-IMPORT 多选和多段 WAV 自动切片，移走原件后按下和回弹仍能分别恢复");
            bool refused = true;
            foreach (var bad in new[] { new byte[30], KeybdAudioCodec.BuildWav(new float[12000], 48000),
                KeybdAudioCodec.BuildWav(Strokes(48000, 1), 48000).Take(17000).ToArray() })
            {
                File.WriteAllBytes(file, bad);
                try { KeySoundBank.Import(new[] { file }, false); refused = false; }
                catch (InvalidDataException) { }
            }
            Check(refused && ReferenceEquals(saved, KeySoundBank.Custom), "KS-INVALID 静音、截断和非 WAV 拒绝且旧采样仍可使用");
            var adjacent = new float[12000];
            adjacent[2400] = 0.8f;
            adjacent[7200] = -0.8f;
            KeySoundBank.SaveRecording(adjacent, 48000);
            Check(KeySoundBank.Custom.Press.Single().Length <= 4801 && KeySoundBank.Custom.Release.Single().Min() < -0.7f,
                "KS-SPLIT 间隔100毫秒的两声不串入前一段");
            var tail = new float[12000];
            for (int i = 0; i < tail.Length; ++i) tail[i] = (float)Math.Sin(0.2 * i);
            File.WriteAllBytes(file, KeybdAudioCodec.BuildWav(tail, 48000));
            KeySoundBank.Import(new[] { file }, false);
            AudioSource.Scheduled.Clear();
            Settings.KeySoundStyle = 4;
            Settings.key_code_convert[32] = 32;
            data.KeyEvents = new() { new KeyEvent { KeyCode = 32, SongPosition = 0.025, IsPressed = true } };
            KeySoundPlayer.Pump(0, new scrConductor());
            ReplayPlayer.Stop(naturalEnd: true);
            bool fullTail = AudioSource.Scheduled.Count(a => a.Energy > 0 && a.Source.isPlaying) >= 6;
            ReplayPlayer.Stop();
            Check(fullTail && AudioSource.Scheduled.All(a => !a.Source.isPlaying),
                "KS-TAIL 末键空格长采样自然结束后排完尾音，手动停止取消排程");
            KeySoundBank.SaveRecording(Strokes(44100, 4), 44100);
            var recorded = KeySoundBank.Custom;
            Check(recorded.Press.Length == 2 && recorded.Release.Length == 2
                && !recorded.Press[0].SequenceEqual(recorded.Release[0]) && !recorded.Press[0].SequenceEqual(recorded.Press[1]),
                "KS-PAIR 录制片段交替分离按下和松开并保留多组录音");
            bool callback = false;
            Microphone.active = false;
            is_playing = is_recording = false;
            KeySoundCapture.Begin(_ => callback = true);
            bool started = KeySoundCapture.Active && Microphone.active;
            KeySoundCapture.Cancel();
            KeySoundCapture.Begin(_ => callback = true);
            var old = MainThread.Pending[0];
            bool ignored = !old.MoveNext() && KeySoundCapture.Active && Microphone.active;
            KeySoundCapture.Cancel();
            Check(started && ignored && !Microphone.active && !callback && ReferenceEquals(recorded, KeySoundBank.Custom),
                "KS-CANCEL 关闭与再次开始采样时旧协程不能结束新录音或覆盖音色");
            var pending = AudioRecorder.Instance.LastStop;
            Microphone.sampleAudio = Strokes(44100, 4);
            Microphone.position = Microphone.sampleAudio.Length + 11025;
            KeySoundCapture.Begin(ok => callback = ok);
            var collect = MainThread.Pending.Last();
            bool waited = collect.MoveNext() && KeySoundCapture.Remaining == 6;
            Time.realtimeSinceStartupAsDouble = 6.1;
            Check(waited && !collect.MoveNext() && callback && !KeySoundCapture.Active && !Microphone.active
                && KeySoundBank.Custom.Press.Length == 2 && KeySoundBank.Custom.Release.Length == 2
                && !ReferenceEquals(KeySoundBank.Custom, recorded) && ReferenceEquals(pending, AudioRecorder.Instance.LastStop),
                "KS-MIC 六秒采样完成后读取设备实际采样率，释放麦克风并保留整局录音");

            Settings.KeySoundOffsetMs = -19;
            Settings.KeySoundVolume = 68;
            string legacy = Path.Combine(directory, "KeySounds", "Custom.wav");
            var original = File.ReadAllBytes(legacy);
            string selection = Directory.CreateDirectory(Path.Combine(directory, "KeySounds", "Selection.json")).FullName;
            bool rolledBack = false;
            try { KeySoundProfiles.Create("黑轴 1"); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                var target = Path.Combine(directory, "KeySounds", "Profiles", "黑轴 1");
                rolledBack = Directory.Exists(target) && Directory.GetFiles(target).Length == 0
                    && KeySoundProfiles.Name == "" && File.ReadAllBytes(legacy).SequenceEqual(original);
                foreach (var leftover in Directory.GetFiles(target)) File.Delete(leftover);
            }
            Directory.Delete(selection);
            KeySoundProfiles.Create("黑轴 1");
            Check(rolledBack && KeySoundProfiles.Name == "黑轴 1", "KS-ROLLBACK 选择记录写入失败时回滚新采样和参数，可用原名重试");
            string profile = KeySoundProfiles.ActiveDirectory;
            bool copied = File.ReadAllBytes(Path.Combine(profile, "Custom.wav")).SequenceEqual(original);
            Settings.KeySoundOffsetMs = 32;
            Settings.KeySoundVolume = 200;
            Settings.KeySoundStrength = 81;
            Settings.KeySoundRecoveryMs = 640;
            KeySoundProfiles.Dirty = true;
            KeySoundProfiles.SaveChanges();
            KeySoundBank.SaveRecording(adjacent, 48000);
            KeySoundProfiles.Select("");
            bool restored = Settings.KeySoundOffsetMs == -19 && Settings.KeySoundVolume == 68 && Settings.KeySoundRecoveryMs == 240
                && KeySoundBank.Custom.Press.Length == 2 && File.ReadAllBytes(legacy).SequenceEqual(original);
            KeySoundProfiles.Select("黑轴 1");
            Check(copied && restored && Settings.KeySoundOffsetMs == 32 && Settings.KeySoundVolume == 200
                && Settings.KeySoundStrength == 81 && Settings.KeySoundRecoveryMs == 640 && KeySoundBank.Custom.Press.Length == 1
                && KeySoundProfiles.Names.SequenceEqual(new[] { "", "黑轴 1" }),
                "KS-PROFILE 旧 Custom.wav 作为默认方案，另存后录音、音量、力度及偏移各自独立");

            string other = Directory.CreateDirectory(Path.Combine(directory, "我的音色")).FullName;
            KeySoundProfiles.ChangeRoot(other);
            bool imported = KeySoundBank.Custom?.Press.Length == 1;
            File.WriteAllBytes(file, KeybdAudioCodec.BuildWav(Strokes(48000, 3), 48000));
            KeySoundBank.Import(new[] { file }, false);
            KeySoundProfiles.Create("红轴");
            KeySoundProfiles.Load(directory);
            Check(imported && KeySoundProfiles.Root == other && KeySoundProfiles.Name == "红轴"
                && KeySoundBank.Custom.Press.Length == 3 && KeySoundBank.Custom.Release.Length == 1
                && KeySoundBank.ReadCustom(profile).Press.Length == 1 && File.ReadAllBytes(legacy).SequenceEqual(original),
                "KS-FOLDER 目录切换复制当前音色，导入只写新目录，重启恢复选中的目录和方案");

            string active = KeySoundProfiles.ActiveDirectory;
            var current = KeySoundBank.Custom;
            bool rejected = true;
            foreach (var invalid in new[] { "..", "../outside", "红轴", " ", Path.GetFullPath(directory) })
            {
                try { KeySoundProfiles.Create(invalid); rejected = false; }
                catch (ArgumentException) { }
                catch (IOException) { }
            }
            File.WriteAllText(Path.Combine(other, "SpectreReplay.keys.json"), "{}");
            try { KeySoundProfiles.Select(""); rejected = false; }
            catch (InvalidDataException) { }
            byte[] external = new byte[] { 1, 2, 3 };
            var activeWav = Path.Combine(active, "Custom.wav");
            File.WriteAllBytes(activeWav, external);
            try { KeySoundBank.Import(new[] { file }, false); rejected = false; }
            catch (IOException) { }
            Check(rejected && KeySoundProfiles.ActiveDirectory == active && ReferenceEquals(KeySoundBank.Custom, current)
                && File.ReadAllBytes(activeWav).SequenceEqual(external),
                "KS-PROTECT 重名、越界名称、坏参数与外部改写均保留当前方案及磁盘文件");
        }
        finally { KeySoundCapture.Cancel(); Directory.Delete(directory, true); }
    }

    static void CheckAnalyzer()
    {
        var replay = new ReplayData {
            SceneName = "scnEditor", LevelPath = ADOBase.levelPath, IsOfficialLevel = false, JudgeMode = "Pure",
            Bpm = 120, Pitch = 100, QuickPitched = true, PlaybackSpeed = 0.5, SpeedTrailMode = true, SpeedTrail = 2,
            FloorHashS = StableHash.Of("0180"), SpeedHashS = StableHash.Of("11"), TimeHashS = StableHash.Of("0.5000"),
            StructureHashS = StableHash.Of("0|1|2|0|0|0|0\n0|1|2|0|0|0|0\n")
        };
        replay.HitSnapshots.Add(new HitSnapshot { CachedAngle = 0.04 * Math.PI });
        bool Matches(double ms, float trial)
        {
            var report = ReplayAnalyzer.Analyze(replay, out _);
            return report != null && Near(report.MeanMs, ms) && GameCompat.trial == trial
                && GameCompat.mode == Difficulty.Pure && GCS.difficulty == Difficulty.Normal && GCS.currentSpeedTrial == 1.5f;
        }
        bool editor = Matches(40, 1);
        ADOBase.conductor.song.pitch = 1;
        ADOBase.conductor.bpm = 240;
        editor &= Matches(40, 1);
        replay.SceneName = "scnGame";
        replay.Pitch = 80;
        bool custom = Matches(12.5, 2);
        replay.FloorHashS = 0;
        replay.InternalLevelName = GCS.internalLevelName;
        ADOBase.isOfficialLevel = true;
        replay.IsOfficialLevel = true;
        bool official = Matches(8, 2);
        GameCompat.fail = true;
        bool threw = false;
        try { ReplayAnalyzer.Analyze(replay, out _); }
        catch (InvalidOperationException) { threw = true; }
        GameCompat.fail = false;
        replay.SpeedTrail = double.NaN;
        Check(editor && custom && official && threw && GCS.difficulty == Difficulty.Normal && GCS.currentSpeedTrial == 1.5f
            && ReplayAnalyzer.Analyze(replay, out _) == null,
            "RFIX08 编辑器 0.5 倍回放始终为 40 ms，官方和自定义关使用录制速度，判定异常也还原环境");
    }
}

namespace SpectreReplay
{
    static class Settings
    {
        public static string MicrophoneDeviceName = "demo";
        public static bool KeybdSoundRecordActive = true;
        public static int KeybdSoundVolume = 10, MicrophoneOffset;
        public static int KeySoundMode, KeySoundStyle, KeySoundOffsetMs, KeySoundVolume = 65, KeySoundStrength = 75,
            KeySoundDynamics = 60, KeySoundRelease = 45, KeySoundInterval = 125, KeySoundRecoveryMs = 240;
        public static ushort[] key_code_convert = new ushort[256];
        public static void CommitSafe() { }
    }
    class Loader { public string Path; }
    static class Main { public static Loader Loader = new(); }
    static class MainThread
    {
        public static void Run(Action task) => task();
        public static List<System.Collections.IEnumerator> Pending = new();
        public static object StartCoroutine(System.Collections.IEnumerator routine) { Pending.Add(routine); return routine; }
    }
    static class SpectreState
    {
        public static bool PlayMode = true;
        public static bool DebugMode, is_recording, HasKeybdSound = true;
        public static bool is_playing, HitLocked;
        public static int PlayIndex, KeyEventIndex;
        public static ReplayData data;
    }
    static class WavLoader
    {
        public static AudioClip loaded_clip;
        public static AudioSource musicSource = new();
        public static GameObject audioGO;
        public static void ClearLoadedClip() => loaded_clip = null;
        __PLAY__
        __STOP__
        __WAV_VOLUME__
        __WAV_RESET__
    }
    __RECORDED_FILTER__
}
namespace SpectreReplay.Features.Replay
{
    class ReplaySaveOperation { }
    static class ReplayManager { __FILE_NAME__ }
    static class ManagedInput { internal static bool IsModHotkey(int key) => false; }
}
namespace SpectreReplay.Features.VideoRender
{
    static class RenderOverlayCapture { public static void ResetJrpKeys() { } }
    class VideoRenderJob
    {
        public bool? UseKeySounds;
        public KeySoundPlayer.ExportSettings KeySounds;
        public void OnPlaybackStopped(bool natural) { }
    }
    static class VideoRender
    {
        public static VideoRenderJob Job;
        public static bool ReplayInputInUse => Job != null;
        public static void CancelRender() => Job = null;
    }
}
namespace SpectreReplay.Features.Compat
{
    static class GameCompat
    {
        public static bool fail;
        public static float trial;
        public static Difficulty mode;
        public static bool AngleBoundary(Difficulty d, double bpm, float pitch, double multiplier,
            out double a, out double b, out double c)
        {
            trial = GCS.currentSpeedTrial;
            mode = d;
            if (fail) throw new InvalidOperationException();
            a = b = c = 1;
            return true;
        }
    }
}
namespace UnityEngine
{
    class HeaderAttribute : Attribute { public HeaderAttribute(string name) { } }
    class SerializeField : Attribute { }
    public class Object { public static void Destroy(object o) { } public static void DontDestroyOnLoad(object o) { } }
    public class MonoBehaviour : Object { public void StopAllCoroutines() { } public GameObject gameObject => null; }
    public enum HideFlags { HideAndDontSave }
    static class AudioListener { public static bool pause; }
    static class Time { public static double realtimeSinceStartupAsDouble; }
    public class GameObject : Object
    {
        public HideFlags hideFlags;
        private readonly string name;
        public static object AudioCleanup;
        public static readonly List<Type> AddedComponents = new();
        public GameObject(string name) { this.name = name; }
        public T AddComponent<T>() where T : new()
        {
            var component = new T();
            AddedComponents.Add(typeof(T));
            if (name == "SpectreReplay.AudioCleanup") AudioCleanup = component;
            return component;
        }
    }
    class AudioClip
    {
        public static AudioClip Create(string name, int samples, int channels, int rate, bool stream) => new();
        public double Energy;
        public float[] Pcm;
        public int FirstFrame;
        public bool SetData(float[] samples, int offset)
        {
            Pcm = (float[])samples.Clone();
            Energy = samples.Sum(f => f * f);
            int index = Array.FindIndex(samples, v => Math.Abs(v) > 0.001f);
            FirstFrame = index < 0 ? -1 : index / 2;
            return true;
        }
        public int frequency = 44100, samples = 441000, channels = 1;
        public static int first = -1;
        public static volatile bool FailGetData;
        public static int FailedReads;
        public float length;
        public bool GetData(float[] buffer, int start)
        {
            if (FailGetData)
            {
                System.Threading.Interlocked.Increment(ref FailedReads);
                return false;
            }
            if (Microphone.sampleAudio != null)
            {
                if (start != frequency / 4 || buffer.Length != Microphone.sampleAudio.Length) return false;
                Microphone.sampleAudio.CopyTo(buffer, 0);
                return true;
            }
            if (first < 0) first = start;
            for (int i = 0; i < buffer.Length; i++)
                buffer[i] = start + i >= 11025 && start + i < 33075 ? -0.5f : 0.5f;
            return true;
        }
    }
    static class AudioSettings { public static double dspTime; }
    class AudioSource
    {
        public static AudioSource LastCreated;
        public AudioSource() { LastCreated = this; }
        public GameObject gameObject;
        public bool playOnAwake, ignoreListenerPause;
        public static List<(double Dsp, double Energy, AudioSource Source, int FirstFrame)> Scheduled = new();
        public void PlayScheduled(double dsp) { isPlaying = true; Scheduled.Add((dsp, clip.Energy, this, clip.FirstFrame)); }
        private AudioClip current;
        public AudioClip clip { get => current; set { current = value; time = 0; } }
        public float pitch = 0.5f, time;
        private float level = 1f;
        public float volume { get => level; set => level = Math.Clamp(value, 0f, 1f); }
        public bool isPlaying;
        private float delay;
        public bool Audible => isPlaying && delay <= 0;
        public void Play() => PlayDelayed(0);
        public void PlayDelayed(float seconds) { delay = seconds; isPlaying = clip != null; }
        public void Stop() { isPlaying = false; delay = 0; time = 0; }
        public void Advance(float seconds)
        {
            AudioSettings.dspTime += seconds;
            if (!isPlaying) return;
            float silence = Math.Min(delay, seconds);
            delay -= silence;
            time += (seconds - silence) * pitch;
            if (time >= clip.length) Stop();
        }
    }
    static class Microphone
    {
        public static float[] sampleAudio;
        public static int position;
        public static bool active;
        public static string[] devices => new[] { "demo" };
        public static int GetPosition(string name) => position;
        public static AudioClip Start(string name, bool loop, int seconds, int rate) { active = true; return new(); }
        public static void End(string name) => active = false;
        public static bool IsRecording(string name) => active;
    }
    static class Debug
    {
        public static void Log(object s) { }
        public static void LogWarning(object s) { }
        public static void LogError(object s) => Console.WriteLine(s);
        public static void LogException(object s) => Console.WriteLine(s);
    }
    static class Mathf
    {
        public static int Min(int a, int b) => Math.Min(a, b);
        public static float Max(float a, float b) => Math.Max(a, b);
        public static int Clamp(int v, int a, int b) => Math.Clamp(v, a, b);
        public static float Clamp(float v, float a, float b) => Math.Clamp(v, a, b);
        public static float Clamp01(float v) => Math.Clamp(v, 0, 1);
        public static float Round(float v) => MathF.Round(v);
        public static float Abs(float v) => Math.Abs(v);
        public static float Sqrt(float v) => MathF.Sqrt(v);
    }
    static class Application { public static RuntimePlatform platform => RuntimePlatform.WindowsPlayer; }
    enum RuntimePlatform { WindowsPlayer, WindowsEditor }
    class scrFloor
    {
        public float speed = 1;
        public float marginScale = 1;
        public scrFloor nextfloor;
        public bool isCCW, freeroam;
        public double entryTime;
        public int holdLength, tapsNeeded = 1, numPlanets = 2, freeroamRegion, freeroamEndEarlyBeats, countdownTicks;
    }
    class scrConductor
    {
        public static float calibration_i => currentPreset.inputOffset / 1000f;
        public double dspTime = AudioSettings.dspTime;
        public float bpm = 120;
        public double songposition_minusi;
        public AudioSource song = new() { pitch = 1 };
        public static Preset currentPreset = new();
        public class Preset { public int inputOffset; }
    }
    class Level
    {
        public Level levelData => this;
        public bool isOldLevel;
        public float[] angleData = { 0, 180 };
        public float pitch_forUnityUseOnly = 1.25f;
        public List<scrFloor> listFloors = new() { new(), new() { entryTime = 0.5 } };
    }
    static class ADOBase
    {
        public static bool isOfficialLevel;
        public static string levelPath = Path.GetFullPath("test.adofai");
        public static Level lm = new(), editor = lm, customLevel = lm;
        public static scrConductor conductor = new();
    }
    enum Difficulty { Normal, Pure }
    static class GCS
    {
        public static bool d_oldConductor, d_webglConductor;
        public static int hitMarginLimit;
        public static Difficulty difficulty = Difficulty.Normal;
        public static float currentSpeedTrial = 1.5f;
        public static string internalLevelName = "test";
    }
}
""";
}
