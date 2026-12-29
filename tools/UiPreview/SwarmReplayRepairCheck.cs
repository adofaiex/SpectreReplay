using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

internal static class SwarmReplayRepairCheck
{
    // Unity、身份校验和音频转码只作确定性边界；断言执行实际的录制、分析、
    // 导出命名、音量解析/导出设置，以及页面传给滑块的真实表达式。
    internal static int Run(string projectRoot)
    {
        int failed = 0;
        string[] checks = { "CursorHoldAnchors", "VolumeMatchesSource", "ExportCollisionBeyond999", "AnalyzerNextFloorMargin" };
        try
        {
            ClassDeclarationSyntax Type(string relative, string name) => CSharpSyntaxTree.ParseText(
                SrcUtil.Source(projectRoot, relative)).GetRoot().DescendantNodes()
                .OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == name);
            string Methods(ClassDeclarationSyntax type, params string[] names) => string.Join("\n",
                type.Members.OfType<MethodDeclarationSyntax>()
                    .Where(m => names.Contains(m.Identifier.ValueText)).Select(m => m.ToString()));
            var recorder = Type("Features/Replay/Runtime/ReplayRecorder.cs", "ReplayRecorder");
            var player = Type("Features/Replay/Runtime/KeySoundPlayer.cs", "KeySoundPlayer");
            var manager = Type("Features/Replay/Runtime/ReplayManager.cs", "ReplayManager");
            var analyzer = Type("Features/Replay/Runtime/ReplayAnalyzer.cs", "ReplayAnalyzer");
            var page = Type("Pages/PlaybackPage.cs", "Pages");
            var inline = page.Members.OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == "DrawKeybdPrefsControls");
            var slider = inline.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(i => i.Expression.ToString() == "OnGui.RowSlider"
                    && i.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax literal
                    && literal.Token.ValueText == "playback.keybd.volume");
            string fixture = Fixture
                .Replace("__RUNTIME__", Methods(recorder, "RecordCursor") + "\n"
                    + Methods(manager, "ExportKeybdSound") + "\n" + Methods(analyzer, "Analyze") + "\n"
                    + analyzer.Members.OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "Report"))
                .Replace("__VOLUME__", Methods(player, "ReplayVolumePercent", "ReplayVolume") + "\n"
                    + player.Members.OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "ExportSettings"))
                .Replace("__DISPLAY__", slider.ArgumentList.Arguments[1].Expression.ToString());
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
                .Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("SwarmReplayRepair_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(fixture),
                    CSharpSyntaxTree.ParseText(SrcUtil.Source(projectRoot, "Features/Replay/Runtime/CursorTrackSampler.cs")),
                    CSharpSyntaxTree.ParseText(SrcUtil.Source(projectRoot, "Features/Replay/Data/CursorSample.cs")),
                    CSharpSyntaxTree.ParseText(SrcUtil.Source(projectRoot, "Features/Replay/Data/HitSnapshot.cs")),
                    CSharpSyntaxTree.ParseText(SrcUtil.Source(projectRoot, "Features/Replay/Data/KeybdPrefs.cs")) },
                refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var output = new MemoryStream();
            var emitted = compilation.Emit(output);
            if (!emitted.Success) throw new Exception(string.Join("\n", emitted.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)));
            var runtime = Assembly.Load(output.ToArray()).GetType("SpectreReplay.Features.Replay.Runtime");
            foreach (string name in checks)
            {
                try
                {
                    runtime.GetMethod(name, BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
                    Console.WriteLine("    ✓ SRR" + (Array.IndexOf(checks, name) + 1).ToString("00") + " " + name);
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine("    ✗ SRR" + (Array.IndexOf(checks, name) + 1).ToString("00") + " " + name + ": "
                        + (ex.InnerException ?? ex).Message);
                }
            }
        }
        catch (Exception ex)
        {
            failed = checks.Length;
            Console.WriteLine("    ✗ SRR fixture failed: " + ex.Message);
        }
        Console.WriteLine($"  SwarmReplayRepair: {checks.Length} assertions, {failed} failed");
        return failed;
    }

    private const string Fixture = """
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
namespace SpectreReplay.Features.Replay;
public static class Runtime
{
    private static ReplayData data;
    __RUNTIME__
    private static bool IsPureFileName(string name) => Path.GetFileName(name) == name;
    private static string RemoveInvalidPathChars(string name) => name;
    private static bool LevelIdentityMatches(ReplayData d, bool official, string name, string path,
        bool stable, IEnumerable<float> angles, IEnumerable<scrFloor> floors) => true;
    private static void Need(bool ok, string why) { if (!ok) throw new Exception(why); }
    private static void Near(double actual, double expected, string why) =>
        Need(Math.Abs(actual - expected) < 0.0001, why + ": " + actual + " != " + expected);
    private static void Record(double time, float x, float y)
    {
        ADOBase.conductor.songposition_minusi = time;
        Input.mousePosition = new Vector3 { x = x * Screen.width, y = y * Screen.height };
        RecordCursor();
    }
    public static void CursorHoldAnchors()
    {
        data = new ReplayData();
        ADOBase.conductor = new scrConductor();
        Record(-1, .2f, .3f);
        for (int n = 0; n <= 1000; n++) Record(n / 100.0, .2f, .3f);
        int heldSamples = data.CursorTrack.Count;
        Record(10.1, .8f, .9f);
        Need(CursorTrackSampler.Sample(data.CursorTrack, 5, out float x, out float y), "missing held sample");
        Near(x, .2, "cursor drifted during a ten-second hold");
        Near(y, .3, "cursor y drifted during a ten-second hold");
        Need(heldSamples == 2, "stationary frames need just the start and end anchors");
        CursorTrackSampler.Sample(data.CursorTrack, 10.05, out x, out y);
        Near(x, .5, "movement must still interpolate between adjacent frames");
        CursorTrackSampler.Sample(data.CursorTrack, -5, out x, out y);
        Near(x, .2, "negative countdown and first endpoint");
        Record(12, .8f, .9f); Record(13, .8f, .9f);
        for (int i = 0; i < 100; i++) Record(13, .8f, .9f);
        Need(data.CursorTrack.Count == 4, "the final stationary tail must stay compact");
        CursorTrackSampler.Sample(data.CursorTrack, 20, out x, out y);
        Near(x, .8, "last endpoint");
        double previousEnd = data.CursorTrack[^1].SongPosition;
        Record(5, .8f, .9f);
        Need(data.CursorTrack.Count == 4 && data.CursorTrack[^1].SongPosition == previousEnd,
            "stationary rewind must retain the existing final anchor without adding an unordered sample");
        Record(5, .1f, .1f);
        Need(data.CursorTrack.Count == 5, "movement after a same-time stationary sample must remain recorded");
    }
    private static float DisplayVolume()
    {
        var vol = data.KeybdPrefs;
        int KeybdSoundVolume = Settings.KeybdSoundVolume;
        return __DISPLAY__;
    }
    public static void VolumeMatchesSource()
    {
        data = new ReplayData(); KeySoundPlayer.data = data;
        Settings.KeySoundVolume = 65; Settings.KeybdSoundVolume = 10;
        KeySoundPlayer.UseSynth = true;
        Near(DisplayVolume(), 65, "synth slider must show the audible default");
        Near(new KeySoundPlayer.ExportSettings(data).Volume, .65, "synth export/render default");
        data.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 6 };
        Near(DisplayVolume(), 60, "lowering the displayed level");
        Near(new KeySoundPlayer.ExportSettings(data).Volume, .6, "lowering must reduce the audible level");
        foreach (int volume in new[] { 0, 9, 20 })
        {
            data.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = volume };
            Near(DisplayVolume(), volume * 10, "0-200 percent UI override");
            Near(new KeySoundPlayer.ExportSettings(data).Volume, volume * .1, "0-200 percent render/export override");
            Near(KeySoundPlayer.LiveVolume(data), volume * .1, "0-200 percent live gain");
        }
        data.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 20, IsMuted = true };
        Near(DisplayVolume(), 200, "mute must retain the selected slider level");
        Near(KeySoundPlayer.LiveVolume(data), 0, "mute must silence playback");
        data.KeybdPrefs = default; KeySoundPlayer.UseSynth = false;
        Near(DisplayVolume(), 100, "recorded sound uses its own global default");
    }
    public static void ExportCollisionBeyond999()
    {
        Settings.SavePath = Path.Combine(Path.GetTempPath(), "SpectreReplayExport_" + Guid.NewGuid().ToString("N"));
        string dir = Path.Combine(Settings.SavePath, "keybdsound");
        Directory.CreateDirectory(dir);
        try
        {
            byte[] sentinel = { 7, 8, 9 };
            File.WriteAllBytes(Path.Combine(dir, "taken.wav"), sentinel);
            for (int i = 1; i <= 999; i++) File.WriteAllBytes(Path.Combine(dir, "taken_" + i + ".wav"), sentinel);
            var source = new ReplayData { FileName = "taken", KeybdSoundMemory = new byte[] { 1, 2, 3 } };
            Need(ExportKeybdSound(source, out string path, out string error), "export failed: " + error);
            Need(Path.GetFileName(path) == "taken_1000.wav", "must allocate an unused suffix after 999: " + path);
            Need(File.ReadAllBytes(path).SequenceEqual(source.KeybdSoundMemory), "exported bytes");
            for (int i = 0; i <= 999; i++)
                Need(File.ReadAllBytes(Path.Combine(dir, "taken" + (i == 0 ? "" : "_" + i) + ".wav"))
                    .SequenceEqual(sentinel), "existing export was overwritten: " + i);
            File.Delete(Path.Combine(dir, "taken_1.wav"));
            Need(ExportKeybdSound(source, out path, out error) && Path.GetFileName(path) == "taken_1.wav",
                "the first available suffix should be reusable");
        }
        finally { Directory.Delete(Settings.SavePath, true); }
    }
    public static void AnalyzerNextFloorMargin()
    {
        ADOBase.conductor = new scrConductor { bpm = 120 };
        var next = new scrFloor { marginScale = .5f };
        var floor = new scrFloor { seqID = 0, speed = 1, marginScale = 3, nextfloor = next };
        ADOBase.lm = new LevelMaker { listFloors = new List<scrFloor> { floor } };
        var source = new ReplayData { Bpm = 120, IsOfficialLevel = true };
        source.HitSnapshots.Add(new HitSnapshot { CurrentFloorID = 0, CachedAngle = 0, TargetExitAngle = 0 });
        foreach (double scale in new[] { .5, 2.0, 1.0 })
        {
            next.marginScale = (float)scale;
            var report = Analyze(source, out string reason);
            Need(report != null, "analysis failed: " + reason);
            Near(GameCompat.LastMargin, scale, "must pass nextfloor.marginScale into the real boundary bridge");
            Near(report.PerfectWinMs[0], scale * 30 / 360 * 1000, "scaled Perfect window reaches scatter data");
            Near(report.PureWinMs[0], scale * 15 / 360 * 1000, "scaled Pure window reaches scatter data");
        }
        floor.nextfloor = null;
        Need(Analyze(source, out _) != null, "last floor still analyzes");
        Near(GameCompat.LastMargin, 1, "last floor uses the game's default scale");
    }
}
internal static class KeySoundPlayer
{
    internal static ReplayData data;
    internal static bool UseSynth;
    private static (int Style, int Strength, int Dynamics, int Release, int RecoveryMs) Tone => (0,0,0,0,0);
    private static bool IncludeKey(int key) => true;
    internal static float LiveVolume(ReplayData source) => ReplayVolume(source);
    __VOLUME__
}
internal sealed class ReplayData
{
    public List<CursorSample> CursorTrack = new();
    public List<KeyEvent> KeyEvents = new();
    public List<HitSnapshot> HitSnapshots = new();
    public KeybdPrefs KeybdPrefs;
    public KeybdAudio KeybdAudio = new();
    public byte[] KeybdSoundMemory;
    public string KeybdSoundFileName, KeybdSoundSourcePath, KeybdSoundHash, FileName, LevelName, SceneName;
    public double? Bpm, SpeedTrail, PlaybackSpeed;
    public bool? IsOfficialLevel, SpeedTrailMode, QuickPitched;
    public int? Pitch;
    public string JudgeMode;
}
internal sealed class KeyEvent { }
public enum HitMargin { Perfect }
internal sealed class KeybdAudio { public bool HasData; }
internal static class KeybdAudioCodec { public static byte[] DecodeToWav(KeybdAudio a) => Array.Empty<byte>(); }
internal static class BoundedFile { public const int MaxWaveBytes = 1024; public static byte[] Read(string p, int max) => File.ReadAllBytes(p); }
internal static class KeybdSoundStore { public static string ComputeHash(byte[] bytes) => "hash"; }
internal static class WavAudioTransform
{
    public static bool TryApply(byte[] wav, int volume, int offset, bool mute, out byte[] adjusted, out string error)
    { adjusted = wav; error = null; return true; }
}
internal static class AtomicFile { public static void WriteAllBytes(string path, byte[] wav) => File.WriteAllBytes(path, wav); }
internal static class SpectreState { public static bool DebugMode, debug_skip_Verification; }
internal static class AudioRecorder { public static bool VerifyAudioData(byte[] wav, string hash) => true; }
internal static class Settings
{
    public static int KeySoundVolume, KeybdSoundVolume, KeySoundOffsetMs, KeybdSoundOffset, MicrophoneOffset;
    public static string SavePath;
}
internal sealed class KeySoundBank { public static KeySoundBank Get(int style) => new(); }
internal sealed class KeySoundSynth
{
    public KeySoundSynth(IReadOnlyList<KeyEvent> keys, int first, int style, int strength, int dynamics,
        int release, Func<int,bool> included, double rate, KeySoundBank bank, int recovery) { }
}
internal struct Vector3 { public float x, y; }
internal static class Input { public static Vector3 mousePosition; }
internal static class Screen { public static int width = 1000, height = 1000; }
internal static class Debug { public static void LogError(string s) { } public static void LogWarning(string s) { } }
internal static class Mathf
{
    public const float PI = (float)Math.PI;
    public static int Clamp(int v, int min, int max) => Math.Clamp(v, min, max);
    public static float Abs(float v) => Math.Abs(v);
    public static float Sqrt(float v) => (float)Math.Sqrt(v);
}
internal static class ADOBase
{
    public static scrConductor conductor;
    public static LevelMaker lm;
    public static bool isOfficialLevel = true;
    public static string levelPath;
    public static LevelHolder editor, customLevel;
}
internal sealed class LevelHolder { public LevelData levelData; }
internal sealed class LevelData { public bool isOldLevel; public List<float> angleData; }
internal sealed class LevelMaker { public List<scrFloor> listFloors; public float pitch_forUnityUseOnly = 1; }
internal sealed class scrConductor
{
    public double songposition_minusi; public float bpm;
    public static Preset currentPreset = new();
}
internal sealed class Preset { public int inputOffset; }
internal sealed class scrFloor { public int seqID; public float speed, marginScale; public bool isCCW; public scrFloor nextfloor; }
internal enum Difficulty { Normal }
internal static class GCS { public static Difficulty difficulty; public static float currentSpeedTrial = 1; public static string internalLevelName; }
internal static class GameCompat
{
    public static double LastMargin;
    public static bool AngleBoundary(Difficulty difficulty, double bpm, float pitch, double scale, out double counted, out double perfect, out double pure)
    {
        LastMargin = scale; counted = scale * 60; perfect = scale * 30; pure = scale * 15; return true;
    }
}
""";
}
