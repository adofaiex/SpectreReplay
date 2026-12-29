using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SpectreReplay;

namespace UiPreview;

/// <summary>
/// 音频修复的离线钉子：直接运行 Replay/Codec 下的纯 WAV 与设备策略 helper，
/// 并检查 Unity 依赖路径的生命周期/加载顺序接线。父会话需把本文件、
/// Features/Replay/Codec/WavAudioTransform.cs 与 MicrophoneDevicePolicy.cs 链入 UiPreview。
/// </summary>
internal static class AudioRepairCheck
{
    private static int _fail;

    internal static int Run()
    {
        _fail = 0;
        Console.WriteLine("  ── 音频修复（WAV / volume-offset / 麦克风 / 生命周期） ──");
        OddChunkAndPadding();
        WavParserBehavior();
        VolumeOffsetMuteStereo();
        RecordedVolume200();
        ExportBoundaryBehavior();
        MemoryBackedExportBehavior();
        MicrophoneFallback();
        FinalMicrophoneDrainBehavior();
        CaptureFailureBehavior();
        LifecycleAndLoadShape();
        if (_fail == 0) Console.WriteLine("    ✓ 音频修复全部通过");
        return _fail;
    }

    private static void WavParserBehavior()
    {
        try
        {
            var root = CSharpSyntaxTree.ParseText(SrcUtil.Read(Driver.ProjectDir, "State/WavLoader.cs")).GetRoot();
            var type = root.DescendantNodes().OfType<ClassDeclarationSyntax>().Single(t => t.Identifier.ValueText == "WavLoader");
            string[] names = { "ParseHeader", "HasTag", "ReadUInt16", "ReadUInt32", "ConvertWavToFloat", "ReplaceLoadedClip" };
            string members = string.Join("\n", type.Members.Where(m => m is StructDeclarationSyntax
                || m is MethodDeclarationSyntax method && names.Contains(method.Identifier.ValueText)));
            string code = "using System; using System.Text; using Object = FakeObject; public static class Fixture { "
                + "static FakeClip loaded_clip; static FakeSource musicSource; " + members + """
                public static bool Run(byte[] wav)
                {
                    var header = ParseHeader(wav);
                    if (!header.IsValid || header.Channels != 1 || header.SampleRate != 1000 || header.TotalSamples != 2) return false;
                    float[] samples = ConvertWavToFloat(wav, header);
                    if (samples.Length != 2 || samples[0] <= 0 || samples[1] >= 0) return false;
                    byte[] broken = (byte[])wav.Clone(); broken[40] = 255;
                    if (ParseHeader(broken).IsValid) return false;
                    var previous = new FakeClip(); var next = new FakeClip();
                    loaded_clip = previous; musicSource = new FakeSource { clip = previous, isPlaying = true };
                    ReplaceLoadedClip(next);
                    return previous.Destroyed && musicSource.Stopped && musicSource.clip == null && loaded_clip == next
                        && RecordedKeybdGain.Boost == 1f;
                }
                }
                class FakeClip { public bool Destroyed; }
                static class RecordedKeybdGain { public static float Boost = 2f; }
                class FakeSource { public FakeClip clip; public bool isPlaying, Stopped; public void Stop() { isPlaying = false; Stopped = true; } }
                static class FakeObject { public static void Destroy(FakeClip clip) { clip.Destroyed = true; } }
                static class Debug { public static void LogError(string value) { } }
                """;
            code = code.Replace("AudioClip", "FakeClip", StringComparison.Ordinal);
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Where(p => !string.Equals(p, typeof(Driver).Assembly.Location, StringComparison.OrdinalIgnoreCase))
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("WavLoaderRepair_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(code) }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var image = new MemoryStream();
            var result = compilation.Emit(image);
            if (!result.Success) throw new InvalidOperationException(string.Join("; ", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(5)));
            var fixture = Assembly.Load(image.ToArray()).GetType("Fixture");
            Check((bool)fixture.GetMethod("Run").Invoke(null, new object[] { MakeWav(1000, 1, new short[] {1000, -1000}, true) }),
                "AR21 实际 WavLoader 解析 odd padding/PCM，拒坏块并释放旧 clip", "");
        }
        catch (Exception ex) { Check(false, "AR21 WavLoader 真源码行为", (ex.InnerException ?? ex).Message); }
    }

    private static void ExportBoundaryBehavior()
    {
        byte[] input = MakeWav(1000, 1, new short[] { 1000, -1000 }, false);
        bool emptyOk = WavAudioTransform.TryApply(input, 10, 100, false, out byte[] empty, out _);
        Check(!emptyOk && empty == null, "AR23 正偏移裁空音频时明确失败，不输出不可重载的零样本 WAV", "");
        byte[] pcm = MakeWav(1000, 1, new short[] { 0, 0, 0, 0 }, false);
        Put16(pcm, 20, 3); Put32(pcm, 28, 4000); Put16(pcm, 32, 4); Put16(pcm, 34, 32);
        byte[] withFact = new byte[pcm.Length + 12];
        Buffer.BlockCopy(pcm, 0, withFact, 0, 36);
        Encoding.ASCII.GetBytes("fact").CopyTo(withFact, 36); Put32(withFact, 40, 4); Put32(withFact, 44, 2);
        Buffer.BlockCopy(pcm, 36, withFact, 48, pcm.Length - 36); Put32(withFact, 4, withFact.Length - 8);
        bool factOk = WavAudioTransform.TryApply(withFact, 10, 1, false, out byte[] output, out string error);
        Check(factOk && BitConverter.ToInt32(output, 44) == 1 && FirstData(output)?.Length == 4,
            "AR24 float WAV 偏移后 fact 与 PCM 帧数同步", error ?? "");
    }

    private static void MemoryBackedExportBehavior()
    {
        try
        {
            string root = Driver.ProjectDir;
            var managerRoot = CSharpSyntaxTree.ParseText(Read(root, @"Features\Replay\Runtime\ReplayManager.cs")).GetRoot();
            var manager = managerRoot.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Single(t => t.Identifier.ValueText == "ReplayManager");
            string MethodSource(string name) => manager.Members.OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == name).ToString();
            var loadMethod = manager.Members.OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == "TryLoadKeybdSoundFromMemory");
            var cacheBlock = loadMethod.DescendantNodes().OfType<IfStatementSyntax>()
                .Single(i => i.Condition.ToString() == "nextClip != null");
            string legacyLoad = loadMethod
                .RemoveNode(cacheBlock, SyntaxRemoveOptions.KeepExteriorTrivia).ToString()
                .Replace("private static void TryLoadKeybdSoundFromMemory",
                    "public static void TryLoadKeybdSoundFromMemory", StringComparison.Ordinal);

            var dataRoot = CSharpSyntaxTree.ParseText(Read(root, @"Features\Replay\Data\ReplayData.cs")).GetRoot();
            var data = dataRoot.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Single(t => t.Identifier.ValueText == "ReplayData");
            string cacheProperty = data.Members.OfType<PropertyDeclarationSyntax>()
                .Single(p => p.Identifier.ValueText == "KeybdSoundMemory").ToString();
            var reset = data.Members.OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == "Reset");
            string resetLine = reset.Body.Statements
                .Single(s => s is ExpressionStatementSyntax statement
                    && statement.Expression is AssignmentExpressionSyntax assignment
                    && assignment.Left.ToString() == "KeybdSoundMemory").ToString();

            string fixture = """
using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using SpectreReplay;

namespace UnityEngine { public sealed class AudioClip { } }

namespace SpectreReplay
{
    public static class Settings
    {
        public static string SavePath;
        public static int KeybdSoundVolume = 10;
        public static int MicrophoneOffset;
    }
    public static class SpectreState
    {
        public static bool DebugMode;
        public static bool debug_skip_Verification;
        public static bool HasKeybdSound;
    }
    public static class AudioRecorder
    {
        public static bool VerificationResult;
        public static bool VerifyAudioData(byte[] wav, string hash) => VerificationResult && !string.IsNullOrEmpty(hash);
    }
    public static class WavLoader
    {
        public static AudioClip loaded_clip;
        public static bool FailClipCreation;
        public static AudioClip LoadFromMemory(byte[] wav, string name)
            => FailClipCreation ? null : new AudioClip();
        public static void ReplaceLoadedClip(AudioClip clip) => loaded_clip = clip;
    }
    public static class AtomicFile
    {
        public static void WriteAllBytes(string path, byte[] bytes) => File.WriteAllBytes(path, bytes);
        public static bool WriteNewAllBytes(string path, byte[] bytes)
        {
            if (File.Exists(path)) return false;
            File.WriteAllBytes(path, bytes);
            return true;
        }
    }
    public static class Debug
    {
        public static void LogError(string message) { }
        public static void LogWarning(string message) { }
    }
}
namespace SpectreReplay.Features.Replay
{
    public struct KeybdAudioBlob { public bool HasData; }
    public sealed class ReplayData
    {
        public string FileName { get; set; }
        public string KeybdSoundFileName { get; set; }
        public string KeybdSoundHash { get; set; }
        public string KeybdSoundSourcePath { get; set; }
        public KeybdAudioBlob KeybdAudio { get; set; }
        public KeybdPrefs KeybdPrefs { get; set; }
        __CACHE_PROPERTY__
        public void Reset() { __RESET_LINE__ }
    }
    public static class KeybdAudioCodec
    {
        public static byte[] DecodeToWav(KeybdAudioBlob blob) => null;
    }
    public static class ReplayManagerFixture
    {
        private static void TryLoadKeybdSoundFromBlob(ReplayData data, string path) { }
        __REMOVE_INVALID_PATH_CHARS__
        __TRY_LOAD__
        __DISK_LOAD__
        __IS_PURE_FILE_NAME__
        __EXPORT__

        private static byte[] DataBytes(byte[] wav)
        {
            if (wav == null || wav.Length < 12) return null;
            for (int p = 12; p + 8 <= wav.Length;)
            {
                int size = BitConverter.ToInt32(wav, p + 4);
                if (size < 0 || p + 8L + size > wav.Length) return null;
                if (Encoding.ASCII.GetString(wav, p, 4) == "data")
                {
                    byte[] data = new byte[size];
                    Buffer.BlockCopy(wav, p + 8, data, 0, size);
                    return data;
                }
                p += 8 + size + (size & 1);
            }
            return null;
        }

        public static bool[] Run(byte[] callerInput, string tempRoot)
        {
            Settings.SavePath = tempRoot;
            Settings.KeybdSoundVolume = 10;
            Settings.MicrophoneOffset = 0;
            SpectreState.DebugMode = false;
            SpectreState.debug_skip_Verification = false;
            ADOBase.conductor = null;
            byte[] original = (byte[])callerInput.Clone();

            AudioRecorder.VerificationResult = true;
            var baseline = new ReplayData
            {
                FileName = "LegacyBaseline",
                KeybdSoundFileName = "cloud.wav",
                KeybdSoundHash = "verified"
            };
            LegacyReplayManagerFixture.TryLoadKeybdSoundFromMemory(baseline, callerInput);
            bool legacyNoSound = SpectreState.HasKeybdSound && WavLoader.loaded_clip != null
                && baseline.KeybdSoundMemory == null
                && !ExportKeybdSound(baseline, out _, out string baselineError)
                && baselineError == "no_sound";

            AudioRecorder.VerificationResult = true;
            WavLoader.FailClipCreation = false;
            var loaded = new ReplayData
            {
                FileName = "CloudReplay",
                KeybdSoundFileName = "cloud.wav",
                KeybdSoundHash = "verified",
                KeybdPrefs = new KeybdPrefs
                {
                    HasVolume = true,
                    Volume = 5,
                    HasOffset = true,
                    OffsetMs = 1
                }
            };
            TryLoadKeybdSoundFromMemory(loaded, callerInput);
            bool loadedAndCached = SpectreState.HasKeybdSound && WavLoader.loaded_clip != null
                && loaded.KeybdSoundMemory != null && loaded.KeybdSoundMemory.SequenceEqual(original);

            var filenameOnlyLegacy = new ReplayData
            {
                FileName = "FilenameOnlyLegacy",
                KeybdSoundFileName = "legacy.wav"
            };
            TryLoadKeybdSoundFromMemory(filenameOnlyLegacy, callerInput);
            bool filenameOnlyLegacyPlays = SpectreState.HasKeybdSound && filenameOnlyLegacy.KeybdSoundMemory != null;
            bool legacyExport = ExportKeybdSound(filenameOnlyLegacy, out string legacyPath, out _)
                && DataBytes(File.ReadAllBytes(legacyPath)).SequenceEqual(DataBytes(original));
            string sidecar = Path.Combine(tempRoot, "legacy.wav");
            File.WriteAllBytes(sidecar, original);
            TryLoadKeybdSound(Path.Combine(tempRoot, "renamed.sprp"), filenameOnlyLegacy);
            bool diskLegacyPlays = SpectreState.HasKeybdSound && filenameOnlyLegacy.KeybdSoundSourcePath == sidecar;

            callerInput[44] ^= 0x7F;
            bool callerMutationIsolated = loaded.KeybdSoundMemory != null
                && loaded.KeybdSoundMemory.SequenceEqual(original);

            bool exportOk = ExportKeybdSound(loaded, out string savedPath, out _);
            byte[] exported = exportOk ? DataBytes(File.ReadAllBytes(savedPath)) : null;
            bool volumeAndOffsetApplied = exported != null && exported.Length == 10
                && BitConverter.ToInt16(exported, 0) == 0
                && BitConverter.ToInt16(exported, 2) == 500
                && BitConverter.ToInt16(exported, 4) == -500
                && BitConverter.ToInt16(exported, 6) == 1000
                && BitConverter.ToInt16(exported, 8) == -1000;

            KeybdPrefs mutedPrefs = loaded.KeybdPrefs;
            mutedPrefs.IsMuted = true;
            loaded.KeybdPrefs = mutedPrefs;
            loaded.FileName = "CloudReplayMuted";
            bool muteExportOk = ExportKeybdSound(loaded, out string mutedPath, out _);
            byte[] muted = muteExportOk ? DataBytes(File.ReadAllBytes(mutedPath)) : null;
            bool muteApplied = muted != null && muted.Length == 10;
            for (int i = 0; muteApplied && i < muted.Length; i++) muteApplied &= muted[i] == 0;

            loaded.KeybdPrefs = new KeybdPrefs { HasOffset = true, OffsetMs = -1, HasVolume = true, Volume = 5 };
            loaded.FileName = "CloudReplayEarly";
            bool earlyOk = ExportKeybdSound(loaded, out string earlyPath, out _);
            byte[] early = earlyOk ? DataBytes(File.ReadAllBytes(earlyPath)) : null;
            volumeAndOffsetApplied &= early != null && early.Length == 6
                && BitConverter.ToInt16(early, 0) == -500
                && BitConverter.ToInt16(early, 2) == 1000
                && BitConverter.ToInt16(early, 4) == -1000;

            loaded.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 20 };
            byte[] expectedBoost = { 205, 7, 51, 248, 138, 15, 118, 240 };
            volumeAndOffsetApplied &= ExportKeybdSound(loaded, out string boostedPath, out _)
                && DataBytes(File.ReadAllBytes(boostedPath)).SequenceEqual(expectedBoost);
            loaded.KeybdPrefs = default;
            Settings.KeybdSoundVolume = 20;
            volumeAndOffsetApplied &= ExportKeybdSound(loaded, out string globalBoostedPath, out _)
                && DataBytes(File.ReadAllBytes(globalBoostedPath)).SequenceEqual(expectedBoost);
            Settings.KeybdSoundVolume = 10;

            AudioRecorder.VerificationResult = false;
            var badHash = new ReplayData
            {
                KeybdSoundFileName = "cloud.wav",
                KeybdSoundHash = "bad",
                KeybdSoundMemory = (byte[])original.Clone()
            };
            TryLoadKeybdSoundFromMemory(badHash, original);
            bool badHashNotCached = badHash.KeybdSoundMemory == null && !SpectreState.HasKeybdSound;

            AudioRecorder.VerificationResult = true;
            WavLoader.FailClipCreation = true;
            var badClip = new ReplayData
            {
                KeybdSoundFileName = "cloud.wav",
                KeybdSoundHash = "verified",
                KeybdSoundMemory = (byte[])original.Clone()
            };
            TryLoadKeybdSoundFromMemory(badClip, original);
            bool badClipNotCached = badClip.KeybdSoundMemory == null && !SpectreState.HasKeybdSound;
            WavLoader.FailClipCreation = false;

            loaded.Reset();
            bool resetClearsCache = loaded.KeybdSoundMemory == null;
            return new[] { legacyNoSound, loadedAndCached, callerMutationIsolated,
                filenameOnlyLegacyPlays, volumeAndOffsetApplied, muteApplied, badHashNotCached, badClipNotCached,
                resetClearsCache, legacyExport, diskLegacyPlays };
        }
    }
    public static class LegacyReplayManagerFixture
    {
        private static void TryLoadKeybdSoundFromBlob(ReplayData data, string path) { }
        __LEGACY_TRY_LOAD__
    }
}
public sealed class CurrentPresetFixture { public int inputOffset; }
public sealed class scrConductor { public static CurrentPresetFixture currentPreset = new CurrentPresetFixture(); }
public static class ADOBase { public static scrConductor conductor; }
""";
            fixture = fixture.Replace("__CACHE_PROPERTY__", cacheProperty, StringComparison.Ordinal)
                .Replace("__RESET_LINE__", resetLine, StringComparison.Ordinal)
                .Replace("__REMOVE_INVALID_PATH_CHARS__", MethodSource("RemoveInvalidPathChars"), StringComparison.Ordinal)
                .Replace("__TRY_LOAD__", MethodSource("TryLoadKeybdSoundFromMemory"), StringComparison.Ordinal)
                .Replace("__DISK_LOAD__", MethodSource("TryLoadKeybdSound"), StringComparison.Ordinal)
                .Replace("__LEGACY_TRY_LOAD__", legacyLoad, StringComparison.Ordinal)
                .Replace("__IS_PURE_FILE_NAME__", MethodSource("IsPureFileName"), StringComparison.Ordinal)
                .Replace("__EXPORT__", MethodSource("ExportKeybdSound"), StringComparison.Ordinal);

            string wavTransform = Read(root, @"Features\Replay\Codec\WavAudioTransform.cs");
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Where(p => !string.Equals(p, typeof(Driver).Assembly.Location, StringComparison.OrdinalIgnoreCase))
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("MemoryAudioRepair_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(fixture), CSharpSyntaxTree.ParseText(wavTransform),
                    CSharpSyntaxTree.ParseText(Read(root, @"Features\Replay\Data\KeybdPrefs.cs")),
                    CSharpSyntaxTree.ParseText(Read(root, @"Features\Replay\Codec\BoundedFile.cs")) },
                references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var image = new MemoryStream();
            var emitted = compilation.Emit(image);
            if (!emitted.Success)
                throw new InvalidOperationException(string.Join("; ", emitted.Diagnostics
                    .Where(d => d.Severity == DiagnosticSeverity.Error).Take(8)));

            string tempRoot = Path.Combine(Path.GetTempPath(), "SpectreReplay-AudioRepair-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                var type = Assembly.Load(image.ToArray()).GetType("SpectreReplay.Features.Replay.ReplayManagerFixture");
                var run = type.GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
                var results = (bool[])run.Invoke(null, new object[]
                {
                    MakeWav(1000, 1, new short[] { 1000, -1000, 2000, -2000 }, false), tempRoot
                });
                Check(results[0], "AR25 无缓存云端回放且本地无 WAV 时复现旧 no_sound 行为", "");
                Check(results[1], "AR26 实际内存装载验证/clip 成功后缓存 WAV", "");
                Check(results[2], "AR27 调用方后续修改输入数组不污染缓存", "");
                Check(results[3], "AR33 只有文件名的旧回放仍能装载合法 WAV", "");
                Check(results[4], "AR28 缓存 WAV 导出真实应用0–200%回放音量与偏移", "");
                Check(results[5], "AR29 缓存 WAV 导出真实应用回放静音覆盖", "");
                Check(results[6], "AR30 哈希验证失败时清除且不缓存内存 WAV", "");
                Check(results[7], "AR31 clip 创建失败时不缓存内存 WAV", "");
                Check(results[8], "AR32 ReplayData.Reset 清除会话 WAV 缓存", "");
                Check(results[9], "AR34 可导出无哈希旧回放的原始音频", "");
                Check(results[10], "AR35 本地旧回放按文件名装载无哈希 WAV", "");
            }
            finally
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
        catch (Exception ex)
        {
            Check(false, "AR25-32 实际 ReplayManager WAV 内存导出行为", (ex.InnerException ?? ex).Message);
        }
    }

    private static void OddChunkAndPadding()
    {
        byte[] input = MakeWav(1000, 1, new short[] { 1000, -1000 }, includeOddJunk: true);
        bool ok = WavAudioTransform.TryApply(input, 10, 0, false,
            out byte[] output, out string error);
        Check(ok, "① RIFF odd chunk + padding 可读取并导出", error);
        if (!ok) return;
        Check(Tag(output, 0, "RIFF") && Tag(output, 8, "WAVE"),
            "② 导出头部仍是合法 RIFF/WAVE", "");
        Check(ContainsChunk(output, "JUNK", 3),
            "③ 未知奇数长度块及其 padding 未错位/丢失", "");
        byte[] pcm = FirstData(output);
        Check(pcm != null && pcm.Length == 4 && ReadI16(pcm, 0) == 1000
            && ReadI16(pcm, 2) == -1000,
            "④ odd chunk 后的 PCM 完整保留", "");
    }

    private static void RecordedVolume200()
    {
        foreach (var (bits, floating) in new[] { (8, false), (16, false), (24, false), (32, false), (32, true) })
        {
            int width = bits / 8;
            double fullScale = Math.Pow(2, bits - 1);
            double[] values = { -1, -0.75, -0.25, 0, 0.25, 0.75, floating ? 1 : 1 - 1 / fullScale };
            if (floating) values = values.Concat(new[] { double.NaN, double.PositiveInfinity, 2d, -2d }).ToArray();
            int length = values.Length * width;
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + length + (length & 1));
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((ushort)(floating ? 3 : 1));
            writer.Write((ushort)1);
            writer.Write(1000);
            writer.Write(1000 * width);
            writer.Write((ushort)width);
            writer.Write((ushort)bits);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(length);
            foreach (double value in values)
            {
                if (floating) writer.Write((float)value);
                else
                {
                    long encoded = (long)Math.Round(value * fullScale, MidpointRounding.AwayFromZero);
                    if (bits == 8) writer.Write((byte)(encoded + 128));
                    else for (int b = 0; b < width; b++) writer.Write((byte)(encoded >> (8 * b)));
                }
            }
            if ((length & 1) != 0) writer.Write((byte)0);
            byte[] input = stream.ToArray();
            double[] ReadSamples(byte[] wav)
            {
                byte[] samples = FirstData(wav);
                var decoded = new double[samples.Length / width];
                for (int i = 0; i < decoded.Length; i++)
                {
                    int offset = i * width;
                    if (floating) decoded[i] = BitConverter.ToSingle(samples, offset);
                    else if (bits == 8) decoded[i] = (samples[offset] - 128) / fullScale;
                    else
                    {
                        long raw = 0;
                        for (int b = 0; b < width; b++) raw |= (long)samples[offset + b] << (8 * b);
                        if ((raw & (1L << (bits - 1))) != 0) raw -= 1L << bits;
                        decoded[i] = raw / fullScale;
                    }
                }
                return decoded;
            }
            bool identity = WavAudioTransform.TryApply(input, 10, 0, false, out var normal, out var normalError);
            bool raised = WavAudioTransform.TryApply(input, 20, 0, false, out var loud, out var loudError);
            bool reduced = WavAudioTransform.TryApply(input, 5, 0, false, out var half, out var halfError);
            bool muted = WavAudioTransform.TryApply(input, 20, 0, true, out var mute, out var muteError);
            double[] loudSamples = raised ? ReadSamples(loud) : Array.Empty<double>();
            double[] halfSamples = reduced ? ReadSamples(half) : Array.Empty<double>();
            double tolerance = floating ? 0.000001 : 1 / fullScale;
            bool boosted = loudSamples.Length == values.Length
                && Math.Abs(loudSamples[4] - 0.4588314677411235) <= tolerance
                && Math.Abs(loudSamples[5] - 0.914991421995628) <= tolerance
                && Math.Abs(loudSamples[2] + loudSamples[4]) <= tolerance
                && loudSamples.All(s => double.IsFinite(s) && Math.Abs(s) <= 1);
            Check(identity && normal.SequenceEqual(input) && raised && boosted
                && reduced && halfSamples.Length == values.Length && Math.Abs(halfSamples[4] - 0.125) <= tolerance
                && muted && ReadSamples(mute).All(s => s == 0),
                $"AR42-{(floating ? "FLOAT" : "PCM")}{bits} 录音200%增响并限幅，100%原样、50%兼容、200%可静音",
                string.Join("; ", new[] { normalError, loudError, halfError, muteError }));
        }
    }

    private static void VolumeOffsetMuteStereo()
    {
        // 1000 Hz 下 1 ms 恰好一帧，方便把正/负 offset 方向钉死。
        byte[] input = MakeWav(1000, 2,
            new short[] { 1000, -1000, 2000, -2000, 3000, -3000 }, true);

        bool halfOk = WavAudioTransform.TryApply(input, 5, 1, false,
            out byte[] positive, out string positiveError);
        Check(halfOk, "⑤ 立体声正 offset + 50% volume 变换成功", positiveError);
        if (halfOk)
        {
            byte[] pcm = FirstData(positive);
            Check(pcm != null && pcm.Length == 8
                && ReadI16(pcm, 0) == 1000 && ReadI16(pcm, 2) == -1000
                && ReadI16(pcm, 4) == 1500 && ReadI16(pcm, 6) == -1500,
                "⑥ 正 offset = 裁掉头部，且两声道分别缩放", "");
        }

        bool negativeOk = WavAudioTransform.TryApply(input, 10, -1, false,
            out byte[] negative, out string negativeError);
        Check(negativeOk, "⑦ 立体声负 offset 变换成功", negativeError);
        if (negativeOk)
        {
            byte[] pcm = FirstData(negative);
            Check(pcm != null && pcm.Length == 16
                && ReadI16(pcm, 0) == 0 && ReadI16(pcm, 2) == 0
                && ReadI16(pcm, 4) == 1000 && ReadI16(pcm, 6) == -1000,
                "⑧ 负 offset = 前补静音，不裁掉有效 PCM", "");
        }

        bool muteOk = WavAudioTransform.TryApply(input, 10, 0, true,
            out byte[] muted, out string muteError);
        Check(muteOk, "⑨ 静音覆盖变换成功", muteError);
        if (muteOk)
        {
            byte[] pcm = FirstData(muted);
            bool allZero = pcm != null;
            for (int i = 0; allZero && i < pcm.Length; i++) allZero &= pcm[i] == 0;
            Check(allZero && pcm.Length == 12, "⑩ 静音保持声道/采样率/帧数且 PCM 为零", "");
        }
    }

    private static void MicrophoneFallback()
    {
        bool fallback;
        string a = MicrophoneDevicePolicy.Resolve("old", new[] { "mic-A", "mic-B" }, out fallback);
        Check(a == "mic-A" && fallback, "⑪ 冷启动旧名失效回退第一有效设备", a ?? "null");
        string b = MicrophoneDevicePolicy.Resolve("None", new[] { "mic-A", "mic-B" }, out fallback);
        Check(b == "mic-A" && fallback, "⑫ None 配置回退有效设备", b ?? "null");
        string c = MicrophoneDevicePolicy.Resolve("mic-B", new[] { "mic-A", "mic-B" }, out fallback);
        Check(c == "mic-B" && !fallback, "⑬ 有效设备名保持不变", c ?? "null");
        string d = MicrophoneDevicePolicy.Resolve("mic-A", new[] { "mic-C" }, out fallback);
        Check(d == "mic-C" && fallback, "⑭ 热启动设备变化重新回退", d ?? "null");
        string e = MicrophoneDevicePolicy.Resolve("mic-A", Array.Empty<string>(), out fallback);
        Check(e == null, "⑮ 无设备明确失败，不假成功", "resolved=" + (e ?? "null"));
    }

    private static void FinalMicrophoneDrainBehavior()
    {
        try
        {
            string source = Read(Driver.ProjectDir, @"State\AudioRecorder.cs");
            var root = CSharpSyntaxTree.ParseText(source).GetRoot();
            var recorder = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Single(t => t.Identifier.ValueText == "AudioRecorder");
            string[] helperNames = { "GetSampleRanges", "ProcessAvailableSamples" };
            string helpers = string.Join("\n", recorder.Members.Where(m =>
                m is StructDeclarationSyntax structure && structure.Identifier.ValueText == "SampleRanges"
                || m is MethodDeclarationSyntax method && helperNames.Contains(method.Identifier.ValueText)));
            string fixtureSource = "using System; using System.Collections.Generic; public sealed class Fixture { "
                + helpers + "private readonly List<(int start, int end)> ranges = new();"
                + "private void ProcessRange(int start, int end, int channels) => ranges.Add((start, end));"
                + "public static bool Run() { var f = new Fixture(); int p = -1;"
                + "f.ProcessAvailableSamples(ref p, 5, 16, 1, false); if (p != 5 || f.ranges.Count != 0) return false;"
                + "f.ProcessAvailableSamples(ref p, 8, 16, 1, false); if (p != 8 || f.ranges.Count != 1 || f.ranges[0] != (5, 8)) return false;"
                + "p = 14; f.ranges.Clear(); f.ProcessAvailableSamples(ref p, 3, 16, 1, false);"
                + "if (p != 3 || f.ranges.Count != 2 || f.ranges[0] != (14, 16) || f.ranges[1] != (0, 3)) return false;"
                + "p = 5; f.ranges.Clear(); f.ProcessAvailableSamples(ref p, 5, 16, 1, false);"
                + "if (p != 5 || f.ranges.Count != 0) return false;"
                + "f.ProcessAvailableSamples(ref p, 5, 16, 1, true);"
                + "if (f.ranges.Count != 2 || f.ranges[0] != (5, 16) || f.ranges[1] != (0, 5)) return false;"
                + "f.ranges.Clear(); f.ProcessAvailableSamples(ref p, 7, 16, 1, true);"
                + "if (f.ranges.Count != 2 || f.ranges[0] != (7, 16) || f.ranges[1] != (0, 7)) return false;"
                + "f.ranges.Clear(); f.ProcessAvailableSamples(ref p, -1, 16, 1, false);"
                + "return p == 7 && f.ranges.Count == 0; } }";
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Where(p => !string.Equals(p, typeof(Driver).Assembly.Location, StringComparison.OrdinalIgnoreCase))
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("AudioDrainRepair_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(fixtureSource) }, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var image = new MemoryStream();
            var emitted = compilation.Emit(image);
            if (!emitted.Success)
                throw new InvalidOperationException(string.Join("; ", emitted.Diagnostics
                    .Where(d => d.Severity == DiagnosticSeverity.Error).Take(5)));
            bool rangeBehavior = (bool)Assembly.Load(image.ToArray()).GetType("Fixture")
                .GetMethod("Run").Invoke(null, null);

            var methods = recorder.Members.OfType<MethodDeclarationSyntax>()
                .Where(m => new[] { "StreamProcessingLoop", "CaptureMicrophonePosition", "Update",
                    "StopRecording", "StopAllMicrophones", "FinalizeRecording", "Cleanup" }
                    .Contains(m.Identifier.ValueText))
                .ToDictionary(m => m.Identifier.ValueText, StringComparer.Ordinal);
            Check(rangeBehavior, "AR36 正常增量、回绕、相等位置整环和无效位置都按环形缓冲正确排空",
                rangeBehavior ? "" : "生产区间算法未保留整环");

            string worker = methods["StreamProcessingLoop"].Body.ToString();
            bool mainThreadPosition = methods["CaptureMicrophonePosition"].Body.ToString()
                    .Contains("Microphone.GetPosition(microphoneDevice)", StringComparison.Ordinal)
                && methods["Update"].Body.ToString().Contains("CaptureMicrophonePosition(force: false)", StringComparison.Ordinal)
                && !worker.Contains("Microphone.GetPosition", StringComparison.Ordinal)
                && source.Contains("Stopwatch.GetTimestamp()", StringComparison.Ordinal)
                && source.Contains("pendingMicrophonePositions.TryPeek(out MicrophonePositionSample oldest)", StringComparison.Ordinal)
                && source.Contains("pendingMicrophonePositions.TryDequeue(out _)", StringComparison.Ordinal);
            string stop = methods["StopRecording"].Body.ToString();
            bool stopSnapshotFirst = stop.IndexOf("CaptureMicrophonePosition(force: true)", StringComparison.Ordinal) >= 0
                && stop.IndexOf("CaptureMicrophonePosition(force: true)", StringComparison.Ordinal)
                    < stop.IndexOf("isRecording = false;", StringComparison.Ordinal)
                && worker.Contains("while (isRecording || !pendingMicrophonePositions.IsEmpty)", StringComparison.Ordinal);
            Check(mainThreadPosition && stopSnapshotFirst,
                "AR37 主线程发布位置快照，StopRecording 先追加最终快照再关采集，worker 不调用麦克风位置 API",
                $"mainThreadPosition={mainThreadPosition} stopSnapshotFirst={stopSnapshotFirst}");

            string stopAll = methods["StopAllMicrophones"].Body.ToString();
            int deferredContinue = stopAll.IndexOf("continue;", StringComparison.Ordinal);
            int microphoneProbe = stopAll.IndexOf("Microphone.IsRecording(device)", StringComparison.Ordinal);
            bool stopAllDefersDevice = stopAll.Contains("recorder.StopRecording(End_microphone: true)", StringComparison.Ordinal)
                && stopAll.Contains("recorder.Cleanup(End_microphone: true)", StringComparison.Ordinal)
                && stopAll.Contains("bool deferRecorderDevice = recorder != null && recorder.WorkersRunning;", StringComparison.Ordinal)
                && deferredContinue >= 0 && microphoneProbe >= 0 && deferredContinue < microphoneProbe;
            Check(stopAllDefersDevice,
                "AR38 StopAllMicrophones 同步停录或排队清理，采集线程排空期间不结束归属设备",
                $"stopAllDefersDevice={stopAllDefersDevice}");
        }
        catch (Exception ex)
        {
            Check(false, "AR36 停录最终采样排空", (ex.InnerException ?? ex).Message);
        }
    }

    private static void CaptureFailureBehavior()
    {
        try
        {
            var audioRoot = CSharpSyntaxTree.ParseText(Read(Driver.ProjectDir, @"State\AudioRecorder.cs")).GetRoot();
            var recorder = audioRoot.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Single(t => t.Identifier.ValueText == "AudioRecorder");
            var methods = recorder.Members.OfType<MethodDeclarationSyntax>()
                .Where(m => new[] { "StreamProcessingLoop", "StopRecording", "FinalizeRecording", "Cleanup", "Update" }
                    .Contains(m.Identifier.ValueText))
                .ToDictionary(m => m.Identifier.ValueText, StringComparer.Ordinal);
            var workerCatch = methods["StreamProcessingLoop"].DescendantNodes()
                .OfType<CatchClauseSyntax>().Single();
            string update = methods["Update"].Body.ToString();
            string stop = methods["StopRecording"].Body.ToString();
            var failedFinalize = methods["FinalizeRecording"].DescendantNodes()
                .OfType<IfStatementSyntax>().SingleOrDefault(i => i.Condition.ToString() == "processingFailed");
            string failedFinalizeBody = failedFinalize?.Statement.ToString() ?? "";
            string cleanup = methods["Cleanup"].Body.ToString();

            bool faultStopsPolling = recorder.Members.OfType<FieldDeclarationSyntax>()
                    .Any(f => f.Modifiers.Any(SyntaxKind.VolatileKeyword)
                        && f.Declaration.Variables.Any(v => v.Identifier.ValueText == "processingFailed"))
                && workerCatch.Block.ToString().Contains("processingFailed = true;", StringComparison.Ordinal)
                && update.Contains("if (isRecording && !processingFailed) CaptureMicrophonePosition(force: false);", StringComparison.Ordinal)
                && stop.Contains("if (!processingFailed)", StringComparison.Ordinal)
                && stop.IndexOf("if (!processingFailed)", StringComparison.Ordinal)
                    < stop.IndexOf("isRecording = false;", StringComparison.Ordinal);
            Check(faultStopsPolling,
                "AR39 采集 worker 异常发布失败状态并停止位置轮询，停录时不再请求尾采样",
                $"faultStopsPolling={faultStopsPolling}");

            bool failedAudioDiscarded = failedFinalize != null
                && failedFinalizeBody.Contains("CloseFileStreamQuietly();", StringComparison.Ordinal)
                && failedFinalizeBody.Contains("wavDataBuffer.Clear();", StringComparison.Ordinal)
                && failedFinalizeBody.Contains("File.Delete(currentFilePath)", StringComparison.Ordinal)
                && failedFinalizeBody.Contains("finalizedHash = null;", StringComparison.Ordinal)
                && !failedFinalizeBody.Contains("FinalizeWavFile()", StringComparison.Ordinal)
                && !failedFinalizeBody.Contains("LastStop.PreserveAudio", StringComparison.Ordinal)
                && cleanup.Contains("LastStop?.Complete(finalizedHash)", StringComparison.Ordinal);
            bool discardBehavior = false;
            if (failedAudioDiscarded)
            {
                string fixtureSource = "using System; using System.IO; using System.Collections.Generic; using System.Threading; using System.Security.Cryptography; using UnityEngine; "
                    + "namespace UnityEngine { public static class Debug { public static void LogError(string s) {} public static void LogWarning(string s) {} } } "
                    + "public sealed class FixtureRecorder { bool processingFailed; Thread initThread, processingThread; "
                    + "readonly object bufferLock = new(); readonly object hashLock = new(); readonly List<byte> wavDataBuffer = new(); "
                    + "HashAlgorithm hashAlgorithm; FileStream fileStream; readonly string currentFilePath; string finalizedHash; "
                    + "readonly FakeStop LastStop = new(); public int FinalizeCalls => finalizeCalls; private int finalizeCalls; "
                    + "public FixtureRecorder(string path) { currentFilePath = path; } "
                    + "private void CloseFileStreamQuietly() { if (fileStream != null) { fileStream.Dispose(); fileStream = null; } } "
                    + "private string FinalizeWavFile() { finalizeCalls++; return \"valid-hash\"; } "
                    + methods["FinalizeRecording"].ToString() + " public static bool Run(string path) { File.WriteAllText(path, \"partial PCM\"); "
                    + "var f = new FixtureRecorder(path); f.processingFailed = true; f.FinalizeRecording(); "
                    + "return !File.Exists(path) && f.finalizedHash == null && f.FinalizeCalls == 0 && f.LastStop.PreserveCalls == 0; } } "
                    + "public sealed class FakeStop { public int PreserveCalls; public void PreserveAudio(string path) { PreserveCalls++; } }";
                var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                    .Where(p => !string.Equals(p, typeof(Driver).Assembly.Location, StringComparison.OrdinalIgnoreCase))
                    .Select(p => MetadataReference.CreateFromFile(p));
                var compilation = CSharpCompilation.Create("AudioFaultRepair_" + Guid.NewGuid().ToString("N"),
                    new[] { CSharpSyntaxTree.ParseText(fixtureSource) }, references,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
                using var image = new MemoryStream();
                var emitted = compilation.Emit(image);
                if (!emitted.Success)
                    throw new InvalidOperationException(string.Join("; ", emitted.Diagnostics
                        .Where(d => d.Severity == DiagnosticSeverity.Error).Take(5)));
                string partial = Path.Combine(Path.GetTempPath(), "sr-audio-fault-" + Guid.NewGuid().ToString("N") + ".wav");
                try
                {
                    discardBehavior = (bool)Assembly.Load(image.ToArray()).GetType("FixtureRecorder")
                        .GetMethod("Run").Invoke(null, new object[] { partial });
                }
                finally { if (File.Exists(partial)) File.Delete(partial); }
            }
            Check(failedAudioDiscarded,
                "AR40 采集失败分支不封头、不保留部分 WAV，并仍经 Cleanup 发布失败完成",
                $"failedAudioDiscarded={failedAudioDiscarded}");
            Check(discardBehavior,
                "AR41 实际执行生产 FinalizeRecording 故障分支会删除部分文件、不计算哈希也不发布音频",
                $"discardBehavior={discardBehavior}");

            string patchSource = Read(Driver.ProjectDir, @"Features\Replay\Patches\Patch_Recording.cs");
            var patchRoot = CSharpSyntaxTree.ParseText(patchSource).GetRoot();
            var hit = patchRoot.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Single(t => t.Identifier.ValueText == "Patch_Hit");
            var record = hit.Members.OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == "Record");
            var faultCatch = record.DescendantNodes().OfType<CatchClauseSyntax>().Single();
            var catchReturn = faultCatch.Block.Statements.LastOrDefault() as ReturnStatementSyntax;
            bool recordFaultFailsOpen = catchReturn?.Expression?.IsKind(SyntaxKind.TrueLiteralExpression) == true
                && record.Body.ToString().Contains("if (HitLocked) return false;", StringComparison.Ordinal)
                && record.Body.ToString().Contains("HitInputEvent(controller.playerOne, isAuto, InputEventState.Down)) return false;", StringComparison.Ordinal)
                && hit.Members.OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText.StartsWith("Prefix", StringComparison.Ordinal))
                    .All(m => m.ExpressionBody?.Expression.ToString().StartsWith("Record(", StringComparison.Ordinal) == true);
            Check(recordFaultFailsOpen,
                "RH01 录制异常停录后放行原版命中，保留显式 HitLocked/输入门拦截",
                $"recordFaultFailsOpen={recordFaultFailsOpen}");
        }
        catch (Exception ex)
        {
            Check(false, "AR39/AR40/RH01 录制与采集故障处理", (ex.InnerException ?? ex).Message);
        }
    }

    private static void LifecycleAndLoadShape()
    {
        string root = Driver.ProjectDir;
        string wav = Read(root, @"State\WavLoader.cs");
        string mgr = Read(root, @"Features\Replay\Runtime\ReplayManager.cs");
        string patch = Read(root, @"Features\Replay\Patches\Patch_Playback.cs");
        string settings = Read(root, @"State\Settings.cs");

        Check(wav.Contains("musicSource.Stop()", StringComparison.Ordinal)
            && wav.Contains("musicSource.clip = null", StringComparison.Ordinal)
            && wav.Contains("Object.Destroy(previous)", StringComparison.Ordinal)
            && wav.Contains("ReplaceLoadedClip", StringComparison.Ordinal),
            "⑯ 替换/卸载先停 source、清引用、Destroy 动态 clip", "");
        Check(patch.Contains("WavLoader.SetKeyboardVolume(effectiveVolume);", StringComparison.Ordinal)
            && patch.Contains("effectiveOffsetMs", StringComparison.Ordinal)
            && patch.Contains("if (offsetChanged ||", StringComparison.Ordinal),
            "⑰ 播放每帧应用 volume，offset 改变强制重定位", "");
        Check(settings.Contains("AudioRecorder.ResolveConfiguredDevice", StringComparison.Ordinal)
            && settings.Contains("microphoneSettingsChanged", StringComparison.Ordinal),
            "⑱ Settings.check 处理旧名/None 并只在变化时保存", "");

        Check(mgr.Contains("WavAudioTransform.TryApply(wav, volumeStep, offsetMs, prefs.IsMuted,", StringComparison.Ordinal)
            && mgr.Contains("wav = adjustedWav;", StringComparison.Ordinal)
            && mgr.Contains("prefs.HasVolume ? prefs.Volume : Settings.KeybdSoundVolume", StringComparison.Ordinal)
            && mgr.Contains("prefs.CursorOffsetMs(Settings.MicrophoneOffset,", StringComparison.Ordinal),
            "AR22 导出接入有效覆盖设置并写变换后的 WAV", "");

        int loadStart = mgr.IndexOf("internal static bool LoadReplay(out ReplayData replayData,", StringComparison.Ordinal);
        int loadEnd = mgr.IndexOf("/// <summary>\n    /// 只把回放数据读出来", loadStart < 0 ? 0 : loadStart, StringComparison.Ordinal);
        string loadBody = loadStart >= 0 && loadEnd > loadStart ? mgr.Substring(loadStart, loadEnd - loadStart) : "";
        int readCall = loadBody.IndexOf("ReadReplayData(out loaded", StringComparison.Ordinal);
        int stop = loadBody.IndexOf("SpectreState.PlayActions.StopPlaying", StringComparison.Ordinal);
        int clear = loadBody.IndexOf("WavLoader.ClearLoadedClip", StringComparison.Ordinal);
        Check(readCall >= 0 && stop > readCall && clear > stop,
            "⑲ LoadReplay 在解码成功后才停旧会话/替换音频", "");

        int readStart = mgr.IndexOf("internal static bool ReadReplayData(out ReplayData replayData, byte[] raw", StringComparison.Ordinal);
        int readEnd = mgr.IndexOf("internal static bool LoadReplayAuto", readStart < 0 ? 0 : readStart, StringComparison.Ordinal);
        string readBody = readStart >= 0 && readEnd > readStart ? mgr.Substring(readStart, readEnd - readStart) : "";
        Check(!readBody.Contains("StopPlaying", StringComparison.Ordinal)
            && !readBody.Contains("StopRecording", StringComparison.Ordinal),
            "⑳ decoder-only ReadReplayData 无会话副作用", "");
    }

    private static byte[] MakeWav(int rate, int channels, short[] samples, bool includeOddJunk)
    {
        var chunks = new List<(string id, byte[] payload)>();
        byte[] fmt = new byte[16];
        Put16(fmt, 0, 1);
        Put16(fmt, 2, (short)channels);
        Put32(fmt, 4, rate);
        Put32(fmt, 8, rate * channels * 2);
        Put16(fmt, 12, (short)(channels * 2));
        Put16(fmt, 14, 16);
        chunks.Add(("fmt ", fmt));
        if (includeOddJunk) chunks.Add(("JUNK", new byte[] { 9, 8, 7 }));
        byte[] data = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++) Put16(data, i * 2, samples[i]);
        chunks.Add(("data", data));

        int total = 12;
        foreach (var chunk in chunks) total += 8 + chunk.payload.Length + (chunk.payload.Length & 1);
        byte[] wav = new byte[total];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        Put32(wav, 4, total - 8);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        int cursor = 12;
        foreach (var chunk in chunks)
        {
            Encoding.ASCII.GetBytes(chunk.id).CopyTo(wav, cursor);
            Put32(wav, cursor + 4, chunk.payload.Length);
            Buffer.BlockCopy(chunk.payload, 0, wav, cursor + 8, chunk.payload.Length);
            cursor += 8 + chunk.payload.Length;
            if ((chunk.payload.Length & 1) != 0) wav[cursor++] = 0;
        }
        return wav;
    }

    private static byte[] FirstData(byte[] wav)
    {
        if (wav == null || wav.Length < 12 || !Tag(wav, 0, "RIFF") || !Tag(wav, 8, "WAVE")) return null;
        int end = 8 + (int)Read32(wav, 4);
        for (int p = 12; p + 8 <= end;)
        {
            int size = (int)Read32(wav, p + 4);
            if (size < 0 || p + 8L + size > end) return null;
            if (Tag(wav, p, "data"))
            {
                byte[] data = new byte[size];
                Buffer.BlockCopy(wav, p + 8, data, 0, size);
                return data;
            }
            p += 8 + size + (size & 1);
        }
        return null;
    }

    private static bool ContainsChunk(byte[] wav, string wanted, int wantedSize)
    {
        if (wav == null || wav.Length < 12) return false;
        int end = 8 + (int)Read32(wav, 4);
        for (int p = 12; p + 8 <= end;)
        {
            int size = (int)Read32(wav, p + 4);
            if (size < 0 || p + 8L + size > end) return false;
            if (Tag(wav, p, wanted) && size == wantedSize) return true;
            p += 8 + size + (size & 1);
        }
        return false;
    }

    private static bool Tag(byte[] bytes, int offset, string tag)
        => offset >= 0 && offset + 4 <= bytes.Length
            && bytes[offset] == tag[0] && bytes[offset + 1] == tag[1]
            && bytes[offset + 2] == tag[2] && bytes[offset + 3] == tag[3];

    private static short ReadI16(byte[] bytes, int offset) => (short)Read16(bytes, offset);
    private static ushort Read16(byte[] bytes, int offset)
        => (ushort)(bytes[offset] | (bytes[offset + 1] << 8));
    private static uint Read32(byte[] bytes, int offset)
        => (uint)(bytes[offset] | (bytes[offset + 1] << 8)
            | (bytes[offset + 2] << 16) | (bytes[offset + 3] << 24));
    private static void Put16(byte[] bytes, int offset, int value)
    {
        bytes[offset] = (byte)value;
        bytes[offset + 1] = (byte)(value >> 8);
    }
    private static void Put32(byte[] bytes, int offset, int value)
    {
        bytes[offset] = (byte)value;
        bytes[offset + 1] = (byte)(value >> 8);
        bytes[offset + 2] = (byte)(value >> 16);
        bytes[offset + 3] = (byte)(value >> 24);
    }
    private static string Read(string root, string relative)
        => File.ReadAllText(Path.Combine(root, relative), Encoding.UTF8);

    private static void Check(bool ok, string label, string detail)
    {
        if (ok) Console.WriteLine("    ✓ " + label);
        else
        {
            _fail++;
            Console.WriteLine("    ✗ " + label + (string.IsNullOrEmpty(detail) ? "" : " —— " + detail));
        }
    }
}
