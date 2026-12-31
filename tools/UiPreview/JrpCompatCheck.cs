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
        string Read(string path) => SrcUtil.Source(Driver.ProjectDir, "Features/" + path);
        var player = CSharpSyntaxTree.ParseText(Read("Replay/Runtime/ReplayPlayer.cs")).GetRoot()
            .DescendantNodes().OfType<MethodDeclarationSyntax>();
        var pump = player.Single(m => m.Identifier.Text == "PumpInput" && m.ParameterList.Parameters.Count == 2);
        var stop = player.Single(m => m.Identifier.Text == "Stop").Body.Statements;
        var release = stop.SkipWhile(s => !s.ToString().Contains("ManagedInput.SnapshotHeld"))
            .TakeWhile(s => !s.ToString().StartsWith("ManagedInput.Clear()"));
        return RenderRepairCheck.RunFixture("JrpCompat", Fixture,
            Read("VideoRender/Pipeline/RenderOverlayCapture.cs"),
            Read("Replay/Runtime/AsyncInputInjector.cs"), Read("Replay/Data/keyEvent.cs"),
            Boundary.Replace("__PUMP__", pump.ToString()).Replace("__RELEASE__", string.Join("\n", release)));
    }

    // Only the JRP listener receives direct deliveries. A second listener counts every game broadcast.
    private const string Boundary = """
using System;
using System.Collections.Generic;
using System.Reflection;
using SpectreReplay.Features.Replay;
using SpectreReplay.Features.VideoRender;
using UnityEngine;
using static SpectreReplay.SpectreState;
namespace UnityEngine {
    public class Component { }
    public class Camera { }
    public enum KeyCode { None, Menu }
    public enum RenderMode { ScreenSpaceCamera, ScreenSpaceOverlay }
    public struct Vector2 {
        public float x, y;
        public Vector2(float x, float y) { this.x = x; this.y = y; }
    }
    public class RectTransform {
        public Vector2 sizeDelta { get; set; }
        public Vector2 lossyScale = new(1, 1);
        public Canvas parent = new() { renderMode = RenderMode.ScreenSpaceOverlay };
        public T GetComponentInParent<T>() where T : class => parent as T;
    }
    public class Canvas {
        public Canvas rootCanvas => this;
        public RenderMode renderMode; public Camera worldCamera; public int sortingOrder;
        public T[] GetComponents<T>() => Array.Empty<T>();
    }
    public static class Application { public static bool isFocused = true; }
    public static class Time { public static int frameCount = 1; }
    public static class AudioSettings { public static double dspTime = 50; }
}
namespace SkyHook {
    public enum EventType { KeyPressed, KeyReleased }
    public enum KeyLabel { Unknown, Q }
    public struct SkyHookEvent {
        public long TimeSec; public uint TimeSubsecNano; public EventType Type; public ushort Key; public KeyLabel Label;
        public long GetTimeInTicks() => DateTime.UnixEpoch.Ticks + TimeSec * TimeSpan.TicksPerSecond + TimeSubsecNano / 100;
    }
    public static class SkyHookKeyMapper {
        public static KeyLabel NativeKeyCodeToKeyLabel(ushort vk) => KeyLabel.Q;
        public static KeyLabel UnityKeyToSkyHookKey(KeyCode k) => KeyLabel.Unknown;
        public static ushort KeyLabelToNativeKeyCode(KeyLabel k) => 81;
    }
    class SkyHookManager {
        public static SkyHookManager Instance = new(); public bool isHookActive = true;
        public static int Broadcasts;
        public static Action<SkyHookEvent> KeyUpdated = edge => {
            Broadcasts++;
            JipperResourcePack.KeyViewerContents.KeyViewer.Instance.Receive(edge);
        };
    }
}
namespace JipperResourcePack.KeyViewerContents {
    public sealed class RawRain { public float FinalSizeY; public float Other; }
    public sealed class KeyViewer {
        public static KeyViewer Instance = new();
        public static System.Diagnostics.Stopwatch Stopwatch = new();
        public static long CurrentTicks => Stopwatch.Elapsed.Ticks;
        public static readonly List<(ushort Key, bool Down, long Time)> Events = new();
        public static Func<KeyViewer,long,long> ConvertTicks;
        private long ToStopwatchTicks(long ticks) => -1;
        public void Receive(SkyHook.SkyHookEvent edge) => OnKeyEvent(edge);
        private void OnKeyEvent(SkyHook.SkyHookEvent edge) => Events.Add((edge.Key,
            edge.Type == SkyHook.EventType.KeyPressed, ConvertTicks(this, edge.GetTimeInTicks())));
        private class KeyViewerUpdater { void Update() { } }
    }
    class RainManager { void Update() { } }
}
namespace Quartz.Features.KeyViewer {
    static class KvExternalDriver {
        public static Func<double> Clock;
        static double origin;
        public static float Now => (float)(Clock() - origin);
        public static void Begin(Func<double> clock) { Clock = clock; origin = clock(); }
        public static void Key(KeyCode key, bool down) { }
        public static void End() => Clock = null;
    }
}
namespace SpectreReplay.Features.VideoRender {
    static class VideoRender {
        public static bool Active = true, CaptureInProgress, CapturesWholeScreen;
        public static double Position;
        public static bool TryReadPinnedPosition(out double position) { position = Position; return Active; }
    }
    static class UnscaledDeltaPin {
        public static bool Installed;
        public static double CurrentUnscaledD;
        public static double Elapsed => CurrentUnscaledD - 65536;
    }
}
namespace SpectreReplay {
    static class Settings { public static List<string> RenderOverlayExcludeTypes = new(); public static ushort[] key_code_convert = new ushort[256]; }
    static class SpectreState {
        public static int KeyEventIndex;
        public static bool is_playing = true;
        public static Data data = new();
        public static byte[] CurrKeyState = new byte[256];
    }
    class Data { public List<Features.Replay.KeyEvent> KeyEvents = new(); }
    static class PatchManager {
        public static HashSet<MethodInfo> Hooks = new(); public static string FailOn;
        public static void RegisterManualPrefix(MethodInfo target, MethodInfo patch) => Hooks.Add(target);
        public static void RegisterManualTranspiler(MethodInfo target, MethodInfo patch) {
            if (target.Name == FailOn) throw new InvalidOperationException("test install failure");
            Hooks.Add(target);
        }
        public static void UnpatchManualTranspiler(MethodInfo target) => Hooks.Remove(target);
        public static void UnpatchManualPrefix(MethodInfo target) => Hooks.Remove(target);
    }
    namespace PatchShared { static class SpectrePatchHub { public static bool IsApplied(Type type) => true; } }
}
class scrConductor {
    public class Clip { public float pitch=1; }
    public Clip song=new(); public double addoffset, dspTimeSong=50; public static double calibration_i;
}
static class ADOBase { public static scrConductor conductor=new(); }
class RDInputType_AsyncKeyboard { public bool isActive; }
static class RDInput { public static RDInputType_AsyncKeyboard asyncKeyboard, asyncKeyboardLeft, asyncKeyboardRight; }
namespace SpectreReplay.Features.Replay {
    static class ManagedInput {
        public static bool Mirror = true;
        public static int GameEdges;
        public static bool IsGameplayHeld(ushort key) => false;
        public static bool IsModHotkey(int key) => false;
        public static void MarkNativeKeysForCleanup() { }
        public static void MarkNativeKeyForCleanup(ushort key) { }
        public static void InvalidateNativeTakeover() { }
        public static long OrderInjectionTick(ushort key, bool pressed, long tick) => tick;
        public static void AssociateInjectedEvent(ushort source, ushort key, bool down, bool before, bool after, long tick) { }
        public static List<ushort> SnapshotHeld(bool includePendingReleases) => new();
        public static bool Note(ushort key, bool pressed, ushort source, out bool changed, out ushort vk) {
            GameEdges++; vk = key; return changed = true;
        }
        public static class Countdown {
            static readonly HashSet<ushort> held = new();
            public static bool Owns(ushort key) => held.Contains(key);
            public static bool IsHeld(ushort key) => held.Contains(key);
            public static bool Track(ushort source, ushort mapped, bool pressed, out ushort vk) {
                vk = mapped; return pressed ? held.Add(source) : held.Remove(source);
            }
        }
    }
    static class KeyboardSimulation {
        public static int Sent;
        public struct INPUT { }
        public static bool SampleKeyState(byte[] keys) => false;
        public static INPUT MakeInput(byte vk,bool down,bool extended) => new();
        public static void SendInputs(List<INPUT> keys) => Sent += keys.Count;
    }
    static class Patch_MirrorEchoSuppressor { }
    static class KeySoundPlayer { public static void Pump(double position,scrConductor c) { } }
    static class ReplayInputBridge { public static void Edge(ushort vk,bool pressed) { } }
    static class QuartzLiveBridge { public static void Edge(ushort vk,bool pressed) { } }
    static class ReplayPlayer {
        static readonly List<KeyboardSimulation.INPUT> _inputBuffer = new();
        static int _pendingCountdownEnd;
        static double _gameplayStart = 0;
        static bool _pendingFirstKeyLog, _mirrorUsedThisPlayback, _loggedMirrorFallback;
        static bool IsBlockedKey(ushort key) => false;
        static bool IsExtendedKey(ushort key) => false;
        static void ReleaseLeakedKey(ushort key) => throw new InvalidOperationException();
        public static void Stop() { __RELEASE__ }
        public static void Pump(double position, float pitch, params KeyEvent[] events) {
            VideoRender.VideoRender.Position = position;
            ADOBase.conductor.song.pitch = pitch;
            ADOBase.conductor.dspTimeSong = AudioSettings.dspTime - position / pitch;
            data.KeyEvents.AddRange(events);
            PumpInput(position, ADOBase.conductor);
        }
        __PUMP__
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
using SpectreReplay.Features.Replay;
using SkyHook;
using Jrp = JipperResourcePack.KeyViewerContents.KeyViewer;
using QuartzDriver = Quartz.Features.KeyViewer.KvExternalDriver;

namespace UnityEngine
{
    internal static class Debug
    {
        internal static void Log(object message) { }
        internal static void LogException(Exception error) { }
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
        public static Type TypeByName(string name) => typeof(AccessTools).Assembly.GetType(name);
        public static MethodInfo PropertyGetter(Type type, string name) => type.GetProperty(name)?.GetMethod;
        public static MethodInfo Method(Type type, string name, Type[] args) => type.GetMethod(name, args);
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
    private static List<CodeInstruction> Rewrite(params CodeInstruction[] input)
        => ((IEnumerable<CodeInstruction>)AccessTools.Method(typeof(RenderOverlayCapture), "RainClockTranspiler")
            .Invoke(null, new object[] { input })).ToList();

    private static SpectreReplay.Features.Replay.KeyEvent Edge(double time, bool down, double? recorded = null)
        => new() { KeyCode = 81, IsPressed = down, SongPosition = time, RecordedSongPosition = recorded };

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
            var rewritten = Rewrite(instructions);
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
            var invoke = (Func<long, KeyEvent>)Compile(Rewrite(instructions),
                typeof(KeyEvent), typeof(long)).CreateDelegate(typeof(Func<long, KeyEvent>));
            return converter.IsStatic && ValidEvent(invoke(19L)) && PreservesMetadata(converter);
        });
        Check(results, "JRP-CALL-GETTER static CurrentTicks getter executes the virtual clock", () =>
        {
            MethodInfo getter = typeof(StaticInput.KeyViewer).GetProperty("CurrentTicks").GetGetMethod();
            var rewritten = Rewrite(
                new CodeInstruction(OpCodes.Call, getter),
                new CodeInstruction(OpCodes.Ret));
            var invoke = (Func<long>)Compile(rewritten, typeof(long)).CreateDelegate(typeof(Func<long>));
            return invoke() == RenderOverlayCapture.RainClockTicks() && PreservesMetadata(getter);
        });
        var jrpConverter = AccessTools.Method(typeof(Jrp), "ToStopwatchTicks");
        var stack = Rewrite(new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Call, jrpConverter), new CodeInstruction(OpCodes.Ret));
        Jrp.ConvertTicks = (Func<Jrp,long,long>)Compile(stack, typeof(long), typeof(Jrp), typeof(long))
            .CreateDelegate(typeof(Func<Jrp,long,long>));
        SpectreReplay.Settings.key_code_convert[81] = 81;
        SpectreReplay.Settings.key_code_convert[87] = 87;
        AsyncInputInjector.ResetForPlayback();
        RenderOverlayCapture.InstallClockOverride(null);
        UnscaledDeltaPin.CurrentUnscaledD = 65536;
        UnscaledDeltaPin.Installed = true;
        RenderOverlayCapture.PrimeAnchor();
        Check(results, "JRP-QUARTZ-ORIGIN pin after installation, pause, resume and late re-prime", () => {
            var first = QuartzDriver.Now;
            UnscaledDeltaPin.CurrentUnscaledD += 1d/480;
            var second = QuartzDriver.Now;
            RenderOverlayCapture.PrimeAnchor();
            return first == 0 && Math.Abs(second - 1d/480) < 1e-7 && QuartzDriver.Now == second;
        });
        UnscaledDeltaPin.CurrentUnscaledD = 65537;
        var events = Jrp.Events;
        Check(results, "JRP-RAIN-PIXEL subpixel finished drops stay visible only in the screen capture", RainPixels);
        Check(results, "JRP-DIRECT-COUNTDOWN pre-roll down and post-start release stay display-only", () => {
            ReplayPlayer.Pump(-0.002, 1, Edge(-0.002, true));
            UnscaledDeltaPin.CurrentUnscaledD += 0.01;
            ReplayPlayer.Pump(0.008, 1, Edge(0.008, false));
            return events.Count == 2 && events[0].Down && !events[1].Down
                && SkyHookManager.Broadcasts == 0 && ManagedInput.GameEdges == 0 && KeyboardSimulation.Sent == 0;
        });
        ManagedInput.Mirror = false;
        Check(results, "JRP-TIME-PITCH 2ms tap at 2x spans 10000 ticks with one gameplay broadcast per edge", () => {
            events.Clear();
            UnscaledDeltaPin.CurrentUnscaledD += 0.048;
            ReplayPlayer.Pump(0.104, 2, Edge(0.100, true), Edge(0.102, false));
            return events.Count == 2 && events[1].Time - events[0].Time == 10000
                && RenderOverlayCapture.RainClockTicks() - events[1].Time == 10000 && SkyHookManager.Broadcasts == 2;
        });
        Check(results, "JRP-TIME-RECORDED normalized events retain original subframe offsets at half speed", () => {
            events.Clear();
            UnscaledDeltaPin.CurrentUnscaledD += 0.2;
            ReplayPlayer.Pump(0.20, 0.5f, Edge(0.20, true, 0.192), Edge(0.20, false, 0.196));
            return events.Count == 2 && events[1].Time - events[0].Time == 80000;
        });
        Check(results, "JRP-TIME-WRAP stale timestamp falls back to schedule, same key cannot run backward", () => {
            events.Clear();
            UnscaledDeltaPin.CurrentUnscaledD += 0.2;
            ReplayPlayer.Pump(0.40, 1, Edge(0.39, true, -39), Edge(0.40, false, 0.34));
            return events.Count == 2 && events[0].Time == RenderOverlayCapture.RainClockTicks() - 100000
                && events[1].Time >= events[0].Time && events[1].Time <= RenderOverlayCapture.RainClockTicks();
        });
        Check(results, "JRP-DIRECT-FOCUS missing broadcast delivers one targeted release and timed background tap", () => {
            events.Clear();
            UnscaledDeltaPin.CurrentUnscaledD += 0.2;
            ReplayPlayer.Pump(0.5, 1, Edge(0.5,true));
            int broadcasts = SkyHookManager.Broadcasts;
            UnityEngine.Application.isFocused = false;
            UnscaledDeltaPin.CurrentUnscaledD += 0.1;
            ReplayPlayer.Pump(0.6, 2, Edge(0.55,false), Edge(0.58,true), Edge(0.59,false));
            return events.Count == 4 && !events[1].Down && events[2].Down && !events[3].Down
                && events[3].Time - events[2].Time == 50000 && SkyHookManager.Broadcasts == broadcasts;
        });
        Check(results, "JRP-DIRECT-STOP release held display key without injecting gameplay", () => {
            events.Clear();
            int broadcasts = SkyHookManager.Broadcasts;
            ReplayPlayer.Pump(0.7, 1, Edge(0.7,true));
            ReplayPlayer.Stop();
            return events.Count == 2 && events[0].Down && !events[1].Down && SkyHookManager.Broadcasts == broadcasts;
        });
        Check(results, "JRP-INSTALL-ROLLBACK failed call-site patch releases prefix before retry", () => {
            RenderOverlayCapture.Restore();
            SpectreReplay.PatchManager.FailOn = "OnKeyEvent";
            RenderOverlayCapture.InstallClockOverride(null);
            RenderOverlayCapture.Restore();
            SpectreReplay.PatchManager.FailOn = null;
            return SpectreReplay.PatchManager.Hooks.Count == 0 && QuartzDriver.Clock == null;
        });
        return results.ToArray();
    }

    private static bool RainPixels()
    {
        var rect = new UnityEngine.RectTransform();
        var drop = new JipperResourcePack.KeyViewerContents.RawRain { FinalSizeY = 0.8f, Other = 0.1f };
        var setter = rect.GetType().GetProperty("sizeDelta").SetMethod;
        var vector = typeof(UnityEngine.Vector2).GetConstructor(new[] { typeof(float), typeof(float) });
        void Set(string field)
        {
            var method = Compile(Rewrite(new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Ldfld, drop.GetType().GetField(field)),
                new CodeInstruction(OpCodes.Newobj, vector), new CodeInstruction(OpCodes.Callvirt, setter),
                new CodeInstruction(OpCodes.Ret)), typeof(void), rect.GetType(), typeof(float), drop.GetType());
            method.Invoke(null, new object[] { rect, 55f, drop });
        }
        bool Size(float height) => rect.sizeDelta.x == 55f && rect.sizeDelta.y == height;
        try
        {
            VideoRender.CaptureInProgress = true;
            Set("FinalSizeY");
            if (!Size(0.8f)) return false;
            VideoRender.CapturesWholeScreen = true;
            Set("FinalSizeY");
            if (!Size(1f) || drop.FinalSizeY != 0.8f) return false;
            rect.lossyScale.y = 2;
            Set("FinalSizeY");
            if (!Size(0.8f)) return false;
            rect.lossyScale.y = 0.5f;
            Set("FinalSizeY");
            if (!Size(2f)) return false;
            Set("Other");
            if (!Size(0.1f)) return false;
            rect.parent.renderMode = UnityEngine.RenderMode.ScreenSpaceCamera;
            Set("FinalSizeY");
            if (!Size(0.8f)) return false;
            rect.parent.renderMode = UnityEngine.RenderMode.ScreenSpaceOverlay;
            drop.FinalSizeY = 0;
            Set("FinalSizeY");
            if (!Size(0)) return false;
            VideoRender.CaptureInProgress = false;
            drop.FinalSizeY = 0.8f;
            Set("FinalSizeY");
            return Size(0.8f);
        }
        finally { VideoRender.CapturesWholeScreen = VideoRender.CaptureInProgress = false; }
    }

    private static IEnumerable<CodeInstruction> EventPrefix()
        => new[] { new CodeInstruction(OpCodes.Ldc_I4_2), new CodeInstruction(OpCodes.Ldc_I4_3),
            new CodeInstruction(OpCodes.Ldc_I4_1) };

    private static IEnumerable<CodeInstruction> EventSuffix()
        => new[] { new CodeInstruction(OpCodes.Newobj, typeof(KeyEvent).GetConstructor(
            new[] { typeof(int), typeof(int), typeof(bool), typeof(long) })), new CodeInstruction(OpCodes.Ret) };

    private static bool ValidEvent(KeyEvent actual)
        => actual.Label == 2 && actual.Key == 3 && actual.Pressed
            && actual.Time == RenderOverlayCapture.RainClockTicks();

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
        var rewritten = Rewrite(call);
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
                case FieldInfo field: il.Emit(instruction.opcode, field); break;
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
