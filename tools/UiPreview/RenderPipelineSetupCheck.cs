using System;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// Execute production frame construction, encoder constructor/Begin, the contiguous
// Phases initialization/resize/pool slice and diagnostics. Only graphics/audio/process
// boundaries are controlled; this is not a real Unity or GPU integration test.
internal static class RenderPipelineSetupCheck
{
    internal static int Run()
    {
        string Source(string file) => SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Pipeline/" + file + ".cs");
        return RenderRepairCheck.RunFixture("PipelineSetup", Source("RenderPipelineBudget"), Source("RenderStageTiming"),
            Source("FrameBufferOwnership"), Source("EncoderPreStartOwnership"), Source("RenderOutputPolicy"),
            Source("VideoFrameSource"), Source("RenderClock"),
            SrcUtil.Source(Driver.ProjectDir, "Features/Replay/Data/CursorSample.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/Replay/Runtime/CursorTrackSampler.cs"),
            ReadbackLifetimeCheck.Boundary, ProductionSource(Source("VideoEncoder"), Source("VideoRenderJob")), Boundary, Fixture);
    }

    private static string ProductionSource(string encoderSource, string jobSource)
    {
        ClassDeclarationSyntax Type(string source, string name) => CSharpSyntaxTree.ParseText(source).GetRoot()
            .DescendantNodes().OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == name);
        var encoder = Type(encoderSource, "VideoEncoder");
        var job = Type(jobSource, "VideoRenderJob");
        MethodDeclarationSyntax Method(ClassDeclarationSyntax type, string name) => type.Members
            .OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == name);
        var constructor = encoder.Members.OfType<ConstructorDeclarationSyntax>().Single();
        string[] fields = { "exePath", "rawVideoPath", "finalVideoPath", "width", "height", "fps", "quality", "qualityTier",
            "flipRows", "container", "bytesPerPixel", "hdr10", "master", "videoCodec", "hardware", "rateControl", "crf",
            "cqp", "bitrateMbps", "preset", "selectedCodec", "queue", "pumpFailure", "PipeWriteTiming", "observedQueuePeak" };
        string members = string.Join("\n", encoder.Members.Where(m => m is EnumDeclarationSyntax
            || m is FieldDeclarationSyntax f && f.Declaration.Variables.Any(v => fields.Contains(v.Identifier.ValueText))
            || m is PropertyDeclarationSyntax p && new[] { "Budget", "QueueCapacity", "ObservedQueuePeak" }.Contains(p.Identifier.ValueText)
            || m is ClassDeclarationSyntax c && new[] { "PreStartException", "PendingFrame" }.Contains(c.Identifier.ValueText)));
        var phases = Method(job, "Phases").Body.Statements;
        int first = phases.Select((s, i) => (s, i)).Single(p => p.s is ExpressionStatementSyntax e
            && e.Expression is AssignmentExpressionSyntax a && a.Left.ToString() == "frames"
            && a.Right is ObjectCreationExpressionSyntax o && o.Type.ToString() == "VideoFrameSource").i;
        int last = phases.Select((s, i) => (s, i)).Single(p => p.s is ExpressionStatementSyntax e
            && e.Expression is InvocationExpressionSyntax call && call.Expression.ToString() == "LogTiming"
            && call.ArgumentList.Arguments[0].Expression.ToString() == "\"pool\"").i;
        var teardown = Method(job, "TearDown").Body.Statements;
        int end = teardown.Select((s, i) => (s, i)).Single(p => p.s.ToString().Contains("render pipeline snapshot:")).i;
        int begin = teardown.Select((s, i) => (s, i)).Single(p => p.s.ToString()
            .StartsWith("backpressureTiming.End(", StringComparison.Ordinal)).i;
        return """
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using UnityEngine;
using Debug = UnityEngine.Debug;
namespace SpectreReplay.Features.VideoRender {
using Thread = SetupThread;
internal sealed partial class VideoEncoder {
""" + members + "\n" + constructor + "\n" + Method(encoder, "Begin") + "\n}\n"
            + "internal sealed partial class VideoRenderJob {\n"
            + Method(job, "PipelineDiagnostics") + "\ninternal IEnumerator Initialize(int preW, int preH, bool preFlip) {\n"
            + "var setupSw = Stopwatch.StartNew(); var conductor = new SetupConductor();\n"
            + string.Join("\n", phases.Skip(first).Take(last - first + 1)) + "\n}\n"
            + "internal void ExitSnapshot() {\n" + string.Join("\n", teardown.Skip(begin).Take(end - begin + 1)) + "\n}\n}\n}";
    }

    private const string Boundary = """
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Reflection;
using System.Linq;
using System.Diagnostics;
using UnityEngine;
namespace SpectreReplay.Ui { internal static class Loc { internal static string T(string key) => key; } }
namespace SpectreReplay.Features.VideoRender {
internal sealed class SetupThread {
    public SetupThread(Action run) { }
    public bool IsBackground, IsAlive; public string Name;
    public void Start() { } // No process pump is run by this graphics/process-boundary test.
}
internal sealed class SetupConductor { internal sealed class Song { internal float pitch = 1; } internal Song song = new(); }
internal static class LocalizationManager { internal static string GetLocalizedText(string key) => key; }
internal static class EncoderCatalog {
    internal static bool WaitUntilLoaded(string exe) => true;
    internal static bool Supports(string exe, string name) => true;
}
internal sealed partial class VideoEncoder : IDisposable {
    private object pipe; private SetupThread pump;
    internal bool ActiveAfterDispose, Disposed;
    internal static bool FailNextSpawn;
    internal static readonly List<VideoEncoder> Created = new();
    internal const double PreStartWaitSeconds = 5;
    internal static PreStartFailureReason ClassifyPreStartFailure(Exception e) => PreStartFailureReason.Generic;
    internal static string PreStartFailureLocalizationKey(PreStartFailureReason reason) => reason.ToString();
    internal bool HasActiveWorker => ActiveAfterDispose;
    internal int ActualCapacity => queue?.BoundedCapacity ?? 0;
    internal void Remember() => Created.Add(this);
    public void Dispose() { Disposed = true; queue?.Dispose(); }
    private Codec WaitForCodec() => Codec.X264;
    private string PixelFormat() => "rgba";
    private string RowFilter() => "null";
    private string EncoderArguments() => "-c:v libx264";
    private string TargetFormat() => "yuv420p";
    private static string Quote(string value) => value;
    private object Spawn(string args, bool redirectInput) {
        Remember();
        if (FailNextSpawn) { FailNextSpawn = false; throw new InvalidOperationException("controlled spawn failure"); }
        return new object();
    }
    private void PumpLoop() { }
}
internal sealed class VideoAudioTrack { public VideoAudioTrack(string path,int fps) { } internal bool Dead; internal int SampleRate=48000, Channels=2; }
internal sealed class SetupOptions {
    internal int Surface, Width=32, Height=24, Quality, QualityTier, Codec, RateControl, Crf=20, Cqp=23, Bitrate, Preset;
    internal bool Bga, Cursor, Master; internal IReadOnlyList<string> OverlayExcludeTypes;
}
internal sealed partial class VideoRenderJob : IDisposable {
    internal SetupOptions options;
    internal VideoFrameSource frames; internal VideoEncoder encoder;
    private readonly EncoderPreStartOwnership<VideoEncoder> encoderOwnership = new();
    private readonly RenderBackpressureTiming backpressureTiming = new();
    private SetupThread _encoderPreStart; private Exception _encoderPreStartError;
    internal bool cancelRequested, tenBit, hdr10;
    internal string Error;
    private string encoderPath="controlled", rawVideoPath="controlled.mp4", outputPath="controlled.mp4", wavPath="controlled.wav";
    private int fps=60, outputFps=60;
    private byte[] blackout;
    private VideoAudioTrack mixdown;
    private VideoEncoder.OutContainer container = VideoEncoder.OutContainer.Mp4;
    private VideoEncoder.HardwareBackend hardware = VideoEncoder.HardwareBackend.Cpu;
    private sealed class Data { public IReadOnlyList<SpectreReplay.Features.Replay.CursorSample> CursorTrack; }
    private Data data;
    private static void LogTiming(string name,string detail="") { }
    private static void CheckDiskBudget(params object[] args) { }
    private void NotifyFailed(string message) => Error=message;
    private void NotifyCanceled() => Error="canceled";
    private void NotifyAudioFailed() => Error="audio";
    internal void Prestart(int w,int h,bool flip) {
        var enc = new VideoEncoder(encoderPath,rawVideoPath,outputPath,w,h,outputFps,
            VideoEncoder.Quality.Balanced,0,flip,container,(VideoEncoder.VideoCodec)options.Codec,
            hardware:hardware,tenBit:tenBit,hdr10:hdr10,master:options.Master);
        encoderOwnership.TryRegister(enc); enc.Begin(); encoderOwnership.TryPublish(enc);
    }
    internal int BlackoutBytes => blackout.Length;
    internal int ActualSpareLimit {
        get { var pool=typeof(VideoFrameSource).GetField("buffers",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(frames);
            return (int)typeof(FrameBufferOwnership).GetField("spareLimit",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(pool); }
    }
    public void Dispose() { frames?.Dispose(); encoder?.Dispose(); }
}
}
""";

    private const string Fixture = """
using System;
using System.Collections.Generic;
using SpectreReplay.Features.VideoRender;
using UnityEngine;
using UnityEngine.Rendering;
public static class RenderRepairFixture_PipelineSetup {
    static void Check(List<string> r,bool ok,string label) => r.Add((ok ? "✓ " : "✗ ")+label);
    public static string[] Run() {
        var r=new List<string>(); bool normal=true, resized=true, snapshots=true;
        foreach (bool screen in new[] { false,true })
        foreach (int format in new[] { 4,8,16 }) // 16 denotes HDR half-float, still 8 bytes/pixel.
        foreach (bool resize in new[] { false,true }) {
            Screen.width=32; Screen.height=24;
            AsyncGPUReadback.Reset();
            var opts=new SetupOptions { Surface=screen?1:0, Width=32, Height=24, Codec=format==16?1:0 };
            using var job=new VideoRenderJob { options=opts, tenBit=format!=4, hdr10=format==16 && !screen };
            job.Prestart(32,24,!screen);
            var old=VideoEncoder.Created[VideoEncoder.Created.Count-1];
            if(resize) { if(screen) Screen.width=40; else opts.Width=40; }
            var init=job.Initialize(32,24,!screen);
            while(init.MoveNext()) { }
            int w=resize?40:32; var b=job.frames.Budget;
            bool aligned=job.Error==null && b.Width==w && b.Height==24
                && b.FrameBytes==w*24*(format==4?4:8) && b.Hdr10==(format==16 && !screen)
                && job.BlackoutBytes==b.FrameBytes
                && job.encoder.Budget.Width==w && job.encoder.Budget.Height==24
                && job.encoder.Budget.FrameBytes==b.FrameBytes && job.encoder.Budget.ScratchBytes==b.ScratchBytes
                && job.encoder.ActualCapacity==b.QueueCapacity && job.ActualSpareLimit==b.SpareCapacity;
            if(resize) resized &= aligned && old.Disposed && !ReferenceEquals(old,job.encoder);
            else normal &= aligned && !old.Disposed && ReferenceEquals(old,job.encoder);
            job.frames.Grab(0,null);
            AsyncGPUReadback.Complete(0,0x71,length:b.FrameBytes);
            string live=job.PipelineDiagnostics();
            job.ExitSnapshot();
            string exit=VideoRender.Current.PipelineSummary;
            snapshots &= live.Contains(b.ToString()) && live.Contains("readback_fifo_pending=1")
                && live.Contains("readback={n=1") && live.Contains("copy={n=1")
                && exit.Contains("readback_fifo_pending=1")
                && exit.Contains("scope=teardown_snapshot; incomplete_operations=excluded");
            job.Dispose(); // The persisted snapshot must not depend on surviving resource references.
            snapshots &= VideoRender.Current.PipelineSummary==exit;
        }
        Check(r,normal,"AP10 真实帧源/编码器构造与 Phases 初始化配置实际队列和池容量");
        Check(r,resized,"AP11 真实 Phases 尺寸重建后预算/黑帧/队列/池一致并释放旧编码器");
        Check(r,snapshots,"AP12 真实回读计时与未交付 FIFO 数经诊断/退出快照保存");
        bool mismatch=true;
        foreach(int kind in new[] { 0,1,2,3 }) {
            using var job=new VideoRenderJob { options=new SetupOptions { Codec=1 }, tenBit=kind==3 };
            // Same byte length does not imply matching width/height or matching HDR representation.
            job.Prestart(kind==0?24:32,kind==0?32:24,true);
            if(kind==1) job.tenBit=true;
            if(kind==2) { job.tenBit=true; job.hdr10=true; }
            if(kind==3) job.hdr10=true;
            bool rejected=false;
            try { var init=job.Initialize(32,24,true); while(init.MoveNext()) { } }
            catch(InvalidOperationException e) { rejected=e.Message.Contains("budgets do not match")
                && e.Message.Contains("size=") && e.Message.Contains("hdr="); }
            mismatch &= rejected;
        }
        Check(r,mismatch,"AP13 真实初始化守卫拒绝等字节但尺寸/格式/HDR 不符的编码器并报告身份");
        bool activeRejected=false;
        using(var job=new VideoRenderJob { options=new SetupOptions() }) {
            job.Prestart(32,24,true);
            var old=VideoEncoder.Created[VideoEncoder.Created.Count-1];
            old.ActiveAfterDispose=true;
            int before=VideoEncoder.Created.Count;
            job.options.Width=40;
            try { var init=job.Initialize(32,24,true); while(init.MoveNext()) { } }
            catch(VideoEncoder.PreStartException e) { activeRejected=e.Message.Contains("previous worker remains active")
                && old.Disposed && ReferenceEquals(job.encoder,old) && VideoEncoder.Created.Count==before; }
        }
        Check(r,activeRejected,"AP15 真实尺寸重建在旧 worker 仍活跃时拒绝开启替代编码器并保留旧引用");
        return r.ToArray();
    }
}
""";
}
