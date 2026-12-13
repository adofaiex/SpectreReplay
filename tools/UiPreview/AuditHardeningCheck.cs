using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

internal static class AuditHardeningCheck
{
    internal static int Run()
    {
        return RunUnpatch() + RunInputBlock() + RunBoundedRead() + RunCalibrationWiring()
            + ReplayCheck.ReplayReadRunsOffCallerThread();
    }

    private static int RunCalibrationWiring()
    {
        try
        {
            string source = SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Patches/VideoRenderClockPatches.cs");
            string prefix = CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes()
                .OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "Patch_RenderClockAsyncPosition")
                .DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Prefix")
                .WithAttributeLists(default).ToFullString();
            string code = @"using System;
public sealed class Song { public double pitch = 2; }
public sealed class scrConductor { public static float calibration_i; public Song song = new Song(); public double dspTimeSong = 10; public double addoffset = 1.25; }
public sealed class Clock { public double DspTime = 20; public double SongPosition(double dsp, double pitch, double offset, double calibration) => (DspTime - dsp - calibration) * pitch - offset; }
public static class RenderClockSource { public static bool ControlsTime = true; public static Clock ActiveClock = new Clock(); }
public static class Subject { " + prefix + @"
public static bool Run() { scrConductor.calibration_i = 0.137f; double result = 0; bool runOriginal = Prefix(new scrConductor(), ref result); return !runOriginal && Math.Abs(result - ((20 - 10 - (double)scrConductor.calibration_i) * 2 - 1.25)) < 0.000001; }
}";
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("Calibration_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(code) }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var image = new MemoryStream();
            var result = compilation.Emit(image);
            if (!result.Success) throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
            bool pass = (bool)Assembly.Load(image.ToArray()).GetType("Subject").GetMethod("Run").Invoke(null, null);
            Console.WriteLine("    " + (pass ? "✓ " : "✗ ") + "AH15 async render clock applies non-zero game calibration");
            return pass ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("    ✗ AH15 async calibration wiring: " + (ex.InnerException ?? ex));
            return 1;
        }
    }

    private static int RunUnpatch()
    {
        try
        {
            string source = SrcUtil.Source(Driver.ProjectDir, "Patch/Shared/SpectrePatchHub.cs");
            string unapply = CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes()
                .OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Unapply").ToFullString();
            string code = "using System; using System.Collections.Generic; using System.Reflection; public static class Subject { "
                + unapply + Fixture + " }";
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("Audit_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(code) }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var image = new MemoryStream();
            var result = compilation.Emit(image);
            if (!result.Success) throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
            var results = (bool[])Assembly.Load(image.ToArray()).GetType("Subject").GetMethod("Run").Invoke(null, null);
            string[] labels = { "AH01 failed unpatch retains applied state and still attempts other targets",
                "AH02 successful retry removes residual patches and clears applied state" };
            int failed = 0;
            for (int i = 0; i < labels.Length; i++)
            {
                Console.WriteLine("    " + (results[i] ? "✓ " : "✗ ") + labels[i]);
                if (!results[i]) failed++;
            }
            return failed;
        }
        catch (Exception ex)
        {
            Console.WriteLine("    ✗ audit hardening fixture: " + (ex.InnerException ?? ex));
            return 1;
        }
    }

    private static int RunBoundedRead()
    {
        int failed = 0;
        void Check(bool value, string label)
        {
            Console.WriteLine("    " + (value ? "✓ " : "✗ ") + label);
            if (!value) failed++;
        }
        using (var stream = new MemoryStream(new byte[] { 1, 2, 3 }))
            Check(SpectreReplay.Features.Replay.BoundedFile.Read(stream, 3).SequenceEqual(new byte[] { 1, 2, 3 }),
                "AH05 bounded read accepts exactly-at-limit input");
        using (var stream = new MemoryStream(new byte[4]))
        {
            bool rejected = false;
            try { SpectreReplay.Features.Replay.BoundedFile.Read(stream, 3); }
            catch (InvalidDataException) { rejected = stream.Position == 0; }
            Check(rejected, "AH06 oversized input rejected before reading or allocating its content");
        }
        using (var stream = new ChangingStream(4, new byte[] { 1, 2, 3 }))
        {
            bool rejected = false;
            try { SpectreReplay.Features.Replay.BoundedFile.Read(stream, 4); }
            catch (EndOfStreamException) { rejected = true; }
            Check(rejected, "AH07 bounded read rejects truncated input instead of padding zeros");
        }
        using (var stream = new ChangingStream(2, new byte[] { 1, 2, 3 }))
        {
            bool rejected = false;
            try { SpectreReplay.Features.Replay.BoundedFile.Read(stream, 3); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "AH08 bounded read rejects input growing after length check");
        }
        return failed;
    }

    private sealed class ChangingStream : MemoryStream
    {
        private readonly long reportedLength;
        internal ChangingStream(long length, byte[] bytes) : base(bytes) { reportedLength = length; }
        public override long Length => reportedLength;
    }

    private static int RunInputBlock()
    {
        try
        {
            string code = SrcUtil.Source(Driver.ProjectDir, "Ui/UiInputBlock.cs") + UiFixture;
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("InputBlock_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(code) }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var image = new MemoryStream();
            var result = compilation.Emit(image);
            if (!result.Success) throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
            var results = (bool[])Assembly.Load(image.ToArray()).GetType("UiProbe").GetMethod("Run").Invoke(null, null);
            string[] labels = { "AH03 failed input blocker construction cleans up and reports one failure",
                "AH04 input blocker retries construction and restores raycast blocking" };
            int failed = 0;
            for (int i = 0; i < labels.Length; i++)
            {
                Console.WriteLine("    " + (results[i] ? "✓ " : "✗ ") + labels[i]);
                if (!results[i]) failed++;
            }
            return failed;
        }
        catch (Exception ex)
        {
            Console.WriteLine("    ✗ input blocker fixture: " + (ex.InnerException ?? ex));
            return 1;
        }
    }

    private const string UiFixture = """
namespace UnityEngine
{
    public class Object { public static int Destroyed; public static void Destroy(Object obj) { Destroyed++; } public static void DontDestroyOnLoad(Object obj) {} }
    public class GameObject : Object
    {
        public static bool Fail = true;
        public bool activeSelf = true;
        public Transform transform = new RectTransform();
        public GameObject(string name) {}
        public void SetActive(bool value) { activeSelf = value; }
        public T AddComponent<T>() where T : new()
        {
            if (typeof(T) == typeof(UnityEngine.UI.Image) && Fail) throw new System.InvalidOperationException("injected image failure");
            var item = new T();
            if (item is UnityEngine.UI.Image image) image.rectTransform = (RectTransform)transform;
            return item;
        }
    }
    public class Transform {}
    public class RectTransform : Transform { public Vector2 anchorMin, anchorMax, pivot, anchoredPosition, sizeDelta; }
    public struct Rect { public float x,y,width,height; public Rect(Vector2 pos, Vector2 size) { x=pos.x; y=pos.y; width=size.x; height=size.y; } public float yMax => y+height; public Vector2 position { get => new Vector2(x,y); set { x=value.x; y=value.y; } } public Vector2 size { get => new Vector2(width,height); set { width=value.x; height=value.y; } } }
    public struct Vector2
    {
        public float x,y; public Vector2(float a,float b) { x=a; y=b; } public static Vector2 zero => new Vector2();
        public static bool operator ==(Vector2 a,Vector2 b) => a.x==b.x && a.y==b.y;
        public static bool operator !=(Vector2 a,Vector2 b) => !(a==b);
        public override bool Equals(object other) => other is Vector2 v && this==v; public override int GetHashCode() => 0;
    }
    public struct Color { public Color(float a,float b,float c,float d) {} }
    public enum RenderMode { ScreenSpaceOverlay }
    public class Canvas { public RenderMode renderMode; public int sortingOrder; }
    public static class Screen { public static int height=1080; }
    public static class Debug { public static int Errors; public static void LogError(object message) { Errors++; } }
}
namespace UnityEngine.UI
{
    public class GraphicRaycaster {}
    public class CanvasRenderer { public bool cullTransparentMesh; }
    public class Image { public UnityEngine.RectTransform rectTransform; public UnityEngine.Color color; public bool raycastTarget; public CanvasRenderer canvasRenderer=new CanvasRenderer(); }
}
public static class UiProbe
{
    public static bool[] Run()
    {
        var rect = new UnityEngine.Rect { width=200,height=100 };
        SpectreReplay.Ui.UiInputBlock.Place(rect);
        SpectreReplay.Ui.UiInputBlock.Place(rect);
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var type = typeof(SpectreReplay.Ui.UiInputBlock);
        bool cleaned = type.GetField("_root",flags).GetValue(null)==null && type.GetField("_image",flags).GetValue(null)==null
            && UnityEngine.Object.Destroyed==2 && UnityEngine.Debug.Errors==1;
        UnityEngine.GameObject.Fail=false;
        SpectreReplay.Ui.UiInputBlock.Place(rect);
        var image = (UnityEngine.UI.Image)type.GetField("_image",flags).GetValue(null);
        bool recovered = image!=null && image.raycastTarget && image.rectTransform.sizeDelta.x==200;
        SpectreReplay.Ui.UiInputBlock.Destroy();
        return new[] { cleaned,recovered };
    }
}
""";

    private const string Fixture = """
private const string LogTag = "fixture";
private enum HarmonyPatchType { All }
private sealed class Spec { public Owner Owner; public MethodBase[] Targets; public string Id = "fixture"; public bool Applied = true, UnapplyFailed; }
private sealed class Owner
{
    public bool Fail = true;
    public int Calls;
    public void Unpatch(MethodBase target, HarmonyPatchType type, string id)
    {
        Calls++;
        if (Fail && Calls == 1) throw new InvalidOperationException("injected");
    }
}
private static class AsyncLog { public static int Warnings; public static void Warning(string message) { Warnings++; } }
public static bool[] Run()
{
    var method = typeof(Subject).GetMethod("Run");
    var owner = new Owner();
    var spec = new Spec { Owner = owner, Targets = new MethodBase[] { method, method } };
    Unapply(spec);
    bool failedSafely = spec.Applied && spec.UnapplyFailed && owner.Calls == 2 && AsyncLog.Warnings == 1;
    owner.Fail = false;
    Unapply(spec);
    return new[] { failedSafely, !spec.Applied && !spec.UnapplyFailed && owner.Calls == 4 };
}
""";
}
