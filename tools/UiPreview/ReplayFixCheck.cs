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
            .Replace("__STOP__", Method("State/WavLoader.cs", "Stop_keybdsound"));
        return RenderRepairCheck.RunFixture("ReplayFix", code,
            Read("State/AudioRecorder.cs"), Read("State/RecordingStop.cs"),
            Read("Features/Replay/Codec/MicrophoneDevicePolicy.cs"), Read("Features/Replay/Codec/StableHash.cs"),
            Read("Features/Replay/Data/ReplayData.cs"), Read("Features/Replay/Data/KeybdPrefs.cs"),
            Read("Features/Replay/Data/KeybdAudioBlob.cs"), Read("Features/Replay/Data/HitSnapshot.cs"),
            Read("Features/Replay/Data/keyEvent.cs"), Read("Features/Replay/Data/CursorSample.cs"),
            Read("Features/Replay/Runtime/ReplayAnalyzer.cs"));
    }

    private const string Fixture = """
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using SpectreReplay;
using SpectreReplay.Features.Compat;
using SpectreReplay.Features.Replay;
using UnityEngine;
using static SpectreReplay.SpectreState;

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
        CheckAnalyzer();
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

            data = new ReplayData { KeybdSoundStartTick = 0 };
            is_recording = true;
            Microphone.position = 0;
            mic.StartRecording(temp, "demo");
            Frame(11025);
            Settings.KeybdSoundRecordActive = false;
            Frame(11025);
            DrainCleanup();
            Frame(33075);
            bool off = !mic.IsRecording && !Microphone.active && data.KeybdSoundStartTick == null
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
        public static void CommitSafe() { }
    }
    static class MainThread { public static void Run(Action task) => task(); }
    static class SpectreState
    {
        public static bool DebugMode, is_recording, HasKeybdSound = true;
        public static bool is_playing, HitLocked;
        public static int PlayIndex, KeyEventIndex;
        public static ReplayData data;
    }
    static class WavLoader
    {
        public static AudioClip loaded_clip;
        public static AudioSource musicSource = new();
        public static void ClearLoadedClip() => loaded_clip = null;
        __PLAY__
        __STOP__
    }
}
namespace SpectreReplay.Features.Replay { class ReplaySaveOperation { } }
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
    public class GameObject : Object
    {
        private readonly string name;
        public static object AudioCleanup;
        public GameObject(string name) { this.name = name; }
        public T AddComponent<T>() where T : new()
        {
            var component = new T();
            if (name == "SpectreReplay.AudioCleanup") AudioCleanup = component;
            return component;
        }
    }
    class AudioClip
    {
        public int frequency = 44100, samples = 441000, channels = 1;
        public static int first = -1;
        public float length;
        public bool GetData(float[] buffer, int start)
        {
            if (first < 0) first = start;
            for (int i = 0; i < buffer.Length; i++)
                buffer[i] = start + i >= 11025 && start + i < 33075 ? -0.5f : 0.5f;
            return true;
        }
    }
    static class AudioSettings { public static double dspTime; }
    class AudioSource
    {
        private AudioClip current;
        public AudioClip clip { get => current; set { current = value; time = 0; } }
        public float pitch = 0.5f, volume, time;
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
        public bool isCCW, freeroam;
        public double entryTime;
        public int holdLength, tapsNeeded = 1, numPlanets = 2, freeroamRegion, freeroamEndEarlyBeats, countdownTicks;
    }
    class scrConductor
    {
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
        public static int hitMarginLimit;
        public static Difficulty difficulty = Difficulty.Normal;
        public static float currentSpeedTrial = 1.5f;
        public static string internalLevelName = "test";
    }
}
""";
}
