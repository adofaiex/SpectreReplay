using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

internal static class ReplayInputRepairCheck
{
    internal static int Run()
    {
        try { return RunChecks(); }
        catch (Exception exception) { return FixtureFailure(nameof(ReplayInputRepairCheck), exception); }
    }

    private static int RunChecks()
    {
        string lifecycle = Read("Patches/Patch_Lifecycle.cs");
        var tree = CSharpSyntaxTree.ParseText(lifecycle).GetRoot();
        var start = tree.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "TryStartPlayback");
        var fullRunStatements = start.DescendantNodes().OfType<StatementSyntax>().Where(statement =>
            statement is LocalDeclarationStatementSyntax local && local.Declaration.Variables.Any(variable => variable.Identifier.ValueText == "fullRunTotal")
            || statement is ExpressionStatementSyntax expression && expression.Expression is AssignmentExpressionSyntax assignment
                && assignment.Left.ToString() == "IsFullRun"
            || statement is IfStatementSyntax guard && guard.Condition.ToString() == "!IsFullRun && data.EndTile is int endTileVal")
            .OrderBy(statement => statement.SpanStart);
        string bridge = Read("Runtime/KeyViewerBridge.cs");
        string managed = Read("Runtime/ManagedInput.cs");
        var pauseHook = tree.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(type => type.Identifier.ValueText == "Patch_RecordingPauseBoundary");
        string recorder = Read("Runtime/ReplayRecorder.cs");
        var stop = CSharpSyntaxTree.ParseText(recorder).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Stop");
        var stopInput = stop.Body.Statements.OfType<TryStatementSyntax>().First();
        string pauseSource = PauseFixture.Replace("__PAUSE_HOOK__", pauseHook.ToString(), StringComparison.Ordinal)
            .Replace("__POLL__", Method(recorder, "RecordKeyboardState"), StringComparison.Ordinal)
            .Replace("__STOP_INPUT__", stopInput.ToString(), StringComparison.Ordinal)
            .Replace("__TOGGLE__", Method(SrcUtil.Source(Driver.ProjectDir, "State/SpectreState.cs"), "SetGetKeyAsyncEnabled"), StringComparison.Ordinal);
        int fail = Execute("RIR01 起点验证先按当前谱面重算全量回放", FullRunFixture.Replace("__VALIDATE__", string.Join("\n", fullRunStatements), StringComparison.Ordinal));
        fail += Execute("RIR02 暂停松键、菜单按下、迟交回调及停止/新局边界", pauseSource,
            Read("Runtime/AsyncKeyRecorder.cs"));
        fail += Execute("RIR03 KeyViewer 持键、同帧短按、倒计时及物理键", KeyViewerFixture
            .Replace("__POSTFIX__", Method(bridge, "GetKeyPostfix"), StringComparison.Ordinal)
            .Replace("__TO_NATIVE__", Method(bridge, "ToNativeVk"), StringComparison.Ordinal)
            .Replace("__IS_HELD__", Method(managed, "IsHeldVk"), StringComparison.Ordinal)
            .Replace("__WAS_PRESSED__", Method(managed, "WasPressedThisFrame"), StringComparison.Ordinal));
        fail += Execute("RIR04 暂停切换输入模式过滤菜单按下，保留旧持键并在恢复后只记真实新边沿",
            pauseSource.Replace("public static bool Run()", "public static bool OriginalRun()", StringComparison.Ordinal)
                .Replace("public static bool RunModeSwitches()", "public static bool Run()", StringComparison.Ordinal), Read("Runtime/AsyncKeyRecorder.cs"));
        fail += Execute("RIR05 暂停期间启用异步后的迟交 UP 重建固定在暂停边界",
            pauseSource.Replace("public static bool Run()", "public static bool OriginalRun()", StringComparison.Ordinal)
                .Replace("public static bool RunDelayedHandoff()", "public static bool Run()", StringComparison.Ordinal), Read("Runtime/AsyncKeyRecorder.cs"));
        foreach (var check in new[]
        {
            ("RunOldReleaseIdentity", "RIR06 旧 UP 不解除恢复快照识别的菜单持键隔离"),
            ("RunLatePauseRepress", "RIR07 迟交暂停 UP 和同键菜单 DOWN 在恢复后仍保持隔离"),
            ("RunNegativePause", "RIR08 正 DSP 与未来歌曲起点下的首次负时间暂停保全待交付边沿"),
            ("RunSynchronousPauseEdges", "RIR09 同步模式暂停同键重按释放旧持键，持续按住的其它键保留"),
            ("RunPausePolling", "RIR10 无异步来源时暂停逐帧采样释放旧持键并隔离菜单重按"),
            ("RunPauseCursor", "RIR11 暂停采样和模式切换跳过菜单光标，恢复后继续记录"),
            ("RunClosedCapture", "RIR12 局外启用异步仍拒收原始事件，下一局重新开始接收"),
            ("RunBatchedPauseRepeat", "RIR13 暂停后同批重复和松开按原始顺序隔离，下一次真实点击保留"),
            ("RunFocusRelease", "RIR14 失焦时松开菜单键，回到游戏后的首次真实点击完整"),
            ("RunSyncRepress", "RIR15 轮询之间的菜单松开和重按在同步采样或切回异步时记一次"),
            ("RunLateMenuPress", "RIR16 同步快照已观察到松开，迟交的暂停按下不能再隔离该键"),
            ("RunPauseDeliveryOrder", "RIR17 异步暂停期间按原始边沿记账，快照先到或滞后都保留持键与短按时间"),
            ("RunUnfocusedDrain", "RIR18 失焦中暂停或停录只释放旧持键，后台点击不入账"),
            ("RunStopAfterPoll", "RIR19 无钩子时停录补记最后一次暂停轮询后的松开"),
            ("RunUnfocusedSwitch", "RIR20 失焦中切换模式跳过后台键盘快照"),
            ("RunLatePauseReleaseAfterRepress", "RIR21 迟交的暂停松开不打断同步记录的新按下"),
            ("RunInactiveAsyncStop", "RIR22 异步选项开启但钩子停用时停录补齐暂停松开")
        })
            fail += Execute(check.Item2, pauseSource
                .Replace("public static bool Run()", "public static bool OriginalRun()", StringComparison.Ordinal)
                .Replace("public static bool " + check.Item1 + "()", "public static bool Run()", StringComparison.Ordinal),
                Read("Runtime/AsyncKeyRecorder.cs"));
        return fail;
    }

    private static string Read(string relativePath)
        => SrcUtil.Source(Driver.ProjectDir, "Features/Replay/" + relativePath);

    private static string Method(string source, string name)
        => CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == name).ToString();

    private static int Execute(string label, params string[] sources)
    {
        try
        {
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Where(path => !string.Equals(path, typeof(Driver).Assembly.Location, StringComparison.OrdinalIgnoreCase))
                .Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create("ReplayInputRepair_" + Guid.NewGuid().ToString("N"),
                sources.Select(source => CSharpSyntaxTree.ParseText(source)), references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var output = new MemoryStream();
            var emitted = compilation.Emit(output);
            if (!emitted.Success) throw new InvalidOperationException(string.Join("; ", emitted.Diagnostics
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Take(8)));
            bool passed = (bool)Assembly.Load(output.ToArray()).GetType("Fixture").GetMethod("Run").Invoke(null, null);
            Console.WriteLine("  " + (passed ? "✓ " : "✗ ") + label + " 真实回放输入修复回归");
            return passed ? 0 : 1;
        }
        catch (Exception exception)
        {
            return FixtureFailure(label, exception);
        }
    }

    private static int FixtureFailure(string label, Exception exception)
    {
        Console.WriteLine("  ✗ " + label + " fixture failed: " + exception.GetBaseException().Message);
        return 1;
    }

    private const string FullRunFixture = """
using System.Collections.Generic;
public static class Fixture
{
    sealed class ReplayData { public int? StartTile, EndTile; }
    sealed class Level { public List<int> listFloors = new(); }
    static class ADOBase { public static Level lm = new(); }
    static class GCS { public static int checkpointNum; }
    static class LocalizationManager { public static string GetLocalizedText(string key) => key; }
    static class Debug { public static void Log(string text) { } }
    static ReplayData data;
    static bool IsFullRun, rejected;
    static void Reject(string text, string detail = null) => rejected = true;
    static void Validate() { __VALIDATE__ }
    static bool Case(int? start, int? end, int floors, int checkpoint, bool stale, bool expectedReject, bool expectedFullRun)
    {
        data = new ReplayData { StartTile = start, EndTile = end };
        ADOBase.lm.listFloors = new List<int>(new int[floors]);
        GCS.checkpointNum = checkpoint; IsFullRun = stale; rejected = false;
        Validate();
        return rejected == expectedReject && IsFullRun == expectedFullRun;
    }
    public static bool Run()
        => Case(0, 99, 200, 150, true, true, false)
        && Case(20, 99, 200, 0, true, true, false)
        && Case(20, null, 200, 0, true, true, false)
        && Case(0, 199, 200, 150, false, false, true)
        && Case(20, 99, 200, 50, false, false, false)
        && Case(0, 99, 0, 150, true, true, false);
}
""";

    private const string KeyViewerFixture = """
using UnityEngine;
public static class Fixture
{
    __POSTFIX__
    __TO_NATIVE__
    static int CachedNativeVk(KeyCode key) => key == KeyCode.A ? 65 : -1;
    static bool Query(bool physical = false, KeyCode key = KeyCode.A) { GetKeyPostfix(ref physical, key); return physical; }
    public static bool Run()
    {
        ManagedInput.Active = true; Time.frameCount = 10;
        ManagedInput.Held[65] = true; bool held = Query();
        ManagedInput.Held[65] = false; ManagedInput.PressedFrame[65] = 10;
        bool shortPress = Query() && Query();
        Time.frameCount++; bool expired = !Query();
        ManagedInput.Countdown.Pressed = true; bool countdown = Query();
        ManagedInput.Active = false; bool inactive = !Query() && Query(true);
        ManagedInput.Active = true; bool unknown = !Query(key: KeyCode.None);
        return held && shortPress && expired && countdown && inactive && unknown;
    }
}
static class ManagedInput
{
    public static bool Active;
    public static bool[] Held = new bool[256];
    public static int[] PressedFrame = new int[256];
    __IS_HELD__
    __WAS_PRESSED__
    public static class Countdown
    {
        public static bool Pressed;
        public static bool IsHeld(ushort key) => false;
        public static bool WasPressed(ushort key) => Pressed;
    }
}
namespace UnityEngine { public enum KeyCode { None, A } public static class Time { public static int frameCount; } }
""";

    private const string PauseFixture = """
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SpectreReplay;
using SpectreReplay.Features.Replay;
using SpectreReplay.PatchShared;
using UnityEngine;
using static SpectreReplay.SpectreState;
public static class Fixture
{
    static void Begin(double position)
    {
        is_recording = UseAsyncInput = true; data = new ReplayData();
        Array.Clear(PrevKeyState); Array.Clear(CurrKeyState);
        KeyboardSimulation.Physical = new byte[256]; Settings.GetDataFromAsyncInput = true;
        ADOBase.conductor = new scrConductor { songposition_minusi = position };
        AudioSettings.dspTime = position; AsyncKeyRecorder.BeginRecording();
    }
    static void Pause(bool paused)
    {
        Patch_RecordingPauseBoundary.Prefix(paused);
        AudioListener.pause = paused;
        Patch_RecordingPauseBoundary.Postfix(paused);
    }
    static long BackdatePause()
    {
        var pauses = (System.Collections.IList)typeof(AsyncKeyRecorder).GetField("PauseIntervals", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        long start = DateTime.Now.Ticks - 100000000;
        if (pauses.Count == 0) return start;
        object pause = pauses[pauses.Count - 1];
        pause.GetType().GetField("StartTicks", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(pause, start);
        return start;
    }
    static void Edge(ushort key, bool down, long? tick = null)
    {
        KeyboardSimulation.Physical[key] = (byte)(down ? 128 : 0);
        AsyncKeyRecorder.OnKeyUpdated(new SkyHook.SkyHookEvent(key, down, tick ?? DateTime.Now.Ticks));
    }
    static bool At(KeyEvent edge, ushort key, bool down, double position, double tolerance = 0.03)
        => edge.KeyCode == key && edge.IsPressed == down && Math.Abs(edge.SongPosition - position) < tolerance;
    static void Toggle(bool enabled)
    {
        Settings.GetDataFromAsyncInput = enabled;
        SetGetKeyAsyncEnabled(enabled);
    }
    static void Advance(double position)
    {
        AudioSettings.dspTime = position;
        ADOBase.conductor.songposition_minusi = position;
    }
    static void PhysicalEdge(ushort key, bool down)
    {
        Edge(key, down);
        if (UseAsyncInput) AsyncKeyRecorder.FlushFrame();
        else ReplayRecorder.RecordKeyboardState();
    }
    public static bool RunOldReleaseIdentity()
    {
        Begin(2); Advance(10); Pause(true); long start = BackdatePause();
        KeyboardSimulation.Physical[65] = 128; Pause(false);
        AsyncKeyRecorder.OnKeyUpdated(new SkyHook.SkyHookEvent(65, true, start - 20000000));
        AsyncKeyRecorder.OnKeyUpdated(new SkyHook.SkyHookEvent(65, false, start - 10000000));
        AsyncKeyRecorder.FlushFrame(); Advance(11); Toggle(false); Toggle(true);
        bool isolated = data.KeyEvents.Count == 2 && At(data.KeyEvents[0], 65, true, 8)
            && At(data.KeyEvents[1], 65, false, 9) && PrevKeyState[65] == 0;
        AsyncKeyRecorder.OnKeyUpdated(new SkyHook.SkyHookEvent(65, true, start + 50000000));
        AsyncKeyRecorder.FlushFrame();
        PhysicalEdge(65, false); Advance(12); PhysicalEdge(65, true);
        return isolated && data.KeyEvents.Count == 3 && At(data.KeyEvents[2], 65, true, 12);
    }
    public static bool RunLatePauseRepress()
    {
        Begin(2); PhysicalEdge(65, true); Advance(10); Pause(true); long start = BackdatePause();
        KeyboardSimulation.Physical[65] = 128; Pause(false);
        AsyncKeyRecorder.OnKeyUpdated(new SkyHook.SkyHookEvent(65, false, start + 50000000));
        AsyncKeyRecorder.OnKeyUpdated(new SkyHook.SkyHookEvent(65, true, start + 60000000));
        // 暂停 DOWN 尚未在主线程建好隔离时，恢复后的自动重复可能已排队。
        AsyncKeyRecorder.OnKeyUpdated(new SkyHook.SkyHookEvent(65, true, DateTime.Now.Ticks));
        AsyncKeyRecorder.FlushFrame(); Advance(11); Toggle(false); Toggle(true);
        bool isolated = data.KeyEvents.Count == 2 && At(data.KeyEvents[1], 65, false, 10)
            && PrevKeyState[65] == 0;
        PhysicalEdge(65, false); Advance(12); PhysicalEdge(65, true);
        return isolated && data.KeyEvents.Count == 3 && At(data.KeyEvents[2], 65, true, 12);
    }
    public static bool RunBatchedPauseRepeat() => BatchedPauseRepeat(false) && BatchedPauseRepeat(true);
    static bool BatchedPauseRepeat(bool handoff)
    {
        Begin(2); PhysicalEdge(65, true); Advance(10); Pause(true);
        long start = BackdatePause();
        Pause(false);
        var pauses = (System.Collections.IList)typeof(AsyncKeyRecorder)
            .GetField("PauseIntervals", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        if (pauses.Count == 0) return false;
        object pause = pauses[pauses.Count - 1];
        long end = DateTime.Now.Ticks - 1000000;
        pause.GetType().GetField("EndTicks", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(pause, end);
        Advance(10.1);
        if (handoff)
        {
            Toggle(false);
            KeyboardSimulation.Physical[65] = 0;
            Toggle(true);
        }
        // 原持键松开后在菜单里重按。恢复后先是自动重复与松开，再是真实短按。
        // 六条消息同批交付，后一个 UP 不应提前解除前一个 DOWN 的隔离。
        Edge(65, false, start + 50000000);
        Edge(65, true, start + 60000000);
        Edge(65, true, end + 100000);
        Edge(65, false, end + 200000);
        Edge(65, true, end + 300000);
        Edge(65, false, end + 400000);
        AsyncKeyRecorder.FlushFrame();
        if (handoff)
        {
            // 另一颗键的迟到回调使相同的交接历史再次被解释。
            Edge(66, false, end + 500000);
            AsyncKeyRecorder.FlushFrame();
        }
        return data.KeyEvents.Count == 4 && At(data.KeyEvents[1], 65, false, 10)
            && data.KeyEvents[2].KeyCode == 65 && data.KeyEvents[2].IsPressed
            && data.KeyEvents[3].KeyCode == 65 && !data.KeyEvents[3].IsPressed
            && data.KeyEvents[3].SongPosition > data.KeyEvents[2].SongPosition && PrevKeyState[65] == 0;
    }
    public static bool RunFocusRelease()
    {
        Begin(2); Pause(true); Edge(65, true); Pause(false);
        Application.isFocused = false; AsyncKeyRecorder.FlushFrame();
        Edge(65, false); Edge(66, true); Edge(66, false); AsyncKeyRecorder.FlushFrame();
        Application.isFocused = true; AsyncKeyRecorder.FlushFrame();
        Advance(3); PhysicalEdge(65, true); Advance(4); PhysicalEdge(65, false);
        return data.KeyEvents.Count == 2 && At(data.KeyEvents[0], 65, true, 3) && At(data.KeyEvents[1], 65, false, 4);
    }
    public static bool RunSyncRepress()
    {
        foreach (bool switchBack in new[] { false, true })
        {
            Begin(2); Toggle(false); Pause(true); Edge(65, true); Pause(false);
            ReplayRecorder.RecordKeyboardState();
            Edge(65, false, DateTime.Now.Ticks + 1); Edge(65, true, DateTime.Now.Ticks + 2);
            Advance(3);
            if (switchBack) Toggle(true);
            ReplayRecorder.RecordKeyboardState();
            Advance(4); PhysicalEdge(65, false);
            if (data.KeyEvents.Count != 2 || !At(data.KeyEvents[0], 65, true, 3) || !At(data.KeyEvents[1], 65, false, 4))
                return false;
        }
        return true;
    }
    public static bool RunLateMenuPress()
    {
        Begin(2); Toggle(false); Pause(true); long start = BackdatePause();
        KeyboardSimulation.Physical[65] = 128; Pause(false);
        KeyboardSimulation.Physical[65] = 0; ReplayRecorder.RecordKeyboardState();
        AsyncKeyRecorder.OnKeyUpdated(new SkyHook.SkyHookEvent(65, true, start + 50000000));
        Advance(3); PhysicalEdge(65, true); Advance(4); PhysicalEdge(65, false);
        return data.KeyEvents.Count == 2 && At(data.KeyEvents[0], 65, true, 3) && At(data.KeyEvents[1], 65, false, 4);
    }
    public static bool RunPauseDeliveryOrder()
    {
        Begin(1); PhysicalEdge(65, true); Advance(2); Pause(true); long start = BackdatePause();
        // 快照先看到 A 松开和 C 按下，实际交付中还夹着 B 的短按。
        KeyboardSimulation.Physical[65] = 0; KeyboardSimulation.Physical[67] = 128;
        Patch_RecordingPauseBoundary.ConductorUpdatePostfix();
        Edge(66, true, start - 60000); Edge(66, false, start - 40000);
        Edge(67, true, start - 20000); Edge(65, false, start - 10000);
        // 另一颗键的快照尚未反映已到的 DOWN，不能据此合成 UP。
        AsyncKeyRecorder.OnKeyUpdated(new SkyHook.SkyHookEvent(68, true, start - 30000));
        Patch_RecordingPauseBoundary.ConductorUpdatePostfix();
        KeyboardSimulation.Physical[68] = 128; Pause(false);
        Advance(2.5); PhysicalEdge(67, false); Advance(3); PhysicalEdge(68, false);
        var events = data.KeyEvents;
        return events.Count == 8 && At(events[0], 65, true, 1)
            && At(events[1], 66, true, 1.994, 1e-6) && At(events[2], 66, false, 1.996, 1e-6)
            && At(events[3], 68, true, 1.997, 1e-6) && At(events[4], 67, true, 1.998, 1e-6) && At(events[5], 65, false, 1.999, 1e-6)
            && At(events[6], 67, false, 2.5) && At(events[7], 68, false, 3);
    }
    public static bool RunUnfocusedDrain()
    {
        foreach (bool useAsync in new[] { true, false })
        foreach (bool pause in new[] { false, true })
        {
            Begin(1); Toggle(useAsync); PhysicalEdge(65, true); Advance(2);
            Application.isFocused = false; AsyncKeyRecorder.FlushFrame();
            Edge(66, true); Edge(66, false);
            if (pause) Pause(true);
            ReplayRecorder.StopInput(); Application.isFocused = true;
            if (data.KeyEvents.Count != 2 || !At(data.KeyEvents[0], 65, true, 1) || !At(data.KeyEvents[1], 65, false, 2))
                return false;
        }
        return true;
    }
    public static bool RunStopAfterPoll()
    {
        Begin(1); Toggle(false); AsyncInputManager.isActive = false;
        KeyboardSimulation.Physical[65] = 128; ReplayRecorder.RecordKeyboardState();
        Advance(2); Pause(true); Patch_RecordingPauseBoundary.ConductorUpdatePostfix();
        KeyboardSimulation.Physical[65] = 0; KeyboardSimulation.Physical[66] = 128;
        ReplayRecorder.StopInput();
        return data.KeyEvents.Count == 2 && At(data.KeyEvents[0], 65, true, 1) && At(data.KeyEvents[1], 65, false, 2);
    }
    public static bool RunUnfocusedSwitch()
    {
        Begin(1); Application.isFocused = false; KeyboardSimulation.Physical[65] = 128;
        Toggle(false); Toggle(true); Application.isFocused = true;
        return data.KeyEvents.Count == 0 && PrevKeyState[65] == 0;
    }
    public static bool RunLatePauseReleaseAfterRepress()
    {
        foreach (bool deliverBeforeToggle in new[] { false, true })
        {
            Begin(1); Toggle(false); PhysicalEdge(65, true); Advance(2); Pause(true);
            long start = BackdatePause();
            KeyboardSimulation.Physical[65] = 0; Pause(false);
            Advance(3); KeyboardSimulation.Physical[65] = 128; ReplayRecorder.RecordKeyboardState();
            if (deliverBeforeToggle)
                AsyncKeyRecorder.OnKeyUpdated(new SkyHook.SkyHookEvent(65, false, start + 10000));
            Toggle(true);
            if (!deliverBeforeToggle)
                AsyncKeyRecorder.OnKeyUpdated(new SkyHook.SkyHookEvent(65, false, start + 10000));
            AsyncKeyRecorder.FlushFrame();
            if (data.KeyEvents.Count != 3 || !At(data.KeyEvents[0], 65, true, 1)
                || !At(data.KeyEvents[1], 65, false, 2) || !At(data.KeyEvents[2], 65, true, 3)
                || PrevKeyState[65] != 128) return false;
        }
        return true;
    }
    public static bool RunInactiveAsyncStop()
    {
        Begin(1); PhysicalEdge(65, true); Advance(2); Pause(true);
        AsyncInputManager.isActive = false;
        KeyboardSimulation.Physical[65] = 0;
        ReplayRecorder.StopInput();
        return data.KeyEvents.Count == 2 && At(data.KeyEvents[0], 65, true, 1)
            && At(data.KeyEvents[1], 65, false, 2) && PrevKeyState[65] == 0;
    }
    public static bool RunNegativePause()
    {
        foreach (double pitch in new[] { 1.0, 1.5, 2.0 })
        {
            Begin(-2); AudioSettings.dspTime = 100;
            scrConductor.calibration_i = 0.125; ADOBase.conductor.addoffset = 0.25;
            ADOBase.conductor.song.pitch = pitch;
            ADOBase.conductor.dspTimeSong = 100 - scrConductor.calibration_i + 1.75 / pitch;
            Edge(65, true, DateTime.Now.Ticks - 10000); Pause(true);
            KeyboardSimulation.Physical[65] = 0; Pause(false);
            if (data.KeyEvents.Count != 2 || !At(data.KeyEvents[0], 65, true, -2)
                || !At(data.KeyEvents[1], 65, false, -2)) return false;
        }
        return true;
    }
    public static bool RunSynchronousPauseEdges()
    {
        Begin(2); Toggle(false); PhysicalEdge(65, true); PhysicalEdge(66, true);
        Advance(10); Pause(true); Edge(65, false); Edge(65, true); Pause(false);
        bool resumed = data.KeyEvents.Count == 3 && At(data.KeyEvents[2], 65, false, 10)
            && PrevKeyState[65] == 0 && PrevKeyState[66] == 128;
        Advance(11); Toggle(true); Toggle(false);
        PhysicalEdge(65, false); Advance(12); PhysicalEdge(65, true);
        Advance(13); PhysicalEdge(66, false);
        return resumed && data.KeyEvents.Count == 5 && At(data.KeyEvents[3], 65, true, 12)
            && At(data.KeyEvents[4], 66, false, 13);
    }
    public static bool RunPausePolling()
    {
        Begin(2); Toggle(false); PhysicalEdge(65, true); PhysicalEdge(66, true);
        Advance(10); Pause(true); AsyncInputManager.isActive = false;
        var pump = typeof(Patch_RecordingPauseBoundary).GetMethod("ConductorUpdatePostfix", BindingFlags.Static | BindingFlags.NonPublic);
        if (pump == null) return false;
        var hook = pump.GetCustomAttribute<SpectrePatchAttribute>();
        if (hook == null || hook.Target != typeof(scrConductor) || hook.Member != "Update"
            || hook.Kind != PatchType.Postfix || hook.Feature != FeatureKeys.Replay) return false;
        KeyboardSimulation.Physical[65] = 0; pump.Invoke(null, null);
        KeyboardSimulation.Physical[65] = 128; pump.Invoke(null, null);
        Pause(false); Advance(11); ReplayRecorder.RecordKeyboardState();
        bool resumed = data.KeyEvents.Count == 3 && At(data.KeyEvents[2], 65, false, 10)
            && PrevKeyState[65] == 0 && PrevKeyState[66] == 128;
        PhysicalEdge(65, false); Advance(12); PhysicalEdge(65, true);
        return resumed && data.KeyEvents.Count == 4 && At(data.KeyEvents[3], 65, true, 12);
    }
    public static bool RunPauseCursor()
    {
        Begin(2);
        ReplayRecorder.RecordKeyboardState();
        int initial = ReplayRecorder.CursorSamples;
        Pause(true);
        AsyncKeyRecorder.SampleGameplayPause();
        Toggle(false);
        AsyncKeyRecorder.SampleGameplayPause();
        Toggle(true);
        Pause(false);
        int afterPause = ReplayRecorder.CursorSamples;
        Advance(3);
        ReplayRecorder.RecordKeyboardState();
        return initial == 1 && afterPause == initial && ReplayRecorder.CursorSamples == initial + 1;
    }
    public static bool RunClosedCapture()
    {
        Begin(2);
        Toggle(false);
        AsyncKeyRecorder.FlushFrame(force: true, final: true);
        AsyncKeyRecorder.EndRecording();
        is_recording = false;
        Toggle(true);
        Edge(65, true);
        var queue = typeof(AsyncKeyRecorder).GetField("Pending", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        if ((int)queue.GetType().GetProperty("Count").GetValue(queue) != 0) return false;
        Begin(3);
        PhysicalEdge(66, true);
        return data.KeyEvents.Count == 1 && At(data.KeyEvents[0], 66, true, 3);
    }
    public static bool RunModeSwitches() => ModeSwitches(true) && ModeSwitches(false);
    static bool ModeSwitches(bool resumeAsync)
    {
        Begin(2); PhysicalEdge(65, true); Advance(10); Pause(true);
        Edge(66, true);
        for (int cycle = 0; cycle < 3; cycle++) { Toggle(false); Toggle(true); }
        if (!resumeAsync) Toggle(false);
        bool paused = data.KeyEvents.Count == 1 && PrevKeyState[65] == 128 && PrevKeyState[66] == 0;
        Pause(false);
        // 菜单键仍按着，恢复和再次切换模式都不得补 DOWN，原持键也不能被释放。
        Toggle(!resumeAsync); Toggle(resumeAsync);
        bool resumed = data.KeyEvents.Count == 1 && PrevKeyState[65] == 128 && PrevKeyState[66] == 0;
        PhysicalEdge(66, false); Advance(11); PhysicalEdge(66, true);
        Advance(12); PhysicalEdge(65, false);
        Advance(20); Pause(true); Edge(67, true); Edge(66, false);
        Toggle(false); Toggle(true); if (!resumeAsync) Toggle(false);
        Pause(false); PhysicalEdge(67, false); Advance(21); PhysicalEdge(67, true);
        return paused && resumed && data.KeyEvents.Count == 5
            && At(data.KeyEvents[0], 65, true, 2) && At(data.KeyEvents[1], 66, true, 11)
            && At(data.KeyEvents[2], 65, false, 12) && At(data.KeyEvents[3], 66, false, 20)
            && At(data.KeyEvents[4], 67, true, 21);
    }
    public static bool RunDelayedHandoff() => DelayedHandoff(false) && DelayedHandoff(true);
    static bool DelayedHandoff(bool afterResume)
    {
        Begin(2); PhysicalEdge(65, true); Toggle(false);
        Advance(10); Pause(true); long start = BackdatePause();
        KeyboardSimulation.Physical[65] = 0;
        Toggle(true);
        bool sampled = data.KeyEvents.Count == 2 && At(data.KeyEvents[1], 65, false, 10);
        // 模拟旧 SkyHook 回调在恢复接纳、完成同步采样之后才抵达。
        if (afterResume) Pause(false);
        Edge(65, false, start + 50000000); AsyncKeyRecorder.FlushFrame();
        if (!afterResume) Pause(false);
        Advance(11); PhysicalEdge(65, true); Advance(12); PhysicalEdge(65, false);
        return sampled && data.KeyEvents.Count == 4 && At(data.KeyEvents[0], 65, true, 2)
            && At(data.KeyEvents[1], 65, false, 10) && At(data.KeyEvents[2], 65, true, 11)
            && At(data.KeyEvents[3], 65, false, 12) && PrevKeyState[65] == 0;
    }
    public static bool Run()
    {
        Begin(2); Edge(65, true); AsyncKeyRecorder.FlushFrame();
        AudioSettings.dspTime = 10; Pause(true); long start = BackdatePause(); Pause(true);
        Edge(65, false, start + 50000000);
        Edge(66, true, start + 60000000); Edge(66, false, start + 70000000);
        Pause(false); AsyncKeyRecorder.FlushFrame();
        bool boundary = data.KeyEvents.Count == 2 && At(data.KeyEvents[0], 65, true, 2) && At(data.KeyEvents[1], 65, false, 10);
        AudioSettings.dspTime = 12; Edge(67, true); AsyncKeyRecorder.FlushFrame();
        bool resumed = data.KeyEvents.Count == 3 && At(data.KeyEvents[2], 67, true, 12);

        Begin(10); Pause(true); start = BackdatePause(); Pause(false);
        Edge(68, true, start - 10000000); Edge(68, false, start + 50000000);
        Edge(69, true, start + 40000000); AsyncKeyRecorder.FlushFrame();
        bool delayed = data.KeyEvents.Count == 2 && At(data.KeyEvents[0], 68, true, 9) && At(data.KeyEvents[1], 68, false, 10);

        Begin(2); Edge(65, true); AsyncKeyRecorder.FlushFrame();
        AudioSettings.dspTime = 10; Pause(true); start = BackdatePause();
        Edge(65, false, start + 50000000); AsyncKeyRecorder.FlushFrame(force: true, final: true);
        bool stopped = data.KeyEvents.Count == 2 && At(data.KeyEvents[1], 65, false, 10);
        AsyncKeyRecorder.EndRecording(); Begin(3); Edge(65, true); AsyncKeyRecorder.FlushFrame();
        bool reset = data.KeyEvents.Count == 1 && At(data.KeyEvents[0], 65, true, 3);

        var attributes = typeof(Patch_RecordingPauseBoundary).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .SelectMany(method => method.GetCustomAttributes<SpectrePatchAttribute>())
            .Where(attribute => attribute.Target == typeof(scrController)).ToArray();
        bool wired = attributes.Length == 2 && attributes.All(attribute => attribute.Target == typeof(scrController)
            && attribute.Member == "audioPaused" && attribute.Accessor == PropertyAccessor.Set
            && attribute.Feature == FeatureKeys.Replay)
            && attributes.Select(attribute => attribute.Kind).Distinct().Count() == 2;
        return boundary && resumed && delayed && stopped && reset && wired;
    }
}
namespace SpectreReplay.Features.Replay
{
    __PAUSE_HOOK__
    static class ManagedInput { public static bool IsModHotkey(int key) => false; }
    static class ReplayRecorder
    {
        internal static int CursorSamples;
        static void RecordCursor() => CursorSamples++;
        internal static void StopInput() { __STOP_INPUT__ }
        __POLL__
    }
}
namespace SpectreReplay
{
    static class SpectreState
    {
        public static bool is_recording, UseAsyncInput;
        public static ReplayData data;
        public static byte[] PrevKeyState = new byte[256], CurrKeyState = new byte[256];
        __TOGGLE__
    }
    class ReplayData { public List<KeyEvent> KeyEvents = new(); public int? MaximumUsedKeys; }
    class KeyEvent { public ushort KeyCode; public bool IsPressed; public double SongPosition; }
    static class Settings { public static bool GetDataFromAsyncInput = true; }
    static class KeyboardSimulation
    {
        public static byte[] Physical = new byte[256];
        public static void SampleKeyState(byte[] state) => Array.Copy(Physical, state, state.Length);
    }
}
namespace SpectreReplay.PatchShared
{
    enum PatchType { Prefix, Postfix }
    enum PropertyAccessor { Set }
    static class FeatureKeys { public const string Replay = "replay"; }
    [AttributeUsage(AttributeTargets.Method)]
    sealed class SpectrePatchAttribute(Type target, string member, PatchType kind, PropertyAccessor accessor = default) : Attribute
    {
        public Type Target = target; public string Member = member; public PatchType Kind = kind;
        public PropertyAccessor Accessor = accessor; public string Feature { get; set; }
    }
}
namespace UnityEngine
{
    static class Application { public static bool isFocused = true; }
    static class AudioSettings { public static double dspTime; }
    static class AudioListener { public static bool pause; }
    static class Debug { public static void LogWarning(string text) { } }
}
namespace SkyHook
{
    enum KeyLabel { Key, MouseLeft, MouseMiddle, MouseRight, MouseX1, MouseX2 }
    enum EventType { KeyPressed, KeyReleased }
    sealed class SkyHookEvent
    {
        public ushort Key; public KeyLabel Label; public EventType Type; readonly long ticks;
        public SkyHookEvent(ushort key, bool down, long time) { Key = key; Type = down ? EventType.KeyPressed : EventType.KeyReleased; ticks = time; }
        public long GetTimeInTicks() => ticks;
    }
}
static class AsyncInputManager { public static bool isActive = true; }
class Song { public double pitch = 1; }
class scrConductor { public Song song = new(); public double dspTimeSong, addoffset, songposition_minusi; public static double calibration_i; }
class scrController { public int maximumUsedKeys; }
static class ADOBase { public static scrConductor conductor; public static scrController controller; }
""";
}
