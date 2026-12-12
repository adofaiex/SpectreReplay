using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SpectreReplay.Features.VideoRender;

// ffmpeg 管道编码器：主线程只入队帧数据，stdin 写入在后台线程完成；
// 帧队列有界形成反压 —— 编码跟不上时渲染自然等待，不影响成片时间轴。
internal sealed class VideoEncoder : IDisposable
{
    // 速度/画质档：只决定 preset 与码率系数，不决定后端。
    // 后端由 HardwareBackend 单独决定，避免旧版 Quality.CpuOnly 那种
    // 「一个枚举同时表达后端和速度」的歧义。
    internal enum Quality { Balanced = 0, Fastest = 1, Sharpest = 2 }

    // 硬件后端：Auto 按能力回退，Cpu 强制软件编码。
    // QSV/AMF 由 EncoderCatalog + preflight 选择；AV1 在 2A-3 接入。
    internal enum HardwareBackend { Auto = 0, Nvenc = 1, Qsv = 2, Amf = 3, Cpu = 4 }

    // 视频编码：H.264 是默认（旧成片/播放器兼容性最好），H.265 是可选的
    // 高压缩比路径，AV1 为第二批新增。WebM 容器会无视这个值，固定 VP9。
    internal enum VideoCodec { H264 = 0, H265 = 1, Av1 = 2 }

    // 码率控制：ABR = 目标码率；CRF = 恒定质量；CQP = 恒定量化；
    // CBR = 恒定码率。x264/x265 全支持；NVENC 用 -cq/-qp/-rc 映射；
    // VP9 只支持 ABR/CRF，其余退回 ABR。
    internal enum RateControlMode { Abr = 0, Crf = 1, Cqp = 2, Cbr = 3 }

    // 输出容器。webm 只认 VP8/VP9 视频 + Vorbis/Opus 音频，走 libvpx-vp9 重编码；
    // 其余容器沿用 H.264（NVENC 探测可用时）+ AAC。
    internal enum OutContainer { Mp4 = 0, Mkv = 1, WebM = 2, Mov = 3 }

    internal enum PreStartFailureReason
    {
        EncoderCatalogUnavailable,
        HardwarePreflightTimeout,
        NoAv1Encoder,
        MasterUnavailable,
        PreStartWaitTimeout,
        Generic
    }

    internal sealed class PreStartException : InvalidOperationException
    {
        internal PreStartFailureReason Reason { get; }

        internal PreStartException(PreStartFailureReason reason, string message, Exception inner = null)
            : base(message, inner)
            => Reason = reason;
    }

    internal static PreStartFailureReason ClassifyPreStartFailure(Exception error)
        => error is PreStartException typed ? typed.Reason : PreStartFailureReason.Generic;

    internal static string PreStartFailureLocalizationKey(PreStartFailureReason reason) => reason switch
    {
        PreStartFailureReason.EncoderCatalogUnavailable => "rendervideo.encoder_catalog_unavailable",
        PreStartFailureReason.HardwarePreflightTimeout => "rendervideo.av1_preflight_timeout",
        PreStartFailureReason.NoAv1Encoder => "rendervideo.av1_unavailable",
        PreStartFailureReason.MasterUnavailable => "render.master.unavailable",
        PreStartFailureReason.PreStartWaitTimeout => "rendervideo.encoder_prestart_timeout",
        _ => "rendervideo.encoder_prestart_failed",
    };

    internal static string ExtensionOf(OutContainer c) => c switch
    {
        OutContainer.Mkv => ".mkv",
        OutContainer.WebM => ".webm",
        OutContainer.Mov => ".mov",
        _ => ".mp4",
    };

    private sealed class PendingFrame
    {
        public byte[] Data;
        public int Length;
        public int Repeat;
        public Action<byte[]> Recycle;
    }

    private const int ProbeRetryMs = 30_000;
    // 冷目录等待最多 16s，唯一硬件候选再等最多 16s，余量留给进程创建。
    internal const double PreStartWaitSeconds = 40.0;
    private static readonly object ProbeLock = new object();
    // 异步探测状态：UI 调 DescribeEncoder 时如果还没探测过，先起后台线程，
    // 本帧返回 null（退回软件编码）不让 OnGUI 卡住。探测完后下一帧走缓存。
    // 缓存键是 exe|encoderName；值：-1 未知/探测中，0 不可用，1 可用。
    private static readonly Dictionary<string, int> encoderProbeCache =
        new Dictionary<string, int>(StringComparer.Ordinal);
    private static readonly HashSet<string> encoderProbing =
        new HashSet<string>(StringComparer.Ordinal);
    // File.Exists 定位缓存（调用方均在主线程）：具体路径是正结果直接复用；
    // "ffmpeg" 是 PATH 回退的负结果，进冷却期
    private static string locatedEncoder;
    private static int locateFailTick = int.MinValue;

    // 负缓存是否仍在冷却期（TickCount 差值按无符号比较，回绕安全）
    private static bool Cooling(int failTick)
        => failTick != int.MinValue && (uint)(Environment.TickCount - failTick) < (uint)ProbeRetryMs;

    private readonly string exePath;
    private readonly string rawVideoPath;
    private readonly string finalVideoPath;
    private readonly int width;
    private readonly int height;
    private readonly int fps;
    private readonly Quality quality;
    private readonly int qualityTier;
    private readonly bool flipRows;
    private readonly OutContainer container;
    private readonly int bytesPerPixel;
    private readonly bool hdr10;
    private readonly bool master;
    private readonly VideoCodec videoCodec;
    private readonly HardwareBackend hardware;
    private readonly RateControlMode rateControl;
    private readonly int crf;
    private readonly int cqp;
    private readonly int bitrateMbps;
    private readonly int preset;
    private Codec? selectedCodec;
    internal bool UsingHardware => selectedCodec.HasValue && IsHardwareCodec(selectedCodec.Value);
    internal string ActualEncoder => selectedCodec.HasValue ? EncoderName(selectedCodec.Value) : null;

    private static bool IsHardwareCodec(Codec codec)
        => codec >= Codec.NvencH264 && codec <= Codec.AmfAv1;

    // TearDown/延迟清理与 FinishVideo/Dispose 可并发读取；引用发布与撤销必须可见。
    private volatile Process pipe;
    private BlockingCollection<PendingFrame> queue;
    private volatile Thread pump;
    // **必须 volatile**：泵线程写、主线程在 Submit 里读。非 volatile 时主线程
    // 可能一直读到缓存里的 null，于是一个已经死掉的泵还会被继续 Submit
    // （虽然 pipe.HasExited 与队列 CompleteAdding 最终会兜住，但那已经是
    // 又等了一个 SubmitStallTimeoutMs=120s 之后的事）。
    private volatile Exception pumpFailure;
    // ffmpeg 的真实失败原因只出现在 stderr（未知编码器/参数不支持/文件被占用）。
    // 泵线程与主线程都可能读取，追加加锁、只保留尾部若干行。
    private StringBuilder pipeStderr;
    private readonly object stderrLock = new object();

    // 与帧源按同一组实际尺寸/格式计算，不再单独给队列分配 256 MiB。
    internal int QueueCapacity { get; private set; }
    internal RenderPipelineBudget Budget { get; }
    internal readonly RenderStageTiming PipeWriteTiming = new RenderStageTiming();
    private long observedQueuePeak;
    internal long ObservedQueuePeak => Interlocked.Read(ref observedQueuePeak);

    // 读取本地快照，避免另一线程在 null 检查与属性访问之间撤销字段。
    // Process.HasExited 在 Dispose/无关联进程时会抛 InvalidOperationException；
    // 这表示本对象已没有可等待的进程。其它异常保持“仍活跃”，避免不确定时提前删临时目录。
    internal bool HasActiveWorker
    {
        get
        {
            Thread activePump = pump;
            if (activePump != null)
            {
                try
                {
                    if (activePump.IsAlive) return true;
                }
                catch
                {
                    return true;
                }
            }

            Process activePipe = pipe;
            if (activePipe == null) return false;
            try
            {
                return !activePipe.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    internal VideoEncoder(string exePath, string rawVideoPath, string finalVideoPath,
        int width, int height, int fps, Quality quality, int qualityTier, bool flipRows,
        OutContainer container = OutContainer.Mp4,
        VideoCodec videoCodec = VideoCodec.H264, RateControlMode rateControl = RateControlMode.Abr,
        int crf = 20, int cqp = 23, int bitrateMbps = 0, int preset = 0,
        HardwareBackend hardware = HardwareBackend.Auto, bool tenBit = false, bool hdr10 = false,
        bool master = false)
    {
        this.master = master;
        this.exePath = exePath;
        this.rawVideoPath = rawVideoPath;
        this.finalVideoPath = finalVideoPath;
        this.width = width;
        this.height = height;
        this.fps = Math.Max(1, fps);
        this.quality = quality;
        this.qualityTier = Math.Max(0, Math.Min(3, qualityTier));
        this.flipRows = flipRows;
        this.container = master ? OutContainer.Mov : container;
        this.hdr10 = !master && RenderOutputPolicy.Hdr10Enabled(hdr10, 0, (int)videoCodec, (int)container);
        this.bytesPerPixel = (tenBit || this.hdr10) ? 8 : 4;
        Budget = RenderPipelineBudget.Create(width, height, bytesPerPixel, this.hdr10);
        this.videoCodec = videoCodec;
        this.hardware = hardware;
        this.rateControl = rateControl;
        this.crf = Math.Max(0, Math.Min(51, crf));
        this.cqp = Math.Max(0, Math.Min(51, cqp));
        this.bitrateMbps = Math.Max(0, Math.Min(160, bitrateMbps));
        this.preset = Math.Max(0, Math.Min(10, preset));
    }

    // 依次探测模组目录、游戏根目录；找不到再交给系统 PATH（结果缓存，见 locatedEncoder）
    internal static string LocateEncoder()
    {
        if (locatedEncoder != null)
        {
            bool cachedNegative = locatedEncoder == "ffmpeg";
            if (!cachedNegative || Cooling(locateFailTick))
                return locatedEncoder;
        }
        try
        {
            string modDir = Main.Loader.Path;
            string gameRoot = Path.GetFullPath(Path.Combine(modDir, "..", ".."));
            string[] candidates =
            {
                Path.Combine(modDir, "ffmpeg.exe"),
                Path.Combine(gameRoot, "ffmpeg.exe")
            };
            foreach (string candidate in candidates)
                if (File.Exists(candidate) && VerifyEncoder(candidate))
                {
                    locatedEncoder = candidate;
                    return locatedEncoder;
                }
        }
        catch (Exception ex)
        {
            Debug.Log("[SpectreReplay] encoder locate failed: " + ex.Message);
        }
        locatedEncoder = "ffmpeg";
        locateFailTick = Environment.TickCount;
        return locatedEncoder;
    }

    // ── 启动前能力校验（2026-11-02 审计）────────────────────────────
    // File.Exists 只证明文件在，不证明能跑：坏 ffmpeg（缺 DLL、架构不符、
    // 损坏）会被选定为编码器，直到重开关卡、劫持相机之后才在渲染中途失败
    // ——用户白等一场。VerifyEncoder 跑一次 `-version`（成本 <100ms），
    // 成功永久缓存；失败按 Cooling 模式 30s 冷却重试（用户装好 ffmpeg 不
    // 用重启游戏）。输出必须排空（与 EncoderStateFor 同理），否则坏 ffmpeg
    // 的错误刷屏会把管道写满，探测自己先死锁。
    private static readonly Dictionary<string, bool> verifyCache = new Dictionary<string, bool>();
    private static readonly Dictionary<string, int> verifyFailTick = new Dictionary<string, int>();

    internal static bool VerifyEncoder(string exe)
    {
        lock (ProbeLock)
        {
            if (verifyCache.TryGetValue(exe, out bool ok) && ok)
                return true;
            if (verifyFailTick.TryGetValue(exe, out int failTick) && Cooling(failTick))
                return false;
            bool works = false;
            try
            {
                var info = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "-version",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };
                using (Process p = Process.Start(info))
                {
                    if (p != null)
                    {
                        // 两个管道都必须异步排空：-version 输出很小，但坏 ffmpeg
                        // 报的错（缺 DLL 提示、堆栈）可能不小——同步读会顺序死锁，
                        // 不读会撑满缓冲区把进程卡死。
                        p.ErrorDataReceived += (_, e) => { };
                        p.OutputDataReceived += (_, e) => { };
                        p.BeginErrorReadLine();
                        p.BeginOutputReadLine();
                        // 15 秒而非 5 秒：spawn 本身在这台机器上就要 ~5 秒
                        // （145MB 的 ffmpeg + 系统盘拥挤 + 杀软扫描），5 秒超时
                        // 会在 ffmpeg 还没起跑时就把它杀掉——2026-11-07 实测
                        // 每次渲染都被误判，永远回退 CPU 编码拖累帧率。
                        if (p.WaitForExit(15000))
                            works = p.ExitCode == 0;
                        else
                        {
                            try { p.Kill(); } catch { }
                            try { p.WaitForExit(2000); } catch { }
                        }
                    }
                }
            }
            catch
            {
                works = false;
            }
            verifyCache[exe] = works;
            verifyFailTick[exe] = works ? 0 : Environment.TickCount;
            if (!works)
                Debug.Log("[SpectreReplay] encoder 存在但无法执行（缺 DLL/架构不符/损坏），已跳过: " + exe);
            return works;
        }
    }

    internal enum ProbeState { Pending, Ready, Failed }

    // 单次引用发布：OnGUI/开始按钮只读，不取得 ProbeLock，也不触发文件/进程 IO。
    internal sealed class ProbeSnapshot
    {
        internal readonly ProbeState State;
        internal readonly string Path;
        internal readonly string Encoder;
        internal ProbeSnapshot(ProbeState state, string path, string encoder)
        { State = state; Path = path; Encoder = encoder; }
    }

    private static volatile ProbeSnapshot probeSnapshot = new ProbeSnapshot(ProbeState.Pending, null, "…");
    internal static ProbeSnapshot ReadProbeSnapshot() => probeSnapshot;
    private static volatile int lastWarmUpTick = int.MinValue;
    private static string lastWarmUpKey;
    private static int warmUpActive;

    internal static void WarmUp(bool forConversion = false, bool? masterOverride = null)
    {
        if (!SpectreReplay.Settings.RenderOn && !forConversion) return;
        bool master = !forConversion && (masterOverride ?? SpectreReplay.Settings.RenderOutputProfile == 1);
        // 设置快照只在主线程取；后台不读 Unity API。设置改变不受旧设置的冷却阻挡。
        var container = (OutContainer)Mathf.Clamp(SpectreReplay.Settings.RenderOutputFormat, 0, 3);
        var codec = (VideoCodec)Mathf.Clamp(SpectreReplay.Settings.RenderVideoCodec, 0, 2);
        var hardware = (HardwareBackend)Mathf.Clamp(SpectreReplay.Settings.RenderHardware, 0, 4);
        bool tenBit = SpectreReplay.Settings.Render10Bit;
        int surface = !forConversion && SpectreReplay.Settings.RenderBga ? 0 : SpectreReplay.Settings.RenderCaptureMode;
        bool hdr = RenderOutputPolicy.Hdr10Enabled(SpectreReplay.Settings.RenderHdr10,
            surface, (int)codec, (int)container);
        string key = container + "|" + codec + "|" + hardware + "|" + tenBit + "|" + hdr + "|" + master;
        if (key == lastWarmUpKey && Cooling(lastWarmUpTick)) return;
        if (Interlocked.CompareExchange(ref warmUpActive, 1, 0) != 0) return;
        lastWarmUpKey = key;
        lastWarmUpTick = Environment.TickCount;
        ProbeSnapshot previous = probeSnapshot;
        // 已验证路径在刷新期间仍可启动（尤其 CPU 自动重试），不能每 30s 制造一次假性未就绪。
        probeSnapshot = new ProbeSnapshot(previous.State == ProbeState.Ready ? ProbeState.Ready : ProbeState.Pending,
            previous.Path, "…");
        try
        {
            bool queued = ThreadPool.QueueUserWorkItem(_ =>
            {
                string exe = null;
                try
                {
                    exe = LocateEncoder();
                    if (!VerifyEncoder(exe))
                    {
                        probeSnapshot = new ProbeSnapshot(ProbeState.Failed, exe, "—");
                        return;
                    }
                    EncoderCatalog.EnsureLoaded(exe);
                    string name = DescribeEncoder(container, codec, hardware, tenBit, hdr, master);
                    probeSnapshot = new ProbeSnapshot(ProbeState.Ready, exe, name);
                    // 待目录/硬件探测落定后刷新描述；至少间隔 1s，不能每个 OnGUI 起一条线程。
                    if (name == "…") lastWarmUpTick = unchecked(Environment.TickCount - (ProbeRetryMs - 1000));
                }
                catch (Exception ex)
                {
                    probeSnapshot = new ProbeSnapshot(ProbeState.Failed, exe, "—");
                    Debug.LogWarning("[SpectreReplay] encoder warm-up failed: " + ex.Message);
                }
                finally
                {
                    Volatile.Write(ref warmUpActive, 0);
                }
            });
            if (!queued) throw new InvalidOperationException("encoder warm-up could not be queued");
        }
        catch
        {
            probeSnapshot = new ProbeSnapshot(ProbeState.Failed, previous.Path, "—");
            Volatile.Write(ref warmUpActive, 0);
        }
    }

    internal void Begin()
    {
        if (master)
        {
            if (!EncoderCatalog.WaitUntilLoaded(exePath)
                || !EncoderCatalog.Supports(exePath, "prores_ks") || !EncoderCatalog.Supports(exePath, "pcm_s24le"))
                throw new PreStartException(PreStartFailureReason.MasterUnavailable,
                    "Editing master requires prores_ks and pcm_s24le");
            selectedCodec = Codec.ProRes;
        }
        else
        {
            if (videoCodec == VideoCodec.Av1 && container != OutContainer.WebM
                && container != OutContainer.Mov && !hdr10 && !EncoderCatalog.WaitUntilLoaded(exePath))
                throw new PreStartException(PreStartFailureReason.EncoderCatalogUnavailable,
                    "ffmpeg encoder catalog unavailable; cannot select AV1");
            // 固定本次实际编码器；重试依据这个结果，不能再读会变动的 Settings。
            selectedCodec = WaitForCodec();
        }
        string args = "-y -f rawvideo -pixel_format " + PixelFormat()
            + " -video_size " + width + "x" + height
            + " -framerate " + fps
            + " -i - -an -vf " + Quote(RowFilter())
            + " " + EncoderArguments()
            + " -pix_fmt " + TargetFormat() + " "
            + (hdr10
                ? "-colorspace bt2020nc -color_primaries bt2020 -color_trc smpte2084 "
                : "-colorspace bt709 -color_primaries bt709 -color_trc bt709 ")
            + Quote(rawVideoPath);
        pipe = Spawn(args, redirectInput: true);
        QueueCapacity = Budget.QueueCapacity;
        queue = new BlockingCollection<PendingFrame>(QueueCapacity);
        pumpFailure = null;
        pump = new Thread(PumpLoop)
        {
            IsBackground = true,
            Name = "SpectreReplay.VideoEncoderPipe"
        };
        pump.Start();
    }

    // 仅在后台预启动等待；硬件 AV1 是唯一候选时，pending 不是「没有软件 AV1」。
    private Codec WaitForCodec()
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try { return ResolveCodec(container, videoCodec, hardware, bytesPerPixel == 8, hdr10, exePath); }
            catch (EncoderPendingException)
            {
                if (clock.ElapsedMilliseconds >= 16_000)
                    throw new PreStartException(PreStartFailureReason.HardwarePreflightTimeout,
                        "ffmpeg AV1 hardware encoder preflight timed out");
                Thread.Sleep(10);
            }
        }
    }

    // 单次零等待入队。false 时所有权仍在调用方，协程必须让出再重试同一帧；
    // 成功后才由泵负责回收。看门狗计真实连续阻塞时间，不随帧率/轮询次数改变。
    private const int SubmitStallTimeoutMs = 120_000;
    private Stopwatch submitStallClock;

    internal bool TrySubmit(byte[] data, int length, int repeat, Action<byte[]> recycle, Func<bool> canceled)
    {
        if (canceled != null && canceled())
            throw new OperationCanceledException("canceled");
        if (pipe == null || pipe.HasExited)
            throw new InvalidOperationException("encoder process exited unexpectedly" + StderrSuffix());
        if (pumpFailure != null)
            throw new InvalidOperationException("encoder pump failed" + StderrSuffix(), pumpFailure);
        var frame = new PendingFrame
        {
            Data = data,
            Length = length,
            Repeat = Math.Max(1, repeat),
            Recycle = recycle
        };
        if (queue.TryAdd(frame, 0))
        {
            // 泵可以同时取走帧，因此这里记录的是观测峰值，不冒充精确队列水位。
            RenderStageTiming.ObserveMaximum(ref observedQueuePeak, queue.Count);
            submitStallClock = null;
            return true;
        }
        if (submitStallClock == null) submitStallClock = Stopwatch.StartNew();
        if (submitStallClock.ElapsedMilliseconds >= SubmitStallTimeoutMs)
            throw new TimeoutException("encoder stalled: frame queue full for "
                + (SubmitStallTimeoutMs / 1000) + "s (ffmpeg stopped consuming stdin?)");
        return false;
    }

    // 关闭管道收尾：等待写线程排空并让 ffmpeg 正常退出。
    // cancelRequested 只由主线程提供；这里轮询它，不在主线程 Join。
    internal void FinishVideo(Func<bool> canceled = null, TimeSpan? timeout = null)
    {
        if (pipe == null)
            return;
        queue.CompleteAdding();
        TimeSpan drainLimit = timeout ?? TimeSpan.FromMinutes(10);
        if (!JoinPump(drainLimit, canceled))
        {
            TerminateProcessAndDrainQueue();
            if (canceled != null && canceled())
                throw new OperationCanceledException("video encode canceled while draining");
            throw new InvalidOperationException("video encode stalled while draining (timeout)");
        }
        if (canceled != null && canceled())
        {
            TerminateProcessAndDrainQueue();
            throw new OperationCanceledException("video encode canceled");
        }
        if (pumpFailure != null)
            throw new InvalidOperationException("encoder pump failed" + StderrSuffix(), pumpFailure);
        pipe.StandardInput.Close();
        // 收尾只剩尾部 GOP flush + trailer；轮询等待既保持主线程非阻塞，
        // 也让取消能在 ffmpeg 不主动退出时有界杀掉子进程。
        CancellableWaitResult processResult = CancellableWait.Wait(
            milliseconds => pipe.WaitForExit(milliseconds), canceled, drainLimit, 250);
        if (processResult == CancellableWaitResult.Canceled)
        {
            TerminateProcessAndDrainQueue();
            throw new OperationCanceledException("video encode canceled at finalize");
        }
        if (processResult == CancellableWaitResult.TimedOut)
        {
            TerminateProcessAndDrainQueue();
            throw new InvalidOperationException("video encode stalled at finalize (timeout)");
        }
        if (canceled != null && canceled())
            throw new OperationCanceledException("video encode canceled");
        if (pipe.ExitCode != 0)
            throw new InvalidOperationException("video encode failed, exit code " + pipe.ExitCode
                + StderrSuffix());
        pipe.Dispose();
        pipe = null;
        DrainPendingFrames();
        queue.Dispose();
        queue = null;
        pump = null;
    }

    // 限时等待泵线程排空退出：ffmpeg 已死时管道断开、阻塞中的 Write 随即抛错。
    private bool JoinPump(TimeSpan limit, Func<bool> canceled)
    {
        CancellableWaitResult result = CancellableWait.Wait(
            milliseconds => pump.Join(milliseconds), canceled, limit, 250);
        if (result == CancellableWaitResult.Completed) return true;
        if (pipe.HasExited) return pump.Join(3000);
        return false;
    }

    private void TerminateProcessAndDrainQueue()
    {
        try
        {
            if (pipe != null && !pipe.HasExited)
                pipe.Kill();
        }
        catch { }
        try { pipe?.WaitForExit(3000); } catch { }
        try { pump?.Join(3000); } catch { }
        if (pump == null || !pump.IsAlive)
            DrainPendingFrames();
    }

    private void DrainPendingFrames()
    {
        if (queue == null) return;
        while (queue.TryTake(out PendingFrame frame))
        {
            try { frame.Recycle?.Invoke(frame.Data); } catch { }
        }
    }

    // 视频轨与混音轨合成最终文件。webm 只能 Opus/Vorbis 音频（强制 48k，Opus 不收其他采样率）。
    //
    // **不再带 -movflags +faststart。** 那个旗标要求 moov atom 前置，而编码时它被写在
    // 文件末尾——ffmpeg 只能把整个成片重写一遍搬过去。对本地文件它毫无收益：
    // faststart 是为「边下边播」的 HTTP 场景服务的，播放器从本地磁盘读不需要它。
    // 代价却是实打实的：几百 MB 的成片多一趟全量读写，而合成本身已经要读一遍写一遍了。
    //
    // audioOffsetSec：**音画偏移**（秒，正值 = 音频延后）。实机游玩时视觉时间轴比音频
    // 滞后玩家校准量（inputOffset，扬声器硬件延迟已被系统补偿抵消）；离线渲染没有那道
    // 补偿，校准会被原样烧进成片 —— 音频比画面提前校准那么多。把整条混音轨平移校准量
    // 即可对齐（歌曲/键盘音/打击音一起动，相对关系不变）：
    //   offset > 0 → 音频延后：音频 -i 前插 -itsoffset。
    //   offset < 0 → 音频提前 = 视频延后：视频 -i 前插 -itsoffset。**不许对音频用负
    //                itsoffset**：那会把起始 PTS 推到负数，多数 muxer 直接拒绝或丢掉
    //                首段；两条路径都保持正时间戳起步。
    //   offset == 0 → 不加任何参数，命令行与无偏移时逐字一致（用户拿到与历史版本
    //                 bit 级相同的合成命令）。
    internal string MuxWith(string wavPath, double audioOffsetSec, Func<bool> canceled = null, TimeSpan? timeout = null,
        int gainDb = 0)
    {
        if (!File.Exists(wavPath))
            throw new InvalidOperationException("mixdown file missing: " + wavPath);
        using var staging = RenderOutputCommit.BeginStaging(finalVideoPath, Path.GetDirectoryName(Path.GetFullPath(rawVideoPath)));
        string stagingPath = staging.Path;
        string args = RenderMuxPolicy.Arguments(rawVideoPath, wavPath, stagingPath, audioOffsetSec, master, gainDb);
        try
        {
            RunAndWait(exePath, args, canceled, timeout);
            if (canceled?.Invoke() == true)
                throw new OperationCanceledException("mux canceled before output publish");
            if (!File.Exists(stagingPath) || new FileInfo(stagingPath).Length == 0)
                throw new InvalidDataException("mux output is missing or empty: " + stagingPath);
            return RenderOutputCommit.PublishWithoutOverwrite(stagingPath, finalVideoPath);
        }
        catch
        {
            // ffmpeg only writes to this job's unique staging path; never clean up the
            // user-visible destination on failure or cancellation.
            try
            {
                if (File.Exists(stagingPath))
                    File.Delete(stagingPath);
            }
            catch (Exception ex)
            {
                Debug.Log("[SpectreReplay] 删除失败的成片失败: " + ex.Message);
            }
            throw;
        }
    }

    public void Dispose()
    {
        if (queue != null && !queue.IsAddingCompleted)
        {
            try { queue.CompleteAdding(); } catch (InvalidOperationException) { }
        }
        try
        {
            if (pipe != null && !pipe.HasExited)
            {
                pipe.Kill();
                pipe.WaitForExit(3000);
            }
        }
        catch { }
        // 子进程/泵仍活着时不能关队列或回收仍在写的 PendingFrame。
        // TearDown 的延迟清理会在后台再次 Dispose，待它们确实退出后再释放。
        if (HasActiveWorker) return;
        if (pipe != null)
        {
            pipe.Dispose();
            pipe = null;
        }
        DrainPendingFrames();
        if (queue != null)
        {
            queue.Dispose();
            queue = null;
        }
        pump = null;
    }

    private void PumpLoop()
    {
        try
        {
            byte[] hdrBuffer = hdr10 ? new byte[(int)Budget.ScratchBytes] : null;
            foreach (PendingFrame frame in queue.GetConsumingEnumerable())
            {
                long writeStarted = Stopwatch.GetTimestamp();
                try
                {
                    for (int i = 0; i < frame.Repeat; i++)
                    {
                        if (hdr10)
                        {
                            int outLen = ConvertHdrFrame(frame.Data, frame.Length, hdrBuffer);
                            pipe.StandardInput.BaseStream.Write(hdrBuffer, 0, outLen);
                        }
                        else
                        {
                            pipe.StandardInput.BaseStream.Write(frame.Data, 0, frame.Length);
                        }
                    }
                }
                finally
                {
                    // 含 HDR 转换和 pipe 阻塞，不代表 ffmpeg 实际编码耗时。
                    PipeWriteTiming.Record(writeStarted, Stopwatch.GetTimestamp());
                    frame.Recycle?.Invoke(frame.Data);
                }
            }
        }
        catch (Exception ex)
        {
            pumpFailure = ex;
        }
    }

    /// <summary>
    /// Unity 回读是打包的 RGBA16F（R16G16B16A16_SFloat），ffmpeg 的 zimg 不认 half RGB。
    /// 转成平面 gbrpf32le：G 平面、B 平面、R 平面，每个 float32 little-endian。
    /// </summary>
    private int ConvertHdrFrame(byte[] src, int srcLength, byte[] dst)
    {
        int pixels = Math.Min(srcLength / 8, width * height);
        int plane = width * height * 4;
        for (int p = 0; p < pixels; p++)
        {
            int s = p * 8;
            WriteFloatBits(dst, p * 4, HalfToFloatBits(src, s + 2)); // G
            WriteFloatBits(dst, plane + p * 4, HalfToFloatBits(src, s + 4)); // B
            WriteFloatBits(dst, plane * 2 + p * 4, HalfToFloatBits(src, s + 0)); // R
        }
        return plane * 3;
    }

    private static void WriteFloatBits(byte[] dst, int offset, int bits)
    {
        dst[offset] = (byte)bits;
        dst[offset + 1] = (byte)(bits >> 8);
        dst[offset + 2] = (byte)(bits >> 16);
        dst[offset + 3] = (byte)(bits >> 24);
    }

    private static int HalfToFloatBits(byte[] src, int offset)
    {
        int h = src[offset] | (src[offset + 1] << 8);
        int sign = (h >> 15) & 1;
        int exp = (h >> 10) & 0x1F;
        int mant = h & 0x3FF;
        if (exp == 0)
        {
            if (mant == 0) return sign << 31;
            int shift = 0;
            while ((mant & 0x400) == 0) { mant <<= 1; shift++; }
            mant &= 0x3FF;
            int e = 127 - 15 - shift + 1;
            return (sign << 31) | (e << 23) | (mant << 13);
        }
        if (exp == 31)
            return (sign << 31) | (0xFF << 23) | (mant << 13);
        return (sign << 31) | ((exp - 15 + 127) << 23) | (mant << 13);
    }

    private string PixelFormat()
        => hdr10 ? "gbrpf32le" : bytesPerPixel == 8 ? "rgba64le" : "rgba";

    private string TargetFormat() => master ? "yuv422p10le" : bytesPerPixel == 8 ? "yuv420p10le" : "yuv420p";

    // 相机纹理回读的行序与视频相反时补一次翻转；pad 把奇数宽高补偶数（yuv420p 要求）；
    // RGB→YUV 显式走 BT.709 矩阵——swscale 对无标记 RGB 默认 BT.601，HD 播放器按 709 解读会偏色
    private string RowFilter()
    {
        const string pad = "pad=ceil(iw/2)*2:ceil(ih/2)*2";
        if (hdr10)
        {
            // Gamma/sRGB → linear → BT.2020/PQ。>1.0 由 zscale 的 sRGB 曲线解析延拓。
            // 不能把 Gamma 0–1 直接标 smpte2084；必须走这条转换链。
            string hdr = ",zscale=transferin=iec61966-2-1:primariesin=bt709:matrixin=bt709"
                + ":transfer=smpte2084:primaries=bt2020:matrix=bt2020nc,format=" + TargetFormat();
            return (flipRows ? "vflip," : "") + pad + hdr;
        }
        string color = ",scale=out_color_matrix=bt709,format=" + TargetFormat();
        return (flipRows ? "vflip," : "") + pad + color;
    }

    /// <summary>本次渲染会用到的编解码器。**唯一判定来源**：
    /// EncoderArguments 拼参数与 DescribeEncoder 给 UI 显示都从这里取，
    /// 两边各写一份判定的话，将来加编码器只改一处会让 UI 显示出错的档位。</summary>
    private enum Codec
    {
        Vp9,
        NvencH264, NvencH265, NvencAv1,
        QsvH264, QsvH265, QsvAv1,
        AmfH264, AmfH265, AmfAv1,
        SvtAv1, AomAv1,
        X264, X265, ProRes
    }

    private static int hardwareFallbackLogged;
    private static int movAv1FallbackLogged;

    private sealed class EncoderPendingException : InvalidOperationException
    {
        internal EncoderPendingException() : base("ffmpeg AV1 hardware encoder preflight pending") { }
    }

    private static Codec SoftwareCodec(VideoCodec videoCodec, string exe)
    {
        if (videoCodec == VideoCodec.H265) return Codec.X265;
        if (videoCodec == VideoCodec.Av1)
        {
            // AV1 软件优先 SVT（快），退回 libaom（慢但普遍）。
            // 目录未知不能被解释成「没有 AV1」。Begin 在后台等待，UI 显示待探测。
            if (EncoderCatalog.IsLoaded(exe))
            {
                if (EncoderCatalog.Supports(exe, "libsvtav1")) return Codec.SvtAv1;
                if (EncoderCatalog.Supports(exe, "libaom-av1")) return Codec.AomAv1;
            }
            if (!EncoderCatalog.IsLoaded(exe))
                throw new InvalidOperationException("ffmpeg encoder catalog pending");
            throw new PreStartException(PreStartFailureReason.NoAv1Encoder,
                "ffmpeg has no software AV1 encoder (libsvtav1/libaom-av1)");
        }
        return Codec.X264;
    }

    private static Codec[] Candidates(VideoCodec videoCodec, HardwareBackend hardware, string exe)
    {
        if (videoCodec == VideoCodec.Av1)
        {
            // 软件回退在硬件候选用尽之后才解析；只有硬件 AV1 的 ffmpeg 也可以出片。
            switch (hardware)
            {
                case HardwareBackend.Cpu:
                    return Array.Empty<Codec>();
                case HardwareBackend.Nvenc:
                    return new[] { Codec.NvencAv1 };
                case HardwareBackend.Qsv:
                    return new[] { Codec.QsvAv1 };
                case HardwareBackend.Amf:
                    return new[] { Codec.AmfAv1 };
                default:
                    return new[] { Codec.NvencAv1, Codec.QsvAv1, Codec.AmfAv1 };
            }
        }

        bool h265 = videoCodec == VideoCodec.H265;
        switch (hardware)
        {
            case HardwareBackend.Cpu:
                return new[] { h265 ? Codec.X265 : Codec.X264 };
            case HardwareBackend.Nvenc:
                return new[] { h265 ? Codec.NvencH265 : Codec.NvencH264, h265 ? Codec.X265 : Codec.X264 };
            case HardwareBackend.Qsv:
                return new[] { h265 ? Codec.QsvH265 : Codec.QsvH264, h265 ? Codec.X265 : Codec.X264 };
            case HardwareBackend.Amf:
                return new[] { h265 ? Codec.AmfH265 : Codec.AmfH264, h265 ? Codec.X265 : Codec.X264 };
            default:
                return new[]
                {
                    h265 ? Codec.NvencH265 : Codec.NvencH264,
                    h265 ? Codec.QsvH265 : Codec.QsvH264,
                    h265 ? Codec.AmfH265 : Codec.AmfH264,
                    h265 ? Codec.X265 : Codec.X264
                };
        }
    }

    private static string EncoderName(Codec codec)
    {
        switch (codec)
        {
            case Codec.NvencH264: return "h264_nvenc";
            case Codec.NvencH265: return "hevc_nvenc";
            case Codec.NvencAv1: return "av1_nvenc";
            case Codec.QsvH264: return "h264_qsv";
            case Codec.QsvH265: return "hevc_qsv";
            case Codec.QsvAv1: return "av1_qsv";
            case Codec.AmfH264: return "h264_amf";
            case Codec.AmfH265: return "hevc_amf";
            case Codec.AmfAv1: return "av1_amf";
            case Codec.SvtAv1: return "libsvtav1";
            case Codec.AomAv1: return "libaom-av1";
            case Codec.X264: return "libx264";
            case Codec.X265: return "libx265";
            case Codec.ProRes: return "prores_ks";
            default: return "libvpx-vp9";
        }
    }

    /// <summary>
    /// 返回 -1：未探测/正在探测；0：不可用；1：可用。
    /// 未加载 -encoders 目录时先异步加载，本轮返回 -1（调用方退回软件）。
    /// </summary>
    private static int EncoderStateFor(string exe, string encoderName)
    {
        if (!EncoderCatalog.IsLoaded(exe))
        {
            EncoderCatalog.EnsureLoaded(exe);
            return -1;
        }
        if (!EncoderCatalog.Supports(exe, encoderName))
            return 0;

        string key = exe + "|" + encoderName;
        lock (ProbeLock)
        {
            if (encoderProbeCache.TryGetValue(key, out int state))
                return state;
            if (encoderProbing.Contains(key))
                return -1;
            encoderProbing.Add(key);
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            bool ok = ProbeEncoderSync(exe, encoderName);
            lock (ProbeLock)
            {
                encoderProbeCache[key] = ok ? 1 : 0;
                encoderProbing.Remove(key);
            }
        });
        return -1;
    }

    private static Codec ResolveCodec(OutContainer container, VideoCodec videoCodec,
        HardwareBackend hardware, bool tenBit, bool hdr10)
        => ResolveCodec(container, videoCodec, hardware, tenBit, hdr10, LocateEncoder());

    private static Codec ResolveCodec(OutContainer container, VideoCodec videoCodec,
        HardwareBackend hardware, bool tenBit, bool hdr10, string exe)
    {
        // webm 容器只认 VP8/VP9 + Vorbis/Opus；H.264/H.265 都不能进 WebM。
        if (container == OutContainer.WebM) return Codec.Vp9;
        // HDR10 固定软件 libx265（2C 落笔：硬件 HDR10 维持不启用）。
        // 原因：master-display/max-cll 元数据注入只有 x265 的 -x265-params
        // 链路实机验证过；硬件 hevc_* 的 10-bit 接受度 preflight 探不到
        //（ProbeEncoderSync 只探 nv12/yuv420p）。将来放行必须等 Intel/AMD
        // 实机跑通 ffprobe 三件套（Main10 + yuv420p10le + bt2020/smpte2084）
        // 再单独立项，那时一并验证硬件元数据注入。
        if (hdr10) return Codec.X265;
        // mov muxer 直接拒绝 AV1（"av1 only supported in MP4 and AVIF"），
        // 而且失败发生在整场渲染后的收尾合成。这里提前回退 H.265。
        if (container == OutContainer.Mov && videoCodec == VideoCodec.Av1)
        {
            if (Interlocked.Exchange(ref movAv1FallbackLogged, 1) == 0)
                Debug.LogWarning("[SpectreReplay] MOV 容器不支持 AV1，本次回退 H.265。");
            return Codec.X265;
        }

        bool pending = false;
        foreach (Codec candidate in Candidates(videoCodec, hardware, exe))
        {
            // H.264/H.265 的候选链以软件结尾；AV1 的软件目录在链外按需解析。
            if (candidate == Codec.X264 || candidate == Codec.X265
                || candidate == Codec.SvtAv1 || candidate == Codec.AomAv1)
                return candidate;
            // H.264 硬件三档在 10-bit 下都没有可靠行为（probe 实测，见 findings）：
            // qsv 把 yuv420p10le 输入静默降成 8-bit 输出；nvenc 对 10-bit 输入是
            // auto-select p010le（HEVC 的 4:2:0 10-bit 格式直接交给 H.264，行为
            // 未定义）；amf 未实证。10-bit 时整排跳过直落 libx264；H.265/AV1
            // 硬件保留（Main10/AV1 是规格能力），preflight 超时与 2A-5 CPU 重跑
            // 兜底（本机 hevc_qsv init 自旋即被 15s 探测超时拦下）。
            bool h264Hw = candidate == Codec.NvencH264 || candidate == Codec.QsvH264 || candidate == Codec.AmfH264;
            if (tenBit && h264Hw)
                continue;

            int state = EncoderStateFor(exe, EncoderName(candidate));
            if (state == 1)
                return candidate;
            if (state == 0
                && hardware != HardwareBackend.Auto
                && hardware != HardwareBackend.Cpu
                && Interlocked.Exchange(ref hardwareFallbackLogged, 1) == 0)
            {
                Debug.LogWarning("[SpectreReplay] 硬件后端 " + hardware + " 不可用，回退软件编码。");
            }
            // 不让第一个 pending 候选遮住后面已验证的硬件；有软件时仍可立即回退。
            if (state < 0) pending = true;
        }
        try { return SoftwareCodec(videoCodec, exe); }
        catch (InvalidOperationException) when (pending)
        {
            throw new EncoderPendingException();
        }
    }

    private Codec PickCodec(OutContainer container)
        => selectedCodec ?? ResolveCodec(container, videoCodec, hardware, bytesPerPixel == 8, hdr10);

    internal static string DescribeEncoder(OutContainer container,
        VideoCodec videoCodec = VideoCodec.H264, HardwareBackend hardware = HardwareBackend.Auto,
        bool tenBit = false, bool hdr10 = false, bool master = false)
    {
        if (master)
        {
            string exe = LocateEncoder();
            if (!EncoderCatalog.IsLoaded(exe)) { EncoderCatalog.EnsureLoaded(exe); return "…"; }
            return EncoderCatalog.Supports(exe, "prores_ks") && EncoderCatalog.Supports(exe, "pcm_s24le")
                ? "ProRes 422 HQ / PCM24 (CPU)" : "ProRes / PCM24 (—)";
        }
        if (videoCodec == VideoCodec.Av1 && container != OutContainer.WebM
            && container != OutContainer.Mov && !hdr10)
        {
            string exe = LocateEncoder();
            if (!EncoderCatalog.IsLoaded(exe))
            {
                EncoderCatalog.EnsureLoaded(exe);
                return "…";
            }
        }
        Codec resolved;
        try { resolved = ResolveCodec(container, videoCodec, hardware, tenBit, hdr10); }
        catch (EncoderPendingException) { return "…"; }
        catch (InvalidOperationException) { return "AV1 (—)"; }
        switch (resolved)
        {
            case Codec.Vp9: return "libvpx-vp9 (CPU)";
            case Codec.NvencH265: return "hevc_nvenc (GPU)";
            case Codec.QsvH265: return "hevc_qsv (GPU)";
            case Codec.AmfH265: return "hevc_amf (GPU)";
            case Codec.X265: return "libx265 (CPU)";
            case Codec.NvencH264: return "h264_nvenc (GPU)";
            case Codec.QsvH264: return "h264_qsv (GPU)";
            case Codec.AmfH264: return "h264_amf (GPU)";
            case Codec.NvencAv1: return "av1_nvenc (GPU)";
            case Codec.QsvAv1: return "av1_qsv (GPU)";
            case Codec.AmfAv1: return "av1_amf (GPU)";
            case Codec.SvtAv1: return "libsvtav1 (CPU)";
            case Codec.AomAv1: return "libaom-av1 (CPU)";
            default: return "libx264 (CPU)";
        }
    }

    private string EncoderArguments()
    {
        if (master) return "-c:v prores_ks -profile:v 3 -alpha_bits 0";
        int gop = Math.Max(1, fps * 2);
        // 直出默认 ABR（码率可控、体积可预估）；玩家选了 CRF/CQP/CBR 时，
        // 参数由 RateControl 按编码器类型映射。preset 只作用于软件编码；
        // NVENC 用自己的 p1..p7，VP9 用 cpu-used。
        Codec selected = PickCodec(container);
        switch (selected)
        {
            case Codec.Vp9:
                {
                    string cpuUsed = quality == Quality.Fastest ? "5" : quality == Quality.Sharpest ? "2" : "4";
                    // VP9 只支持 ABR/CRF；CQP 退回 ABR，CBR 走通用 -b:v/-minrate/-maxrate。
                    // libvpx-vp9 没有 -qp 私有选项，直接把 CQP 传下去会让 ffmpeg 退出。
                    // libvpx-vp9 的 CRF 必须配 -b:v 0 才是恒定质量；否则会退回默认码率。
                    string rc;
                    if (rateControl == RateControlMode.Crf)
                        rc = "-crf " + crf + " -b:v 0";
                    else if (rateControl == RateControlMode.Cqp)
                        rc = BuildAbrRateControl(false);
                    else
                        rc = BuildRateControl(false);
                    return "-c:v libvpx-vp9 -deadline good -cpu-used " + cpuUsed + " -row-mt 1 "
                        + rc + " -g " + gop;
                }
            case Codec.NvencH265:
                {
                    string nvPreset = quality == Quality.Fastest ? "p1" : quality == Quality.Sharpest ? "p6" : "p4";
                    return "-c:v hevc_nvenc -preset " + nvPreset
                        + " " + BuildRateControl(true) + " -g " + gop;
                }
            case Codec.NvencH264:
                {
                    string nvPreset = quality == Quality.Fastest ? "p1" : quality == Quality.Sharpest ? "p6" : "p4";
                    string tune = quality == Quality.Fastest ? "ll" : "hq";
                    return "-c:v h264_nvenc -preset " + nvPreset + " -tune " + tune
                        + " " + BuildRateControl(true) + " -g " + gop;
                }
            case Codec.QsvH265:
            case Codec.QsvH264:
                {
                    string qPreset = quality == Quality.Fastest ? "veryfast"
                        : quality == Quality.Sharpest ? "slow" : "medium";
                    return "-c:v " + EncoderName(selected)
                        + " -preset " + qPreset
                        + " " + BuildQsvRateControl() + " -g " + gop;
                }
            case Codec.AmfH265:
            case Codec.AmfH264:
                {
                    string aQuality = quality == Quality.Fastest ? "speed"
                        : quality == Quality.Sharpest ? "quality" : "balanced";
                    return "-c:v " + EncoderName(selected)
                        + " -quality " + aQuality
                        + " " + BuildAmfRateControl() + " -g " + gop;
                }
            case Codec.NvencAv1:
                {
                    string nvPreset = quality == Quality.Fastest ? "p1" : quality == Quality.Sharpest ? "p6" : "p4";
                    return "-c:v av1_nvenc -preset " + nvPreset
                        + " " + BuildRateControl(true) + " -g " + gop;
                }
            case Codec.QsvAv1:
                {
                    return "-c:v av1_qsv " + BuildQsvRateControl() + " -g " + gop;
                }
            case Codec.AmfAv1:
                {
                    string aQuality = quality == Quality.Fastest ? "speed"
                        : quality == Quality.Sharpest ? "quality" : "balanced";
                    return "-c:v av1_amf -quality " + aQuality
                        + " " + BuildAmfRateControl() + " -g " + gop;
                }
            case Codec.SvtAv1:
                {
                    string preset = quality == Quality.Fastest ? "10"
                        : quality == Quality.Sharpest ? "4" : "8";
                    return "-c:v libsvtav1 -preset " + preset
                        + " " + BuildSvtRateControl() + " -g " + gop;
                }
            case Codec.AomAv1:
                {
                    string cpuUsed = quality == Quality.Fastest ? "8"
                        : quality == Quality.Sharpest ? "2" : "4";
                    return "-c:v libaom-av1 -cpu-used " + cpuUsed + " -row-mt 1 "
                        + BuildAomRateControl() + " -g " + gop;
                }
            case Codec.X265:
                {
                    string x265Preset = SoftwarePreset();
                    string hdr = hdr10
                        ? " -x265-params " + Quote("hdr10=1:repeat-headers=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):max-cll=1800,600")
                        : "";
                    return "-c:v libx265 -preset " + Quote(x265Preset)
                        + " " + BuildRateControl(false) + " -g " + gop + hdr;
                }
            default:
                {
                    string x264Preset = SoftwarePreset();
                    return "-c:v libx264 -preset " + Quote(x264Preset) + " " + BuildRateControl(false) + " -g " + gop;
                }
        }
    }

    /// <summary>软件编码预设：玩家显式选择优先；0 按画质档映射。</summary>
    private string SoftwarePreset()
    {
        string[] presets =
        {
            "ultrafast", "superfast", "veryfast", "faster", "fast",
            "medium", "slow", "slower", "veryslow", "placebo"
        };
        if (preset >= 1 && preset <= presets.Length)
            return presets[preset - 1];
        return quality == Quality.Fastest ? "ultrafast"
            : quality == Quality.Sharpest ? "fast"
            : "veryfast";
    }

    // 码率按像素量估算（1080p60 标准档约 20 Mbps），画质档位乘系数（低0.5/标准1/高1.6/极致2.4），
    // 低帧率打七五折；极致档上限放宽到 160M。玩家显式填了目标码率时直接覆盖。
    private int TargetBitrateMbps()
    {
        if (bitrateMbps > 0) return bitrateMbps;
        double megapixels = width * (double)height / 1000000.0;
        double scale = qualityTier == 0 ? 0.5 : qualityTier == 2 ? 1.6 : qualityTier == 3 ? 2.4 : 1.0;
        int target = (int)Math.Round(megapixels * 10.0 * scale);
        if (fps <= 30) target = target * 3 / 4;
        else if (fps > 60) target = target * fps / 60; // 高帧率码率同比放大，保持单帧画质
        int floor = qualityTier == 0 ? 4 : 8;
        int cap = qualityTier == 3 ? 160 : 100;
        return Math.Max(floor, Math.Min(cap, target));
    }

    private string BuildRateControl(bool nvenc)
    {
        int target = TargetBitrateMbps();
        int ceiling = target * 3 / 2;
        int bucket = target * 2;
        switch (rateControl)
        {
            case RateControlMode.Crf:
                // NVENC 没有 -crf；用 -cq + VBR，效果最接近 CRF。
                if (nvenc)
                    return "-rc vbr -cq " + crf + " -b:v " + target + "M -maxrate " + ceiling + "M -bufsize " + bucket + "M";
                return "-crf " + crf;
            case RateControlMode.Cqp:
                if (nvenc)
                    return "-rc constqp -qp " + cqp;
                return "-qp " + cqp;
            case RateControlMode.Cbr:
                if (nvenc)
                    return "-rc cbr -b:v " + target + "M -maxrate " + target + "M -bufsize " + bucket + "M";
                return "-b:v " + target + "M -minrate " + target + "M -maxrate " + target + "M -bufsize " + bucket + "M";
            default:
                return BuildAbrRateControl(nvenc);
        }
    }

    /// <summary>ABR：目标码率 + 上限/缓冲。VP9 的 CQP 回退也走这里。</summary>
    private string BuildAbrRateControl(bool nvenc)
    {
        int target = TargetBitrateMbps();
        int ceiling = target * 3 / 2;
        int bucket = target * 2;
        if (nvenc)
        {
            int cq = qualityTier == 0 ? 23 : qualityTier == 2 ? 18 : qualityTier == 3 ? 16 : 20;
            return "-rc vbr -cq " + cq + " -b:v " + target + "M -maxrate " + ceiling + "M -bufsize " + bucket + "M";
        }
        return "-b:v " + target + "M -maxrate " + ceiling + "M -bufsize " + bucket + "M";
    }

    /// <summary>QSV 码率：CRF/CQP 用 -global_quality；ABR/CBR 用通用码率参数。</summary>
    private string BuildQsvRateControl()
    {
        int target = TargetBitrateMbps();
        int ceiling = target * 3 / 2;
        int bucket = target * 2;
        switch (rateControl)
        {
            case RateControlMode.Crf:
                return "-global_quality " + crf;
            case RateControlMode.Cqp:
                // QSV CQP 在内部把 global_quality 除以 FF_QP2LAMBDA；-q:v 由
                // ffmpeg CLI 做正确缩放，不能直接把 0..51 塞进 global_quality。
                return "-flags +qscale -q:v " + cqp;
            case RateControlMode.Cbr:
                return "-b:v " + target + "M -maxrate " + target + "M -bufsize " + bucket + "M";
            default:
                return "-b:v " + target + "M -maxrate " + ceiling + "M -bufsize " + bucket + "M";
        }
    }

    /// <summary>AMF 的 CQP 显式使用各帧 QP；没有 CRF，按同值 CQP 映射并在 UI 提示。</summary>
    private string BuildAmfRateControl()
    {
        int target = TargetBitrateMbps();
        int ceiling = target * 3 / 2;
        int bucket = target * 2;
        if (rateControl == RateControlMode.Cqp || rateControl == RateControlMode.Crf)
        {
            int qp = rateControl == RateControlMode.Cqp ? cqp : crf;
            return "-rc cqp -qp_i " + qp + " -qp_p " + qp
                + (videoCodec == VideoCodec.H264 ? " -qp_b " + qp : "");
        }
        if (rateControl == RateControlMode.Cbr)
            return "-b:v " + target + "M -maxrate " + target + "M -bufsize " + bucket + "M";
        return "-b:v " + target + "M -maxrate " + ceiling + "M -bufsize " + bucket + "M";
    }

    /// <summary>SVT-AV1：CRF 用 -crf，CQP 用 -qp 关闭自适应量化。</summary>
    private string BuildSvtRateControl()
    {
        int target = TargetBitrateMbps();
        int bucket = target * 2;
        switch (rateControl)
        {
            case RateControlMode.Crf:
                return "-crf " + crf;
            case RateControlMode.Cqp:
                return cqp == 0 ? "-svtav1-params rc=0:aq-mode=0:qp=0" : "-qp " + cqp;
            case RateControlMode.Cbr:
                // libsvtav1 不接受 -maxrate（实测 exit -22 Could not open encoder）。
                // SVT 没有可用的 CBR 模式：-svtav1-params rc=2 同样被拒。
                // 这里按「带缓冲的 ABR」处理，2A-4 需要把语义降级显示给玩家。
                return "-b:v " + target + "M -bufsize " + bucket + "M";
            default:
                // SVT 的 ABR 只接受 -b:v；-maxrate/-bufsize 组合会起手失败。
                return "-b:v " + target + "M";
        }
    }

    /// <summary>libaom-av1：CRF/CQP 都用 -crf -b:v 0；CBR/ABR 用通用码率参数。</summary>
    private string BuildAomRateControl()
    {
        int target = TargetBitrateMbps();
        int ceiling = target * 3 / 2;
        int bucket = target * 2;
        switch (rateControl)
        {
            case RateControlMode.Crf:
                return "-crf " + crf + " -b:v 0";
            case RateControlMode.Cqp:
                return "-crf " + cqp + " -b:v 0";
            case RateControlMode.Cbr:
                return "-b:v " + target + "M -maxrate " + target + "M -bufsize " + bucket + "M";
            default:
                return "-b:v " + target + "M -maxrate " + ceiling + "M -bufsize " + bucket + "M";
        }
    }

    /// <summary>同步编码 preflight（后台线程调用）。name 为 ffmpeg 编码器名。</summary>
    private static bool ProbeEncoderSync(string exe, string encoderName)
    {
        try
        {
            // QSV/AMF 对像素格式更挑，统一喂 nv12；NVENC/软件用默认 yuv420p。
            string pixFmt = encoderName.EndsWith("_qsv", StringComparison.Ordinal)
                || encoderName.EndsWith("_amf", StringComparison.Ordinal)
                    ? " -pix_fmt nv12"
                    : "";
            var info = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "-hide_banner -loglevel error -y -f lavfi"
                    + " -i color=size=256x256:rate=1:duration=0.1"
                    + " -c:v " + encoderName + pixFmt
                    + " -frames:v 1 -f null -",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            using (Process probe = Process.Start(info))
            {
                if (probe == null) return false;
                probe.ErrorDataReceived += (_, e) => { };
                probe.OutputDataReceived += (_, e) => { };
                probe.BeginErrorReadLine();
                probe.BeginOutputReadLine();
                // 与 VerifyEncoder 同理放宽到 15 秒：spawn 就要 ~5 秒的机器上，
                // 5 秒超时会让硬件编码器永远探测失败、永远回退软件编码。
                if (!probe.WaitForExit(15000))
                {
                    try { probe.Kill(); } catch { }
                    return false;
                }
                return probe.ExitCode == 0;
            }
        }
        catch
        {
            return false;
        }
    }

    // 跑一条 ffmpeg 命令并等待退出，非零/启动失败抛异常（stderr 附在消息里）。
    // 静态供 VideoConverter 复用同一套错误处理
    // ffmpeg 调用的超时上限。转码是离线操作（输入已在本地、无网络依赖），
    // 正常耗时与文件大小成正比；30 分钟对应数 GB 的 4K VP9 重编码仍有极大余量，
    // 超时基本只可能是"真卡住了"（磁盘满/解码器死锁/IO 阻塞）
    private const int RunAndWaitTimeoutMs = 30 * 60 * 1000;

    internal static void RunAndWait(string exePath, string arguments,
        Func<bool> canceled = null, TimeSpan? timeout = null)
        => CancellableProcessRunner.RunAndWait(exePath, arguments, canceled,
            timeout ?? TimeSpan.FromMilliseconds(RunAndWaitTimeoutMs));

    private Process Spawn(string arguments, bool redirectInput)
    {
        var info = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = "-hide_banner -loglevel warning " + arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectInput,
            // **必须重定向 stderr。** 原实现只重定向 stdin，管道里 ffmpeg 因
            // 未知编码器/参数不支持/文件被占用而立即退出时，用户只能看到
            // "encoder process exited unexpectedly"，真实原因全被丢掉——
            // 与 RunAndWait（mux/转换路径）捕获 stderr 的做法不一致。
            RedirectStandardError = true
        };
        Process started = Process.Start(info);
        if (started == null)
            throw new InvalidOperationException("failed to start encoder");
        pipeStderr = new StringBuilder();
        started.ErrorDataReceived += (_, e) => AppendStderr(e.Data);
        started.BeginErrorReadLine();
        return started;
    }

    // 只留尾部：ffmpeg 的失败原因通常在最后几行，而正常运行时 warning 也可能很多。
    private const int StderrCapChars = 4096;

    private void AppendStderr(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        lock (stderrLock)
        {
            if (pipeStderr == null) return;
            pipeStderr.AppendLine(line);
            if (pipeStderr.Length > StderrCapChars)
                pipeStderr.Remove(0, pipeStderr.Length - StderrCapChars);
        }
    }

    /// <summary>
    /// 本次失败是否像“编码器/后端不可用”，而不是磁盘满、权限、取消等其他原因。
    /// 只有这类失败才值得回退 CPU 重跑；把磁盘满也重跑一遍只是浪费时间。
    /// </summary>
    internal bool IsBackendFailure()
    {
        string text = (pumpFailure == null ? "" : pumpFailure.Message) + "\n" + StderrTail();
        if (string.IsNullOrEmpty(text)) return false;
        // 只认“编码器/后端本身不可用”的强特征。
        // 不要放裸的 Invalid argument / not supported / Specified pixel format：
        // ffmpeg 在 warning 级别会把这些写进 stderr，渲染期的滤镜/像素格式提示
        // 会在管道里留下噪声，导致磁盘满、权限失败也误触发 CPU 重跑。
        string[] markers =
        {
            "Unknown encoder",
            "Error while opening encoder",
            "Could not open encoder",
            "Error initializing output stream",
            "No such device",
            "Option not found",
            "Encoder requires",
            "not supported by",
            "Cannot load nvcuda",
            "Cannot load nvEncodeAPI",
            "Cannot load mfx",
            "Cannot load amfrt"
        };
        foreach (string marker in markers)
        {
            if (text.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    // 供异常消息拼接：读当前累计的 stderr（可能为空）
    private string StderrTail()
    {
        lock (stderrLock)
            return pipeStderr == null ? "" : pipeStderr.ToString().Trim();
    }

    // 异常消息后缀：stderr 为空时不加任何东西，保持原消息干净
    private string StderrSuffix()
    {
        string tail = StderrTail();
        return tail.Length == 0 ? "" : "\nffmpeg: " + tail;
    }

    private static string Quote(string value)
        => "\"" + value.Replace("\"", "\\\"") + "\"";
}
