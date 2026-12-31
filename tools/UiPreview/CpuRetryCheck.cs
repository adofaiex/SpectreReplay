using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

/// <summary>
/// 后端中途失败 → CPU 重跑的形状与真实入口行为检查。
///
/// 这类缺陷在游戏里表现为「渲染跑了半小时，最后一分钟失败，然后什么都没发生」。
/// 重跑钩子必须挂在终态上报之后，否则会被 StartRender 的 Job != null 守卫挡掉。
/// </summary>
internal static class CpuRetryCheck
{
    internal static (int Total, int Failed) Run()
    {
        int total = 0, failed = 0;
        string vr = Read("Features/VideoRender/Pipeline/VideoRender.cs");
        string job = Read("Features/VideoRender/Pipeline/VideoRenderJob.cs");
        string enc = Read("Features/VideoRender/Pipeline/VideoEncoder.cs");
        string pages = Read("Pages/Pages.cs");

        Console.WriteLine("  ── CPU 重跑 ──");

        Check(enc.Contains("internal bool IsBackendFailure()", StringComparison.Ordinal),
            "① VideoEncoder 能识别后端失败");
        Check(enc.Contains("\"Error while opening encoder\"", StringComparison.Ordinal)
            && enc.Contains("\"Unknown encoder\"", StringComparison.Ordinal)
            && enc.Contains("\"Could not open encoder\"", StringComparison.Ordinal),
            "① 失败特征覆盖编码器不可用");
        Check(!enc.Contains("\"Invalid argument\"", StringComparison.Ordinal)
            && !enc.Contains("\"not supported\"", StringComparison.Ordinal)
            && !enc.Contains("\"Specified pixel format\"", StringComparison.Ordinal),
            "① 特征表不含裸 Invalid argument / not supported / pixel format");

        Check(vr.Contains("internal static void RequestCpuRetry(", StringComparison.Ordinal)
            && vr.Contains("internal static void StartCpuRetry(", StringComparison.Ordinal),
            "② VideoRender 有请求/启动重跑");
        Check(vr.Contains("CpuRetryUsed", StringComparison.Ordinal)
            && vr.Contains("ForceCpuNextRun", StringComparison.Ordinal),
            "② 只自动重跑一次 + 强制 CPU");

        Check(job.Contains("encoder.IsBackendFailure()", StringComparison.Ordinal)
            && job.Contains("VideoRender.RequestCpuRetry(", StringComparison.Ordinal),
            "③ NotifyFailed 触发重跑");
        Check(job.Contains("VideoRender.StartCpuRetry(retryRange, retryReason);", StringComparison.Ordinal)
            && job.Contains("SpectreAPI.RaiseRenderFinished(endStatus, endOutput, endError);", StringComparison.Ordinal),
            "③ 重跑钩子在终态上报之后");
        Check(job.Contains("job.isCpuRetry = VideoRender.ForceCpuNextRun", StringComparison.Ordinal)
            && job.Contains("VideoEncoder.HardwareBackend.Cpu", StringComparison.Ordinal),
            "③ 作业在 Launch 捕获 CPU 后端");
        Check(pages.Contains("if (!string.IsNullOrEmpty(s.Detail))", StringComparison.Ordinal)
            && pages.Contains("GUILayout.Label(s.Detail, Gui.NoteStyle)", StringComparison.Ordinal),
            "④ 重跑原因显示在阶段下");

        try
        {
            failed += RenderRepairCheck.RunFixture("RenderLifecycle", LifecycleSource(vr, job),
                Read("Features/VideoRender/Pipeline/RenderStageTiming.cs"),
                Read("Features/VideoRender/Control/RenderControlJobs.cs"),
                Read("Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs"), LifecycleFixture);
            total += 32;
        }
        catch (Exception ex) { Check(false, "⑤ 生命周期源码提取失败：" + ex.Message); }

        Console.WriteLine($"  CPU 重跑：{total} 条，失败 {failed}");
        return (total, failed);

        void Check(bool ok, string label)
        {
            total++;
            Console.WriteLine((ok ? "    ✓ " : "    ✗ ") + label);
            if (!ok) failed++;
        }
    }

    // 生命周期方法完整提取；只替换 Unity、编码器和服务边界，不复制状态机算法。
    private static string LifecycleSource(string render, string job)
    {
        static ClassDeclarationSyntax Type(string source, string name) => CSharpSyntaxTree.ParseText(source)
            .GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(type => type.Identifier.ValueText == name);
        static string Members(ClassDeclarationSyntax type, params string[] names) => string.Join("\n",
            names.Select(name => type.Members.Single(member => member switch
            {
                BaseTypeDeclarationSyntax declaration => declaration.Identifier.ValueText == name,
                MethodDeclarationSyntax method => method.Identifier.ValueText == name,
                PropertyDeclarationSyntax property => property.Identifier.ValueText == name,
                FieldDeclarationSyntax field => field.Declaration.Variables.Any(variable => variable.Identifier.ValueText == name),
                _ => false,
            }).ToFullString()));
        string renderMembers = Members(Type(render, "VideoRender"), "Phase", "Outcome", "RenderRange", "Snapshot",
            "CurrentPhase", "Current", "Job", "Active", "PendingRange", "ForceCpuNextRun", "CpuRetryPending",
            "CpuRetryUsed", "CpuRetryRange", "CpuRetryReason", "CpuRetrySettings", "Installed", "TryStartRender",
            "TryStartQueued", "StartRenderInternal", "RequestCpuRetry", "StartCpuRetry", "CancelRender", "CloseJob", "ResetSnapshot");
        string jobMembers = Members(Type(job, "VideoRenderJob"), "Launch", "RequestCancel", "ReportEnd", "TearDown");
        string mainMembers = Members(Type(Read("Main.cs"), "Main"), "retainedSavePatches", "cleanupPending", "CleanupPending", "RetryPendingCleanup", "ShutdownForMelonUnload", "Teardown", "RetainEffectRemoverSaveProtection", "OnToggle", "OnQuitting");
        string disable = Members(Type(Read("Features/EffectRemover/EffectRemover.cs"), "EffectRemover"), "TryPrepareForDisable", "PrepareForForcedUnload");
        return """
using System;
using System.IO;
using System.Threading;
using UnityEngine;
using HarmonyLib;
using SpectreReplay.API;
using SpectreReplay.Features.Replay;
using SpectreReplay.PatchShared;
using static SpectreReplay.SpectreState;
using SpectreReplay.Loader;
using Directory = FixtureDirectory;
namespace SpectreReplay.Features.VideoRender {
    internal static partial class VideoRender {
__RENDER__
    }
    internal sealed partial class VideoRenderJob {
__JOB__
    }
}
namespace SpectreReplay {
    public static partial class Main {
__MAIN__
    }
}
namespace SpectreReplay.Features.EffectRemover {
    internal static class Patch_LevelDataCopySafety { }
    internal static class Patch_EditorLoadGameScene { }
    internal static class Patch_EffectDataSafety { }
    internal static partial class EffectRemover {
__DISABLE__
    }
}
""".Replace("__RENDER__", renderMembers).Replace("__JOB__", jobMembers)
            .Replace("__MAIN__", mainMembers).Replace("__DISABLE__", disable);
    }

    private const string LifecycleFixture = """
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using SpectreReplay.Loader;
using SpectreReplay;
using SpectreReplay.API;
using SpectreReplay.Features.Replay;
using SpectreReplay.Features.VideoRender;

public static class RenderRepairFixture_RenderLifecycle
{
    public static Action ReleaseHook, StopHook, FlushHook;
    public static bool RejectDisable, FailWindow, FailEmergencyGuard, InstalledAtControlInstall;
    private static readonly List<string> results = new();
    private static void Check(bool ok, string label) => results.Add((ok ? "✓ " : "✗ ") + label);
    private static RenderControlResult Status(string id) => RenderControlJobs.Status(id, 0);
    private static void Reset()
    {
        ReleaseHook = StopHook = FlushHook = null;
        SpectreAPI.Finished = null;
        SpectreAPI.FinishedCount = 0;
        RejectDisable = FailWindow = FailEmergencyGuard = false;
        Main.ResetLoaderSession();
        SpectreReplay.Features.EffectRemover.EffectRemover.ModDisabled = false;
        SpectreReplay.Features.EffectRemover.DisabledEffectSaveGuard.InstallCalls = 0;
        SpectreReplay.PatchShared.SpectrePatchHub.SavePatchApplied = true;
        SpectreReplay.PatchShared.SpectrePatchHub.CopyPatchApplied = true;
        SpectreReplay.PatchShared.SpectrePatchHub.UnpatchCalls = 0;
        SpectreReplay.PatchShared.SpectrePatchHub.RetainCalls = 0;
        SpectreReplay.PatchShared.SpectrePatchHub.InitializeCalls = 0;
        SpectreReplay.PatchShared.SpectrePatchHub.FailUnpatch = false;
        VideoRender.CloseJob();
        VideoRender.Installed = Settings.RenderOn = true;
        VideoRender.CpuRetryPending = VideoRender.CpuRetryUsed = VideoRender.ForceCpuNextRun = false;
        VideoRender.CpuRetrySettings = null;
        SpectreState.data = new ReplayData();
    }
    private static VideoRenderJob Start(RenderEncodingSettings settings = null)
    {
        if (!VideoRender.TryStartQueued(new VideoRender.RenderRange(true, 1, 2), settings ?? new RenderEncodingSettings()))
            throw new InvalidOperationException("fixture could not launch through TryStartQueued");
        return VideoRender.Job;
    }
    private static void FailForRetry(VideoRenderJob job, RenderEncodingSettings settings)
    {
        VideoRender.RequestCpuRetry(new VideoRender.RenderRange(true, 1, 2), "backend", settings);
        job.End(SpectreAPI.RenderEndStatus.Failed, null, "backend");
    }
    public static string[] Run()
    {
        results.Clear();
        Reset();
        var settings = new RenderEncodingSettings { Master = true };
        VideoRenderJob old = Start(settings);
        string id = RenderControlJobs.Id;
        FailForRetry(old, settings);
        SpectreAPI.Finished = () => {
            Settings.RenderOn = false;
            Check(Status(id).State == "retrying" && !VideoRender.Active,
                "LC01 failed attempt is retrying only after CloseJob before RenderFinished");
            Check(!VideoRender.TryStartRender(VideoRender.RenderRange.Full) && VideoRender.CpuRetryPending
                && VideoRender.CpuRetryUsed && ReferenceEquals(VideoRender.CpuRetrySettings, settings),
                "LC02 synchronous manual start with RenderOn=false preserves pending retry and settings");
            Check(!VideoRender.TryStartQueued(VideoRender.RenderRange.Full, new RenderEncodingSettings())
                && VideoRender.CpuRetryPending && ReferenceEquals(VideoRender.CpuRetrySettings, settings),
                "LC03 synchronous queued start cannot replace pending retry settings");
        };
        old.Cleanup();
        Check(Status(id).State == "failed" && Status(id).Output == null && !VideoRender.Active
            && !VideoRender.CpuRetryPending && VideoRender.CpuRetrySettings == null && !VideoRender.ForceCpuNextRun,
            "LC04 rejected CPU retry terminates failed instead of hanging retrying");

        Reset();
        settings = new RenderEncodingSettings { Master = true };
        old = Start(settings); id = RenderControlJobs.Id;
        FailForRetry(old, settings);
        old.Cleanup();
        VideoRenderJob retry = VideoRender.Job;
        Check(retry != null && !ReferenceEquals(retry, old) && RenderControlJobs.Id == id
            && Status(id).State == "active" && retry.IsCpu && retry.Hardware == VideoEncoder.HardwareBackend.Cpu
            && ReferenceEquals(retry.Options, settings) && retry.Range.Enabled,
            "LC05 real CPU retry launch retains logical jobId, range, settings and CPU backend");
        Check(!VideoRender.ForceCpuNextRun && VideoRender.CpuRetrySettings == null && VideoRender.CpuRetryUsed,
            "LC06 retry launch consumes transient settings without resetting retry budget");
        int finished = SpectreAPI.FinishedCount;
        old.Cleanup();
        Check(ReferenceEquals(VideoRender.Job, retry) && SpectreAPI.FinishedCount == finished && Status(id).State == "active",
            "LC07 late duplicate old teardown cannot close the new CPU attempt or emit again");
        VideoRender.RequestCpuRetry(VideoRender.RenderRange.Full, "second failure", new RenderEncodingSettings());
        Check(!VideoRender.CpuRetryPending, "LC08 CPU retry cannot receive a second automatic retry budget");
        retry?.End(SpectreAPI.RenderEndStatus.Completed, "retry.mov", null);
        retry?.Cleanup();
        Check(Status(id).State == "completed" && Status(id).Output == "retry.mov", "LC09 successful retry publishes its completed output");

        Reset(); old = Start(); id = RenderControlJobs.Id;
        FailForRetry(old, new RenderEncodingSettings());
        SpectreAPI.Finished = VideoRender.CancelRender;
        old.Cleanup();
        VideoRender.StartCpuRetry(VideoRender.RenderRange.Full, "late retry");
        Check(!VideoRender.Active && !VideoRender.CpuRetryPending && VideoRender.CpuRetrySettings == null
            && Status(id).State == "canceled", "LC10 cancel during pending retry blocks both scheduled and late retry launch");

        Reset(); old = Start(); id = RenderControlJobs.Id;
        VideoRender.Current.Output = "unfinished.mov";
        VideoRender.CancelRender();
        Check(old.CancelRequested && ReferenceEquals(VideoRender.Job, old) && Status(id).State == "active" && Status(id).Output == null,
            "LC11 active cancellation requests cleanup without reporting a terminal state early");
        bool cleanupObserved = false, cleanupWasActive = true;
        ReleaseHook = () => { cleanupObserved = true; cleanupWasActive &= Status(id).State == "active" && ReferenceEquals(VideoRender.Job, old); };
        old.End(SpectreAPI.RenderEndStatus.Canceled, null, null);
        old.Cleanup();
        Check(cleanupObserved && cleanupWasActive && Status(id).State == "canceled" && Status(id).Output == null
            && VideoRender.Current.Output == "", "LC12 cancellation stays nonterminal inside real cleanup then reports canceled without output");

        Reset(); old = Start(); id = RenderControlJobs.Id;
        VideoRender.Current.Output = "failed.mov";
        VideoRender.CancelRender();
        old.End(SpectreAPI.RenderEndStatus.Failed, null, "failure won");
        old.Cleanup();
        Check(Status(id).State == "failed" && Status(id).Output == null && VideoRender.Current.Result == VideoRender.Outcome.Failed
            && VideoRender.Current.Output == "", "LC13 cancel flag does not replace the actual ReportEnd failure or leak output");
        Reset(); old = Start(); id = RenderControlJobs.Id;
        old.End(SpectreAPI.RenderEndStatus.Completed, "committed.mov", null);
        VideoRender.CancelRender();
        old.Cleanup();
        Check(Status(id).State == "completed" && Status(id).Output == "committed.mov"
            && VideoRender.Current.Result == VideoRender.Outcome.Completed,
            "LC14 late cancellation follows the already determined ReportEnd completion");
        VideoRender.CancelRender();
        Check(Status(id).State == "completed" && Status(id).Output == "committed.mov", "LC15 idle cancel preserves the previous completed result");

        Reset();
        Check(Main.Toggle(true) && InstalledAtControlInstall, "LC16 real enable opens render entry before installing control service");
        bool stopObserved = false, stopBlocked = false;
        StopHook = () => {
            stopObserved = true;
            stopBlocked = !VideoRender.Installed && !VideoRender.TryStartRender(VideoRender.RenderRange.Full)
                && !VideoRender.TryStartQueued(VideoRender.RenderRange.Full, new RenderEncodingSettings());
        };
        Check(Main.Toggle(false) && stopObserved && stopBlocked && !VideoRender.Active && !VideoRender.Installed,
            "LC17 real Teardown closes entry before synchronous StopPlaying manual/queue callbacks");
        Check(!VideoRender.TryStartRender(VideoRender.RenderRange.Full)
            && !VideoRender.TryStartQueued(VideoRender.RenderRange.Full, new RenderEncodingSettings()),
            "LC18 disabled main-thread callbacks cannot start manual or queued renders");
        StopHook = null;
        Check(Main.Toggle(true) && VideoRender.TryStartRender(VideoRender.RenderRange.Full), "LC19 real re-enable restores manual launch");
        VideoRender.Job?.Cleanup();
        Check(VideoRender.TryStartQueued(VideoRender.RenderRange.Full, new RenderEncodingSettings()), "LC20 re-enable also restores queued launch");
        VideoRender.Job?.Cleanup();

        Reset(); Main.Toggle(true); RejectDisable = true;
        Check(!Main.Toggle(false) && VideoRender.Installed && RenderControl.Installed
            && VideoRender.TryStartRender(VideoRender.RenderRange.Full),
            "LC21 real disable-preparation catch refuses teardown but restores the previously enabled render entry");
        VideoRender.Job?.Cleanup();
        VideoRender.Installed = false;
        Check(!Main.Toggle(false) && !VideoRender.Installed, "LC22 refused teardown preserves an already closed render entry");

        Reset();
        bool quitBlocked = false;
        FlushHook = () => { quitBlocked = !VideoRender.Installed && !VideoRender.TryStartRender(VideoRender.RenderRange.Full)
            && !VideoRender.TryStartQueued(VideoRender.RenderRange.Full, new RenderEncodingSettings()); };
        Main.Quit();
        Check(quitBlocked && !VideoRender.Installed && !VideoRender.Active, "LC23 quit closes render entry before synchronous flush callbacks");

        Reset(); VideoRender.Installed = false; FailWindow = RejectDisable = true;
        Check(!Main.Toggle(true) && !VideoRender.Installed && !VideoRender.TryStartRender(VideoRender.RenderRange.Full),
            "LC24 enable failure cannot reopen rendering through refused teardown rollback");
        FailWindow = RejectDisable = false;
        Check(Main.Toggle(true) && VideoRender.TryStartRender(VideoRender.RenderRange.Full), "LC25 successful enable recovers after failed enable cleanup");
        VideoRender.Job?.Cleanup();

        Reset(); Main.Toggle(true); RejectDisable = true;
        Check(Main.Unload() && Main.LoaderSessionReleased && !VideoRender.Installed && !RenderControl.Installed
            && SpectreReplay.Features.EffectRemover.EffectRemover.ModDisabled
            && SpectreReplay.Features.EffectRemover.DisabledEffectSaveGuard.InstallCalls == 1
            && SpectreReplay.PatchShared.SpectrePatchHub.UnpatchCalls == 1,
            "LDR12 forced shutdown entry installs the emergency guard after handoff failure before releasing loader state");

        Reset(); Main.Toggle(true); RejectDisable = FailEmergencyGuard = true;
        Check(Main.Unload() && Main.LoaderSessionReleased && !VideoRender.Installed && !RenderControl.Installed
            && SpectreReplay.Features.EffectRemover.EffectRemover.ModDisabled
            && SpectreReplay.Features.EffectRemover.DisabledEffectSaveGuard.InstallCalls == 1
            && SpectreReplay.PatchShared.SpectrePatchHub.RetainCalls == 1
            && SpectreReplay.PatchShared.SpectrePatchHub.UnpatchCalls == 0
            && SpectreReplay.PatchShared.SpectrePatchHub.SavePatchApplied
            && SpectreReplay.PatchShared.SpectrePatchHub.CopyPatchApplied,
            "LDR13 forced shutdown entry retains core save and history patches when emergency guard installation fails");

        Reset(); Main.Toggle(true); RejectDisable = FailEmergencyGuard = true;
        SpectreReplay.PatchShared.SpectrePatchHub.SavePatchApplied = false;
        Check(!Main.Unload() && Main.LoaderSessionReleased && !VideoRender.Installed && !RenderControl.Installed,
            "LDR14 unconfirmed save protection returns failure while forced shutdown still clears loader state");

        Reset(); FailWindow = RejectDisable = true;
        Check(!Main.Toggle(true) && !Main.IsEnabled && !RenderControl.Installed && !MainThread.Installed
            && SpectreReplay.Features.EffectRemover.DisabledEffectSaveGuard.InstallCalls == 1
            && SpectreReplay.PatchShared.SpectrePatchHub.UnpatchCalls == 1
            && Main.Unload() && Main.LoaderSessionReleased,
            "LDR15 failed enable tears down services and hands off protection before the loader can skip disable");

        Reset(); FailWindow = RejectDisable = FailEmergencyGuard = true;
        bool rolledBack = !Main.Toggle(true) && !Main.IsEnabled && !RenderControl.Installed && !MainThread.Installed
            && SpectreReplay.PatchShared.SpectrePatchHub.RetainCalls == 1
            && SpectreReplay.PatchShared.SpectrePatchHub.SavePatchApplied && SpectreReplay.PatchShared.SpectrePatchHub.CopyPatchApplied;
        FailWindow = false;
        bool safeRetry = !Main.Toggle(true) && SpectreReplay.PatchShared.SpectrePatchHub.InitializeCalls == 1;
        FailEmergencyGuard = RejectDisable = false;
        Check(rolledBack && safeRetry && Main.Toggle(true) && Main.IsEnabled && MainThread.Installed && RenderControl.Installed,
            "LDR16 retry leaves retained core hooks in place until the previous protection can be handed off");

        Reset(); FailWindow = RejectDisable = FailEmergencyGuard = true;
        SpectreReplay.PatchShared.SpectrePatchHub.SavePatchApplied = false;
        Check(!Main.Toggle(true) && !Main.IsEnabled && !Main.Unload() && Main.LoaderSessionReleased
            && SpectreReplay.PatchShared.SpectrePatchHub.RetainCalls == 2,
            "LDR17 unregister after failed enable retries unconfirmed protection and reports failure");

        Reset(); Main.Toggle(true);
        SpectreReplay.PatchShared.SpectrePatchHub.FailUnpatch = true;
        bool disableRefused = !Main.Toggle(false) && Main.IsEnabled && Main.CleanupPending;
        SpectreReplay.PatchShared.SpectrePatchHub.FailUnpatch = false;
        Check(disableRefused && Main.Toggle(false) && !Main.IsEnabled && !Main.CleanupPending,
            "LDR28 failed cleanup keeps the loader enabled until the tracked patch is removed on retry");
        return results.ToArray();
    }
}

internal static class FixtureDirectory
{
    public static bool Exists(string path) => false;
    public static void Delete(string path, bool recursive) => throw new InvalidOperationException("fixture must not delete files");
}
namespace UnityEngine {
    public class MonoBehaviour {
        public object gameObject = new();
        protected static void DontDestroyOnLoad(object host) { }
        protected static void Destroy(object host) { }
    }
    public sealed class GameObject {
        public GameObject(string name) { }
        public T AddComponent<T>() => (T)Activator.CreateInstance(typeof(T), nonPublic: true);
    }
    public static class Mathf { public static float Clamp01(float value) => Math.Clamp(value, 0f, 1f); }
    public static class Debug {
        public static bool isDebugBuild;
        public static void Log(object value) { }
        public static void LogWarning(object value) { }
        public static void LogError(object value) { }
        public static void LogException(Exception value) { }
    }
    public static class Application {
        public static event Func<bool> wantsToQuit;
        public static event Action quitting;
    }
}
public static class LocalizationManager { public static string GetLocalizedText(string key) => key; }
public sealed class FloorOwner { public List<int> listFloors = new() { 0, 1 }; public List<int> floors = new() { 0, 1 }; }
public static class ADOBase { public static FloorOwner lm = new(), editor = new(); }
public static class scrController { public static object instance = new(); }
namespace SpectreReplay.API {
    public static class SpectreAPI {
        public enum RenderEndStatus { Completed, Failed, Canceled }
        public static Action Finished;
        public static int FinishedCount;
        public static void RaiseRenderStarted() { }
        public static void RaiseRenderFinished(RenderEndStatus status, string output, string error) { FinishedCount++; Finished?.Invoke(); }
    }
}
namespace SpectreReplay {
    internal static class Settings {
        public static bool RenderOn = true, ReplayOn, ManualSave, CancelSave, GetDataFromAsyncInput, EffectRemoverOn, AlwaysShowMaxUsedKeys, CrossEraAccuracy, FixEditorDecorationPlaceholders;
        public static List<int> AllowedKeyboardSpecialKeys = new(), AllowedAsyncSpecialKeys = new();
        public static void check(string path) { }
    }
    internal static class SpectreState {
        public enum NotifType { Warning }
        public static ReplayData data = new();
        public static bool PlayMode, DebugMode, debug_skip_Verification, debug_no_encryption, debug_hide_text, debug_use_old_hit;
        public static void TriggerMessage(string text, float extra = 0, NotifType type = NotifType.Warning) { }
        public static void SetGetKeyAsyncEnabled(bool value) { }
        public static class OpenReplayLevel { public static void CancelPending() { } }
        public static class PlayActions {
            public static void StopPlaying() => RenderRepairFixture_RenderLifecycle.StopHook?.Invoke();
            public static void StopRecording() { }
            public static void SwitchToPlayMode() { }
            public static void SwitchToRecordMode() { }
        }
    }
    public static partial class Main {
        public static IModLoaderHost Loader = new LoaderStub();
        public static bool IsEnabled;
        private static bool initialized;
        private static readonly object LoaderLock = new();
        private const string ActiveLoaderKey = "SpectreReplay.RenderLifecycleFixture.ActiveLoader";
        public static void ResetLoaderSession() {
            Loader = new LoaderStub();
            initialized = true;
            IsEnabled = false;
            retainedSavePatches = false;
            cleanupPending = false;
            AppDomain.CurrentDomain.SetData(ActiveLoaderKey, "fixture");
        }
        public static bool LoaderSessionReleased => !initialized && !IsEnabled && Loader == null
            && AppDomain.CurrentDomain.GetData(ActiveLoaderKey) == null;
        public static bool Toggle(bool enabled) => OnToggle(enabled);
        public static bool Unload() => ShutdownForMelonUnload();
        public static void Quit() => OnQuitting();
    }
    internal static class MainThread {
        internal static bool Installed;
        public static void Install() { Installed = true; }
        public static void Uninstall() { Installed = false; }
    }
    internal static class PatchManager { public static void Initialize(object value) { } public static void UnpatchAll() { } }
    internal static class AudioRecorder { public static void StopAllMicrophones() { } }
}
namespace SpectreReplay.Features.Replay {
    public sealed class ReplayData { public List<int> HitSnapshots = new() { 1 }; public void Reset() { } }
    internal static class AsyncInputInjector { internal static void Shutdown() { } internal static void InstallExternalKeyTracking() { } }
    internal static class ManualSaveHotkey { public static void Reset() { } }
    internal static class KeySoundPlayer { public static void Dispose() { } }
    internal static class ReplaySaveShutdown { internal static bool WantsToQuit() => true; }
    internal static class KeyViewerBridge { public static void Reset() { } }
    internal static class CheryToolsKvBridge { public static void Reset() { } }
    internal static class ReplayInputBridge { public static void Reset() { } }
    internal static class TimelineController {
        public static readonly TimelineState State = new();
        public static void Clear() { }
        public sealed class TimelineState { public object Source; public double Duration; public Selection Selection = new(); }
        public sealed class Selection { public double Start, End; }
    }
}
namespace SpectreReplay.Features.VideoRender {
    internal static partial class VideoRender {
        internal static bool CaptureInProgress;
        private static void ResetLeakedPins() { }
        private static void UnpinTimeline() { }
    }
    internal sealed partial class VideoRenderJob : UnityEngine.MonoBehaviour {
        private readonly RenderBackpressureTiming backpressureTiming = new();
        private string PipelineDiagnostics() => "fixture: not under test";
        private string encoderPath, controlJobId, endOutput, endError, tempDir;
        private VideoRender.RenderRange renderRange;
        private RenderEncodingSettings options;
        private SpectreReplay.Features.Replay.ReplayData sourceReplay;
        private bool wasPlayModeBeforeRender, isCpuRetry, autoRestart, cancelRequested, endDetermined, tornDown;
        private bool finalizingReplay, consumeReplay, preserveWorkspace;
        private SpectreAPI.RenderEndStatus endStatus;
        private VideoEncoder.HardwareBackend hardware;
        private Stopwatch captureClock;
        private Thread finalizeWorker, _encoderPreStart;
        private VideoEncoder encoder;
        private IDisposable frames, mixdown;
        private readonly EncoderPreStartOwnership<VideoEncoder> encoderOwnership = new();
        internal bool CancelRequested => cancelRequested;
        internal bool IsCpu => isCpuRetry;
        internal VideoEncoder.HardwareBackend Hardware => hardware;
        internal RenderEncodingSettings Options => options;
        internal VideoRender.RenderRange Range => renderRange;
        internal void End(SpectreAPI.RenderEndStatus status, string output, string error) => ReportEnd(status, output, error);
        internal void Cleanup() => TearDown();
        private void ClearCpuRetryStart() { }
        private void ReleaseGameControl() => RenderRepairFixture_RenderLifecycle.ReleaseHook?.Invoke();
        private void ReleasePendingFrame() { }
        private void DeferCleanupAfterWorker(VideoEncoder value, string path, Thread worker) { }
    }
    internal sealed class RenderEncodingSettings { internal bool Master; internal VideoEncoder.HardwareBackend Hardware = VideoEncoder.HardwareBackend.Gpu; }
    internal sealed class VideoEncoder {
        internal enum HardwareBackend { Cpu, Gpu }
        internal enum ProbeState { Pending, Ready }
        internal sealed class ProbeSnapshot { internal ProbeState State = ProbeState.Ready; internal string Path = "fixture-encoder"; }
        internal bool HasActiveWorker => false;
        internal void Dispose() { }
        internal static void WarmUp(bool? masterOverride = null) { }
        internal static ProbeSnapshot ReadProbeSnapshot() => new();
    }
    internal static class RenderRecovery { internal static bool Busy; internal static void Refresh(string root) { } }
    internal static class VideoRenderQueue { internal static bool AutoStartRequested; internal static void Pause() { } internal static void OnFinished(SpectreAPI.RenderEndStatus status, object replay) { } }
    internal static class RenderOutputPolicy { internal static bool UseTimelineRange(bool source, double duration, double start, double end) => false; }
    internal sealed class RenderControlResult { internal string JobId, State, Output, Error; internal double Progress; internal static RenderControlResult Failure(string error) => new() { Error = error }; }
    internal static class RenderControl {
        internal static bool Installed;
        internal static void Install() { Installed = true; RenderRepairFixture_RenderLifecycle.InstalledAtControlInstall = VideoRender.Installed; }
        internal static void Uninstall() { Installed = false; }
    }
    internal static class HdrProbe { internal static void TryStart() { } internal static void Stop() { } }
}
namespace SpectreReplay.Features.EffectRemover {
    internal static partial class EffectRemover {
        internal static bool ModDisabled;
        private static void RestoreOriginalLevelData() { if (RenderRepairFixture_RenderLifecycle.RejectDisable) throw new InvalidOperationException("controlled save-guard handoff failure"); }
        private static bool HasProtectedEditorData() => false;
        internal static void ResumeAfterEnable() { }
        internal static void RestoreEditorSaveButtons() { }
    }
    internal static class DisabledEffectSaveGuard {
        internal static int InstallCalls;
        internal static void Install() {
            InstallCalls++;
            if (RenderRepairFixture_RenderLifecycle.FailEmergencyGuard)
                throw new InvalidOperationException("controlled emergency guard installation failure");
        }
    }
}
namespace SpectreReplay.Features.Cloud {
    internal static class CloudReplay { internal static void CancelStartupRestore() { } internal static void PrepareForExit() { } internal static void RestoreOnStartup() { } }
    internal static class SteamCloud { internal static void ResetProbe() { } }
}
namespace SpectreReplay.Ui {
    internal static class Loc { internal static string T(string key) => key; }
    internal static class OnGui { internal static int PatchFailures; internal static void FlushConfig() => RenderRepairFixture_RenderLifecycle.FlushHook?.Invoke(); }
    internal static class ModernSettingsWindow {
        internal static void Ensure() { if (RenderRepairFixture_RenderLifecycle.FailWindow) throw new InvalidOperationException("controlled enable failure after control install"); }
        internal static void Destroy() { }
    }
}
namespace SpectreReplay.Pages { internal static class Pages { internal static void InvalidateTimingAnalysisCache() { } internal static void CancelCloudDownload() { } } }
namespace SpectreReplay.Ui.Timeline { internal static class TimelineOverlay { internal static void Ensure() { } internal static void Destroy() { } } }
namespace SpectreReplay.PatchShared {
    internal static class GameVersion { internal const int Release = 150; }
    internal static class FeatureKeys { internal const string Replay = "r", ReplayManualSave = "m", ReplayCancelSave = "c", ReplayAsyncInput = "a", EffectRemover = "e", SpecialKeys = "s", AlwaysShowMaxUsedKeys = "k", CrossEraAccuracy = "x", DecorationPlaceholders = "d"; }
    internal static class SpectrePatchHub {
        internal static string LogTag;
        internal static int ApplyFailureCount;
        internal static bool SavePatchApplied, CopyPatchApplied;
        internal static int UnpatchCalls, RetainCalls, InitializeCalls;
        internal static bool FailUnpatch;
        internal static void UnpatchAll() { UnpatchCalls++; if (FailUnpatch) throw new InvalidOperationException("controlled unpatch failure"); SavePatchApplied = CopyPatchApplied = false; }
        internal static void UnpatchAllExcept(params Type[] preservedPatchClasses) { RetainCalls++; }
        internal static bool IsApplied(Type patchClass) => patchClass == typeof(SpectreReplay.Features.EffectRemover.Patch_EffectDataSafety)
            ? SavePatchApplied : patchClass == typeof(SpectreReplay.Features.EffectRemover.Patch_LevelDataCopySafety) && CopyPatchApplied;
        internal static void Initialize(object assembly) { InitializeCalls++; }
        internal static void Configure(object assembly, int release, int minimum, int maximum) { }
        internal static void SetFeatureToggle(string key, Func<bool> value) { }
        internal static void ShowApplyFailureSummary() { }
        internal static void Refresh() { }
    }
}
namespace HarmonyLib { public sealed class Harmony { public Harmony(string id) { } } }
namespace SpectreReplay.Loader {
    public interface IModLoaderHost { string Id { get; } string Path { get; } }
    public sealed class LoaderStub : IModLoaderHost { public string Id => "fixture"; public string Path => "fixture"; }
}
""";

    private static string Read(string rel)
        => SrcUtil.Source(Driver.ProjectDir, rel);
}
