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
            "AH16 scheduled seek restores every player's floor phase after the audio scrub",
            "AH17 timeline game restart restores recorded speed-trial mode and multiplier",
            "AH18 normal-speed replay clears a stale speed-trial multiplier before restart",
            "AH19 editor timeline seek restores quick-pitched speed before rebuilding the song path",
            "AH20 a seek after Won restarts the editor at floor 304 and the recorded 1.2x speed",
            "AH21 a stopped editor seek selects the intended floor and waits for Play before applying speed and keys",
            "AH22 rejected starts cannot pass a seek to a fresh attempt on the same replay",
            "AH23 a different game checkpoint cancels the seek before audio, planets or replay keys change",
            "AH24 a second start invalidates a delayed music callback even at the same checkpoint",
            "AH25 a practice seek retains its mode and nonzero checkpoint through reload",
            "AH26 a speed trial restores both the level start and the checkpoint after Awake resets it",
            "AH27 selecting a timeline floor leaves the editor undo and redo history intact",
            "AH28 the game hit sounds are rescheduled on the final seek clock",
            "AH29 a different level cannot inherit the pending game start or its music scrub",
            "AH30 plain editor Play after a completed seek restores 1.2x at the selected floor and at zero without scrubbing again",
            "AH31 editor replay speed stays local to the loaded chart and replay and yields to recording, rendering and Ctrl-Play");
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

    private static string TimelineTypes(string file)
    {
        var timeline = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir,
            "Features/Replay/Timeline/" + file)).GetRoot().DescendantNodes()
            .OfType<FileScopedNamespaceDeclarationSyntax>().Single();
        return string.Join("\n", timeline.Members);
    }

    private static string SeekSource() =>
        "using System; using System.Collections.Generic; using System.IO; " + TimelineTypes("ReplayTimeline.cs")
        + "\n" + TimelineTypes("TimelineController.cs")
        + "\nstatic class ReplayAnalyzer { "
        + Methods("Features/Replay/Runtime/ReplayAnalyzer.cs", "PathsEqual", "PathComparison") + "}"
        + "\npublic static partial class ReplayPlayer { "
        + Methods("Features/Replay/Runtime/ReplayPlayer.cs", "FindFloorAtTime", "SeekToTime") + "}"
        + "\n" + string.Join("\n", CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir, "Features/Replay/Patches/Patch_Lifecycle.cs"))
            .GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Where(c => c.Identifier.ValueText is "Patch_TimelineMusicSchedule" or "Patch_TimelineEditorSpeed" or "Patch_TimelineGameStart")
            .Select(c => c.ToFullString()));

    private static string MarkerSource()
    {
        return "using System; using System.Collections.Generic; " + TimelineTypes("ReplayTimeline.cs")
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
using static TimelineController;
public class KeyEvent { public double SongPosition; }
public class ReplayData {
    public string SceneName, LevelPath;
    public bool? SpeedTrailMode, QuickPitched;
    public double? SpeedTrail, PlaybackSpeed;
    public List<KeyEvent> KeyEvents = new() { new() { SongPosition=0.5 }, new() { SongPosition=35.065 } };
}
public class Floor { public double entryTime; }
public class Level {
    public List<Floor> listFloors = new() { new() { entryTime=0.4 } };
    public Level() {
        for (int i=1; i<304; i++) listFloors.Add(new Floor { entryTime=1+i/10.0 });
        listFloors.Add(new Floor { entryTime=34.759 });
        listFloors.Add(new Floor { entryTime=35.065 });
    }
}
public static class ADOBase {
    public static Level lm=new Level();
    public static scnEditor editor;
    public static scnGame customLevel=new scnGame();
    public static List<scrPlayer> playerManager=new() { new(), new() };
}
public class SaveStateScope : IDisposable {
    readonly scnEditor editor;
    public SaveStateScope(scnEditor editor, bool skipSaving=false) {
        this.editor=editor;
        if (!skipSaving && editor.changingState==0) editor.HistoryWrites++;
        editor.changingState++;
    }
    public void Dispose() { editor.changingState--; }
}
public class scrPlayer { public double lastHit; public PlanetarySystem planetarySystem=new PlanetarySystem(); }
public class PlanetarySystem {
    public int Calls, Floor;
    public double Anchor;
    public void ScrubToFloorNumber(int floor) {
        Calls++;
        Floor=floor;
        Anchor=ADOBase.playerManager.Find(p=>p.planetarySystem==this).lastHit;
    }
}
public class scnEditor {
    public scnGame customLevel=new scnGame();
    public List<Floor> floors=ADOBase.lm.listFloors;
    public int Selected, selectedFloorCached, Plays, HistoryWrites, changingState;
    public float playbackSpeed=1f, PathSpeed;
    public bool playMode, PathQuickPitched;
    public void SelectFloor(Floor f,bool cameraJump) {
        using (new SaveStateScope(this)) Selected=floors.IndexOf(f);
    }
    public void Play(float? ctrlSpeed=null) {
        Plays++;
        playbackSpeed=ctrlSpeed ?? 1f;
        GCS.editorQuickPitchedPlaying=ctrlSpeed.HasValue;
        selectedFloorCached=Selected;
        Selected=0;
        RemakePath(false);
        GCS.checkpointNum=selectedFloorCached;
        playMode=true;
    }
    public void RemakePath(bool applyEventsToFloors=true) {
        Patch_TimelineEditorSpeed.Prefix(this, applyEventsToFloors);
        PathSpeed=playbackSpeed;
        PathQuickPitched=GCS.editorQuickPitchedPlaying;
    }
}
public enum RuntimePlatform { WindowsPlayer, WindowsEditor }
public static class Application { public static RuntimePlatform platform=RuntimePlatform.WindowsPlayer; }
public static class Mathf { public static int Clamp(int n,int lo,int hi)=>Math.Max(lo,Math.Min(hi,n)); }
namespace UnityEngine.SceneManagement { public struct Scene { public string name; } public static class SceneManager { public static string Name="scnGame"; public static Scene GetActiveScene()=>new Scene{name=Name}; } }
namespace VideoRender { public static class VideoRender { public static bool ReplayInputInUse; } }
public static class GCS { public static int checkpointNum; public static bool speedTrialMode,practiceMode,editorQuickPitchedPlaying; public static float currentSpeedTrial=1f,nextSpeedRun=1f; }
public static class SpectreState { public static bool PlayMode=true, is_playing; public static ReplayData data=new ReplayData(); }
public static class OpenReplayLevel { public static void ApplyGameStart(scnGame game, ref int seqID) { } }
public static class Settings { public static bool ReplayOn=true; }
public static class MainThread { public static void Defer(Action action) { action(); } }
public class scnGame {
    public string levelPath="Utopia Garden/main.adofai";
    public int StartFloor;
    public void Play(int seqID=0) {
        Patch_TimelineGameStart.Prefix(this, ref seqID);
        StartFloor=seqID;
    }
}
public class scrController {
    public static scrController instance=new scrController();
    public int Restarts;
    public string NextLevel;
    public void Restart() {
        Restarts++;
        if (GCS.speedTrialMode) GCS.checkpointNum=0;
        if (!GCS.practiceMode) GCS.currentSpeedTrial=GCS.nextSpeedRun;
        ADOBase.customLevel=new scnGame { levelPath=NextLevel ?? ADOBase.customLevel.levelPath };
        ADOBase.customLevel.Play();
    }
}
public class scrConductor {
    public double Requested=-1, HitSoundClock=-1;
    public int Callbacks;
    public Action Schedule() {
        Action original=()=>Callbacks++;
        object[] args={this,original};
        typeof(Patch_TimelineMusicSchedule).GetMethod("Prefix",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,args);
        return (Action)args[1];
    }
    public void ScrubMusicToTime(double time) {
        Requested=time;
        foreach(var p in ADOBase.playerManager) p.lastHit=time;
    }
    public void PlayHitTimes() { HitSoundClock=Requested; }
}
public static partial class ReplayPlayer {
    static ReplayData data => SpectreState.data;
    public static int Floor, KeyEventIndex, Rebuilds;
    static bool _pendingFirstKeyLog;
    public static void FastForward(int floor) { Floor=floor; }
    static void RebuildHeldInputs() { Rebuilds++; }
}
public static class Debug { public static void LogWarning(string s) {} public static void LogError(string s) {} }
public enum PatchType { Prefix }
public class SpectrePatchAttribute : Attribute { public SpectrePatchAttribute(Type t,string s,PatchType p) {} }
public static class Probe {
    public static bool[] Run() {
        var replay = SpectreState.data;
        Load(replay, null);
        var conductor=new scrConductor();
        SpectreState.is_playing=false;
        Seek(0.75);
        var first=conductor.Schedule();
        RefreshCurrentLevel();
        SpectreState.is_playing=true;
        first();
        bool a=conductor.Requested==0.75 && ReplayPlayer.KeyEventIndex==1 && GCS.checkpointNum==0;
        Seek(0.25);
        var superseded=conductor.Schedule();
        Seek(0.875);
        Tick(0);
        superseded();
        bool latest=conductor.Requested==0.75;
        conductor.Schedule()();
        bool b=latest && conductor.Callbacks==3 && conductor.Requested==0.875 && State.Cursor==0.875;
        Seek(0.5);
        var stale=conductor.Schedule();
        SpectreState.data=new ReplayData();
        stale();
        bool c=conductor.Requested==0.875;
        bool phase=true;
        foreach(var p in ADOBase.playerManager)
            phase &= p.lastHit==0.4 && p.planetarySystem.Calls==2 && p.planetarySystem.Anchor==0.4;
        SpectreState.data = replay;
        replay.SceneName="scnGame"; replay.SpeedTrailMode=true; replay.SpeedTrail=(double)1.4f;
        GCS.practiceMode=false;
        int restarts = scrController.instance.Restarts;
        bool speedSeek = Seek(0.65);
        bool speed=speedSeek && scrController.instance.Restarts==restarts+1 && GCS.speedTrialMode
            && !GCS.practiceMode && (double)GCS.currentSpeedTrial==replay.SpeedTrail
            && (double)GCS.nextSpeedRun==replay.SpeedTrail;
        replay.SpeedTrailMode=false; replay.SpeedTrail=1.8;
        restarts = scrController.instance.Restarts;
        bool normalSeek = Seek(0.45);
        bool normalSpeed=normalSeek && scrController.instance.Restarts==restarts+1
            && !GCS.speedTrialMode && GCS.currentSpeedTrial==1f && GCS.nextSpeedRun==1f;
        const double target=34.89;
        replay.SpeedTrailMode=true; replay.SpeedTrail=(double)1.2f;
        GCS.practiceMode=true;
        Seek(target);
        bool practice=GCS.practiceMode && !GCS.speedTrialMode && GCS.currentSpeedTrial==1.2f
            && GCS.checkpointNum==304 && ADOBase.customLevel.StartFloor==304;
        conductor.Schedule()();
        GCS.practiceMode=false;
        Seek(target);
        conductor.Requested=-1;
        conductor.Schedule()();
        bool trial=GCS.speedTrialMode && GCS.checkpointNum==304 && ADOBase.customLevel.StartFloor==304
            && conductor.Requested==target && ReplayPlayer.Floor==304;
        scrController.instance.NextLevel="Other/main.adofai";
        Seek(target);
        conductor.Requested=-1;
        conductor.Schedule()();
        Tick(0.2);
        bool other=GCS.checkpointNum==0 && ADOBase.customLevel.StartFloor==0
            && conductor.Requested==-1 && State.Cursor==0.2;
        replay.SceneName="scnEditor"; replay.QuickPitched=true; replay.PlaybackSpeed=(double)1.2f;
        UnityEngine.SceneManagement.SceneManager.Name="scnEditor";
        var editor=ADOBase.editor=new scnEditor();
        bool editorSpeed=Seek(0.55) && editor.PathQuickPitched && editor.PathSpeed==1.2f;
        conductor.Schedule()();

        // The replay ended in Won, but the editor is still in its playtest.
        SpectreState.is_playing=false;
        int plays=editor.Plays;
        Seek(target);
        bool won=editor.Plays==plays+1 && editor.PathQuickPitched && editor.PathSpeed==1.2f
            && GCS.checkpointNum==304 && editor.selectedFloorCached==304;
        SpectreState.is_playing=true;
        conductor.Schedule()();
        won &= conductor.Requested==target && ReplayPlayer.Floor==304 && ReplayPlayer.KeyEventIndex==1
            && ADOBase.playerManager.TrueForAll(p=>p.planetarySystem.Floor==304 && p.lastHit==34.759);

        SpectreState.is_playing=false;
        editor.playMode=false;
        editor.playbackSpeed=1f;
        GCS.editorQuickPitchedPlaying=false;
        plays=editor.Plays;
        int rebuilds=ReplayPlayer.Rebuilds;
        Load(replay, null);
        Seek(target);
        editor.RemakePath();
        bool stopped=editor.Selected==304 && editor.Plays==plays && ReplayPlayer.Rebuilds==rebuilds
            && editor.PathSpeed==1f && !editor.PathQuickPitched;
        editor.Play();
        var scheduled=conductor.Schedule();
        RefreshCurrentLevel();
        SpectreState.is_playing=true;
        conductor.Requested=-1;
        conductor.HitSoundClock=-1;
        scheduled();
        bool audio=conductor.HitSoundClock==target;
        stopped &= GCS.checkpointNum==304 && editor.PathSpeed==1.2f && editor.PathQuickPitched
            && conductor.Requested==target && ReplayPlayer.Floor==304;

        SpectreState.is_playing=false;
        conductor.Requested=-1;
        Seek(target);
        conductor.Schedule()();
        Tick(0);
        bool rejected=State.Cursor==0;
        GCS.checkpointNum=0;
        conductor.Schedule()();
        SpectreState.is_playing=true;
        ReplayPlayer.FastForward(0);
        conductor.Schedule()();
        rejected &= conductor.Requested==-1 && ReplayPlayer.Floor==0;

        Seek(target);
        var mismatch=conductor.Schedule();
        GCS.checkpointNum=0;
        ReplayPlayer.FastForward(0);
        conductor.Requested=-1;
        int calls=ADOBase.playerManager[0].planetarySystem.Calls;
        mismatch();
        Tick(0.1);
        bool checkpoint=conductor.Requested==-1 && ReplayPlayer.Floor==0 && State.Cursor==0.1
            && ADOBase.playerManager[0].planetarySystem.Calls==calls;

        Seek(target);
        var delayed=conductor.Schedule();
        var next=conductor.Schedule();
        conductor.Requested=-1;
        delayed();
        next();
        bool retry=conductor.Requested==-1;
        bool history=editor.HistoryWrites==0 && editor.changingState==0;

        // A completed seek releases its callback. Play again from the selected floor, then zero.
        replay.LevelPath="Utopia Garden/main.adofai";
        editor.customLevel.levelPath="Utopia Garden/MAIN.adofai";
        Seek(target);
        conductor.Schedule()();
        bool replaySpeed=conductor.Requested==target;
        foreach (int start in new[] {304,0}) {
            SpectreState.is_playing=false;
            editor.playMode=false;
            CancelPendingSeek();
            editor.Selected=start;
            editor.Play();
            conductor.Requested=-1;
            SpectreState.is_playing=true;
            conductor.Schedule()();
            replaySpeed &= editor.PathQuickPitched && editor.PathSpeed==1.2f
                && GCS.checkpointNum==start && conductor.Requested==-1;
        }

        bool NativeSpeed() {
            editor.Play();
            return !editor.PathQuickPitched && editor.PathSpeed==1f;
        }
        SpectreState.is_playing=false;
        editor.customLevel.levelPath="Other/main.adofai";
        bool isolated=NativeSpeed();
        editor.customLevel.levelPath=replay.LevelPath;
        Settings.ReplayOn=false;
        isolated &= NativeSpeed();
        Settings.ReplayOn=true;
        SpectreState.PlayMode=false;
        isolated &= NativeSpeed();
        SpectreState.PlayMode=true;
        VideoRender.VideoRender.ReplayInputInUse=true;
        isolated &= NativeSpeed();
        VideoRender.VideoRender.ReplayInputInUse=false;
        SpectreState.data=new ReplayData();
        isolated &= NativeSpeed();
        SpectreState.data=replay;
        editor.Play(1.5f);
        isolated &= editor.PathQuickPitched && editor.PathSpeed==1.5f;
        Clear();
        isolated &= NativeSpeed();
        return new[]{a,b,c,phase,speed,normalSpeed,editorSpeed,won,stopped,rejected,checkpoint,retry,
            practice,trial,history,audio,other,replaySpeed,isolated};
    }
}
""";
}
