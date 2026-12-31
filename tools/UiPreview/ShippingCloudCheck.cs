using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// Execute current product methods under deterministic disk/Steam/Unity boundaries; no account or GUI.
internal static class ShippingCloudCheck
{
    internal static int Run() => Run(Driver.ProjectDir);

    internal static int Run(string projectDir)
    {
        try
        {
            ClassDeclarationSyntax ReadType(string path, string name)
                => CSharpSyntaxTree.ParseText(SrcUtil.Read(projectDir, path)).GetRoot()
                    .DescendantNodes().OfType<ClassDeclarationSyntax>().Single(t => t.Identifier.ValueText == name);
            var cloud = ReadType("Features/Cloud/CloudReplay.cs", "CloudReplay");
            string[] names = { "OnReplaySaved", "OnConfigSaved", "RestoreConfigManual", "RestoreConfigIfMissing",
                "ApplyRestoredConfig", "RestoreOnStartup", "ScheduleStartupRestore", "BeginConfigRestoreWindow",
                "RestoreWhenReady", "DoRestoreOnce", "DoRestoreOnceAsync", "BytesEqual", "DownloadTo", "ConfigUploadAllowedNow",
                "CaptureStartupConfigState", "CompleteStartupConfigInitialization", "CancelStartupRestore", "TrackConfigRestore", "FinishConfigRestore",
                "StartupRestoreAllowed", "BeginUploadOne", "CompleteUploadOne", "ValidateCloudReplayBody", "UploadAllLocalRoutine", "CancelUploads",
                "BeginDownloadOne", "CompleteDownloadOne", "SidecarWavFileName", "IsPureFileName",
                "BeginDeleteOne", "CompleteDeleteOne" };
            string methods = string.Join("\n", cloud.Members.OfType<MethodDeclarationSyntax>()
                .Where(m => names.Contains(m.Identifier.ValueText)).Select(m => m.ToString()))
                + "\n" + cloud.Members.OfType<PropertyDeclarationSyntax>().Single(p => p.Identifier.ValueText == "UploadGeneration")
                + "\n" + cloud.Members.OfType<StructDeclarationSyntax>().Single(s => s.Identifier.ValueText == "UploadResult")
                + "\n" + cloud.Members.OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "DownloadOperation")
                + "\n" + cloud.Members.OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "DeleteOperation")
                + "\n" + cloud.Members.OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "UploadOperation");
            string fields = string.Join("\n", cloud.Members.OfType<FieldDeclarationSyntax>()
                .Where(f => f.Declaration.Variables.Any(v => v.Identifier.ValueText.StartsWith("_config", StringComparison.Ordinal)
                    || v.Identifier.ValueText is "_restoreGeneration" or "_startupRestoreEnabled"))
                .Select(f => f.ToString()));
            var main = ReadType("Main.cs", "Main");
            var initialize = main.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Initialize");
            var startup = initialize.Body.Statements.OfType<TryStatementSyntax>().First().Block.Statements
                .TakeWhile(s => !s.ToString().StartsWith("WavLoader.", StringComparison.Ordinal));
            var presets = ReadType("Features/EffectRemover/EffectPresets.cs", "EffectPresets");
            string presetMethods = string.Join("\n", presets.Members.Where(m => m is PropertyDeclarationSyntax
                || m is FieldDeclarationSyntax || m is MethodDeclarationSyntax method
                && new[] { "Save", "PullFromCloud", "SanitizeName", "IsSafeFileName" }.Contains(method.Identifier.ValueText)));
            var steam = ReadType("Features/Cloud/SteamCloud.cs", "SteamCloud");
            string download = steam.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Download").ToString();
            string atomic = ReadType("State/AtomicFile.cs", "AtomicFile").ToString();
            string helperPath = Path.Combine(projectDir, "Features/EffectRemover/PresetFile.cs");
            string helper = File.Exists(helperPath) ? ReadType("Features/EffectRemover/PresetFile.cs", "PresetFile").ToString() : "";
            var wait = cloud.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "RestoreWhenReady");
            string proxies = (methods.Contains("CaptureStartupConfigState(", StringComparison.Ordinal) ? "internal static void CaptureProxy(string path) => CaptureStartupConfigState(path);" : "internal static void CaptureProxy(string path) {}")
                + (methods.Contains("CompleteStartupConfigInitialization(", StringComparison.Ordinal) ? "internal static void CompleteProxy() => CompleteStartupConfigInitialization();" : "internal static void CompleteProxy() {}");
            proxies += methods.Contains("CancelStartupRestore(", StringComparison.Ordinal) ? "internal static void CancelProxy() => CancelStartupRestore();" : "internal static void CancelProxy() {}";
            bool teardownHook = main.Members.OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == "Teardown")
                .DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Any(call => call.Expression.ToString().EndsWith("CloudReplay.CancelStartupRestore", StringComparison.Ordinal));
            string source = Fixture.Replace("__TEARDOWN_HOOK__", teardownHook ? "true" : "false").Replace("__PROXIES__", proxies).Replace("__FIELDS__", fields).Replace("__METHODS__", methods)
                .Replace("__STARTUP__", string.Join("\n", startup)).Replace("__PRESETS__", presetMethods)
                .Replace("__DOWNLOAD__", download).Replace("__ATOMIC__", atomic).Replace("__HELPER__", helper)
                .Replace("__WAIT_CALL__", wait.ParameterList.Parameters.Count == 0 ? "RestoreWhenReady()" : "RestoreWhenReady(_restoreGeneration)");
            string trusted = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
            var references = trusted.Split(Path.PathSeparator)
                .Where(p => !string.Equals(p, typeof(ShippingCloudCheck).Assembly.Location, StringComparison.OrdinalIgnoreCase))
                .Append(typeof(Newtonsoft.Json.Linq.JObject).Assembly.Location).Distinct()
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("ShippingCloudFixture_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(source) }, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var image = new MemoryStream();
            var emitted = compilation.Emit(image);
            if (!emitted.Success) throw new InvalidOperationException(string.Join("; ", emitted.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error).Take(12)));
            string[] lines = (string[])Assembly.Load(image.ToArray()).GetType("SpectreReplay.CloudReplay")
                .GetMethod("Run", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
            foreach (string line in lines) Console.WriteLine("  " + line);
            int fail = lines.Count(l => l.StartsWith("✗", StringComparison.Ordinal));
            string playbackText = SrcUtil.Read(projectDir, "Ui/LocData.cs");
            bool retainsSidecarCopy = playbackText.Contains("键盘音文件会保留", StringComparison.Ordinal);
            Console.WriteLine("  " + (retainsSidecarCopy ? "✓" : "✗") + " D01 云端删除提示说明旁挂WAV会保留");
            if (!retainsSidecarCopy) fail++;
            string playbackPage = SrcUtil.Read(projectDir, "Pages/PlaybackPage.cs");
            var playbackRoot = CSharpSyntaxTree.ParseText(playbackPage).GetRoot();
            var uploadRoutine = playbackRoot.DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == "UploadReplayRoutine");
            bool waitsForAsyncWav = uploadRoutine.ToString().Contains("while (!CloudReplay.CompleteUploadOne(operation, out error, out alreadyCloud))", StringComparison.Ordinal)
                && uploadRoutine.ToString().Contains("error, \"still_running\"", StringComparison.Ordinal);
            Console.WriteLine("  " + (waitsForAsyncWav ? "✓" : "✗") + " F52 单份上传等待WAV快照和哈希校验");
            if (!waitsForAsyncWav) fail++;
            Console.WriteLine("  ShippingCloudCheck: assertions=" + lines.Length + " failures=" + fail);
            return fail + RunDownloadCancellation(projectDir);
        }
        catch (Exception ex)
        {
            Console.WriteLine("  ✗ ShippingCloudCheck fixture failed: " + (ex.InnerException ?? ex).Message);
            return 1;
        }
    }

    internal static int RunDownloadCancellation(string projectDir)
        => RenderRepairCheck.RunFixture("CloudDownloadCancellation", DownloadCancellationSources(projectDir));

    private static string[] DownloadCancellationSources(string projectDir)
    {
        ClassDeclarationSyntax ReadType(string path, string name)
            => CSharpSyntaxTree.ParseText(SrcUtil.Read(projectDir, path)).GetRoot()
                .DescendantNodes().OfType<ClassDeclarationSyntax>().Single(type => type.Identifier.ValueText == name);
        var cloud = ReadType("Features/Cloud/CloudReplay.cs", "CloudReplay");
        var replayRead = ReadType("Features/Replay/Runtime/ReplayReadOperation.cs", "ReplayReadOperation");
        var pages = ReadType("Pages/PlaybackPage.cs", "Pages");
        var syncRow = pages.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "OnGui.Row"
                && call.ArgumentList.Arguments[0].Expression.ToString() == "\"playback.cloud.sync\"");
        var teardown = ReadType("Main.cs", "Main").Members.OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Teardown").Body.Statements;
        int first = Enumerable.Range(0, teardown.Count).Single(index => teardown[index].ToString().Contains("HdrProbe.Stop()", StringComparison.Ordinal));
        int last = Enumerable.Range(first, teardown.Count - first).Single(index => teardown[index].ToString().Contains("MainThread.Uninstall()", StringComparison.Ordinal));
        string[] cloudMethods = { "BeginDownloadOne", "CompleteDownloadOne", "BytesEqual", "SidecarWavFileName", "IsPureFileName",
            "BeginUploadOne", "CompleteUploadOne", "ValidateCloudReplayBody", "UploadAllLocalRoutine", "CancelUploads",
            "BeginRead", "BeginDeleteOne", "CompleteDeleteOne" };
        string[] pageMethods = { "StartFileOperation", "RunFileOperation", "FinishFileOperation", "CancelCloudDownload",
            "DownloadCloudReplay", "DownloadCloudReplayRoutine", "UploadReplayFile", "UploadReplayRoutine",
            "LoadReplayFromCloud", "LoadReplayCloudRoutine", "LoadReplayFile", "LoadReplayFileRoutine",
            "DeleteCloudReplay", "DeleteCloudReplayRoutine" };
        string source = DownloadCancellationFixture
            .Replace("__SYNC_TOGGLE__", syncRow.ArgumentList.Arguments[2].Expression.ToString())
            .Replace("__DOWNLOAD_OPERATION__", string.Join("\n", cloud.Members.Where(member =>
                member is ClassDeclarationSyntax type && type.Identifier.ValueText is "DownloadOperation" or "UploadOperation" or "DeleteOperation"
                || member is StructDeclarationSyntax result && result.Identifier.ValueText == "UploadResult"
                || member is PropertyDeclarationSyntax property && property.Identifier.ValueText == "UploadGeneration")))
            .Replace("__DOWNLOAD_METHODS__", string.Join("\n", cloud.Members.OfType<MethodDeclarationSyntax>()
                .Where(method => cloudMethods.Contains(method.Identifier.ValueText))
                .Select(method => new DownloadTaskBoundary().Visit(method).ToFullString())))
            .Replace("__FILE_SNAPSHOT__", replayRead.Members.OfType<ClassDeclarationSyntax>()
                .Single(type => type.Identifier.ValueText == "FileSnapshot").ToFullString())
            .Replace("__READ_SNAPSHOT__", string.Join("\n", replayRead.Members.OfType<MethodDeclarationSyntax>()
                .Where(method => method.Identifier.ValueText == "ReadSnapshot")
                .Select(method => new DownloadTaskBoundary().Visit(method).ToFullString())))
            .Replace("__UI_METHODS__", string.Join("\n", pages.Members.OfType<MethodDeclarationSyntax>()
                .Where(method => pageMethods.Contains(method.Identifier.ValueText))
                .Select(method => method.ToFullString())))
            .Replace("__UI_OWNER__", string.Join("\n", pages.Members.OfType<FieldDeclarationSyntax>()
                .Where(field => field.Declaration.Variables.Any(v => v.Identifier.ValueText is "_activeDownload" or "_activeFileOperation"))))
            .Replace("__TEARDOWN__", string.Join("\n", teardown.Skip(first).Take(last - first + 1).Select(statement => statement.ToFullString())));
        return new[]
        {
            SrcUtil.Read(projectDir, "Features/Replay/Codec/BoundedFile.cs"),
            SrcUtil.Read(projectDir, "State/AtomicFile.cs"), source
        };
    }

    private sealed class DownloadTaskBoundary : CSharpSyntaxRewriter
    {
        public override SyntaxNode VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
            => node.ToString() switch
            {
                "System.Threading.Tasks.Task.Run" => SyntaxFactory.ParseExpression("ControlledDownloadTasks.Run").WithTriviaFrom(node),
                "Task.Run" => SyntaxFactory.ParseExpression("ControlledDownloadTasks.Read").WithTriviaFrom(node),
                _ => base.VisitMemberAccessExpression(node)
            };
    }

    private const string DownloadCancellationFixture = """
using System;
using System.IO;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SpectreReplay;
using SpectreReplay.Features.Replay;
using SpectreReplay.Features.Cloud;
using SpectreReplay.Ui;
using Playback = SpectreReplay.Pages.Pages;
using UnityEngine;
using static SpectreReplay.Settings;
namespace UnityEngine
{
    internal static class Debug
    {
        internal static void Log(object message) { }
        internal static void LogWarning(object message) { }
        internal static void LogError(object message) { }
    }
}
namespace SpectreReplay
{
    internal static class Settings { internal static string SavePath; internal static bool CloudSyncOn = true; }
    internal static class AudioRecorder
    {
        internal static bool IsAudioDataHashMatch(byte[] bytes, string hash) => bytes != null && bytes.Length > 0;
    }
    internal static class ControlledDownloadTasks
    {
        private static readonly Queue<Action> Pending = new();
        internal static bool DeferRead;
        internal static Task<ReplayReadOperation.FileSnapshot> PendingSnapshot;
        internal static Task<ReplayReadOperation.FileSnapshot> Read(Func<ReplayReadOperation.FileSnapshot> read)
        {
            if (!DeferRead) return Task.Run(read);
            return PendingSnapshot = Run(read);
        }
        internal static Task<T> Run<T>(Func<T> action)
        {
            var completion = new TaskCompletionSource<T>();
            Pending.Enqueue(() =>
            {
                try { completion.SetResult(action()); }
                catch (Exception error) { completion.SetException(error); }
            });
            return completion.Task;
        }
        internal static void Complete() { while (Pending.Count > 0) Pending.Dequeue()(); }
    }
    internal static class MainThread
    {
        internal static int StartMode;
        internal static int StartCalls;
        internal static Action OnUninstall;
        internal static CloudReplay.DownloadOperation StartedOperation;
        internal static IEnumerator Routine;
        internal static object StartCoroutine(IEnumerator routine)
        {
            StartCalls++;
            StartedOperation = Pages.Pages.ActiveDownload;
            if (StartMode == 2) throw new InvalidOperationException("controlled start failure");
            Routine = routine;
            return StartMode == 1 ? null : new object();
        }
        internal static void Uninstall() => OnUninstall?.Invoke();
    }
    internal static class MainSubject
    {
        internal static void Teardown()
        {
            __TEARDOWN__
        }
        private static void CleanupError(Exception error) => throw new InvalidOperationException("teardown failed", error);
    }
}
namespace SpectreReplay.Features.VideoRender { internal static class HdrProbe { internal static void Stop() { } } }
namespace SpectreReplay.Ui
{
    internal static class Status
    {
        internal static int Warnings;
        internal static string LastWarning;
        internal static string LastMessage;
        internal static void Warn(string key, string detail) { Warnings++; LastWarning = detail; }
        internal static void Say(string key, string detail) { LastMessage = key; }
    }
}
namespace SpectreReplay.Features.Replay
{
    internal sealed class ReplayData
    {
        internal string KeybdSoundFileName, KeybdSoundHash;
        internal AudioData KeybdAudio;
        internal int RecordingGeneration { get; private set; }
        internal void Reset() => RecordingGeneration++;
    }
    internal struct AudioData { internal bool HasData; }
    internal static class ReplayManager { internal static readonly string[] ReadableExtensions = { ".sprp", ".psprp" }; }
    internal sealed class ReplayReadOperation
    {
        internal ReplayData Data;
        internal byte[] Raw;
        __FILE_SNAPSHOT__
        __READ_SNAPSHOT__
        internal static TaskCompletionSource<ReplayReadOperation> Pending;
        internal static ReplayData Metadata;
        internal static Task<ReplayReadOperation> Start(string path) => Start(File.ReadAllBytes(path), path);
        internal static Task<ReplayReadOperation> Start(byte[] bytes, string name)
            => Pending?.Task ?? Task.FromResult(new ReplayReadOperation { Data = Metadata ?? new ReplayData(), Raw = bytes });
    }
}
namespace SpectreReplay.Features.Cloud
{
    internal static class SteamCloud
    {
        internal static bool Ready = true;
        internal static byte[] DownloadBytes = new byte[] { 1, 2, 3 };
        internal static int Downloads;
        internal static int Uploads, Deletes;
        internal const int MaxFileBytes = 1024;
        internal struct Entry { internal int Size; }
        internal static readonly Dictionary<string, byte[]> Remote = new();
        internal static bool FailQuery;
        internal static bool Exists(string name, bool throwOnError = false)
        {
            if (FailQuery && throwOnError) throw new IOException("query failed");
            return !FailQuery && Remote.ContainsKey(name);
        }
        internal static bool Upload(string name, byte[] bytes, out string error)
        {
            Uploads++;
            Remote[name] = bytes;
            error = null;
            return true;
        }
        internal static bool Delete(string name, out string error) { Deletes++; error = null; return true; }
        internal static bool TryGetEntry(string name, out Entry entry, out string error)
        { entry = new Entry { Size = DownloadBytes.Length }; error = null; return true; }
        internal static bool Download(string name, out byte[] body, out string error)
        {
            Downloads++;
            body = Remote.TryGetValue(name, out var stored) ? stored : DownloadBytes;
            error = null;
            return true;
        }
    }
    internal static class CloudReplay
    {
        private const int MaxWavBytes = 48 * 1024 * 1024;
        internal static int Invalidations;
        private static string RemoteNameOf(string name) => name;
        private static void InvalidateStats() => Invalidations++;
        private static void LogQuotaHint() { }
        __DOWNLOAD_OPERATION__
        __DOWNLOAD_METHODS__
    }
}
namespace SpectreReplay.Pages
{
    internal static class Pages
    {
        __UI_OWNER__
        private static string _pendingDelete, _pendingCloudDelete;
        private static ReplayData data = new();
        internal static int Loads;
        internal static CloudReplay.DownloadOperation ActiveDownload => _activeDownload;
        internal static bool Loading => _activeFileOperation != null;
        internal static void StartUpload(string path) => UploadReplayFile(path);
        internal static void StartDelete(string name) => DeleteCloudReplay(name);
        internal static void LoadCloud(string name) => LoadReplayFromCloud(name);
        internal static void LoadLocal(string path) => LoadReplayFile(path);
        internal static void BeginNewRecording() => data.Reset();
        internal static readonly Action<bool> ToggleSync = __SYNC_TOGGLE__;
        private static void Commit() { }
        private static void CompleteReplayCloudLoad(string name, ReplayReadOperation result) => Loads++;
        private static void CompleteReplayFileLoad(string name, ReplayReadOperation result, ReplayData previous) => Loads++;
        internal static int Invalidations;
        internal static void InvalidateReplayList() => Invalidations++;
        private static string CloudErrorText(string error) => error;
        internal static void StartDownload(string name) => DownloadCloudReplay(name);
        internal static IEnumerator WaitForDownload(CloudReplay.DownloadOperation operation)
        {
            _activeDownload = operation;
            _activeFileOperation = DownloadCloudReplayRoutine("waiting.sprp", operation, false);
            return RunFileOperation(_activeFileOperation);
        }
        internal static void ResetForNextCase()
        {
            _activeDownload?.Dispose();
            _activeDownload = null;
            _activeFileOperation = null;
            MainThread.Routine = null;
            MainThread.OnUninstall = null;
            MainThread.StartMode = 0;
            ReplayReadOperation.Pending = null;
            ReplayReadOperation.Metadata = null;
            SteamCloud.Remote.Clear();
            SteamCloud.FailQuery = false;
            Settings.CloudSyncOn = true;
            Status.LastMessage = Status.LastWarning = null;
            ControlledDownloadTasks.DeferRead = false;
            ControlledDownloadTasks.Complete();
            ControlledDownloadTasks.PendingSnapshot?.Result.Dispose();
            ControlledDownloadTasks.PendingSnapshot = null;
        }
        __UI_METHODS__
    }
}
public static class RenderRepairFixture_CloudDownloadCancellation
{
    private static readonly List<ReplayReadOperation.FileSnapshot> Snapshots = new();
    private static ReplayReadOperation.FileSnapshot Snapshot(string path)
    {
        var snapshot = ReplayReadOperation.ReadSnapshot(path).GetAwaiter().GetResult();
        if (snapshot.Source == null || snapshot.Error != null) throw new IOException("snapshot failed " + snapshot.Error);
        Snapshots.Add(snapshot);
        return snapshot;
    }
    private static bool Exclusive(string path)
    {
        try
        {
            using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }
    }
    private static bool Released(string path) => SpinWait.SpinUntil(() => Exclusive(path), 2000);
    private static string NewFile(string root, string name)
    {
        string path = Path.Combine(root, name);
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        return path;
    }
    private static void Check(List<string> results, bool ok, string label)
        => results.Add((ok ? "✓ " : "✗ ") + label);

    private static void CheckUploadCancellation(List<string> results, string root)
    {
        Settings.SavePath = Directory.CreateDirectory(Path.Combine(root, "upload")).FullName;
        string body = NewFile(Settings.SavePath, "one.psprp");
        string wav = NewFile(Settings.SavePath, "one.wav");
        bool released = true, stopped = true;
        foreach (bool batch in new[] { false, true })
        foreach (bool destroyHost in new[] { false, true })
        {
            Playback.ResetForNextCase();
            ReplayReadOperation.Metadata = new ReplayData { KeybdSoundFileName = "one.wav" };
            ControlledDownloadTasks.DeferRead = true;
            int uploads = SteamCloud.Uploads;
            bool reported = false;
            IEnumerator routine;
            if (batch) routine = CloudReplay.UploadAllLocalRoutine(_ => reported = true);
            else
            {
                Playback.StartUpload(body);
                routine = MainThread.Routine;
            }
            bool pending = routine.MoveNext() && ControlledDownloadTasks.PendingSnapshot is { IsCompleted: false };
            if (destroyHost) MainSubject.Teardown(); // No iterator disposal by Unity.
            else ((IDisposable)routine).Dispose();
            ControlledDownloadTasks.Complete();
            var snapshot = ControlledDownloadTasks.PendingSnapshot?.Result;
            released &= pending && snapshot?.Raw?.Length == 3 && Released(wav) && snapshot.Source.SafeFileHandle.IsClosed;
            bool resumed = routine.MoveNext();
            stopped &= !resumed && !Playback.Loading && !reported && SteamCloud.Uploads == uploads;
            ((IDisposable)routine).Dispose();
        }
        Check(results, released, "CLOUD-CANCEL-UPLOAD single and batch upload workers close late WAV handles without any further polling");
        Check(results, stopped, "CLOUD-CANCEL-BATCH disposed or unloaded uploads cannot publish files or report completion on resume");
    }

    private static void CheckFileOwners(List<string> results, string root)
    {
        Settings.SavePath = Directory.CreateDirectory(Path.Combine(root, "restart")).FullName;
        string path = NewFile(Settings.SavePath, "old.psprp");
        bool restarted = true, isolated = true;
        foreach (Action start in new Action[] { () => Playback.LoadLocal(path), () => Playback.LoadCloud("old.psprp"),
            () => Playback.StartDelete("old.psprp"), () => Playback.StartUpload(path), () => Playback.StartDownload("old.psprp") })
        {
            Playback.ResetForNextCase();
            var validation = ReplayReadOperation.Pending = new TaskCompletionSource<ReplayReadOperation>();
            start();
            var old = MainThread.Routine;
            bool pending = old.MoveNext() && Playback.Loading;
            bool idleBeforeDestroy = false;
            MainThread.OnUninstall = () => idleBeforeDestroy = !Playback.Loading;
            MainSubject.Teardown();
            ReplayReadOperation.Pending = new TaskCompletionSource<ReplayReadOperation>();
            MainThread.Routine = null;
            Playback.StartDownload("next.psprp");
            var next = MainThread.Routine;
            var owner = Playback.ActiveDownload;
            restarted &= pending && idleBeforeDestroy && next != null && next.MoveNext() && owner != null;
            int loads = Playback.Loads, uploads = SteamCloud.Uploads, deletes = SteamCloud.Deletes;
            validation.SetResult(new ReplayReadOperation { Data = new ReplayData(), Raw = SteamCloud.DownloadBytes });
            bool resumed = old.MoveNext();
            ((IDisposable)old).Dispose();
            isolated &= !resumed && Playback.Loading && ReferenceEquals(Playback.ActiveDownload, owner)
                && owner?.IsDisposed == false && Playback.Loads == loads && SteamCloud.Uploads == uploads && SteamCloud.Deletes == deletes;
            (next as IDisposable)?.Dispose();
        }
        Check(results, restarted, "CLOUD-CANCEL-RESTART teardown releases each of the five busy owners before host destruction and allows a fresh download");
        Check(results, isolated, "CLOUD-CANCEL-STALE a late iterator cannot commit the old operation or clear the new owner");
    }

    private static void CheckLoadGeneration(List<string> results, string root)
    {
        string path = NewFile(root, "pending.psprp");
        foreach (bool cloud in new[] { false, true })
        {
            Playback.ResetForNextCase();
            void Start()
            {
                if (cloud) Playback.LoadCloud(Path.GetFileName(path));
                else Playback.LoadLocal(path);
            }
            int before = Playback.Loads;
            var validation = ReplayReadOperation.Pending = new TaskCompletionSource<ReplayReadOperation>();
            Start();
            bool pending = MainThread.Routine.MoveNext() && Playback.Loading;
            Playback.BeginNewRecording(); // 同一实例已被 Start_Rewind 重置，引用仍然相同。
            validation.SetResult(new ReplayReadOperation { Data = new ReplayData() });
            bool staleIgnored = !MainThread.Routine.MoveNext() && !Playback.Loading && Playback.Loads == before;
            Start();
            bool freshLoaded = !MainThread.Routine.MoveNext() && !Playback.Loading && Playback.Loads == before + 1;
            Check(results, pending && staleIgnored && freshLoaded,
                $"CLOUD-LOAD-{(cloud ? "REMOTE" : "LOCAL")} Reset invalidates pending load, next request succeeds, loads={Playback.Loads - before}");
        }
    }

    private static void CheckUploadSwitch(List<string> results, string root)
    {
        Settings.SavePath = Directory.CreateDirectory(Path.Combine(root, "sync")).FullName;
        string path = NewFile(Settings.SavePath, "switch.psprp");
        NewFile(Settings.SavePath, "second.psprp");
        foreach (bool batch in new[] { false, true })
        {
            bool stopped = true, manual = true, restarted = true;
            foreach (string scenario in new[] { "off", "toggle", "manual" })
            {
                Playback.ResetForNextCase();
                Settings.CloudSyncOn = scenario != "manual";
                var validation = ReplayReadOperation.Pending = new TaskCompletionSource<ReplayReadOperation>();
                int uploads = SteamCloud.Uploads;
                IEnumerator routine;
                if (batch) routine = CloudReplay.UploadAllLocalRoutine(_ => { });
                else
                {
                    Playback.StartUpload(path);
                    routine = MainThread.Routine;
                }
                bool pending = routine.MoveNext();
                if (scenario == "toggle")
                {
                    Playback.ToggleSync(false);
                    Playback.ToggleSync(true);
                }
                else Settings.CloudSyncOn = false;
                validation.SetResult(new ReplayReadOperation { Data = new ReplayData(), Raw = File.ReadAllBytes(path) });
                bool finished = !routine.MoveNext() && !Playback.Loading;
                bool noWrite = pending && finished && SteamCloud.Uploads == uploads && Status.LastMessage == null;
                if (scenario == "toggle") restarted &= noWrite;
                else if (scenario == "off") stopped &= noWrite;
                else manual &= pending && finished && SteamCloud.Uploads == uploads + (batch ? 2 : 1);
            }
            Check(results, stopped && manual && restarted,
                $"CLOUD-SWITCH-{(batch ? "BATCH" : "SINGLE")} stopped={stopped}, explicit upload started off={manual}, stale after re-enable blocked={restarted}");
        }
    }

    private static void CheckLegacyWav(List<string> results, string root)
    {
        Settings.SavePath = Directory.CreateDirectory(Path.Combine(root, "legacy")).FullName;
        string body = NewFile(Settings.SavePath, "legacy.psprp");
        string wav = NewFile(Settings.SavePath, "shared.wav");
        bool safe = true, retry = true;
        foreach (bool batch in new[] { false, true })
        {
            Playback.ResetForNextCase();
            ReplayReadOperation.Metadata = new ReplayData { KeybdSoundFileName = "shared.wav" };
            ControlledDownloadTasks.DeferRead = true;
            CloudReplay.UploadResult report = default;
            void Upload()
            {
                IEnumerator routine;
                if (batch) routine = CloudReplay.UploadAllLocalRoutine(r => report = r);
                else
                {
                    Playback.StartUpload(body);
                    routine = MainThread.Routine;
                }
                for (int step = 0; routine.MoveNext(); step++)
                {
                    if (step >= 8) throw new InvalidOperationException("Legacy WAV upload stalled");
                    ControlledDownloadTasks.Complete();
                }
            }
            SteamCloud.Remote["shared.wav"] = new byte[] { 1, 2, 9 };
            int uploads = SteamCloud.Uploads;
            Upload();
            safe &= SteamCloud.Uploads == uploads && SteamCloud.Remote.Count == 1 && SteamCloud.Remote["shared.wav"][2] == 9
                && (batch ? report.Failed == 1 && report.Uploaded == 0 : Status.LastWarning != null && Status.LastMessage == null);
            SteamCloud.Remote["shared.wav"] = File.ReadAllBytes(wav);
            Upload();
            retry &= SteamCloud.Uploads == uploads + 1 && SteamCloud.Remote.ContainsKey("legacy.psprp")
                && (batch ? report.Uploaded == 1 && report.Failed == 0 : Status.LastMessage == "playback.cloud.uploaded.one");
        }
        Check(results, safe && retry, $"CLOUD-LEGACY-WAV same-name WAV conflict refused={safe}, matching retry={retry}");
        Playback.ResetForNextCase();
        SteamCloud.Remote["legacy.psprp"] = new byte[] { 8 };
        SteamCloud.FailQuery = true;
        int before = SteamCloud.Uploads;
        Playback.StartUpload(body);
        bool rejected = MainThread.Routine == null || !MainThread.Routine.MoveNext();
        Check(results, rejected && !Playback.Loading && SteamCloud.Uploads == before && Status.LastWarning != null
            && SteamCloud.Remote["legacy.psprp"].SequenceEqual(new byte[] { 8 }),
            $"CLOUD-QUERY-FAILED existing replay survives failed lookup, writes={SteamCloud.Uploads - before}");
    }

    private static void CheckReplacedDownload(List<string> results, string root)
    {
        Settings.SavePath = Directory.CreateDirectory(Path.Combine(root, "replacement")).FullName;
        string path = Path.Combine(Settings.SavePath, "replaced.psprp");
        bool feedback = true;
        foreach (bool existing in new[] { false, true })
        {
            Playback.ResetForNextCase();
            if (existing) File.WriteAllBytes(path, SteamCloud.DownloadBytes);
            ReplayReadOperation.Metadata = new ReplayData { KeybdSoundFileName = "obsolete.wav" };
            ControlledDownloadTasks.DeferRead = true;
            Status.LastMessage = Status.LastWarning = null;
            int before = SteamCloud.Downloads;
            Playback.StartDownload("replaced.psprp");
            var routine = MainThread.Routine;
            bool pending = routine.MoveNext() && Playback.ActiveDownload?.BodyWritten == !existing
                && File.ReadAllBytes(path).SequenceEqual(SteamCloud.DownloadBytes);
            File.WriteAllBytes(path, new byte[] { 9 });
            ControlledDownloadTasks.Complete();
            bool finished = !routine.MoveNext();
            feedback &= pending && finished && !Playback.Loading && Exclusive(path)
                && File.ReadAllBytes(path).SequenceEqual(new byte[] { 9 }) && SteamCloud.Downloads == before + (existing ? 0 : 1)
                && !File.Exists(Path.Combine(Settings.SavePath, "obsolete.wav"))
                && (existing ? Status.LastMessage == "playback.cloud.download.exists" && Status.LastWarning == null
                    : Status.LastMessage == null && Status.LastWarning == "changed");
        }
        Check(results, feedback, "CLOUD-CANCEL-CHANGED replaced publication warns, pre-existing changes retain local priority, neither fetches stale WAV");
    }

    public static string[] Run()
    {
        var results = new List<string>();
        string root = Path.Combine(Path.GetTempPath(), "SpectreReplay-CloudCancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Settings.SavePath = root;
        try
        {
            string replayPath = NewFile(root, "owned.sprp"), wavPath = NewFile(root, "owned.wav");
            var replaySnapshot = Snapshot(replayPath);
            var wavSnapshot = Snapshot(wavPath);
            var owned = new CloudReplay.DownloadOperation { Snapshot = replaySnapshot, LocalWavSnapshot = wavSnapshot };
            bool locked = !Exclusive(replayPath) && !Exclusive(wavPath);
            owned.Dispose();
            owned.Dispose();
            string canceledPath = Path.Combine(root, "canceled.sprp");
            owned.LocalPath = canceledPath;
            owned.Body = new byte[] { 1, 2, 3 };
            bool canceled = !CloudReplay.CompleteDownloadOne(owned, out string cancelError, out _) && cancelError == "canceled";
            owned.LocalSnapshot?.GetAwaiter().GetResult()?.Dispose(); // Release a handle even if the cancellation gate regresses.
            bool canceledWithoutPublication = canceled && !File.Exists(canceledPath)
                && CloudReplay.Invalidations == 0 && SpectreReplay.Pages.Pages.Invalidations == 0;
            var finished = new CloudReplay.DownloadOperation
            {
                LocalPath = NewFile(root, "finished.sprp"), BodyWritten = true, BodyExisted = true
            };
            bool finishedOnce = CloudReplay.CompleteDownloadOne(finished, out _, out _);
            finished.Dispose();
            finishedOnce &= finished.IsDisposed && CloudReplay.Invalidations == 1 && SpectreReplay.Pages.Pages.Invalidations == 1;
            Check(results, RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && locked && owned.IsDisposed
                && Released(replayPath) && Released(wavPath) && replaySnapshot.Source.SafeFileHandle.IsClosed
                && wavSnapshot.Source.SafeFileHandle.IsClosed && canceledWithoutPublication && finishedOnce,
                "CLOUD-CANCEL-OWNED disposal releases real replay/WAV locks, rejects canceled publication and invalidates completed bodies once");

            var replayCompletion = new TaskCompletionSource<ReplayReadOperation.FileSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            var wavCompletion = new TaskCompletionSource<ReplayReadOperation.FileSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            var late = new CloudReplay.DownloadOperation { LocalSnapshot = replayCompletion.Task, LocalWavSnapshotTask = wavCompletion.Task };
            late.Dispose();
            replayPath = NewFile(root, "late.sprp"); wavPath = NewFile(root, "late.wav");
            replaySnapshot = Snapshot(replayPath); wavSnapshot = Snapshot(wavPath);
            bool lateLocked = !Exclusive(replayPath) && !Exclusive(wavPath);
            replayCompletion.SetResult(replaySnapshot); wavCompletion.SetResult(wavSnapshot);
            string completedPath = NewFile(root, "completed.sprp");
            var completedSnapshot = Snapshot(completedPath);
            var completed = new CloudReplay.DownloadOperation { LocalSnapshot = Task.FromResult(completedSnapshot) };
            completed.Dispose();
            string hashPath = NewFile(root, "hash.sprp"), hashWavPath = NewFile(root, "hash.wav");
            var hashing = new CloudReplay.DownloadOperation
            {
                LocalPath = hashPath,
                BodyExisted = true,
                LocalSnapshot = Task.FromResult(Snapshot(hashPath)),
                LocalWavSnapshotTask = Task.FromResult(Snapshot(hashWavPath)),
                Validation = Task.FromResult(new ReplayReadOperation
                {
                    Raw = new byte[] { 1, 2, 3 },
                    Data = new ReplayData { KeybdSoundFileName = "hash.wav", KeybdSoundHash = "hash" }
                })
            };
            bool hashPending = !CloudReplay.CompleteDownloadOne(hashing, out string hashError, out _) && hashError == "still_running";
            hashing.Dispose();
            ControlledDownloadTasks.Complete();
            bool hashFinished = hashing.LocalWavHashValidation?.Status == TaskStatus.RanToCompletion && hashing.LocalWavHashValidation.Result;
            Check(results, lateLocked && Released(replayPath) && Released(wavPath) && Released(completedPath)
                && hashPending && hashFinished && Released(hashPath) && Released(hashWavPath),
                "CLOUD-CANCEL-LATE cancellation releases completed/late snapshot handles and queued hashing safely finishes after disposal");

            replayPath = NewFile(root, "ui.sprp");
            var waiting = new CloudReplay.DownloadOperation
            {
                Snapshot = Snapshot(replayPath),
                Validation = new TaskCompletionSource<ReplayReadOperation>().Task
            };
            var routine = SpectreReplay.Pages.Pages.WaitForDownload(waiting);
            bool yielded = routine.MoveNext() && SpectreReplay.Pages.Pages.Loading && !Exclusive(replayPath);
            ((IDisposable)routine).Dispose();
            bool uiCanceled = yielded && waiting.IsDisposed && SpectreReplay.Pages.Pages.ActiveDownload == null
                && !SpectreReplay.Pages.Pages.Loading && Released(replayPath);
            bool savedReady = SteamCloud.Ready;
            byte[] savedDownloadBytes = SteamCloud.DownloadBytes;
            string savedSavePath = Settings.SavePath;
            int savedStartMode = MainThread.StartMode;
            var savedStartedOperation = MainThread.StartedOperation;
            try
            {
                foreach (var failure in new[]
                {
                    (Ready: false, Name: "not-ready.sprp", SavePath: root, Bytes: savedDownloadBytes, Error: "not_available", Downloads: 0),
                    (Ready: true, Name: "../invalid.sprp", SavePath: root, Bytes: savedDownloadBytes, Error: "bad_name", Downloads: 0),
                    (Ready: true, Name: "no-directory.sprp", SavePath: "", Bytes: savedDownloadBytes, Error: "no_dir", Downloads: 0),
                    (Ready: true, Name: "empty-download.sprp", SavePath: root, Bytes: Array.Empty<byte>(), Error: "empty_file", Downloads: 1)
                })
                {
                    SteamCloud.Ready = failure.Ready;
                    SteamCloud.DownloadBytes = failure.Bytes;
                    Settings.SavePath = failure.SavePath;
                    MainThread.StartMode = 0;
                    MainThread.StartedOperation = null;
                    int starts = MainThread.StartCalls, downloads = SteamCloud.Downloads, warnings = Status.Warnings;
                    SpectreReplay.Pages.Pages.StartDownload(failure.Name);
                    uiCanceled &= SpectreReplay.Pages.Pages.ActiveDownload == null && !SpectreReplay.Pages.Pages.Loading
                        && MainThread.StartedOperation == null && MainThread.StartCalls == starts
                        && SteamCloud.Downloads == downloads + failure.Downloads
                        && Status.Warnings == warnings + 1 && Status.LastWarning == failure.Error;
                }
            }
            finally
            {
                SteamCloud.Ready = savedReady;
                SteamCloud.DownloadBytes = savedDownloadBytes;
                Settings.SavePath = savedSavePath;
                MainThread.StartMode = savedStartMode;
                MainThread.StartedOperation = savedStartedOperation;
            }
            foreach (int mode in new[] { 1, 2 })
            {
                MainThread.StartMode = mode;
                int warnings = Status.Warnings;
                SpectreReplay.Pages.Pages.StartDownload("startup.sprp");
                uiCanceled &= !SpectreReplay.Pages.Pages.Loading && SpectreReplay.Pages.Pages.ActiveDownload == null
                    && MainThread.StartedOperation?.IsDisposed == true && Status.Warnings == warnings + 1;
            }
            string oldPath = NewFile(root, "old-owner.sprp"), newPath = NewFile(root, "new-owner.sprp");
            var oldOwner = new CloudReplay.DownloadOperation
            {
                Snapshot = Snapshot(oldPath), Validation = new TaskCompletionSource<ReplayReadOperation>().Task
            };
            var oldRoutine = SpectreReplay.Pages.Pages.WaitForDownload(oldOwner);
            bool oldSuspended = oldRoutine.MoveNext();
            SpectreReplay.Pages.Pages.CancelCloudDownload();
            bool oldCanceled = oldOwner.IsDisposed && SpectreReplay.Pages.Pages.ActiveDownload == null
                && !SpectreReplay.Pages.Pages.Loading && Released(oldPath);
            var newOwner = new CloudReplay.DownloadOperation
            {
                Snapshot = Snapshot(newPath), Validation = new TaskCompletionSource<ReplayReadOperation>().Task
            };
            var newRoutine = SpectreReplay.Pages.Pages.WaitForDownload(newOwner);
            bool newSuspended = newRoutine.MoveNext();
            int busyStarts = MainThread.StartCalls, busyDownloads = SteamCloud.Downloads, busyWarnings = Status.Warnings;
            var busyStartedOperation = MainThread.StartedOperation;
            SpectreReplay.Pages.Pages.StartDownload("busy-click.sprp");
            bool busyClickRetainedOwner = ReferenceEquals(SpectreReplay.Pages.Pages.ActiveDownload, newOwner)
                && SpectreReplay.Pages.Pages.Loading && !newOwner.IsDisposed && !Exclusive(newPath)
                && MainThread.StartCalls == busyStarts && SteamCloud.Downloads == busyDownloads
                && Status.Warnings == busyWarnings && ReferenceEquals(MainThread.StartedOperation, busyStartedOperation);
            bool oldExited = !oldRoutine.MoveNext(); // Its validation is still pending when the canceled coroutine resumes.
            ((IDisposable)oldRoutine).Dispose();
            bool newerRetained = ReferenceEquals(SpectreReplay.Pages.Pages.ActiveDownload, newOwner)
                && SpectreReplay.Pages.Pages.Loading && !newOwner.IsDisposed && !Exclusive(newPath);
            ((IDisposable)newRoutine).Dispose();
            uiCanceled &= oldSuspended && oldCanceled && newSuspended && busyClickRetainedOwner && oldExited && newerRetained
                && newOwner.IsDisposed && SpectreReplay.Pages.Pages.ActiveDownload == null
                && !SpectreReplay.Pages.Pages.Loading && Released(newPath);
            Check(results, uiCanceled, "CLOUD-CANCEL-UI actual cleanup resets busy state, startup failures dispose ownership and an old canceled coroutine preserves its newer owner");

            replayPath = NewFile(root, "unload.sprp");
            var unloadCompletion = new TaskCompletionSource<ReplayReadOperation.FileSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            var unloading = new CloudReplay.DownloadOperation
            {
                Snapshot = Snapshot(replayPath), LocalWavSnapshotTask = unloadCompletion.Task, BodyWritten = true,
                Validation = new TaskCompletionSource<ReplayReadOperation>().Task
            };
            var unloadRoutine = SpectreReplay.Pages.Pages.WaitForDownload(unloading);
            bool unloadSuspended = unloadRoutine.MoveNext() && SpectreReplay.Pages.Pages.Loading && !Exclusive(replayPath);
            int cacheBefore = CloudReplay.Invalidations, listBefore = SpectreReplay.Pages.Pages.Invalidations;
            bool releasedBeforePumpRemoval = false;
            MainThread.OnUninstall = () => releasedBeforePumpRemoval = unloading.IsDisposed
                && SpectreReplay.Pages.Pages.ActiveDownload == null && !SpectreReplay.Pages.Pages.Loading && Exclusive(replayPath);
            MainSubject.Teardown();
            wavPath = NewFile(root, "unload-late.wav");
            wavSnapshot = Snapshot(wavPath);
            unloadCompletion.SetResult(wavSnapshot);
            unloading.Dispose();
            ((IDisposable)unloadRoutine).Dispose();
            Check(results, unloadSuspended && releasedBeforePumpRemoval && SpectreReplay.Pages.Pages.ActiveDownload == null
                && !SpectreReplay.Pages.Pages.Loading && Released(wavPath)
                && CloudReplay.Invalidations == cacheBefore + 1 && SpectreReplay.Pages.Pages.Invalidations == listBefore + 1,
                "CLOUD-CANCEL-UNLOAD actual teardown clears owner/busy before pump removal, releases late handles and invalidates a written body once");
            CheckUploadCancellation(results, root);
            CheckFileOwners(results, root);
            CheckReplacedDownload(results, root);
            CheckLoadGeneration(results, root);
            CheckUploadSwitch(results, root);
            CheckLegacyWav(results, root);
            return results.ToArray();
        }
        finally
        {
            Playback.ResetForNextCase();
            foreach (var snapshot in Snapshots) snapshot.Source?.Dispose();
            Directory.Delete(root, true);
        }
    }
}
""";

    private const string Fixture = """
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Collections;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Threading.Tasks;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;
using File = SpectreReplay.FakeFile;
using FileInfo = SpectreReplay.FakeFileInfo;
using Directory = SpectreReplay.FakeDirectory;
using SteamCloud = SpectreReplay.SteamCloud;
using SpectreReplay.Features.EffectRemover;
namespace SpectreReplay {
__ATOMIC__
__HELPER__
interface ILegacyDataHost { void MigrateLegacyDataDirectory(); }
static class Main {
    internal class Entry { internal string Path = "mod"; internal void LogWarning(string text) { } }
    internal static Entry Loader = new Entry();
    internal static void LoadInitial(Entry loader) { Loader = loader; __STARTUP__ }
}
static class Settings {
    internal static bool CloudSyncOn = true, CloudRestoreOnLoad = true, ReplayOn, GetDataFromAsyncInput;
    internal static bool EffectRemoverOn = true;
    internal static string SavePath = "replays";
    internal static void check(string path) {
        if (ConfigManager.NormalizeOnCheck) {
            File.WriteAllBytes(ConfigManager.configPath, Encoding.UTF8.GetBytes("{\"Sets\":{\"ReplayOn\":false}}"));
            CloudReplay.OnConfigSaved(ConfigManager.configPath);
            ConfigManager.NormalizeOnCheck = false;
        }
    }
    internal static bool EffectRemoverFilters;
    internal static bool EffectRemoverAdvancedFilters;
    internal static bool EffectRemoverParticles;
    internal static bool EffectRemoverDecorations;
    internal static bool EffectRemoverBackgrounds;
    internal static bool EffectRemoverCameras;
    internal static bool EffectRemoverSetCameraZoom;
    internal static bool EffectRemoverPlanetOrbit;
    internal static bool EffectRemoverPlanetScale;
    internal static bool EffectRemoverPlanetRadius;
    internal static bool EffectRemoverRepeatEvents;
    internal static bool EffectRemoverFrameRate;
    internal static bool EffectRemoverHitSounds;
    internal static bool EffectRemoverCheckpoints;
    internal static bool EffectRemoverInputEvents;
    internal static bool EffectRemoverHoldSounds;
    internal static bool EffectRemoverTrackAnimations;
    internal static bool EffectRemoverTrackPositions;
    internal static bool EffectRemoverTrackMoves;
    internal static bool EffectRemoverTrackColors;
    internal static bool EffectRemoverHideIcons;
    internal static bool EffectRemoverRemoveAllDecorations;
    internal static bool EffectRemoverResetTrackOpacity;
    internal static bool EffectRemoverResetTrackAnimation;
    internal static bool EffectRemoverResetTrackColor;
    internal static float EffectRemoverCameraZoomScale;
}
static class ConfigManager {
    internal static string configPath = "mod/Configs.json";
    internal static bool NormalizeOnCheck, LoadFails;
    internal static void LoadConfigs(string path) { configPath = path; if (LoadFails) throw new IOException("load failed"); if (File.Exists(path)) { Settings.EffectRemoverOn = false; if (File.ReadAllText(path).Contains("\"CloudRestoreOnLoad\":false", StringComparison.Ordinal)) Settings.CloudRestoreOnLoad = false; } }
    internal static bool TryLoadConfigs(string path, out string error) { error = LoadFails ? "load_failed" : null; if (LoadFails) return false; LoadConfigs(path); return true; }
    internal static bool ValidateConfigData(byte[] data, out string error) {
        try { var j = JObject.Parse(Encoding.UTF8.GetString(data)); if (j["Sets"] is not JObject) throw new Exception(); error = null; return true; }
        catch { error = "invalid_config"; return false; }
    }
}
static class MainThread {
    internal static bool IsMainThread = true;
    internal static IEnumerator Last;
    internal static int StartCount;
    internal static object StartCoroutine(IEnumerator routine) { Last = routine; StartCount++; return new object(); }
    internal static void Run(Action action) => action();
}
static class SpectreState {
    internal static class PlayActions { internal static void StopPlaying() {} internal static void StopRecording() {} }
    internal static void SetGetKeyAsyncEnabled(bool enabled) {}
}
static class FakeDirectory {
    internal static bool FailEnumeration;
    internal static bool Exists(string path) => true;
    internal static void CreateDirectory(string path) {}
    internal static string[] GetFiles(string path, string pattern) {
        if (FailEnumeration) throw new IOException("enumeration failed");
        return FakeFile.Data.Keys
            .Where(p => string.Equals(Path.GetDirectoryName(p),Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase)
                && p.EndsWith(pattern.Substring(1),StringComparison.OrdinalIgnoreCase)).ToArray();
    }
}
sealed class FakeFileInfo { readonly string path; internal FakeFileInfo(string path) { this.path = path; } internal long Length => FakeFile.ReadAllBytes(path).Length; }
static class FakeFile {
    internal static Dictionary<string, byte[]> Data = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    internal static bool FailWrite, FailCopy;
    internal static string PublishRace;
    internal static string Key(string p) => System.IO.Path.GetFullPath(p).Replace('\\', '/');
    internal static bool Exists(string p) => p != null && Data.ContainsKey(Key(p));
    internal static byte[] ReadAllBytes(string p) => Data[Key(p)].ToArray();
    internal static string ReadAllText(string p) => Encoding.UTF8.GetString(ReadAllBytes(p));
    internal static void WriteAllBytes(string p, byte[] b) { Data[Key(p)] = FailWrite ? new byte[] { 7 } : b.ToArray(); if (FailWrite) throw new IOException("disk full"); if (PublishRace != null) { Data[Key(PublishRace)] = Encoding.UTF8.GetBytes("racing local preset"); PublishRace = null; } }
    internal static void WriteAllText(string p, string s, Encoding encoding = null) => WriteAllBytes(p, (encoding ?? Encoding.UTF8).GetBytes(s));
    internal static void Copy(string from, string to, bool overwrite) { if (FailCopy && to.EndsWith(".bak", StringComparison.Ordinal) && !to.EndsWith(".rolling.bak", StringComparison.Ordinal)) throw new IOException("backup denied"); if (!overwrite && Exists(to)) throw new IOException("exists"); Data[Key(to)] = ReadAllBytes(from); }
    internal static void Move(string from, string to) { if (Exists(to)) throw new IOException("exists"); Data[Key(to)] = ReadAllBytes(from); Delete(from); }
    internal static void Replace(string from, string to, string bak) { if (!Exists(to)) throw new IOException("missing"); if (bak != null) Copy(to, bak, true); Data[Key(to)] = ReadAllBytes(from); Delete(from); }
    internal static void Delete(string p) => Data.Remove(Key(p));
}
static class AudioRecorder {
    internal static bool DeferVerification;
    internal static readonly ManualResetEventSlim VerificationGate = new ManualResetEventSlim(true);
    internal static readonly ManualResetEventSlim VerificationStarted = new ManualResetEventSlim(false);
    internal static bool IsAudioDataHashMatch(byte[] bytes,string hash) {
        if(DeferVerification) { VerificationStarted.Set(); VerificationGate.Wait(); }
        return bytes != null && bytes.Length > 0 && hash == "hash" && bytes[0] == 5;
    }
}
static class NativeDownload {
    static IntPtr _iface = new IntPtr(1);
    const int MaxFileBytes = 100 * 1024 * 1024;
    static void Ensure() {}
    static IntPtr ToUtf8(string name) => Marshal.StringToHGlobalAnsi(name);
    static bool SteamAPI_ISteamRemoteStorage_FileExists(IntPtr iface, IntPtr name) => SteamCloud.FailExists
        ? throw new IOException("query failed") : SteamCloud.Data.ContainsKey(Marshal.PtrToStringAnsi(name));
    static int SteamAPI_ISteamRemoteStorage_GetFileSize(IntPtr iface, IntPtr name) => SteamCloud.Data.TryGetValue(Marshal.PtrToStringAnsi(name), out var b) ? b.Length : 0;
    static int SteamAPI_ISteamRemoteStorage_FileRead(IntPtr iface, IntPtr name, byte[] bytes, int size) { var b = SteamCloud.Data[Marshal.PtrToStringAnsi(name)]; Array.Copy(b, bytes, b.Length); return b.Length; }
    __DOWNLOAD__
}
static class SteamCloud {
    internal const int MaxFileBytes=3;
    internal const string RemoteRoot = "SpectreReplay", RemoteReplayDir = RemoteRoot + "/Replays";
    internal static bool Ready = true;
    internal static string Reason = "stub";
    internal struct Entry { internal string Name; internal int Size; internal uint Timestamp; }
    internal static Dictionary<string, byte[]> Data = new Dictionary<string, byte[]>();
    internal static int Downloads;
    internal static List<string> UploadOrder = new List<string>();
    internal static bool FailExists;
    internal static bool Exists(string name, bool throwOnError = false) {
        if (FailExists && throwOnError) throw new IOException("query failed");
        return !FailExists && Data.ContainsKey(name);
    }
    internal static bool UploadFile(string name, string path, out string error) { error = null; UploadOrder.Add(name); Data[name] = File.ReadAllBytes(path); return true; }
    internal static bool Upload(string name, byte[] bytes, out string error) { error = null; UploadOrder.Add(name); Data[name] = bytes.ToArray(); return true; }
    internal static bool Download(string name, out byte[] bytes, out string error) { Downloads++; return NativeDownload.Download(name, out bytes, out error); }
    internal static bool Delete(string name, out string error) { error = Data.Remove(name) ? null : "not_found"; return error == null; }
    internal static bool TryGetEntry(string name,out Entry entry,out string error) {
        if(Data.TryGetValue(name,out var bytes)) { entry=new Entry{Name=name,Size=bytes.Length,Timestamp=(uint)(bytes.Length==0?0:bytes[0])}; error=null; return true; }
        entry=default; error="not_found"; return false;
    }
    internal static bool ListFiles(string prefix,out string[] names,out string error) {
        try { names=Data.Keys.Where(k=>k.StartsWith(prefix,StringComparison.Ordinal)).ToArray(); error=null; return true; }
        catch(Exception ex) { names=null; error=ex.GetType().Name; return false; }
    }
    internal static List<Entry> List(string prefix) => Data.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => new Entry { Name = k }).ToList();
}
sealed class ReplayData {
    internal string FileName, KeybdSoundFileName, KeybdSoundHash;
    internal AudioData KeybdAudio;
}
struct AudioData { internal bool HasData; }
static class ReplayManager {
    internal static readonly string[] ReadableExtensions = { ".sprp", ".psprp" };
    internal static ReplayData Metadata;
    internal static bool ReadReplayData(out ReplayData data, byte[] bytes, string name) {
        bool valid = bytes != null && bytes.SequenceEqual(new byte[] { 1, 2, 3 });
        data = valid ? Metadata ?? new ReplayData() : null; return valid;
    }
    internal static bool ReadReplayData(out ReplayData data, string path) => ReadReplayData(out data,File.ReadAllBytes(path),path);
}
namespace Pages { static class Pages { internal static int Invalidations; internal static void InvalidateReplayList(){Invalidations++;} } }
sealed class ReplayReadOperation {
    internal sealed class FileSnapshot : IDisposable {
        internal byte[] Raw; internal string Error;
        public void Dispose() {}
    }
    internal ReplayData Data;
    internal string Error;
    internal byte[] Raw;
    internal static Task<ReplayReadOperation> Start(string path) {
        byte[] raw=File.ReadAllBytes(path);
        ReplayManager.ReadReplayData(out ReplayData data,raw,path);
        return Task.FromResult(new ReplayReadOperation{Data=data,Raw=raw});
    }
    internal static Task<ReplayReadOperation> Start(byte[] bytes,string name) {
        ReplayManager.ReadReplayData(out ReplayData data,bytes,name);
        return Task.FromResult(new ReplayReadOperation{Data=data,Raw=bytes.ToArray()});
    }
    internal static Task<FileSnapshot> ReadSnapshot(string path) =>
        Task.FromResult(new FileSnapshot{Raw=File.ReadAllBytes(path)});
    internal static Task<FileSnapshot> ReadSnapshot(string path,int maxBytes) {
        byte[] bytes=File.ReadAllBytes(path);
        return Task.FromResult(new FileSnapshot{Raw=bytes.Length<=maxBytes?bytes:null,Error=bytes.Length>maxBytes?"too_large":null});
    }
    internal static Task<FileSnapshot> ReadSnapshot(string path,int maxBytes, bool requireCurrent) => ReadSnapshot(path,maxBytes);
}
static class BoundedFile { internal const int MaxReplayBytes=3; }
static class CloudReplay {
    const int MaxWavBytes = 48 * 1024 * 1024;
    const string RemoteConfigName = "SpectreReplay/Configs.json";
    __FIELDS__
    static string LocalConfigPath() => ConfigManager.configPath;
    static string RemoteNameOf(string name) => SteamCloud.RemoteReplayDir + "/" + name;
    static int Stats;
    static void InvalidateStats(){Stats++;}
    static void LogQuotaHint() {}
    static bool UploadConfigBytes(string path, byte[] b) => ConfigUploadAllowedNow();
    internal struct RestoreResult { internal int Restored, Failed; internal string LastError; }
    static RestoreResult RestoreMissing() { SteamCloud.Downloads++; return new RestoreResult(); }
    static IEnumerator RestoreMissingRoutine(Action<RestoreResult> completed, Func<bool> canContinue = null) {
        if (canContinue == null || canContinue()) completed(RestoreMissing());
        yield break;
    }
    static bool RunSingleUpload(string path) {
        if (!BeginUploadOne(path,out UploadOperation operation,out _)) return false;
        for(int attempt=0;attempt<5000;attempt++) {
            if(CompleteUploadOne(operation,out string error,out _)) return true;
            if(error!="still_running") return false;
            Thread.Sleep(1);
        }
        throw new Exception("upload pending snapshot="+operation.WavSnapshotTask?.Status+", hash="+operation.WavHashValidation?.Status);
    }
    static bool CompleteUpload(UploadOperation operation,out string error,out bool alreadyCloud) {
        for(int attempt=0;attempt<5000;attempt++) {
            if(CompleteUploadOne(operation,out error,out alreadyCloud)) return true;
            if(error!="still_running") return false;
            Thread.Sleep(1);
        }
        error="timeout"; alreadyCloud=false; return false;
    }
    static UploadResult RunBatchUpload() {
        UploadResult result=default; var routine=UploadAllLocalRoutine(r=>result=r);
        int steps=0; while(routine.MoveNext()) { if(++steps>200) throw new Exception("upload coroutine stuck"); Thread.Sleep(1); }
        return result;
    }
    __METHODS__
    __PROXIES__
    static readonly List<string> Results = new List<string>();
    static void Expect(bool ok, string name) => Results.Add((ok ? "✓ " : "✗ ") + name);
    static bool RemoteIs(string name, byte first) => SteamCloud.Data.TryGetValue(RemoteNameOf(name), out var bytes) && bytes.Length > 0 && bytes[0] == first;
    static bool InvokeAutoSave(string bodyPath, string wavPath, ReplayData replay) {
        return OnReplaySaved(bodyPath, wavPath, replay, File.ReadAllBytes(bodyPath));
    }
    static byte[] Config = Encoding.UTF8.GetBytes("{\"Sets\":{\"ReplayOn\":true}}");
    static byte[] ConfigDisablesRestore = Encoding.UTF8.GetBytes("{\"Sets\":{\"CloudRestoreOnLoad\":false}}");
    static void Reset() {
        File.Data.Clear(); SteamCloud.Data.Clear(); File.FailWrite = File.FailCopy = false; File.PublishRace = null; FakeDirectory.FailEnumeration=false;
        _configRestoreWindowActive = _configRestoreScheduled = _configRestoreSettled = _configLocalMissingAtStartup = false;
        _configPending = false; _configUploaded = null;
        Settings.CloudSyncOn = Settings.CloudRestoreOnLoad = true; Settings.EffectRemoverOn = true;
        Settings.SavePath = Path.GetFullPath("replays"); ReplayManager.Metadata = null;
        ConfigManager.configPath = Path.Combine("mod", "Configs.json"); ConfigManager.LoadFails = ConfigManager.NormalizeOnCheck = false;
        SteamCloud.Ready = true; SteamCloud.Downloads = 0; SteamCloud.UploadOrder.Clear(); MainThread.Last = null; MainThread.StartCount = 0;
        Features.EffectRemover.EffectRemover.Restores = Features.EffectRemover.EffectRemover.Buttons = Ui.OnGui.Refreshes = 0;
        Pages.Pages.Invalidations = Stats = 0;
    }
    public static string[] Run() {
        Reset(); ConfigManager.NormalizeOnCheck = true; SteamCloud.Data[RemoteConfigName] = Config;
        Main.LoadInitial(new Main.Entry()); RestoreOnStartup();
        Expect(_configLocalMissingAtStartup && !_configRestoreSettled, "F01 early snapshot survives normalization save");
        Expect(RestoreConfigIfMissing() && File.ReadAllBytes(LocalConfigPath()).SequenceEqual(Config), "F01 generated default is replaced by cloud configuration");
        Reset(); SteamCloud.Data[RemoteConfigName] = ConfigDisablesRestore; Main.LoadInitial(new Main.Entry()); RestoreOnStartup();
        var restoreDisabledWait = MainThread.Last; restoreDisabledWait.MoveNext();
        var restoreDisabled = (IEnumerator)restoreDisabledWait.Current; restoreDisabled.MoveNext();
        bool clearedAfterConfigDisabledRestore = !_configRestoreScheduled && !Settings.CloudRestoreOnLoad;
        Settings.CloudRestoreOnLoad = true; File.WriteAllBytes(LocalConfigPath(), Config); OnConfigSaved(LocalConfigPath());
        Expect(clearedAfterConfigDisabledRestore && _configRestoreScheduled && MainThread.StartCount == 2,
            "F08 cloud config disabling restore releases startup schedule so re-enable-and-save can schedule again");
        Reset(); SteamCloud.Data[RemoteConfigName] = Config; Main.LoadInitial(new Main.Entry());
        File.WriteAllText(LocalConfigPath(), "local edit"); OnConfigSaved(LocalConfigPath()); RestoreOnStartup();
        Expect(!RestoreConfigIfMissing() && !ConfigUploadAllowedNow() && File.ReadAllText(LocalConfigPath()) == "local edit", "F01 late user save remains conflict locked after re-enable");
        Main.LoadInitial(new Main.Entry()); RestoreOnStartup();
        Expect(!RestoreConfigIfMissing() && !ConfigUploadAllowedNow() && File.ReadAllText(LocalConfigPath()) == "local edit",
            "F01r restart preserves local edits and protects the unread remote backup");
        Reset(); Main.LoadInitial(new Main.Entry()); SteamCloud.FailExists = true;
        RestoreConfigIfMissing(); bool blocked = !ConfigUploadAllowedNow();
        SteamCloud.FailExists = false; RestoreConfigIfMissing();
        Expect(blocked && ConfigUploadAllowedNow() && !File.Exists(LocalConfigPath()+".restore-pending"),
            "F01s query failure keeps upload locked until absence is confirmed");
        Reset(); File.WriteAllText(LocalConfigPath(), "existing"); Main.LoadInitial(new Main.Entry()); RestoreOnStartup(); SteamCloud.Data[RemoteConfigName] = Config;
        Expect(!RestoreConfigIfMissing() && File.ReadAllText(LocalConfigPath()) == "existing", "F01 existing configuration is never overwritten");
        Reset(); File.WriteAllBytes("body.sprp", new byte[] { 1, 2, 3 }); File.WriteAllBytes("body.wav", new byte[] { 5 });
        var savedReplay = new ReplayData { FileName = "body", KeybdSoundFileName = "body.wav", KeybdSoundHash = "hash" };
        SteamCloud.Data[RemoteNameOf("body.sprp")] = new byte[] { 1, 2, 3 }; SteamCloud.Data[RemoteNameOf("body.wav")] = new byte[] { 9 };
        bool mismatchedFirstArrival = InvokeAutoSave("body.sprp", "body.wav", savedReplay);
        Expect(!mismatchedFirstArrival && RemoteIs("body.sprp", 1) && RemoteIs("body.wav", 9), "F02 mismatched existing WAV is preserved and not paired with the saved body");
        SteamCloud.Data.Remove(RemoteNameOf("body.wav")); bool filledWav = InvokeAutoSave("body.sprp", "body.wav", savedReplay);
        Expect(filledWav && RemoteIs("body.sprp", 1) && RemoteIs("body.wav", 5), "F02 matching WAV fills independently of an identical existing body");
        SteamCloud.Data.Remove(RemoteNameOf("body.sprp")); bool filledBody = InvokeAutoSave("body.sprp", "body.wav", savedReplay);
        Expect(filledBody && RemoteIs("body.sprp", 1) && RemoteIs("body.wav", 5), "F02 body uploads after its matching WAV is already present");

        Reset(); string autoSavePath = Path.Combine(Settings.SavePath, "auto-save.sprp");
        string autoSaveWav = Path.Combine(Settings.SavePath, "auto-save.wav");
        File.WriteAllBytes(autoSavePath, new byte[] { 1, 2, 3 }); File.WriteAllBytes(autoSaveWav, new byte[] { 6 });
        bool badAutoSave = InvokeAutoSave(autoSavePath, autoSaveWav, new ReplayData { FileName = "auto-save", KeybdSoundFileName = "auto-save.wav", KeybdSoundHash = "hash" });
        Expect(!badAutoSave && SteamCloud.Data.Count == 0, "F54 automatic save rejects a mismatched local WAV before publishing either cloud file");

        Reset(); autoSavePath = Path.Combine(Settings.SavePath, "auto-save.sprp"); autoSaveWav = Path.Combine(Settings.SavePath, "auto-save.wav");
        File.WriteAllBytes(autoSavePath, new byte[] { 1, 2, 3 }); File.WriteAllBytes(autoSaveWav, new byte[] { 5 });
        bool goodAutoSave = InvokeAutoSave(autoSavePath, autoSaveWav, new ReplayData { FileName = "auto-save", KeybdSoundFileName = "auto-save.wav", KeybdSoundHash = "hash" });
        Expect(goodAutoSave && SteamCloud.UploadOrder.SequenceEqual(new[] { RemoteNameOf("auto-save.wav"), RemoteNameOf("auto-save.sprp") }),
            "F55 automatic save publishes validated sidecar bytes before the replay that references them");
        foreach (string bad in new[] { "not json", "[]", "{\"Sets\":[]}", "{\"unrelated\":true}" }) {
            Reset(); File.WriteAllText(LocalConfigPath(), "original"); SteamCloud.Data[RemoteConfigName] = Encoding.UTF8.GetBytes(bad);
            bool ok = RestoreConfigManual(out _);
            Expect(!ok && File.ReadAllText(LocalConfigPath()) == "original", "F03 invalid cloud config leaves local unchanged: " + bad);
        }
        Reset(); File.WriteAllText(LocalConfigPath(), "original"); File.FailCopy = true; SteamCloud.Data[RemoteConfigName] = Config;
        Expect(!RestoreConfigManual(out _) && File.ReadAllText(LocalConfigPath()) == "original", "F03 backup failure aborts before replacement");
        Reset(); File.WriteAllText(LocalConfigPath(), "original"); ConfigManager.LoadFails = true; SteamCloud.Data[RemoteConfigName] = Config;
        Expect(!RestoreConfigManual(out _) && !_configRestoreSettled, "F03 failed application is not reported as successful restore");
        bool reverted = File.ReadAllText(LocalConfigPath()) == "original";
        ConfigManager.LoadFails = false; Main.LoadInitial(new Main.Entry()); RestoreConfigIfMissing();
        Expect(reverted && !ConfigUploadAllowedNow() && RestoreConfigManual(out _)
            && File.ReadAllText(LocalConfigPath()+".bak") == "original" && ConfigUploadAllowedNow(),
            "F03r failed apply restores local bytes and preserves the conflict lock through restart and retry");
        Reset(); SteamCloud.Data[RemoteConfigName] = Config; SteamCloud.FailExists = true;
        bool queryFailed = !RestoreConfigManual(out string queryError); SteamCloud.FailExists = false;
        Expect(queryFailed && queryError != "not_found" && !File.Exists(LocalConfigPath()),
            "F03q manual restore distinguishes failed query from absent backup");
        Reset(); SteamCloud.Download("absent", out var missing, out var missingError);
        Expect(missing == null && missingError == "not_found", "F04 native missing file differs from legitimate empty file");
        SteamCloud.Data["empty"] = Array.Empty<byte>();
        Expect(SteamCloud.Download("empty", out var empty, out _) && empty.Length == 0, "F04 generic cloud storage permits legitimate empty file");
        Expect(!DownloadTo("absent.sprp", "missing.sprp", out _) && !File.Exists("missing.sprp"), "F04 missing download never publishes local replay");
        SteamCloud.Data[RemoteNameOf("empty.sprp")] = Array.Empty<byte>();
        Expect(!DownloadTo("empty.sprp", "empty.sprp", out _) && !File.Exists("empty.sprp"), "F04 empty replay is rejected before local publication");
        SteamCloud.Data[RemoteNameOf("bad.sprp")] = new byte[] { 99 };
        Expect(!DownloadTo("bad.sprp", "bad.sprp", out _) && !File.Exists("bad.sprp"), "F04 malformed replay is rejected before local publication");
        foreach (bool batch in new[] { false, true }) {
            Reset(); string replay = Path.Combine(Settings.SavePath,"renamed.sprp");
            File.WriteAllBytes(replay,new byte[]{1,2,3}); File.WriteAllBytes(Path.Combine(Settings.SavePath,"original.wav"),new byte[]{5});
            File.WriteAllBytes(Path.Combine(Settings.SavePath,"renamed.wav"),new byte[]{6});
            ReplayManager.Metadata = new ReplayData{KeybdSoundFileName="original.wav",KeybdSoundHash="hash"};
            SteamCloud.Data[RemoteNameOf("renamed.sprp")]=new byte[]{1,2,3};
            if (batch) RunBatchUpload(); else RunSingleUpload(replay);
            Expect(SteamCloud.Data[RemoteNameOf("renamed.sprp")].SequenceEqual(new byte[]{1,2,3})
                && RemoteIs("original.wav",5) && !SteamCloud.Exists(RemoteNameOf("renamed.wav")),
                "F33 " + (batch ? "批量" : "单份") + "上传以元数据键音名补传，不覆盖主体、不误传同名无关WAV");
            foreach (ReplayData metadata in new[]{new ReplayData(),
                new ReplayData{KeybdSoundFileName="../outside.wav",KeybdSoundHash="hash"},
                new ReplayData{KeybdSoundFileName="renamed.wav",KeybdSoundHash="hash",KeybdAudio=new AudioData{HasData=true}}}) {
                SteamCloud.Data.Remove(RemoteNameOf("original.wav")); ReplayManager.Metadata=metadata;
                if (batch) RunBatchUpload(); else RunSingleUpload(replay);
                Expect(SteamCloud.Data.Count==1,"F34 " + (batch ? "批量" : "单份") + "上传不为嵌入/缺失/非法元数据猜旁挂WAV");
            }
        }
        Reset(); string deletePath=Path.Combine(Settings.SavePath,"renamed.sprp");
        File.WriteAllBytes(deletePath,new byte[]{1,2,3});
        SteamCloud.Data[RemoteNameOf("renamed.sprp")]=new byte[]{1,2,3};
        SteamCloud.Data[RemoteNameOf("original.wav")]=new byte[]{5};
        SteamCloud.Data[RemoteNameOf("renamed.wav")]=new byte[]{6};
        ReplayManager.Metadata=new ReplayData{KeybdSoundFileName="original.wav",KeybdSoundHash="hash"};
        bool deletePrepared=BeginDeleteOne("renamed.sprp",out DeleteOperation deletion,out string deleteError);
        bool wavDeleted=false;
        bool deleted=deletePrepared && CompleteDeleteOne(deletion,out deleteError,out wavDeleted);
        Expect(deleted && !wavDeleted && !SteamCloud.Exists(RemoteNameOf("renamed.sprp"))
            && SteamCloud.Exists(RemoteNameOf("original.wav")) && SteamCloud.Exists(RemoteNameOf("renamed.wav")),
            "F38 删除回放时保留可能共享或无法证明归属的云端WAV");

        Reset(); string snapshotPath=Path.Combine(Settings.SavePath,"hash-mismatch.sprp");
        File.WriteAllBytes(snapshotPath,new byte[]{1,2,3}); File.WriteAllBytes(Path.Combine(Settings.SavePath,"shared.wav"),new byte[]{5});
        ReplayManager.Metadata=new ReplayData{KeybdSoundFileName="shared.wav",KeybdSoundHash="different"};
        bool mismatchPrepared=BeginUploadOne(snapshotPath,out UploadOperation mismatchUpload,out string mismatchError);
        bool mismatchDone=mismatchPrepared && CompleteUpload(mismatchUpload,out mismatchError,out _);
        Expect(!mismatchDone && mismatchError=="hash_mismatch" && SteamCloud.Data.Count==0,
            "F43 同名本地WAV与回放哈希不符时拒绝报告上传成功");

        Reset(); snapshotPath=Path.Combine(Settings.SavePath,"legacy.sprp");
        File.WriteAllBytes(snapshotPath,new byte[]{1,2,3}); File.WriteAllBytes(Path.Combine(Settings.SavePath,"legacy.wav"),new byte[]{5});
        ReplayManager.Metadata=new ReplayData{KeybdSoundFileName="legacy.wav"};
        bool legacyPrepared=BeginUploadOne(snapshotPath,out UploadOperation legacyUpload,out string legacyError);
        bool legacyDone=legacyPrepared && CompleteUpload(legacyUpload,out legacyError,out _);
        Expect(legacyDone && SteamCloud.Data.TryGetValue(RemoteNameOf("legacy.wav"),out var legacyBytes)
            && legacyBytes.SequenceEqual(new byte[]{5}),
            "F44 无哈希旧回放仍按有效文件名同步旁挂WAV");

        Reset(); snapshotPath=Path.Combine(Settings.SavePath,"audio-snapshot.sprp");
        File.WriteAllBytes(snapshotPath,new byte[]{1,2,3}); File.WriteAllBytes(Path.Combine(Settings.SavePath,"audio.wav"),new byte[]{5});
        ReplayManager.Metadata=new ReplayData{KeybdSoundFileName="audio.wav",KeybdSoundHash="hash"};
        AudioRecorder.DeferVerification=true; AudioRecorder.VerificationStarted.Reset(); AudioRecorder.VerificationGate.Reset();
        bool audioSnapshotPrepared=BeginUploadOne(snapshotPath,out UploadOperation audioUpload,out string audioError);
        bool audioFirstCall=audioSnapshotPrepared && !CompleteUploadOne(audioUpload,out audioError,out _) && audioError=="still_running";
        bool hashWorkerStarted=AudioRecorder.VerificationStarted.Wait(1000);
        File.WriteAllBytes(Path.Combine(Settings.SavePath,"audio.wav"),new byte[]{6});
        AudioRecorder.DeferVerification=false; AudioRecorder.VerificationGate.Set();
        bool audioSnapshotDone=audioFirstCall && hashWorkerStarted && CompleteUpload(audioUpload,out audioError,out _);
        Expect(audioSnapshotDone && RemoteIs("audio.wav",5),
            "F49 WAV 在哈希等待中被替换时仍上传已校验的原始快照");

        Reset(); snapshotPath=Path.Combine(Settings.SavePath,"cloud-wav-mismatch.sprp");
        File.WriteAllBytes(snapshotPath,new byte[]{1,2,3}); File.WriteAllBytes(Path.Combine(Settings.SavePath,"existing.wav"),new byte[]{5});
        ReplayManager.Metadata=new ReplayData{KeybdSoundFileName="existing.wav",KeybdSoundHash="hash"};
        SteamCloud.Data[RemoteNameOf("existing.wav")]=new byte[]{6};
        bool remoteWavPrepared=BeginUploadOne(snapshotPath,out UploadOperation remoteWavUpload,out string remoteWavError);
        bool remoteWavDone=remoteWavPrepared && !CompleteUpload(remoteWavUpload,out remoteWavError,out _);
        Expect(remoteWavDone && remoteWavError=="cloud_wav_hash_mismatch" && SteamCloud.Data.Count==1 && RemoteIs("existing.wav",6),
            "F51 已有云端同名WAV哈希不符时上传报告失败");

        Reset(); snapshotPath=Path.Combine(Settings.SavePath,"cloud-wav-race.sprp");
        File.WriteAllBytes(snapshotPath,new byte[]{1,2,3});
        ReplayManager.Metadata=new ReplayData{KeybdSoundFileName="race.wav",KeybdSoundHash="hash"};
        SteamCloud.Data[RemoteNameOf("race.wav")]=new byte[]{5};
        AudioRecorder.DeferVerification=true; AudioRecorder.VerificationStarted.Reset(); AudioRecorder.VerificationGate.Reset();
        bool cloudRacePrepared=BeginUploadOne(snapshotPath,out UploadOperation cloudRaceUpload,out string cloudRaceError);
        bool cloudRaceFirst=cloudRacePrepared && !CompleteUploadOne(cloudRaceUpload,out cloudRaceError,out _) && cloudRaceError=="still_running";
        bool cloudRaceHashStarted=AudioRecorder.VerificationStarted.Wait(1000);
        SteamCloud.Data[RemoteNameOf("race.wav")]=new byte[]{6};
        AudioRecorder.DeferVerification=false; AudioRecorder.VerificationGate.Set();
        bool cloudRaceUploaded=cloudRaceFirst && cloudRaceHashStarted && CompleteUpload(cloudRaceUpload,out cloudRaceError,out _);
        Expect(!cloudRaceUploaded && cloudRaceError=="changed" && !SteamCloud.Exists(RemoteNameOf("cloud-wav-race.sprp"))
            && RemoteIs("race.wav",6), "F57 cloud WAV replacement during async hash validation prevents publishing its replay (uploaded="+cloudRaceUploaded+", error="+cloudRaceError+", replay="+SteamCloud.Exists(RemoteNameOf("cloud-wav-race.sprp"))+", wav="+RemoteIs("race.wav",6)+")");

        Reset(); snapshotPath=Path.Combine(Settings.SavePath,"cloud-body-race.sprp");
        File.WriteAllBytes(snapshotPath,new byte[]{1,2,3}); File.WriteAllBytes(Path.Combine(Settings.SavePath,"body-race.wav"),new byte[]{5});
        ReplayManager.Metadata=new ReplayData{KeybdSoundFileName="body-race.wav",KeybdSoundHash="hash"};
        SteamCloud.Data[RemoteNameOf("cloud-body-race.sprp")]=new byte[]{1,2,3};
        AudioRecorder.DeferVerification=true; AudioRecorder.VerificationStarted.Reset(); AudioRecorder.VerificationGate.Reset();
        bool bodyRacePrepared=BeginUploadOne(snapshotPath,out UploadOperation bodyRaceUpload,out string bodyRaceError);
        bool bodyRaceFirst=bodyRacePrepared && !CompleteUploadOne(bodyRaceUpload,out bodyRaceError,out _) && bodyRaceError=="still_running";
        bool bodyRaceHashStarted=AudioRecorder.VerificationStarted.Wait(1000);
        int bodyDownloadsAfterFirst=SteamCloud.Downloads;
        bool bodyRaceStayedPending=bodyRaceFirst && bodyRaceHashStarted;
        for(int attempt=0;attempt<3;attempt++)
            bodyRaceStayedPending &= !CompleteUploadOne(bodyRaceUpload,out bodyRaceError,out _)
                && bodyRaceError=="still_running" && SteamCloud.Downloads==bodyDownloadsAfterFirst;
        SteamCloud.Data[RemoteNameOf("cloud-body-race.sprp")]=new byte[]{8};
        AudioRecorder.DeferVerification=false; AudioRecorder.VerificationGate.Set();
        bool bodyRaceUploaded=bodyRaceStayedPending && CompleteUpload(bodyRaceUpload,out bodyRaceError,out _);
        Expect(!bodyRaceUploaded && bodyRaceError=="changed" && bodyDownloadsAfterFirst==1
            && SteamCloud.Downloads==2 && RemoteIs("cloud-body-race.sprp",8)
            && !SteamCloud.Exists(RemoteNameOf("body-race.wav")),
            "F59 异步哈希等待只缓存一次云回放读，发布前复核替换并拒绝上传WAV (uploaded="+bodyRaceUploaded
                +", error="+bodyRaceError+", downloads="+SteamCloud.Downloads+", pending="+bodyRaceStayedPending+")");

        Reset(); snapshotPath=Path.Combine(Settings.SavePath,"missing-local.sprp");
        File.WriteAllBytes(snapshotPath,new byte[]{1,2,3});
        ReplayManager.Metadata=new ReplayData{KeybdSoundFileName="existing.wav",KeybdSoundHash="hash"};
        SteamCloud.Data[RemoteNameOf("existing.wav")]=new byte[]{6};
        var missingResult=RunBatchUpload();
        Expect(missingResult.Failed==1 && missingResult.LastError=="cloud_wav_hash_mismatch" && SteamCloud.Data.Count==1,
            "F53 本地缺少 WAV 时仍核对已有云端音频");

        Reset(); snapshotPath=Path.Combine(Settings.SavePath,"batch.sprp");
        File.WriteAllBytes(snapshotPath,new byte[]{1,2,3}); File.WriteAllBytes(Path.Combine(Settings.SavePath,"batch.wav"),new byte[]{5});
        SteamCloud.Data[RemoteNameOf("batch.sprp")]=new byte[]{1,2,3};
        ReplayManager.Metadata=new ReplayData{KeybdSoundFileName="batch.wav",KeybdSoundHash="hash"};
        UploadResult batchResult=RunBatchUpload();
        Expect(batchResult.Uploaded==1 && batchResult.Skipped==0 && batchResult.Failed==0
            && SteamCloud.Exists(RemoteNameOf("batch.wav")),
            "F45 只补传WAV的批量云变更计入已上传");

        Reset(); snapshotPath=Path.Combine(Settings.SavePath,"collision.sprp");
        File.WriteAllBytes(snapshotPath,new byte[]{1,2,3}); File.WriteAllBytes(Path.Combine(Settings.SavePath,"collision.wav"),new byte[]{5});
        SteamCloud.Data[RemoteNameOf("collision.sprp")]=new byte[]{8};
        ReplayManager.Metadata=new ReplayData{KeybdSoundFileName="collision.wav",KeybdSoundHash="hash"};
        UploadResult collisionResult=RunBatchUpload();
        Expect(collisionResult.Failed==1 && collisionResult.LastError=="body_conflict"
            && SteamCloud.Data[RemoteNameOf("collision.sprp")].SequenceEqual(new byte[]{8})
            && !SteamCloud.Exists(RemoteNameOf("collision.wav")),
            "F58 同名云回放内容冲突时拒绝把本地WAV配给云端旧回放");

        Reset(); FakeDirectory.FailEnumeration=true;
        UploadResult enumerationResult=RunBatchUpload();
        Expect(enumerationResult.Failed>0 && enumerationResult.LastError=="IOException",
            "F46 回放目录枚举失败不会报告云端已是最新");

        Reset(); SteamCloud.Data[RemoteNameOf("empty.sprp")]=Array.Empty<byte>();
        bool emptyDeletePrepared=BeginDeleteOne("empty.sprp",out DeleteOperation emptyDelete,out string emptyDeleteError);
        bool emptyDeleted=emptyDeletePrepared && CompleteDeleteOne(emptyDelete,out emptyDeleteError,out _);
        Expect(emptyDeleted && !SteamCloud.Exists(RemoteNameOf("empty.sprp")),
            "F47 空云回放仍可从云列表删除");
        SteamCloud.Data[RemoteNameOf("oversized.sprp")]=new byte[]{1,2,3,4};
        bool oversizedDeletePrepared=BeginDeleteOne("oversized.sprp",out DeleteOperation oversizedDelete,out string oversizedDeleteError);
        Expect(!oversizedDeletePrepared && oversizedDeleteError=="too_large_to_verify"
            && SteamCloud.Exists(RemoteNameOf("oversized.sprp")),
            "F50 超过安全下载上限的回放拒绝在无法核验内容时删除");

        Reset(); SteamCloud.Data[RemoteNameOf("oversized-same-metadata.sprp")]=new byte[]{1,2,3,4};
        bool sameMetadataPrepared=BeginDeleteOne("oversized-same-metadata.sprp",out DeleteOperation sameMetadataDelete,out string sameMetadataError);
        Expect(!sameMetadataPrepared && sameMetadataError=="too_large_to_verify"
            && SteamCloud.Exists(RemoteNameOf("oversized-same-metadata.sprp")),
            "F56 oversized replay cannot be deleted based only on colliding size/timestamp metadata");

        Reset(); snapshotPath=Path.Combine(Settings.SavePath,"snapshot.sprp");
        File.WriteAllBytes(snapshotPath,new byte[]{1,2,3}); File.WriteAllBytes(Path.Combine(Settings.SavePath,"original.wav"),new byte[]{5});
        ReplayManager.Metadata=new ReplayData{KeybdSoundFileName="original.wav",KeybdSoundHash="hash"};
        bool snapshotPrepared=BeginUploadOne(snapshotPath,out UploadOperation snapshotUpload,out string snapshotError);
        File.WriteAllBytes(snapshotPath,new byte[]{9,9,9});
        bool snapshotDone=snapshotPrepared && CompleteUpload(snapshotUpload,out snapshotError,out _);
        Expect(snapshotDone && SteamCloud.Data[RemoteNameOf("snapshot.sprp")].SequenceEqual(new byte[]{1,2,3})
            && RemoteIs("original.wav",5), "F39 上传与元数据校验使用同一份回放字节快照 (done="+snapshotDone+", remote="+RemoteIs("original.wav",5)+", error="+snapshotError+")");

        Reset(); snapshotPath=Path.Combine(Settings.SavePath,"snapshot.sprp");
        File.WriteAllBytes(snapshotPath,new byte[]{1,2,3});
        SteamCloud.Data[RemoteNameOf("snapshot.sprp")]=new byte[]{8};
        bool existedPrepared=BeginUploadOne(snapshotPath,out UploadOperation existedUpload,out string existedError);
        SteamCloud.Data.Remove(RemoteNameOf("snapshot.sprp"));
        bool alreadyCloud=false;
        bool existedDone=existedPrepared && CompleteUploadOne(existedUpload,out existedError,out alreadyCloud);
        Expect(existedDone && !alreadyCloud && RemoteIs("snapshot.sprp",1),
            "F40 校验等待期间云端本体被删除时重新补传");

        Reset(); SteamCloud.Data[RemoteNameOf("changed.sprp")]=new byte[]{1,2,3};
        SteamCloud.Data[RemoteNameOf("original.wav")]=new byte[]{5};
        ReplayManager.Metadata=new ReplayData{KeybdSoundFileName="original.wav",KeybdSoundHash="hash"};
        bool changedPrepared=BeginDeleteOne("changed.sprp",out DeleteOperation changedDelete,out string changedError);
        SteamCloud.Data[RemoteNameOf("changed.sprp")]=new byte[]{8,8,8};
        bool changedDone=changedPrepared && CompleteDeleteOne(changedDelete,out changedError,out _);
        Expect(!changedDone && changedError=="changed" && SteamCloud.Exists(RemoteNameOf("changed.sprp"))
            && SteamCloud.Exists(RemoteNameOf("original.wav")), "F41 校验期间云端主体被替换时拒绝删除及清理WAV");

        Reset(); SteamCloud.Data[RemoteNameOf("corrupt.sprp")]=new byte[]{8,8,8};
        SteamCloud.Data[RemoteNameOf("corrupt.wav")]=new byte[]{5};
        bool corruptPrepared=BeginDeleteOne("corrupt.sprp",out DeleteOperation corruptDelete,out string corruptError);
        bool corruptWavDeleted=false;
        bool corruptDone=corruptPrepared && CompleteDeleteOne(corruptDelete,out corruptError,out corruptWavDeleted);
        Expect(corruptDone && !corruptWavDeleted && !SteamCloud.Exists(RemoteNameOf("corrupt.sprp"))
            && SteamCloud.Exists(RemoteNameOf("corrupt.wav")), "F42 损坏云端回放仍可删本体且不猜测键盘音");

        Reset(); SteamCloud.Data[RemoteNameOf("race.sprp")]=new byte[]{1,2,3}; File.PublishRace="race.sprp";
        Expect(!DownloadTo("race.sprp","race.sprp",out string raceError) && raceError=="exists"
            && File.ReadAllText("race.sprp")=="racing local preset", "F35 同步回填发布竞态保留本地字节且返回exists");
        Reset(); string preset = Path.Combine("mod", "EffectPresets", "p.json"); File.WriteAllText(preset, "original");
        var duplicate = EffectPresets.Save("p");
        Expect(!duplicate.Ok && duplicate.Error=="exists" && File.ReadAllText(preset)=="original", "F36 同名去特效预设保存不覆盖并返回exists");
        File.Delete(preset); File.PublishRace=preset; duplicate=EffectPresets.Save("p");
        Expect(!duplicate.Ok && duplicate.Error=="exists" && File.ReadAllText(preset)=="racing local preset"
            && !File.Data.Keys.Any(p=>p.EndsWith(".tmp",StringComparison.Ordinal)), "F37 去特效预设发布竞态不覆盖且不遗留临时文件");
        File.WriteAllText(preset, "original"); File.FailWrite = true;
        var save = EffectPresets.Save("p");
        Expect(!save.Ok && File.ReadAllText(preset) == "original", "F05 interrupted preset save retains old target");
        File.FailWrite = false; File.Delete(preset); SteamCloud.Data[EffectPresets.CloudPrefix + "p.json"] = Config; File.FailWrite = true;
        var pull = EffectPresets.PullFromCloud();
        Expect(pull.Pulled == 0 && !File.Exists(preset), "F05 failed pull leaves no published half-file");
        File.FailWrite = false; pull = EffectPresets.PullFromCloud();
        Expect(pull.Pulled == 1 && File.ReadAllBytes(preset).SequenceEqual(Config), "F05 later pull retries missing preset successfully");
        SteamCloud.Data[EffectPresets.CloudPrefix + "p.json"] = new byte[] { 8 }; pull = EffectPresets.PullFromCloud();
        Expect(pull.Pulled == 0 && File.ReadAllBytes(preset).SequenceEqual(Config), "F05 same-name local preset is never overwritten by pull");
        Reset(); SteamCloud.Data[EffectPresets.CloudPrefix + "p.json"] = Config; File.PublishRace = preset;
        pull = EffectPresets.PullFromCloud();
        Expect(pull.Pulled == 0 && File.ReadAllText(preset) == "racing local preset", "F05 publish race retains independently created same-name local preset");
        foreach (bool sync in new[] { true, false }) {
            Reset(); Main.LoadInitial(new Main.Entry()); SteamCloud.Ready = false; RestoreOnStartup(); var wait = MainThread.Last;
            wait.MoveNext(); if (sync) Settings.CloudSyncOn = false; else Settings.CloudRestoreOnLoad = false;
            SteamCloud.Ready = true; int before = SteamCloud.Downloads; wait.MoveNext();
            Expect(SteamCloud.Downloads == before, "F06 waiting restore cancels when " + (sync ? "CloudSyncOn" : "CloudRestoreOnLoad") + " turns off");
            Expect(!ConfigUploadAllowedNow(), "F01/F06 cancellation does not unlock unread cloud configuration");
        }
        Reset(); Main.LoadInitial(new Main.Entry()); SteamCloud.Ready = false; RestoreOnStartup(); var disabled = MainThread.Last;
        disabled.MoveNext(); CancelProxy(); SteamCloud.Ready = true; int disabledBefore = SteamCloud.Downloads; disabled.MoveNext();
        Expect(SteamCloud.Downloads == disabledBefore, "F06 disabled mod cancels outstanding restore session");
        Expect(__TEARDOWN_HOOK__, "F06 Main teardown calls restore cancellation before coroutine pump removal");
        Reset(); Main.LoadInitial(new Main.Entry()); SteamCloud.Ready = false; RestoreOnStartup(); var stale = MainThread.Last;
        stale.MoveNext(); RestoreOnStartup(); SteamCloud.Ready = true; int staleBefore = SteamCloud.Downloads; stale.MoveNext();
        Expect(SteamCloud.Downloads == staleBefore, "F06 stale coroutine cannot restore in a newer enable generation");
        Reset(); SteamCloud.Data[RemoteConfigName] = Config; File.WriteAllText(LocalConfigPath(), "original");
        bool restored = RestoreConfigManual(out _);
        Expect(restored && File.ReadAllText(LocalConfigPath() + ".bak") == "original", "F03 successful application retains pre-restore backup");
        Expect(restored && Features.EffectRemover.EffectRemover.Restores == 1 && Features.EffectRemover.EffectRemover.Buttons == 1,
            "F07 restored effect-off uses guarded level restore and save-button path");
        Expect(restored && Ui.OnGui.Refreshes == 1, "F03 successful restore resets stale UI configuration drafts");
        return Results.ToArray();
    }
}
}
namespace SpectreReplay.Features.Cloud { static class CloudReplay {
    internal static void CaptureStartupConfigState(string path) => SpectreReplay.CloudReplay.CaptureProxy(path);
    internal static void CompleteStartupConfigInitialization() => SpectreReplay.CloudReplay.CompleteProxy();
} }
namespace SpectreReplay.Features.EffectRemover {
static class EffectPresets { __PRESETS__ }
static class EffectRemover { internal static int Restores, Buttons; internal static void RestoreOriginalLevelData() { Restores++; } internal static void RestoreEditorSaveButtons() { Buttons++; } internal static void RefreshEditorSaveButtons() {} }
}
namespace SpectreReplay.Features.VideoRender { static class VideoRender { internal static bool CaptureInProgress; internal static void CancelRender() {} } }
namespace SpectreReplay.PatchShared { static class SpectrePatchHub { internal static void Refresh() {} } }
namespace SpectreReplay.Ui { static class OnGui { internal static int Refreshes; internal static void RefreshAfterConfigRestore() { Refreshes++; } } }
namespace UnityEngine { static class Debug { internal static void Log(string s) {} internal static void LogWarning(string s) {} } static class Time { internal static float realtimeSinceStartup; } sealed class WaitForSecondsRealtime { internal WaitForSecondsRealtime(float seconds) {} } }
""";
}
