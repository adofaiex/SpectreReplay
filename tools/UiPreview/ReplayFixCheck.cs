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
        string code = Fixture
            .Replace("__SYNC__", Method("Features/Replay/Patches/Patch_Playback.cs", "SyncKeyboardSound"))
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
        try
        {
            mic.startMicrophone("demo");
            Microphone.position = 1000;
            bool started = mic.StartRecording(temp, "demo");
            Frame(5410);
            Microphone.position = 45100;
            string hash = mic.StopRecording();
            string owned = mic.LastStop.AudioPath;
            Check(started && AudioClip.first == 1000 && new FileInfo(owned).Length == 44 + 44100 * 2
                && AudioRecorder.VerifyAudioFile(owned, hash) && !Microphone.active,
                "RFIX06 预热从样本 1000 起录，首帧间隔 100 ms 仍写满一秒并释放设备");

            Microphone.position = 440960;
            AudioClip.first = -1;
            mic.StartRecording(temp, "demo");
            Microphone.position = 80;
            mic.StopRecording();
            Check(AudioClip.first == 440960 && new FileInfo(mic.LastStop.AudioPath).Length == 44 + 120 * 2,
                "RFIX06 下一局首帧内停录跨环形缓冲末尾仍保留全部样本");

            data = new ReplayData { KeybdSoundStartTick = 0 };
            is_recording = true;
            Microphone.position = 0;
            mic.StartRecording(temp, "demo");
            Frame(11025);
            Settings.KeybdSoundRecordActive = false;
            Frame(11025);
            Frame(33075);
            bool off = !mic.IsRecording && !Microphone.active && data.KeybdSoundStartTick == null
                && Directory.GetFiles(root).Length == 0;
            Settings.KeybdSoundRecordActive = true;
            bool restarted = mic.StartRecording(temp, "demo");
            Microphone.position = 44100;
            mic.StopRecording();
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
                data.KeybdSoundHash = mic.StopRecording();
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
            Directory.Delete(root, true);
        }
    }

    static int? keybdAppliedOffsetMs;
    __SYNC__

    static void CheckPlayback()
    {
        data = new ReplayData { KeybdSoundStartTick = 0 };
        var source = WavLoader.musicSource;
        var conductor = ADOBase.conductor;
        bool At(double song, double expected)
        {
            conductor.songposition_minusi = song;
            SyncKeyboardSound();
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
    public class GameObject : Object { public GameObject(string name) { } public T AddComponent<T>() where T : new() => new T(); }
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
    class AudioSource
    {
        private AudioClip current;
        public AudioClip clip { get => current; set { current = value; time = 0; } }
        public float pitch = 0.5f, volume, time;
        public bool isPlaying;
        public void Play() => isPlaying = clip != null;
        public void Stop() => isPlaying = false;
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
        public static Difficulty difficulty = Difficulty.Normal;
        public static float currentSpeedTrial = 1.5f;
        public static string internalLevelName = "test";
    }
}
""";
}
