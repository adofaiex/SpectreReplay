using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;
using SpectreReplay.API;
using SpectreReplay.Features.Replay;
using static SpectreReplay.SpectreState;

namespace SpectreReplay.Features.VideoRender;

// 单次渲染作业：隐藏宿主组件，协程分阶段推进。
// 阶段：准备回放 → 等待回放接管 → 钉扎时间线逐帧捕获 → 合成收尾。
// 回放引擎（按键/命中）全部按 songposition 驱动，时间被钉扎后行为与正常回放一致，
// 只是按输出帧率确定性逐帧推进。
internal sealed class VideoRenderJob : MonoBehaviour
{
    private string encoderPath;
    private VideoRender.RenderRange renderRange;
    // 本次作业绑定的硬件后端；CPU 重跑时在 Launch 读取一次，后续 resize 重建沿用。
    private VideoEncoder.HardwareBackend hardware;
    private bool isCpuRetry;
    private bool autoRestart;
    private bool cpuRetryStartSignalSet;
    // 复位失败（无控制器/超时）先落字段再由 Phases 统一上报：协程体内不能
    // throw——嵌套协程的异常会被 Unity 吞掉，Phases 永远等不到失败信号。
    private bool cpuRetryStartFailed;
    private string cpuRetryStartFailure;
    private scrController cpuRetryPreviousController;
    private scrController cpuRetryStartController;
    private readonly Stack<IEnumerator> cpuRetryRestartWaits = new();
    private RenderEncodingSettings options;
    internal bool CapturesWholeScreen => ControlsGame && options?.Surface == (int)VideoSurface.WholeScreen;
    internal KeySoundPlayer.ExportSettings KeySounds => options?.KeySounds;
    internal bool? UseKeySounds => KeySounds?.Enabled;
    private ReplayData sourceReplay;
    private bool finalizingReplay;
    internal string ActualEncoder => encoder?.ActualEncoder;
    internal bool IsCpuRetryFor(ReplayData source) => isCpuRetry && ReferenceEquals(sourceReplay, source);

    private volatile bool cancelRequested;
    private VideoFrameSource frames;
    private VideoAudioTrack mixdown;
    private volatile VideoEncoder encoder;
    // 预启动 candidate 与 TearDown 共用发布/撤销闩锁；Begin 本身始终在锁外。
    private readonly EncoderPreStartOwnership<VideoEncoder> encoderOwnership =
        new EncoderPreStartOwnership<VideoEncoder>();
    private string tempDir;
    private string rawVideoPath;
    private string wavPath;
    private byte[] blackout;
    private readonly RenderBackpressureTiming backpressureTiming = new RenderBackpressureTiming();
    private int delivered;
    private int deliveredOutputFrames;
    private int pendingRepeats;
    private readonly Queue<int> captureRepeats = new();
    // 只接管背景视频的时钟；播放、歌曲 pitch 和 vidOffset 仍由游戏控制。
    private readonly List<UnityEngine.Video.VideoPlayer> pinnedVideos = new();
    private readonly List<UnityEngine.Video.VideoTimeUpdateMode> pinnedVideoClockModes = new();
    // 捕获起点计时：ETA 按平均交付速率外推（渲染稳态后速率相当平稳，整体均值足够）
    private System.Diagnostics.Stopwatch captureClock;
    private bool playbackLive;
    // 只记录提前拒播的原因。耗尽等待预算时再显示超时提示。
    private string playbackRejectReason;
    private double anchorSongPosition;
    private double clockSeconds;
    // 终态先记录、后上报：统一在 TearDown 的 CloseJob 之后触发事件。
    // 若在 Phases 体内同步触发，订阅者回调里 TryStartRender 会撞上 Job != null 被静默
    // 跳过却返回 true——链式渲染的调用方以为新作业已启动、实际永远等不到下一个事件
    private bool endDetermined;
    private SpectreAPI.RenderEndStatus endStatus;
    private string endOutput;
    private string endError;
    // TearDown 是否已执行。OnDestroy 兜底与协程正常收尾共用，故需幂等
    // volatile：预启动线程在发布前也要看它（见编码器预启动的收尾竞态）
    private volatile bool tornDown;

    private System.Threading.Thread finalizeWorker;
    // volatile：工作线程写、主线程读
    private volatile bool finalizeDone;
    private volatile Exception finalizeError;
    // 失败发生在 mux 阶段还是排空阶段：两者的补救方式不同（mux 失败时视频流已完整，
    // 值得把 raw 流抢救出来；排空失败则没有可救的成品）
    private volatile bool finalizeErrorFromMux;
    private volatile string finalizedOutputPath;
    // 音画偏移快照（秒）：合成时把整条混音轨平移这个量，复现实机音画关系。
    // 主线程 Phases 里落值（校准读游戏静态属性），工作线程只读 —— Thread.Start
    // 自带 happens-before，无需 volatile（double 也没有 volatile 可用）。
    private double muxAudioOffsetSec;
    private bool preserveWorkspace;
    private readonly RenderRandomScope randomScope = new();
    private string controlJobId;
    private RenderBgaScope bgaScope;
    private double drainSeconds, muxSeconds;

    // 保存并恢复的全局状态
    private int savedCaptureFramerate;
    private int savedTargetFrameRate;
    private int savedVSyncCount;
    private bool savedRunInBackground;
    private bool savedAudioPause;
    private int savedCheckpointNum;
    private bool globalStateSaved;

    internal static VideoRenderJob Launch(string encoderPath, VideoRender.RenderRange range,
        RenderEncodingSettings settings = null)
    {
        var host = new GameObject("Spectre.VideoRenderJob");
        DontDestroyOnLoad(host);
        VideoRenderJob job = host.AddComponent<VideoRenderJob>();
        // 不在这里直接 StartCoroutine：首个阶段会同步触发场景重载，
        // 在 OnGUI 布局中途换场景会打乱 IMGUI 布局组，推迟到下一帧 Start()
        job.encoderPath = encoderPath;
        job.renderRange = range;
        job.options = settings ?? new RenderEncodingSettings();
        job.sourceReplay = SpectreState.data;
        job.wasPlayModeBeforeRender = SpectreState.PlayMode;
        job.isCpuRetry = VideoRender.ForceCpuNextRun;
        job.controlJobId = RenderControlJobs.Begin(job.isCpuRetry);
        job.autoRestart = VideoRenderQueue.AutoStartRequested;
        job.hardware = job.isCpuRetry
            ? VideoEncoder.HardwareBackend.Cpu
            : job.options.Hardware;
        return job;
    }

    // StopAll 可能比下一场景的 Start_Rewind 早若干帧。只认玩法自然结束和
    // 结算为有效尾段，避免将中途停播误报成一次成功的完整导出。
    internal void OnPlaybackStopped(bool naturalEnd)
    {
        if (!VideoRender.CaptureInProgress || controlReleased || cancelRequested || endingCapture) return;
        var controller = scrController.instance;
        if (naturalEnd || (controller != null && controller.state is States.Won or States.Fail or States.Fail2))
        {
            endingCapture = true;
            return;
        }
        AbortOnPlaybackInterruption(restarted: false);
    }

    internal void RequestCancel()
    {
        cancelRequested = true;
    }

    /// <summary>
    /// 玩家按 Esc / 游戏把我们踢出试玩时，**同步**把游戏交还回去。
    ///
    /// 只打一个取消标记是不够的：<c>SwitchToEditMode</c> 会立刻恢复相机、停掉
    /// conductor，而我们的捕获循环还在推进钉扎时钟、预览相机还在往屏幕贴旧帧。
    /// 两者叠加就是「镜厅特效 + 卡死」。所以这里立刻走完整的释放链，
    /// 并抑制 <see cref="ExitPlaytest"/>——调用方本身就是 <c>SwitchToEditMode</c>，
    /// 再调一次会把编辑器状态重复重置。
    /// </summary>
    internal void CancelForSceneExit()
    {
        // 交还编辑器后，下一次试玩也会触发退出回调。此时成片只依赖后台编码和合成，
        // 退出新一局不能取消上一份导出。主动中止仍由 RequestCancel 处理。
        if (cancelRequested || finalizingReplay) return;
        cancelRequested = true;
        suppressExitPlaytest = true;
        ReleaseGameControl();
        Debug.Log("[SpectreReplay] render canceled by leaving playtest");
    }

    /// <summary>
    /// 捕获中断后不能再依赖原时间轴。重置与提前停播共用收尾逻辑，保留最先触发的原因。
    /// </summary>
    internal void AbortOnPlaybackInterruption(bool restarted)
    {
        if (cancelRequested) return;
        // **已经进入收尾就不再算「被重新开始」。**
        //
        // 官方关卡跑完会自动通关转场回 scnLevelSelect，这次场景切换照样触发
        // Start_Rewind。若把它当中止，整份视频会在 mux 前一刻被丢掉——
        // 玩家看到的就是「渲染跑满 100%、然后什么都没留下」。
        // 2026-10-23 实测：frame 1192 判定到终点、进 tail，转场在 tail 期间发生，
        // 日志随即出现 aborted。时间轴既已走完，后面的重启只可能是关卡自己结束。
        // 判据一：已经定下收尾帧（在录尾巴）。
        // 判据二：钉扎位置已越过回放终点——即便终点判定还没来得及在这一帧执行，
        //         回放本身事实上已经走完。两个都看，避免「退出恰好早一帧」漏判。
        if (endingCapture
            || (replayEndSongPosition > 0.0
                && VideoRender.PinnedSongPosition >= replayEndSongPosition - 0.001))
        {
            // **不是忽略，而是就地收尾。** 关卡已经自己结束，后续帧会是
            // 关卡选择界面/转场，继续采进去等于把界面录进成片。
            stopCapture = true;
            Debug.Log("[SpectreReplay] level finished during tail at song="
                + VideoRender.PinnedSongPosition.ToString("0.000") + "s — stopping capture");
            return;
        }
        cancelRequested = true;
        playbackFailure = restarted
            ? LocalizationManager.GetLocalizedText("rendervideo.playback_restarted")
            : LocalizationManager.GetLocalizedText("note.stop_playing");
    }

    private bool suppressExitPlaytest;
    private string playbackFailure;
    // 是否已判定进入收尾（到达回放终点，正在录尾巴）。
    // 用于区分「用户在渲染中途重开了回放」与「关卡自己跑完了自动转场」——
    // 两者都会触发 Start_Rewind，但只有前者该中止作业。
    private bool endingCapture;
    // 回放终点的绝对歌曲时间。字段而非局部变量：AbortOnPlaybackInterruption 也要用它
    // 判断「这次 Start_Rewind 是关卡自己跑完了，不是用户重开」。
    private double replayEndSongPosition;
    // 转场或反压时提前结束：停止新采样，已提交的音画仍须排空。
    private bool stopCapture;
    // 锚点自愈的已重锚次数（见捕获循环里的锚点自愈段）
    private int reAnchors;
    private int failedReadbacks;


    // 判定与星球的时间源关系：判定走 hitTick（精确事件时刻），星球角度读
    // get_songposition_minusi（钉扎等步长值，帧末时刻）。钉扎在这里保持纯等步长、
    // 不做任何相位补偿；命中触发帧与越界帧的对齐由
    // Patch_PlayerControlUpdate.GetAngleThisFrame 负责（本帧现算）。
    // 历代补偿方案（钉扎赋值上补相位、按事件残差扣相位、星球读值处另设时间源）
    // 均实测形成反馈回路或前冲假象，已全部回退——详见 VideoRender 顶部结论。

    // ── 星球平滑度记账（只读诊断）────────
    // 必须先用数据区分两种成因，否则修法完全相反：
    //   · 匀速但每帧转角大（60fps/BPM200 约 12°/帧）= 帧率量化，属物理上限，
    //     只能靠提高输出帧率或成片运动模糊改善；
    //   · 「零位移帧」与「双倍位移帧」交替 = 真的丢帧/重复帧，60fps 可修。
    // 记账本身不改任何行为：只采样 chosenPlanet.angle 的帧间差分。
    private double lastSampleAngle;
    private bool hasSampleAngle;
    private int angleSamples;
    private int angleZeroFrames;
    private double angleMaxDelta;
    private double angleLastDelta;
    private int angleSpikeFrames;
    private int angleDiscontinuities;
    private double angleDeltaSum;

    // ── 星球「是否还在当前砖的弧段上」（判决性探针）──────────
    // 星球角度 = snappedLastAngle + 进度×(angleLength×方向)，所以对任何一帧，
    // prog = (angle − snappedLastAngle)×(isCW?1:−1) **必须**落在 [0, angleLength]。
    // 若星球相位被改写（lastHit 基准错、时钟与砖不同步），prog 会冲出这条带；
    // 若星球始终在带内，则几何完全正确，剩下的差异只可能是采样密度。
    // 这一段只读，不改任何行为。
    private double trackDevMin;
    private double trackDevMax;
    private int trackDevFrames;
    // 捕获就绪时的真实 dspTime（trampoline 探针基值）与是否已确认推进。
    // 游戏时钟被钉成虚拟值后，只有探针能回答"音频系统整体是否停摆"。
    private double realDspBase = double.NaN;
    private bool realDspAdvanced;
    // AwaitReplayAlive 用：上一帧是否已看到正的 songposition（连续两帧才算稳）
    private bool sawPositivePosition;

    // 渲染开始前玩家是否处于回放态。收尾按终态分支时用：
    // 成功=卸载（一次性消费）；取消/失败=还原到这里的模式，装弹原样保留
    // （2026-10-24 用户裁定：取消渲染不要卸载回放文件）。
    private bool wasPlayModeBeforeRender;
    // 只有「编码排空与合成均正常完成」的成功路径才置位。ReleaseGameControl 据此分支：
    // 置位=这份回放已被完整消费，卸载；默认假=取消/失败/紧急兜底，保留装弹。
    private bool consumeReplay;

    // 渲染起点：玩家点「渲染」时所在砖块。必须在重启/切模式之前抓取。
    private int requestedStartFloor;

    /// <summary>
    /// 优先使用录制范围内的单选砖。没有有效选砖时从这份回放的第一砖开始，
    /// 否则半途录制的回放会在起点校验时被拒播。GCS.checkpointNum 要等到
    /// scnEditor.Play() 才更新，不能拿上一局的值代替当前选区。
    /// </summary>
    internal static int ResolveRequestedStartFloor()
    {
        var replay = SpectreState.data;
        int first = Math.Max(0, replay?.StartTile ?? 0);
        int last = replay?.EndTile ?? int.MaxValue;
        try
        {
            if (ADOBase.editor != null && ADOBase.editor.SelectionIsSingle())
            {
                int selected = ADOBase.editor.selectedFloors[0].seqID;
                if (selected >= first && selected <= last) return selected;
            }
        }
        catch (Exception e)
        {
            try { Main.Log("[SpectreReplay] Could not read the selected floor, using replay start " + first + ": " + e.Message); } catch { }
        }

        return first;
    }

    private void Update()
    {
        // 反压可跨多个 Unity 帧，协程不会经过普通采样帧的 GetKeyDown。
        if (VideoRender.CaptureInProgress && !controlReleased && backpressureTiming.Waiting && StopRequestedByHotkey())
        {
            stopCapture = true;
            endingCapture = true;
        }
    }

    private void Start()
    {
        _jobClock = System.Diagnostics.Stopwatch.StartNew();
        StartCoroutine(Drive());
    }

    // 渲染启动链分段计时（2026-11-07 排查「用户开始后卡一段时间」）：
    // 每段一条 render timing 行，墙钟与作业相对毫秒并列，日志可直接对拍。
    private System.Diagnostics.Stopwatch _jobClock;
    private long _lastFrameTicks;
    // 编码器后台预启动（见 Phases 的等待期预启动段）：线程句柄给 TearDown/
    // 采集初始化逐帧等待，收场做限时 Join；异常留给主线程统一上报。
    private System.Threading.Thread _encoderPreStart;
    private volatile Exception _encoderPreStartError;

    private void DisposePreStartCandidate(VideoEncoder candidate)
    {
        if (candidate == null) return;
        // Begin 可能在 Spawn 后失败；给后台泵一个有界退出窗口，不能让预启动线程永久占住。
        // 超时后把唯一释放权交给收场清理；目录在确认泵退出前必须保留。
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            try { candidate.Dispose(); } catch (Exception ex) { Debug.LogException(ex); }
            bool active;
            try { active = candidate.HasActiveWorker; }
            catch { active = true; }
            if (!active) return;
            if (DateTime.UtcNow >= deadline)
            {
                if (encoderOwnership.RetainForDeferredCleanup(candidate))
                {
                    Debug.LogWarning("[SpectreReplay] 预启动 candidate 释放超时，转交后台收尾并保留临时目录");
                    return;
                }
                // 单预启动线程只会有一个 candidate；若不变量意外破坏，不放弃仍活跃资源。
                Debug.LogError("[SpectreReplay] 预启动 candidate 延迟交接冲突，继续保留并尝试释放");
                deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            }
            System.Threading.Thread.Sleep(100);
        }
    }

    private void LogTiming(string stage, string detail = null)
    {
        double ms = _jobClock == null ? -1 : _jobClock.Elapsed.TotalMilliseconds;
        Debug.Log("[SpectreReplay] render timing [" + stage + (string.IsNullOrEmpty(detail) ? "" : " " + detail)
            + "] job+"
            + ms.ToString("0", CultureInfo.InvariantCulture)
            + "ms @" + DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture));
    }

    // 外层手动驱动内层协程并兜异常（C# 不允许 try/catch 块体内 yield）
    private IEnumerator Drive()
    {
        IEnumerator inner = Phases();
        Exception failure = null;
        while (true)
        {
            // 任意捕获等待恢复前先结束取消；场景退出已归还全局状态，不能再进入内层回续。
            // 合成期继续等 worker 发布结果，由原终态路径判定已发布的成片。
            if ((cancelRequested || controlReleased) && !finalizingReplay)
            {
                NotifyCanceled();
                break;
            }
            object current;
            try
            {
                if (!inner.MoveNext())
                    break;
                current = inner.Current;
            }
            catch (Exception ex)
            {
                failure = ex;
                break;
            }
            yield return current;
        }
        if (failure != null)
        {
            if (failure is OperationCanceledException || cancelRequested)
            {
                NotifyCanceled();
            }
            else
            {
                Debug.LogException(failure);
                if (failure is VideoEncoder.PreStartException)
                {
                    var reason = VideoEncoder.ClassifyPreStartFailure(failure);
                    NotifyFailed(SpectreReplay.Ui.Loc.T(
                        VideoEncoder.PreStartFailureLocalizationKey(reason)));
                }
                else
                {
                    NotifyFailed(failure.Message);
                }
            }
        }
        TearDown();
    }

    private IEnumerator Phases()
    {
        int fps = Math.Max(1, options.SimulationFps);
        int outputFps = Math.Max(1, options.Fps);
        VideoRender.RenderRange range = renderRange.Enabled ? renderRange : VideoRender.RenderRange.Full;
        // 重开会清空选区。队列和 CPU 重试复用已冻结的起点，时间轴区间单独定位。
        requestedStartFloor = options.StartFloor ?? ResolveRequestedStartFloor();
        if (range.Enabled)
            requestedStartFloor = ResolveRangeStartFloor(range);
        options.StartFloor = requestedStartFloor;
        float tailSeconds = Mathf.Clamp(options.TailSeconds, 0f, 15f);
        // 音画偏移快照：-1 = 跟随游戏校准，≥0 = 显式毫秒覆盖。
        //
        // **为什么跟随校准。** 实机游玩时视觉时间轴比音频滞后校准量
        // （scrConductor.calibration_i = currentPreset.inputOffset/1000），这个滞后
        // 已被玩家的扬声器/耳机延迟补偿抵消，所以实机看起来是准的；离线渲染没有
        // 那道硬件补偿，校准会原样烧进成片 —— 音频比画面提前校准那么多。合成时
        // 平移整条混音轨即可复现实机观感（见 VideoEncoder.MuxWith）。
        // 校准是计算属性、随时读都新鲜，但必须在主线程快照：收尾线程不碰游戏状态。
        muxAudioOffsetSec = options.AudioOffsetMs < 0
            ? (double)scrConductor.calibration_i
            : options.AudioOffsetMs / 1000.0;
        var container = (VideoEncoder.OutContainer)Mathf.Clamp(options.Container, 0, 3);
        string outputPath = BuildOutputPath(container);
        VideoRender.Current.Output = outputPath;

        SetPhase(VideoRender.Phase.Restarting, "rendervideo.stage.restarting", "");
        // 渲染前停止试听和上一局的模拟尾音，避免重复混入成片。
        KeySoundPlayer.Stop();
        PrepareWorkspace(container);
        LogTiming("workspace");
        // **编码器在等待期后台预启动。** 实测（render timing）：ffmpeg 冷启动/
        // 杀软扫描会让构造+Begin 阻塞约 5 秒，而它原本落在采集初始化那一帧
        // ——用户开始游戏的瞬间正好撞上，这就是「开始后卡一段时间」的主因。
        // 构造与 Spawn 不碰 Unity API，整段放到后台线程：点击立即返回，等
        // 待期把进程起好，用户开始时零阻塞。ffmpeg 起来后本来就在等 stdin，
        // 提前起不改变任何行为。
        System.Diagnostics.Stopwatch encSw = System.Diagnostics.Stopwatch.StartNew();
        bool cleanCamera = (VideoSurface)options.Surface == VideoSurface.CleanCamera;
        bool hdr10 = options.Hdr10;
        if (options.Hdr10Requested && !hdr10)
            Debug.LogWarning("[SpectreReplay] HDR10 需要 CleanCamera、H.265 和 MP4/MKV/MOV，本次按 SDR 渲染。");
        bool tenBit = options.TenBit;
        int preW = cleanCamera ? options.Width : Screen.width;
        int preH = cleanCamera ? options.Height : Screen.height;
        CheckDiskBudget(outputPath, preW, preH, AudioSettings.outputSampleRate, 8);
        randomScope.Begin(options.FixedSeed, options.Seed);
        bool preFlip = cleanCamera;
        _encoderPreStartError = null;
        _encoderPreStart = new System.Threading.Thread(() =>
        {
            VideoEncoder enc = null;
            bool registered = false;
            try
            {
                enc = new VideoEncoder(encoderPath, rawVideoPath, outputPath,
                    preW, preH, outputFps,
                    (VideoEncoder.Quality)options.Quality, options.QualityTier, preFlip,
                    container,
                    (VideoEncoder.VideoCodec)options.Codec,
                    (VideoEncoder.RateControlMode)options.RateControl,
                    options.Crf, options.Cqp,
                    options.Bitrate, options.Preset,
                    hardware, tenBit, hdr10, options.Master);
                registered = encoderOwnership.TryRegister(enc);
                if (!registered)
                {
                    DisposePreStartCandidate(enc);
                    enc = null;
                    return;
                }
                enc.Begin();
                if (encoderOwnership.TryPublish(enc))
                    enc = null;
                else
                {
                    VideoEncoder owned = encoderOwnership.Abandon(enc);
                    enc = null;
                    DisposePreStartCandidate(owned);
                }
            }
            catch (Exception ex)
            {
                VideoEncoder owned = registered ? encoderOwnership.Abandon(enc) : enc;
                enc = null;
                DisposePreStartCandidate(owned);
                _encoderPreStartError = ex;
            }
            finally
            {
                encoderOwnership.EndPreStart();
            }
        });
        _encoderPreStart.IsBackground = true;
        encoderOwnership.StartPreStart(() => _encoderPreStart.Start());
        LogTiming("encoder-begin", encSw.ElapsedMilliseconds + "ms (pre-started while waiting)");
        SaveGlobalState(fps);

        // 记住渲染前的模式，供取消/失败收尾还原（成功路径不走还原，直接卸载）。
        // 渲染本身必须临时进回放态（SwitchToPlayMode），但不覆盖玩家的原始选择。
        wasPlayModeBeforeRender = SpectreState.PlayMode;

        // 渲染期推迟歌曲排程（见 Patch_VideoDeferStartMusic）：画面源冷启动的
        // 1.3s 不再实时烧掉倒计时，排程落到捕获循环内的虚拟时钟域。
        Patch_VideoDeferStartMusic.Arm();
        // 走既有回放启动链：编辑器 Play，普通关卡由玩家按键起跑；
        // Start_Rewind 补丁做完整性校验并开始回放，不额外重载普通关卡。
        SpectreState.PlayActions.SwitchToPlayMode();
        Patch_StartRewind.ResetRejectLog();

        // 把回放记录的倍速交给渲染钩子（见 VideoRender.SpeedOverride 与
        // Patch_VideoSpeedOverride）。**这一步不能省**：scnEditor.Play() 对
        // 程序化调用会把倍速压成 1x，然后立刻用它推导 song.pitch；不改回来，
        // TryStartPlayback 的倍速校验必然拒绝，回放永远不接管——现象就是
        // 「等待回放开始超时」而画面照常跑。录像若没记倍速则保持 1x。
        // 套用条件与 Start_Rewind 的校验期望严格同式：`QuickPitched ? PlaybackSpeed : 1.0`
        // （Patch_Lifecycle.cs:298）。两者必须一致，否则期望=1.0 而实际=1.5，
        // 校验拒绝、回放永不接管。
        // 注意 QuickPitched 与 playbackSpeed 在 scnEditor.Play()（:7233-7234）
        // 是成对写入的，录制侧（Patch_Lifecycle.cs:378/:437）也是同一时刻采样，
        // 所以不存在「非飙速却存了 1.5」的组合。
        bool quickPitched = SpectreState.data.QuickPitched is bool qp && qp;
        VideoRender.SpeedOverrideQuickPitched = quickPitched;
        VideoRender.SpeedOverride = quickPitched
            && SpectreState.data.PlaybackSpeed is double spd && spd > 0.0
            ? (float)spd
            : 1f;
        VideoRender.SpeedOverrideArmed = true;

        // scnEditor.Play() 按当前选区重写检查点，必须先选中解析好的起始砖。
        if (ADOBase.editor != null && ADOBase.editor.floors != null && ADOBase.editor.floors.Count > 1)
        {
            int floor = Mathf.Clamp(requestedStartFloor, 0, ADOBase.editor.floors.Count - 1);
            ADOBase.editor.SelectFloor(ADOBase.editor.floors[floor], cameraJump: false);
            GCS.checkpointNum = floor;
            ADOBase.editor.Play();
        }
        else
        {
            int floorLimit = ADOBase.lm != null && ADOBase.lm.listFloors != null ? ADOBase.lm.listFloors.Count - 1 : 0;
            GCS.checkpointNum = Mathf.Clamp(requestedStartFloor, 0, Math.Max(0, floorLimit));
            // 普通关卡首次渲染等待玩家起跑；自动 CPU 重试则按原生重开流程复位现场。
            if (isCpuRetry || autoRestart)
            {
                yield return RestartLevelForCpuRetry();
                if (cancelRequested)
                {
                    ClearCpuRetryStart();
                    NotifyCanceled();
                    yield break;
                }
                if (cpuRetryStartFailed)
                {
                    string failure = cpuRetryStartFailure;
                    ClearCpuRetryStart();
                    NotifyFailed(failure);
                    yield break;
                }
            }
        }

        SetPhase(VideoRender.Phase.WaitingPlayback, "rendervideo.stage.waiting", "");
        LogTiming("wait-user");
        playbackLive = false;
        yield return AwaitReplayAlive();
        // 顺序有意义：AwaitReplayAlive 在取消时是直接 return 的，playbackLive 会停在 false。
        // 若先判 !playbackLive，用户点了取消却收到"等待回放开始超时"的失败通知
        if (cancelRequested) { NotifyCanceled(); yield break; }
        if (!playbackLive)
        {
            NotifyFailed(playbackRejectReason ?? (LocalizationManager.GetLocalizedText("rendervideo.wait_timeout")
                + "：" + LocalizationManager.GetLocalizedText("rendervideo.replay_not_taken")));
            yield break;
        }

        scrConductor conductor = ADOBase.conductor;
        if (conductor == null || conductor.song == null)
        {
            NotifyFailed(LocalizationManager.GetLocalizedText("rendervideo.conductor_missing"));
            yield break;
        }

        // 就位：画面源 + 混音轨 + 编码器
        System.Diagnostics.Stopwatch setupSw = System.Diagnostics.Stopwatch.StartNew();
        if (options.Bga)
        {
            scrCamera capture = scrCamera.instance;
            bgaScope = new RenderBgaScope(capture?.Bgcamstatic, capture?.BGcam, capture?.camobj);
        }
        frames = new VideoFrameSource((VideoSurface)options.Surface, options.Width, options.Height, tenBit, hdr10,
            options.OverlayExcludeTypes, options.Bga);
        LogTiming("frame-src", setupSw.ElapsedMilliseconds + "ms");
        // 指针是否进成片，由设置决定；具体在哪一层画见 CursorOverlay 与 VideoFrameSource.Flight。
            // 10-bit（8 字节/像素）第一版禁用光标叠加：CursorOverlay 仍按 4 字节绘制。
        frames.DrawCursor = options.Cursor && !tenBit && !hdr10;
        // 指针轨迹随回放数据一起进来：有轨迹 = 位置走确定性时间轴（与画面同源，
        // 渲染快慢/管线波动都影响不到）；没有（旧回放）= 帧源回落到活体捕获。
        frames.CursorTrack = data?.CursorTrack;
        setupSw.Restart();
        mixdown = new VideoAudioTrack(wavPath, fps);
        CheckDiskBudget(outputPath, frames.Width, frames.Height, mixdown.SampleRate, mixdown.Channels, conductor.song.pitch);
        LogTiming("mixdown", setupSw.ElapsedMilliseconds + "ms");
        if (mixdown.Dead)
        {
            // 本地化标签 + 括号里的技术细节，与本文件其余两处音频失败一致。
            // DeathReason 本身多数以 "AudioRenderer." 开头，不能再拼同样的前缀。
            NotifyAudioFailed();
            yield break;
        }
        // 预启动尚未完成（后台线程还在被冷启动/杀软拖住）就等它收尾；
        // 预启动失败则整局失败——与旧路径在采集初始化时失败等价，只是更早。
        if (encoder == null && _encoderPreStart != null && _encoderPreStart.IsAlive)
        {
            LogTiming("encoder-prestart-join");
            var prestartWait = System.Diagnostics.Stopwatch.StartNew();
            while (encoder == null && _encoderPreStart.IsAlive
                && prestartWait.Elapsed.TotalSeconds < VideoEncoder.PreStartWaitSeconds && !cancelRequested)
                yield return null;
        }
        encoderOwnership.ClaimPublished(value => encoder = value);
        if (cancelRequested) { NotifyCanceled(); yield break; }
        if (_encoderPreStartError != null)
        {
            Debug.LogException(_encoderPreStartError);
            var reason = VideoEncoder.ClassifyPreStartFailure(_encoderPreStartError);
            NotifyFailed(SpectreReplay.Ui.Loc.T(VideoEncoder.PreStartFailureLocalizationKey(reason)));
            yield break;
        }
        if (encoder == null)
        {
            string key = VideoEncoder.PreStartFailureLocalizationKey(VideoEncoder.PreStartFailureReason.PreStartWaitTimeout);
            NotifyFailed(SpectreReplay.Ui.Loc.T(key));
            yield break;
        }
        blackout = new byte[frames.Budget.FrameBytes];
        if (frames.Width != preW || frames.Height != preH || frames.NeedsRowFlip != preFlip)
        {
            // 等待期改了分辨率/捕获来源：预启动参数作废，就地重建。正常路径
            // 尺寸不变不会进这里；真发生时这次冷启动成本与旧行为同价位。
            LogTiming("encoder-rebuild after resize");
            if (!EncoderPreStartOwnership<VideoEncoder>.CanReplaceAfterDispose(
                    encoder, current => current.Dispose(), current => current.HasActiveWorker))
            {
                // Dispose 超时或仍活跃时不能与旧泵竞争同一 rawVideoPath；保留 encoder 字段，
                // 让 TearDown 将它交给延迟清理并保留作业目录。
                throw new VideoEncoder.PreStartException(
                    VideoEncoder.PreStartFailureReason.Generic,
                    "encoder resize rebuild aborted: previous worker remains active");
            }
            encoder = null;
            setupSw.Restart();
            try
            {
                EncoderPreStartOwnership<VideoEncoder>.CreateAndBeginReplacement(
                    () => new VideoEncoder(encoderPath, rawVideoPath, outputPath,
                        frames.Width, frames.Height, outputFps,
                        (VideoEncoder.Quality)options.Quality, options.QualityTier, frames.NeedsRowFlip,
                        container,
                        (VideoEncoder.VideoCodec)options.Codec,
                        (VideoEncoder.RateControlMode)options.RateControl,
                        options.Crf, options.Cqp,
                        options.Bitrate, options.Preset,
                        hardware, tenBit, hdr10, options.Master),
                    value => encoder = value,
                    value => value.Begin());
            }
            // 已分类失败和取消原样交给 Drive；只为未分类失败补上本地化类型。
            catch (Exception ex) when (ex is not VideoEncoder.PreStartException && ex is not OperationCanceledException)
            {
                throw new VideoEncoder.PreStartException(
                    VideoEncoder.PreStartFailureReason.Generic,
                    "encoder prestart failed after capture resize", ex);
            }
            LogTiming("encoder-begin", setupSw.ElapsedMilliseconds + "ms (rebuilt)");
        }
        // 空闲池与在途/编码队列共享预算，不把每段各自的上限相加后再扩大池。
        setupSw.Restart();
        frames.Budget.EnsureCompatible(encoder.Budget);
        frames.SetSparePoolLimit(frames.Budget.SpareCapacity);
        Debug.Log("[SpectreReplay] render pipeline: " + frames.Budget);
        LogTiming("pool", setupSw.ElapsedMilliseconds + "ms");

        // ── 确定性渲染时钟（ADOFAIRenderer 同款机制，不再有兼容/兜底路径）──
        //
        // 旧架构：Transpiler 只能钉 r150 的 scrConductor.Update 一处，r149 等
        // 版本匹配不到就退回"音频游标自节奏"——游戏实时跑、捕获按音频游标
        // 凑帧，游戏时钟/unscaled 动画（JRP 雨滴）/成片时间轴三方各走各的钟，
        // 实测雨滴与画面彻底脱钩。
        //
        // 新架构：把 AudioSettings.dspTime 的 getter 本身钉到虚拟时钟（原生
        // detour，不经游戏方法体，任何版本、任何托管调用点一律生效），游戏
        // 时钟 = 基值 + 已捕获帧数/fps，与成片帧号严格锁定；captureFramerate
        // 让 Unity 缩放时间与 AudioRenderer 混音采样按同一步长推进。三类时钟
        // （游戏歌曲、unscaled 动画、离线混音）全部帧驱动，单一权威。
        // 普通关卡准备、等待起跑时继续走真实时钟；到这里回放已接管，
        // 才能冻结绝对时间并由捕获循环推进。编辑器已在准备期装好，沿用原路径。
        if (!UnscaledDeltaPin.Installed)
            UnscaledDeltaPin.Install(fps);
        // 普通关卡创建帧源时还未钉钟，InstallClockPatch 的预取会退出。
        // 在主线程补取一次，再放行歌曲排程，避免整次会话一直退回 JRP 墙钟。
        RenderOverlayCapture.PrimeAnchor();
        Time.captureFramerate = fps;
        UnscaledDeltaPin.InstallDsp();
        // 首次普通渲染不会再经过 ResetParticle；从真实谱面装饰关系补种已有自动粒子。
        // 此时已钉住时钟，避免手动起跑/预启动耗时改变它们在第一帧前的随机历史。
        randomScope.ApplyExisting(scrDecorationManager.instance?.allDecorations);
        // **顺序敏感**：dsp 钉扎与 captureFramerate 必须先于 Release——排程
        // （StartMusic 协程）读到的 dspTime 从此就是虚拟时钟，且从本帧起每个
        // Unity 帧都会被捕获，游戏时钟与原生音频逐帧锁定，倒计时从成片
        // 第 0 帧完整播出（推迟的缘由见 Patch_VideoDeferStartMusic）。
        Patch_VideoDeferStartMusic.Release();
        LogTiming("startmusic-released");
        ResetCountdownTextGate();

        RenderClock clock = new RenderClock(fps);
        clock.AnchorDsp(AudioSettings.dspTime);
        RenderClockSource.ActiveClock = clock;
        // 真实 dsp 探针基值：捕获循环用它做"音频系统整体停摆"的早期死检
        // （被钉的 getter 只返回虚拟值，探不出真实 dsp 是否在走）。
        realDspBase = UnscaledDeltaPin.RealDsp();
        Debug.Log("[SpectreReplay] renderClock: deterministic (dsp getter pinned, captureFramerate=" + fps + ")");

        // 接管视频背景（确定性步进，见 PinVideoPlayers 注释）
        PinVideoPlayers();
        clockSeconds = 0.0;
        delivered = 0;
        // 进度总数先给宽裕粗估：排程刚释放，songposition 尚未落地，EstimateFrames
        // 没有可靠起点；时间轴钉扎那一刻（见循环内 timelinePinned 段）按硬事实重算。
        VideoRender.Current.FramesTotal = Math.Max(outputFps,
            Mathf.CeilToInt((float)((ReplayEndSongPosition() + 6.0) * outputFps)));
        // 回放终点的绝对歌曲时间。**结束判定必须同时看它**，不能只等
        // is_playing 翻假——见循环里 endFrame 的说明。
        double replayEndSong = ReplayEndSongPosition();
        replayEndSongPosition = range.Enabled
            ? Math.Min(Math.Max(range.EndSongPosition, range.StartSongPosition), replayEndSong)
            : replayEndSong;
        replayEndSong = replayEndSongPosition;
        if (replayEndSong <= 0.0) replayEndSong = double.MaxValue;
        captureClock = System.Diagnostics.Stopwatch.StartNew();
        VideoRender.Current.Encoder = encoder.ActualEncoder ?? "";
        VideoRender.Current.Detail = Path.GetFileName(outputPath);
        SetPhase(VideoRender.Phase.Capturing, "rendervideo.stage.rendering", VideoRender.Current.Detail);
        LogTiming("capture-ready");

        // 捕获真正开始：之后的 Start_Rewind 二次触发都视为时间轴被重置
        // （见 Patch_StartRewind → NotifyPlaybackRestarted）。
        VideoRender.CaptureInProgress = true;
        int frameIndex = 0;
        int capturedFrames = 0;
        int outputFrameIndex = 0;
        bool rangeCaptureStarted = !range.Enabled;
        double rangeTrimSeconds = 0.0;
        // hardStop 是防死循环的保险丝。粗估总数 + 60s 起步，时间轴钉扎那一刻
        // 会按「锚点 → 回放终点」的硬事实收紧重算（见循环内 timelinePinned 段）。
        int hardStop = Mathf.CeilToInt(VideoRender.Current.FramesTotal / (float)outputFps * fps) + 60 * fps;
        int tailFrames = Mathf.CeilToInt(tailSeconds * fps);
        int endFrame = -1;
        bool wasPlaying = SpectreState.is_playing;
        // 时间轴钉扎状态：StartMusic 推迟后，锚点要等排程协程写定最终
        // dspTimeSong（fastTakeoff/skipOffset 修正也在那之后）才能取。
        bool timelinePinned = false;
        double pinnedElapsed = 0.0;
        int firstSoundKey = KeyEventIndex;
        double soundStart = double.NaN, soundRate = 0;

        while (frameIndex < hardStop && !cancelRequested && !stopCapture)
        {
            // 回读在途满时先排空再继续（反压）
            while (frames.InFlight >= frames.MaxInFlight && !cancelRequested && !stopCapture)
            {
                while (!Flush())
                {
                    yield return WaitForBackpressure(true);
                    if (stopCapture) break;
                }
                if (stopCapture) break;
                if (frames.InFlight < frames.MaxInFlight)
                    break;
                yield return WaitForBackpressure();
            }
            if (cancelRequested || stopCapture) break;

            // 反压期间跳过的 Update 不对应输出帧。在上一帧末恢复，确保下一帧
            // 从 Unity 原生时间步计算起就正常推进，而不是在 Update 后半途解冻。
            UnscaledDeltaPin.EndBackpressureWait();
            backpressureTiming.End(System.Diagnostics.Stopwatch.GetTimestamp());
            yield return new WaitForEndOfFrame();
            // 等待期间可能已退出/结束关卡；本帧不得再恢复音频、推进时钟或提交捕获。
            if (cancelRequested || stopCapture || controlReleased) break;

            // 像素已按这一时刻完成；下面推进的是下一模拟帧，不能用于本帧光标。
            double? frameSongPosition = VideoRender.TryReadPinnedPosition(out double renderedPosition)
                ? renderedPosition : (double?)null;

            // 早期帧逐帧计时：首帧与头几帧若慢，间隙会直接落在日志里
            long frameTicks = _jobClock.ElapsedMilliseconds;
            if (frameIndex <= 8)
            {
                long frameGap = _lastFrameTicks == 0 ? 0 : frameTicks - _lastFrameTicks;
                LogTiming("frame", frameIndex + (frameGap >= 200 ? " gap=" + frameGap + "ms" : ""));
            }
            _lastFrameTicks = frameTicks;

            // Quartz's first Update may discard input queued during source setup;
            // seed once after that boundary so held keys survive into the first frame.
            if (frameIndex == 0)
                ReplayPlayer.SyncQuartzHeld();

            // 编辑器/后台聚焦策略可能暂停全局音频，渲染期间强制开启（离线混音依赖它）
            AudioListener.pause = false;

            // **真实 dsp 早期死检。** 游戏时钟已被钉成虚拟值，从被钉的 getter
            // 探不出音频系统是否整体停摆（2026-11-08 他人日志：5 秒只走
            // 0.005s，混音全静音）；真实 dsp 走 trampoline 探针。探针不可用
            // （NaN）就不判死——交给 mixdown.Dead 的静默兜底。给 120 帧窗
            // （正常远超 0.25s），没达标就是环境问题，早死早清楚。
            if (!realDspAdvanced && !double.IsNaN(realDspBase))
            {
                double realNow = UnscaledDeltaPin.RealDsp();
                if (!double.IsNaN(realNow))
                {
                    if (realNow - realDspBase > 0.25)
                    {
                        realDspAdvanced = true;
                    }
                    else if (frameIndex >= 120)
                    {
                        Debug.LogWarning("[SpectreReplay] 渲染中止：真实 dsp 冻结（起点 "
                            + realDspBase.ToString("0.000") + "，现在 "
                            + realNow.ToString("0.000") + "）");
                        NotifyFailed(LocalizationManager.GetLocalizedText("rendervideo.dsp_frozen"));
                        yield break;
                    }
                }
            }

            // ── 手动提前结束（渲染页的「提前结束键」）──────────────────────
            // 与 cancelRequested 是**两件不同的事**：后者是「中止、不留成品」
            // （Esc / 离开试玩 / 时间轴被重置），走 NotifyCanceled 丢弃一切；
            // 这里玩家要的恰恰是成品——按到哪就导出到哪，状态必须是 Completed。
            // 所以只钉 endFrame（循环的唯一下一出口），绝不碰 cancelRequested。
            //
            // 钉在当前帧而不是加尾巴：设置项的语义是「导出到按键那一刻」，
            // 加 tailSeconds 会让成片比玩家看到的终点长几秒，无从解释。
            // 这一帧本身仍会被 CaptureFrame/Grab 采到（endFrame 在 :482 才生效）。
            if (StopRequestedByHotkey())
            {
                endFrame = frameIndex;
                Debug.Log("[SpectreReplay] render stopped by hotkey at frame " + frameIndex
                    + " (" + (frameIndex / (double)fps).ToString("0.00") + "s)");
            }

            // 结算转场等场景切换后相机已销毁，提前收尾
            if (scrCamera.instance == null && endFrame < 0)
                endFrame = frameIndex + Mathf.Min(tailFrames, fps);

            // 整屏模式下窗口尺寸变化即中止（帧序列无法延续）
            if (frames.ScreenResized)
            {
                Debug.LogWarning("[SpectreReplay] 渲染中止：窗口分辨率 "
                    + frames.SrcWidth + "x" + frames.SrcHeight + " → "
                    + Screen.width + "x" + Screen.height);
                NotifyFailed(LocalizationManager.GetLocalizedText("rendervideo.resolution_changed"));
                yield break;
            }

            // conductor 是开局时抓的局部引用，但捕获循环跨结算转场持续运行：转场期间
            // conductor 或其 song 可能先被销毁（下面读 pitch 会 NRE，且协程异常会绕过
            // NotifyFailed，让作业卡在 Captifying 直到用户手动取消）。与相机同理按
            // "提前收尾"处理，不当作致命错误；这一帧照常推进时钟与捕获，画面已是结算。
            if (conductor != null && conductor.song != null)
            {
                // 虚拟时钟推进：每个捕获帧一次，且必须发生在本帧游戏更新之前
                // ——游戏在本帧读到的 dsp/unscaled 时间 = 上一帧 + 1/fps，与
                // Unity captureFramerate 对缩放时间的推进语义一致（先步进后更新）。
                // TickFrame 与 Advance 必须同点同频：前者驱动被钉的 dspTime/unscaled
                // getter，后者驱动 RenderClock（Transpiler 换入的调用点），错拍
                // 就是同一帧内两套时间。
                UnscaledDeltaPin.TickFrame();
                clock.Advance();
                double elapsed = clock.Time;
                double pitch = conductor.song.pitch;

                // ── 时间轴钉扎（等排程真正落地后的第一个游玩态帧）──────────
                // StartMusic 推迟释放后，它的协程还要等 0.1s 缩放时间才写定最终
                // dspTimeSong（fastTakeoff/skipOffset 的修正也在那之后），此刻起锚
                // 才是游戏最终时间轴。起锚必须取 **dsp 公式值**（音乐实际发声的
                // 那条时间轴），不能取 songposition_minusi——倒计时里它走压缩
                // 时间轴，且渲染期还被我们自己的 Pin 补丁钉着（读它=读回声，
                // 2026-11-01 实测差 0.408s）。锚定同时把进度总数与死循环保险丝
                // 从粗估换成「锚点 → 回放终点」的硬事实。
                if (!timelinePinned && scrController.instance != null
                    && (scrController.instance.state == States.Countdown
                        || scrController.instance.state == States.Checkpoint
                        || scrController.instance.state == States.PlayerControl
                        || conductor.hasSongStarted))
                {
                    double audioAnchor = (AudioSettings.dspTime - conductor.dspTimeSong
                        - (double)scrConductor.calibration_i) * conductor.song.pitch - conductor.addoffset;
                    VideoRender.PinTimeline(audioAnchor);
                    anchorSongPosition = audioAnchor;
                    pinnedElapsed = elapsed;
                    timelinePinned = true;
                    double timelineStart = range.Enabled
                        ? Math.Max(audioAnchor, range.StartSongPosition)
                        : audioAnchor;
                    int timelineStop = replayEndSongPosition > timelineStart
                        ? Mathf.CeilToInt((float)((replayEndSongPosition - timelineStart) / pitch * fps))
                        : 0;
                    int leadFrames = range.Enabled ? 0 : Mathf.CeilToInt((float)(pinnedElapsed * fps));
                    VideoRender.Current.FramesTotal = RenderFrameSchedule.OutputFrames(Mathf.Max(1,
                        leadFrames + timelineStop + tailFrames), fps, outputFps);
                    hardStop = Math.Max(hardStop, frameIndex + timelineStop + 60 * fps);
                    int countdownTickCount = Mathf.Max(1, conductor.countdownTicks);
                    float countdownSpeed = Mathf.Max(0.01f, conductor.countdownSpeedMultiplier);
                    double countdownEnd = (countdownTickCount - 1) * conductor.crotchetAtStart / countdownSpeed;
                    Debug.Log("[SpectreReplay] render timeline pinned: anchor=" + audioAnchor.ToString("0.000")
                        + "s countdownEnd=" + countdownEnd.ToString("0.000") + "s ticks=" + countdownTickCount
                        + " (倒计时从成片完整播出)");
                    LogTiming("timeline-pinned");
                }

                if (frameIndex < fps * 10 && reAnchors < 4)
                {
                    // **倒计时期间跳过阈值巡检。** 起锚已取 dsp 公式（音频真值），
                    // 倒计时里 pin 与 unpinnedNow 本应重合；这里的跳过只是防御——
                    // 阈值巡检的比较源 unpinnedNow 在倒计时里语义完好，但万一出现
                    // 分叉，追锚的时机也应该等进拍之后（倒计时里烧掉重锚次数，
                    // 正片就没了保险）。
                    bool countingNow = scrController.instance != null
                        && scrController.instance.state == States.Countdown;
                    if (!countingNow && timelinePinned)
                    {
                        double unpinnedNow = (AudioSettings.dspTime - conductor.dspTimeSong
                            - (double)scrConductor.calibration_i) * pitch - conductor.addoffset;
                        // anchorSongPosition 对应第一次钉轴的时刻，导出准备期的时间只扣一次。
                        double sincePin = (elapsed - pinnedElapsed) * pitch;
                        double wantPin = anchorSongPosition + sincePin;
                        if (Math.Abs(wantPin - unpinnedNow) > 0.75)
                        {
                            anchorSongPosition = unpinnedNow - sincePin;
                            reAnchors++;
                            Debug.Log("[SpectreReplay] timeline re-anchored: was " + wantPin.ToString("0.000")
                                + "s, game at " + unpinnedNow.ToString("0.000") + "s (attempt " + reAnchors + ")");
                            if (reAnchors >= 4)
                            {
                                // 顶满重锚次数 = 游戏时钟根本没跟上（实测：音乐源无
                                // clip 时 songposition 恒 0，回放在起点反复死亡）。
                                // 继续渲染只会产出冻结画面 + 黑帧的长废片，明确中止。
                                NotifyFailed(LocalizationManager.GetLocalizedText("rendervideo.reanchor_loop"));
                                yield break;
                            }
                        }
                    }
                }

                // 进拍强制重锚（2026-11-01 第一版）已撤销：它把 songposition_minusi
                // 当「游戏真值」读，但渲染期间这个属性被我们自己的 VideoPinSet/
                // PinGet 钉着——读到的是自己时间轴的回声，实测把锚往回拉 0.787s，
                // 随后与阈值巡检打架（attempt 2 又拉回去）。正确的修法是起锚直接
                // 取 dsp 公式值（见 audioAnchor），锚对了就不再需要任何进拍修正。

                // 纯等步长钉扎：每帧固定推进 pitch/fps，不做任何相位补偿。
                // 两版补偿都被实测否掉（见 VideoRender 里「星球越过真实判定点」的
                // 结论），其中按残差扣除那版会形成反馈回路、把回放整体推迟一帧。
                if (timelinePinned)
                {
                    VideoRender.PinnedSongPosition = anchorSongPosition + (elapsed - pinnedElapsed) * pitch;
                }
            }
            else
            {
                if (endFrame < 0)
                    endFrame = frameIndex + Mathf.Min(tailFrames, fps);
                // conductor 已销毁（结算转场）也要推进：这一帧照样被捕获，
                // 虚拟时钟停在旧值会让下一帧的游戏更新读到倒退的时间。
                UnscaledDeltaPin.TickFrame();
                clock.Advance();
            }

            bgaScope?.EndFrame();
            bgaScope?.RefreshAudio();

            // A timeline range is a time interval, not merely a pair of floor
            // numbers. The game must still advance from the selected floor to
            // the exact start so its camera/planet state is correct, but those
            // simulation frames must not enter the exported tracks. Audio is
            // consumed during the warm-up to keep AudioRenderer's ring buffer
            // aligned, then its matching prefix is removed after Seal().
            if (!rangeCaptureStarted
                && RangeStartReached(range.Enabled, frameSongPosition, range.StartSongPosition))
            {
                rangeCaptureStarted = true;
                rangeTrimSeconds = RenderMuxPolicy.RangeAudioTrim(mixdown.Seconds, ref muxAudioOffsetSec);
                outputFrameIndex = 0;
                Debug.Log("[SpectreReplay] render range capture begins at song="
                    + VideoRender.PinnedSongPosition.ToString("0.000") + "s (requested "
                    + range.StartSongPosition.ToString("0.000") + "s)");
            }

            if (UseKeySounds == true && !options.Bga && timelinePinned && conductor != null && conductor.song != null)
            {
                double rate = conductor.song.pitch;
                double start = anchorSongPosition - pinnedElapsed * rate;
                if (soundStart != start || soundRate != rate)
                {
                    soundStart = start;
                    soundRate = rate;
                    mixdown.MixKeySounds = KeySoundPlayer.ForExport(firstSoundKey, start, rate,
                        mixdown.SampleRate, mixdown.Channels);
                }
            }
            mixdown.CaptureFrame();
            int repeats = rangeCaptureStarted
                ? RenderFrameSchedule.Repeats(outputFrameIndex, fps, outputFps)
                : 0;
            if (repeats > 0)
            {
                captureRepeats.Enqueue(repeats);
                frames.Grab(capturedFrames++, frameSongPosition);
            }
            if (rangeCaptureStarted)
                outputFrameIndex++;
            frameIndex++;

            // 星球平滑度记账（见字段注释）：采样本帧星球角度与上一帧求差。
            // 取不到（结算转场/未进游玩态）就跳过，不把 null 当 0。
            try
            {
                scrPlanet sampled = scrController.instance != null
                    && scrController.instance.playerOne != null
                    && scrController.instance.playerOne.planetarySystem != null
                    ? scrController.instance.playerOne.planetarySystem.chosenPlanet : null;
                if (sampled != null)
                {
                    double a = sampled.angle;
                    if (hasSampleAngle)
                    {
                        double d = Math.Abs(a - lastSampleAngle);
                        if (d > Math.PI)
                        {
                            // **跳变，不是运动。** HandlePause 里 scrMisc.mod(angle, 2π)
                            // 会把绝对角折回一圈内，换砖时的基准差异也会产生这种大跳；
                            // 把它当运动量统计会得出「35864°/帧」这种荒谬数字。
                            angleDiscontinuities++;
                        }
                        else
                        {
                            angleSamples++;
                            if (d < 1e-6) angleZeroFrames++;
                            if (d > angleMaxDelta) angleMaxDelta = d;
                            // 尖峰判据：比前一帧位移大一倍以上且超过 0.05rad（约 3°），
                            // 且仍在 π 以内——说明这一帧把上一帧该转的量补上了（丢帧形态）。
                            if (angleLastDelta > 1e-6 && d > angleLastDelta * 2.0 && d > 0.05)
                                angleSpikeFrames++;
                            angleDeltaSum += d;
                            angleLastDelta = d;
                        }
                    }

                    lastSampleAngle = a;
                    hasSampleAngle = true;

                    // 弧段内进度探针（见字段注释）：算星球跑出 [0, angleLength]
                    // 多远。freeroam 砖的 angleLength 可为 0，无需排除——那种帧
                    // 本来就没有弧段约束，出现偏离正是要看见的东西。
                    if (sampled.currfloor != null)
                    {
                        double dir = sampled.planetarySystem.isCW ? 1.0 : -1.0;
                        double prog = (a - sampled.snappedLastAngle) * dir;
                        double len = sampled.currfloor.angleLength;
                        double dev = prog < 0.0 ? prog : ((prog > len ? prog - len : 0.0));
                        if (dev < trackDevMin) trackDevMin = dev;
                        if (dev > trackDevMax) trackDevMax = dev;
                        if (Math.Abs(dev) > 0.05) trackDevFrames++;
                    }
                }
            }
            catch
            {
                // 诊断不该影响渲染：取不到角度就算了
            }

            // 音频游标（真实捕获进度）单独记账：它是 drift 巡检的**唯一权威指标**。
            // 时钟（clockSeconds）无论来自确定性时钟还是音频游标，都不能兼作诊断基准
            // ——否则 drift 退化成"时钟减自己"的恒等式，永远 0ms，失锁将无法被发现。
            double rawAudioSeconds = mixdown.Seconds;
            double audioSeconds = rawAudioSeconds;
            if (audioSeconds <= 0.0)
                audioSeconds = frameIndex / (double)fps;
            else if (audioSeconds < clockSeconds - 0.25)
                audioSeconds = clockSeconds;
            clockSeconds = Math.Max(clockSeconds, audioSeconds);

            if (frameIndex % (fps * 5) == 0)
            {
                string diskWarning = RenderDiskBudget.Check(RenderDiskBudget.Demand(tempDir, outputPath, 0, 0));
                if (diskWarning.Length > 0) Debug.LogWarning("[SpectreReplay] disk check unavailable: " + diskWarning);
                double ideal = frameIndex / (double)fps;
                // **这一段必须自己做空值防护。** 上面 :261 已经因为"跨结算转场时
                // conductor/song 会被销毁"而加了同样的判断，这里漏了：一旦转场后
                // 恰好撞上 5 秒巡检，NRE 会被 Drive() 接住并转成 NotifyFailed ——
                // 结果是**一行诊断日志把整场渲染判死**，而且用户看到的是一句英文
                // "Object reference not set..."，跟渲染本身毫无关系。
                // 诊断只该是诊断：取不到就少打两个字段，绝不该影响作业。
                bool live = conductor != null && conductor.song != null;
                double unpinned = live
                    ? (AudioSettings.dspTime - conductor.dspTimeSong - (double)scrConductor.calibration_i)
                    * conductor.song.pitch - conductor.addoffset
                    : double.NaN;
                Debug.Log($"[SpectreReplay] renderClock f={frameIndex} audio={rawAudioSeconds:0.0000}s used={clockSeconds:0.0000}s ideal={ideal:0.0000}s "
                        + $"drift={(rawAudioSeconds - ideal) * 1000.0:0.0}ms sr={mixdown.SampleRate} ch={mixdown.Channels} "
                        + (live
                            ? $"pitch={conductor.song.pitch:0.00} pin={VideoRender.PinnedSongPosition:0.000} dspPos={unpinned:0.000}"
                            : $"pitch=- pin={VideoRender.PinnedSongPosition:0.000} dspPos=n/a (conductor gone)"));
            }

            while (!Flush())
            {
                yield return WaitForBackpressure(true);
                if (stopCapture) break;
            }
            backpressureTiming.End(System.Diagnostics.Stopwatch.GetTimestamp());

            // 回放事件耗尽时回放引擎会自动停止，以此判定进入结尾
            bool playing = SpectreState.is_playing;
            if (endFrame < 0 && wasPlaying && !playing)
            {
                endFrame = frameIndex + tailFrames;
                Debug.Log("[SpectreReplay] replay exhausted at frame " + frameIndex + ", tail to " + endFrame);
            }
            wasPlaying = playing;

            // ── 时间轴终点兜底（**正常收尾的唯一可靠出口**）────────────────
            //
            // 上面那个 is_playing 翻假依赖 PumpInput 把最后一条事件灌完，而
            // PumpInput 挂在 PlayerControl_Update / UpdateInput 上——关卡**通关后
            // 这两条链就不再运行**（进结算态）。于是 is_playing 永远不会翻假，
            // 循环一路跑到 hardStop，用户看到的就是「进度 100% 了一直不结束、
            // 也不保存」。2026-10-23 实测：预估 19831 帧，实际跑到 23526 帧
            // 仍未收尾，最后靠手动停止键才保存。
            //
            // 所以按**时间轴**判定：钉扎位置越过回放终点（+尾巴）就收尾。
            // 这个判据不依赖任何 Update 链是否还在跑。
            if (endFrame < 0 && VideoRender.PinnedSongPosition >= replayEndSong)
            {
                endFrame = frameIndex + tailFrames;
                Debug.Log("[SpectreReplay] replay reached end of timeline at frame " + frameIndex
                    + " (song=" + VideoRender.PinnedSongPosition.ToString("0.000")
                    + "s, end=" + replayEndSong.ToString("0.000") + "s), tail to " + endFrame);
            }

            // 一旦定下收尾帧就置位：之后的 Start_Rewind（官方关卡通关自动转场）
            // 属于自然结束，不能被当作「回放被重新开始」而中止作业。
            if (endFrame >= 0)
                endingCapture = true;

            if (endFrame >= 0 && frameIndex >= endFrame)
                break;
            if (mixdown.Dead)
            {
                NotifyAudioFailed();
                yield break;
            }
        }

        // 捕获循环已结束：之后再有 Start_Rewind 属于正常收尾/重开，不该再中止作业
        VideoRender.CaptureInProgress = false;
        // 不等 GPU/编码器排空：最后一帧捕获后立即交还音频设备，后台只读封好的 WAV。
        mixdown.Seal();

        // TryTake 已将像素移出回读队列。尾段切场可在编码器拒收后结束捕获，
        // 此时即使 InFlight 已清零，作业仍持有最后一帧，必须重试交付。
        while ((frames.InFlight > 0 || pendingPixels != null) && !cancelRequested)
        {
            while (!Flush()) yield return WaitForBackpressure(true);
            if (frames.InFlight > 0)
                yield return WaitForBackpressure();
        }

        backpressureTiming.End(System.Diagnostics.Stopwatch.GetTimestamp());
        if (cancelRequested) { NotifyCanceled(); yield break; }

        if (!RenderOutputPolicy.DrainComplete(frames.InFlight, delivered, capturedFrames))
        {
            NotifyFailed("GPU readback drain incomplete (delivered=" + delivered
                + ", captured=" + capturedFrames + ", inFlight=" + frames.InFlight + ")");
            yield break;
        }

        // hardStop 是防死循环的保险丝（FramesTotal + 60s），不是正常出口。
        // 走到这里说明回放始终没有发出停止信号，endFrame 一直没定下来，循环被硬砍。
        // 若不拦截，下面会照常 mux 出一段**提前截断**的视频，并上报 Completed ——
        // 用户拿到一个看起来成功、实际缺了结尾的文件。宁可明确失败。
        if (frameIndex >= hardStop)
        {
            NotifyFailed(LocalizationManager.GetLocalizedText("rendervideo.capture_overrun")
                + " (" + frameIndex + " / " + VideoRender.Current.FramesTotal + " frames)");
            yield break;
        }

        // ── 合成收尾：**搬到后台线程** ────────────────────────────────────
        //
        // 这一段是整个渲染里最长的同步等待，而它偏偏发生在用户最想看到结果
        // 的那一刻。两处耗时：
        //
        //   ○ FinishVideo 排空：queue.CompleteAdding() 之后要等泵线程把**积压在
        //     队列里的所有帧**全写进 ffmpeg 管道。队列上限约 256 MiB，主线程此时
        //     已停止送帧、无事可做，纯等 —— 编码器跟不上时就是数秒冻结。
        //   ○ MuxWith：起第二个 ffmpeg 把视频与音频合成。即便 -c:v copy 不重编码，
        //     也要把整个成片读一遍、写一遍，几百 MB 就是几秒。
        //
        // 两者都不碰 Unity API（纯 Process / File），所以技术上可以离开主线程。
        // 主线程只保留三件必须在主线程做的事：mixdown.Seal()（写 WAV 头，很快）、
        // 阶段显示、以及结束上报（要调 Notification / 本地化）。
        //
        // **为什么不在这里 yield 分帧而是整段交给工作线程**：排空是「等别人干完活」，
        // 不是「我们自己有活要分摊」。分帧让出只是把冻结切成许多 16ms 的小卡顿，
        // 用户看到的仍是界面不响应；而工作线程能真正做到并行。
        VideoRender.Current.CaptureSeconds = captureClock?.Elapsed.TotalSeconds ?? 0;
        captureClock = null;
        VideoRender.Current.EtaSeconds = -1;
        SetPhase(VideoRender.Phase.Finalizing, "rendervideo.stage.finalizing", Path.GetFileName(outputPath));
        if (mixdown.Dead)
        {
            NotifyFailed(LocalizationManager.GetLocalizedText("rendervideo.audio_failed")
                + " (" + mixdown.DeathReason + ")");
            yield break;
        }
        if (range.Enabled && !rangeCaptureStarted)
        {
            Debug.LogError("[SpectreReplay] Render range start was not reached before playback ended");
            NotifyFailed(SpectreReplay.Ui.Loc.T("status.render_failed"));
            yield break;
        }
        if (range.Enabled)
        {
            try
            {
                if (rangeTrimSeconds > 0.0)
                    TrimWavPrefix(wavPath, rangeTrimSeconds, mixdown.SampleRate, mixdown.Channels);
                // 即使预热短到无须裁切，也已抵扣了部分合成偏移。
                RenderRecovery.Save(tempDir, rawVideoPath, wavPath, outputPath, muxAudioOffsetSec, false,
                    options.Master, options.GainDb);
            }
            catch (Exception ex)
            {
                Debug.LogError("[SpectreReplay] Render range audio trim failed: " + ex);
                NotifyFailed(SpectreReplay.Ui.Loc.T("status.render_failed"));
                yield break;
            }
        }

        // 先停输入接管、保留回放与键音。排空仍可能失败，CPU 重试必须能复用原输入。
        // 合成窗口暂停录制/回放模式，避免进关重新接管或录制器清空保留的数据。
        finalizingReplay = true;
        ReleaseGameControl();

        StartFinalizeOnWorker();

        // 等后台收尾。**必须继续驱动协程而不是阻塞等待**：主线程若在这里 Join，
        // 卡顿原样回来了，只是从 ffmpeg 的等待换成了我们自己的等待。
        //
        // 主动取消由后台线程在排空和合成时检查。等它确认是否已发布成片再上报结果。
        while (!finalizeDone)
            yield return null;
        VideoRender.Current.DrainSeconds = drainSeconds;
        VideoRender.Current.MuxSeconds = muxSeconds;
        Debug.Log("[SpectreReplay] " + VideoRender.Diagnostics());

        if (!string.IsNullOrEmpty(finalizedOutputPath))
        {
            outputPath = finalizedOutputPath;
            VideoRender.Current.Output = outputPath;
        }

        if ((cancelRequested || finalizeError is OperationCanceledException)
            && string.IsNullOrEmpty(finalizedOutputPath))
        {
            // MuxWith publishes only after a complete uncanceled mux. Cancellation cleans
            // its private staging file, never a path that may belong to someone else.
            NotifyCanceled();
            yield break;
        }

        if (finalizeError != null)
        {
            // mux 失败 ≠ 全损：视频流此刻已完整编码（捕获耗时的部分已经花完了）。
            // 把 raw 视频 + wav 抢救到输出目录并附手动合成命令，再让异常走正常失败上报。
            // **必须在主线程做**：RescueMuxFailure 读 VideoRender.Current.Output 并写
            // Debug.Log，两者都不是线程安全的。
            if (finalizeErrorFromMux)
                RescueMuxFailure(finalizeError);
            // **不能 `throw finalizeError;`**——那样会把堆栈重置成这一行，
            // 真正出错的位置（在 ffmpeg 排空还是合成里）就丢了。
            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(finalizeError).Throw();
        }

        consumeReplay = true;
        ConsumeLoadedReplay();
        TriggerMessage(LocalizationManager.GetLocalizedText("rendervideo.done") + "\n" + outputPath, extra: 2f);
        // 顶替统计进完成日志：上一帧顶替（hasError 兜底）不进提示条（它不该被
        // 感知到），但排查「画面有微顿」时这是第一现场。黑帧只剩开局连败形态。
        if (frames.SubstituteCount > 0 || frames.SubstituteMissing > 0 || failedReadbacks > 0)
        {
            Debug.Log("[SpectreReplay] 回读顶替统计：重复上一帧 "
                + frames.SubstituteCount + " 帧，黑帧 " + (failedReadbacks + frames.SubstituteMissing)
                + " 帧（回读 hasError 共 " + (frames.SubstituteCount + frames.SubstituteMissing + failedReadbacks) + " 次）");
        }
        // 钉扎本身不做任何相位补偿（纯等步长），这里没有偏移量可报。
        // 星球平滑度记账结果：零位移帧 = 画面冻住（该转没转），尖峰帧 = 补转
        // （丢帧形态）。两者都接近 0 而最大位移很大，就是纯帧率量化——那种
        // 情况下 60fps 的观感上限由物理决定，只能靠提帧率或成片插帧。
        if (angleSamples > 0)
        {
            Debug.Log("[SpectreReplay] 星球弧段探针：越界帧 " + trackDevFrames + " 帧"
                + "，越界最小 " + (trackDevMin * 180.0 / Math.PI).ToString("0.00") + "°"
                + "，最大 " + (trackDevMax * 180.0 / Math.PI).ToString("0.00") + "°");
            double avgDeg = angleSamples > 0 ? angleDeltaSum / angleSamples * 180.0 / Math.PI : 0.0;
            Debug.Log("[SpectreReplay] 星球平滑度记账：有效采样 " + angleSamples
                + " 帧（另跳变 " + angleDiscontinuities + " 帧，属换砖折角/复位，不计入）"
                + "，零位移 " + angleZeroFrames + " 帧，尖峰 " + angleSpikeFrames
                + " 帧，平均帧间位移 " + avgDeg.ToString("0.0") + "°"
                + "，最大 " + (angleMaxDelta * 180.0 / Math.PI).ToString("0.0") + "°");
        }
        Debug.Log("[SpectreReplay] replay video complete: " + outputPath);
        ReportEnd(SpectreAPI.RenderEndStatus.Completed, outputPath, null);
    }

    /// <summary>
    /// 把「排空编码器 + 合成音轨」交给工作线程。
    ///
    /// **为什么可以离开主线程**：FinishVideo 与 MuxWith 只碰 Process / File / 队列，
    /// 不读 Unity 的任何状态（相机、时间、音频都已不再需要）。这是把它搬走的
    /// 前提，也是唯一的依据——不是「看起来可以」。
    ///
    /// **为什么用裸 Thread 而不是 Task.Run**：收尾阶段需要明确创建后台工作线程，
    /// 不需要 Task 的延续调度。线程是后台线程，游戏退出时不会拖住进程。
    /// </summary>
    private void StartFinalizeOnWorker()
    {
        finalizeDone = false;
        finalizeError = null;
        finalizeErrorFromMux = false;
        finalizedOutputPath = null;
        VideoEncoder enc = encoder;
        string wav = wavPath;
        double audioOffset = muxAudioOffsetSec;
        finalizeWorker = new System.Threading.Thread(() =>
        {
            try
            {
                var phaseClock = System.Diagnostics.Stopwatch.StartNew();
                enc.FinishVideo(() => cancelRequested);
                drainSeconds = phaseClock.Elapsed.TotalSeconds;
                phaseClock.Restart();
                try
                {
                    SaveRecoveryRecord(wav, audioOffset);
                    finalizedOutputPath = enc.MuxWith(wav, audioOffset, () => cancelRequested, gainDb: options.GainDb);
                }
                catch (Exception muxEx)
                {
                    finalizeErrorFromMux = true;
                    throw muxEx;
                }
                finally { muxSeconds = phaseClock.Elapsed.TotalSeconds; }
            }
            catch (Exception ex)
            {
                finalizeError = ex;
            }
            finally
            {
                finalizeDone = true;
            }
        })
        {
            IsBackground = true,
            Name = "SpectreReplay.VideoFinalize"
        };
        finalizeWorker.Start();
    }

    // All recovery metadata is frozen before capture; only promote the reserved byte.
    private void SaveRecoveryRecord(string wav, double offset)
        => RenderRecovery.MarkComplete(tempDir);

    private void RescueMuxFailure(Exception cause)
    {
        // Retain the only complete tracks even if the disk cannot fit a manifest
        // or the legacy rescue copy. Cleanup must never erase this work.
        preserveWorkspace = true;
        try
        {
            string target = VideoRender.Current.Output;
            RenderRecovery.Save(tempDir, rawVideoPath, wavPath, target, muxAudioOffsetSec,
                master: options.Master, gainDb: options.GainDb);
            RenderRecovery.Refresh(Path.Combine(Main.Loader.Path, "RenderTemp"));
            string dir = Path.GetDirectoryName(target) ?? "";
            string stem = Path.GetFileNameWithoutExtension(target);
            string videoCopy = Path.Combine(dir, stem + "_videoonly" + Path.GetExtension(rawVideoPath));
            string audioCopy = Path.Combine(dir, stem + "_audioonly" + Path.GetExtension(wavPath));
            File.Copy(rawVideoPath, videoCopy, overwrite: false);
            File.Copy(wavPath, audioCopy, overwrite: false);
            string arguments = RenderMuxPolicy.Arguments(videoCopy, audioCopy, target, muxAudioOffsetSec,
                options.Master, options.GainDb, false);
            Debug.Log("[SpectreReplay] mux 失败但已抢救原始流: " + videoCopy + "\n  " + audioCopy
                + "\n  手动合成: " + RenderMuxPolicy.Quote(encoderPath) + " " + arguments
                + "\n  失败原因: " + cause.Message);
        }
        catch (Exception ex)
        {
            Debug.Log("[SpectreReplay] mux 备用副本未完成，原始轨道仍保留在 " + tempDir + ": " + ex.Message);
        }
    }

    private IEnumerator RestartLevelForCpuRetry()
    {
        // 预算从原生重开请求之前开始，不能把 ResetCustomLevel 交给 Unity 嵌套等待：
        // 原生重复 Wipe 只走 onCancel，而 ResetCustomLevel 没传它，complete 会永远为 false。
        const double WaitBudgetSeconds = 10.0;
        var waitClock = System.Diagnostics.Stopwatch.StartNew();
        if (cancelRequested) yield break;
        cpuRetryPreviousController = scrController.instance;
        if (cpuRetryPreviousController == null)
        {
            cpuRetryStartFailed = true;
            cpuRetryStartFailure = "level controller missing before CPU retry restart";
            yield break;
        }

        Exception restartError = null;
        try
        {
            // 与 Fail2_Update 相同：自定义关卡原地 Reset，内置关卡重载并替换 controller。
            if (ADOBase.customLevel != null)
                cpuRetryRestartWaits.Push(cpuRetryPreviousController.ResetCustomLevel());
            else
                cpuRetryPreviousController.Restart();
        }
        catch (Exception ex) { restartError = ex; }

        try
        {
            while (true)
            {
                if (cancelRequested)
                    yield break;
                if (restartError != null)
                {
                    cpuRetryStartFailed = true;
                    cpuRetryStartFailure = "CPU retry restart failed: " + restartError.Message;
                    Debug.LogException(restartError);
                    yield break;
                }
                if (waitClock.Elapsed.TotalSeconds >= WaitBudgetSeconds)
                {
                    cpuRetryStartFailed = true;
                    cpuRetryStartFailure = "CPU retry restart did not reach a fresh start within 10s"
                        + " (state=" + (scrController.instance != null ? scrController.instance.state.ToString() : "<none>") + ")";
                    yield break;
                }

                if (cpuRetryRestartWaits.Count > 0)
                {
                    IEnumerator pending = cpuRetryRestartWaits.Peek();
                    bool advanced = false;
                    object next = null;
                    try
                    {
                        advanced = pending.MoveNext();
                        if (advanced) next = pending.Current;
                        else
                        {
                            cpuRetryRestartWaits.Pop();
                            (pending as IDisposable)?.Dispose();
                        }
                    }
                    catch (Exception ex) { restartError = ex; }
                    if (restartError != null || !advanced)
                        continue;
                    if (next is IEnumerator nested)
                    {
                        cpuRetryRestartWaits.Push(nested);
                        continue;
                    }
                    // 当前游戏 ResetCustomLevel 只 yield null。未知的原生等待不能再
                    // 委托 Unity（否则预算/取消又会失效），应明确失败而不是提前跳过。
                    if (next != null)
                    {
                        restartError = new InvalidOperationException("unsupported CPU retry restart wait: " + next.GetType().FullName);
                        continue;
                    }
                    yield return null;
                    continue;
                }

                scrController controller = scrController.instance;
                // 只能在 Reset 完整退出后接受原地现场；内置关卡则必须等到新 controller。
                bool ready = controller != null && controller.setupComplete
                    && (ReferenceEquals(controller, cpuRetryPreviousController)
                        ? ADOBase.customLevel != null && !ADOBase.customLevel.isLoading
                        : true);
                if (ready)
                {
                    cpuRetryStartController = controller;
                    int floorLimit = ADOBase.lm != null && ADOBase.lm.listFloors != null
                        ? ADOBase.lm.listFloors.Count - 1 : 0;
                    GCS.checkpointNum = Mathf.Clamp(requestedStartFloor, 0, Math.Max(0, floorLimit));

                    // 只跳过 WaitForStartCo 最后的按键等待；cutscene 与首次手动起跑不变。
                    if (controller.state == States.Start && !controller.isCutscene && !controller.levelWasSkipped)
                    {
                        controller.levelWasSkipped = true;
                        cpuRetryStartSignalSet = true;
                    }
                    yield break;
                }
                yield return null;
            }
        }
        finally { DisposeCpuRetryRestartWaits(); }
    }

    private void DisposeCpuRetryRestartWaits()
    {
        while (cpuRetryRestartWaits.Count > 0)
        {
            try { (cpuRetryRestartWaits.Pop() as IDisposable)?.Dispose(); }
            catch (Exception ex)
            {
                cpuRetryStartFailed = true;
                cpuRetryStartFailure = cpuRetryStartFailure ?? "CPU retry restart cleanup failed: " + ex.Message;
                Debug.LogException(ex);
            }
        }
    }

    private void ClearCpuRetryStart()
    {
        DisposeCpuRetryRestartWaits();
        if (cpuRetryStartSignalSet && cpuRetryStartController != null)
        {
            // 只撤自己的置位：Awake_Rewind 在起跑瞬间会把它清回 false，
            // 但取消可能发生在起跑前——留着会让玩家的下一次手动跳关被吞。
            cpuRetryStartController.levelWasSkipped = false;
        }
        cpuRetryStartSignalSet = false;
        cpuRetryStartFailed = false;
        cpuRetryStartFailure = null;
        cpuRetryPreviousController = null;
        cpuRetryStartController = null;
    }

    private IEnumerator AwaitReplayAlive()
    {
        // 10 秒真实预算：正常倒计时约 2.1 s，余量留给场景加载慢 / 外部 mod 抢时序
        const double WaitBudgetSeconds = 10.0;
        System.Diagnostics.Stopwatch waitClock = System.Diagnostics.Stopwatch.StartNew();
        long lastPollMs = -1;
        bool levelStartSeen = false;
        while (waitClock.Elapsed.TotalSeconds < WaitBudgetSeconds)
        {
            if (cancelRequested)
                yield break;
            // 等待起跑时全局回放仍可能被外部入口替换；作业只能接管启动时绑定的对象。
            if (!ReferenceEquals(sourceReplay, SpectreState.data))
            {
                cancelRequested = true;
                yield break;
            }
            long pollMs = _jobClock.ElapsedMilliseconds;
            if (lastPollMs >= 0 && pollMs - lastPollMs >= 200)
                LogTiming("gap-wait", (pollMs - lastPollMs) + "ms");
            lastPollMs = pollMs;

            // 编辑器/后台聚焦策略可能暂停全局音频。倒计时与歌曲调度全靠音频时钟，
            // 等待期就把这条按住（捕获循环里同样每帧这么做）
            AudioListener.pause = false;

            scrConductor conductor = ADOBase.conductor;
            scrController controller = scrController.instance;
            bool counting = controller != null && controller.state == States.Countdown;
            bool inPlay = controller != null && controller.state == States.PlayerControl;
            // 检查点开局的状态：从中间砖块起播时，倒计时整段都在这个状态里放完
            // （scrController.OnMusicScheduled 的检查点分支不经过 States.Countdown）
            bool checkpointing = controller != null && controller.state == States.Checkpoint;
            double songNow = conductor != null ? conductor.songposition_minusi : 0.0;

            // 关卡已经在跑（歌已开始 / 已进 PlayerControl）而回放仍未接管：
            // 这是**确定的失败**，不是「还没就绪」。继续空转到 10 秒只会把
            // 真正的现场拖丢，还让用户以为渲染卡住。立即停下并报明原因。
            //
            // **三个条件必须同时成立才早退**：关卡已在跑、回放仍未接管、
            // 且确实有一条校验拒绝记录。少任何一条都保持原语义继续等：
            // Start_Rewind 会连发多次（前一发被拒、后一发成功是常态），
            // 只看其中一条会误杀本来能成功的那些轮次。
            // 检查点开局没有 States.Countdown 这一段（见下方 ② 的说明），把关卡
            // 「已经在跑」的判断补上 Checkpoint，否则从中间起播时回放若始终没接管，
            // 这里会把一次确定的失败拖成 10 秒空转才报超时。
            // 推迟排程也算"关卡已启动"：rewind 链已接受回放、StartMusic 只是被
            // 存而未发——校验拒绝要能照常走下面的早退分支，不能拖成超时。
            bool levelRunning = (conductor != null && conductor.hasSongStarted) || counting || inPlay || checkpointing
                || Patch_VideoDeferStartMusic.Pending;
            if (!levelStartSeen && levelRunning)
            {
                levelStartSeen = true;
                LogTiming("level-start");
            }
            if (!SpectreState.is_playing)
            {
                if (levelRunning && !string.IsNullOrEmpty(Patch_StartRewind.LastReject))
                {
                    playbackRejectReason = Patch_StartRewind.LastReject;
                    yield break;
                }
                yield return null;
                continue;
            }
            if (conductor != null && counting)
            {
                // 下面两个数只进日志、不进判断：报出这段倒计时的长度，方便复测者
                // 核对成片开头是否真的覆盖整段（负数 songposition = 还在歌曲 0 s 之前）。
                int countdownTickCount = Mathf.Max(1, conductor.countdownTicks);
                float countdownSpeed = Mathf.Max(0.01f, conductor.countdownSpeedMultiplier);
                double countdownEnd = (countdownTickCount - 1) * conductor.crotchetAtStart / countdownSpeed;
                Debug.Log("[SpectreReplay] render starts during countdown: songposition=" + songNow.ToString("0.000")
                    + "s countdownEnd=" + countdownEnd.ToString("0.000") + "s ticks=" + countdownTickCount
                    + " (state=Countdown)");
                LogTiming("takeover-countdown");
                playbackLive = true;
                yield break;
            }

            if (Patch_VideoDeferStartMusic.Pending)
            {
                // StartMusic 已被推迟存储：rewind 链已接受回放，排程等捕获就绪
                // 才发生。此刻倒计时还没开始——成片将从倒计时第一拍完整录制，
                // 画面源冷启动的 1.3s 不再实时烧掉它（2026-11-08 用户实测：
                // 接管时 songposition=-1.266s，捕获就绪时锚点已 +0.03s）。
                LogTiming("takeover-deferred");
                playbackLive = true;
                yield break;
            }

            bool freshStartPosition = songNow >= 0.0 && songNow < 1.0;
            if (conductor != null && conductor.hasSongStarted
                && (checkpointing || inPlay || freshStartPosition))
            {
                Debug.Log("[SpectreReplay] render starts at song live: songposition=" + songNow.ToString("0.000")
                    + "s state=" + (controller != null ? controller.state.ToString() : "<无控制器>")
                    + (checkpointing ? " (检查点前导倒计时，非 Countdown 状态)" : ""));
                LogTiming("takeover-live");
                playbackLive = true;
                yield break;
            }

            bool positiveNow = conductor != null && songNow > 0.0;
            if (inPlay && positiveNow)
            {
                if (sawPositivePosition)
                {
                    LogTiming("takeover-play");
                    playbackLive = true;
                    yield break;
                }
                sawPositivePosition = true;
            }
            else
            {
                // 允许一次抖动：只在"回到非正/非播放态"时清零，避免被单帧
                // State 切换（PlayerControl 与 Countdown 都可能闪一下）骗过去
                sawPositivePosition = false;
            }
            yield return null;
        }

        var blocks = SpectreAPI.SnapshotBlocks();
        var blockText = new System.Text.StringBuilder();
        foreach (var kv in blocks)
        {
            if (blockText.Length > 0) blockText.Append("; ");
            blockText.Append(kv.Key).Append(':').Append(kv.Value);
        }
        Debug.Log("[SpectreReplay] 等待回放开始超时，现场状态："
            + " waited=" + waitClock.Elapsed.TotalSeconds.ToString("F1") + "s"
            + " PlayMode=" + SpectreState.PlayMode
            + " RecordMode=" + SpectreState.RecordMode
            + " is_playing=" + SpectreState.is_playing
            + " songLive=" + (ADOBase.conductor != null && ADOBase.conductor.hasSongStarted)
            + " state=" + (scrController.instance != null ? scrController.instance.state.ToString() : "<无控制器>")
            + " blocks=" + (blockText.Length == 0 ? "无" : blockText.ToString()));
    }

    // 按序交付已完成的帧。回读失败由帧源用「上一个成功帧」顶替（VideoFrameSource
    // TryTake），这里只剩真正的最后防线：上个成功帧缺位（开局连败）时才黑帧。
    private byte[] pendingPixels;
    private Action<byte[]> pendingRecycle;

    private bool Flush()
    {
        while (true)
        {
            if (pendingPixels == null)
            {
                if (!frames.TryTake(out int index, out byte[] pixels, out bool failed)) return true;
                pendingRepeats = captureRepeats.Dequeue();
                if (failed || pixels == null)
                {
                    Debug.LogWarning("[SpectreReplay] readback failed at frame " + index
                        + ", and no previous frame to repeat — black frame substituted");
                    failedReadbacks++;
                    if (failedReadbacks == 10)
                    {
                        Debug.LogWarning("[SpectreReplay] 已替换 10 个黑帧（开局连败形态）："
                            + "回读反复失败，建议改用「纯净相机」画面来源、降低渲染帧率，或更新显卡驱动");
                    }
                    pendingPixels = blackout;
                    pendingRecycle = null;
                }
                else
                {
                    // RecycleOrHold：保留帧（回读失败的顶替源）在泵写完后不回池，
                    // 其余照常回池——见 VideoFrameSource.RecycleOrHold 的时序说明。
                    pendingPixels = pixels;
                    pendingRecycle = frames.RecycleOrHold;
                }
            }
            if (!encoder.TrySubmit(pendingPixels, pendingPixels.Length, pendingRepeats, pendingRecycle, () => cancelRequested))
                return false;
            // A successful handoff ends this stall before processing another FIFO entry.
            backpressureTiming.End(System.Diagnostics.Stopwatch.GetTimestamp());
            // 成功入队才转移所有权；失败/取消由 TearDown 归还尚未交付的这一帧。
            pendingPixels = null;
            pendingRecycle = null;
            delivered++;
            deliveredOutputFrames += pendingRepeats;
            VideoRender.Current.FramesDone = deliveredOutputFrames;
            // 剩余时间 = 未交付帧数 ÷ 捕获以来平均交付速率；
            // 前半秒速率未成形（首帧含回读建立开销）时不给估计，避免开局跳变
            if (captureClock != null && delivered > 0)
            {
                double elapsedSeconds = captureClock.Elapsed.TotalSeconds;
                double rate = deliveredOutputFrames / elapsedSeconds;
                VideoRender.Current.EtaSeconds = elapsedSeconds >= 0.5 && rate > 0.01
                    ? Math.Max(0.0, (VideoRender.Current.FramesTotal - deliveredOutputFrames) / rate)
                    : -1;
            }
        }
    }

    internal string PipelineDiagnostics()
        => (frames?.Budget?.ToString() ?? "buffers=not-started")
            + "; flight_peak=" + (frames?.PeakInFlight ?? 0)
            + "; readback_fifo_pending=" + (frames?.InFlight ?? 0)
            + "; readback={" + frames?.ReadbackTiming + "}; copy={" + frames?.CopyTiming + "}"
            + "; queue_peak_observed=" + (encoder?.ObservedQueuePeak ?? 0)
            + "; pipe_write={" + encoder?.PipeWriteTiming + "}; " + backpressureTiming;

    private WaitForEndOfFrame WaitForBackpressure(bool encoderQueue = false)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!encoderQueue && backpressureTiming.ReadbackTimedOut(now))
            throw new TimeoutException("GPU readback stalled for 5 seconds while waiting for the FIFO head");
        backpressureTiming.Begin(encoderQueue, now);
        // 只在帧末轮询：yield null 会在 Update 后恢复，再捕获同帧就会漏掉一步模拟。
        // 普通方法在 Drive 的异常边界内执行，且跨连续轮询保持暂停；下一捕获帧
        // 安排前或 RestoreGlobalState 卸载时钟时统一恢复，不交给嵌套协程收尾。
        UnscaledDeltaPin.BeginBackpressureWait();
        return new WaitForEndOfFrame();
    }

    private void ReleasePendingFrame()
    {
        byte[] pixels = pendingPixels;
        Action<byte[]> recycle = pendingRecycle;
        pendingPixels = null;
        pendingRecycle = null;
        recycle?.Invoke(pixels);
    }

    /// <summary>
    /// 渲染中「提前结束键」是否在本帧被按下。
    ///
    /// 键值来自配置（<see cref="Settings.RenderStopKey"/>），可能被手改成任意整数，
    /// 所以**先 <see cref="Enum.IsDefined"/> 再转换**：裸 <c>(KeyCode)int</c> 转出来的
    /// 越界枚举喂进 <c>Input.GetKeyDown</c> 会抛 <c>ArgumentException</c>，而这里在捕获
    /// 协程里——异常会被 Drive() 接住转成 NotifyFailed，用户看到一句与键位毫无关系的
    /// 报错，整场渲染白跑。宁可当「没按」处理（返回 false），设置页里也能重新选一次。
    ///
    /// 不额外排除 Escape：它根本走不到这里。游戏按 Esc 会走 <c>scnEditor.SwitchToEditMode</c>，
    /// 被 <see cref="SpectreReplay.Features.Replay.Patch_SwitchToEditMode"/> 转成
    /// <see cref="CancelForSceneExit"/> 置上 <c>cancelRequested</c>，而捕获循环在轮询本方法
    /// **之前**（:334）就按取消跳出了。也就是说 Esc 永远是「中止、不留成品」。
    /// 改绑界面同样绑不上它：<c>OnGui.RowHotkey</c> 在等待按键期间把 Esc 当「取消」吃掉。
    /// </summary>
    private static bool StopRequestedByHotkey()
    {
        if (!Settings.RenderStopOn)
            return false;
        int key = Settings.RenderStopKey;
        if (!Enum.IsDefined(typeof(KeyCode), key))
            return false;
        return Input.GetKeyDown((KeyCode)key);
    }

    private int ResolveRangeStartFloor(VideoRender.RenderRange range)
    {
        var floors = ADOBase.lm?.listFloors;
        if (floors == null || floors.Count == 0)
            return requestedStartFloor;

        int floor = 0;
        for (int i = 0; i < floors.Count; i++)
        {
            if (floors[i].entryTime <= range.StartSongPosition)
                floor = i;
            else
                break;
        }

        int minFloor = SpectreState.data?.StartTile ?? 0;
        int maxFloor = SpectreState.data?.EndTile ?? (floors.Count - 1);
        return Mathf.Clamp(floor, Mathf.Max(0, minFloor), Mathf.Max(0, maxFloor));
    }

    private static bool RangeStartReached(bool enabled, double? frameSongPosition,
        double rangeStartSongPosition)
        => !enabled || (frameSongPosition.HasValue
            && frameSongPosition.Value + 1e-6 >= rangeStartSongPosition);

    /// <summary>
    /// 回放终点的歌曲时间（绝对秒）。取两者较大值：
    ///   ① 谱面终点砖的 <c>entryTime</c>（<c>data.EndTile</c>，缺省用最后一砖）；
    ///   ② 最后一个按键事件的 <c>SongPosition</c>。
    ///
    /// <para><b>② 不能省。</b>长条/间奏的尾巴不在 <c>entryTime</c> 里，而
    /// <c>EndTile</c> 也可能早于实际最后按键。只按 ① 算会让终点偏早——
    /// 这正是「进度条 100% 了还在渲染」的成因之一。</para>
    /// </summary>
    private static double ReplayEndSongPosition()
    {
        double songEnd = 0.0;
        try
        {
            var floors = ADOBase.lm?.listFloors;
            if (floors != null && floors.Count > 1)
            {
                int end = floors.Count - 1;
                if (SpectreState.data.EndTile is int et && et >= 0 && et < floors.Count)
                    end = et;
                songEnd = floors[end].entryTime;
            }
            var keys = SpectreState.data?.KeyEvents;
            if (keys != null && keys.Count > 0)
                songEnd = Math.Max(songEnd, keys[keys.Count - 1].SongPosition);
        }
        catch
        {
            // 纯估算：取不到就沿用已有值
        }
        return songEnd;
    }

    /// <summary>删除选区开始前已经捕获的 float32 PCM 前缀。</summary>
    private static void TrimWavPrefix(string path, double seconds, int sampleRate, int channels)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path) || seconds <= 0.0) return;
        if (sampleRate <= 0 || channels <= 0) throw new InvalidDataException("invalid audio format");

        string temporary = path + ".trim." + Guid.NewGuid().ToString("N");
        try
        {
            using (FileStream input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (FileStream output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] header = new byte[44];
                int headerLength = 0;
                while (headerLength < header.Length)
                {
                    int read = input.Read(header, headerLength, header.Length - headerLength);
                    if (read <= 0) throw new InvalidDataException("audio WAV header is incomplete");
                    headerLength += read;
                }
                if (header[0] != (byte)'R' || header[1] != (byte)'I'
                    || header[2] != (byte)'F' || header[3] != (byte)'F'
                    || header[8] != (byte)'W' || header[9] != (byte)'A'
                    || header[10] != (byte)'V' || header[11] != (byte)'E')
                    throw new InvalidDataException("audio WAV header is invalid");

                long available = Math.Max(0L, input.Length - 44L);
                long declared = BitConverter.ToUInt32(header, 40);
                long dataBytes = Math.Min(available, declared);
                long bytesPerFrame = checked((long)channels * 4L);
                // 预热帧数先换算为秒再扣除延迟，浮点尾差可能使整数帧少裁一帧。
                long trimFrames = (long)Math.Floor(seconds * sampleRate + 1e-7);
                long trimBytes = Math.Min(dataBytes, checked(trimFrames * bytesPerFrame));
                long remaining = dataBytes - trimBytes;

                Array.Copy(BitConverter.GetBytes((uint)Math.Min(remaining + 36L, uint.MaxValue)), 0, header, 4, 4);
                Array.Copy(BitConverter.GetBytes((uint)Math.Min(remaining, uint.MaxValue)), 0, header, 40, 4);
                output.Write(header, 0, header.Length);
                input.Position = 44L + trimBytes;
                byte[] buffer = new byte[64 * 1024];
                long left = remaining;
                while (left > 0)
                {
                    int count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                    if (count <= 0) throw new EndOfStreamException("audio WAV data is truncated");
                    output.Write(buffer, 0, count);
                    left -= count;
                }
            }

            try
            {
                File.Replace(temporary, path, null);
            }
            catch (PlatformNotSupportedException)
            {
                File.Copy(temporary, path, true);
                File.Delete(temporary);
            }
            catch (IOException)
            {
                File.Copy(temporary, path, true);
                File.Delete(temporary);
            }
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    private string BuildOutputPath(VideoEncoder.OutContainer container)
    {
        string dir = options.OutputDirectory;
        // 原为 catch { } 完全静默：输出目录不可创建/不可写（用户自填路径、权限不足、
        // 路径含非法字符）时这里什么都不说，最终用户只看到"渲染失败"的通知，
        // 根因要靠猜。渲染本身会带着 ffmpeg 的错误结束，流程照旧往下走，
        // 这里只负责把根因写进日志。
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex)
        {
            Debug.Log("[SpectreReplay] 渲染输出目录无法创建: \"" + dir + "\" —— "
                + ex.GetType().Name + ": " + ex.Message
                + "（请检查 设置→视频渲染 的输出目录是否可写、路径是否合法）");
        }
        string song = SpectreState.data.SongName is string s && !string.IsNullOrEmpty(s)
            ? s : "Replay";
        // 谱面作者常用 TMP 富文本做渐变歌名（逐字母 <color=#…>）——必须先剥标签再消毒：
        // 否则标签括号被逐字符替换成下划线，文件名膨胀数百字符，超出 MAX_PATH 后 ffmpeg
        // 打开输出直接 EINVAL(-22)（真实案例：~600 字符名 → mux 失败）。与 CreateFileName 同序
        song = System.Text.RegularExpressions.Regex.Replace(song, "<[^>]*>", "");
        song = Replay.ReplayManager.RemoveInvalidPathChars(song).Trim('_', ' ');
        if (song.Length == 0) song = "Replay";
        string ext = VideoEncoder.ExtensionOf(container);
        // MAX_PATH 防线：总路径预算 250，扣除目录/时间戳前缀/扩展名/冲突后缀占位
        int budget = 250 - dir.Length - ext.Length - 40;
        if (budget < 16) budget = 16;
        if (song.Length > budget)
            song = song.Substring(0, budget).TrimEnd('_', ' ');
        string name = "Render_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + song;
        return RenderOutputCommit.FindAvailablePath(Path.Combine(dir, name + ext), "_");
    }

    private void PrepareWorkspace(VideoEncoder.OutContainer container)
    {
        // **每次作业一份唯一临时目录。** 收尾线程超时后清理会被推迟到后台
        // （见 DeferCleanupAfterWorker，最长等 40 分钟），而 CloseJob() 在 TearDown
        // 末尾就放行了下一次渲染。若共用 "RenderTemp" 这一个固定路径，推迟的清理
        // 删掉的会是**新作业正在写**的那份目录——旧实现注释说「留一个目录远好过
        // 毁掉成片」，可下一轮开工的第一件事正是把它删掉重建。唯一目录让两边的
        // 生命周期彻底解耦：清理只删自己那份，迟到多久都伤不到别人。
        string tempRoot = Path.Combine(Main.Loader.Path, "RenderTemp");
        tempDir = Path.Combine(tempRoot, "job_" + DateTime.Now.ToString(
            "yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture));
        try
        {
            Directory.CreateDirectory(tempDir);
        }
        catch (Exception ex)
        {
            Debug.Log("[SpectreReplay] 渲染临时目录创建失败: \"" + tempDir + "\" —— "
                + ex.GetType().Name + ": " + ex.Message);
        }
        PruneStaleRenderTemps(tempRoot);
        // 中间文件按容器选扩展：muxer 按扩展名选，VP9 流写进 .mp4 在 ffmpeg 4.x 是
        // experimental（拒绝写入，渲染首帧即死）。.mkv（matroska）VP9/H.264 通吃；
        // 非 webm 目标编码器写的是 H.264，.mp4 中间文件各版本皆宜
        rawVideoPath = Path.Combine(tempDir,
            options.Master ? "temp_video.mov" : container == VideoEncoder.OutContainer.WebM ? "temp_video.mkv" : "temp_video.mp4");
        wavPath = Path.Combine(tempDir, "audio.wav");
        // Reserve a durable marker before rendering can fill the disk. A crash
        // or failed later manifest write must not expose complete tracks to pruning.
        RenderRecovery.Save(tempDir, rawVideoPath, wavPath, VideoRender.Current.Output, muxAudioOffsetSec, false,
            options.Master, options.GainDb);
    }

    private void CheckDiskBudget(string output, int width, int height, int sampleRate, int channels, double? playbackPitch = null)
    {
        double end = ReplayEndSongPosition();
        if (renderRange.Enabled)
            end = Math.Min(Math.Max(renderRange.EndSongPosition, renderRange.StartSongPosition), end);
        // 捕获实际从选定砖（区间渲染则为区间前的砖）起跑，不是从整首歌的 0 秒起跑。
        double start = 0;
        var floors = ADOBase.lm?.listFloors;
        if (floors != null && floors.Count > 0)
            start = floors[Mathf.Clamp(requestedStartFloor, 0, floors.Count - 1)].entryTime;
        double speed = sourceReplay?.PlaybackSpeed ?? 1;
        if (ADOBase.isLevelEditor && sourceReplay?.QuickPitched != true) speed = 1;
        var levelData = ADOBase.editor?.levelData ?? ADOBase.customLevel?.levelData;
        double chartPitch = levelData != null ? levelData.pitch / 100.0 : (ADOBase.lm?.pitch_forUnityUseOnly ?? 1);
        // 第一处检查尚未重开，用谱面 pitch × 本次回放倍速；第二处用已接管导体的真实 pitch。
        double seconds = RenderDiskBudget.DurationSeconds(end, start, playbackPitch ?? chartPitch * speed, options.TailSeconds);
        long videoBytes = options.Master ? RenderDiskBudget.MasterVideoBytes(seconds, width, height, options.Fps)
            : RenderDiskBudget.VideoBytes(seconds, width, height, options.Fps, options.Bitrate, options.RateControl, options.QualityTier);
        long audioBytes = checked((long)Math.Ceiling(seconds * sampleRate * (double)channels * 4 + 44));
        long trimTempBytes = RenderRangeTrimTempBytes(renderRange.Enabled, audioBytes);
        long outputAudio = options.Master ? checked((long)Math.Ceiling(seconds * sampleRate * 2.0 * 3 + 65536)) : audioBytes / 4;
        string warning = RenderDiskBudget.Check(RenderDiskBudget.Demand(tempDir, output,
            checked(videoBytes + audioBytes + trimTempBytes), checked(videoBytes + outputAudio)));
        if (warning.Length > 0)
        {
            Debug.LogWarning("[SpectreReplay] disk estimate unavailable: " + warning);
            TriggerMessage(SpectreReplay.Ui.Loc.T("render.disk.unknown") + "\n" + warning, type: NotifType.Warning);
        }
    }

    private static long RenderRangeTrimTempBytes(bool rangeEnabled, long estimatedAudioBytes)
        => rangeEnabled ? Math.Max(0L, estimatedAudioBytes) : 0L;

    /// <summary>
    /// 清掉历史作业遗留的临时目录（崩溃、强杀、断电留下的几百 MB）。
    ///
    /// **只动修改时间早于 12 小时的子目录。** 正在跑的作业目录不可能这么旧，
    /// 而延迟清理线程持有的是它自己那一份完整路径（见 DeferCleanupAfterWorker），
    /// 删别人的旧目录不会伤到任何在跑的作业。全程 best-effort：磁盘/权限问题
    /// 只记日志，绝不影响本次渲染。
    /// </summary>
    private static void PruneStaleRenderTemps(string tempRoot)
    {
        try
        {
            if (!Directory.Exists(tempRoot)) return;
            DateTime cutoff = DateTime.UtcNow.AddHours(-12);
            foreach (string stale in Directory.GetDirectories(tempRoot))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(stale) > cutoff) continue;
                    if (File.Exists(Path.Combine(stale, RenderOutputCommit.StagingRecordName))) continue;
                    if (RenderRecovery.RetainWorkspace(stale)) continue;
                    Directory.Delete(stale, true);
                }
                catch (Exception ex)
                {
                    Debug.Log("[SpectreReplay] 清理旧渲染临时目录失败: \"" + stale + "\" —— "
                        + ex.GetType().Name + ": " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.Log("[SpectreReplay] 枚举旧渲染临时目录失败: "
                + ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ── 倒计时文本门复位 ─────────────────────────────────────────────
    // scrCountdown.Update 的三段文本逻辑（GET READY / 3-2-1 / GO）全部要求
    // !controller.goShown。常规开局走 press-to-start 的 ShowGetReady() 复位，
    // 而渲染的自动启动不经过它——上一局留下的 goShown=true 会让整段倒计时
    // 一个字都不显示：GO 只会在开拍前的装载窗口里闪一次（那时 dspTimeSong
    // 还是上一局的旧域，num2 > GetCountdownTime 瞬间满足、GO 闪完即清），
    // 成片里连 GO 都看不到（2026-11-08 用户实测）。这里显式复位文本门，
    // 只作用于从第 0 块起播的正常倒计时（检查点前导的数字走 goShown||fastTakeoff
    // 的另一条分支，复位反而会杀掉它）。
    private void ResetCountdownTextGate()
    {
        try
        {
            if (GCS.checkpointNum != 0)
                return; // 检查点起播：前导文本走另一条分支，不能复位
            scrController controller = scrController.instance;
            if (controller == null)
                return;
            bool wasShown = controller.goShown;
            controller.goShown = false;
            controller.curCountdown = 0;
            scrUIController.instance?.txtCountdown?.GetComponent<scrCountdown>()?.ShowGetReady();
            if (wasShown)
                Debug.Log("[SpectreReplay] 倒计时文本门已复位（上一局遗留的 goShown=true 会让成片整段无字）");
        }
        catch (Exception ex)
        {
            // 文本门复位失败只影响显示，绝不能带崩渲染装配
            Debug.LogWarning("[SpectreReplay] 倒计时文本门复位失败: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private void SaveGlobalState(int fps)
    {
        savedCaptureFramerate = Time.captureFramerate;
        savedTargetFrameRate = Application.targetFrameRate;
        savedVSyncCount = QualitySettings.vSyncCount;
        savedRunInBackground = Application.runInBackground;
        savedAudioPause = AudioListener.pause;
        savedCheckpointNum = GCS.checkpointNum;
        globalStateSaved = true;

        // 解除垂直同步 + 后台继续运行（渲染耗时较长，切窗口不中断）。
        // captureFramerate **不在这里设**：设了它倒计时也按 1/fps 每帧推进，
        // 而"等待回放"阶段每帧真实耗时极短，倒计时会被瞬间烧完。它连同
        // dspTime 钉扎一起在捕获就绪时装配（见 capture-ready 段的顺序说明）。
        // 编辑器原地 Play 沿用已验证的准备期钉扎。普通关卡等待玩家起跑时
        // 保持真实时间，预备动画及玩家主动触发的转场仍需继续推进；
        // TickFrame 只在捕获期调用，所以普通关卡到捕获就绪才安装时钟。
        if (ADOBase.isLevelEditor)
            UnscaledDeltaPin.Install(fps);
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = Math.Max(1000, fps * 4);
        Application.runInBackground = true;
        AudioListener.pause = false;
    }

    private void RestoreGlobalState()
    {
        if (!globalStateSaved) { randomScope.Dispose(); return; }
        globalStateSaved = false;
        // **逐项兜底，不能串行裸调。** 这里恢复的全是 Unity 全局状态，而渲染作业常在
        // 场景切换途中收尾，任一 API 抛异常都会让后面的项整批跳过：比如卡在
        // AudioListener.pause 之前就留下永久静音，卡在 vSyncCount 之前就留下异常帧率，
        // 且都没人再恢复。TearDown 只能兜住"整个方法抛了"，兜不住这种中途截断。
        void Try(string name, Action restore)
        {
            try { restore(); }
            catch (Exception ex)
            {
                Debug.Log("[SpectreReplay] render global state restore failed at "
                    + name + ": " + ex.Message);
            }
        }
        Try("clock", () => UnscaledDeltaPin.Uninstall());
        Try("random", () => randomScope.Dispose());
        Try("captureFramerate", () => Time.captureFramerate = savedCaptureFramerate);
        Try("targetFrameRate", () => Application.targetFrameRate = savedTargetFrameRate);
        Try("vSyncCount", () => QualitySettings.vSyncCount = savedVSyncCount);
        Try("runInBackground", () => Application.runInBackground = savedRunInBackground);
        Try("audioPause", () => AudioListener.pause = savedAudioPause);
        Try("checkpointNum", () => GCS.checkpointNum = savedCheckpointNum);
        // 推迟的 StartMusic 最后放行：此时全局时钟已全部还原，游戏在真实时钟上
        // 正常开跑（倒计时照走、歌曲照响），与玩家手动开跑无异。成功路径不会
        // 走到这里——排程早已在捕获就绪时释放。
        Try("deferred-startmusic", () => Patch_VideoDeferStartMusic.ReleaseForTeardown());
    }

    private void SetPhase(VideoRender.Phase phase, string stageKey, string detail)
    {
        VideoRender.CurrentPhase = phase;
        VideoRender.Current.Stage = LocalizationManager.GetLocalizedText(stageKey);
        VideoRender.Current.Detail = detail;
    }

    private void NotifyFailed(string message)
    {
        VideoRender.Current.Error = message;
        TriggerMessage(LocalizationManager.GetLocalizedText("rendervideo.failed") + "\n" + message, extra: 2f, type: NotifType.Warning);
        Debug.Log("[SpectreReplay] replay render failed: " + message);
        // 编码器/后端中途失败：整段重来一次，强制 CPU。只重试一次，且不在
        // mux 阶段重试（容器/音轨问题重跑编码器没有意义）。
        if (!cancelRequested && !finalizeErrorFromMux
            && encoder != null
            && encoder.IsBackendFailure()
            && encoder.UsingHardware
            && ReferenceEquals(SpectreState.data, sourceReplay))
        {
            VideoRender.RequestCpuRetry(
                renderRange.Enabled ? renderRange : VideoRender.RenderRange.Full,
                message, options);
        }
        ReportEnd(SpectreAPI.RenderEndStatus.Failed, null, message);
    }

    /// <summary>
    /// 音频轨判死的统一出口：三个失败点（构造、循环内、收尾）共用一处，
    /// 免得又把「UI 提示了、日志里没有」的老问题带回来。
    ///
    /// <para>Diagnose() 的技术细节本来就写在 DeathReason 里（采样数、dsp 是否推进、
    /// 设备快照），这里再把整串原样打进 Player.log —— 用户反馈时贴日志即可定位，
    /// 不必再让他复现一次。</para>
    /// </summary>
    private void NotifyAudioFailed()
    {
        string detail = mixdown != null ? mixdown.DeathReason : "";
        string message = LocalizationManager.GetLocalizedText("rendervideo.audio_failed")
            + (string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")");
        if (mixdown != null)
            Debug.Log("[SpectreReplay] mixdown 判死诊断: " + mixdown.Diagnose());
        NotifyFailed(message);
    }

    private void NotifyCanceled()
    {
        // 所有取消路径最终都到这里。提前停播和关卡重置要向 UI 与 API 报告实际失败原因。
        if (playbackFailure != null)
        {
            NotifyFailed(playbackFailure);
            return;
        }
        TriggerMessage(LocalizationManager.GetLocalizedText("rendervideo.canceled"), type: NotifType.Warning);
        ReportEnd(SpectreAPI.RenderEndStatus.Canceled, null, null);
    }

    // 终态恰好记录一次；TearDown 里 CloseJob 之后统一触发（Job 已清空，回调可安全续启新作业）
    private void ReportEnd(SpectreAPI.RenderEndStatus status, string output, string error)
    {
        if (endDetermined) return;
        endDetermined = true;
        endStatus = status;
        endOutput = output;
        endError = error;
        if (captureClock != null) VideoRender.Current.CaptureSeconds = captureClock.Elapsed.TotalSeconds;
        // 把终态同步进快照，界面据此显示「完成 / 失败 / 已取消」。
        // **必须在唯一的收口处写**：四个取消点 + 多个失败点，散着写必漏。
        // 成功时 Output 才有意义；取消/失败一律清空，否则界面会拿一个
        // 根本没生成的路径显示「渲染完成」。
        VideoRender.Current.Result = status switch
        {
            SpectreAPI.RenderEndStatus.Completed => VideoRender.Outcome.Completed,
            SpectreAPI.RenderEndStatus.Canceled => VideoRender.Outcome.Canceled,
            _ => VideoRender.Outcome.Failed,
        };
        if (status != SpectreAPI.RenderEndStatus.Completed)
            VideoRender.Current.Output = "";
        else
            VideoRender.Current.Output = output ?? "";
        if (!string.IsNullOrEmpty(error))
            VideoRender.Current.Error = error;
    }

    // ReleaseGameControl 是否已执行（幂等）
    private bool controlReleased;
    internal bool ControlsGame => !controlReleased;

    private void ConsumeLoadedReplay()
    {
        if (VideoRenderQueue.KeepReplay(sourceReplay))
        {
            if (ReferenceEquals(SpectreState.data, sourceReplay))
                SpectreState.PlayActions.SwitchToPlayMode();
            return;
        }
        // 合成期间玩家可能已换装另一份回放，成功收尾不能把新选择一起卸掉。
        if (!ReferenceEquals(SpectreState.data, sourceReplay)) return;
        SpectreState.PlayActions.UnloadReplay();
        SpectreReplay.Pages.Pages.NotifyReplayUnloaded();
    }

    private void ReleaseGameControl()
    {
        if (controlReleased) return;
        controlReleased = true;

        // **必须停掉回放，否则游戏收不到任何真实键盘输入。**
        //
        // 渲染是走既有回放链启动的（<see cref="SpectreState.PlayActions.SwitchToPlayMode"/>）
        // ——那一开始 is_playing=true，而本作业此前**从不**把它关回去。
        //
        // 后果不是「回放还在跑」这么轻：<c>ManagedInput.Active => is_playing</c>，
        // 而 Patch_RDInput 的 GetMain Postfix 只要 Active 就返回回放数据、
        // 直接改写 __result。于是游戏读到的永远是「回放里最后那一刻的按键」，
        // 真实键盘被完全屏蔽——玩家按什么都没反应，连结算画面「按任意键继续」
        // 都触发不了，只能强退。2026-10-23 实测：渲染成功后卡在关卡里出不去。
        //
        // 位置也必须在这里：要在 ExitPlaytest 之前，因为退编辑器本身
        // 也要读输入。顺序错了照样卡住。
        if (ReferenceEquals(SpectreState.data, sourceReplay))
        {
            try { SpectreState.PlayActions.StopPlaying(); }
            catch (Exception ex) { Debug.LogException(ex); }
        }

        // **终态分支：只有成功才算消费掉这份回放（2026-10-24 用户裁定）。**
        //
        //   · 成功（consumeReplay）——渲染是对这份回放数据的**一次性消费**：
        //     彻底卸载（与设置页「卸载回放」完全同一条路径：StopPlaying +
        //     StopRecording + 清 data + 切回录制态），不留「已载入」的半吊子状态。
        //     PlayMode 留真 + data 留存的话，之后每次进关都会自动开演回放、接管
        //     输入（2026-10-23 实测「关卡自己跑完并跳场景」）。代价是再次渲染需
        //     重新点「回放」载入一次。
        //
        //   · 取消/失败/紧急兜底——回放**没有被消费**，原样保留装弹，只把模式
        //     还原到渲染前。取消的语义是「把游戏还给我」，不是「把装好的回放也
        //     扔掉」。还原后的状态与「非渲染播放结束」完全一致：PlayMode 照旧 +
        //     data 在 + is_playing=false，退出关卡、再次进关自动接管回放，都是
        //     装弹回放的正常行为。
        // 停播回调也能换装回放。旧作业只归还自己的模式，仍需继续归还相机与时钟。
        if (!ReferenceEquals(SpectreState.data, sourceReplay))
        {
            suppressExitPlaytest = SpectreState.is_playing || SpectreState.is_recording || suppressExitPlaytest;
        }
        else if (consumeReplay)
        {
            ConsumeLoadedReplay();
            // 成功卸载后同步回放页的「已载入」标记：UnloadReplay 只清数据，
            // 列表徽章读的是 Pages 的两个来源字段，不同步就会把已卸载的
            // 回放一直标成已载入、按钮停在「卸载」（2026-11-07 实测）。
            Debug.Log("[SpectreReplay] render teardown: replay consumed and unloaded "
                + "(PlayMode=" + SpectreState.PlayMode + " RecordMode=" + SpectreState.RecordMode
                + " is_playing=" + SpectreState.is_playing
                + " data=" + (SpectreState.data == null ? "null" : "kept") + ")");
        }
        else if (finalizingReplay)
        {
            SpectreState.PlayMode = false;
            SpectreState.RecordMode = false;
        }
        else
        {
            try
            {
                if (wasPlayModeBeforeRender) SpectreState.PlayActions.SwitchToPlayMode();
                else SpectreState.PlayActions.SwitchToRecordMode();
            }
            catch (Exception ex) { Debug.LogException(ex); }
            Debug.Log("[SpectreReplay] render teardown: replay kept, mode restored to pre-render "
                + "(PlayMode=" + SpectreState.PlayMode + " RecordMode=" + SpectreState.RecordMode
                + " is_playing=" + SpectreState.is_playing
                + " data=" + (SpectreState.data == null ? "null" : "kept") + ")");
        }

        // **还要把游戏的输入源切回真实键盘。** 这一步与上面的 StopPlaying 是两件事：
        // 前者让我们的 RDInput 覆盖失效，后者恢复游戏自己的输入源标志。
        //
        // 游戏在 <c>AsyncInputManager.Update</c> 里按状态切换：
        //     bool flag = scrController.instance.state == States.PlayerControl;
        //     keyboardInput.isActive = !flag;      // PlayControl 时【关掉】真实键盘
        //     asyncKeyboard.isActive = flag;       // 同时打开异步键盘
        // 渲染全程都处于 PlayerControl，所以真实键盘被置成 isActive=false。
        // 收尾时若那条 Update 没能把标志改回来（场景切换中 scrController.instance
        // 短暂为空、或异步钩子已停），真实键盘就一直是关的——**而 mouseInput
        // 的 isActive 不在那套切换里，所以鼠标照常可用**。
        // 2026-10-23 实测正是这个组合：鼠标能退出关卡，键盘完全无反应。
        try { RestoreNativeInputSource(); }
        catch (Exception ex) { Debug.LogException(ex); }

        try { bgaScope?.Dispose(); bgaScope = null; } catch (Exception ex) { Debug.LogException(ex); }
        try { frames?.RestoreTargets(); } catch (Exception ex) { Debug.LogException(ex); }
        try { RenderClockSource.ActiveClock = null; } catch (Exception ex) { Debug.LogException(ex); }
        try { UnpinVideoPlayers(); } catch (Exception ex) { Debug.LogException(ex); }
        try { VideoRender.UnpinTimeline(); } catch (Exception ex) { Debug.LogException(ex); }
        try { VideoRender.SpeedOverrideArmed = false; } catch (Exception ex) { Debug.LogException(ex); }
        // UnscaledDeltaPin.Uninstall 与 captureFramerate / vSync / targetFrameRate /
        // runInBackground / audioPause / checkpointNum 的恢复都在这里，它自带逐项兜底。
        RestoreGlobalState();

        // **把游戏的「通关时刻」拉回真实时间线。**
        //
        // Won_Update 的退出闸是 `Time.unscaledTime - winTime > 1f`，而 winTime 是
        // OnLandOnPortal 在渲染途中读 Time.unscaledTime 记下的——那时
        // UnscaledDeltaPin 正把 unscaled 时钟虚拟化成「安装基值 + 每输出帧 1/fps」。
        // 渲染快于实时时（15fps 档在核显本上约 2~4 倍速），虚拟读数会跑到真实墙钟
        // 前面几十秒；上面 Uninstall 之后 unscaledTime 跳回真实值，这道闸要等真实
        // 时间追平虚拟值才开——最长可达一分多钟，期间结算画面按任何键都不退出，
        // 用户看到的正是「渲染完按键退不了关卡」（鼠标不受影响，非渲染路径不复现：
        // 那条路径的 winTime 记在真实时间线上，闸门 1 秒后自然打开）。
        //
        // 渲染是对这份时间线的一次性消费，直接把 winTime 改写到真实时间线
        // （now − 5s，闸门立即常开）。winTime 是 scrController 的私有字段，反射写入；
        // 控制器为空（场景切换途中收尾）就跳过——那时没有结算画面可退。
        // 即便个别 detour 卸载失败（pin 仍在），这里的读数与 winTime 同在虚拟线
        // 上，闸门同样成立，不会引入新的错位。
        // 只在结算态（Won）做。中途取消时关卡还在玩，winTime 一旦被写成非零，
        // OnLandOnPortal 的幂等闸 `if (winTime != 0f) return;` 会把之后这局再
        // 通关时的整个胜流程跳过——宁可少做，不能毒化游戏自己的状态机。
        try
        {
            scrController controller = scrController.instance;
            if (controller != null
                && (int)(States)controller.stateMachine.GetState() == Patch_ConductorUpdate.StateWon)
            {
                System.Reflection.FieldInfo winTime = typeof(scrController).GetField("winTime",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (winTime != null)
                {
                    float rewound = Time.unscaledTime - 5f;
                    winTime.SetValue(controller, rewound);
                    Debug.Log("[SpectreReplay] render teardown: winTime rewound to real timeline ("
                        + rewound.ToString("0.0") + "s, unscaled now " + Time.unscaledTime.ToString("0.0") + "s)");
                }
            }
        }
        catch (Exception ex) { Debug.LogException(ex); }
        ExitPlaytest();
    }

    /// <summary>
    /// 把游戏的输入源切回真实键盘，并清掉异步层里残留的按住状态。
    ///
    /// <para><b>为什么必须显式做。</b>游戏在 <c>AsyncInputManager.Update</c> 里
    /// 按 <c>state == States.PlayerControl</c> 切换输入源：进入玩法时把
    /// <c>keyboardInput.isActive</c> 置假、<c>asyncKeyboard.isActive</c> 置真；
    /// 离开玩法时反过来。渲染全程钉在玩法态，收尾又发生在场景切换途中
    /// （此时 <c>scrController.instance</c> 可能已为空，那条 Update 直接跳过），
    /// 于是开关会停在「真实键盘关闭、异步键盘开启」这一侧。</para>
    ///
    /// <para><b>外观上的症状很具迷惑性</b>：<c>mouseInput.isActive</c> 不在那套
    /// 切换里，所以鼠标完全正常，只有键盘失灵——玩家会以为「键盘卡了」，
    /// 而不是「输入源没切回来」。2026-10-23 实测：只能靠鼠标退出关卡。</para>
    ///
    /// <para>同时要清 <c>keyMask / keyDownMask / keyUpMask</c>：那是回放期间
    /// 合成事件的落脚点，渲染最后一帧按住的键会留在里面。只切 isActive 的话，
    /// 那些键在异步层看来仍「按着」，下一次进入玩法会被当成一直按住。</para>
    /// </summary>
    private static void RestoreNativeInputSource()
    {
        if (RDInput.keyboardInput != null) RDInput.keyboardInput.isActive = true;
        if (RDInput.keyboardLeft != null) RDInput.keyboardLeft.isActive = true;
        if (RDInput.keyboardRight != null) RDInput.keyboardRight.isActive = true;
        if (RDInput.asyncKeyboard != null) RDInput.asyncKeyboard.isActive = false;
        if (RDInput.asyncKeyboardLeft != null) RDInput.asyncKeyboardLeft.isActive = false;
        if (RDInput.asyncKeyboardRight != null) RDInput.asyncKeyboardRight.isActive = false;
        // 残留的合成按键（含只按下没抬起的孤立事件）必须清掉，否则下次进玩法
        // 会被当成「一直按住」
        try { AsyncInputManager.ClearKeys(); }
        catch (Exception ex) { Debug.LogException(ex); }
    }

    /// <summary>
    /// 退出试玩，回到编辑器。
    ///
    /// **为什么需要它。** 渲染的第一步是把编辑器切进 playtest（<see cref="Phases"/>
    /// 开头的 <c>SwitchToPlayMode</c> + <c>editor.Play()</c>），而收尾链里原本
    /// 没有任何一步把它退回来。于是无论渲染成功、失败还是取消，游戏都留在
    /// playtest 里继续跑——玩家看到的正是「渲染结束了，还在播放」。
    ///
    /// 走的是游戏自己的官方入口：<c>scnEditor.Update</c> 里玩家按 Esc 时调用的
    /// 就是 <c>SwitchToEditMode()</c>。照抄同一条路径，而不是自己拼还原动作
    /// （编辑器要恢复的状态远不止播放标志：UI、音频、控制台、自动播放等）。
    ///
    /// **只在该退的时候退：**
    ///   · <c>playMode</c> 为假 = 玩家已经在渲染期间自己按过 Esc，此时再调一次
    ///     会把编辑器状态重置一遍；
    ///   · <c>ADOBase.editor</c> 为空 = 本次渲染不是在编辑器里发起的（关卡内渲染），
    ///     没有可供退回的编辑器。
    /// </summary>
    private void ExitPlaytest()
    {
        // 玩家已经自己按 Esc 退出（CancelForSceneExit 会置这个标志）：
        // 再调一次 SwitchToEditMode 会把编辑器状态重复重置，而且那次调用
        // 又会反过来触发我们的 Patch_SwitchToEditMode.Prefix ⇒ 递归。
        if (suppressExitPlaytest) return;
        VideoRender.SuppressSceneExitCancel = true;
        try
        {
            scnEditor editor = ADOBase.editor;
            if (editor != null && editor.playMode)
                editor.SwitchToEditMode();
        }
        catch (Exception ex)
        {
            // 退回编辑器失败不该影响渲染终态上报：成片已经合成完了
            Debug.LogException(ex);
        }
        finally
        {
            VideoRender.SuppressSceneExitCancel = false;
        }
    }

    private void TearDown()
    {
        // 幂等：OnDestroy 兜底与协程正常收尾都会走到这里，重复执行会二次
        // Delete 临时目录、二次 Destroy(gameObject)
        if (tornDown) return;
        // 与预启动发布共用同一把锁：封闭之后不可能再把 candidate 发布进作业。
        // 预启动线程仍持有 Begin 中的 candidate，收场只负责异步等它退出。
        if (!encoderOwnership.Close(encoder, out VideoEncoder closingEncoder,
                out bool preStartStillActive))
            return;
        tornDown = true;
        backpressureTiming.End(System.Diagnostics.Stopwatch.GetTimestamp());
        // 取消/异常时泵仍可能卡在 Write；不为诊断 Join，也不把未完成操作漏计的快照称为最终统计。
        VideoRender.Current.PipelineSummary = PipelineDiagnostics()
            + "; scope=teardown_snapshot; incomplete_operations=excluded";
        Debug.Log("[SpectreReplay] render pipeline snapshot: " + VideoRender.Current.PipelineSummary);
        // **先把游戏交还回去再看收尾。** 正常路径下协程走到这里时已经释放过（幂等），
        // 但 OnDestroy 兜底路径是从半途掐断的——此时游戏可能正带着冻结的钉扎时钟跑，
        // 早一帧释放就少一帧"星球不动"。
        ClearCpuRetryStart();
        ReleaseGameControl();
        if (finalizingReplay && !consumeReplay && ReferenceEquals(SpectreState.data, sourceReplay))
        {
            if (wasPlayModeBeforeRender) SpectreState.PlayActions.SwitchToPlayMode();
            else SpectreState.PlayActions.SwitchToRecordMode();
        }
        // TearDown 在 Unity 主线程上从不 Join；活着的工作交给后台清理线程，目录必须保留。
        bool finalizeStillRunning = finalizeWorker != null && finalizeWorker.IsAlive;
        if (finalizeStillRunning)
        {
            cancelRequested = true;
            Debug.LogWarning("[SpectreReplay] teardown: 收尾线程仍在运行，转交后台取消与清理");
        }
        bool preStartStillRunning = preStartStillActive
            || (_encoderPreStart != null && _encoderPreStart.IsAlive);
        if (preStartStillRunning)
            Debug.LogWarning("[SpectreReplay] teardown: 编码器预启动仍在运行，目录清理延迟到预启动退出后");
        bool preStartCleanupPending = encoderOwnership.HasDeferredCleanupCandidate;

        ReleaseGameControl();
        // 归还仍由作业持有、尚未入队的一帧；队列内帧继续只由泵/编码器回收。
        try { ReleasePendingFrame(); } catch (Exception ex) { Debug.LogException(ex); }
        // 帧源包含 Unity 纹理，必须在主线程释放；后台清理线程绝不销毁 Unity 资源。
        try { frames?.Dispose(); } catch (Exception ex) { Debug.LogException(ex); }
        bool encoderWorkerStillRunning = closingEncoder != null && closingEncoder.HasActiveWorker;
        bool workerStillRunning = EncoderPreStartOwnership<VideoEncoder>.MustDeferCleanup(
            finalizeStillRunning, preStartStillRunning, preStartCleanupPending, encoderWorkerStillRunning);
        try { mixdown?.Dispose(); } catch (Exception ex) { Debug.LogException(ex); }
        // **编码器不能在工作线程还在用它时 Dispose。** Dispose 会 Kill ffmpeg 进程，
        // 而那个线程正卡在 FinishVideo/MuxWith 里等同一个进程——提前杀等于把成片毁掉。
        // 工作线程还在跑时把引用交给延迟清理，否则就地释放。
        EncoderPreStartOwnership<VideoEncoder>.CleanupPlan cleanupPlan =
            EncoderPreStartOwnership<VideoEncoder>.CreateCleanupPlan(
                closingEncoder, preserveWorkspace ? null : tempDir, workerStillRunning,
                current => current.Dispose(), current => current.HasActiveWorker);
        if (cleanupPlan.DisposeError != null)
            Debug.LogException(cleanupPlan.DisposeError);
        workerStillRunning = cleanupPlan.MustDefer;
        // 快照在关闭发布闸后取得；清理线程只拥有这一份 encoder/目录引用。
        VideoEncoder deferredEncoder = cleanupPlan.DeferredEncoder;
        string deferredTempDir = cleanupPlan.DeferredTempDir;
        bool canDeleteTempNow = EncoderPreStartOwnership<VideoEncoder>.CanDeleteTemporaryDirectory(
            !preStartStillRunning, !finalizeStillRunning,
            !preStartCleanupPending && !workerStillRunning);
        frames = null;
        mixdown = null;
        encoder = null;
        // 全局状态（Time.captureFramerate / vSync / targetFrameRate / audioPause /
        // checkpointNum）已在上面 ReleaseGameControl 里随 UnscaledDeltaPin 一并恢复，
        // 且那一步是逐项兜底的——这里不再重复，重复只会让"同一状态恢复两次"。
        // 临时目录同理：里面正是工作线程还在读的 raw 视频与 wav。它对 tempDir 的
        // 使用一直持续到 RunAndWait 返回，提前 Delete 会让合成中途失败。
        // 留一个 RenderTemp 目录（几百 MB）远好过毁掉用户等了很久的成片。
        if (canDeleteTempNow && !preserveWorkspace
            && (tempDir == null || !File.Exists(Path.Combine(tempDir, "mux-staging.json"))))
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
            catch
            {
                try
                {
                    // 文件句柄释放可能有延迟，隔半秒重试一次
                    System.Threading.Thread.Sleep(500);
                    Directory.Delete(tempDir, true);
                }
                catch (Exception ex)
                {
                    Debug.Log("[SpectreReplay] render temp cleanup failed: " + ex.Message);
                }
            }
        }
        else if (!canDeleteTempNow)
        {
            // **跳出前面那条“放手”路径后，清理不能就这么算了。** 编码器持有 ffmpeg
            // 进程与帧队列，临时目录里是它正在读的 raw 视频——这些迟早要释放，
            // 只是不能在它还在跑的时候释放。
            //
            // 做法：把清理**挂到工作线程结束之后**，在另一个后台线程里做。
            // 这样既不阻塞主线程，也不泄漏进程/磁盘。
            // （不在这里直接 Kill：工作线程可能正等着这个进程写出成片，
            //   杀掉就是毁掉用户等了很久的结果。）
            DeferCleanupAfterWorker(deferredEncoder, deferredTempDir,
                preStartStillRunning ? _encoderPreStart : null);
        }
        VideoRender.CloseJob();
        // 兜底：未报过终态的按失败；事件在 Job 清空之后触发，订阅者可安全启动下一个渲染
        ReportEnd(SpectreAPI.RenderEndStatus.Failed, null, null);
        RenderControlJobs.Finish(controlJobId, endStatus == SpectreAPI.RenderEndStatus.Completed ? "completed"
            : endStatus == SpectreAPI.RenderEndStatus.Canceled ? "canceled" : "failed", endOutput,
            VideoRender.CpuRetryPending);
        SpectreAPI.RaiseRenderFinished(endStatus, endOutput, endError);
        // 终态已上报、旧 Job 已清空，才允许启动 CPU 重跑。不能放在捕获循环或
        // 编码错误回调里：那时 Job != null，StartRender 会被守卫直接挡掉。
        if (VideoRender.CpuRetryPending)
        {
            VideoRender.RenderRange retryRange = VideoRender.CpuRetryRange;
            string retryReason = VideoRender.CpuRetryReason;
            // RenderFinished 订阅者可能换装了回放。不能用旧作业的区间/设置渲染新数据。
            if (ReferenceEquals(SpectreState.data, sourceReplay))
                VideoRender.StartCpuRetry(retryRange, retryReason);
            else
            {
                VideoRender.CpuRetryPending = false;
                VideoRender.CpuRetrySettings = null;
                RenderControlJobs.RetryRejected();
                Debug.LogWarning("[SpectreReplay] 已装载另一份回放，取消旧作业的 CPU 重试。");
            }
        }
        VideoRenderQueue.OnFinished(endStatus, sourceReplay);
        Destroy(gameObject);
    }

    private void OnDestroy()
    {
        TearDown();
    }

    /// <summary>
    /// 主线程等不及收尾线程时的善后：等工作线程结束，再释放编码器、删临时目录。
    ///
    /// **为什么不能就地做**：调用方已经判定工作线程还活着，此刻 Dispose 编码器会
    /// Kill 掉它正在等的那条 ffmpeg 管道，删临时目录会让它正在读的 raw 视频消失
    /// ——两条都是把快做好的成片毁掉。而**为什么不能不做**：编码器持有进程与帧队列，
    /// 临时目录里是几百 MB 数据，留给 GC 是泄漏，不是清理。
    ///
    /// 所以挂到工作线程后面：主线程立刻返回，回收在它结束后于后台完成。
    /// </summary>
    private void DeferCleanupAfterWorker(VideoEncoder deferredEncoder, string deferredTempDir,
        System.Threading.Thread deferredPreStart)
    {
        // **必须抓住后台线程引用。** 主线程只登记异步清理，不 Join；清理线程等待
        // 预启动与最终化都退出后，才允许触碰 encoder 或临时目录。
        System.Threading.Thread target = finalizeWorker;
        var waiter = new System.Threading.Thread(() =>
        {
            try
            {
                // FinishVideo/MuxWith 的最坏组合留 40 分钟余量；预启动单独有界，
                // 冷启动卡死时保留目录，不让后台清理永久占用线程。
                if (target != null && !target.Join(TimeSpan.FromMinutes(40)))
                {
                    Debug.LogWarning("[SpectreReplay] 延迟清理：收尾线程超时未结束，保留临时目录");
                    return;
                }
                if (deferredPreStart != null
                    && !deferredPreStart.Join(TimeSpan.FromSeconds(VideoEncoder.PreStartWaitSeconds + 35.0)))
                {
                    Debug.LogWarning("[SpectreReplay] 延迟清理：编码器预启动超时未结束，保留临时目录");
                    return;
                }
                var cleanupEncoders = new List<VideoEncoder>();
                if (deferredEncoder != null) cleanupEncoders.Add(deferredEncoder);
                VideoEncoder preStartCandidate = encoderOwnership.TakeDeferredCleanupCandidate();
                if (preStartCandidate != null && !ReferenceEquals(preStartCandidate, deferredEncoder))
                    cleanupEncoders.Add(preStartCandidate);
                DateTime cleanupDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                bool cleanupFinished = EncoderPreStartOwnership<VideoEncoder>.FinishDeferredCleanup(
                    cleanupEncoders.ToArray(), deferredTempDir,
                    cleanupEncoder => cleanupEncoder.Dispose(),
                    cleanupEncoder => cleanupEncoder.HasActiveWorker,
                    path => Directory.Exists(path),
                    path =>
                    {
                        if (File.Exists(Path.Combine(path, "mux-staging.json")))
                            throw new IOException("Mux staging cleanup is still pending: " + path);
                        Directory.Delete(path, true);
                    },
                    () => DateTime.UtcNow >= cleanupDeadline,
                    () => System.Threading.Thread.Sleep(100),
                    ex => Debug.LogException(ex));
                if (!cleanupFinished)
                {
                    Debug.LogWarning("[SpectreReplay] 延迟清理：资源未能安全释放，保留临时目录");
                    return;
                }
                Debug.Log("[SpectreReplay] 延迟清理完成（收尾线程已结束）");
            }
            catch (Exception ex)
            {
                // 这个线程不再有任何观察者，异常绝不能逃出去
                Debug.Log("[SpectreReplay] 延迟清理异常: " + ex.Message);
            }
        })
        {
            IsBackground = true,
            Name = "SpectreReplay.RenderCleanup"
        };
        waiter.Start();
    }

    // ── VideoPlayer 时钟接管 ─────────────────────────────────────────────
    // Unity 的 GameTime 模式会遵守 captureFramerate，同步准备、寻帧和播放；
    // DSPTime/UnscaledGameTime 则仍异步追实时。无需逐帧 seek 或估算 playbackSpeed。
    // 游戏仍负责 Prepare/Play/Pause、歌曲 pitch 与 vidOffset；提前 Play 会让
    // scrVfxPlus 的 isPlaying 门跳过首次偏移初始化。反压等待的 timeScale=0
    // 同时冻结 GameTime，等待帧不消耗视频时间。退出只恢复我们修改的时钟模式。

    private void PinVideoPlayers()
    {
        pinnedVideos.Clear();
        pinnedVideoClockModes.Clear();
        // 未激活/未准备的视频也要切时钟，但不能替游戏启动它们。
        foreach (UnityEngine.Video.VideoPlayer vp in FindObjectsByType<UnityEngine.Video.VideoPlayer>(
                    FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (vp == null) continue;
            pinnedVideoClockModes.Add(vp.timeUpdateMode);
            pinnedVideos.Add(vp);
            vp.timeUpdateMode = UnityEngine.Video.VideoTimeUpdateMode.GameTime;
        }
        if (pinnedVideos.Count > 0)
            Debug.Log("[SpectreReplay] renderClock: " + pinnedVideos.Count + " VideoPlayer(s) use capture-synchronous GameTime");
    }

    private void UnpinVideoPlayers()
    {
        for (int i = 0; i < pinnedVideos.Count; i++)
        {
            UnityEngine.Video.VideoPlayer vp = pinnedVideos[i];
            if (vp == null) continue;
            try
            {
                vp.timeUpdateMode = pinnedVideoClockModes[i];
            }
            catch (Exception ex) { Debug.LogException(ex); }
        }
        pinnedVideos.Clear();
        pinnedVideoClockModes.Clear();
    }
}
