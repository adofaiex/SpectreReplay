using System;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// 驱动真实协程的等待、提交、尾段判定和释放分支。帧源只保存序号，避免依赖 Unity 绘制。
internal static class RenderJobBoundaryCheck
{
    private const string Pipeline = "Features/VideoRender/Pipeline/";

    private static ClassDeclarationSyntax Type(string file, string name) => CSharpSyntaxTree
        .ParseText(SrcUtil.Source(Driver.ProjectDir, file)).GetRoot().DescendantNodes()
        .OfType<ClassDeclarationSyntax>().Single(type => type.Identifier.ValueText == name);

    private static MethodDeclarationSyntax Method(ClassDeclarationSyntax type, string name) =>
        type.Members.OfType<MethodDeclarationSyntax>().Single(method => method.Identifier.ValueText == name);

    private static string Members(ClassDeclarationSyntax type, params string[] names) => string.Join("\n",
        type.Members.Where(member => member switch
        {
            MethodDeclarationSyntax method => names.Contains(method.Identifier.ValueText),
            PropertyDeclarationSyntax property => names.Contains(property.Identifier.ValueText),
            EnumDeclarationSyntax declaration => names.Contains(declaration.Identifier.ValueText),
            _ => false
        }));

    internal static int Run()
    {
        var job = Type(Pipeline + "VideoRenderJob.cs", "VideoRenderJob");
        var render = Type(Pipeline + "VideoRender.cs", "VideoRender");
        var state = Type("State/SpectreState.cs", "SpectreState");
        var actions = Type("State/SpectreState.cs", "PlayActions");
        var player = Type("Features/Replay/Runtime/ReplayPlayer.cs", "ReplayPlayer");
        var page = Type("Pages/PlaybackPage.cs", "Pages");
        var toast = Method(Type("Ui/Toast.cs", "Host"), "OnGUI").Body.Statements
            .TakeWhile(s => !s.ToString().StartsWith("var glass ="));
        var timeline = Method(Type("Ui/Timeline/TimelineOverlay.cs", "TimelineOverlay"), "Update").Body.Statements
            .OfType<LocalDeclarationStatementSyntax>().Single(s => s.Declaration.Variables[0].Identifier.ValueText == "shouldShow");
        var stopButton = Method(page, "DrawPlaybackState").DescendantNodes().OfType<IfStatementSyntax>()
            .Single(branch => branch.Condition.ToString().StartsWith("GUILayout.Button(stopLabel,", StringComparison.Ordinal));
        var release = Method(job, "ReleaseGameControl").Body.Statements
            .TakeWhile(s => !s.ToString().Contains("RestoreNativeInputSource()", StringComparison.Ordinal));
        var teardown = Method(job, "TearDown").Body.Statements.SkipWhile(s => s.ToString() != "ReleaseGameControl();")
            .TakeWhile(s => !s.ToString().StartsWith("bool finalizeStillRunning", StringComparison.Ordinal));
        var phases = Method(job, "Phases").Body.Statements;
        var capture = phases.OfType<WhileStatementSyntax>().Single(loop => loop.Condition.ToString().Contains("frameIndex < hardStop"));
        var steps = ((BlockSyntax)capture.Statement).Statements;
        var hotkey = steps.OfType<IfStatementSyntax>().Single(branch => branch.Condition.ToString() == "StopRequestedByHotkey()");
        // 跳过图形、音频与计时探针。用固定步长生成下一帧时间，保留选区、帧表、反压和终点判断。
        var flow = capture.WithStatement(SyntaxFactory.Block(steps.TakeWhile(s => !s.ToString().StartsWith("long frameTicks"))
            .Append(hotkey).Append(SyntaxFactory.ParseStatement("VideoRender.PinnedSongPosition = (frameIndex + 1) / (double)fps;"))
            .Concat(steps.Where(s => s.ToString().StartsWith("if (!rangeCaptureStarted")))
            .Concat(steps.SkipWhile(s => s.ToString() != "mixdown.CaptureFrame();").TakeWhile(s => s.ToString() != "frameIndex++;"))
            .Append(steps.Single(s => s.ToString() == "frameIndex++;"))
            .Concat(steps.SkipWhile(s => s is not WhileStatementSyntax loop || loop.Condition.ToString() != "!Flush()"))));
        var drain = phases.SkipWhile(s => s != capture).Skip(1)
            .TakeWhile(s => !s.ToString().StartsWith("if (frameIndex >= hardStop)"));
        var source = Fixture
            .Replace("__RENDER__", Members(render, "Phase", "Active", "ControlsGame", "CapturesWholeScreen", "ReplayInputInUse",
                "CancelRender", "NotifyPlaybackRestarted", "TryReadPinnedPosition", "CancelForSceneExit"))
            .Replace("__JOB__", Members(job, "Drive", "Update", "OnPlaybackStopped", "AbortOnPlaybackInterruption", "RequestCancel",
                "CancelForSceneExit", "ControlsGame", "CapturesWholeScreen", "Flush", "ReleasePendingFrame", "WaitForBackpressure",
                "StopRequestedByHotkey", "RangeStartReached", "ConsumeLoadedReplay", "NotifyCanceled", "ReportEnd"))
            .Replace("__TOAST__", string.Join(Environment.NewLine, toast))
            .Replace("__TIMELINE__", timeline.ToString())
            .Replace("__STOP_BUTTON__", stopButton.Statement.ToString())
            .Replace("__STOP_ALL__", Method(state, "StopAll").ToString())
            .Replace("__ACTIONS__", Members(actions, "StopPlaying", "SwitchToPlayMode", "SwitchToRecordMode", "UnloadReplay"))
            .Replace("__PLAYER_STOP__", Method(player, "Stop").ToString())
            .Replace("__RELEASE__", string.Join("\n", release))
            .Replace("__TEARDOWN__", string.Join("\n", teardown))
            .Replace("__END__", string.Join("\n", phases.SkipWhile(s => !s.ToString().StartsWith("double replayEndSong ="))
                .TakeWhile(s => !s.ToString().StartsWith("captureClock ="))))
            .Replace("__CAPTURE__", flow.ToString())
            .Replace("__DRAIN__", string.Join("\n", drain))
            .Replace("__RANGE_GUARD__", phases.OfType<IfStatementSyntax>()
                .Single(s => s.Condition.ToString() == "range.Enabled && !rangeCaptureStarted").ToString())
            .Replace("__PUBLISH__", string.Join("\n", phases.SkipWhile(s => s.ToString() != "finalizingReplay = true;")
                .Take(2).Select(s => s.ToString()).Append("yield return null;").Concat(phases.Where(s => s.ToString().Contains("finalizeError is OperationCanceledException")
                    || s.ToString() is "consumeReplay = true;" or "ConsumeLoadedReplay();"
                    || s.ToString().StartsWith("ReportEnd(SpectreAPI.RenderEndStatus.Completed")).Select(s => s.ToString()))));
        return RenderRepairCheck.RunFixture("JobBoundary", source,
            SrcUtil.Source(Driver.ProjectDir, "Features/Replay/Runtime/QuartzLiveBridge.cs"),
            SrcUtil.Source(Driver.ProjectDir, Pipeline + "RenderStageTiming.cs"),
            SrcUtil.Source(Driver.ProjectDir, Pipeline + "RenderFrameSchedule.cs"),
            SrcUtil.Source(Driver.ProjectDir, Pipeline + "RenderOutputPolicy.cs"));
    }

    private const string Fixture = """
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SpectreReplay;
using SpectreReplay.Features.Replay;
using SpectreReplay.Features.VideoRender;
using UnityEngine;
using static SpectreReplay.SpectreState;

namespace UnityEngine
{
    public enum KeyCode { None, A = 65 }
    static class Input { public static bool Down; public static bool GetKeyDown(KeyCode key) => Down; }
    class WaitForEndOfFrame { }
    static class Debug
    {
        public static void Log(object value) { }
        public static void LogWarning(object value) { }
        public static void LogError(object value) { }
        public static void LogException(Exception ex) => throw ex;
    }
}
namespace HarmonyLib
{
    static class AccessTools
    {
        public static Type TypeByName(string name) => typeof(QuartzDriver);
        public static MethodInfo Method(Type t, string name, Type[] args = null) => t.GetMethod(name, args ?? Type.EmptyTypes);
    }
}
static class QuartzDriver
{
    internal static int Starts, Keys;
    public static void Begin(Func<double> clock) => Starts++;
    public static void Key(KeyCode key, bool down) => Keys++;
    public static void End() { }
    public static void Register(string id, Func<KeyCode,bool> held, Func<KeyCode,bool> active) { }
    public static void Unregister(string id) { }
}
enum States { PlayerControl, Won, Fail, Fail2 }
class scrController { public static scrController instance = new(); public States state; public bool noFail; }
static class GCS { public static int hitMarginLimit, difficulty; }
static class Persistence { public static int hitMarginLimit; }
static class LocalizationManager { public static string GetLocalizedText(string key) => key; }
namespace SpectreReplay.Ui { static class HitScatter { public static void Reset() { } } static class Loc { public static string T(string key) => key; } }
namespace SpectreReplay.Pages
{
    static class Pages
    {
        public static void ClickStop() __STOP_BUTTON__
        public static void InvalidateTimingAnalysisCache() { }
        public static void NotifyReplayUnloaded() { }
    }
}
namespace SpectreReplay
{
    static class Settings { public static bool RenderStopOn = true, TimelineOn = true; public static int RenderStopKey = 65; }
    static class Overlay
    {
        static class ModernSettingsWindow { public static bool IsOpen, IsClosing; }
        static class Time { public static int frameCount; public static float unscaledTime; }
        enum EventType { Repaint }
        static class Event { public static (EventType type, int id) current = (EventType.Repaint, 0); }
        static readonly List<(float Born, float Life)> Cards = new() { (0, 3) };
        static readonly Dictionary<(float,float),float> Y = new();
        static int _stepFrame=-1;
        static bool painted;
        static void ReleaseToastGlass() { }
        static void Paint() { __TOAST__ painted=true; }
        public static bool ToastVisible(float t)
        {
            Time.unscaledTime=t;
            Time.frameCount++;
            painted=false;
            Paint();
            return painted;
        }
        public static bool TimelineVisible()
        {
            var state = new { Source = new object(), Duration = 1.0 };
            const bool InLevelScene = true;
            __TIMELINE__
            return shouldShow;
        }
    }
    static class SpectreAPI
    {
        public enum RenderEndStatus { Completed, Failed, Canceled }
        public static void RaisePlaybackStopped() { }
    }
    static class SpectreState
    {
        public static bool PlayMode, RecordMode, is_recording, is_playing, HitLocked, PendingSave, LateSaveMode, IgnoreMarkFail, IsFullRun;
        public static int PlayIndex, KeyEventIndex;
        public static ReplayData data;
        public enum NotifType { Warning }
        public static void TriggerMessage(string text, float extra = 0, NotifType type = NotifType.Warning) { }
        __STOP_ALL__
        public static class PlayActions
        {
            public static void StopRecording() => is_recording = false;
            __ACTIONS__
        }
    }
}
namespace SpectreReplay.Features.Replay
{
    class ReplayData { }
    static class ReplayManager { public static void UnLoadReplay(out ReplayData value) => value = new(); }
    static class ManagedInput
    {
        public static bool Active => is_playing;
        public static bool IsHeldVk(ushort vk) => false;
        public static List<ushort> SnapshotHeld(bool includePendingReleases) => new();
        public static void Clear() { }
    }
    static class KeyViewerBridge { public static ushort ToNativeVk(KeyCode key) => (ushort)key; }
    static class ReplayInputBridge { public static void Shutdown() { } }
    static class KeySoundPlayer { public static void Stop() { } }
    static class WavLoader { public static void Stop_keybdsound() { } }
    static class Patch_PlayerControlUpdate { public static void SyncKeyboardSound(bool finishing) { } }
    static class KeyboardSimulation
    {
        public struct INPUT { }
        public static INPUT MakeInput(byte key, bool down, bool extended) => default;
        public static void SendInputs(List<INPUT> keys) { }
    }
    static class ReplayPlayer
    {
        static bool _mirrorUsedThisPlayback;
        static byte[] CurrKeyState = new byte[256];
        static int? CachedDifficulty;
        static bool? CachedNoFail;
        static void SyncEditorNoFailButton() { }
        static void SyncDifficultyLabel() { }
        static void ReleaseLeakedKey(ushort key) { }
        static bool IsExtendedKey(ushort key) => false;
        __PLAYER_STOP__
    }
}
namespace SpectreReplay.Features.VideoRender
{
    enum VideoSurface { CleanCamera, WholeScreen }
    static class RenderOverlayCapture
    {
        internal static KeyCode QuartzKeyCode(ushort vk) => (KeyCode)vk;
        internal static void ResetJrpKeys() { }
    }
    static class RenderControlJobs { public static void CancelRetry(bool active) { } }
    static class VideoRenderQueue { public static void Pause() { } public static bool KeepReplay(ReplayData r) => false; }
    static class RenderMuxPolicy { public static double RangeAudioTrim(double t, ref double offset) => t; }
    static class UnscaledDeltaPin
    {
        public static bool Paused;
        public static void BeginBackpressureWait() => Paused = true;
        public static void EndBackpressureWait() => Paused = false;
    }
    static class VideoRender
    {
        __RENDER__
        public static VideoRenderJob Job;
        public static Phase CurrentPhase;
        public static bool CpuRetryPending, SuppressSceneExitCancel, CaptureInProgress, TimePinned = true;
        public static object CpuRetrySettings;
        public static double PinnedSongPosition;
        public enum Outcome { None, Completed, Canceled, Failed }
        public sealed class Snapshot
        {
            public int FramesDone, FramesTotal;
            public double EtaSeconds, CaptureSeconds;
            public string Error, Output;
            public Outcome Result;
        }
        public static Snapshot Current;
    }
    class FrameQueue
    {
        public int MaxInFlight = 2, Submitted, Taken;
        public bool Blocked;
        public int InFlight => Submitted - Taken;
        public void Grab(int index, double? pos) => Submitted++;
        public bool TryTake(out int index, out byte[] pixels, out bool failed)
        {
            index = Taken;
            failed = false;
            pixels = new byte[] { (byte)index };
            if (Blocked || InFlight == 0) return false;
            Taken++;
            return true;
        }
        public void RecycleOrHold(byte[] data) { }
    }
    class VideoEncoder
    {
        public bool Blocked;
        public List<byte> Output = new();
        public bool TrySubmit(byte[] bytes, int size, int repeats, Action<byte[]> recycle, Func<bool> canceled)
        {
            if (canceled()) throw new OperationCanceledException();
            if (Blocked) return false;
            for (int i = 0; i < repeats; i++) Output.Add(bytes[0]);
            recycle(bytes);
            return true;
        }
        public class PreStartException : Exception { }
        public static string ClassifyPreStartFailure(Exception e) => e.Message;
        public static string PreStartFailureLocalizationKey(string kind) => kind;
    }
    class Audio
    {
        public int Captures;
        public double Seconds => Captures / 60d;
        public bool Dead => false;
        public void CaptureFrame() => Captures++;
        public void Seal() { }
    }
    class VideoRenderJob
    {
        public readonly FrameQueue frames = new();
        public readonly VideoEncoder encoder = new();
        public readonly Audio mixdown = new();
        public readonly ReplayData sourceReplay = data;
        public bool wasPlayModeBeforeRender = true, playbackLive = true;
        public bool cancelRequested, endingCapture, stopCapture, suppressExitPlaytest;
        private string playbackFailure;
        private bool finalizingReplay, controlReleased, consumeReplay, endDetermined;
        private SpectreAPI.RenderEndStatus endStatus;
        private string endOutput, endError;
        private readonly Queue<int> captureRepeats = new();
        private readonly RenderBackpressureTiming backpressureTiming = new();
        private byte[] pendingPixels, blackout;
        private Action<byte[]> pendingRecycle;
        private int pendingRepeats, delivered, deliveredOutputFrames, failedReadbacks;
        private double replayEndSongPosition, muxAudioOffsetSec;
        private System.Diagnostics.Stopwatch captureClock;
        public class Options { public int Surface = (int)VideoSurface.WholeScreen; }
        public readonly Options options = new();
        public class Range { public bool Enabled; public double StartSongPosition = 2/60d, EndSongPosition = 5/60d; }
        public readonly Range range = new();
        public string finalizedOutputPath = "out.mp4";
        private Exception finalizeError;
        private double ReplayEndSongPosition() => 1;
        private void NotifyAudioFailed() => throw new Exception("audio");
        private void NotifyFailed(string error) => ReportEnd(SpectreAPI.RenderEndStatus.Failed, null, error);
        private void ReleaseGameControl() { __RELEASE__ }
        private void TearDown()
        {
            __TEARDOWN__
            ReleasePendingFrame();
            UnscaledDeltaPin.EndBackpressureWait();
            VideoRender.CaptureInProgress = false;
            VideoRender.Job = null;
        }
        __JOB__
        public IEnumerator Run() => Drive();
        private IEnumerator Phases()
        {
            const int fps = 60, outputFps = 60, hardStop = 100, tailFrames = 3;
            int frameIndex = 0, outputFrameIndex = 0, capturedFrames = 0, endFrame = -1;
            bool rangeCaptureStarted = !range.Enabled, wasPlaying = is_playing;
            double rangeTrimSeconds = 0;
            __END__
            __CAPTURE__
            __DRAIN__
            __RANGE_GUARD__
            VideoRender.CurrentPhase = VideoRender.Phase.Finalizing;
            string outputPath = finalizedOutputPath;
            __PUBLISH__
        }
    }
}
public static class RenderRepairFixture_JobBoundary
{
    static VideoRenderJob job;
    static IEnumerator flow;
    static readonly MethodInfo update = typeof(VideoRenderJob).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
    static void Begin(bool range = false)
    {
        scrController.instance.state = States.PlayerControl;
        PlayMode = is_playing = true;
        RecordMode = is_recording = false;
        data = new ReplayData();
        VideoRender.Current = new();
        VideoRender.CaptureInProgress = true;
        VideoRender.CurrentPhase = VideoRender.Phase.Capturing;
        VideoRender.PinnedSongPosition = 0;
        job = VideoRender.Job = new VideoRenderJob();
        job.range.Enabled = range;
        flow = job.Run();
        if (!Step() || !Step()) throw new Exception("initial frame");
    }
    static bool Step(bool down = false)
    {
        Input.Down = down;
        update?.Invoke(job, null);
        try { return flow.MoveNext(); }
        finally { Input.Down = false; }
    }
    static bool Finish(VideoRender.Outcome expected)
    {
        for (int i = 0; i < 120; i++)
            if (!Step()) return VideoRender.Current.Result == expected && !VideoRender.Active;
        return false;
    }
    static bool Complete(int frames) => Finish(VideoRender.Outcome.Completed)
        && job.encoder.Output.SequenceEqual(Enumerable.Range(0, frames).Select(i => (byte)i));
    static bool Pressure(int wait, bool cancel)
    {
        Begin();
        job.frames.Blocked = wait != 1;
        job.encoder.Blocked = wait != 0;
        Step();
        if (wait != 1) Step();
        if (wait == 2) { job.frames.Blocked = false; Step(); }
        int count = job.frames.Submitted;
        bool waiting = UnscaledDeltaPin.Paused;
        Step(true);
        if (cancel) VideoRender.CancelRender();
        job.frames.Blocked = job.encoder.Blocked = false;
        bool ended = cancel ? Finish(VideoRender.Outcome.Canceled) && data == job.sourceReplay : Complete(count);
        return waiting && ended && job.mixdown.Captures == count && !UnscaledDeltaPin.Paused;
    }
    public static string[] Run()
    {
        var results = new List<string>();
        void Check(bool ok, string name) => results.Add((ok ? "✓ " : "✗ ") + name
            + $" [result={VideoRender.Current.Result}, frames={job.encoder.Output.Count}]");
        Begin();
        StopAll();
        Step();
        VideoRender.NotifyPlaybackRestarted();
        Check(Finish(VideoRender.Outcome.Failed) && data == job.sourceReplay,
            "RJB-RESET Restart/Quit StopAll before Start_Rewind cannot publish a truncated video");
        Begin();
        StopAll();
        bool stopped = Finish(VideoRender.Outcome.Failed) && VideoRender.Current.Error == "note.stop_playing";
        Begin();
        VideoRender.NotifyPlaybackRestarted();
        Check(Finish(VideoRender.Outcome.Failed) && VideoRender.Current.Error == "rendervideo.playback_restarted" && stopped,
            "RJB-REASON stopping playback and restarting the level report their actual causes");
        Begin();
        SpectreReplay.Pages.Pages.ClickStop();
        Check(Finish(VideoRender.Outcome.Canceled) && data == job.sourceReplay,
            "RJB-STOP playback stop cancels capture and retains the loaded replay");
        Begin();
        PlayActions.UnloadReplay();
        bool unloaded = Finish(VideoRender.Outcome.Canceled) && !PlayMode && RecordMode && data != job.sourceReplay;
        Begin();
        VideoRender.CancelRender();
        data = new ReplayData();
        Check(Finish(VideoRender.Outcome.Canceled) && is_playing && unloaded,
            "RJB-OWNER teardown respects unload and a newly playing replacement");
        bool terminal = true;
        foreach (States state in new[] { States.Won, States.Fail, States.Fail2 })
        {
            Begin();
            scrController.instance.state = state;
            PlayActions.StopPlaying();
            terminal &= Complete(5);
        }
        Begin();
        PlayActions.StopPlaying(naturalEnd: true);
        VideoRender.NotifyPlaybackRestarted();
        Check(Complete(1) && terminal, "RJB-END Won, Fail and Fail2 retain tails, same-frame natural transition drains");
        Begin(true);
        bool selected = Complete(6);
        Begin(true);
        Step(true);
        bool before = Finish(VideoRender.Outcome.Failed) && data == job.sourceReplay;
        Begin(true);
        Step(); Step(true);
        Check(Complete(1) && before && selected, "RJB-RANGE selection keeps its tail, hotkey omits tail and rejects an empty selection");
        bool pressure = true;
        for (int wait = 0; wait < 3; wait++) pressure &= Pressure(wait, false) & Pressure(wait, true);
        Check(pressure, "RJB-PRESSURE single key-down in GPU or either encoder wait drains exactly the submitted frames, cancel wins");
        Begin();
        QuartzLiveBridge.TryInstall();
        bool exclusive = QuartzDriver.Starts == 0 && VideoRender.CapturesWholeScreen;
        bool hidden = !SpectreReplay.Overlay.ToastVisible(0);
        bool blocked = !SpectreReplay.Overlay.TimelineVisible();
        Step(true);
        bool released = VideoRender.Active && !VideoRender.ControlsGame && !VideoRender.CapturesWholeScreen;
        data = new ReplayData();
        PlayMode = is_playing = true;
        Check(hidden && SpectreReplay.Overlay.ToastVisible(1) && !SpectreReplay.Overlay.ToastVisible(4),
            "RJB-TOAST transient mod notifications stay out of captured pixels and resume during mux");
        Check(blocked && SpectreReplay.Overlay.TimelineVisible(),
            "RJB-TIMELINE next replay can use the timeline while the previous file is muxing");
        QuartzLiveBridge.TryInstall();
        QuartzLiveBridge.Edge(65, true);
        VideoRender.CancelForSceneExit();
        bool kept = Complete(2) && is_playing;
        QuartzLiveBridge.Edge(65, false);
        Check(exclusive && released && kept, "RJB-SCREEN whole-screen blocking ends before mux and a new scene exit preserves output");
        Check(QuartzDriver.Starts == 1 && QuartzDriver.Keys == 2,
            "RJB-QUARTZ live driver accepts a press in mux and release after publication");
        QuartzLiveBridge.Shutdown();
        return results.ToArray();
    }
}
""";
}
