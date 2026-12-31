using System;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// Execute the production call-site rewrite with CLR-validated instance and static stacks.
internal static class JrpCompatCheck
{
    internal static int Run()
    {
        var root = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir,
            "Features/VideoRender/Pipeline/RenderOverlayCapture.cs")).GetRoot();
        string[] names = { "RainClockTranspiler", "RainClockToStopwatchTicks", "RainClockInstanceToStopwatchTicks" };
        string methods = string.Join("\n", root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(method => names.Contains(method.Identifier.ValueText))
            .Select(method => method.ToFullString()));
        return RenderRepairCheck.RunFixture("JrpCompat", """
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
namespace SpectreReplay.Features.VideoRender
{
    internal static class RenderOverlayCapture
    {
        internal const long ExpectedTicks = 76543210L;
        internal static long RainClockTicks() => ExpectedTicks;
        internal static List<CodeInstruction> Rewrite(params CodeInstruction[] instructions)
            => RainClockTranspiler(instructions).ToList();
""" + methods + "\n}\n}", Fixture);
    }

    private const string Fixture = """
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SpectreReplay.Features.VideoRender;

namespace UnityEngine
{
    internal static class Debug
    {
        internal static void LogWarning(object message) { }
    }
}

namespace HarmonyLib
{
    public enum ExceptionBlockType { BeginExceptionBlock, EndExceptionBlock }

    public struct ExceptionBlock
    {
        public ExceptionBlockType blockType;
        public Type catchType;
        public ExceptionBlock(ExceptionBlockType blockType, Type catchType = null)
        {
            this.blockType = blockType;
            this.catchType = catchType;
        }
    }

    public sealed class CodeInstruction
    {
        public OpCode opcode;
        public object operand;
        public List<Label> labels = new();
        public List<ExceptionBlock> blocks = new();
        public CodeInstruction(OpCode opcode, object operand = null)
        {
            this.opcode = opcode;
            this.operand = operand;
        }
    }

    public static class AccessTools
    {
        public static MethodInfo Method(Type type, string name)
            => type.GetMethod(name, BindingFlags.Static | BindingFlags.Instance
                | BindingFlags.Public | BindingFlags.NonPublic);
    }
}

namespace InstanceInput
{
    public sealed class KeyViewer
    {
        public long ToStopwatchTicks(long eventTicks) => eventTicks + 100L;
    }
}

namespace StaticInput
{
    public static class KeyViewer
    {
        public static long ToStopwatchTicks(long eventTicks) => eventTicks + 200L;
        public static long CurrentTicks => -1L;
    }
}

public sealed class KeyEvent
{
    public readonly int Label;
    public readonly int Key;
    public readonly bool Pressed;
    public readonly long Time;
    public KeyEvent(int label, int key, bool pressed, long time)
    {
        Label = label;
        Key = key;
        Pressed = pressed;
        Time = time;
    }
}

public static class RenderRepairFixture_JrpCompat
{
    public static string[] Run()
    {
        var results = new List<string>();
        Check(results, "JRP-CALL-INSTANCE instance call consumes its receiver before KeyEvent construction", () =>
        {
            MethodInfo converter = AccessTools.Method(typeof(InstanceInput.KeyViewer), "ToStopwatchTicks");
            var instructions = EventPrefix().Concat(new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, converter)
            }).Concat(EventSuffix()).ToArray();
            var rewritten = RenderOverlayCapture.Rewrite(instructions);
            var invoke = (Func<InstanceInput.KeyViewer, long, KeyEvent>)Compile(rewritten,
                typeof(KeyEvent), typeof(InstanceInput.KeyViewer), typeof(long))
                .CreateDelegate(typeof(Func<InstanceInput.KeyViewer, long, KeyEvent>));
            KeyEvent actual = invoke(new InstanceInput.KeyViewer(), 17L);
            return !converter.IsStatic && ValidEvent(actual) && PreservesMetadata(converter);
        });
        Check(results, "JRP-CALL-STATIC static call retains its single-argument stack", () =>
        {
            MethodInfo converter = AccessTools.Method(typeof(StaticInput.KeyViewer), "ToStopwatchTicks");
            var instructions = EventPrefix().Concat(new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, converter)
            }).Concat(EventSuffix()).ToArray();
            var invoke = (Func<long, KeyEvent>)Compile(RenderOverlayCapture.Rewrite(instructions),
                typeof(KeyEvent), typeof(long)).CreateDelegate(typeof(Func<long, KeyEvent>));
            return converter.IsStatic && ValidEvent(invoke(19L)) && PreservesMetadata(converter);
        });
        Check(results, "JRP-CALL-GETTER static CurrentTicks getter executes the virtual clock", () =>
        {
            MethodInfo getter = typeof(StaticInput.KeyViewer).GetProperty("CurrentTicks").GetGetMethod();
            var rewritten = RenderOverlayCapture.Rewrite(
                new CodeInstruction(OpCodes.Call, getter),
                new CodeInstruction(OpCodes.Ret));
            var invoke = (Func<long>)Compile(rewritten, typeof(long)).CreateDelegate(typeof(Func<long>));
            return invoke() == RenderOverlayCapture.ExpectedTicks && PreservesMetadata(getter);
        });
        return results.ToArray();
    }

    private static IEnumerable<CodeInstruction> EventPrefix()
        => new[] { new CodeInstruction(OpCodes.Ldc_I4_2), new CodeInstruction(OpCodes.Ldc_I4_3),
            new CodeInstruction(OpCodes.Ldc_I4_1) };

    private static IEnumerable<CodeInstruction> EventSuffix()
        => new[] { new CodeInstruction(OpCodes.Newobj, typeof(KeyEvent).GetConstructor(
            new[] { typeof(int), typeof(int), typeof(bool), typeof(long) })), new CodeInstruction(OpCodes.Ret) };

    private static bool ValidEvent(KeyEvent actual)
        => actual.Label == 2 && actual.Key == 3 && actual.Pressed
            && actual.Time == RenderOverlayCapture.ExpectedTicks;

    private static bool PreservesMetadata(MethodInfo target)
    {
        var labelGenerator = new DynamicMethod("JrpLabels", typeof(void), Type.EmptyTypes).GetILGenerator();
        var call = new CodeInstruction(OpCodes.Call, target);
        call.labels.Add(labelGenerator.DefineLabel());
        call.labels.Add(labelGenerator.DefineLabel());
        call.blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
        call.blocks.Add(new ExceptionBlock(ExceptionBlockType.EndExceptionBlock));
        Label[] labels = call.labels.ToArray();
        ExceptionBlock[] blocks = call.blocks.ToArray();
        var rewritten = RenderOverlayCapture.Rewrite(call);
        return rewritten.Count == 1 && rewritten[0].opcode == OpCodes.Call
            && !Equals(rewritten[0].operand, target)
            && rewritten[0].labels.SequenceEqual(labels) && rewritten[0].blocks.SequenceEqual(blocks);
    }

    private static DynamicMethod Compile(IEnumerable<CodeInstruction> instructions, Type result, params Type[] parameters)
    {
        var method = new DynamicMethod("JrpCall_" + Guid.NewGuid().ToString("N"), result, parameters,
            typeof(RenderOverlayCapture).Module, true);
        ILGenerator il = method.GetILGenerator();
        foreach (CodeInstruction instruction in instructions)
        {
            foreach (Label label in instruction.labels) il.MarkLabel(label);
            switch (instruction.operand)
            {
                case null: il.Emit(instruction.opcode); break;
                case MethodInfo called: il.Emit(instruction.opcode, called); break;
                case ConstructorInfo constructor: il.Emit(instruction.opcode, constructor); break;
                default: throw new InvalidOperationException("Unsupported fixture operand " + instruction.operand);
            }
        }
        return method;
    }

    private static void Check(List<string> results, string label, Func<bool> run)
    {
        try { results.Add((run() ? "✓ " : "✗ ") + label); }
        catch (Exception exception) { results.Add("✗ " + label + " (" + exception.GetType().Name + ")"); }
    }
}
""";
}
