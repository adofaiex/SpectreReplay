using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

internal static class AuditLifecycleCheck
{
    internal static int Run()
    {
        int failed = RunFixture("pin recovery", PinSource(), PinFixture,
            "AH09 residual pins schedule one autonomous recovery and preserve the DSP probe",
            "AH10 scheduled recovery disposes residual pins without a new render",
            "AH11 an old recovery coroutine cannot remove new-session pins");
        failed += RunFixture("scheduled seek", SeekSource(), SeekFixture,
            "AH12 stopped seek retains exact target across floor setup and final music scheduling",
            "AH13 playing seek commits only the newest request and preserves the original callback",
            "AH14 a stale seek cannot mutate a different replay",
            "AH16 scheduled seek restores every player's floor phase after the audio scrub");
        failed += RunFixture("timeline markers", MarkerSource(), MarkerFixture,
            "AM01 dense markers use half-open buckets and include the last visible endpoint",
            "AM02 sparse markers exclude offscreen keys without clamping the lower bound",
            "AM03 repeated marker refresh has no per-frame managed allocation");
        return failed;
    }

    private static string Methods(string path, params string[] names)
    {
        var root = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir, path)).GetRoot();
        return string.Join("\n", root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => names.Contains(m.Identifier.ValueText)).Select(m => m.ToFullString()));
    }

    private static string PinSource() =>
        "using System; using System.Collections.Generic; public static partial class Subject { "
        + Methods("Features/VideoRender/Patches/VideoRenderPatches.cs", "Uninstall", "ScheduleCleanup", "RetryCleanup")
        + "}";

    private static string SeekSource() =>
        "using System; using System.Collections.Generic; public static partial class TimelineController { "
        + Methods("Features/Replay/Timeline/TimelineController.cs", "Seek", "ApplyScheduledSeek", "Tick") + "}"
        + CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir, "Features/Replay/Patches/Patch_Lifecycle.cs"))
            .GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(c => c.Identifier.ValueText == "Patch_TimelineMusicSchedule").ToFullString();

    private static string MarkerSource()
    {
        var timeline = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir,
            "Features/Replay/Timeline/ReplayTimeline.cs")).GetRoot().DescendantNodes()
            .OfType<FileScopedNamespaceDeclarationSyntax>().Single();
        return "using System; using System.Collections.Generic; " + string.Join("\n", timeline.Members)
            + "public partial class Subject { "
            + Methods("Ui/Timeline/TimelineOverlay.cs", "RefreshMarkers", "AddMarker") + "}";
    }

    private static int RunFixture(string name, string source, string fixture, params string[] labels)
    {
        try
        {
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("Lifecycle_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(source), CSharpSyntaxTree.ParseText(fixture) }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var image = new MemoryStream();
            var result = compilation.Emit(image);
            if (!result.Success) throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
            var values = (bool[])Assembly.Load(image.ToArray()).GetType("Probe").GetMethod("Run").Invoke(null, null);
            if (values.Length != labels.Length) throw new InvalidOperationException("Lifecycle check count mismatch");
            int failed = 0;
            for (int i = 0; i < labels.Length; i++)
            {
                Console.WriteLine("    " + (values[i] ? "✓ " : "✗ ") + labels[i]);
                if (!values[i]) failed++;
            }
            return failed;
        }
        catch (Exception ex)
        {
            Console.WriteLine("    ✗ " + name + ": " + (ex.InnerException ?? ex));
            return 1;
        }
    }

    private const string MarkerFixture = """
using System;
using System.Collections.Generic;
public class KeyEvent { public double SongPosition; }
public class ReplayData { public List<KeyEvent> KeyEvents=new List<KeyEvent>(); }
public struct Rect { public float x,y,width,height; public Rect(float x,float y,float w,float h){this.x=x;this.y=y;width=w;height=h;} }
public static class Mathf { public static int Max(int a,int b)=>Math.Max(a,b); public static int FloorToInt(float x)=>(int)Math.Floor(x); public static float Clamp01(float x)=>Math.Clamp(x,0,1); }
public class Track { public Rect rect=new Rect(0,0,32,10); }
public class Markers { public void SetMarkers(List<Rect> rects,int color){} }
internal static class ViewBoundary {
    internal static void SetView(this ReplayTimelineState state,double start,double end) {
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        typeof(ReplayTimelineState).GetProperty("ViewStart",flags).SetValue(state,start);
        typeof(ReplayTimelineState).GetProperty("ViewSpan",flags).SetValue(state,end-start);
    }
}
public partial class Subject {
    readonly List<Rect> _markerRects=new List<Rect>(64); readonly Markers _markers=new Markers(); readonly Track _track=new Track();
    const int MarkerColor=0;
    public static bool[] RunChecks() {
        var subject=new Subject(); var data=new ReplayData();
        for(int i=0;i<40;i++) data.KeyEvents.Add(new KeyEvent{SongPosition=-10});
        foreach(double t in new[]{1.0,1.03125,1.03125,1.09375,2.0,3.0}) data.KeyEvents.Add(new KeyEvent{SongPosition=t});
        var state=new ReplayTimelineState(); state.Load(data,new[]{0.0,3.0}); state.SetView(1,2);
        subject.RefreshMarkers(state,32);
        bool dense=subject._markerRects.Count==4 && Math.Abs(subject._markerRects[0].x+16.5f)<0.001
            && Math.Abs(subject._markerRects[1].x+15.5f)<0.001 && Math.Abs(subject._markerRects[2].x+13.5f)<0.001
            && Math.Abs(subject._markerRects[3].x-15.5f)<0.001;
        var sparse=new ReplayData(); foreach(double t in new[]{0.0,1.0,2.0,3.0}) sparse.KeyEvents.Add(new KeyEvent{SongPosition=t});
        state.Load(sparse,new[]{0.0,3.0}); state.SetView(1,2); subject.RefreshMarkers(state,32);
        bool visible=subject._markerRects.Count==2;
        state.SetView(4,5); subject.RefreshMarkers(state,32); visible &= subject._markerRects.Count==0;
        state.Load(data,new[]{0.0,3.0}); state.SetView(1,2); subject.RefreshMarkers(state,32);
        long before=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<100;i++) subject.RefreshMarkers(state,32);
        bool noAllocation=GC.GetAllocatedBytesForCurrentThread()==before;
        return new[]{dense,visible,noAllocation};
    }
}
public static class Probe { public static bool[] Run()=>Subject.RunChecks(); }
""";

    private const string PinFixture = """
using System;
using System.Collections;
using System.Collections.Generic;
public static partial class Subject {
    static readonly List<IDisposable> detours=new List<IDisposable>();
    static IDisposable dspDetour; static Func<double> realDspProbe;
    static int cleanupGeneration; static int scheduledCleanupGeneration=-1;
    static void EndBackpressureWait() {}
    public static bool[] Probe() {
        var p=new Pin(); var dsp=new Pin(); detours.Add(p); dspDetour=dsp; realDspProbe=()=>42;
        Uninstall(); Uninstall();
        bool a=MainThread.Starts==1 && detours.Count==1 && dspDetour==dsp && realDspProbe()!=0;
        p.Fails=false; dsp.Fails=false; System.Diagnostics.Stopwatch.Seconds=1;
        MainThread.Pending.MoveNext();
        bool b=detours.Count==0 && dspDetour==null && realDspProbe==null;
        var old=new Pin(); detours.Add(old); Uninstall();
        var pending=MainThread.Pending; cleanupGeneration++;
        var fresh=new Pin{Fails=false}; detours.Clear(); detours.Add(fresh);
        System.Diagnostics.Stopwatch.Seconds=1; pending.MoveNext();
        bool c=fresh.Calls==0 && detours.Count==1;
        return new[]{a,b,c};
    }
}
public static class MainThread {
    public static IEnumerator Pending; public static int Starts;
    public static object StartCoroutine(IEnumerator routine) { Starts++; Pending=routine; routine.MoveNext(); return new object(); }
}
public static class Debug { public static void Log(string s) {} public static void LogError(string s) {} }
namespace System.Diagnostics {
    public class Stopwatch {
        public static double Seconds; public TimeSpan Elapsed => TimeSpan.FromSeconds(Seconds);
        public static Stopwatch StartNew() { Seconds=0; return new Stopwatch(); }
    }
}
public sealed class Pin : IDisposable { public bool Fails=true; public int Calls; public void Dispose() { Calls++; if(Fails) throw new Exception("injected"); } }
public static class Probe {
    public static bool[] Run() => Subject.Probe();
}
""";

    private const string SeekFixture = """
using System;
using System.Collections.Generic;
using System.Reflection;
public class ReplayData {}
public class Floor { public double entryTime; }
public class Level { public List<Floor> listFloors=new List<Floor>{new Floor{entryTime=0.4}}; }
public static class ADOBase { public static Level lm=new Level(); public static Editor editor; public static List<scrPlayer> playerManager=new List<scrPlayer>{new scrPlayer(),new scrPlayer()}; }
public class scrPlayer { public double lastHit; public PlanetarySystem planetarySystem=new PlanetarySystem(); }
public class PlanetarySystem { public int Calls; public double Anchor; public void ScrubToFloorNumber(int floor) { Calls++; Anchor=ADOBase.playerManager.Find(p=>p.planetarySystem==this).lastHit; } }
public class Editor { public List<Floor> floors=new List<Floor>(); public void SelectFloor(Floor f,bool cameraJump) {} public void Play() {} }
public static class Mathf { public static int Clamp(int n,int lo,int hi)=>Math.Max(lo,Math.Min(hi,n)); }
namespace UnityEngine.SceneManagement { public struct Scene { public string name; } public static class SceneManager { public static Scene GetActiveScene()=>new Scene{name="scnGame"}; } }
public static class GCS { public static int checkpointNum; }
public static class SpectreState { public static bool is_playing; public static ReplayData data=new ReplayData(); }
public static class MainThread { public static void Defer(Action action) { action(); } }
public class scrController { public static scrController instance=new scrController(); public int Restarts; public void Restart() { Restarts++; ReplayPlayer.Cursor=0; } }
public class scnEditor { public static scnEditor instance; public void SelectFloor(int n) {} public void Play() {} }
public class scrConductor { public double Requested=-1; public void ScrubMusicToTime(double time) { Requested=time; foreach(var p in ADOBase.playerManager) p.lastHit=time; } }
public static class ReplayPlayer { public static double Cursor; public static bool SeekToTime(double t) { Cursor=t; return true; } }
public static class Debug { public static void LogWarning(string s) {} public static void LogError(string s) {} }
public enum PatchType { Prefix }
public class SpectrePatchAttribute : Attribute { public SpectrePatchAttribute(Type t,string s,PatchType p) {} }
public class Index { public double Clamp(double t)=>t; public int FindFloorIndexAtOrBefore(double t)=>0; }
public class Selection { public double Start,End=10; }
public class StateData { public ReplayData Source=SpectreState.data; public Index Index=new Index(); public Selection Selection=new Selection(); public double Cursor; public void SetCursor(double t){Cursor=t;} }
public static partial class TimelineController {
    public static StateData State=new StateData();
    static ReplayData pendingReplay; static double pendingSongPosition;
    static int seekRequestGeneration;
    internal static int PendingSeekGeneration => seekRequestGeneration;
    static bool SelectionActive=>false; static double ClampToSelection(double t)=>t;
    public static bool[] Probe() {
        var conductor=new scrConductor();
        SpectreState.is_playing=false; Seek(0.75); ReplayPlayer.Cursor=0;
        SpectreState.is_playing=true; ApplyScheduledSeek(conductor);
        bool a=conductor.Requested==0.75 && ReplayPlayer.Cursor==0.75 && GCS.checkpointNum==0;
        Seek(0.25); Seek(0.875); Tick(0);
        int callbacks=0; Action original=()=>callbacks++;
        object[] args={conductor,original};
        typeof(Patch_TimelineMusicSchedule).GetMethod("Prefix",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,args);
        ((Action)args[1])();
        bool b=callbacks==1 && conductor.Requested==0.875 && ReplayPlayer.Cursor==0.875 && State.Cursor==0.875;
        Seek(0.5); SpectreState.data=new ReplayData(); ApplyScheduledSeek(conductor);
        bool c=conductor.Requested==0.875;
        bool phase=true;
        foreach(var p in ADOBase.playerManager)
            phase &= p.lastHit==0.4 && p.planetarySystem.Calls==2 && p.planetarySystem.Anchor==0.4;
        return new[]{a,b,c,phase};
    }
}
public static class Probe {
    public static bool[] Run() => TimelineController.Probe();
}
""";
}
