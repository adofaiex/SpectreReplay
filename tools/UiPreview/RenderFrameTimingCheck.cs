using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// Execute the production patches against the real conductor delta block and animation bodies.
// Unity objects are adapters; the installed game's IL is also checked without invoking it.
internal static class RenderFrameTimingCheck
{
    internal static int Run()
    {
        string libs = SrcUtil.GameLibsRoot();
        string harmony = Path.Combine(libs, "0Harmony.dll");
        Assembly.LoadFrom(harmony);
        string GameSource(string name) => File.ReadAllText(Path.Combine(libs, "source/Assembly-CSharp", name + ".cs"));
        var conductor = CSharpSyntaxTree.ParseText(GameSource("scrConductor")).GetRoot();
        var update = conductor.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "Update").Body.Statements;
        int begin = update.Select((s, i) => (s, i)).Single(p => p.s is LocalDeclarationStatementSyntax local
            && local.Declaration.Variables.Any(v => v.Initializer?.Value.ToString() == "songposition_minusi")).i;
        int end = update.Select((s, i) => (s, i)).Single(p => p.s.ToString()
            .Contains("deltaSongPos = Math.Max", StringComparison.Ordinal)).i;
        var property = conductor.DescendantNodes().OfType<PropertyDeclarationSyntax>()
            .Single(p => p.Identifier.ValueText == "songposition_minusi");
        string rawProperty = property.WithIdentifier(SyntaxFactory.Identifier("RawSongPosition")).ToFullString();
        var patches = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir,
            "Features/VideoRender/Patches/VideoRenderPatches.cs")).GetRoot();
        string patchClasses = string.Join("\n", patches.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Where(c => new[] { "Patch_VideoPinSet", "Patch_VideoPinGet", "Patch_VideoPreviousSongPosition" }
                .Contains(c.Identifier.ValueText))
            .Select(c => c.WithMembers(Microsoft.CodeAnalysis.CSharp.SyntaxFactory.List(c.Members.Select(m =>
                m is MethodDeclarationSyntax method ? method.WithAttributeLists(default) : m))).ToFullString()));
        var gfx = CSharpSyntaxTree.ParseText(GameSource("scrGfxFloat")).GetRoot();
        string gfxMethods = string.Join("\n", gfx.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.ValueText is "Update" or "UpdatePosition").Select(m => m.ToFullString()));
        return RenderRepairCheck.RunFixtureWithReferences("FrameTiming", new[] { harmony },
            Boundary + "\npublic sealed class scrConductor { public static scrConductor instance;\n"
            + "private double _songposition_minusi; public double deltaSongPos, dspTime, dspTimeSong, addoffset;\n"
            + "public static float calibration_i; public Song song = new();\n" + rawProperty
            + "\npublic double songposition_minusi { get { double result = RawSongPosition; Patch_VideoPinGet.Postfix(ref result); return result; }\n"
            + "set { Patch_VideoPinSet.Prefix(ref value); RawSongPosition = value; } }\n"
            + "\n[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]\n"
            + "public void Update() {\n" + string.Join("\n", update.Skip(begin).Take(end - begin + 1)) + "\n}\n}\n"
            + "public sealed class GfxSubject : ADOBase { public float c, amplitude = 1, period = 1, swingoffsetpct;\n"
            + "public bool isPortalShaking, useLocalPos; public UnityEngine.Vector2 start; public FakeTransform transform = new();\n"
            + gfxMethods + "\npublic void Tick() => Update(); }\n"
            + "namespace SpectreReplay.Features.VideoRender {\nusing HarmonyLib; using System.Reflection; using System.Reflection.Emit;\n"
            + patchClasses + "\n}\n", Fixture.Replace("__GAME_DLL__", Path.Combine(libs, "Assembly-CSharp.dll").Replace("\\", "/")));
    }

    internal static string CursorJobSource()
    {
        var root = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir,
            "Features/VideoRender/Pipeline/VideoRenderJob.cs")).GetRoot();
        var loop = root.DescendantNodes().OfType<WhileStatementSyntax>()
            .Select(w => w.Statement).OfType<BlockSyntax>()
            .Single(b => b.Statements.OfType<LocalDeclarationStatementSyntax>()
                .Any(s => s.Declaration.Variables.Any(v => v.Identifier.ValueText == "frameTicks")));
        // Keep the original order and complete timeline branch. Drop only diagnostics,
        // cancellation and resolution adapters outside that branch, not clock decisions.
        var statements = loop.Statements.Where(s =>
            s is YieldStatementSyntax y && y.Expression?.ToString() == "new WaitForEndOfFrame()"
            || s is LocalDeclarationStatementSyntax local && local.Declaration.Variables
                .Any(v => v.Identifier.ValueText is "frameSongPosition" or "repeats")
            || s is IfStatementSyntax branch && (branch.Condition.ToString() == "conductor != null && conductor.song != null"
                || branch.Condition.ToString().StartsWith("UseKeySounds == true", StringComparison.Ordinal)
                || branch.Condition.ToString() == "repeats > 0")
            || s.ToString() is "mixdown.CaptureFrame();" or "frameIndex++;");
        return """
using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using SpectreReplay.Features.VideoRender;
internal sealed class CaptureSubject
{
    public VideoFrameSource frames;
    public VideoRender.RenderRange range;
    public scrConductor conductor = new();
    public int fps, outputFps, frameIndex, capturedFrames, reAnchors = 4, endFrame = -1, tailFrames, hardStop;
    public bool timelinePinned = true;
    public int outputFrameIndex;
    public bool rangeCaptureStarted = true;
    public double anchorSongPosition, pinnedElapsed, replayEndSongPosition = 10;
    public bool UseKeySounds;
    public int firstSoundKey;
    public double soundStart = double.NaN, soundRate;
    public sealed class Options { public bool Bga; }
    public Options options = new();
    private static class KeySoundPlayer
    {
        public static Func<double, double> ForExport(int first, double start, double rate, int sampleRate, int channels)
            => seconds => start + seconds * rate;
    }
    public RenderClock clock;
    public Queue<int> captureRepeats = new();
    public Mixdown mixdown = new();
    private void NotifyFailed(string message) { throw new InvalidOperationException(message); }
    private void LogTiming(string message) { }
    public IEnumerator Step()
    {
""" + string.Join("\n", statements) + "\n}\n}\n";
    }

    private const string Boundary = """
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using SpectreReplay.Features.VideoRender;
public sealed class Song { public float pitch = 1, time; }
public static class GCS { public static bool d_oldConductor, d_webglConductor; }
public static class scrMisc { public static float Remap(float x, float a, float b, float c, float d) => c + (x-a)/(b-a)*(d-c); }
public class ADOBase { public static Controller controller = new(); }
public sealed class Controller { public float d_speed = 1; }
public sealed class FakeTransform
{
    public float Y;
    public void LocalMoveXY(float x, float y) => Y = y;
    public void MoveXY(float x, float y) => Y = y;
}
namespace UnityEngine
{
    public struct Vector2 { public float x, y; }
    public static class Mathf { public static float Sin(float x) => MathF.Sin(x); }
}
namespace SpectreReplay.Features.VideoRender
{
    internal static class VideoRender
    {
        internal static bool Active, TimePinned;
        internal static double PinnedSongPosition;
        internal struct RenderRange { internal bool Enabled; internal double StartSongPosition; }
        internal static bool TryReadPinnedPosition(out double position)
        { position = PinnedSongPosition; return TimePinned && Active; }
    }
}
""";

    private const string Fixture = """
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SpectreReplay.Features.VideoRender;
public static class RenderRepairFixture_FrameTiming
{
    private static void Check(List<string> results, bool ok, string label) => results.Add((ok ? "✓ " : "✗ ") + label);
    private static bool Near(double a, double b) => Math.Abs(a-b) < 1e-6;
    // Harmony's method copier uses BinaryFormatter, removed in .NET 10. Read IL and
    // emit the isolated managed delta method directly; do not detour any real game method.
    private static List<CodeInstruction> ReadInstructions(MethodInfo method, ILGenerator il, bool game)
    {
        var opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(OpCode)).Select(f => (OpCode)f.GetValue(null))
            .ToDictionary(o => (ushort)o.Value);
        byte[] bytes = method.GetMethodBody().GetILAsByteArray();
        var labels = new Dictionary<int, Label>();
        Label At(int offset) { if (!labels.TryGetValue(offset, out Label label)) labels[offset] = label = il.DefineLabel(); return label; }
        var entries = new List<(int offset, CodeInstruction instruction)>();
        var gameGetter = AccessTools.PropertyGetter(method.DeclaringType, "songposition_minusi");
        var gameSetter = AccessTools.PropertySetter(method.DeclaringType, "songposition_minusi");
        var gameDelta = AccessTools.Field(method.DeclaringType, "deltaSongPos");
        using var reader = new System.IO.BinaryReader(new System.IO.MemoryStream(bytes));
        while (reader.BaseStream.Position < bytes.Length)
        {
            int offset = (int)reader.BaseStream.Position;
            ushort value = reader.ReadByte();
            if (value == 0xfe) value = (ushort)(0xfe00 | reader.ReadByte());
            OpCode opcode = opcodes[value]; object operand = null;
            switch (opcode.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineI: operand = reader.ReadSByte(); break;
                case OperandType.InlineI: operand = reader.ReadInt32(); break;
                case OperandType.InlineI8: operand = reader.ReadInt64(); break;
                case OperandType.ShortInlineR: operand = reader.ReadSingle(); break;
                case OperandType.InlineR: operand = reader.ReadDouble(); break;
                case OperandType.ShortInlineVar: operand = reader.ReadByte(); break;
                case OperandType.InlineVar: operand = reader.ReadInt16(); break;
                case OperandType.ShortInlineBrTarget:
                    int shortJump = reader.ReadSByte(); operand = At((int)reader.BaseStream.Position + shortJump); break;
                case OperandType.InlineBrTarget:
                    int jump = reader.ReadInt32(); operand = At((int)reader.BaseStream.Position + jump); break;
                case OperandType.InlineSwitch:
                    int count = reader.ReadInt32(); var jumps = new int[count];
                    for (int i = 0; i < count; i++) jumps[i] = reader.ReadInt32();
                    int origin = (int)reader.BaseStream.Position; operand = jumps.Select(j => At(origin+j)).ToArray(); break;
                default:
                    int token = reader.ReadInt32();
                    if (game)
                    {
                        operand = token;
                        if (token == gameGetter.MetadataToken && opcode.OperandType == OperandType.InlineMethod)
                            operand = AccessTools.PropertyGetter(typeof(scrConductor), "songposition_minusi");
                        if (token == gameSetter.MetadataToken && opcode.OperandType == OperandType.InlineMethod)
                            operand = AccessTools.PropertySetter(typeof(scrConductor), "songposition_minusi");
                        if (token == gameDelta.MetadataToken && opcode.OperandType == OperandType.InlineField)
                            operand = AccessTools.Field(typeof(scrConductor), "deltaSongPos");
                    }
                    else operand = opcode.OperandType == OperandType.InlineString
                        ? (object)method.Module.ResolveString(token) : method.Module.ResolveMember(token);
                    break;
            }
            entries.Add((offset, new CodeInstruction(opcode, operand)));
        }
        foreach (var entry in entries)
            if (labels.TryGetValue(entry.offset, out Label label)) entry.instruction.labels.Add(label);
        return entries.Select(e => e.instruction).ToList();
    }
    private static List<CodeInstruction> GameInstructions()
    {
        Type conductor = Assembly.LoadFrom("__GAME_DLL__").GetType("scrConductor");
        var scratch = new DynamicMethod("inspect", typeof(void), Type.EmptyTypes);
        return ReadInstructions(AccessTools.Method(conductor, "Update"), scratch.GetILGenerator(), true);
    }
    private static Action<scrConductor> DeltaUpdate()
    {
        MethodInfo method = AccessTools.Method(typeof(scrConductor), "Update");
        var copy = new DynamicMethod("delta", typeof(void), new[] { typeof(scrConductor) }, typeof(scrConductor).Module, true);
        var il = copy.GetILGenerator();
        foreach (var local in method.GetMethodBody().LocalVariables) il.DeclareLocal(local.LocalType);
        foreach (var instruction in Patch_VideoPreviousSongPosition.Transpiler(ReadInstructions(method, il, false)))
        {
            foreach (Label label in instruction.labels) il.MarkLabel(label);
            OpCode op = instruction.opcode;
            switch (instruction.operand)
            {
                case null: il.Emit(op); break;
                case Label label: il.Emit(op, label); break;
                case Label[] labels: il.Emit(op, labels); break;
                case MethodInfo info: il.Emit(op, info); break;
                case ConstructorInfo info: il.Emit(op, info); break;
                case FieldInfo info: il.Emit(op, info); break;
                case Type type: il.Emit(op, type); break;
                case string text: il.Emit(op, text); break;
                case byte number: il.Emit(op, number); break;
                case sbyte number: il.Emit(op, number); break;
                case short number: il.Emit(op, number); break;
                case int number: il.Emit(op, number); break;
                case long number: il.Emit(op, number); break;
                case float number: il.Emit(op, number); break;
                case double number: il.Emit(op, number); break;
                default: throw new InvalidOperationException("Unsupported fixture operand " + instruction);
            }
        }
        return (Action<scrConductor>)copy.CreateDelegate(typeof(Action<scrConductor>));
    }
    private static bool Reject(List<CodeInstruction> instructions)
    {
        try { Patch_VideoPreviousSongPosition.Transpiler(instructions).ToList(); return false; }
        catch (InvalidOperationException) { return true; }
        catch { return false; }
    }
    public static string[] Run()
    {
        var results = new List<string>();
        var original = GameInstructions();
        var opcodes = original.Select(i => i.opcode).ToArray();
        var operands = original.Select(i => i.operand).ToArray();
        var labels = original.Select(i => i.labels.ToArray()).ToArray();
        var blocks = original.Select(i => i.blocks.ToArray()).ToArray();
        var rewritten = Patch_VideoPreviousSongPosition.Transpiler(original).ToList();
        var changed = Enumerable.Range(0, rewritten.Count).Where(i => rewritten[i].opcode != opcodes[i]
            || !Equals(rewritten[i].operand, operands[i])).ToArray();
        bool shape = changed.Length == 1 && rewritten[changed[0]].Calls(AccessTools.Method(typeof(Patch_VideoPreviousSongPosition), "ReadPrevious"))
            && Enumerable.Range(0, rewritten.Count).All(i => labels[i].SequenceEqual(rewritten[i].labels) && blocks[i].SequenceEqual(rewritten[i].blocks));
        var duplicate = GameInstructions(); duplicate.AddRange(GameInstructions());
        Check(results, shape && Reject(new()) && Reject(duplicate),
            "FPS01 real r150 delta IL changes only previous read, preserves labels/blocks and rejects missing/ambiguous shapes");

        try
        {
            Action<scrConductor> update = DeltaUpdate();
            bool animated = true, controls = true;
            foreach (int fps in new[] { 15, 59, 60, 120, 480 })
            foreach (int mode in new[] { 0, 1, 2 })
            {
                GCS.d_oldConductor = mode == 1; GCS.d_webglConductor = mode == 2;
                VideoRender.Active = VideoRender.TimePinned = false;
                var conductor = new scrConductor(); scrConductor.instance = conductor;
                conductor.songposition_minusi = 0;
                var gfx = new GfxSubject();
                VideoRender.Active = VideoRender.TimePinned = true;
                for (int frame = 1; frame <= fps; frame++)
                {
                    VideoRender.PinnedSongPosition = frame / (double)fps;
                    update(conductor); gfx.Tick();
                    animated &= Near(conductor.deltaSongPos, 1.0 / fps) && Near(conductor.songposition_minusi, frame / (double)fps);
                }
                animated &= Math.Abs(gfx.c - 1) < 1e-5 && Math.Abs(gfx.transform.Y - Math.Sin(1)) < 1e-5;
                // A repeated Update during backpressure and a rewind must not manufacture time.
                update(conductor); controls &= Near(conductor.deltaSongPos, 0);
                VideoRender.PinnedSongPosition = 0.25;
                update(conductor); controls &= Near(conductor.deltaSongPos, 0);
                VideoRender.PinnedSongPosition += 1.0/fps;
                update(conductor); controls &= Near(conductor.deltaSongPos, 1.0/fps);
                foreach ((bool active, bool pinned) in new[] { (false, false), (false, true), (true, false) })
                {
                    VideoRender.Active = false; VideoRender.TimePinned = false;
                    conductor.song.pitch = 1.4f; conductor.songposition_minusi = 2;
                    double expected = conductor.songposition_minusi;
                    VideoRender.Active = active; VideoRender.TimePinned = pinned;
                    controls &= Near(Patch_VideoPreviousSongPosition.ReadPrevious(conductor), expected);
                    update(conductor); controls &= Near(conductor.deltaSongPos, 0);
                }
                VideoRender.Active = VideoRender.TimePinned = false;
                conductor.songposition_minusi = 4;
                VideoRender.Active = VideoRender.TimePinned = true;
                VideoRender.PinnedSongPosition = 4 + 1.0/fps;
                update(conductor); controls &= Near(conductor.deltaSongPos, 1.0/fps);
            }
            Check(results, animated, "FPS02 pinned real conductor delta drives official floating animation across simulation FPS and normal/old/WebGL branches");
            Check(results, controls, "FPS03 repeat/rewind/reentry preserve delta semantics and inactive/unpinned reads preserve the original WebGL getter");
        }
        finally
        {
            VideoRender.Active = VideoRender.TimePinned = false;
        }
        return results.ToArray();
    }
}
""";
}
