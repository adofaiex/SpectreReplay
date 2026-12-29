using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// 提取真实方法执行：功能可用性合同、轨道动画重置、Canvas 缩放下的鼠标位移。
internal static class SwarmLifecycleRepairCheck
{
    internal static int Run(string projectRoot)
    {
        Console.WriteLine("  ── Swarm：功能状态 / 轨道动画 / 时间轴坐标 ──");
        string[] labels =
        {
            "LU01 未知功能不可用，已知功能保留多值、全局依赖和版本跳过语义",
            "LU02 重置游戏实际读取的轨道动画键并保留消失动画及拍数",
            "LU03 面板拖动在 0.75x / 1x / 2x Canvas 下跟随鼠标像素",
            "LU04 面板右边缘调整在不同 Canvas 缩放下跟随鼠标像素",
            "LU05 时间轴平移按轨道局部宽度换算而不重复放大屏幕位移",
        };
        try
        {
            string Method(string path, string name) => CSharpSyntaxTree.ParseText(
                    File.ReadAllText(Path.Combine(projectRoot, path)))
                .GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == name).ToFullString();
            string fixture = Fixture
                .Replace("__AVAILABLE__", Method("Patch/Shared/SpectrePatchHub.cs", "IsAvailable"))
                .Replace("__ANIMATIONS__", Method("Features/EffectRemover/EffectRemover.cs", "RemoveTrackAnimations"))
                .Replace("__HANDLE_INPUT__", Method("Ui/Timeline/TimelineOverlay.cs", "HandleInput"))
                .Replace("__POINTER_DELTA__", Method("Ui/Timeline/TimelineOverlay.cs", "PointerDelta"));
            string[] paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator);
            var compilation = CSharpCompilation.Create("SwarmLifecycle_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(fixture) },
                paths.Distinct(StringComparer.OrdinalIgnoreCase).Select(p => MetadataReference.CreateFromFile(p)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var image = new MemoryStream();
            var emitted = compilation.Emit(image);
            if (!emitted.Success)
                throw new InvalidOperationException(string.Join("; ", emitted.Diagnostics
                    .Where(d => d.Severity == DiagnosticSeverity.Error).Take(8)));
            bool[] result = (bool[])Assembly.Load(image.ToArray()).GetType("Fixture")
                .GetMethod("Run").Invoke(null, null);
            if (result.Length != labels.Length) throw new InvalidOperationException("Unexpected lifecycle result count.");
            int failed = 0;
            for (int i = 0; i < labels.Length; i++)
            {
                Console.WriteLine("    " + (result[i] ? "✓ " : "✗ ") + labels[i]);
                if (!result[i]) failed++;
            }
            return failed;
        }
        catch (Exception ex)
        {
            Console.WriteLine("    ✗ LU fixture: " + ex.GetBaseException().Message);
            return labels.Length;
        }
    }

    private const string Fixture = """"
using System;
using System.Collections.Generic;
using System.Linq;
public static class Fixture
{
    public static bool[] Run() => new[]
    {
        FeatureHarness.Run(), AnimationHarness.Run(), TimelineHarness.Drag(),
        TimelineHarness.Resize(), TimelineHarness.Pan(),
    };
}
static class FeatureHarness
{
    sealed class Spec
    {
        public string[] FeatureParts;
        public string Error;
        public bool VersionSkipped;
    }
    static readonly List<Spec> _specs = new List<Spec>();
    static readonly object _lock = new object();
    __AVAILABLE__
    public static bool Run()
    {
        bool empty = !IsAvailable("Replay") && !IsAvailable(null) && !IsAvailable("");
        var common = new Spec();
        _specs.Add(common);
        bool unknown = !IsAvailable("ReplayTypo") && !IsAvailable(null) && !IsAvailable("");
        var replay = new Spec { FeatureParts = new[] { "Replay", "ReplayManualSave" } };
        _specs.Add(replay);
        _specs.Add(new Spec { FeatureParts = new[] { "Other" }, Error = "unrelated failure" });
        bool known = IsAvailable("Replay") && IsAvailable("ReplayManualSave")
            && !IsAvailable("replay") && !IsAvailable(" Replay") && !IsAvailable("ReplayTypo");
        replay.Error = "matching failure";
        bool ownFailure = !IsAvailable("Replay");
        replay.VersionSkipped = true;
        bool skipped = IsAvailable("Replay");
        common.Error = "common dependency failed";
        bool commonFailure = !IsAvailable("Replay");
        return empty && unknown && known && ownFailure && skipped && commonFailure;
    }
}
enum LevelEventType { AnimateTrack }
enum TrackAnimationType { None, Assemble, Assemble_Far, Extend, Grow, Grow_Spin, Fade }
enum TrackAnimationType2 { None, Scatter, Scatter_Far, Retract, Shrink, Shrink_Spin, Fade }
sealed class LevelData
{
    public Dictionary<string, object> trackSettings = new Dictionary<string, object>();
    public TrackAnimationType trackAnimation => (TrackAnimationType)trackSettings["trackAnimation"];
    public TrackAnimationType2 trackDisappearAnimation => (TrackAnimationType2)trackSettings["trackDisappearAnimation"];
}
static class Settings
{
    public static bool EffectRemoverResetTrackAnimation;
    public static float TimelineWidth;
}
static class AnimationHarness
{
    __ANIMATIONS__
    public static bool Run()
    {
        var data = new LevelData();
        data.trackSettings["trackAnimation"] = TrackAnimationType.Extend;
        data.trackSettings["trackDisappearAnimation"] = TrackAnimationType2.Retract;
        data.trackSettings["beatsAhead"] = 2f;
        data.trackSettings["beatsBehind"] = 3f;
        var events = new List<LevelEventType>();
        Settings.EffectRemoverResetTrackAnimation = false;
        RemoveTrackAnimations(events, data);
        bool disabled = data.trackAnimation == TrackAnimationType.Extend
            && data.trackDisappearAnimation == TrackAnimationType2.Retract
            && (float)data.trackSettings["beatsAhead"] == 2f && (float)data.trackSettings["beatsBehind"] == 3f;
        Settings.EffectRemoverResetTrackAnimation = true;
        events.Clear();
        RemoveTrackAnimations(events, data);
        return disabled && events.SequenceEqual(new[] { LevelEventType.AnimateTrack })
            && data.trackAnimation == TrackAnimationType.Fade
            && data.trackDisappearAnimation == TrackAnimationType2.Fade
            && (float)data.trackSettings["beatsAhead"] == 8f && (float)data.trackSettings["beatsBehind"] == 0f
            && !data.trackSettings.ContainsKey("trackAppearAnimation");
    }
}
struct Vector2
{
    public float x, y;
    public Vector2(float x, float y) { this.x = x; this.y = y; }
    public static Vector2 zero => new Vector2(0f, 0f);
    public static Vector2 operator +(Vector2 a, Vector2 b) => new Vector2(a.x + b.x, a.y + b.y);
    public static Vector2 operator -(Vector2 a, Vector2 b) => new Vector2(a.x - b.x, a.y - b.y);
}
struct Rect
{
    public float width, height;
    public Rect(float width, float height) { this.width = width; this.height = height; }
}
sealed class RectTransform
{
    public RectTransform parent;
    public Rect rect;
    public Vector2 anchoredPosition, sizeDelta;
    public float ScreenScale = 1f;
}
sealed class Image { public RectTransform rectTransform = new RectTransform(); }
sealed class Canvas { public RectTransform transform; }
static class RectTransformUtility
{
    public static bool ScreenPointToLocalPointInRectangle(RectTransform space, Vector2 point, object camera, out Vector2 local)
    {
        local = new Vector2(point.x / space.ScreenScale, point.y / space.ScreenScale);
        return true;
    }
}
static class Mathf
{
    public static float Clamp(float value, float min, float max) => Math.Clamp(value, min, max);
    public static float Max(float a, float b) => Math.Max(a, b);
    public static float Abs(float value) => Math.Abs(value);
}
static class Input
{
    public static Vector2 mousePosition, mouseScrollDelta;
    public static bool GetMouseButtonDown(int button) => false;
    public static bool GetMouseButtonUp(int button) => false;
}
static class Time { public static float unscaledTime; }
static class ModernSettingsWindow
{
    public static bool IsOpen => false;
    public static bool IsClosing => false;
}
sealed class ReplayTimelineState
{
    public double ViewSpan = 120d, Panned;
    public void MoveSelectionStart(double time) { }
    public void MoveSelectionEnd(double time) { }
    public void Pan(double delta) { Panned += delta; }
    public void Fit() { }
    public void Zoom(float factor, double time) { }
}
static class TimelineController
{
    public static void SetInputCaptured(bool captured) { }
    public static void PreviewSeek(double time) { }
    public static void Seek(double time) { }
}
sealed class TimelineHarness
{
    const float PanelHeight = 148f, MinPanelWidth = 560f, MaxPanelWidth = 1800f;
    readonly Canvas _canvas;
    readonly RectTransform _root, _track, _titleBar = new RectTransform(), _resizeHandle = new RectTransform();
    readonly Image _startHandle = new Image(), _endHandle = new Image(), _playhead = new Image();
    bool _dragPanel, _dragResize, _inputCaptured, _overTrack, _overTitleBar;
    int _dragMode;
    Vector2 _lastMouse;
    float _panelWidth = 960f, _downTime;
    TimelineHarness(float scale)
    {
        _canvas = new Canvas { transform = new RectTransform { rect = new Rect(1920f, 1080f), ScreenScale = scale } };
        _root = new RectTransform { parent = _canvas.transform, rect = new Rect(960f, PanelHeight), ScreenScale = scale };
        _track = new RectTransform { parent = _root, rect = new Rect(800f, 24f), ScreenScale = scale * 1.25f };
        _lastMouse = new Vector2(10f, 20f);
        Input.mousePosition = new Vector2(110f, 70f);
    }
    static bool ContainsPoint(RectTransform transform, Vector2 point, float padding = 0f) => false;
    static double TimeAtPointer(ReplayTimelineState state, Vector2 point) => 0d;
    void SavePanelPosition() { }
    static bool Near(double value, double expected) => Math.Abs(value - expected) < 0.001d;
    __HANDLE_INPUT__
    __POINTER_DELTA__
    public static bool Drag()
    {
        foreach (float scale in new[] { 0.75f, 1f, 2f })
        {
            var harness = new TimelineHarness(scale) { _dragPanel = true };
            harness.HandleInput(new ReplayTimelineState());
            if (!Near(harness._root.anchoredPosition.x * scale, 100f)
                || !Near(harness._root.anchoredPosition.y * scale, 50f)) return false;
        }
        return true;
    }
    public static bool Resize()
    {
        foreach (float scale in new[] { 0.75f, 1f, 2f })
        {
            var harness = new TimelineHarness(scale) { _dragResize = true };
            harness.HandleInput(new ReplayTimelineState());
            if (!Near((harness._panelWidth - 960f) * 0.5f * scale, 100f)
                || !Near(harness._root.sizeDelta.x, harness._panelWidth)) return false;
        }
        return true;
    }
    public static bool Pan()
    {
        foreach (float scale in new[] { 0.75f, 1f, 2f })
        {
            var harness = new TimelineHarness(scale) { _dragMode = 4 };
            var state = new ReplayTimelineState();
            harness.HandleInput(state);
            if (!Near(state.Panned, -100d / (scale * 1.25f) * state.ViewSpan / harness._track.rect.width)) return false;
        }
        return true;
    }
}
"""";
}
