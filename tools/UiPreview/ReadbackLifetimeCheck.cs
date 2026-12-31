using System;

namespace UiPreview;

// Compile the complete production frame source. Only the GPU/Unity boundary is replaced;
// successful native results expire on the next simulated frame, as Unity specifies.
internal static class ReadbackLifetimeCheck
{
    internal static int Run()
        => RenderRepairCheck.RunFixture("ReadbackLifetime",
            SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Pipeline/RenderPipelineBudget.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Pipeline/RenderStageTiming.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Pipeline/FrameBufferOwnership.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Pipeline/VideoFrameSource.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/Replay/Data/CursorSample.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/Replay/Runtime/CursorTrackSampler.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Pipeline/RenderClock.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Pipeline/RenderFrameSchedule.cs"),
            RenderFrameTimingCheck.CursorJobSource(), Boundary, Fixture);

    internal const string Boundary = """
using System;
using System.Collections.Generic;
namespace UnityEngine
{
    public class Object
    {
        public static void Destroy(Object value) { if (value is GameObject host) host.Destroyed = true; }
        public static void DontDestroyOnLoad(Object value) { }
    }
    public class MonoBehaviour : Object { }
    public class GameObject : Object
    {
        public static bool FailAddComponent;
        internal static GameObject LastPreview;
        private MonoBehaviour component;
        internal bool Destroyed;
        public GameObject(string name) { if (name == "Spectre.RenderPreview") LastPreview = this; }
        internal void LateUpdate()
        {
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            component?.GetType().GetMethod("LateUpdate", flags)?.Invoke(component, null);
        }
        public T AddComponent<T>()
        {
            if (FailAddComponent) throw new InvalidOperationException("component unavailable");
            var result = (T)Activator.CreateInstance(typeof(T), true);
            if (result is MonoBehaviour behaviour) component = behaviour;
            return result;
        }
    }
    public enum RenderTextureFormat { ARGB32, ARGB64, ARGBHalf }
    public enum TextureFormat { RGBA32 }
    public enum CameraClearFlags { SolidColor }
    public struct Color { public static Color black => default; }
    public struct Vector3 { public float x, y; }
    public static class Input { public static Vector3 mousePosition; public static bool mousePresent = true; }
    public static class Screen { public static int width = 2, height = 1; }
    public sealed class WaitForEndOfFrame { }
    public static class AudioSettings { public static double dspTime; }
    public static class Mathf
    {
        public static int CeilToInt(float x) => (int)Math.Ceiling(x);
        public static int Max(int x, int y) => Math.Max(x, y);
        public static float Max(float x, float y) => Math.Max(x, y);
        public static int Min(int x, int y) => Math.Min(x, y);
    }
    public class RenderTexture : Object
    {
        internal readonly byte[] Pixels;
        public RenderTexture(int w, int h, int depth, RenderTextureFormat format)
            => Pixels = new byte[w * h * 4];
        public bool Create() => true;
        public void Release() { }
    }
    public class Camera : Object
    {
        public delegate void CameraCallback(Camera camera);
        public static event CameraCallback onPreCull;
        internal void RenderMarker(int channel, byte marker)
        {
            // Built-in rendering chooses the frame target before invoking onPreCull.
            var frameTarget = targetTexture;
            onPreCull?.Invoke(this);
            frameTarget.Pixels[channel] = marker;
        }
        public RenderTexture targetTexture;
        public CameraClearFlags clearFlags;
        public Color backgroundColor;
        public int cullingMask;
        public float depth, orthographicSize;
        public bool orthographic, allowHDR, allowMSAA;
    }
    public static class Graphics { public static void Blit(RenderTexture a, RenderTexture b) { } }
    public static class Debug { public static void Log(object message) { } public static void LogException(Exception error) { } }
}
namespace UnityEngine.Experimental.Rendering
{
    public enum GraphicsFormat { R16G16B16A16_SFloat, R16G16B16A16_UNorm }
}
namespace Unity.Collections
{
    public struct NativeArray<T>
    {
        private readonly T[] data;
        private readonly bool throwOnCopy;
        public NativeArray(T[] data, bool throwOnCopy) { this.data = data; this.throwOnCopy = throwOnCopy; }
        public int Length => data.Length;
        public void CopyTo(T[] destination)
        {
            if (throwOnCopy) throw new InvalidOperationException("controlled native copy failure");
            Array.Copy(data, destination, data.Length);
        }
    }
}
namespace UnityEngine.Rendering
{
    public sealed class Pending
    {
        public bool Done, Error, Expired, ThrowOnCopy;
        public byte[] Data, CapturedPixels;
        public Action<AsyncGPUReadbackRequest> Callback;
    }
    public struct AsyncGPUReadbackRequest
    {
        internal Pending State;
        public bool done => State.Done;
        public bool hasError => State.Error || State.Expired;
        public Unity.Collections.NativeArray<T> GetData<T>()
        {
            if (hasError || !done) throw new InvalidOperationException("native data unavailable");
            AsyncGPUReadback.NativeReads++;
            return new Unity.Collections.NativeArray<T>((T[])(object)State.Data, State.ThrowOnCopy);
        }
    }
    public static class AsyncGPUReadback
    {
        public static readonly List<Pending> Requests = new();
        public static int NativeReads;
        private static AsyncGPUReadbackRequest Add(UnityEngine.RenderTexture texture,
            Action<AsyncGPUReadbackRequest> callback)
        {
            var pending = new Pending { Callback = callback, CapturedPixels = (byte[])texture.Pixels.Clone() };
            Requests.Add(pending);
            return new AsyncGPUReadbackRequest { State = pending };
        }
        public static AsyncGPUReadbackRequest Request(UnityEngine.RenderTexture t, int mip,
            UnityEngine.TextureFormat f, Action<AsyncGPUReadbackRequest> callback) => Add(t, callback);
        public static AsyncGPUReadbackRequest Request(UnityEngine.RenderTexture t, int mip,
            UnityEngine.Experimental.Rendering.GraphicsFormat f, Action<AsyncGPUReadbackRequest> callback) => Add(t, callback);
        public static void CompleteCapturedPixels(int index)
        {
            var pending = Requests[index];
            pending.Done = true;
            pending.Data = (byte[])pending.CapturedPixels.Clone();
            pending.Callback(new AsyncGPUReadbackRequest { State = pending });
        }
        public static void Complete(int index, byte value, int length = 8, bool error = false, bool throwOnCopy = false)
        {
            var p = Requests[index];
            p.Done = true; p.Error = error; p.ThrowOnCopy = throwOnCopy;
            p.Data = new byte[length]; Array.Fill(p.Data, value);
            p.Callback(new AsyncGPUReadbackRequest { State = p });
        }
        public static void NextFrame()
        {
            foreach (var p in Requests)
                if (p.Done) { p.Expired = true; Array.Fill(p.Data, (byte)0xEE); }
        }
        public static void Reset() { Requests.Clear(); NativeReads = 0; }
    }
}
public sealed class scrCamera
{
    public static scrCamera instance = new();
    public UnityEngine.Camera Bgcamstatic = new(), BGcam = new(), camobj = new();
}
public enum States { Countdown, Checkpoint, PlayerControl }
public sealed class scrController { public static scrController instance = new(); public States state = States.PlayerControl; }
public sealed class Song { public float pitch = 1; }
public sealed class scrConductor
{
    public Song song = new(); public bool hasSongStarted;
    public double dspTimeSong, addoffset; public static float calibration_i;
    public int countdownTicks = 4; public float countdownSpeedMultiplier = 1, crotchetAtStart = 0.5f;
}
public sealed class Mixdown
{
    public int Captures, SampleRate = 48000, Channels = 2;
    public Func<double, double> MixKeySounds;
    public void CaptureFrame() => Captures++;
}
public static class LocalizationManager { public static string GetLocalizedText(string key) => key; }
namespace SpectreReplay.Features.VideoRender
{
    internal static class UnscaledDeltaPin { public static int Ticks; public static void TickFrame() => Ticks++; }
    internal static class VideoRender
    {
        public static VideoSurface? CurrentSurface;
        public static bool Pinned;
        public static double PinnedSongPosition;
        public struct RenderRange { public bool Enabled; public double StartSongPosition; }
        public static VideoRenderJob Current = new();
        public static void PinTimeline(double song) { Pinned = true; PinnedSongPosition = song; }
        public static bool TryReadPinnedPosition(out double song) { song = PinnedSongPosition; return Pinned; }
    }
    internal sealed partial class VideoRenderJob { public int FramesTotal; public string PipelineSummary; }

    public static class RenderOverlayCapture
    {
        public static void InstallClockOverride(IReadOnlyList<string> excludeTypes = null) { }
        public static void InstallCameraCapture(UnityEngine.Camera camera) { }
        public static void ReapplyIfNeeded() { }
        public static void Restore() { }
    }
    public static class ScreenCapture
    { public static void CaptureScreenshotIntoRenderTexture(UnityEngine.RenderTexture texture) { } }
    public sealed class SystemCursorImage { }
    public static class SystemCursor
    {
        public enum CursorAcquire { Hidden, Failed }
        public static CursorAcquire TryAcquire(out SystemCursorImage image)
        { image = null; return CursorAcquire.Failed; }
    }
    public static class CursorOverlay
    {
        public static bool IsSystemCursorHidden() => false;
        public static void Draw(byte[] pixels, int width, int height, bool flip,
            float x, float y, float sw, float sh) { pixels[0] = (byte)x; }
        public static void Draw(byte[] pixels, int width, int height, bool flip, SystemCursorImage cursor,
            float x, float y, float sw, float sh) { pixels[0] = (byte)x; }
    }
}
""";

    private const string Fixture = """
using System;
using System.Collections.Generic;
using SpectreReplay.Features.VideoRender;
using UnityEngine.Rendering;
public static class RenderRepairFixture_ReadbackLifetime
{
    private static void Check(List<string> r, bool ok, string label)
        => r.Add((ok ? "✓ " : "✗ ") + label);
    private static bool Take(VideoFrameSource source, int expectedIndex, byte expectedValue, out byte[] pixels)
    {
        bool ready = source.TryTake(out int index, out pixels, out bool failed);
        return ready && !failed && index == expectedIndex && pixels != null && pixels[0] == expectedValue;
    }
    public static string[] Run()
    {
        var r = new List<string>();
        AsyncGPUReadback.Reset();
        var source = new VideoFrameSource(VideoSurface.WholeScreen, 2, 1);
        source.Grab(10, null);
        AsyncGPUReadback.Complete(0, 0x31);
        AsyncGPUReadback.NextFrame(); // Encoding backpressure: native result is already disposed.
        Check(r, Take(source, 10, 0x31, out byte[] delayed) && source.SubstituteMissing == 0,
            "RF01 成功回读跨帧等待编码器后仍交付原像素，不变黑帧");
        Check(r, source.Budget.FrameBytes == source.Width * source.Height * source.BytesPerPixel
                && source.MaxInFlight == source.Budget.MaxInFlight && source.PeakInFlight == 1
                && source.ReadbackTiming.Samples == 1 && source.CopyTiming.Samples == 1,
            "AP06 完整帧源使用统一预算并实际记录完成回调与复制，不只检查声明");
        if (delayed != null) source.RecycleOrHold(delayed);
        source.Dispose();

        AsyncGPUReadback.Reset();
        source = new VideoFrameSource(VideoSurface.WholeScreen, 2, 1);
        source.Grab(0, null);
        AsyncGPUReadback.Complete(0, 0x11);
        bool seed = Take(source, 0, 0x11, out byte[] first);
        source.RecycleOrHold(first);
        source.Grab(1, null);
        AsyncGPUReadback.Complete(1, 0x22);
        AsyncGPUReadback.NextFrame();
        Check(r, seed && Take(source, 1, 0x22, out _) && source.SubstituteCount == 0,
            "RF02 延迟消费的成功帧不得错误顶替成上一帧");
        source.Dispose();

        AsyncGPUReadback.Reset();
        source = new VideoFrameSource(VideoSurface.WholeScreen, 2, 1);
        source.Grab(0, null); source.Grab(1, null);
        AsyncGPUReadback.Complete(1, 0x42);
        bool waitsForHead = !source.TryTake(out _, out _, out _);
        AsyncGPUReadback.NextFrame();
        AsyncGPUReadback.Complete(0, 0x41);
        bool head = Take(source, 0, 0x41, out byte[] orderedFirst);
        source.RecycleOrHold(orderedFirst);
        Check(r, waitsForHead && head && Take(source, 1, 0x42, out _) && source.SubstituteCount == 0,
            "RF03 乱序完成保持FIFO，先完成的后序帧也不因等待队首过期");
        source.Dispose();

        AsyncGPUReadback.Reset();
        source = new VideoFrameSource(VideoSurface.WholeScreen, 2, 1);
        source.Grab(0, null); source.Grab(1, null); source.Grab(2, null);
        AsyncGPUReadback.Complete(0, 0x71);
        AsyncGPUReadback.Complete(2, 0x73); // Later success must not become frame 1's fallback.
        AsyncGPUReadback.Complete(1, 0, error: true);
        bool deliveredFirst = Take(source, 0, 0x71, out first);
        source.RecycleOrHold(first);
        bool substituted = Take(source, 1, 0x71, out byte[] fallback);
        source.Recycle(fallback);
        Check(r, deliveredFirst && substituted && Take(source, 2, 0x73, out _)
                && source.SubstituteCount == 1 && source.SubstituteMissing == 0,
            "RF04 真失败只顶替最近已交付的帧，不能用先完成的未来帧");
        source.Dispose();

        AsyncGPUReadback.Reset();
        source = new VideoFrameSource(VideoSurface.WholeScreen, 2, 1);
        source.Grab(0, null);
        source.Dispose();
        int readsBeforeCloseCallback = AsyncGPUReadback.NativeReads;
        AsyncGPUReadback.Complete(0, 0x51);
        Check(r, AsyncGPUReadback.NativeReads == readsBeforeCloseCallback
                && source.InFlight == 0 && !source.TryTake(out _, out _, out _),
            "RF05 关闭后晚到回调不访问原生像素或复活队列");

        bool precision = true;
        foreach (int mode in new[] { 0, 1, 2 })
        {
            AsyncGPUReadback.Reset();
            source = new VideoFrameSource(VideoSurface.CleanCamera, 2, 1, tenBit: mode == 1, hdr10: mode == 2);
            source.Grab(0, null);
            AsyncGPUReadback.Complete(0, 0x61, length: mode == 0 ? 8 : 16);
            AsyncGPUReadback.NextFrame();
            bool ok = Take(source, 0, 0x61, out byte[] pixels);
            precision &= ok && pixels.Length == (mode == 0 ? 8 : 16) && source.NeedsRowFlip;
            source.RecycleOrHold(pixels);
            source.Dispose();
        }
        Check(r, precision, "RF06 8-bit/16-bit/HDR半浮点保留字节数与行序，成功结果不依赖request寿命");

        AsyncGPUReadback.Reset();
        source = new VideoFrameSource(VideoSurface.WholeScreen, 2, 1) { DrawCursor = true };
        UnityEngine.Input.mousePosition = new UnityEngine.Vector3 { x = 7 };
        source.Grab(0, null);
        UnityEngine.Input.mousePosition = new UnityEngine.Vector3 { x = 9 };
        AsyncGPUReadback.Complete(0, 0x21);
        AsyncGPUReadback.NextFrame();
        Check(r, Take(source, 0, 7, out _), "RF07 延迟交付仍使用捕获帧的光标位置");
        source.Dispose();

        AsyncGPUReadback.Reset();
        source = new VideoFrameSource(VideoSurface.WholeScreen, 2, 1);
        source.Grab(0, null);
        AsyncGPUReadback.Complete(0, 0x81);
        bool beforeCopyFailure = Take(source, 0, 0x81, out first);
        source.RecycleOrHold(first);
        source.Grab(1, null);
        AsyncGPUReadback.Complete(1, 0x82, throwOnCopy: true);
        Check(r, beforeCopyFailure && Take(source, 1, 0x81, out fallback) && source.SubstituteCount == 1,
            "RF08 原生复制异常不发布半成品或外抛，仍顶替最近成功帧");
        source.Recycle(fallback);
        source.Dispose();

        AsyncGPUReadback.Reset();
        source = new VideoFrameSource(VideoSurface.WholeScreen, 2, 1);
        source.Grab(0, null);
        AsyncGPUReadback.Complete(0, 0x91, length: 4);
        bool invalid = source.TryTake(out int invalidIndex, out byte[] invalidPixels, out bool invalidFailed);
        source.Grab(1, null);
        AsyncGPUReadback.Complete(1, 0x92);
        Check(r, invalid && invalidIndex == 0 && invalidFailed && invalidPixels == null
                && source.SubstituteMissing == 1 && Take(source, 1, 0x92, out _),
            "RF09 长度异常仍按失败交付且不污染后续成功帧");
        source.Dispose();

        AsyncGPUReadback.Reset();
        UnityEngine.Screen.width = 200;
        var track = new[]
        {
            new SpectreReplay.Features.Replay.CursorSample { SongPosition = 0, X = 0, Y = 0 },
            new SpectreReplay.Features.Replay.CursorSample { SongPosition = 1, X = 1, Y = 1 }
        };
        source = new VideoFrameSource(VideoSurface.WholeScreen, 2, 1)
        { DrawCursor = true, CursorTrack = track };
        VideoRender.Pinned = true; VideoRender.PinnedSongPosition = 0.95;
        source.Grab(0, 0.25);
        source.Grab(1, 0.75);
        AsyncGPUReadback.Complete(1, 0x42, length: source.Width * source.Height * 4);
        bool fifoHeld = !source.TryTake(out _, out _, out _);
        AsyncGPUReadback.Complete(0, 0x41, length: source.Width * source.Height * 4);
        AsyncGPUReadback.NextFrame();
        VideoRender.PinnedSongPosition = 10;
        Check(r, fifoHeld && Take(source, 0, 50, out _) && Take(source, 1, 150, out _),
            "FPS04 real cursor sampler uses supplied pixel phase, not advanced pin, through delayed out-of-order readback");
        source.Dispose();

        bool callerPhase = true;
        foreach ((int sim, int output) in new[] { (15,60), (59,60), (60,60), (120,60), (480,15) })
        foreach (VideoSurface surface in new[] { VideoSurface.CleanCamera, VideoSurface.WholeScreen })
        foreach (int mode in new[] { 0, 1, 2 }) // stable pin, first pin, destroyed conductor
        {
            AsyncGPUReadback.Reset(); UnscaledDeltaPin.Ticks = 0;
            VideoRender.Pinned = mode != 1; VideoRender.PinnedSongPosition = 0.5;
            UnityEngine.Input.mousePosition = new UnityEngine.Vector3 { x = 77 };
            var capture = new CaptureSubject { fps = sim, outputFps = output, clock = new RenderClock(sim),
                anchorSongPosition = 0.5, timelinePinned = mode != 1,
                frames = new VideoFrameSource(surface, 2, 1) { DrawCursor = true,
                    CursorTrack = new[] {
                        new SpectreReplay.Features.Replay.CursorSample { SongPosition = 0.5, X = 0.25f },
                        new SpectreReplay.Features.Replay.CursorSample { SongPosition = 0.5 + 1.0/sim, X = 0.75f } } } };
            if (mode == 2) capture.conductor = null;
            var flow = capture.Step();
            bool reachedEof = flow.MoveNext() && flow.Current is UnityEngine.WaitForEndOfFrame;
            // Model the rendered world at EOF; a replay callback may adjust pin during Update.
            // The sample must be read after that callback, not before the EOF yield.
            VideoRender.PinnedSongPosition = 0.5;
            bool finished = !flow.MoveNext();
            VideoRender.PinnedSongPosition = 10;
            AsyncGPUReadback.Complete(0, 0x51, length: capture.frames.Width * capture.frames.Height * 4);
            AsyncGPUReadback.NextFrame();
            byte expected = mode == 1 ? (byte)77 : (byte)50;
            callerPhase &= reachedEof && finished && capture.clock.FrameIndex == 1
                && UnscaledDeltaPin.Ticks == 1 && capture.mixdown.Captures == 1
                && capture.captureRepeats.Count == 1
                && capture.captureRepeats.Dequeue() == RenderFrameSchedule.Repeats(0, sim, output)
                && Take(capture.frames, 0, expected, out _);
            capture.frames.Dispose();
        }
        Check(r, callerPhase,
            "FPS05 production EOF caller preserves world/cursor phase across FPS, surfaces, first pin and destroyed conductor");
        bool aligned = true;
        foreach (bool bga in new[] { false, true })
        {
            AsyncGPUReadback.Reset();
            var capture = new CaptureSubject { fps = 60, outputFps = 60, clock = new RenderClock(60),
                anchorSongPosition = 0.5, pinnedElapsed = 0.5, reAnchors = 0, UseKeySounds = true,
                frames = new VideoFrameSource(VideoSurface.CleanCamera, 2, 1) };
            capture.options.Bga = bga;
            for (int i = 0; i < 30; i++) capture.clock.Advance();
            // 第一帧强制重锚，随后改速。两条轨道必须在同一个渲染时刻读到同一个曲中位置。
            for (int i = 0; i < 2; ++i)
            {
                capture.conductor.song.pitch = i == 0 ? 2 : 1;
                UnityEngine.AudioSettings.dspTime = 2.0 + (31 + i) / 60.0;
                var flow = capture.Step();
                while (flow.MoveNext()) { }
                double now = VideoRender.PinnedSongPosition;
                aligned &= capture.reAnchors == i + 1 && Math.Abs(now - UnityEngine.AudioSettings.dspTime * capture.conductor.song.pitch) < 1e-8;
                aligned &= bga ? capture.mixdown.MixKeySounds == null : capture.mixdown.MixKeySounds != null
                    && Math.Abs(capture.mixdown.MixKeySounds(capture.clock.Time) - now) < 1e-8;
                AsyncGPUReadback.Complete(i, 0x55, length: capture.frames.Width * capture.frames.Height * 4);
                capture.frames.TryTake(out _, out _, out _);
            }
            capture.frames.Dispose();
        }
        Check(r, aligned, "KS-ANCHOR 非零起锚时间下重新对时及变速，按键音和画面都对齐歌曲，纯背景模式跳过合成");
        UnityEngine.Screen.width = 2;
        VideoRender.Pinned = false; VideoRender.PinnedSongPosition = 0;
        return r.ToArray();
    }
}
""";
}
