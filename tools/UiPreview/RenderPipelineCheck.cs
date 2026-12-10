using System;

namespace UiPreview;

// 执行真实容量/计时/缓冲池源码；真实帧源回调接线另由 ReadbackLifetimeCheck 执行。
internal static class RenderPipelineCheck
{
    internal static int Run()
    {
        string Source(string file) => SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Pipeline/" + file + ".cs");
        int fail = RenderRepairCheck.RunFixture("RenderPipeline", Source("RenderPipelineBudget"),
            Source("RenderStageTiming"), Source("FrameBufferOwnership"), Fixture);
        string encoder = Source("VideoEncoder"), job = Source("VideoRenderJob"), facade = Source("VideoRender");
        bool wired = encoder.Contains("QueueCapacity = Budget.QueueCapacity;")
            && encoder.Contains("new byte[(int)Budget.ScratchBytes]")
            && encoder.Contains("PipeWriteTiming.Record(writeStarted, Stopwatch.GetTimestamp());")
            && job.Contains("frames.SetSparePoolLimit(frames.Budget.SpareCapacity);")
            && job.Contains("WaitForBackpressure(true)")
            && job.Contains("VideoRender.Current.PipelineSummary = PipelineDiagnostics()")
            && job.Contains("scope=teardown_snapshot; incomplete_operations=excluded")
            && !job.Contains("render pipeline final:")
            && facade.Contains("Job?.PipelineDiagnostics() ?? Current.PipelineSummary");
        Console.WriteLine("    " + (wired ? "✓ " : "✗ ") + "AP08 源码接线检查：编码/作业/诊断入口使用统一预算和分段计时");
        return fail + (wired ? 0 : 1);
    }

    private const string Fixture = """
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System.Globalization;
using SpectreReplay.Features.VideoRender;
public static class RenderRepairFixture_RenderPipeline
{
    static void Check(List<string> r, bool ok, string label) => r.Add((ok ? "✓ " : "✗ ") + label);
    public static string[] Run()
    {
        var r = new List<string>();
        bool matrix = true;
        foreach (var size in new[] { (1920,1080,6), (2560,1440,4), (3840,2160,3) })
        foreach (var format in new[] { (4,false), (8,false), (8,true) })
        {
            var b = RenderPipelineBudget.Create(size.Item1, size.Item2, format.Item1, format.Item2);
            matrix &= b.FrameBytes == (long)size.Item1 * size.Item2 * format.Item1
                && b.MaxInFlight == (format.Item1 == 8 ? Math.Max(2, size.Item3-1) : size.Item3)
                && b.QueueCapacity >= 2 && b.QueueCapacity <= 64 && b.SpareCapacity >= 1
                && b.ScratchBytes == (format.Item2 ? (long)size.Item1 * size.Item2 * 12 : 0)
                && b.PlannedBytes == (b.MaxInFlight+b.QueueCapacity+b.SpareCapacity+4L)*b.FrameBytes+b.ScratchBytes
                && b.PlannedBytes <= b.LimitBytes && b.LimitBytes == b.TargetBytes;
        }
        Check(r, matrix, "AP01 分辨率/位深/HDR 矩阵的全部容量共同满足预算而非分别限容");
        int rejected = 0;
        foreach (var invalid in new[] { (0,1,4,false), (1,-1,4,false), (1,1,3,false),
            (1,1,4,true), (int.MaxValue,int.MaxValue,8,false), (20000,10000,8,true) })
        {
            try { RenderPipelineBudget.Create(invalid.Item1,invalid.Item2,invalid.Item3,invalid.Item4); }
            catch (Exception e) when (e is ArgumentOutOfRangeException || e is OverflowException) { rejected++; }
        }
        Check(r, rejected == 6, "AP02 非法尺寸/格式与帧或 HDR scratch 溢出在分配前拒绝");
        var huge = RenderPipelineBudget.Create(7680,4320,8,true);
        Check(r, huge.LimitBytes > huge.TargetBytes && huge.PlannedBytes <= huge.LimitBytes
            && huge.QueueCapacity == 2 && huge.SpareCapacity == 1 && huge.ToString().Contains("minimum_raised=True"),
            "AP03 超大帧的最小工作集显式上报提高上限且仍有界");
        var timing = new RenderStageTiming();
        using var start = new ManualResetEventSlim(false);
        using var recorded = new ManualResetEventSlim(false);
        using var firstSnapshot = new ManualResetEventSlim(false);
        var writers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            start.Wait();
            timing.Record(0, Stopwatch.Frequency);
            recorded.Set();
            firstSnapshot.Wait();
            for (int i = 1; i < 20000; i++) timing.Record(0, Stopwatch.Frequency);
        })).ToArray();
        start.Set();
        recorded.Wait();
        var partial = timing.Capture();
        bool snapshotsConsistent = partial.Samples > 0 && partial.Samples < 160000
            && partial.TotalTicks == partial.Samples * Stopwatch.Frequency
            && partial.MaxTicks == Stopwatch.Frequency;
        firstSnapshot.Set();
        do
        {
            var snapshot = timing.Capture();
            snapshotsConsistent &= snapshot.TotalTicks == snapshot.Samples * Stopwatch.Frequency
                && (snapshot.Samples == 0 || snapshot.MaxTicks == Stopwatch.Frequency);
            // Exercise the actual diagnostic formatter too, not just Capture().
            string[] parts = timing.ToString().Split(", ");
            long shownCount = long.Parse(parts[0].Substring(2), CultureInfo.InvariantCulture);
            double shownTotal = double.Parse(parts[1].Substring("total_ms=".Length), CultureInfo.InvariantCulture);
            snapshotsConsistent &= Math.Abs(shownTotal - shownCount * 1000.0) < .001;
        } while (writers.Any(task => !task.IsCompleted));
        Task.WaitAll(writers);
        var finalTiming = timing.Capture();
        timing.Record(0, 2 * Stopwatch.Frequency);
        bool immutable = finalTiming.Samples == 160000 && timing.Capture().Samples == 160001
            && finalTiming.TotalTicks == 160000L * Stopwatch.Frequency;
        Check(r, snapshotsConsistent && finalTiming.Samples == 160000
            && immutable
            && finalTiming.TotalTicks == finalTiming.Samples * Stopwatch.Frequency
            && finalTiming.MaxTicks == Stopwatch.Frequency,
            "AP04 并发写入期间的每个诊断快照均为同一时点的计数/总量/最大值");
        var wait = new RenderBackpressureTiming();
        long f = Stopwatch.Frequency;
        wait.Begin(false,0); wait.Begin(false,f); wait.Begin(true,2*f);
        wait.Begin(true,3*f); wait.End(5*f); wait.End(6*f);
        Check(r, wait.Readback.Samples == 1 && wait.Encoder.Samples == 1
            && Math.Abs(wait.Readback.TotalMilliseconds-2000)<.001 && Math.Abs(wait.Encoder.TotalMilliseconds-3000)<.001,
            "AP05 背压跨帧轮询不重置起点、切换归因和重复结束不重计");
        var pool = new FrameBufferOwnership(8);
        var arrays = new List<byte[]>();
        for(int i=0;i<6;i++) { pool.TryRentForReadback(8,out var pixels); arrays.Add(pixels); }
        foreach(var pixels in arrays) pool.Recycle(pixels);
        pool.SetSparePoolLimit(1);
        var spares = (Queue<byte[]>)typeof(FrameBufferOwnership).GetField("spares",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(pool);
        Check(r, spares.Count == 1, "AP07 空闲缓冲上限确实可缩小并释放超额引用");
        pool.Dispose();
        return r.ToArray();
    }
}
""";
}
