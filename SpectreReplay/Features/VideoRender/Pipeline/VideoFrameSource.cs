using System;
using System.Collections.Generic;
using SpectreReplay.Features.Replay;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace SpectreReplay.Features.VideoRender;

// 画面源，两种取法：
// - CleanCamera：官方三相机链（Bgcamstatic/BGcam/camobj）渲染到自建纹理，分辨率任意
//   （原生超采样，不是放大），不含屏幕空间 UI；纹理行序与视频相反，编码时要翻转
// - WholeScreen：帧末截取最终合成画面，包含 Screen-Space Overlay（进度条等界面），
//   分辨率跟随游戏窗口；方向与视频一致，无需翻转
internal enum VideoSurface
{
    CleanCamera = 0,
    WholeScreen = 1
}

internal sealed class VideoFrameSource
{
    private sealed class Flight
    {
        public int Index;
        public long StartedTicks;
        public bool Completed;
        public byte[] Pixels;
        // 指针位置必须在 Grab 那一刻采样、随帧排队：回读是异步的，交付时才读
        // Input.mousePosition 会把「两三帧之后」的位置画进这一帧，快速移动会甩尾。
        // 见 CursorOverlay 的类注释。
        public bool CursorDrawn;
        // 位置来自录制轨迹（按钉扎歌曲时间插值），与画面同源——TryTake 据此
        // **总是**画（开关是明确意图，指针在录制时被隐藏也照画）。
        public bool CursorFromTrack;
        // 系统指针被隐藏（GetCursorInfo 无 CURSOR_SHOWING）：活体模式下不画，
        // 否则就是幻影箭头。轨迹模式不看这个标志（见上）。
        public bool CursorHidden;
        // 系统指针位图在 Grab 那一帧抓，随帧排队。null 表示抓不到位图
        // （非 Windows、单色光标、GDI 失败），交付时按 Hidden/Failed 决定回退。
        public SystemCursorImage Cursor;
        public float MouseX;
        public float MouseY;
        public float ScreenW;
        public float ScreenH;
    }

    private readonly VideoSurface surface;
    private readonly RenderTexture texture;
    private readonly Queue<Flight> flights = new Queue<Flight>();
    // 只同步回读发布/消费和关闭；不与编码泵共锁，整帧复制不会阻塞泵回收。
    private readonly object readbackGate = new object();
    private bool disposed;
    // 所有权状态与池共用一个锁。大数组复制在 FrameBufferOwnership 返回后进行。
    private readonly FrameBufferOwnership buffers;
    private readonly int frameBytes;
    private readonly int bytesPerPixel;
    private readonly bool hdr10;
    internal int BytesPerPixel => bytesPerPixel;
    private readonly int screenW;
    private readonly int screenH;

    // 游戏重建 RT 后会重新绑定相机，每次夺回目标前同步最新恢复目标。
    private RenderTexture oldStatic;
    private RenderTexture oldBackground;
    private RenderTexture oldMain;

    // 构造时抓到的相机引用。还原必须照这三台来，不能用 scrCamera.instance：
    // 渲染途中切场景后 instance 已指向新相机，照它还原会打偏。
    private readonly Camera camStatic;
    private readonly Camera camBackground;
    private readonly Camera camMain;

    // 渲染目标是否已还回去（幂等：正常路径与 Dispose 兜底各调一次）
    private bool targetsRestored;

    // 捕获期间的屏幕预览相机（仅 CleanCamera）。三台游戏相机被劫持到我们的纹理后，
    // backbuffer 没人清屏，需要它每帧清屏 + 把纹理贴回去，见 CreatePreviewCamera。
    private GameObject previewHost;
    private Camera previewCamera;

    internal int Width { get; }
    internal int Height { get; }
    internal RenderPipelineBudget Budget { get; private set; }
    internal readonly RenderStageTiming ReadbackTiming = new RenderStageTiming();
    internal readonly RenderStageTiming CopyTiming = new RenderStageTiming();
    internal int PeakInFlight { get; private set; }
    internal int InFlight => flights.Count;
    internal bool NeedsRowFlip => surface == VideoSurface.CleanCamera;

    // 渲染中途改窗口尺寸会让帧序列无法延续，调用方应中止
    internal bool ScreenResized
        => surface == VideoSurface.WholeScreen && (Screen.width != screenW || Screen.height != screenH);

    /// <summary>捕获开始时的窗口尺寸（分辨率中止时打印「旧 → 新」用）。</summary>
    internal int SrcWidth => screenW;
    internal int SrcHeight => screenH;

    internal int MaxInFlight => Budget.MaxInFlight;

    internal VideoFrameSource(VideoSurface surface, int width, int height, bool tenBit = false, bool hdr10 = false,
        IReadOnlyList<string> overlayExcludeTypes = null, bool bga = false)
    {
        this.surface = surface;
        this.hdr10 = hdr10;
        bytesPerPixel = (tenBit || hdr10) ? 8 : 4;
        RenderTextureFormat rtFormat = hdr10
            ? RenderTextureFormat.ARGBHalf
            : tenBit
                ? RenderTextureFormat.ARGB64
                : RenderTextureFormat.ARGB32;
        // 上报捕获面给渲染期补丁（判定飘字隐藏只拦 CleanCamera，见
        // Patch_VideoHideHitText）。构造失败由 CleanupOnConstructionFailure 清，
        // 正常收尾由 Dispose 清。
        VideoRender.CurrentSurface = surface;
        try
        {
            // Select dimensions once. In WholeScreen mode, reading Screen again later
            // could make the budget disagree with the actual capture texture.
            int captureWidth = surface == VideoSurface.CleanCamera ? width : Screen.width;
            int captureHeight = surface == VideoSurface.CleanCamera ? height : Screen.height;
            Budget = RenderPipelineBudget.Create(captureWidth, captureHeight, bytesPerPixel, hdr10);
            frameBytes = Budget.FrameBytes;
            buffers = new FrameBufferOwnership(Budget.SpareCapacity);
            // 雨滴时钟换轨：JRP 的 CurrentTicks 吃墙钟，渲染慢放时两种来源的
            // 成片里雨速都不对——必须在 surface 分支**之前**装配，「游戏画面」
            // 来源同样要吃虚拟时钟（放分支里 = 该来源永远走不到，正是修过的
            // 错位形态，㊴a 的位置判据钉着它）。
            RenderOverlayCapture.InstallClockOverride(overlayExcludeTypes);
            if (surface == VideoSurface.CleanCamera)
            {
                scrCamera cam = scrCamera.instance;
                if (cam == null || cam.camobj == null)
                    throw new InvalidOperationException("scrCamera not available");
                Width = captureWidth;
                Height = captureHeight;

                // 三台相机由同一套补丁保证非空，但这里是跨版本接缝：任一为 null 就抛，
                // 而不是把 null 一起赋给 targetTexture（赋值本身不报错，之后渲染全黑）
                if (cam.Bgcamstatic == null || cam.BGcam == null)
                    throw new InvalidOperationException("scrCamera sub-cameras not available");
                camStatic = cam.Bgcamstatic;
                camBackground = cam.BGcam;
                camMain = cam.camobj;
                oldStatic = camStatic.targetTexture;
                oldBackground = camBackground.targetTexture;
                oldMain = camMain.targetTexture;

                texture = new RenderTexture(width, height, 24, rtFormat);
                // Create() 返回 false 表示显存/驱动拒绝（分辨率超限、显存耗尽、后台无设备）。
                // 原实现无视返回值，于是异步回读每帧都 hasError，成片是一路黑帧却"渲染成功"
                if (!texture.Create())
                {
                    Object.Destroy(texture);
                    throw new InvalidOperationException(
                        "RenderTexture.Create failed (" + width + "x" + height + ", CleanCamera)");
                }
                cam.Bgcamstatic.targetTexture = texture;
                cam.BGcam.targetTexture = texture;
                cam.camobj.targetTexture = texture;
                Camera.onPreCull += BeforeCaptureCamera;

                // 第三方画布 opt-in（SpectreAPI.RegisterRenderOverlay）：仅纯净相机
                // 生效——「游戏画面」拍的就是后备缓冲，画布本来就在。
                if (!bga) RenderOverlayCapture.InstallCameraCapture(cam.camobj);

                // **捕获期间屏幕必须还有东西在画。** 三台相机被劫持到我们的
                // RenderTexture 之后，屏幕上没有任何相机清屏：世界冻在最后一帧，
                // 而 IMGUI 每帧照常往上叠，半透明菜单一层层累加 ⇒ 越叠越亮、
                // 文字重影（镜厅）。这不是收尾那一小段才有的问题——整个捕获期都这样。
                //
                // 加一台只负责清屏 + 把刚渲染的画面贴回屏幕的相机：
                // cullingMask = 0 渲染任何场景物体，depth 拉到最大排在所有相机之后，
                // OnPostRender 里把我们的纹理 Blit 到 backbuffer。
                CreatePreviewCamera();
            }
            else
            {
                Width = screenW = captureWidth;
                Height = screenH = captureHeight;
                // 截屏接口要求目标纹理不带深度缓冲
                texture = new RenderTexture(Width, Height, 0, rtFormat);
                if (!texture.Create())
                {
                    Object.Destroy(texture);
                    throw new InvalidOperationException(
                        "RenderTexture.Create failed (" + Width + "x" + Height + ", WholeScreen)");
                }
            }
        }
        catch
        {
            CleanupOnConstructionFailure();
            throw;
        }
    }

    private void CleanupOnConstructionFailure()
    {
        VideoRender.CurrentSurface = null;   // 构造失败：捕获面上报一并回滚
        try
        {
            RestoreTargets();
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }
        if (texture != null)
        {
            try
            {
                texture.Release();
                Object.Destroy(texture);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }
    }

    // 是否把鼠标指针画进帧（由渲染作业每轮按 Settings.RenderCursorOn 写入）。
    // 放在这里而不是每帧传参：Grab 与 TryTake 分处两段代码，开关只该读一次。
    internal bool DrawCursor { get; set; }

    // 录制下的指针轨迹（回放数据的一部分）。非空 = 指针位置走确定性时间轴；
    // null/空 = 旧回放没有轨迹，活体捕获当回落（位置跑在墙钟上）。
    // 由渲染作业在创建帧源处赋一次；帧源自己不反向依赖 SpectreState。
    internal IReadOnlyList<CursorSample> CursorTrack { get; set; }

    internal void Grab(int index, double? frameSongPosition)
    {
        // 目标一经归还便结束捕获；已在途回读仍可完成并由 TryTake 排空。
        if (targetsRestored || disposed) return;
        if (surface == VideoSurface.WholeScreen)
            ScreenCapture.CaptureScreenshotIntoRenderTexture(texture);
        // 第三方画布重建就重新套用切模式（仅纯净相机生效，时钟换轨与会话
        // 同生命周期无需每帧管）；空查每帧一次，代价可忽略。
        RenderOverlayCapture.ReapplyIfNeeded();
        // 绘制前由 BeforeCaptureCamera 夺回目标。帧末再检查一次，记录绘制结束后
        // 游戏可能更新的恢复目标，确保退出时归还最新状态。
        if (surface == VideoSurface.CleanCamera)
        {
            CaptureTarget(camStatic, ref oldStatic);
            CaptureTarget(camBackground, ref oldBackground);
            CaptureTarget(camMain, ref oldMain);
        }
        Flight flight = new Flight { Index = index };
        // 指针位置在**这一帧**采样：见 Flight 里 CursorDrawn 的注释。
        // 两条来源：
        //   · 录制轨迹——按钉扎歌曲时间插值，与画面同源，渲染速度/管线波动
        //     都影响不到它。有轨迹（新录制的回放）一律走这条。
        //   · 活体捕获——旧回放没有轨迹时的回落，位置跑在墙钟上。
        // 10-bit（8 字节/像素）第一版禁用光标叠加：CursorOverlay 仍按 4 字节绘制。
        // 2B-2 再补 16-bit 光标路径；这里先保证不会把 8 字节缓冲当 4 字节写坏。
        if (DrawCursor && bytesPerPixel == 4)
        {
            if (CursorTrack is { Count: > 0 }
                && frameSongPosition.HasValue
                && CursorTrackSampler.Sample(CursorTrack, frameSongPosition.Value, out float nx, out float ny))
            {
                flight.CursorFromTrack = true;
                flight.CursorDrawn = true;
                // 外观仍是现役系统指针（当前主题/大小/热区），每帧对一次；
                // Hidden/Failed 在交付端不区分——轨迹模式画就是意图
                SystemCursor.TryAcquire(out flight.Cursor);
                // 归一化坐标乘回**渲染时**的窗口尺寸，CursorOverlay 的
                // mouseX*(width/screenWidth) 数学原样复用
                flight.MouseX = nx * Screen.width;
                flight.MouseY = ny * Screen.height;
                flight.ScreenW = Screen.width;
                flight.ScreenH = Screen.height;
            }
            else if (Input.mousePresent)
            {
                flight.CursorDrawn = true;
                var look = SystemCursor.TryAcquire(out flight.Cursor);
                flight.CursorHidden = look == SystemCursor.CursorAcquire.Hidden;
                flight.MouseX = Input.mousePosition.x;
                flight.MouseY = Input.mousePosition.y;
                flight.ScreenW = Screen.width;
                flight.ScreenH = Screen.height;
            }
        }
        flight.StartedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        flights.Enqueue(flight);
        PeakInFlight = Math.Max(PeakInFlight, flights.Count);
        // Unity 的成功回读结果只保留完成那一帧；编码背压可能让 FIFO 等待多帧，
        // 此后 request 已释放，hasError 也会变 true。必须在完成回调里拷出像素，
        // 不能把 request 留到 TryTake 再 GetData。光标快照先填好，回调不操作画布。
        Action<AsyncGPUReadbackRequest> completed = request => CompleteReadback(flight, request);
        if (bytesPerPixel == 8)
        {
            if (hdr10)
                AsyncGPUReadback.Request(texture, 0, GraphicsFormat.R16G16B16A16_SFloat, completed);
            else
                AsyncGPUReadback.Request(texture, 0, GraphicsFormat.R16G16B16A16_UNorm, completed);
        }
        else
            AsyncGPUReadback.Request(texture, 0, TextureFormat.RGBA32, completed);
    }

    private void BeforeCaptureCamera(Camera camera)
    {
        if (disposed || targetsRestored) return;
        // scrCamera.Update 会在分辨率变化时重建并改绑 RT，必须在本台相机绘制前
        // 更新快照并夺回目标，否则帧末 Grab 只能读到捕获纹理里的上一帧。
        if (camera == camStatic) CaptureTarget(camera, ref oldStatic);
        else if (camera == camBackground) CaptureTarget(camera, ref oldBackground);
        else if (camera == camMain) CaptureTarget(camera, ref oldMain);
    }

    private void CaptureTarget(Camera camera, ref RenderTexture restoreTarget)
    {
        if (camera == null || camera.targetTexture == texture) return;
        // scrCamera.Update 已释放旧 camRT，恢复时必须使用它本次新绑定的目标。
        restoreTarget = camera.targetTexture;
        camera.targetTexture = texture;
    }

    private void CompleteReadback(Flight flight, AsyncGPUReadbackRequest request)
    {
        long completedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (readbackGate)
        {
            if (disposed) return;
            byte[] pixels = null;
            try
            {
                if (request.hasError) return;
                NativeArray<byte> data = request.GetData<byte>();
                if (data.Length != frameBytes) return;
                if (!buffers.TryRentForReadback(frameBytes, out pixels)) return;
                long copyStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                data.CopyTo(pixels);
                CopyTiming.Record(copyStarted, System.Diagnostics.Stopwatch.GetTimestamp());
                flight.Pixels = pixels;
                pixels = null; // 所有权交给该 flight，直到 FIFO 交付或 Dispose。
            }
            catch (Exception ex)
            {
                // 原生数据/复制失败按该帧回读失败处理，不从 Unity 回调向外抛。
                Debug.LogException(ex);
            }
            finally
            {
                if (pixels != null) buffers.Recycle(pixels);
                ReadbackTiming.Record(flight.StartedTicks, completedTicks);
                flight.Completed = true;
            }
        }
    }

    // 只看队首：完成或出错才交付，保证帧序
    internal bool TryTake(out int index, out byte[] pixels, out bool failed)
    {
        index = -1;
        pixels = null;
        failed = false;
        if (flights.Count == 0) return false;
        Flight head = flights.Peek();
        lock (readbackGate)
        {
            if (!head.Completed) return false;
            pixels = head.Pixels;
            head.Pixels = null;
        }
        flights.Dequeue();
        index = head.Index;
        if (pixels == null)
            return SubstituteLastGood(out pixels, out failed);
        // 完成回调可以乱序；只有 FIFO 消费时才替换「上一成功帧」。
        // 保留位与泵回收的交接由同一把池锁保护，不再复制整帧。
        buffers.HoldFrame(pixels);
        // 指针最后画：此时像素已拷进托管数组，且位置是 Grab 那一帧记下的。
        // rowsBottomUp 照 NeedsRowFlip——编码器只对 CleanCamera 做 vflip。
        if (head.CursorDrawn)
        {
            if (head.Cursor != null)
            {
                CursorOverlay.Draw(pixels, Width, Height, NeedsRowFlip, head.Cursor,
                    head.MouseX, head.MouseY, head.ScreenW, head.ScreenH);
            }
            else if (head.CursorFromTrack || !head.CursorHidden)
            {
                // 轨迹模式：画即意图（用户开了开关、位置是确定性的），外观走手绘箭头兜底。
                // 活体模式：只在「抓取失败」时回落手绘箭头；「被隐藏」什么都不画——
                // 屏幕上没有指针却画一个，就是凭空多出来的幻影箭头。
                CursorOverlay.Draw(pixels, Width, Height, NeedsRowFlip,
                    head.MouseX, head.MouseY, head.ScreenW, head.ScreenH);
            }
        }
        return true;
    }

    // **回读失败的顶替源：引用保留的上一成功帧。**（2026-11-12 他人日志：Intel
    // Iris Xe + 240fps 下回读间歇 hasError，439/18081 帧（2.43%）被黑帧顶替——
    // 正常画面里每隔几十帧插一个全黑，就是「一闪一闪」。）首版用常驻副本实现，
    // 每帧一次整帧 BlockCopy（1080p ≈ 8MB，240fps 下 ~10% 帧预算烧在拷贝上），
    // 而顶替只在 2.4% 的帧发生——改为引用保留：heldFrame 持有最近成功帧的
    // 缓冲（池外），交付下一帧时由 RetireHeld 归还；归还与复用的时序由
    // RecycleOrHold（编码器写完才回调）保证，无数据竞争。失败帧复制一份租借
    // 缓冲提交，行序/字节序与正常帧一致。连续失败仍会造成可见停顿，
    // 顶替只是防闪黑，不能代替及时保存成功回读。上个成功帧缺位才回落黑帧。
    // 顶替计数（供作业收尾写进完成日志）
    internal int SubstituteCount => substituteCount;
    internal int SubstituteMissing => substituteMissing;
    private int substituteCount;
    private int substituteMissing;

    // 编码器泵写完一帧后的回收口。保留帧不回池（它还是顶替源），写完只置位；
    // 滞留帧写完即回池；其余照常回池。**必须替代成功帧路径上的裸 Recycle**：
    // 保留帧若被提前复用，顶替读到的就是被覆盖后的新画面。
    internal void RecycleOrHold(byte[] pixels)
    {
        buffers.RecycleOrHold(pixels);
    }

    // 回读失败的顶替出口（hasError 与尺寸突变共用）：复制保留帧顶替，
    // 缺位（开局连败）才回落黑帧，由作业端 failedReadbacks 计数并提示。
    private bool SubstituteLastGood(out byte[] pixels, out bool failed)
    {
        // 只在 helper 锁内取得源引用和目的 buffer；整帧复制在锁外，
        // 避免编码回调被大像素复制阻塞。
        if (buffers.TryRentSubstitute(frameBytes, out byte[] source, out pixels))
        {
            try { Buffer.BlockCopy(source, 0, pixels, 0, frameBytes); }
            finally { buffers.ReleaseSubstituteSource(source); }
            failed = false;
            substituteCount++;
            return true;
        }
        pixels = null;
        failed = true;
        substituteMissing++;
        return true;
    }

    // 由渲染作业在编码器启动后调用：上限只升不降，避免时序竞争下缩池
    internal void SetSparePoolLimit(int limit)
        => buffers.SetSparePoolLimit(limit);

    internal void Recycle(byte[] pixels)
        => buffers.Recycle(pixels);
    /// <summary>
    /// 建一台只负责「清屏 + 把当前捕获画面贴回屏幕」的相机。
    ///
    /// **为什么必须有它。** CleanCamera 模式把 scrCamera 的三台相机全部指向我们的
    /// RenderTexture。Unity 每帧只会清一次 backbuffer，靠的是最前面那台相机的
    /// clearFlags——三台都不是写给屏幕的了，backbuffer 就再也没人清。
    /// 结果：世界画面冻在最后一帧，而 IMGUI（UMM 窗口等）每帧照常往上叠。
    /// 半透明底色一层层累加 ⇒ 界面越来越亮、文字重影越叠越多（镜厅）。
    /// 这不是收尾那一小段，是整个捕获期都存在的问题。
    ///
    /// 预览相机参数的三处用意：
    ///   · <c>clearFlags = SolidColor</c> + 黑色背景：每帧把 backbuffer 擦干净，
    ///     否则上一帧的 IMGUI 会留下残影（这正是镜厅的来源）。
    ///   · <c>cullingMask = 0</c>：它只负责擦屏和贴图，不重复渲染场景。
    ///   · <c>depth</c> 拉到最大：必须排在所有游戏相机之后，否则它先清屏、
    ///     游戏相机再画到别处，屏幕还是空的。
    /// </summary>
    private void CreatePreviewCamera()
    {
        if (previewCamera != null) return;
        previewHost = new GameObject("Spectre.RenderPreview");
        Object.DontDestroyOnLoad(previewHost);
        previewCamera = previewHost.AddComponent<Camera>();
        previewCamera.clearFlags = CameraClearFlags.SolidColor;
        previewCamera.backgroundColor = Color.black;
        previewCamera.cullingMask = 0;
        previewCamera.depth = 1000f;
        previewCamera.orthographic = true;
        previewCamera.orthographicSize = 1f;
        // 不挂 AudioListener：场景里已经有一个，多一个会刷警告并改变混音
        previewCamera.allowHDR = false;
        previewCamera.allowMSAA = false;
        previewHost.AddComponent<PreviewBlitter>().Source = this;
    }

    // 独立组件而不是给 Camera 挂事件：相机组件自己不能实现 MonoBehaviour 回调，
    // OnPostRender 必须由同物体上的另一个脚本接收
    private sealed class PreviewBlitter : MonoBehaviour
    {
        internal VideoFrameSource Source;
        // 用 OnPostRender 而不是 OnRenderImage：后者要求相机带 image effect 语义
        // （需要 material 参数参与管线），而这里只是"画完把纹理盖上去"
        private void OnPostRender()
        {
            RenderTexture src = Source != null ? Source.texture : null;
            if (src == null) return;
            // 直接用 Graphics.Blit 画到 backbuffer。此时 backbuffer 已被本相机清成黑色，
            // 贴上去就是刚渲染好的那一帧——屏幕上看到的与成片一致（镜像翻转由
            // NeedsRowFlip 在编码侧处理，预览这里不需要，因为 Blit 本身就是屏幕朝向）
            Graphics.Blit(src, (RenderTexture)null);
        }
    }

    /// <summary>
    /// 把三台相机的渲染目标还回去。**捕获一结束就该调，不能等 Dispose。**
    ///
    /// 相机挂在我们的 RenderTexture 上期间，屏幕上没有相机清屏：世界停在最后一帧，
    /// 而 IMGUI 每帧照常往上叠。半透明菜单一层层累加 ⇒ 界面越来越亮、文字重影
    /// 越叠越多（「镜厅」）。这段窗口是后台收尾（ffmpeg 排空 + mux），几十秒到几分钟。
    ///
    /// 幂等：正常路径（ReleaseGameControl）与 Dispose 兜底各会调一次。
    /// </summary>
    internal void RestoreTargets()
    {
        if (targetsRestored) return;
        targetsRestored = true;
        Camera.onPreCull -= BeforeCaptureCamera;
        // 雨滴时钟换轨对两种来源都装了，恢复也必须无条件（在 early return 之前）
        RenderOverlayCapture.Restore();
        // 预览相机先拆：它每帧都在往 backbuffer 贴我们的纹理，留着会让相机还原后
        // 屏幕被一张过期的捕获帧盖住。与相机还原放在同一次调用里，避免中间出现
        // 「游戏相机已写屏幕、预览又盖一层」的混合帧。
        if (previewHost != null)
        {
            Object.Destroy(previewHost);
            previewHost = null;
            previewCamera = null;
        }
        if (surface != VideoSurface.CleanCamera) return;
        // 逐项兜底：相机可能在渲染途中被销毁，任一抛异常都不能带走后面两台。
        // **用构造时抓到的引用**，不是 scrCamera.instance —— 渲染中切过场景的话，
        // instance 已经是新相机，照它还原会打偏，旧相机永远留在我们的纹理上。
        // 最后一次 Grab 后游戏也可能重新绑定，只还原仍由我们占用的相机。
        try { if (camStatic != null && camStatic.targetTexture == texture) camStatic.targetTexture = oldStatic; }
        catch (Exception ex) { Debug.LogException(ex); }
        try { if (camBackground != null && camBackground.targetTexture == texture) camBackground.targetTexture = oldBackground; }
        catch (Exception ex) { Debug.LogException(ex); }
        try { if (camMain != null && camMain.targetTexture == texture) camMain.targetTexture = oldMain; }
        catch (Exception ex) { Debug.LogException(ex); }
    }

    internal void Dispose()
    {
        lock (readbackGate)
        {
            if (disposed) return;
            disposed = true;
            // 回读晚到时不得再读原生数据或租借缓冲；清理尚未交付的托管像素。
            foreach (Flight flight in flights) flight.Pixels = null;
            flights.Clear();
            // 后台泵回调可在 Dispose 后到达；池关闭后只丢弃回收。
            buffers.Dispose();
        }
        RestoreTargets();
        VideoRender.CurrentSurface = null;   // 会话结束：飘字门随帧源一起撤
        if (texture != null)
        {
            texture.Release();
            Object.Destroy(texture);
        }
    }

}
