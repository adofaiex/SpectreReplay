using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// 真源码分支 + 纯容器：不启动游戏、不碰 user32/麦克风。Run 返回实际失败数。
internal static class ShippingReplayCheck
{
    private static string root;
    private static int failures;
    internal static int RunInput()
    {
        root = Driver.ProjectDir;
        failures = 0;
        Test("F11", InputFixture());
        return failures;
    }
    internal static int Run() => Run(Driver.ProjectDir);
    internal static int Run(string projectDir)
    {
        root = projectDir;
        failures = 0;
        Test("F10/F13", ControlFixture());
        Test("F11", InputFixture());
        Test("F14g", IsolationFixture());
        Test("F15", JudgmentFixture());
        Test("F27", SampleFixture());
        Test("F30", ReplayLoadFixture());
        SaveFixture();
        Test("F21 pure crypto", CryptoFixture, Read("Features/Replay/Codec/ReplayCrypto.cs"), Read("Features/Replay/Codec/BoundedFile.cs"),
            Read("Features/Replay/Runtime/ReplaySaveOperation.cs"));
        return failures;
    }

    private static string Read(string path)
    {
        string file = Path.Combine(root, path);
        if (!File.Exists(file)) file = Path.Combine(Directory.GetCurrentDirectory(), "SpectreReplay", path);
        return File.ReadAllText(file, Encoding.UTF8);
    }
    private static ClassDeclarationSyntax Type(string path, string name)
        => CSharpSyntaxTree.ParseText(Read(path)).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>().Single(t => t.Identifier.ValueText == name);
    private static string Method(ClassDeclarationSyntax type, string name)
        => type.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == name).ToString();
    private static void Test(string name, string code, params string[] extra)
    {
        try
        {
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Where(p => !string.Equals(p, typeof(Driver).Assembly.Location, StringComparison.OrdinalIgnoreCase))
                .Select(p => MetadataReference.CreateFromFile(p));
            var trees = new[] { code }.Concat(extra).Select(s => CSharpSyntaxTree.ParseText(s));
            var c = CSharpCompilation.Create("ShippingReplay_" + Guid.NewGuid().ToString("N"), trees, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var bytes = new MemoryStream();
            var result = c.Emit(bytes);
            if (!result.Success) throw new InvalidOperationException(string.Join("; ", result.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error).Take(12)));
            var fixture = Assembly.Load(bytes.ToArray()).GetType("Fixture");
            var lines = (string[])fixture.GetMethod("Run").Invoke(null, null);
            foreach (string line in lines)
            {
                Console.WriteLine("  " + line);
                if (line.StartsWith("✗", StringComparison.Ordinal)) failures++;
            }
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine("  ✗ " + name + " 真实源码夹具未执行: " + (ex.InnerException ?? ex));
        }
    }
    private const string Checks = """
static readonly System.Collections.Generic.List<string> Lines = new();
static void Check(bool ok, string text) => Lines.Add((ok ? "✓ " : "✗ ") + text);
""";

    private const string CryptoFixture = """
using System;using System.Threading;using SpectreReplay.Features.Replay;
public static class Fixture {
 public static int Logs,Writes;
 public static string[] Run() {
  bool threw=false;var thread=new Thread(()=>{try{ReplayCrypto.EncryptCore(null);}catch(ArgumentNullException){threw=true;}});
  thread.Start();thread.Join();
  bool pure=threw&&Logs==0;Logs=0;
  var op=new ReplaySaveOperation(new ReplayData{FileName="invalid"},"unused","safe",false,false,false,null);
  op.Start();var until=DateTime.UtcNow.AddSeconds(5);while(!op.IsCompleted&&DateTime.UtcNow<until)Thread.Sleep(1);
  bool failed=op.IsCompleted&&!op.Success&&op.Error!=null&&Logs==0&&Writes==0;
  return new[]{(pure?"✓ ":"✗ ")+"F21C1 纯加密核心拒空并上抛，后台不调用Unity日志",
   (failed?"✓ ":"✗ ")+"F21C2 真实后台保存遇到空编码载荷时失败且不写盘、不调用Unity日志"};
 }
}
namespace SpectreReplay { static class AtomicFile {
    public static void WriteAllBytes(string p,byte[] b){Fixture.Writes++;}
    public static bool WriteNewAllBytes(string p,byte[] b){Fixture.Writes++;return true;}
    public static bool WriteNewAllBytes(string p,byte[] b,out System.IO.FileStream published){published=null;return WriteNewAllBytes(p,b);}
    public static bool MatchesStream(System.IO.Stream stream, byte[] expected) => throw new InvalidOperationException("Unexpected WAV verification");
    public static bool DiscardIfUnchanged(string p,byte[] b){Fixture.Writes++;return true;}
} }
namespace SpectreReplay.Features.Replay {
 class ReplayData { public string FileName,KeybdSoundFileName,KeybdSoundHash,KeybdSoundSourcePath; public double? KeybdSoundStartTick; public bool KeybdSoundRequested; public byte[] KeybdSoundMemory;public Stop KeybdSoundStop;public Blob KeybdAudio; }
 class Stop { public bool SaveQueued, SaveCompleted; public string AudioPath, Hash; public bool DiscardOwnedFile(string path) => throw new InvalidOperationException(); }
 struct Blob {public byte[] Payload;public bool HasData=>Payload!=null;}
 class Replay {public DateTimeOffset EndTime;}static class ReplayDecoder{public static Replay FromReplayData(ReplayData d)=>new();}
 static class ReplayEncoder {public static byte[] Encode(Replay r)=>null;}
 static class ReplayConstants {public const string ExtensionNoEncrypt=".psprp",Extension=".sprp";}
 static class KeybdAudioCodec {
    public const int QualityExtreme=0,QualityBalanced=1;
    public static Blob Encode(byte[] b,int q,out string error,int payloadBudget){error=null;return default;}
    public static bool TryDecodeToSamples(Blob blob,out float[] samples,out int rate,out string error)=>throw new InvalidOperationException();
 }
}
namespace UnityEngine { static class Debug {public static void Log(object o){Interlocked.Increment(ref Fixture.Logs);} } }
""";

    private static string ControlFixture()
    {
        var api = Type("State/SpectreAPI.cs", "SpectreAPI");
        var player = Type("Features/Replay/Runtime/ReplayPlayer.cs", "ReplayPlayer");
        string block = api.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "BlockPlaying"
            && m.ParameterList.Parameters.Count == 2).ToString();
        string allow = api.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "AllowPlaying"
            && m.ParameterList.Parameters.Count == 1).ToString();
        return """
using System; using System.Collections.Generic;
using static SpectreState;
public static class Fixture {
__CHECKS__
public static List<string> Events = new();
static object _blockLock = new(); static Dictionary<string,string> _blockSources = new();
static long _playbackGeneration;
__BLOCK__ __ALLOW__ __BEGIN__
public static string[] Run() {
 Features.VideoRender.VideoRender.CaptureInProgress=true; TryBeginPlayback();
 BlockPlaying("fixture","stop");
 AllowPlaying("fixture"); MainThread.Pump();
 Check(Events.Count==2 && Events[0]=="cancel" && Events[1]=="stop" && !Features.VideoRender.VideoRender.Completed,
  "F10 BlockPlaying 先取消捕获再停止，不产生截断Completed");
 Events.Clear(); BlockPlaying("fixture","stop");
 bool blocked = !TryBeginPlayback(); AllowPlaying("fixture");
 bool started = TryBeginPlayback(); Features.VideoRender.VideoRender.CaptureInProgress=true;
 MainThread.Pump();
 Check(blocked && started && is_playing && Events.Count==0 && Features.VideoRender.VideoRender.CaptureInProgress,
   "AUDIT-API 排队的阻断不能停掉解除阻断后开始的新回放和捕获");
 Features.VideoRender.VideoRender.CaptureInProgress=false;
 Events.Clear(); SpectreAPI.Stopped=0; is_playing=true; data=new Data(); data.KeyEvents.Add(new Key()); KeyEventIndex=1;
 ReplayPlayer.PlayKeyboardEvent(true); ReplayPlayer.PlayKeyboardEvent(true);
 bool early=SpectreAPI.Stopped==1 && !is_playing;
 is_playing=true; KeyEventIndex=0; ReplayPlayer.PlayKeyboardEvent(true); ReplayPlayer.PlayKeyboardEvent(true);
 Check(early && SpectreAPI.Stopped==2 && !is_playing,"F13 Won耗尽前/泵后两分支恰好一次PlaybackStopped");
 return Lines.ToArray(); }
}
static class MainThread {
 static readonly Queue<Action> Pending = new();
 public static void Run(Action a)=>Pending.Enqueue(a);
 public static void Pump(){while(Pending.TryDequeue(out var a)) a();}
}
static class SpectreState {
 public static bool is_playing; public static int PlayIndex,KeyEventIndex;
 public static Data data;
 public static void TriggerMessage(string s) { }
 public static class PlayActions { __STOP_PLAYING__ }
}
static class SpectreAPI { public static int Stopped; public static void RaisePlaybackStopped()=>Stopped++; }
static class ReplayPlayer {
 public static void Stop(bool naturalEnd=false){if(!is_playing)return;Fixture.Events.Add("stop");is_playing=false;
  if(Features.VideoRender.VideoRender.CaptureInProgress)Features.VideoRender.VideoRender.Completed=true;}
 static double CurrentSongPosition(scrConductor c,out bool ready){ready=true;return 10;}
 static void PumpInput(double p,scrConductor c){KeyEventIndex=data.KeyEvents.Count;}
 __PLAY_KEYS__
}
static class LocalizationManager { public static string GetLocalizedText(string s)=>s; }
static class Debug { public static void Log(string s){} public static void LogException(Exception e){} }
class Data { public List<Key> KeyEvents=new(); } class Key { }
class scrConductor {} static class ADOBase { public static scrConductor conductor=new(); }
namespace Features.VideoRender { static class VideoRender {
 public sealed class RenderJob { public void OnPlaybackStopped(bool natural) { } }
 public static RenderJob Job;
 public static bool CaptureInProgress,Completed;
 public static void CancelRender(){Fixture.Events.Add("cancel");CaptureInProgress=false;}
} }
""".Replace("__CHECKS__", Checks).Replace("__BLOCK__", block).Replace("__ALLOW__", allow)
            .Replace("__BEGIN__", Method(api, "TryBeginPlayback"))
            .Replace("__STOP_PLAYING__", Method(Type("State/SpectreState.cs", "PlayActions"), "StopPlaying"))
            .Replace("__PLAY_KEYS__", Method(player, "PlayKeyboardEvent"));
    }

    private static string ReplayLoadFixture()
    {
        var manager = Type("Features/Replay/Runtime/ReplayManager.cs", "ReplayManager");
        var render = Type("Features/VideoRender/Pipeline/VideoRender.cs", "VideoRender");
        var job = Type("Features/VideoRender/Pipeline/VideoRenderJob.cs", "VideoRenderJob");
        return """
using System; using System.Collections.Generic; using System.Linq;
using SpectreReplay; using SpectreReplay.Features.Replay;
using SpectreReplay.Features.VideoRender; using UnityEngine;
public static class Fixture {
__CHECKS__
public static readonly List<string> Events = new();
public static bool Valid, Playing;
public static string[] Run() {
 foreach (bool memory in new[] { false, true }) {
  foreach (bool valid in new[] { true, false }) {
   foreach (string phase in new[] { "capture", "waiting", "finalizing", "retry", "idle" }) {
    Valid = valid; Playing = true; Events.Clear();
    bool needsInput = phase == "capture" || phase == "waiting" || phase == "retry";
    VideoRender.CaptureInProgress = phase == "capture";
    var job = new VideoRenderJob();
    VideoRender.Job = phase == "retry" || phase == "idle" ? null : job;
    VideoRender.CpuRetryPending = phase == "retry";
    VideoRender.CurrentPhase = phase == "finalizing" ? VideoRender.Phase.Finalizing : VideoRender.Phase.WaitingPlayback;
    bool loaded = memory
      ? ReplayManager.LoadReplayFromMemory(out _, new byte[] { 1 }, "next.sprp")
      : ReplayManager.LoadReplay(out _, "next.sprp");
    string[] expected = !valid ? new[] { "decode" }
      : new[] { "decode", "play-stop", "record-stop", "audio-clear", "audio-load", "timeline-load" };
    bool correct = loaded == valid && Events.SequenceEqual(expected)
      && job.CancelRequested == (valid && needsInput && phase != "retry")
      && VideoRender.CpuRetryPending == (phase == "retry" && !valid)
      && Playing == !valid;
    Check(correct, "F30 " + (memory ? "内存" : "本地") + "/" + phase
      + (valid ? needsInput ? "加载成功先取消占用回放的作业再停旧会话" : "加载成功不取消合成/空闲状态"
               : "解码失败保留作业与旧会话"));
   }
  }
 }
 return Lines.ToArray();
}
}
namespace SpectreReplay.Features.Replay {
 public class ReplayData { }
 static class ReplayManager {
 __LOAD_FILE__
 __LOAD_MEMORY__
 static bool ReadReplayData(out ReplayData data, string path, bool plain) {
  Fixture.Events.Add("decode"); data = new(); return Fixture.Valid;
 }
 static bool ReadReplayData(out ReplayData data, byte[] bytes, string name, bool plain) {
  Fixture.Events.Add("decode"); data = new(); return Fixture.Valid;
 }
 static void TryLoadKeybdSound(string path, ReplayData data) => Fixture.Events.Add("audio-load");
 static void TryLoadKeybdSoundFromMemory(ReplayData data, byte[] wav) => Fixture.Events.Add("audio-load");
 }
}
namespace SpectreReplay {
 static class SpectreState { public static class PlayActions {
  public static void StopPlaying() {
   // 实际 CancelRender/RequestCancel 只置标志，不会立刻清 CaptureInProgress。
   // 在停止旧会话的这一拍就检查标志，防止「先停再取消」也蒙混通过。
   if (VideoRender.ReplayInputInUse && (VideoRender.Job == null || !VideoRender.Job.CancelRequested))
    Fixture.Events.Add("premature-stop");
   Fixture.Events.Add("play-stop"); Fixture.Playing = false;
  }
  public static void StopRecording() => Fixture.Events.Add("record-stop");
 } }
 static class WavLoader { public static void ClearLoadedClip() => Fixture.Events.Add("audio-clear"); }
 static class TimelineController { public static void Load(ReplayData data, object unused) => Fixture.Events.Add("timeline-load"); }
}
namespace SpectreReplay.Features.VideoRender {
 static class VideoRenderQueue { public static void Pause() { } }
 static class RenderControlJobs { public static void CancelRetry(bool attemptActive = false) { } }
 static class VideoRender {
  public static bool CaptureInProgress, CpuRetryPending; public static VideoRenderJob Job;
  public static bool Active => Job != null;
  public enum Phase { WaitingPlayback, Finalizing }
  public static Phase CurrentPhase;
  __INPUT_IN_USE__
  public static object CpuRetrySettings;
  __CANCEL_RENDER__
 }
 sealed class VideoRenderJob {
  private volatile bool cancelRequested;
  internal bool CancelRequested => cancelRequested;
  __REQUEST_CANCEL__
 }
}
namespace UnityEngine { static class Debug { public static void Log(string text) { } } }
""".Replace("__CHECKS__", Checks)
            .Replace("__LOAD_FILE__", Method(manager, "LoadReplay"))
            .Replace("__LOAD_MEMORY__", Method(manager, "LoadReplayFromMemory"))
            .Replace("__INPUT_IN_USE__", render.Members.OfType<PropertyDeclarationSyntax>()
                .Single(p => p.Identifier.ValueText == "ReplayInputInUse").ToString())
            .Replace("__CANCEL_RENDER__", Method(render, "CancelRender"))
            .Replace("__REQUEST_CANCEL__", Method(job, "RequestCancel"));
    }

    private static string IsolationFixture()
    {
        var isolation = Type("Features/Replay/Patches/Patch_MirrorEchoSuppressor.cs", "Patch_MirrorEchoSuppressor");
        string fields = string.Join("\n", isolation.Members.OfType<FieldDeclarationSyntax>());
        string prefix = isolation.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Prefix")
            .WithAttributeLists(default).ToString();
        return """
using System;using UnityEngine;
public static class Fixture {
 public static string[] Run(){
  SpectreReplay.SpectreState.is_playing=true;
  ManagedInput.Mirror=false;
  bool physical=Patch_MirrorEchoSuppressor.Prefix(new SkyHook.SkyHookEvent{Key=81});
  ManagedInput.Mirror=true;
  bool echo=Patch_MirrorEchoSuppressor.Prefix(new SkyHook.SkyHookEvent{Key=81});
  bool pause=Patch_MirrorEchoSuppressor.Prefix(new SkyHook.SkyHookEvent{Key=27});
  SpectreReplay.SpectreState.is_playing=false;
  bool live=Patch_MirrorEchoSuppressor.Prefix(new SkyHook.SkyHookEvent{Key=81});
  return new[]{(!physical&&!echo&&pause&&live?"✓ ":"✗ ")+"F14g 实际钩子前缀在回放期隔离真人键/镜像回声，Esc与非回放输入放行"};
 }
}
static class Patch_MirrorEchoSuppressor { __FIELDS__ __PREFIX__ }
static class ManagedInput {public static bool Mirror;}
namespace SpectreReplay { static class SpectreState {public static bool is_playing,UseAsyncInput;} }
namespace SkyHook { class SkyHookManager{public bool requireFocus;public static bool IsFocused=true;} struct SkyHookEvent {public int Key;public EventType Type;} enum EventType{KeyPressed,KeyReleased} }
static class AsyncKeyRecorder{public static void OnKeyUpdated(SkyHook.SkyHookEvent e){}}
namespace UnityEngine { static class Debug {public static void Log(object x){} } }
""".Replace("__FIELDS__", fields).Replace("__PREFIX__", prefix);
    }

    private static string InputFixture()
    {
        var managed = Type("Features/Replay/Runtime/ManagedInput.cs", "ManagedInput");
        string[] fields = { "Held", "SourceHeld", "SourceVk", "HeldSourceCount", "PressedFrame", "PressCountFrame", "ReleasedFrame", "_heldCount", "_loggedFirstInjection", "_takeoverFrame", "_takeover", "InjectedEvents", "NativeFallbackTicks", "CollisionPressSource", "_nativeTickContext", "NativeHeld", "NativeHeldTick", "FailedNativeReleases", "PhysicalKeySnapshot" };
        string members = string.Join("\n", managed.Members.Where(m => m is FieldDeclarationSyntax f
            && f.Declaration.Variables.Any(v => fields.Contains(v.Identifier.ValueText))))
            + "\n" + string.Join("\n", managed.Members.OfType<StructDeclarationSyntax>().Where(s => s.Identifier.ValueText == "TickEvent"))
            + "\n" + managed.Members.OfType<PropertyDeclarationSyntax>().Single(m => m.Identifier.ValueText == "NativeTakeover")
            + "\n" + string.Join("\n", new[] { "Note", "TrackSource", "Clear", "Restore", "ClearNativeEvents", "SnapshotHeld", "IsHeldVk", "Count", "Append", "AssociateInjectedEvent", "BeginNativeTick", "EndNativeTick", "TryGetNativeTickPresses", "MatchesNativeTick", "MarkNativeKeysForCleanup", "ClearFailedNativeKeys", "ToNativeVk" }.Select(n => Method(managed,n)))
            + "\n" + Method(managed, "MarkNativeKeyForCleanup")
            + "\n" + Method(managed, "OrderInjectionTick")
            + "\n" + Method(managed, "CreateFrameStamps")
            + "\n" + Method(managed, "WasPressedThisFrame")
            + "\n" + Method(managed, "IsGameplayHeld")
            + "\n" + managed.Members.OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "Countdown")
            + "\n" + Method(managed, "BroadcastHeld")
            + "\n" + string.Join("\n", managed.Members.OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == "Matches" || m.Identifier.ValueText == "Any"));
        var injector = Type("Features/Replay/Runtime/AsyncInputInjector.cs", "AsyncInputInjector");
        var inject = injector.Members.OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "Inject" && m.ParameterList.Parameters.Count == 5);
        var tickMapping = inject.DescendantNodes().OfType<TryStatementSyntax>().First().Block.Statements
            .SkipWhile(s => !s.ToString().StartsWith("const double maxAgeSeconds", StringComparison.Ordinal))
            .TakeWhile(s => !s.ToString().StartsWith("DeliverKeyEvent(", StringComparison.Ordinal));
        var player = Type("Features/Replay/Runtime/ReplayPlayer.cs", "ReplayPlayer");
        var pump = player.Members.OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText=="PumpInput" && m.ParameterList.Parameters.Count==2);
        var viewer = Type("Features/Replay/Runtime/KeyViewerBridge.cs", "KeyViewerBridge");
        string playback = string.Join("\n", player.Members.OfType<FieldDeclarationSyntax>())
            + "\n" + Method(player, "FastForward") + "\n" + Method(player, "RebuildHeldInputs")
            + "\n" + Method(player, "FindFloorAtTime") + "\n" + Method(player, "SeekToTime") + "\n" + pump;
        string clearKeys = Type("Features/Replay/Patches/Patch_InputInjection.cs", "Patch_RDInput")
            .Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "ClearKeys_Postfix")
            .WithAttributeLists(default).ToString();
        return """
using System;using System.Collections.Generic;using System.Linq;using UnityEngine;
using static SpectreReplay.SpectreState;
using Key = KeyEvent;
public static class Fixture {
__CHECKS__
public static string[] Run(){
 // 首次查询可能早于首次播放和 Clear()，第 0 帧也允许真实按键。
 int previousFrame = Time.frameCount;
 Time.frameCount = 0;
 bool idle = !ManagedInput.WasPressedThisFrame(81) && !KeyViewerBridge.Query(KeyCode.Q)
     && ManagedInput.Count(ButtonState.WentDown) == 0 && ManagedInput.Count(ButtonState.WentUp) == 0;
 ManagedInput.Countdown.Track(81, 81, true, out _);
 ManagedInput.Countdown.Track(81, 81, false, out _);
 ManagedInput.Note(87, true, 87, out _, out _);
 Check(idle && ManagedInput.WasPressedThisFrame(81) && KeyViewerBridge.Query(KeyCode.Q)
     && ManagedInput.WasPressedThisFrame(87) && ManagedInput.Count(ButtonState.WentDown) == 1
     && ManagedInput.Count(ButtonState.WentUp) == 0,
     "RFIX13Z 首次清理前第 0 帧只报告真实按键，预备短按只驱动键显");
 Time.frameCount = previousFrame;
 ManagedInput.Clear();
 Edges.Reset();
 foreach(ushort mapped in new ushort[]{0,27,70}){
  ManagedInput.Clear(); CurrKeyState=new byte[256]; Settings.Hotkey=0;
  Feed(true,65,65,true); Settings.Hotkey=70; Feed(false,65,mapped,false);
  Check(!ManagedInput.IsHeldVk(65) && CurrKeyState[65]==0,
   "F11 remap UP→"+mapped+"释放旧托管/OS目标(镜像已关/新热键仍释放)");
 }
 ManagedInput.Clear();CurrKeyState=new byte[256];Settings.Hotkey=0;
 Feed(true,65,65,true);Settings.Hotkey=65;Feed(false,65,65,true);
 Check(!ManagedInput.IsHeldVk(65)&&CurrKeyState[65]==0,"F11 已镜像目标中途成为热键仍补发OS松键");
 ManagedInput.Clear();CurrKeyState=new byte[256];Settings.Hotkey=0;
 Feed(true,65,67,true);Feed(true,66,67,true);Feed(false,65,0,false);
 bool held=ManagedInput.IsHeldVk(67);Feed(false,66,27,false);
 Check(held&&!ManagedInput.IsHeldVk(67)&&CurrKeyState[67]==0,"F11 多来源聚合最后一个UP才释放旧目标");
 ManagedInput.Clear();CurrKeyState=new byte[256];Settings.Hotkey=0;is_playing=true;
 AsyncInputInjector.Reset();Settings.key_code_convert[65]=67;Settings.key_code_convert[66]=67;
 data.KeyEvents=new(){new Key{KeyCode=65,IsPressed=true,SongPosition=1},new Key{KeyCode=66,IsPressed=true,SongPosition=1.01}};
 KeyEventIndex=0;Pump();
 var groups=AsyncInputInjector.Groups.OrderBy(g=>g.Key).ToArray();
 var counts=new List<int>();var takeover=new List<bool>();int groupIndex=0;
 foreach(var group in groups){if(groupIndex++==1){Time.frameCount++;ManagedInput.Note(71,true,71,out _,out _);}ManagedInput.BeginNativeTick(group.Key);takeover.Add(ManagedInput.NativeTakeover);counts.Add(ManagedInput.NativeTakeover?group.Value.Count:ManagedInput.Count(ButtonState.WentDown));ManagedInput.EndNativeTick();}
 Check(groups.Length==2&&takeover.SequenceEqual(new[]{true,false})&&counts.SequenceEqual(new[]{1,1}),
  "F12 不同tick的多来源同VK按下，每组各计一次且不整帧重复");
 ManagedInput.Clear(); AsyncInputInjector.Reset();
 Settings.key_code_convert[66] = 68;
 data.KeyEvents = new() {
     new Key { KeyCode = 65, IsPressed = true, SongPosition = 1 },
     new Key { KeyCode = 66, IsPressed = true, SongPosition = 1, RecordedSongPosition = 0.98 }
 };
 KeyEventIndex = 0;
 Pump();
 var ticks = AsyncInputInjector.Groups.Keys.OrderBy(t => t).ToArray();
 Check(KeyEventIndex == 2 && ticks.Length == 2 && ticks[1] - ticks[0] == 200000
     && AsyncInputInjector.Groups[ticks[0]].Contains(68) && AsyncInputInjector.Groups[ticks[1]].Contains(67),
  "RFIX11I 同时到期的不同目标键仍按原始时间注入两个不同的 tick");
 ManagedInput.Clear(); AsyncInputInjector.Reset();
 Settings.key_code_convert[66] = 67;
 data.KeyEvents.Add(new Key { KeyCode = 65, IsPressed = false, SongPosition = 1, RecordedSongPosition = 0.97 });
 data.KeyEvents.Add(new Key { KeyCode = 66, IsPressed = false, SongPosition = 1, RecordedSongPosition = 0.96 });
 KeyEventIndex = 0;
 Pump();
 // 游戏先按 tick 排序再应用原生按键掩码。同一目标的两个来源必须按次序按下，最后才松开。
 var queue = AsyncInputInjector.Queue.OrderBy(e => e.Tick).ToArray();
 var mask = new HashSet<ushort>();
 int presses = 0;
 foreach (var edge in queue) {
     ManagedInput.BeginNativeTick(edge.Tick);
     bool down = edge.Pressed && mask.Add(edge.Vk);
     if (!edge.Pressed) mask.Remove(edge.Vk);
     presses += ManagedInput.NativeTakeover ? (down ? 1 : 0) : ManagedInput.Count(ButtonState.WentDown);
     ManagedInput.EndNativeTick();
 }
 Check(queue.Length == 3 && queue[1].Tick == queue[0].Tick + 1 && queue[2].Tick == queue[1].Tick + 1
     && presses == 2 && mask.Count == 0 && !ManagedInput.IsHeldVk(67),
     "RFIX11T 时间回退且多来源映射同键时保留两次按下，原生队列排序后无残留按键");
 ManagedInput.Clear(); AsyncInputInjector.Reset();
 data.KeyEvents = new() {
     new Key { KeyCode = 65, IsPressed = true, SongPosition = 1, RecordedSongPosition = 1 - 39.70632 },
     new Key { KeyCode = 65, IsPressed = false, SongPosition = 1.25 }
 };
 KeyEventIndex = 0;
 Pump();
 var afterReset = AsyncInputInjector.Queue;
 bool recovered = AsyncInputInjector.Healthy && afterReset.Count == 2 && afterReset[0].Pressed
     && !afterReset[1].Pressed && afterReset[1].Tick - afterReset[0].Tick == TimeSpan.TicksPerSecond / 4;
 bool stale = AsyncInputInjector.Inject(68, true, -10, out _, null);
 Check(recovered && !stale && !AsyncInputInjector.Healthy && afterReset.Count == 2,
     "RFIX11A 大幅回退用到期时间继续异步注入，过期的调度时间仍被拦截");
 ManagedInput.Clear();AsyncInputInjector.Reset();Settings.key_code_convert[65]=67;Settings.key_code_convert[66]=67;data.KeyEvents=new(){new Key{KeyCode=65,IsPressed=true,SongPosition=1},new Key{KeyCode=66,IsPressed=true,SongPosition=1}};
 KeyEventIndex=0;Pump();groups=AsyncInputInjector.Groups.OrderBy(g=>g.Key).ToArray();
 // 帧戳错开：把 PressedFrame 推到旧帧，退回帧级计数的实现在此场景只会得 0，
 // tick 路径不受影响——F13 因此能被 MUT-SFIX22/23 击红（铁律②）。
 Time.frameCount++;
 ManagedInput.BeginNativeTick(groups[0].Key);int sameTickCount=ManagedInput.Count(ButtonState.WentDown);
 var holdKeys=new List<AnyKeyCode>();int appended=ManagedInput.Append(holdKeys,ButtonState.WentDown);
 ManagedInput.EndNativeTick();
 Check(groups.Length==1&&groups[0].Value.Count==1&&sameTickCount==2&&appended==2&&holdKeys.Count==2,
  "F13 同一tick的多来源同VK按下按来源保留双计数(Append/TryGetNativeTickPresses同路径)");
 ManagedInput.Clear();AsyncInputInjector.Reset();Settings.key_code_convert[65]=81;Settings.key_code_convert[66]=81;Settings.key_code_convert[67]=87;
 data.KeyEvents=new(){new Key{KeyCode=65,IsPressed=true,SongPosition=1},new Key{KeyCode=66,IsPressed=true,SongPosition=1.01},new Key{KeyCode=67,IsPressed=true,SongPosition=1.02}};
 KeyEventIndex=0;Pump();groups=AsyncInputInjector.Groups.OrderBy(g=>g.Key).ToArray();
 ManagedInput.BeginNativeTick(groups[0].Key);ManagedInput.EndNativeTick();
 ManagedInput.BeginNativeTick(groups[1].Key);
 bool currentAction=ManagedInput.Matches(InputAction.Action1,ButtonState.WentDown);
 bool futureActionDown=ManagedInput.Matches(InputAction.Action2,ButtonState.WentDown);
 bool futureActionHeld=ManagedInput.Matches(InputAction.Action2,ButtonState.IsDown);
 ManagedInput.EndNativeTick();
 Check(groups.Length==3&&currentAction&&!futureActionDown&&!futureActionHeld,
  "F14 碰撞回退tick只看本tick动作键，不提前看到同帧后续tick");
 ManagedInput.Clear();AsyncInputInjector.Reset();Settings.key_code_convert[65]=81;Settings.key_code_convert[66]=81;Settings.key_code_convert[67]=87;
 data.KeyEvents=new(){new Key{KeyCode=65,IsPressed=true,SongPosition=1},new Key{KeyCode=67,IsPressed=true,SongPosition=1.1},new Key{KeyCode=66,IsPressed=true,SongPosition=1.2},new Key{KeyCode=67,IsPressed=false,SongPosition=1.3}};
 KeyEventIndex=0;Pump();groups=AsyncInputInjector.Groups.OrderBy(g=>g.Key).ToArray();
 ManagedInput.BeginNativeTick(groups[0].Key);ManagedInput.EndNativeTick();
 ManagedInput.BeginNativeTick(groups[1].Key);ManagedInput.EndNativeTick();
 ManagedInput.BeginNativeTick(groups[2].Key);
 bool priorActionHeld=ManagedInput.Matches(InputAction.Action2,ButtonState.IsDown);
 bool futureActionUp=ManagedInput.Matches(InputAction.Action2,ButtonState.WentUp);
 ManagedInput.EndNativeTick();
 Check(groups.Length==4&&priorActionHeld&&!futureActionUp,
  "F14 后续tick的抬起不提前应用，保留当前tick动作键持态");
 ManagedInput.Clear();AsyncInputInjector.Reset();CurrKeyState=new byte[256];
 data.KeyEvents=new(){new Key{KeyCode=65,IsPressed=true,SongPosition=1},new Key{KeyCode=66,IsPressed=true,SongPosition=1.01},new Key{KeyCode=65,IsPressed=false,SongPosition=1.02},new Key{KeyCode=66,IsPressed=false,SongPosition=1.03}};
 KeyEventIndex=0;Pump();groups=AsyncInputInjector.Groups.OrderBy(g=>g.Key).ToArray();
 ManagedInput.BeginNativeTick(groups[1].Key);
 Check(ManagedInput.Count(ButtonState.IsDown)==1,"F14b 帧末已全部松开，早期碰撞tick的Count仍保留按住键");
 var earlierHeld=new List<AnyKeyCode>();
 Check(ManagedInput.Append(earlierHeld,ButtonState.IsDown)==1&&earlierHeld.Single().Value.Vk==81,
  "F14b 帧末已全部松开，早期碰撞tick的Append仍保留真实按住键");
 ManagedInput.EndNativeTick();
 foreach(bool failedDown in new[]{true,false}){
  ManagedInput.Clear();AsyncInputInjector.Reset();CurrKeyState=new byte[256];
  AsyncInputInjector.FailVk=87;AsyncInputInjector.FailAt=1.03;
  data.KeyEvents=new();
  if(!failedDown)data.KeyEvents.Add(new Key{KeyCode=67,IsPressed=true,SongPosition=1});
  data.KeyEvents.AddRange(new[]{new Key{KeyCode=65,IsPressed=true,SongPosition=1.01},new Key{KeyCode=66,IsPressed=true,SongPosition=1.02},new Key{KeyCode=67,IsPressed=failedDown,SongPosition=1.03}});
  KeyEventIndex=0;Pump();groups=AsyncInputInjector.Groups.OrderBy(g=>g.Key).ToArray();
  for(int i=0;i<groups.Length-1;i++){ManagedInput.BeginNativeTick(groups[i].Key);ManagedInput.EndNativeTick();}
  ManagedInput.BeginNativeTick(groups.Last().Key);
  Check(ManagedInput.Matches(InputAction.Action2,ButtonState.IsDown)==!failedDown,
   "F14c 后续"+(failedDown?"DOWN":"UP")+"注入失败不污染早期碰撞tick（含已消费持键基线）");
  ManagedInput.EndNativeTick();
 }
 ManagedInput.Clear();AsyncInputInjector.Reset();CurrKeyState=new byte[256];
 // Accepted at the old wall time; the native queue has not consumed or cleared it.
 long delayedTick=DateTime.Now.Ticks-30000000L;
 ManagedInput.Note(81,true,65,out _,out _);
 ManagedInput.AssociateInjectedEvent(65,81,true,false,true,delayedTick);
 ManagedInput.Note(81,true,66,out _,out _);
 ManagedInput.AssociateInjectedEvent(66,81,true,true,true,delayedTick);
 ManagedInput.BeginNativeTick(delayedTick);
 Check(!ManagedInput.NativeTakeover&&ManagedInput.Count(ButtonState.WentDown)==2,
  "F14d 排队超过两秒的未消费碰撞仍保留双来源计数");
 ManagedInput.EndNativeTick();
 ManagedInput.BeginNativeTick(delayedTick);
 Check(ManagedInput.NativeTakeover,"F14e 已消费碰撞移除回退标记，不残留到后续查询");
 ManagedInput.EndNativeTick();
 ManagedInput.Clear();AsyncInputInjector.Reset();CurrKeyState=new byte[256];
 data.KeyEvents=new(){new Key{KeyCode=67,IsPressed=true,SongPosition=1},new Key{KeyCode=65,IsPressed=true,SongPosition=1.1},new Key{KeyCode=66,IsPressed=true,SongPosition=1.2}};
 KeyEventIndex=0;Pump();groups=AsyncInputInjector.Groups.OrderBy(g=>g.Key).ToArray();
 ManagedInput.BeginNativeTick(groups[0].Key);ManagedInput.EndNativeTick();
 // The game clears its queue/masks here, then our actual postfix clears only native metadata.
 AsyncInputInjector.Reset();Patch_RDInput.ClearKeys_Postfix();
 ManagedInput.BeginNativeTick(groups[2].Key);
 bool clearedMarker=ManagedInput.NativeTakeover;
 ManagedInput.EndNativeTick();
 Settings.key_code_convert[68]=81;
 data.KeyEvents=new(){new Key{KeyCode=68,IsPressed=true,SongPosition=1.3}};
 KeyEventIndex=0;Pump();long resetTick=AsyncInputInjector.Groups.Keys.Single();
 ManagedInput.BeginNativeTick(resetTick);
 Check(clearedMarker&&ManagedInput.IsHeldVk(87)&&!ManagedInput.Matches(InputAction.Action2,ButtonState.IsDown),
  "F14e 原生ClearKeys后丢弃队列标记和消费基线，保留托管回放持键");
 ManagedInput.EndNativeTick();
 ManagedInput.Clear();AsyncInputInjector.Reset();
 ManagedInput.Restore(87,true,67);
 data.KeyEvents=new(){new Key{KeyCode=65,IsPressed=true,SongPosition=1},new Key{KeyCode=66,IsPressed=true,SongPosition=1.01}};
 KeyEventIndex=0;Pump();groups=AsyncInputInjector.Groups.OrderBy(g=>g.Key).ToArray();
 ManagedInput.BeginNativeTick(groups[1].Key);
 Check(ManagedInput.Matches(InputAction.Action2,ButtonState.IsDown)&&!ManagedInput.Matches(InputAction.Action2,ButtonState.WentDown),
  "F14f 跳转恢复的按住键播种tick基线，但不伪造按下沿");
 ManagedInput.EndNativeTick();
 ManagedInput.Clear();AsyncInputInjector.Reset();AsyncInputManager.keyMask.Clear();
 ManagedInput.Note(81,true,65,out _,out _);long heldTick=DateTime.Now.Ticks;
 ManagedInput.AssociateInjectedEvent(65,81,true,false,true,heldTick);
 ManagedInput.BeginNativeTick(heldTick);ManagedInput.EndNativeTick();
 AsyncInputManager.keyMask.Add(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown));
 ManagedInput.Note(81,false,65,out _,out _);ManagedInput.MarkNativeKeysForCleanup();
 ManagedInput.Clear();ManagedInput.ClearFailedNativeKeys();
 Check(!AsyncInputManager.keyMask.Contains(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown)),
  "F14h 异步抬起失败后只清理回放原生持键，避免残留到下一局");
 ManagedInput.Clear();AsyncInputInjector.Reset();AsyncInputManager.keyMask.Clear();
 ManagedInput.Note(81,true,65,out _,out _);heldTick=DateTime.Now.Ticks;
 ManagedInput.AssociateInjectedEvent(65,81,true,false,true,heldTick);
 ManagedInput.BeginNativeTick(heldTick);ManagedInput.EndNativeTick();
 AsyncInputManager.keyMask.Add(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown));
 AsyncInputInjector.PhysicalSnapshotHeld[81]=true;
 ManagedInput.Note(81,false,65,out _,out _);ManagedInput.MarkNativeKeysForCleanup();
 ManagedInput.Clear();ManagedInput.ClearFailedNativeKeys();
 Check(AsyncInputManager.keyMask.Contains(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown)),
  "F14i 同VK实体键仍按住时不清除共享原生掩码");
 ManagedInput.Clear();AsyncInputInjector.Reset();AsyncInputManager.keyMask.Clear();
 ManagedInput.Note(81,true,65,out _,out _);heldTick=DateTime.Now.Ticks;
 ManagedInput.AssociateInjectedEvent(65,81,true,false,true,heldTick);
 ManagedInput.BeginNativeTick(heldTick);ManagedInput.EndNativeTick();
 ManagedInput.Note(81,false,65,out _,out _);ManagedInput.MarkNativeKeysForCleanup();
 ManagedInput.Clear();
 AsyncInputManager.keyMask.Add(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown));
 ManagedInput.ClearFailedNativeKeys();
 Check(!AsyncInputManager.keyMask.Contains(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown)),
  "F14j seek/停止清状态时保留延迟输入清理，下一次消费后移除残留");
 ManagedInput.Clear();AsyncInputInjector.Reset();AsyncInputManager.keyMask.Clear();AsyncInputManager.keyUpMask.Clear();
 ManagedInput.Note(81,true,65,out _,out _);heldTick=DateTime.Now.Ticks;
 ManagedInput.AssociateInjectedEvent(65,81,true,false,true,heldTick);
 ManagedInput.BeginNativeTick(heldTick);ManagedInput.EndNativeTick();
 AsyncInputManager.keyMask.Add(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown));
 AsyncInputManager.keyUpMask.Add(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown));
 AsyncInputInjector.PhysicalSnapshotHeld[81]=false;
 ManagedInput.Note(81,false,65,out _,out _);ManagedInput.MarkNativeKeysForCleanup();
 ManagedInput.ClearFailedNativeKeys();
 Check(AsyncInputManager.keyUpMask.Contains(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown)),
  "F14k 回放失败清理不会吞掉同VK实体抬起边沿");
 ManagedInput.Clear();AsyncInputInjector.Reset();AsyncInputManager.keyMask.Clear();AsyncInputInjector.PhysicalAvailable=false;
 ManagedInput.Note(81,true,65,out _,out _);heldTick=DateTime.Now.Ticks;
 ManagedInput.AssociateInjectedEvent(65,81,true,false,true,heldTick);
 ManagedInput.BeginNativeTick(heldTick);ManagedInput.EndNativeTick();
 AsyncInputManager.keyMask.Add(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown));
 ManagedInput.Note(81,false,65,out _,out _);ManagedInput.MarkNativeKeysForCleanup();
 ManagedInput.ClearFailedNativeKeys();
 bool retryRetained=ManagedInput.SnapshotHeld(true).Contains((ushort)81)
  && AsyncInputManager.keyMask.Contains(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown));
 AsyncInputInjector.PhysicalAvailable=true;
 AsyncInputInjector.PhysicalSnapshotHeld[81]=true;
 ManagedInput.ClearFailedNativeKeys();
 bool stillHeld=AsyncInputManager.keyMask.Contains(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown));
 AsyncInputInjector.PhysicalSnapshotHeld[81]=false;
 ManagedInput.ClearFailedNativeKeys();
 Check(retryRetained&&stillHeld&&!AsyncInputManager.keyMask.Contains(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown)),
  "F14l 实体状态未知时保留清理标记，状态可观测后重试成功");
 ManagedInput.Clear();ManagedInput.MarkNativeKeyForCleanup(81);
 Check(!ManagedInput.IsHeldVk(81)&&!ManagedInput.SnapshotHeld().Contains((ushort)81),
  "F14p 延迟清理不应被 API 和跳转播种视为按住");
 ManagedInput.MarkNativeKeysForCleanup();
 AsyncInputManager.keyMask.Add(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown));
 ManagedInput.ClearFailedNativeKeys();
 Check(!AsyncInputManager.keyMask.Contains(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown)),
  "F14q 再次停止仍能释放监听器异常时单独登记的按键");
 ManagedInput.Clear();AsyncInputInjector.Reset();AsyncInputManager.keyMask.Clear();AsyncInputInjector.PhysicalSnapshotHeld[81]=false;
 AsyncInputInjector.PhysicalSnapshotHeld[81]=true;
 ManagedInput.Note(81,true,65,out _,out _);heldTick=DateTime.Now.Ticks;
 ManagedInput.AssociateInjectedEvent(65,81,true,false,true,heldTick);
 ManagedInput.BeginNativeTick(heldTick);ManagedInput.EndNativeTick();
 AsyncInputManager.keyMask.Add(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown));
 ManagedInput.Note(81,false,65,out _,out _);ManagedInput.MarkNativeKeysForCleanup();
 ManagedInput.ClearFailedNativeKeys();
 bool missedListenerDownPreserved=AsyncInputManager.keyMask.Contains(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown));
 AsyncInputInjector.PhysicalSnapshotHeld[81]=false;
 ManagedInput.ClearFailedNativeKeys();
 Check(missedListenerDownPreserved&&!AsyncInputManager.keyMask.Contains(new AsyncKeyCode(81,SkyHook.KeyLabel.Unknown)),
  "F14n 监听器漏掉在途实体按下时用当前键盘快照保护按住状态");
 CheckCountdown();
 return Lines.ToArray();}

// 预备段 79 次按下、75 次松开。四个跨首拍的键只贡献显示边沿。
static void CheckCountdown() {
    data = new Data();
    for (ushort vk = 0; vk < 256; vk++) Settings.key_code_convert[vk] = vk;
    Settings.Hotkey = 120;
    for (int i = 0; i < 75; i++) {
        data.KeyEvents.Add(new Key { KeyCode = 51, IsPressed = true, SongPosition = -1.75 + i * 0.02 });
        data.KeyEvents.Add(new Key { KeyCode = 51, IsPressed = false, SongPosition = -1.74 + i * 0.02 });
    }
    for (ushort vk = 51; vk <= 54; vk++)
        data.KeyEvents.Add(new Key { KeyCode = vk, IsPressed = true, SongPosition = -0.1 });
    for (ushort vk = 51; vk <= 54; vk++)
        data.KeyEvents.Add(new Key { KeyCode = vk, IsPressed = false, SongPosition = 0.0004207 + (vk - 51) * 0.01 });
    data.KeyEvents.Add(new Key { KeyCode = 80, IsPressed = true, SongPosition = 0.04 });
    foreach (bool asyncInput in new[] { false, true }) {
        AsyncInputInjector.Reset();
        FastForward(0, runStartAlignment: true);
        Edges.Reset();
        Pump(asyncInput, true, -2);
        bool onTime = ManagedInput.SnapshotHeld().Count == 0 && Edges.Live.Count == 0;
        foreach (var frame in data.KeyEvents.Take(154).GroupBy(e => e.SongPosition)) {
            Time.frameCount++;
            Pump(asyncInput, true, frame.Key);
            Pump(asyncInput, true, frame.Key);
            foreach (var ev in frame)
                onTime &= ManagedInput.IsHeldVk(ev.KeyCode) == ev.IsPressed
                    && ManagedInput.WasPressedThisFrame(ev.KeyCode) == ev.IsPressed;
            onTime &= ManagedInput.Count(ButtonState.WentDown) == 0 && ManagedInput.Count(ButtonState.IsDown) == 0
                && ManagedInput.Count(ButtonState.WentUp) == 0 && AsyncInputInjector.Queue.Count == 0
                && KeyboardSimulation.Sent == 0;
        }
        var expected = data.KeyEvents.Take(154).Select(e => (e.KeyCode, e.IsPressed));
        Check(onTime && Edges.Match(expected) && ManagedInput.SnapshotHeld().SequenceEqual(new ushort[]{51,52,53,54})
            && ManagedInput.SnapshotHeld(true).Count == 0, "RFIX13D 倒计时 154 条边沿按时显示，判定和镜像隔离 async=" + asyncInput);
        bool released = true;
        foreach (var ev in data.KeyEvents.Skip(154).Take(4)) {
            Time.frameCount++;
            Pump(asyncInput, true, ev.SongPosition);
            released &= !ManagedInput.IsHeldVk(ev.KeyCode) && ManagedInput.Count(ButtonState.WentUp) == 0;
        }
        Time.frameCount++;
        Pump(asyncInput, true, 0.04);
        Check(released && Edges.Match(data.KeyEvents.Select(e => (e.KeyCode, e.IsPressed)))
            && ManagedInput.SnapshotHeld().SequenceEqual(new ushort[]{80}) && ManagedInput.Count(ButtonState.WentDown) == 1
            && AsyncInputInjector.Queue.Count == (asyncInput ? 1 : 0) && KeyboardSimulation.Sent == 1,
            "RFIX13U 跨首拍四键按时松开，首个正式按键只注入一次 async=" + asyncInput);
    }
    data.KeyEvents = new() {
        new Key { KeyCode = 120, IsPressed = true, SongPosition = -0.8 },
        new Key { KeyCode = 27, IsPressed = true, SongPosition = -0.7 },
        new Key { KeyCode = 65, IsPressed = true, SongPosition = -0.6 },
        new Key { KeyCode = 66, IsPressed = true, SongPosition = 0 },
        new Key { KeyCode = 65, IsPressed = false, SongPosition = 0.1 },
        new Key { KeyCode = 66, IsPressed = false, SongPosition = 0.2 }
    };
    Settings.key_code_convert[65] = Settings.key_code_convert[66] = 67;
    FastForward(0, true);
    AsyncInputInjector.Reset();
    Edges.Reset();
    Pump(true, true, -0.5);
    bool overlap = ManagedInput.IsHeldVk(67) && ManagedInput.SnapshotHeld().Count == 1;
    Settings.key_code_convert[65] = 0;
    Pump(true, true, 0);
    Pump(true, true, 0.1);
    overlap &= ManagedInput.IsHeldVk(67) && ManagedInput.Count(ButtonState.IsDown) == 1;
    Pump(true, true, 0.2);
    Check(overlap && Edges.Match(new (ushort,bool)[]{(67,true),(67,false)}) && AsyncInputInjector.Queue.Count == 2
        && !ManagedInput.IsHeldVk(67) && KeyboardSimulation.Sent == 2,
        "RFIX13M 显示合并暖手键与首拍同映射键，热键过滤、改绑释放与判定独立");
    Settings.key_code_convert[65] = 65;
    FastForward(0, true);
    Pump(true, true, -0.5);
    bool lit = ManagedInput.IsHeldVk(65);
    FastForward(1, true);
    Edges.Reset();
    Pump(true, true, 0.8);
    Check(lit && KeyEventIndex == data.KeyEvents.Count && Edges.Live.Count == 0 && ManagedInput.SnapshotHeld().Count == 0,
        "RFIX13C 中途检查点开局清除倒计时显示，跳过此前的历史按键");
    FastForward(0, true);
    Edges.Reset();
    Pump(true, true, 0);
    Check(Edges.Match(new (ushort,bool)[]{(67,true)}) && ManagedInput.SnapshotHeld().SequenceEqual(new ushort[]{67}),
        "RFIX13L 首帧已到判定起点时跳过错过的预备段");
    Time.frameCount++;
    bool sought = SeekToTime(-0.3);
    Check(sought && ManagedInput.IsHeldVk(65) && !ManagedInput.WasPressedThisFrame(65)
        && ManagedInput.SnapshotHeld(true).Count == 0 && ManagedInput.Count(ButtonState.IsDown) == 0,
        "RFIX13S 跳转至倒计时仅恢复显示按住态");
    data.StartTile = 1;
    data.KeyEvents = new() {
        new Key { KeyCode = 80, IsPressed = true, SongPosition = 0.7 },
        new Key { KeyCode = 80, IsPressed = false, SongPosition = 0.9 },
        new Key { KeyCode = 81, IsPressed = true, SongPosition = 1 }
    };
    FastForward(1, true);
    AsyncInputInjector.Reset();
    Edges.Reset();
    Pump(true, true, 0.7);
    bool preview = ManagedInput.IsHeldVk(80) && ManagedInput.Count(ButtonState.IsDown) == 0;
    Pump(true, true, 1);
    Check(preview && Edges.Match(data.KeyEvents.Select(e => (e.KeyCode,e.IsPressed)))
        && AsyncInputInjector.Queue.Count == 1 && AsyncInputInjector.Queue[0].Vk == 81 && KeyboardSimulation.Sent == 1,
        "RFIX13P 从检查点录制的正时间前导按键只供显示");
    data.StartTile = 0;
    data.KeyEvents = new() {
        new Key { KeyCode = 81, IsPressed = true, SongPosition = -0.508 },
        new Key { KeyCode = 81, IsPressed = false, SongPosition = -0.503 },
        new Key { KeyCode = 87, IsPressed = true, SongPosition = 0 }
    };
    FastForward(0, true);
    AsyncInputInjector.Reset();
    Edges.Reset();
    Time.frameCount++;
    Pump(true, true, -0.51);
    bool early = KeyViewerBridge.Query(KeyCode.Q);
    Time.frameCount++;
    Pump(true, true, -0.50);
    bool pulse = KeyViewerBridge.Query(KeyCode.Q) && !ManagedInput.IsHeldVk(81)
        && ManagedInput.Count(ButtonState.WentDown) == 0 && ManagedInput.Count(ButtonState.WentUp) == 0;
    Time.frameCount++;
    Pump(true, true, -0.49);
    Check(!early && pulse && !KeyViewerBridge.Query(KeyCode.Q) && AsyncInputInjector.Queue.Count == 0
        && KeyboardSimulation.Sent == 0 && Edges.Match(new (ushort,bool)[]{(81,true),(81,false)}),
        "RFIX13K 键显轮询能看到同帧按下松开的预备短按，下一帧熄灭");
}
static Data data=new();static int KeyEventIndex, PlayIndex;
static byte[] CurrKeyState=new byte[256];
static bool is_playing=true;
static bool IsBlockedKey(ushort k)=>k==16||k==17||k==18||k==27;
static bool IsExtendedKey(ushort k)=>false;
static void Feed(bool down,ushort source,ushort map,bool sendInput,bool asyncInject=false){
 Settings.key_code_convert[source]=map;data.KeyEvents=new(){new Key{KeyCode=source,IsPressed=down}};KeyEventIndex=0;
 Pump(asyncInject,sendInput);
}
static void Pump(bool asyncInject=true, bool sendInput=true, double time=2) {
    AsyncInputInjector.Injectable = asyncInject;
    ManagedInput.Mirror = sendInput;
    PumpInput(time, new scrConductor());
}
__PLAYBACK__
}
static class ManagedInput { __MEMBERS__ public static bool Mirror; public static bool Active => is_playing; public static bool IsModHotkey(ushort k)=>k==Settings.Hotkey; }
static class Patch_RDInput { __CLEAR_KEYS__ }
__KEY_EVENT__
class Data{public List<Key> KeyEvents=new();public int? StartTile=0;public List<Hit> HitSnapshots=new();}
class Hit{public int CurrentFloorID;}
class scrConductor { public object song = new(); }
class Floor { public double entryTime, entryTimeAfterExtraBeats; }
class Level { public List<Floor> listFloors = new(){new(), new(){entryTime=0.5, entryTimeAfterExtraBeats=1}}; }
static class ADOBase { public static Level lm = new(); }
class Patch_MirrorEchoSuppressor { }
namespace PatchShared { static class SpectrePatchHub { public static bool IsApplied(Type type) => true; } }
static class KeySoundPlayer { public static void Stop() { } public static void Pump(double position, scrConductor conductor) { } }
static class Settings{public static ushort[] key_code_convert=new ushort[256];public static ushort Hotkey;}
struct AnyKeyCode{public readonly AsyncKeyCode Value;public AnyKeyCode(AsyncKeyCode k)=>Value=k;}
struct AsyncKeyCode{public readonly ushort Vk;public readonly SkyHook.KeyLabel Label;public AsyncKeyCode(ushort vk,SkyHook.KeyLabel label=SkyHook.KeyLabel.Unknown){Vk=vk;Label=label;}}
static class KeyboardSimulation{public static int Sent; public struct INPUT{} public static INPUT MakeInput(byte k,bool p,bool e)=>new(); public static void SendInputs(List<INPUT> inputs)=>Sent+=inputs.Count;}
static class AsyncInputInjector {
    public static bool Healthy=true, Usable=true, Injectable=true, PhysicalAvailable=true;
    public static ushort FailVk;
    public static double FailAt;
    public static readonly bool[] PhysicalSnapshotHeld = new bool[256];
    public static readonly Dictionary<long, HashSet<ushort>> Groups = new();
    public static readonly List<(long Tick, ushort Vk, bool Pressed)> Queue = new();
    static readonly HashSet<ushort> held = new();
    static readonly long EpochTicks = DateTime.Now.Ticks;
    public static void Reset() {
        Groups.Clear();
        Queue.Clear();
        held.Clear();
        Array.Clear(PhysicalSnapshotHeld, 0, PhysicalSnapshotHeld.Length);
        Healthy=true;
        FailVk=0;
        FailAt=0;
    }
    public static SkyHook.KeyLabel KeyLabelFor(ushort vk) => SkyHook.KeyLabel.Unknown;
    public static bool TrySnapshotPhysicalKeys(byte[] state) {
        for (int i = 0; i < state.Length && i < PhysicalSnapshotHeld.Length; i++)
            state[i] = PhysicalSnapshotHeld[i] ? (byte)128 : (byte)0;
        return PhysicalAvailable;
    }
    static bool Fail() { Healthy = false; return false; }
    public static bool Inject(ushort vk, bool pressed, double songPosition, out long eventTicks, double? recordedSongPosition) {
        eventTicks = 0;
        if (vk == FailVk && songPosition == FailAt) {
            ManagedInput.MarkNativeKeysForCleanup();
            return Fail();
        }
        const double pitch = 1, dspNow = 1;
        double dsp = songPosition;
        long dspNowTicks = TimeSpan.TicksPerSecond;
        long nowTicks = EpochTicks + dspNowTicks;
        __TICK_MAPPING__
        long tick = eventTicks;
        Queue.Add((tick, vk, pressed));
        if (!Groups.TryGetValue(tick, out var group)) Groups[tick] = group = new();
        if (pressed) { if (held.Add(vk)) group.Add(vk); }
        else held.Remove(vk);
        return true;
    }
}
static class AsyncInputManager{public static readonly HashSet<AsyncKeyCode> keyMask=new(),keyDownMask=new(),keyUpMask=new(),frameDependentKeyMask=new(),frameDependentKeyDownMask=new(),frameDependentKeyUpMask=new();}
static class Edges {
    internal static List<(ushort,bool)> Live=new(), Replay=new(), Render=new(), Public=new();
    internal static void Reset() { Live.Clear(); Replay.Clear(); Render.Clear(); Public.Clear(); KeyboardSimulation.Sent=0; }
    internal static bool Match(IEnumerable<(ushort,bool)> expected) => Live.SequenceEqual(expected)
        && Replay.SequenceEqual(expected) && Render.SequenceEqual(expected) && Public.SequenceEqual(expected);
}
static class QuartzLiveBridge{public static void Edge(ushort k,bool p)=>Edges.Live.Add((k,p)); public static void ResetLive(){} public static void SeedHeld(){} }
static class ReplayInputBridge{public static void Edge(ushort k,bool p)=>Edges.Replay.Add((k,p)); public static void Reseed(){} }
namespace Features.VideoRender {
    static class RenderOverlayCapture {
        public static void QuartzKey(ushort k,bool p) => Edges.Render.Add((k,p));
        public static void ResetQuartzKeys() { }
        public static void JrpKey(ushort key,bool down,double position=0,double? recorded=null) { }
        public static void ResetJrpKeys() { }
    }
}
namespace API{static class SpectreAPI{public static void RaiseReplayKeyChanged(ushort k,bool p)=>Edges.Public.Add((k,p));}}
enum ButtonState{WentDown,WentUp,IsDown,IsUp}
enum InputAction{Restart,Cancel,Back,Quit,Left,Right,Up,Down,LeftAlt,RightAlt,FaceUp,FaceLeft,Action1,Action2,Confirm,UpAlt,DownAlt}
enum KeyCode{Q,W,R,Escape,LeftArrow,RightArrow,UpArrow,DownArrow,LeftShift,RightShift,S,A}
static class KeyViewerBridge {
    public static int CachedNativeVk(KeyCode k) => k switch { KeyCode.Q => 81, KeyCode.W => 87, _ => (int)k };
    public static bool Query(KeyCode code) {
        bool result = false;
        GetKeyPostfix(ref result, code);
        return result;
    }
    __VIEWER__
}
static class RDInputType_Keyboard{public static readonly KeyCode[] LeftKeys={KeyCode.Q};public static readonly KeyCode[] RightKeys={KeyCode.W};public static readonly KeyCode[] ConfirmKeys={KeyCode.Q};}
namespace SpectreReplay{static class SpectreState{public static bool is_playing=true;}}
namespace SkyHook{enum KeyLabel{Unknown}}
namespace UnityEngine{static class Time{public static int frameCount=7;}static class Debug{public static void Log(string s){}public static void LogWarning(string s){} public static void LogException(Exception e){}}}
""".Replace("__CHECKS__",Checks).Replace("__MEMBERS__",members).Replace("__PLAYBACK__",playback)
            .Replace("__VIEWER__", Method(viewer, "ToNativeVk") + "\n" + Method(viewer, "GetKeyPostfix"))
            .Replace("__KEY_EVENT__", Type("Features/Replay/Data/keyEvent.cs", "KeyEvent").ToString())
            .Replace("__TICK_MAPPING__", string.Join("\n", tickMapping))
            .Replace("__CLEAR_KEYS__",clearKeys);
    }

    private static string JudgmentFixture()
    {
        var type=Type("Features/Replay/Data/ReplayFileInfo.cs","ReplayFileInfo");
        string members=string.Join("\n",type.Members.Where(m=>m is FieldDeclarationSyntax f
            && f.Declaration.Variables.Any(v=>v.Identifier.ValueText=="JudgmentNames"||v.Identifier.ValueText=="JudgmentLocaleKeys")))
            + "\n"+string.Join("\n",new[]{"JudgmentRow","JudgmentRowVisual","JudgmentTone"}.Select(n=>Method(type,n)));
        return """
using System;using UnityEngine;
public class Fixture{
__CHECKS__
int[] JudgmentCounts=new[]{3,4,5};
__MEMBERS__
public static string[] Run(){
 foreach(bool modern in new[]{false,true}){
  SpectreReplay.Features.Compat.HitMarginCompat.HasXPerfect=modern;
  var f=new Fixture();int total=0,perfect=0;bool correctTone=true;
  for(int r=0;r<JudgmentNames.Length;r++)if(f.JudgmentRowVisual(r,out string key,out int n,out Color c)){
   total+=n;if(key=="playback.judge.perfect")perfect+=n;correctTone &= c.r==0.30f && c.g==0.78f && c.b==0.42f;
  }
  Check((modern?total==12&&perfect==0:total==3&&perfect==3)&&correctTone,
   "F15 "+(modern?"新枚举不重复旧Perfect别名":"旧Perfect完整计数/正确文案/绿色"));
 }
 return Lines.ToArray();}
}
namespace SpectreReplay.Features.Compat{static class HitMarginCompat{
 public static bool HasXPerfect;
 public static bool TryResolve(string n,out int v){v=0;if(n=="Perfect")return true;
  if(!HasXPerfect)return false;
  if(n=="PerfectMinus")return true;if(n=="XPerfect"){v=1;return true;}if(n=="PerfectPlus"){v=2;return true;}return false;}
}}
static class RDConstants{public static Constants data;}class Constants{public Scheme hitMarginColoursUI;}class Scheme{public UnityEngine.Color SelectByHitMargin(int i)=>new(0.3f,0.78f,0.42f);}
namespace UnityEngine{public struct Color{public float r,g,b;public Color(float r,float g,float b){this.r=r;this.g=g;this.b=b;}public static Color white=>new(1,1,1);}}
""".Replace("__CHECKS__",Checks).Replace("__MEMBERS__",members);
    }

    private static string SampleFixture()
    {
        return """
using System;using System.Collections.Generic;using UnityEngine;
public static class Fixture{
__CHECKS__
static bool _dllMissing;static bool FailNative;
static int GetKeyboardState(byte[] b){if(FailNative)throw new DllNotFoundException();b[90]=128;return 0;}
__SAMPLE__
public static string[] Run(){var failedNative=new byte[256];failedNative[90]=128;UnityEngine.Input.Down=new HashSet<KeyCode>{KeyCode.A};
 bool fallback=SampleKeyState(failedNative);
 Check(fallback&&failedNative[65]==128&&failedNative[90]==0,
  "F28 GetKeyboardState 返回失败后清掉旧快照并回退 Unity 输入");
 FailNative=true;UnityEngine.Input.Down=new HashSet<KeyCode>{KeyCode.A,KeyCode.Z,KeyCode.UpArrow,KeyCode.LeftShift};
 var b=new byte[256];b[97]=128;SampleKeyState(b);
 Check(b[65]==128&&b[90]==128&&b[38]==128&&b[160]==128&&b[97]==0,
  "F27 Unity字母/方向键/Shift同源转换到VK，清理陈旧采样");return Lines.ToArray();}
}
static class KeyViewerBridge{
static int CachedNativeVk(KeyCode c)=>c switch{KeyCode.A=>65,KeyCode.Z=>90,KeyCode.UpArrow=>38,KeyCode.LeftShift=>160,_=>-1};
__TO_VK__
}
namespace UnityEngine{enum KeyCode{None=0,A=97,Z=122,UpArrow=273,LeftShift=304}static class Input{public static HashSet<KeyCode> Down=new();public static bool GetKey(KeyCode k)=>Down.Contains(k);}}
""".Replace("__CHECKS__",Checks)
            .Replace("__SAMPLE__",Method(Type("Features/Replay/Runtime/KeyboardSimulation.cs","KeyboardSimulation"),"SampleKeyState"))
            .Replace("__TO_VK__",Method(Type("Features/Replay/Runtime/KeyViewerBridge.cs","KeyViewerBridge"),"ToNativeVk"));
    }

    private static void SaveFixture()
    {
        // 实现见下方：独立编译真实数据、录音完成令牌、后台保存器和容器。
        RunSaveFixture();
    }

    private static void RunSaveFixture()
    {
        var state = Type("State/SpectreState.cs", "SpectreState");
        var manager = Type("Features/Replay/Runtime/ReplayManager.cs", "ReplayManager");
        var recorder = Type("State/AudioRecorder.cs", "AudioRecorder");
        string stateMembers = Method(state,"SaveFile") + "\n" + Method(state,"CancelSave");
        var complete = state.Members.OfType<MethodDeclarationSyntax>().SingleOrDefault(m=>m.Identifier.ValueText=="CompleteSave");
        if (complete != null) stateMembers += "\n" + complete;
        var observer = state.Members.OfType<ClassDeclarationSyntax>().SingleOrDefault(t=>t.Identifier.ValueText=="SaveCompletion");
        if (observer != null) stateMembers += "\n" + observer;
        string managerMembers = string.Join("\n", new[] { "TrySaveKeybdPrefs", "TryLoadKeybdSoundFromMemory",
            "TryLoadKeybdSound", "IsPureFileName", "RemoveInvalidPathChars", "ExportKeybdSound" }.Select(n => Method(manager, n)));
        string data=Read("Features/Replay/Data/ReplayData.cs");
        if(!data.Contains("KeybdSoundSourcePath",StringComparison.Ordinal))
            data=data.Replace("public sealed class ReplayData\n{","public sealed class ReplayData\n{ internal string KeybdSoundSourcePath {get;set;} internal ReplaySaveOperation SaveOperation {get;set;}",StringComparison.Ordinal);
        string stop=Read("State/RecordingStop.cs");
        stop=stop.Replace("try { File.Move(held, path); }", "try { Fixture.BeforeWavRestore?.Invoke(path, held); File.Move(held, path); }")
            .Replace("if (stream.Length != fileLength) return false;", "Fixture.OnDiscardRead?.Invoke(stream.Length); if (stream.Length != fileLength) return false;");
        if(!stop.Contains("AudioPath",StringComparison.Ordinal))
            stop=stop.Replace("internal sealed class RecordingStop\n{","internal sealed class RecordingStop\n{ internal string AudioPath {get;set;}",StringComparison.Ordinal);
        string SaveCaller(string path, string name)
        {
            var caller = Type(path, name);
            return "static class " + name + " {\n" + string.Join("\n", caller.Members.OfType<FieldDeclarationSyntax>())
                + "\n" + caller.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Postfix")
                    .WithAttributeLists(default).ToFullString() + "\n}";
        }
        string callers = SaveCaller("Features/Replay/Patches/Patch_Misc.cs", "Patch_ConductorUpdate")
            + SaveCaller("Features/Replay/Patches/Patch_Misc.cs", "Patch_CancelSaveKey")
            + SaveCaller("Features/Replay/Patches/Patch_Recording.cs", "Patch_OnLandOnPortal")
            + SaveCaller("Features/Replay/Patches/Patch_Recording.cs", "Patch_Fail2Action");
        var initialize = Type("Main.cs", "Main").Members.OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "Initialize");
        var startup = initialize.Body.Statements.OfType<TryStatementSyntax>().Single().Block;
        string quitHook = string.Join("\n", startup.Statements.OfType<ExpressionStatementSyntax>()
            .Where(s => s.Expression is AssignmentExpressionSyntax a && a.Left.ToString() == "Application.wantsToQuit"));
        var cloud = Type("Features/Cloud/CloudReplay.cs", "CloudReplay");
        string cloudMethods = string.Join("\n", new[] { "OnReplaySaved", "RemoteNameOf", "SidecarWavFileName",
            "IsPureFileName", "BytesEqual" }.Select(n => Method(cloud, n)))
            .Replace("if (!Settings.CloudSyncOn) return false;", "Uploads++; if (!Settings.CloudSyncOn) return false;");
        string code=SaveCode.Replace("__CHECKS__",Checks).Replace("__CALLERS__",callers)
            .Replace("__CLOUD__", cloudMethods)
            .Replace("__STATE__",stateMembers).Replace("__MANAGER__",managerMembers)
            .Replace("__FINALIZE__",Method(recorder,"FinalizeRecording")).Replace("__QUIT_HOOK__", quitHook);
        string[] pure={"Features/Replay/Data/Replay.cs","Features/Replay/Data/ReplayConstants.cs",
            "Features/Replay/Data/KeybdAudioBlob.cs","Features/Replay/Data/KeybdPrefs.cs",
            "Features/Replay/Data/keyEvent.cs","Features/Replay/Data/HitSnapshot.cs","Features/Replay/Data/CursorSample.cs",
            "Features/Replay/Codec/ReplayCompression.cs","Features/Replay/Codec/ReplayEncoder.cs",
            "Features/Replay/Codec/ReplayDecoder.cs","Features/Replay/Codec/ReplayCrypto.cs",
            "Features/Replay/Codec/KeybdAudioCodec.cs","Features/Replay/Codec/BoundedFile.cs","State/AtomicFile.cs",
            "Features/Replay/Runtime/ReplaySaveOperation.cs", "Features/Replay/Runtime/ReplayReadOperation.cs",
            "State/ReplaySaveShutdown.cs"};
        // 只在夹具中插入同步写入，精确控制预检到发布之间的外部竞争。
        string[] sources = pure.Select(path => path == "State/AtomicFile.cs"
            ? Read(path).Replace("if (!MatchesStream(current, original)) return false;",
                "if (!MatchesStream(current, original)) return false; Fixture.BeforeCommit?.Invoke(path, backup);")
                // 在第一次改变原路径的操作后退出，覆盖单次替换及退回两次移动的变异。
                .Replace("File.Replace(temporary, path, displaced);", "Fixture.AtReplace?.Invoke(path, backup); File.Replace(temporary, path, displaced); Fixture.InterruptEdit();")
                .Replace("File.Replace(displaced, path, reverted);", "Fixture.BeforeRollback?.Invoke(path, backup); File.Replace(displaced, path, reverted);")
                .Replace("File.Move(path, backup);", "File.Move(path, backup); Fixture.InterruptEdit();")
                .Replace("File.WriteAllBytes(temporary, data);", "Fixture.CheckCapacity(data); File.WriteAllBytes(temporary, data);")
                .Replace("File.Move(temporary, fullPath);", "Fixture.BeforeNew?.Invoke(fullPath); File.Move(temporary, fullPath); Fixture.AfterNew?.Invoke(fullPath);")
            : path == "Features/Replay/Runtime/ReplaySaveOperation.cs"
                ? Read(path).Replace("File.OpenRead(createdWav)", "Fixture.OpenPrimaryWav(createdWav)")
                    .Replace("Interlocked.CompareExchange(ref phase, Preparing, Committing);", "Interlocked.CompareExchange(ref phase, Preparing, Committing); Fixture.OnCollision?.Invoke();")
                : Read(path)).Concat(new[]{data,stop}).ToArray();
        Test("F12/F14/F21/F28",code,sources);
        TestSaveExitProcess(code, sources);

    }

    private static void TestSaveExitProcess(string code, string[] sources)
    {
        string directory = Path.Combine(Path.GetTempPath(), "ReplaySaveExit-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Where(p => !string.Equals(p, typeof(Driver).Assembly.Location, StringComparison.OrdinalIgnoreCase))
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("SaveExit", new[] { code }.Concat(sources)
                .Select(s => CSharpSyntaxTree.ParseText(s)), refs,
                new CSharpCompilationOptions(OutputKind.ConsoleApplication));
            string image = Path.Combine(directory, "SaveExit.dll");
            var emitted = compilation.Emit(image);
            if (!emitted.Success) throw new InvalidOperationException(string.Join("; ", emitted.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error).Take(8)));
            File.WriteAllText(Path.Combine(directory, "SaveExit.runtimeconfig.json"),
                "{\"runtimeOptions\":{\"tfm\":\"net10.0\",\"framework\":{\"name\":\"Microsoft.NETCore.App\",\"version\":\"10.0.0\"}}}");
            string output = Path.Combine(directory, "replays");
            var info = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            info.ArgumentList.Add(image);
            info.ArgumentList.Add(output);
            using var process = System.Diagnostics.Process.Start(info);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(45000))
            {
                process.Kill();
                throw new TimeoutException("save/quit child did not finish");
            }
            if (process.ExitCode != 0) throw new InvalidOperationException(stdout.GetAwaiter().GetResult()
                + stderr.GetAwaiter().GetResult());
            var audio = SpectreReplay.Features.Replay.ReplayDecoder.Decode(SpectreReplay.Features.Replay.ReplayCrypto.Decrypt(
                File.ReadAllBytes(Path.Combine(output, "quit-audio.sprp"))));
            bool ok = File.Exists(Path.Combine(output, "quit-normal.sprp")) && audio.KeybdAudio.HasData;
            Console.WriteLine("  " + (ok ? "✓ " : "✗ ") + "F28 独立子进程经真实退出门正常结束，父进程仍可读取完整回放和嵌入录音");
            if (!ok) failures++;

            // 提交偏好时让子进程跳过 finally 退出，父进程须能直接在原路径读回整份回放。
            info.ArgumentList.Add("interrupt-edit");
            using var edit = System.Diagnostics.Process.Start(info);
            if (!edit.WaitForExit(15000))
            {
                edit.Kill();
                throw new TimeoutException("preference edit child did not finish");
            }
            string editedPath = Path.Combine(output, "interrupt.sprp");
            bool readable = edit.ExitCode == 73 && File.Exists(editedPath);
            if (readable)
            {
                var replay = SpectreReplay.Features.Replay.ReplayDecoder.Decode(SpectreReplay.Features.Replay.ReplayCrypto.Decrypt(
                    File.ReadAllBytes(editedPath)));
                readable = replay.KeyEvents.Single().KeyCode == 65 && replay.HitSnapshots.Count == 1
                    && replay.CursorTrack.Count == 1 && (!replay.KeybdPrefs.HasVolume || replay.KeybdPrefs.Volume == 5);
            }
            Console.WriteLine("  " + (readable ? "✓ " : "✗ ") + $"RFIX03X 偏好写回意外退出后原路径仍可读，退出码={edit.ExitCode}");
            if (!readable) failures++;
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine("  ✗ F28 正常退出子进程验证失败: " + ex.Message);
        }
        finally { try { Directory.Delete(directory, true); } catch { } }
    }
    private const string SaveCode = """
using System;using System.IO;using System.Linq;using System.Text;using System.Collections.Generic;
using System.Threading;using System.Security.Cryptography;using System.Reflection;
using SpectreReplay;using SpectreReplay.API;using SpectreReplay.Features.Replay;using SpectreReplay.Features.Cloud;
using UnityEngine;using Object=UnityEngine.Object;using static SpectreReplay.SpectreState;
public static class Fixture{
__CHECKS__
public static int MainId=Thread.CurrentThread.ManagedThreadId;
public static List<string> Saved=new(); public static List<int> EventThreads=new(); public static bool Reenter;
static string Root, RootOverride;
public static Action<string> BeforeNew, AfterNew, AfterSaved;
public static Action OnCollision;
public static Action<string, string> BeforeCommit, AtReplace, BeforeRollback, BeforeWavRestore;
public static Action<long> OnDiscardRead;
static bool interruptEdit;
public static void InterruptEdit() {
    if (interruptEdit) Environment.Exit(73);
}
// 仅在备份竞争用例中允许改写打开的文件，模拟只读句柄无法阻止外部写入的平台。
static bool allowOpenWavReplacement;
public static FileStream OpenPrimaryWav(string path) => allowOpenWavReplacement
    ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
    : File.OpenRead(path);
static int writeLimit = int.MaxValue;
static int rejectedWrites;
public static void CheckCapacity(byte[] bytes) {
    if (bytes.Length <= writeLimit) return;
    rejectedWrites++;
    throw new IOException("Insufficient disk space (fixture)");
}
static ReplayData NewData(string name)=>new(){FileName=name,SongName="song",SceneName="scene",InternalLevelName="level",JudgeMode="Pure",
 HitSnapshots=new(){new HitSnapshot{CurrentFloorID=1}},KeyEvents=new(){new KeyEvent{KeyCode=65,IsPressed=true}},CursorTrack=new(){new CursorSample{X=0.5f}}};
static bool Wait(Func<bool> done, int timeoutSeconds = 15) {
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    while (elapsed.Elapsed.TotalSeconds < timeoutSeconds) {
        GameObject.TickAll();
        if (done()) return true;
        Thread.Sleep(1);
    }
    return false;
}
public static byte[] Wav(int seed){var b=new byte[32044];Encoding.ASCII.GetBytes("RIFF").CopyTo(b,0);BitConverter.GetBytes(b.Length-8).CopyTo(b,4);
 Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(b,8);BitConverter.GetBytes(16).CopyTo(b,16);BitConverter.GetBytes((short)1).CopyTo(b,20);BitConverter.GetBytes((short)1).CopyTo(b,22);
 BitConverter.GetBytes(16000).CopyTo(b,24);BitConverter.GetBytes(32000).CopyTo(b,28);BitConverter.GetBytes((short)2).CopyTo(b,32);BitConverter.GetBytes((short)16).CopyTo(b,34);
 Encoding.ASCII.GetBytes("data").CopyTo(b,36);BitConverter.GetBytes(b.Length-44).CopyTo(b,40);for(int i=44;i<b.Length;i++)b[i]=(byte)(seed+i*7);return b;}
public static string Hash(byte[] w){using var sha=SHA256.Create();return BitConverter.ToString(sha.ComputeHash(w,44,w.Length-44)).Replace("-","").ToLowerInvariant();}
static Replay DecodeSaved(string path)=>ReplayDecoder.Decode(File.ReadAllBytes(File.Exists(path)?path:path+ReplayConstants.ExtensionNoEncrypt));
static void CheckCancellation(){
    int uploads = CloudReplay.Uploads, events = Saved.Count;
    is_recording = false;
    debug_no_encryption = false;
    var owner = data = NewData("cancel-before-seal");
    var recording = new Recorder { currentFilePath = Path.Combine(Root, "capture.wav"), Expected = Hash(Wav(1)) };
    File.WriteAllBytes(recording.currentFilePath, Wav(1));
    owner.KeybdSoundFileName = "capture.wav";
    owner.KeybdSoundStop = recording.LastStop;
    PendingSave = true;
    bool accepted = SaveFile();
    var waiting = owner.SaveOperation;
    Patch_CancelSaveKey.Postfix();
    bool canceled = !PendingSave && LastMessage == "note.cancel_save";
    data = NewData("next-session");
    PendingSave = true;
    recording.Seal();
    recording.Publish();
    Wait(() => !ReplaySaveOperation.HasPendingSaves);
    Check(accepted && canceled && waiting.IsCompleted && waiting.IsCanceled && !waiting.Success
        && owner.SaveOperation == null && !recording.LastStop.SaveQueued && PendingSave
        && recording.LastStop.AudioPath == null && !File.Exists(Path.Combine(Root, "cancel-before-seal.sprp"))
        && uploads == CloudReplay.Uploads && events == Saved.Count,
        "RFIX02 F10 取消等待封头的保存，清理录音和退出等待，保留下一局且不发事件或云同步");

    object gate = typeof(ReplaySaveOperation).GetField("SaveLock", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
    ReplaySaveOperation queued;
    lock (gate) {
        SaveFile();
        queued = data.SaveOperation;
        Patch_CancelSaveKey.Postfix();
    }
    Wait(() => !ReplaySaveOperation.HasPendingSaves);
    Check(queued.IsCanceled && queued.IsCompleted && !queued.Success && !PendingSave
        && !File.Exists(Path.Combine(Root, "next-session.sprp")) && uploads == CloudReplay.Uploads && events == Saved.Count,
        "RFIX02 F10 可取消已进入工作队列的保存");

    data = NewData("committed");
    PendingSave = true;
    SaveFile();
    var committed = data.SaveOperation;
    bool written = SpinWait.SpinUntil(() => committed.IsCompleted, 10000);
    Patch_CancelSaveKey.Postfix();
    bool warned = LastMessage == "record.cancel.committing" && PendingSave;
    GameObject.TickAll();
    Check(written && committed.Success && warned && !PendingSave && File.Exists(committed.SavedPath)
        && uploads + 1 == CloudReplay.Uploads && events + 1 == Saved.Count,
        "RFIX02 已提交的保存明确提示无法取消且仅发布一次");
    debug_no_encryption = true;
}
static void CheckPreferences(bool plain){
    byte[] Wrap(byte[] payload) => plain ? payload : ReplayCrypto.EncryptCore(payload);
    string path = Path.Combine(Root, plain ? "prefs.psprp" : "prefs.sprp");
    var loaded = NewData("prefs");
    var replay = ReplayDecoder.FromReplayData(loaded);
    replay.EndTime = DateTimeOffset.FromUnixTimeSeconds(123456789);
    byte[] payload = ReplayEncoder.Encode(replay);
    File.WriteAllBytes(path, Wrap(payload));
    loaded.IdentifySource(payload);
    loaded.KeyEvents[0].KeyCode = 88;
    loaded.KeybdPrefs = new KeybdPrefs { HasOffset = true, OffsetMs = 123 };
    bool first = ReplayManager.TrySaveKeybdPrefs(loaded, path, out string error);
    loaded.KeybdPrefs = new KeybdPrefs { HasOffset = true, OffsetMs = -45 };
    bool second = ReplayManager.TrySaveKeybdPrefs(loaded, path, out string secondError);
    byte[] saved = File.ReadAllBytes(path);
    var edited = ReplayDecoder.Decode(plain ? saved : ReplayCrypto.Decrypt(saved));
    Check(first && second && edited.KeybdPrefs.OffsetMs == -45 && edited.KeyEvents[0].KeyCode == 65
        && edited.EndTime == replay.EndTime, "RFIX03 连续写回只修改覆盖值 " + Path.GetExtension(path) + error + secondError);

    byte[] replacement = Wrap(ReplayEncoder.Encode(ReplayDecoder.FromReplayData(NewData("replacement"))));
    File.WriteAllBytes(path, replacement);
    bool rejected = !ReplayManager.TrySaveKeybdPrefs(loaded, path, out error) && error == "changed"
        && !ReplayManager.TrySaveKeybdPrefs(loaded, path, out secondError) && secondError == "changed";
    byte[] stale = (byte[])replacement.Clone();
    stale[stale.Length - 1] ^= 1;
    Check(rejected && !AtomicFile.TryReplaceUnchanged(path, stale, saved)
        && File.ReadAllBytes(path).SequenceEqual(replacement) && Directory.GetFiles(Root, "*.edit.*").Length == 0,
        "RFIX03 同路径换成其他回放后拒绝连续写回，保留替换文件 " + Path.GetExtension(path));
}
// 直接拼接旧版连续采样，不分配百万个对象，也不经新写入器的主动抽样。
// 预算用例用未知尾段填满，尾段里故意包含已知魔数，改偏好时必须原样保留。
static byte[] PreferencePayload(ReplayData owner, int samples, int size = 0) {
    var replay = ReplayDecoder.FromReplayData(owner);
    replay.CursorTrack = new();
    replay.KeybdAudio = KeybdAudioCodec.Encode(Wav(1), KeybdAudioCodec.QualityBalanced, out _);
    replay.CheckpointsUsed = 2;
    replay.PracticeLength = 20;
    replay.StartCheckpointsUsed = 1;
    byte[] template = ReplayCompression.Decompress(ReplayEncoder.Encode(replay));
    int countAt = template.AsSpan().IndexOf("MousePts"u8) + 12;
    if (countAt < 12 || !replay.KeybdAudio.HasData) throw new InvalidDataException("Invalid preference fixture");
    ReadOnlySpan<byte> future = "NextTypeKbdPrefsPractLenChkStart"u8;
    int tailAt = template.Length + samples * CursorSample.EncodedBytes;
    var raw = new byte[size == 0 ? tailAt + future.Length + 1 : size];
    template.AsSpan(0, countAt).CopyTo(raw);
    BitConverter.TryWriteBytes(raw.AsSpan(countAt), samples);
    int pos = countAt + sizeof(int);
    for (int i = 0; i < samples; i++, pos += CursorSample.EncodedBytes) {
        BitConverter.TryWriteBytes(raw.AsSpan(pos), i / 1000.0);
        BitConverter.TryWriteBytes(raw.AsSpan(pos + 8), i == samples - 2 ? 1f : 0.1f);
    }
    template.AsSpan(countAt + sizeof(int)).CopyTo(raw.AsSpan(pos));
    future.CopyTo(raw.AsSpan(tailAt));
    raw[^1] = 0x7d;
    return raw;
}
static void CheckLegacyPreferenceTrack() {
    string path = Path.Combine(Root, "legacy-track.psprp");
    var owner = NewData("legacy-track");
    const int count = ReplayConstants.MaxRecords + 1;
    byte[] original = PreferencePayload(owner, count);
    byte[] encoded = ReplayCompression.Compress(original);
    File.WriteAllBytes(path, encoded);
    owner.IdentifySource(encoded);
    owner.KeybdPrefs = new KeybdPrefs { HasOffset = true, OffsetMs = 27 };
    bool saved = ReplayManager.TrySaveKeybdPrefs(owner, path, out string error);
    byte[] edited = ReplayCompression.Decompress(File.ReadAllBytes(path));
    int at = original.AsSpan().IndexOf("ChkCount"u8);
    bool exact = at >= 0 && edited.Length == original.Length + 21
        && edited.AsSpan(0, at).SequenceEqual(original.AsSpan(0, at))
        && edited.AsSpan(at).StartsWith("KbdPrefs"u8) && BitConverter.ToInt32(edited, at + 17) == -27
        && edited.AsSpan(at + 21).SequenceEqual(original.AsSpan(at));
    owner.KeybdPrefs = default;
    bool cleared = ReplayManager.TrySaveKeybdPrefs(owner, path, out string clearError);
    bool restored = ReplayCompression.Decompress(File.ReadAllBytes(path)).AsSpan().SequenceEqual(original);
    Check(saved && exact && cleared && restored,
        $"RFIX03TRACK 旧版 {count} 个光标样本及未来尾段在偏好写入和清空后逐字节保留，写入={exact} 清空={restored} {error} {clearError}");
}
static void CheckPreferenceBudget(bool replace) {
    string name = replace ? "prefs-full" : "prefs-overflow";
    string path = Path.Combine(Root, name + ".psprp");
    var owner = NewData(name);
    if (replace) owner.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 5 };
    // 剩 4 字节时，旧路径会悄悄删掉 2 个光标样本给新增的 21 字节段让位。
    int size = (int)ReplayCompression.MaxDecompressed - (replace ? 0 : 4);
    byte[] original = ReplayCompression.Compress(PreferencePayload(owner, 4, size));
    byte[] history = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(NewData("history")));
    File.WriteAllBytes(path, original);
    File.WriteAllBytes(path + ".rolling.bak", history);
    owner.IdentifySource(original);
    owner.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 12 };
    bool saved = ReplayManager.TrySaveKeybdPrefs(owner, path, out string error);
    byte[] current = File.ReadAllBytes(path);
    byte[] backup = File.ReadAllBytes(path + ".rolling.bak");
    if (replace) {
        Check(saved && backup.SequenceEqual(original) && owner.SourceFingerprint == ReplayData.Fingerprint(current)
            && ReplayCompression.Decompress(current).AsSpan().SequenceEqual(PreferencePayload(owner, 4, size)),
            $"RFIX03FULL 已满 64 MiB 的回放允许等长替换偏好并保留原始轨迹和未来尾段 {error}");
        return;
    }
    bool intact = current.SequenceEqual(original) && backup.SequenceEqual(history)
        && owner.SourceFingerprint == ReplayData.Fingerprint(original);
    owner.KeybdPrefs = default;
    bool retried = ReplayManager.TrySaveKeybdPrefs(owner, path, out string retryError);
    Check(!saved && error == "write_failed" && intact && retried && File.ReadAllBytes(path).SequenceEqual(original),
        $"RFIX03LIMIT 首次添加偏好超出预算时保留原件、备份和指纹，清空后同一对象可重试，保存={saved} 保全={intact} 重试={retried} {error} {retryError}");
}
static void ReplaceExternally(string path, byte[] bytes) {
    string incoming = path + ".incoming";
    File.WriteAllBytes(incoming, bytes);
    File.Replace(incoming, path, null);
}
static void CheckConcurrentEdit(bool plain, bool openReader = false, bool atReplace = false){
    byte[] Wrap(byte[] payload) => plain ? payload : ReplayCrypto.EncryptCore(payload);
    string path = Path.Combine(Root, plain ? "race.psprp" : "race.sprp");
    var loaded = NewData("race");
    byte[] payload = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(loaded));
    loaded.IdentifySource(payload);
    File.WriteAllBytes(path, Wrap(payload));
    byte[] external = Wrap(ReplayEncoder.Encode(ReplayDecoder.FromReplayData(NewData("external"))));
    byte[] backup = File.ReadAllBytes(Path.Combine(Root, plain ? "prefs.psprp" : "prefs.sprp"));
    File.WriteAllBytes(path + ".rolling.bak", backup);
    loaded.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 3 };
    bool raced = false;
    FileStream reader = null;
    // 同步软件换入另一份文件，读者随即打开新版本并持有句柄直到写回返回。
    void Replace(string target, string _) {
        ReplaceExternally(target, external);
        if (openReader) reader = File.OpenRead(target);
        raced = true;
    }
    if (atReplace) AtReplace = Replace;
    else BeforeCommit = Replace;
    try {
        bool accepted = ReplayManager.TrySaveKeybdPrefs(loaded, path, out string error);
        Check(raced && !accepted && error == "changed" && File.ReadAllBytes(path).SequenceEqual(external)
            && (!openReader || (reader != null && AtomicFile.MatchesStream(reader, external)))
            && Directory.GetFiles(Root, Path.GetFileName(path) + ".edit.*").Length == 0
            && File.ReadAllBytes(path + ".rolling.bak").SequenceEqual(backup)
            && loaded.SourceFingerprint == ReplayData.Fingerprint(payload),
            (atReplace ? "RFIX03F 最终核对后换入另一局时" : openReader ? "RFIX03L 有并发读者时" : "RFIX03R 提交前外部改写时")
                + "保留新原件、历史备份和载入指纹 " + Path.GetExtension(path) + " error=" + error);
    }
    finally { reader?.Dispose(); BeforeCommit = AtReplace = null; }
}
static void CheckBlockedPreferenceBackup(){
    var owner = NewData("blocked-prefs");
    string path = Path.Combine(Root, "blocked-prefs.psprp");
    string backup = path + ".rolling.bak";
    byte[] original = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(owner));
    File.WriteAllBytes(path, original);
    owner.IdentifySource(original);
    owner.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 3 };
    // 同名目录让备份轮换在所有平台都失败。失败后用同一个载入对象重试。
    Directory.CreateDirectory(backup);
    bool rejected = !ReplayManager.TrySaveKeybdPrefs(owner, path, out string error);
    bool intact = File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(original)
        && owner.SourceFingerprint == ReplayData.Fingerprint(original)
        && Directory.GetFiles(Root, Path.GetFileName(path) + ".edit.*").Length == 0;
    Directory.Delete(backup);
    bool retried = ReplayManager.TrySaveKeybdPrefs(owner, path, out string retryError);
    Check(rejected && error == "write_failed" && intact && retried && DecodeSaved(path).KeybdPrefs.Volume == 3
        && File.ReadAllBytes(backup).SequenceEqual(original),
        $"RFIX03B 滚动备份不可写时保留原件，解除占用后可重试，原件完整={intact}，重试={retried} {retryError}");
}
static void InterruptPreferenceEdit(string folder) {
    var owner = NewData("interrupt");
    byte[] payload = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(owner));
    string path = Path.Combine(folder, "interrupt.sprp");
    File.WriteAllBytes(path, ReplayCrypto.EncryptCore(payload));
    owner.IdentifySource(payload);
    owner.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 5 };
    interruptEdit = true;
    ReplayManager.TrySaveKeybdPrefs(owner, path, out _);
}
static void CheckReadOnlyEdit(bool plain) {
    var owner = NewData("readonly");
    string path = Path.Combine(Root, plain ? "readonly.psprp" : "readonly.sprp");
    byte[] payload = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(owner));
    byte[] original = plain ? payload : ReplayCrypto.EncryptCore(payload);
    File.WriteAllBytes(path, original);
    owner.IdentifySource(payload);
    owner.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 5 };
    var file = new FileInfo(path) { IsReadOnly = true };
    try {
        bool accepted = ReplayManager.TrySaveKeybdPrefs(owner, path, out string error);
        file.Refresh();
        Check(!accepted && error == "write_failed" && file.IsReadOnly && File.ReadAllBytes(path).SequenceEqual(original)
            && owner.SourceFingerprint == ReplayData.Fingerprint(payload) && !File.Exists(path + ".rolling.bak"),
            $"RFIX03O 只读回放保留内容、属性与载入指纹 {file.Extension} accepted={accepted}");
    }
    finally {
        foreach (var entry in new DirectoryInfo(Root).GetFiles(file.Name + "*"))
            if (entry.IsReadOnly) entry.IsReadOnly = false;
    }
}
static void CheckEditWithBackupReader() {
    var owner = NewData("reader");
    string path = Path.Combine(Root, "reader.psprp");
    string backup = path + ".rolling.bak";
    byte[] original = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(owner));
    byte[] history = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(NewData("history")));
    byte[] external = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(NewData("newer")));
    File.WriteAllBytes(path, original);
    File.WriteAllBytes(backup, history);
    owner.IdentifySource(original);
    owner.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 5 };
    FileStream reader = null;
    BeforeCommit = (p, b) => {
        ReplaceExternally(p, external);
        reader = File.OpenRead(b);
    };
    try {
        bool accepted = ReplayManager.TrySaveKeybdPrefs(owner, path, out string error);
        Check(reader != null && !accepted && error == "changed" && AtomicFile.MatchesStream(reader, history)
            && File.ReadAllBytes(backup).SequenceEqual(history) && File.ReadAllBytes(path).SequenceEqual(external)
            && owner.SourceFingerprint == ReplayData.Fingerprint(original)
            && Directory.GetFiles(Root, "reader.psprp.edit.*").Length == 0,
            $"RFIX03H 同步软件占用原名且读者持有滚动备份时保留双方文件和历史，error={error}");
    }
    finally { reader?.Dispose(); BeforeCommit = null; }
}
static void CheckBusyBackupRetry() {
    var owner = NewData("occupy");
    string path = Path.Combine(Root, "occupy.psprp");
    string backup = path + ".rolling.bak";
    byte[] original = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(owner));
    byte[] history = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(NewData("prior")));
    File.WriteAllBytes(path, original);
    File.WriteAllBytes(backup, history);
    owner.IdentifySource(original);
    owner.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 4 };
    bool intact;
    using (var reader = File.OpenRead(backup)) {
        intact = !ReplayManager.TrySaveKeybdPrefs(owner, path, out string error) && error == "write_failed"
            && File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(original)
            && AtomicFile.MatchesStream(reader, history) && File.ReadAllBytes(backup).SequenceEqual(history)
            && owner.SourceFingerprint == ReplayData.Fingerprint(original);
    }
    bool retried = ReplayManager.TrySaveKeybdPrefs(owner, path, out _);
    Check(intact && retried && DecodeSaved(path).KeybdPrefs.Volume == 4
        && File.ReadAllBytes(backup).SequenceEqual(original) && Directory.GetFiles(Root, "occupy.psprp.edit.*").Length == 0,
        $"RFIX03K 读者释放备份后可用同一份回放重试，原件与历史完整={intact}，重试={retried}");
}
static void CheckRollbackBlocked(bool external) {
    string name = external ? "rollback-external" : "rollback-edit";
    string path = Path.Combine(Root, name + ".psprp");
    string backup = path + ".rolling.bak";
    var owner = NewData(name);
    byte[] original = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(owner));
    byte[] other = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(NewData("other")));
    byte[] history = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(NewData("prior")));
    File.WriteAllBytes(path, original);
    File.WriteAllBytes(backup, history);
    owner.IdentifySource(original);
    owner.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 4 };
    FileStream reader = null;
    BeforeRollback = (p, _) => {
        if (external) ReplaceExternally(p, other);
        reader = File.OpenRead(p);
    };
    bool blocked;
    string error;
    try {
        using var busy = File.OpenRead(backup);
        blocked = !ReplayManager.TrySaveKeybdPrefs(owner, path, out error) && reader != null;
    }
    finally { reader?.Dispose(); BeforeRollback = null; }
    var copies = Directory.GetFiles(Root, name + ".psprp.edit.*.previous");
    byte[] current = File.ReadAllBytes(path);
    bool preserved = blocked && copies.Length == 1 && File.ReadAllBytes(copies[0]).SequenceEqual(original)
        && File.ReadAllBytes(backup).SequenceEqual(history)
        && owner.SourceFingerprint == ReplayData.Fingerprint(external ? original : current);
    owner.KeybdPrefs = new KeybdPrefs { HasVolume = true, Volume = 9 };
    bool retried = ReplayManager.TrySaveKeybdPrefs(owner, path, out string retryError);
    if (external) {
        Check(preserved && error == "write_failed" && !retried && retryError == "changed"
            && File.ReadAllBytes(path).SequenceEqual(other), "RFIX03Y 回滚时被换入的外部文件不会被认领");
    } else {
        Check(preserved && error == "rollback_failed" && ReplayDecoder.Decode(current).KeybdPrefs.Volume == 4
            && retried && DecodeSaved(path).KeybdPrefs.Volume == 9 && File.ReadAllBytes(backup).SequenceEqual(current),
            "RFIX03Z 备份与回滚均被占用时保全原件，读者退出后同一对象可重试");
    }
}
static void CheckConcurrentSidecar(){
    string folder = Directory.CreateDirectory(Path.Combine(Root, "pair")).FullName;
    var pair = NewData("track");
    byte[] audio = Wav(8), externalAudio = Wav(9);
    audio[20] = 6; // 不支持嵌入，需要单独保存 WAV。
    pair.KeybdSoundFileName = "track.wav";
    pair.KeybdSoundHash = Hash(audio);
    pair.KeybdSoundMemory = audio;
    byte[] externalReplay = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(NewData("external")));
    bool wavRace = false, replayRace = false;
    BeforeNew = path => {
        if (Path.GetFileName(path) == "track.wav") {
            File.WriteAllBytes(path, externalAudio);
            wavRace = true;
        }
        if (Path.GetFileName(path) == "track_1.psprp") {
            File.WriteAllBytes(path, externalReplay);
            replayRace = true;
        }
    };
    try {
        var op = new ReplaySaveOperation(pair, folder, "safe", true, true, false, null);
        op.Start();
        Check(Wait(() => op.IsCompleted) && op.Success && wavRace && replayRace
            && !File.Exists(Path.Combine(folder, "track.psprp")) && !File.Exists(Path.Combine(folder, "track_1.wav"))
            && File.ReadAllBytes(Path.Combine(folder, "track.wav")).SequenceEqual(externalAudio)
            && File.ReadAllBytes(Path.Combine(folder, "track_1.psprp")).SequenceEqual(externalReplay)
            && Path.GetFileName(op.SavedPath) == "track_2.psprp" && Path.GetFileName(op.WavPath) == "track_2.wav"
            && DecodeSaved(op.SavedPath).Metadata.KeybdSoundFileName == "track_2.wav"
            && File.ReadAllBytes(op.WavPath).SequenceEqual(audio) && Directory.GetFiles(folder).Length == 4,
            $"RFIX04R 旁挂和回放相继遭遇抢写时保留外部文件、回滚孤立音轨并成对改名 success={op.Success} audioFailed={op.AudioFailed} wavRace={wavRace} replayRace={replayRace} saved={op.SavedPath} wav={op.WavPath} files={Directory.GetFiles(folder).Length}");
    }
    finally { BeforeNew = null; }
}
// 18 分钟非静音 PCM16，即使压到 8 kHz 也会超过内嵌上限。
static byte[] LongWav(int minutes = 18, int rate = 8000){
    byte[] audio = new byte[44 + minutes * 60 * rate * 2];
    Array.Copy(Wav(1), audio, 44);
    BitConverter.GetBytes(audio.Length - 8).CopyTo(audio, 4);
    BitConverter.GetBytes(rate).CopyTo(audio, 24);
    BitConverter.GetBytes(rate * 2).CopyTo(audio, 28);
    BitConverter.GetBytes(audio.Length - 44).CopyTo(audio, 40);
    for (int i = 44; i < audio.Length; i += 2) audio[i+1] = (byte)(i % 32 < 16 ? 35 : 215);
    return audio;
}
static ReplayData StoppedRecording(string name, byte[] audio){
    var owner = NewData(name);
    var rec = new Recorder { currentFilePath = Path.Combine(Root, name + "-input.wav"), Expected = Hash(audio) };
    File.WriteAllBytes(rec.currentFilePath, audio);
    rec.Seal();
    rec.Publish();
    owner.KeybdSoundStop = rec.LastStop;
    owner.KeybdSoundStartTick = 0.75;
    owner.KeybdSoundFileName = name + ".wav";
    owner.KeybdSoundHash = rec.LastStop.Hash;
    return owner;
}
static void CheckLockedPublication(byte[] audio) {
    string folder = Directory.CreateDirectory(Path.Combine(Root, "locked")).FullName;
    var owner = StoppedRecording("held", audio);
    string path = Path.Combine(folder, "held.psprp");
    FileStream reader = null;
    bool attempted = false;
    AfterNew = target => {
        if (target != path) return;
        attempted = true;
        try { reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (IOException) { }
    };
    var op = new ReplaySaveOperation(owner, folder, "safe", true, true, true, null);
    try {
        op.Start();
        if (!Wait(() => op.IsCompleted)) throw new TimeoutException("locked publication");
    }
    finally { AfterNew = null; reader?.Dispose(); }
    string wav = Path.Combine(folder, "held.wav");
    Check(attempted && op.Success && op.SavedPath == path && op.WavPath == wav && !op.AudioFailed
        && Directory.GetFiles(folder).Length == 2 && File.Exists(wav) && File.ReadAllBytes(wav).SequenceEqual(audio)
        && DecodeSaved(path).Metadata.KeybdSoundFileName == "held.wav" && DecodeSaved(path).Metadata.KeybdSoundHash == Hash(audio),
        $"RFIX04L 发布后独占读仍只保留一组完整回放和录音，锁定={reader != null}，文件数={Directory.GetFiles(folder).Length}");
}
static void CheckEventClockJitter() {
    const double first = -0.2486138308299246;
    const double late = -0.24870393082994724;
    var owner = NewData("clock-jitter");
    owner.KeyEvents = new List<KeyEvent> {
        new KeyEvent { SongPosition = first, KeyCode = 84, IsPressed = false },
        new KeyEvent { SongPosition = late, KeyCode = 8, IsPressed = true },
        new KeyEvent { SongPosition = 0.02763626917004558, KeyCode = 8, IsPressed = false }
    };
    byte[] Encode() => ReplayEncoder.Encode(ReplayDecoder.FromReplayData(owner));
    string path = Path.Combine(Root, "jitter.sprp");
    File.WriteAllBytes(path, ReplayCrypto.EncryptCore(Encode()));
    var read = ReplayReadOperation.Start(path).GetAwaiter().GetResult();
    var events = read.Data?.KeyEvents;
    Check(events?.Count == 3 && events[0].SongPosition == first && events[1].SongPosition == first
        && events[0].KeyCode == 84 && !events[0].IsPressed && events[1].KeyCode == 8 && events[1].IsPressed
        && events[2].SongPosition == owner.KeyEvents[2].SongPosition && !events[2].IsPressed
        && read.Data.HitSnapshots.Count == 1 && read.Data.CursorTrack.Count == 1,
        "RFIX11R 加密回放倒计时回退 90.1 微秒时保留顺序、按键与命中 " + read.Error);
    var snapshot = owner.SnapshotForSave();
    Check(snapshot.KeyEvents[1].SongPosition == late && snapshot.KeyEvents[0].SongPosition == first
        && snapshot.KeyEvents[1].KeyCode == 8 && owner.KeyEvents[1].SongPosition == late
        && !ReferenceEquals(owner.KeyEvents[1], snapshot.KeyEvents[1]),
        "RFIX11S 新录制保存快照独立保留微秒回退的原始时间");
    // 旧录制可能跨帧回退数毫秒，也可能在歌曲时钟重置后才恢复。
    const double peak = 15.1050791194737;
    const double backstep = 15.101756419473702;
    owner.KeyEvents[0].SongPosition = peak;
    owner.KeyEvents[1].SongPosition = backstep;
    owner.KeyEvents[2].SongPosition = peak - 39.70632;
    owner.KeyEvents.Add(new KeyEvent { SongPosition = peak + 1, KeyCode = 84, IsPressed = true });
    var legacy = ReplayReadOperation.Start(Encode(), "legacy.psprp").GetAwaiter().GetResult();
    bool MatchesKeys(List<KeyEvent> keys) => keys?.Count == 4 && keys[0].SongPosition == peak
        && keys[1].SongPosition == peak && keys[2].SongPosition == peak && keys[3].SongPosition == peak + 1
        && keys[1].KeyCode == 8 && keys[1].IsPressed && keys[2].KeyCode == 8 && !keys[2].IsPressed;
    Check(MatchesKeys(legacy.Data?.KeyEvents)
        && legacy.Data.KeyEvents[1].RecordedSongPosition == backstep
        && legacy.Data.KeyEvents[2].RecordedSongPosition == peak - 39.70632
        && owner.KeyEvents[1].SongPosition == backstep && owner.KeyEvents[2].SongPosition == peak - 39.70632,
        "RFIX11B 旧回放毫秒级回退及大幅倒退后仍按采集顺序加载，后续按键恢复原时刻 " + legacy.Error);

    owner.CursorTrack[0].SongPosition = -0.5;
    owner.CursorTrack.Add(new CursorSample { SongPosition = -0.68775, X = 0.25f, Y = 0.75f });
    owner.CursorTrack.Add(new CursorSample { SongPosition = 0.25, X = 0.75f, Y = 0.25f });
    var save = new ReplaySaveOperation(owner.SnapshotForSave(), Root, "safe", true, false, false, null);
    save.Start();
    if (!Wait(() => save.IsCompleted) || !save.Success) throw new IOException("保存回退录制失败 " + save.Error);
    var reopened = ReplayReadOperation.Start(save.SavedPath).GetAwaiter().GetResult();
    var saved = reopened.Data == null ? null : DecodeSaved(save.SavedPath);
    var track = saved?.CursorTrack;
    Check(track?.Count == 3 && track[0].SongPosition == -0.5 && track[1].SongPosition == -0.68775
        && track[1].X == 0.25f && track[1].Y == 0.75f && track[2].SongPosition == 0.25
        && owner.CursorTrack[1].SongPosition == -0.68775 && saved.KeyEvents[1].SongPosition == backstep
        && saved.KeyEvents[2].SongPosition == peak - 39.70632 && MatchesKeys(reopened.Data.KeyEvents)
        && reopened.Data.CursorTrack[1].SongPosition == -0.5,
        "RFIX11C 新录制落盘保留按键和光标原始时间，重新加载时校正调度时间 " + reopened.Error);

    string legacyPath = Path.Combine(Root, "legacy.sprp");
    File.WriteAllBytes(legacyPath, ReplayCrypto.EncryptCore(Encode()));
    var loaded = ReplayReadOperation.Start(legacyPath).GetAwaiter().GetResult();
    bool preserved = false;
    if (loaded.Data != null) {
        loaded.Data.KeybdPrefs = new KeybdPrefs { HasOffset = true, OffsetMs = 123 };
        if (ReplayManager.TrySaveKeybdPrefs(loaded.Data, legacyPath, out _)) {
            var raw = ReplayDecoder.Decode(ReplayCrypto.Decrypt(File.ReadAllBytes(legacyPath)));
            preserved = raw.KeybdPrefs.OffsetMs == 123 && raw.KeyEvents[1].SongPosition == backstep
                && raw.KeyEvents[2].SongPosition == peak - 39.70632 && raw.CursorTrack[1].SongPosition == -0.68775;
        }
    }
    Check(preserved && MatchesKeys(loaded.Data?.KeyEvents) && loaded.Data.CursorTrack[1].SongPosition == -0.5,
        "RFIX11W 加密旧回放写回键盘音偏好后保留文件中原始按键与光标时间 " + loaded.Error);
}
static void CheckQuietRecording(bool compact, bool silent) {
    const int sourceRate = 44100;
    int expectedRate = compact ? 8000 : 16000;
    byte[] wav = new byte[44 + sourceRate * 2];
    Array.Copy(Wav(1), wav, 44);
    BitConverter.GetBytes(wav.Length - 8).CopyTo(wav, 4);
    BitConverter.GetBytes(sourceRate).CopyTo(wav, 24);
    BitConverter.GetBytes(sourceRate * 2).CopyTo(wav, 28);
    BitConverter.GetBytes(wav.Length - 44).CopyTo(wav, 40);
    // 两次轻敲中间保留空白，第二次与一次较响的敲击同处一块，避免只救整段静音的特例。
    void Tap(int start, int peak) {
        for (int i = 0; i < 650; i++) {
            double value = peak * Math.Sin(i * 2 * Math.PI * 1100 / sourceRate) * Math.Exp(-i / 225.0);
            BitConverter.GetBytes((short)Math.Round(value)).CopyTo(wav, 44 + (start + i) * 2);
        }
    }
    if (!silent) {
        Tap(sourceRate / 4, 25);
        Tap(sourceRate * 3 / 4, 25);
        Tap(sourceRate * 3 / 4 - sourceRate / 40, 4000);
    }

    string name = (silent ? "silence-" : "quiet-") + expectedRate;
    var owner = StoppedRecording(name, wav);
    var op = new ReplaySaveOperation(owner.SnapshotForSave(), Root, "safe", false, true, compact, null);
    op.Start();
    if (!Wait(() => op.IsCompleted)) throw new TimeoutException(name);
    var loaded = op.Success ? ReplayReadOperation.Start(op.SavedPath).GetAwaiter().GetResult().Data : null;
    var blob = loaded?.KeybdAudio ?? default;
    bool decoded = KeybdAudioCodec.TryDecodeToSamples(blob, out var pcm, out int rate, out string error);
    bool valid = decoded && rate == expectedRate && pcm.Length == expectedRate && !op.AudioFailed
        && op.WavPath == null && loaded.KeybdSoundHash == Hash(wav) && loaded.KeybdSoundStartTick == 0.75;
    if (silent) {
        Check(valid && pcm.All(sample => sample == 0f) && blob.Payload.Length == ((rate + 1023) / 1024) * 4,
            $"RFIX12S 纯静音按块压缩且解码全零，{expectedRate} Hz，负载={blob.Payload?.Length} {error}");
        return;
    }
    float Peak(int start) => valid ? pcm.Skip(start).Take(rate / 50).Max(v => Math.Abs(v)) * 32768f : 0;
    float quiet = Peak(rate / 4), mixed = Peak(rate * 3 / 4), loud = Peak(rate * 3 / 4 - rate / 40);
    Check(valid && quiet >= 15 && quiet <= 30 && mixed >= 15 && mixed <= 30 && loud >= 2700 && loud <= 4300
        && pcm.Skip(rate / 2).Take(rate / 10).All(sample => sample == 0f),
        $"RFIX12W 加密回放保存再读保留轻敲和正常敲击，{expectedRate} Hz，PCM 峰值={quiet}/{mixed}/{loud} {error}");
}
static void CheckQuietLongRecording(bool compact) {
    const int sourceRate = 44100;
    int minutes = compact ? 18 : 9;
    int expectedRate = compact ? 8000 : 16000;
    // 持续低电平背景会让两档都产生 864 万样本。每块都写数据时超出 4 MiB，
    // 18 分钟原 WAV 还超过云端的 48 MiB 上限。轻敲分布在开头、中间、末尾。
    var wav = LongWav(minutes, sourceRate);
    var input = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(wav.AsSpan(44));
    for (int i = 0; i < input.Length; i++) input[i] = (short)((i / 100 % 2 == 0) ? 10 : -10);
    const int tapsPerSecond = 20;
    int[] tapSlots = Enumerable.Range(tapsPerSecond, tapsPerSecond)
        .Append(minutes * 30 * tapsPerSecond).Append((minutes * 60 - 1) * tapsPerSecond).ToArray();
    foreach (int slot in tapSlots) {
        int start = slot * (sourceRate / tapsPerSecond);
        for (int i = 0; i < 650; i++) {
            double tap = 25 * Math.Sin(i * 2 * Math.PI * 1100 / sourceRate) * Math.Exp(-i / 225.0);
            input[start + i] += (short)Math.Round(tap);
        }
    }
    string name = "quiet-long-" + minutes;
    var owner = StoppedRecording(name, wav);
    var op = new ReplaySaveOperation(owner.SnapshotForSave(), Root, "safe", false, true, compact, null);
    op.Start();
    if (!Wait(() => op.IsCompleted, timeoutSeconds: 90)) throw new TimeoutException(name);
    bool oldSync = Settings.CloudSyncOn;
    Settings.CloudSyncOn = true;
    SteamCloud.Body = null;
    try {
        bool uploaded = op.Success && CloudReplay.OnReplaySaved(op.SavedPath, op.WavPath, op.SavedReplay, op.SavedBytes);
        var loaded = op.Success ? ReplayReadOperation.Start(op.SavedPath).GetAwaiter().GetResult().Data : null;
        var blob = loaded?.KeybdAudio ?? default;
        bool decoded = KeybdAudioCodec.TryDecodeToSamples(blob, out var pcm, out int rate, out string error);
        var peaks = decoded && pcm.Length == rate * minutes * 60
            ? tapSlots.Select(slot => pcm.Skip(slot * (rate / tapsPerSecond)).Take(rate / 50)
                .Max(sample => Math.Abs(sample)) * 32768f).ToArray()
            : Array.Empty<float>();
        int preserved = peaks.Count(peak => peak > 15 && peak < 45);
        bool taps = rate == expectedRate && preserved == tapSlots.Length;
        bool sameBytes = SteamCloud.Body != null && SteamCloud.Body.SequenceEqual(File.ReadAllBytes(op.SavedPath));
        Check(taps && blob.Payload.Length <= 4 * 1024 * 1024 && op.WavPath == null && !op.AudioFailed
            && loaded.KeybdSoundHash == Hash(wav) && loaded.KeybdSoundStartTick == 0.75 && uploaded && sameBytes
            && SteamCloud.BodyName == "replays/" + Path.GetFileName(op.SavedPath),
            $"RFIX12L {minutes} 分钟持续底噪和轻敲保留原档内嵌并上传，采样率={rate}，轻敲={preserved}/{tapSlots.Length}，峰值={string.Join("/", peaks)}，负载={blob.Payload?.Length}，旁挂={op.WavPath != null}，上传={uploaded}，字节一致={sameBytes} {error}");
    } finally {
        Settings.CloudSyncOn = oldSync;
        SteamCloud.Body = null;
        SteamCloud.BodyName = null;
    }
}
static void CheckLongRecording(int minutes) {
    const int rate = 44100;
    byte[] audio = LongWav(minutes, rate);
    var owner = data = StoppedRecording("duration-" + minutes, audio);
    PendingSave = true;
    Patch_ConductorUpdate.Postfix();
    var op = owner.SaveOperation;
    // 两份长录音都超过 130 MB。保存超时时中止，避免后台作业影响下一条用例。
    if (!Wait(() => owner.SaveOperation == null, timeoutSeconds: 90))
        throw new TimeoutException($"RFIX04D timed out saving {minutes} minutes of audio");
    var saved = op?.Success == true ? DecodeSaved(op.SavedPath) : null;
    var loaded = new ReplayData { KeybdSoundFileName = saved?.Metadata.KeybdSoundFileName,
        KeybdSoundHash = saved?.Metadata.KeybdSoundHash, KeybdSoundStartTick = saved?.Metadata.KeybdSoundStartTick };
    HasKeybdSound = false;
    if (saved != null) ReplayManager.LoadSound(op.SavedPath, loaded);
    Check(saved != null && !op.AudioFailed && saved.KeyEvents[0].KeyCode == 65 && HasKeybdSound
        && loaded.KeybdSoundMemory != null && loaded.KeybdSoundMemory.SequenceEqual(audio)
        && loaded.KeybdSoundSourcePath == op.WavPath && loaded.KeybdSoundHash == Hash(audio),
        $"RFIX04D {minutes} 分钟 44.1 kHz 录音保存后可重载完整音轨，字节={audio.Length}，有声={HasKeybdSound}");
}
static void CheckSidecarPublication(byte[] audio){
    string folder = Directory.CreateDirectory(Path.Combine(Root, "published")).FullName;
    string backup = Path.Combine(folder, "backup");
    var owner = StoppedRecording("late", audio);
    string owned = owner.KeybdSoundStop.AudioPath;
    string candidate = Path.Combine(folder, "late.wav");
    byte[] other = (byte[])audio.Clone();
    other[44] ^= 1;
    bool attempted = false, replaced = false;
    BeforeNew = target => {
        if (Path.GetFileName(target) != "late.psprp" || !File.Exists(candidate)) return;
        attempted = true;
        try { File.WriteAllBytes(candidate, other); replaced = true; }
        catch (IOException) { } // Windows 可以在提交期间独占写权限。
    };
    try {
        var op = new ReplaySaveOperation(owner, folder, "safe", true, true, true, backup);
        op.Start();
        bool completed = Wait(() => op.IsCompleted);
        bool PairMatches(string directory) {
            var saved = DecodeSaved(Path.Combine(directory, Path.GetFileName(op.SavedPath)));
            string sidecar = Path.Combine(directory, saved.Metadata.KeybdSoundFileName);
            return !saved.KeybdAudio.HasData && saved.Metadata.KeybdSoundHash == Hash(audio)
                && Path.GetFileName(op.WavPath) == saved.Metadata.KeybdSoundFileName
                && File.Exists(sidecar) && File.ReadAllBytes(sidecar).SequenceEqual(audio);
        }
        Check(completed && attempted && op.Success && !op.AudioFailed && !op.BackupFailed
            && PairMatches(folder) && PairMatches(backup) && !File.Exists(owned)
            && (!replaced || (File.ReadAllBytes(candidate).SequenceEqual(other) && !File.Exists(Path.Combine(folder, "late.psprp")))),
            $"RFIX04P 主文件发布时替换 18 分钟 WAV，主副本均保留原录音，外部写入成功={replaced}");
    }
    finally { BeforeNew = null; }
}
static void CheckBackupRace(){
    string folder = Directory.CreateDirectory(Path.Combine(Root, "backup-race")).FullName;
    string backup = Path.Combine(folder, "backup");
    byte[] audio = Wav(9), other = Wav(2);
    audio[20] = 6; // 强制旁挂，另一条 RFIX04P 使用真实长录音。
    var owner = StoppedRecording("backup-race", audio);
    string backupWav = Path.Combine(backup, owner.KeybdSoundFileName);
    string backupBody = Path.Combine(backup, "backup-race.psprp");
    bool attempted = false, replaced = false;
    BeforeNew = target => {
        if (target != backupBody || !File.Exists(backupWav)) return;
        attempted = true;
        try { File.WriteAllBytes(backupWav, other); replaced = true; }
        catch (IOException) { }
    };
    try {
        var op = new ReplaySaveOperation(owner, folder, "safe", true, true, false, backup);
        op.Start();
        bool done = Wait(() => op.IsCompleted);
        bool backupSafe = replaced
            ? op.BackupFailed && !File.Exists(backupBody) && File.ReadAllBytes(backupWav).SequenceEqual(other)
            : !op.BackupFailed && File.Exists(backupBody) && File.ReadAllBytes(backupWav).SequenceEqual(audio)
                && DecodeSaved(backupBody).Metadata.KeybdSoundHash == Hash(audio);
        Check(done && attempted && op.Success && !op.AudioFailed && backupSafe
            && File.ReadAllBytes(op.WavPath).SequenceEqual(audio) && DecodeSaved(op.SavedPath).Metadata.KeybdSoundHash == Hash(audio),
            $"RFIX04B 备份发布时并发改写 WAV，主文件与原音匹配，备份无错配，改写成功={replaced}");
    }
    finally { BeforeNew = null; }
}
static void CheckMainWavDuringBackup(){
    string folder = Directory.CreateDirectory(Path.Combine(Root, "backup-main-race")).FullName;
    string backup = Path.Combine(folder, "backup");
    byte[] audio = Wav(7), other = Wav(3);
    audio[20] = 6; // 强制使用旁挂音轨。
    var owner = StoppedRecording("swap", audio);
    string original = owner.KeybdSoundStop.AudioPath;
    string candidate = Path.Combine(folder, "swap.wav");
    bool replaced = false, retainedUntilRetry = false;
    allowOpenWavReplacement = true;
    BeforeNew = target => {
        if (target == Path.Combine(backup, "swap_1.psprp"))
            retainedUntilRetry = File.Exists(original) && File.ReadAllBytes(original).SequenceEqual(audio);
        if (target != Path.Combine(backup, "swap.psprp")) return;
        File.WriteAllBytes(candidate, other);
        replaced = File.ReadAllBytes(candidate).SequenceEqual(other);
    };
    try {
        var op = new ReplaySaveOperation(owner, folder, "safe", true, true, false, backup);
        op.Start();
        bool done = Wait(() => op.IsCompleted);
        bool PairMatches(string directory) {
            string path = Path.Combine(directory, "swap_1.psprp");
            string sidecar = Path.Combine(directory, "swap_1.wav");
            if (!File.Exists(path) || !File.Exists(sidecar)) return false;
            var saved = DecodeSaved(path);
            return saved.Metadata.KeybdSoundFileName == "swap_1.wav" && saved.Metadata.KeybdSoundHash == Hash(audio)
                && File.ReadAllBytes(sidecar).SequenceEqual(audio);
        }
        Check(done && replaced && retainedUntilRetry && op.Success && !op.AudioFailed && !op.BackupFailed
            && op.SavedPath == Path.Combine(folder, "swap_1.psprp") && op.WavPath == Path.Combine(folder, "swap_1.wav")
            && PairMatches(folder) && PairMatches(backup) && File.ReadAllBytes(candidate).SequenceEqual(other)
            && !File.Exists(Path.Combine(folder, "swap.psprp")) && !File.Exists(Path.Combine(backup, "swap.psprp"))
            && !File.Exists(Path.Combine(backup, "swap.wav")) && !File.Exists(original),
            $"RFIX04M 写备份时主目录 WAV 被改写，保留外部文件并将回放和备份成对改名，改写={replaced}，原录音保留至重试={retainedUntilRetry}");
    }
    finally {
        BeforeNew = null;
        allowOpenWavReplacement = false;
    }
}
static void CheckRecordingDisabledBeforeSave(){
    var owner = data = StoppedRecording("restored-off", Wav(7));
    string source = owner.KeybdSoundStop.AudioPath;
    // 云端设置先停录再直接写入开关，F9 可能早于 AudioRecorder 的下一个 Update。
    PendingSave = true;
    is_recording = false;
    Settings.KeybdSoundRecordActive = false;
    int uploads = CloudReplay.Uploads;
    try {
        Patch_ConductorUpdate.Postfix();
        var op = owner.SaveOperation;
        bool done = Wait(() => owner.SaveOperation == null);
        var saved = op?.Success == true ? DecodeSaved(op.SavedPath) : null;
        Check(done && saved != null && !saved.KeybdAudio.HasData && op.WavPath == null
            && string.IsNullOrEmpty(saved.Metadata.KeybdSoundFileName) && string.IsNullOrEmpty(saved.Metadata.KeybdSoundHash)
            && double.IsNaN(saved.Metadata.KeybdSoundStartTick) && !File.Exists(source)
            && owner.KeybdSoundStop == null && CloudReplay.Uploads == uploads + 1
            && !op.SavedReplay.KeybdAudio.HasData && op.SavedReplay.KeybdSoundStop == null,
            $"RFIX01F 停录后配置关闭录音，同帧 F9 落盘及云同步均去掉麦克风音轨，嵌入={saved?.KeybdAudio.HasData}");
    }
    finally { Settings.KeybdSoundRecordActive = true; }
}
static byte[] EmbeddedWav() {
    const int rate = 44100;
    byte[] audio = new byte[44 + 180 * rate * 2];
    Array.Copy(Wav(1), audio, 44);
    BitConverter.GetBytes(audio.Length - 8).CopyTo(audio, 4);
    BitConverter.GetBytes(rate).CopyTo(audio, 24);
    BitConverter.GetBytes(rate * 2).CopyTo(audio, 28);
    BitConverter.GetBytes(audio.Length - 44).CopyTo(audio, 40);
    new Random(104729).NextBytes(audio.AsSpan(44));
    return audio;
}
static void CheckAudioQuota(byte[] audio, bool embedded = false){
    var owner = data = StoppedRecording(embedded ? "embedded" : "quota", audio);
    string owned = owner.KeybdSoundStop.AudioPath;
    int events = Saved.Count, uploads = CloudReplay.Uploads;
    writeLimit = 1024 * 1024;
    rejectedWrites = 0;
    PendingSave = true;
    Settings.KeybdSoundCompact = !embedded;
    debug_no_encryption = !embedded;
    try {
        Patch_ConductorUpdate.Postfix();
        var op = owner.SaveOperation;
        bool done = Wait(() => owner.SaveOperation == null);
        var saved = op?.Success == true ? (embedded ? DecodeEncrypted(op.SavedPath) : DecodeSaved(op.SavedPath)) : null;
        // 下一局起录时 AudioRecorder 会执行同一清理入口。
        bool retained = File.Exists(owned) && File.ReadAllBytes(owned).SequenceEqual(audio);
        var stop = owner.KeybdSoundStop;
        stop.DiscardUnclaimedAudio();
        bool cleanupWithinTimeout = Wait(() => !stop.IsDiscarding, timeoutSeconds: 30);
        // 即使超过测试时限，也必须等后台文件操作停下后才能返回并删除夹具目录。
        while (stop.IsDiscarding) Thread.Sleep(1);
        bool cleanupIdle = cleanupWithinTimeout && stop.AudioPath == null && !File.Exists(owned);
        Check(done && rejectedWrites == 2 && saved != null && saved.KeyEvents[0].KeyCode == 65
            && saved.HitSnapshots.Count == 1 && saved.CursorTrack.Count == 1 && !saved.KeybdAudio.HasData
            && string.IsNullOrEmpty(saved.Metadata.KeybdSoundFileName) && string.IsNullOrEmpty(saved.Metadata.KeybdSoundHash)
            && double.IsNaN(saved.Metadata.KeybdSoundStartTick) && op.WavPath == null && op.AudioFailed
            && LastMessage.Contains("note.keybdsoundfile_save_fail") && !PendingSave
            && Saved.Count == events + 1 && CloudReplay.Uploads == uploads + 1
            && op.Error.Contains(owned) && retained && cleanupIdle,
            (embedded ? "RFIX04E 3 分钟内嵌录音" : "RFIX04Q 18 分钟旁挂录音")
            + $"仅剩 1 MiB 时 F9 保住回放和原录音，警告一次，落盘={op?.Success}，写入被拒={rejectedWrites}");
    }
    finally { writeLimit = int.MaxValue; Settings.KeybdSoundCompact = false; debug_no_encryption = true; }
}
static Replay DecodeEncrypted(string path) => ReplayDecoder.Decode(ReplayCrypto.Decrypt(File.ReadAllBytes(path)));
static void CheckSourceReplaced() {
    var owner = StoppedRecording("owned", Wav(1));
    string owned = owner.KeybdSoundStop.AudioPath;
    byte[] other = Wav(5);
    string backup = Path.Combine(Root, "owned-backup");
    bool changed = false;
    BeforeNew = target => {
        if (target != Path.Combine(backup, "owned.psprp")) return;
        File.WriteAllBytes(owned, other);
        changed = File.ReadAllBytes(owned).SequenceEqual(other);
    };
    try {
        var op = new ReplaySaveOperation(owner, Root, "safe", true, true, false, backup);
        op.Start();
        bool done = Wait(() => op.IsCompleted);
        Check(done && op.Success && changed && File.Exists(owned) && File.ReadAllBytes(owned).SequenceEqual(other)
            && DecodeSaved(op.SavedPath).KeybdAudio.HasData && DecodeSaved(op.SavedPath).Metadata.KeybdSoundHash == Hash(Wav(1)),
            $"RFIX04S 成功后仅清理内容未变的录音源，外部改写={changed}，保留={File.Exists(owned)}");
    } finally { BeforeNew = null; }
}
static void CheckSilentCleanup(bool replaced) {
    var owner = data = StoppedRecording(replaced ? "silent-replaced" : "silent", Wav(1));
    string owned = owner.KeybdSoundStop.AudioPath;
    byte[] other = Wav(9);
    if (replaced) File.WriteAllBytes(owned, other);
    bool queued = SpectreState.SaveFile(without_sound: true);
    var op = owner.SaveOperation;
    bool done = Wait(() => owner.SaveOperation == null);
    var saved = op?.Success == true ? DecodeSaved(op.SavedPath) : null;
    bool sourceOk = replaced ? File.Exists(owned) && File.ReadAllBytes(owned).SequenceEqual(other) : !File.Exists(owned);
    Check(queued && done && saved != null && sourceOk && !op.AudioFailed && op.WavPath == null
        && !saved.KeybdAudio.HasData && string.IsNullOrEmpty(saved.Metadata.KeybdSoundFileName)
        && string.IsNullOrEmpty(saved.Metadata.KeybdSoundHash) && double.IsNaN(saved.Metadata.KeybdSoundStartTick),
        $"RFIX04N 主动无声保存仅清理本局录音，外部改写={replaced}，保留={File.Exists(owned)}，起点={saved?.Metadata.KeybdSoundStartTick}");
}
static void CheckEmbeddedCleanup() {
    byte[] audio = Wav(1);
    var owner = StoppedRecording("pre-embedded", audio);
    var blob = KeybdAudioCodec.Encode(audio, KeybdAudioCodec.QualityBalanced, out _);
    owner.KeybdAudio = blob;
    string original = owner.KeybdSoundStop.AudioPath;
    var op = new ReplaySaveOperation(owner, Root, "safe", true, true, false, null);
    op.Start();
    bool saved = Wait(() => op.IsCompleted) && op.Success && !File.Exists(original)
        && DecodeSaved(op.SavedPath).KeybdAudio.Payload.SequenceEqual(blob.Payload);
    var changed = StoppedRecording("pre-embedded-changed", audio);
    changed.KeybdAudio = blob;
    string path = changed.KeybdSoundStop.AudioPath;
    byte[] other = (byte[])audio.Clone();
    other[24] ^= 1; // 仅 WAV 头变化，PCM 指纹相同。
    ReplaceExternally(path, other);
    var again = new ReplaySaveOperation(changed, Root, "safe", true, true, false, null);
    again.Start();
    Check(Wait(() => again.IsCompleted) && again.Success && saved && File.Exists(path)
        && File.ReadAllBytes(path).SequenceEqual(other), "RFIX04I 已嵌入音轨只清理封头时的原件，换入文件完整保留");
}
static void CheckOversizedCleanup() {
    var owner = StoppedRecording("silent-large", Wav(3));
    string path = owner.KeybdSoundStop.AudioPath;
    long length = BoundedFile.MaxWaveBytes + 1L;
    using (var file = File.OpenWrite(path)) file.SetLength(length);
    bool checkedSize = false;
    OnDiscardRead = bytes => checkedSize = bytes == length;
    try {
        var op = new ReplaySaveOperation(owner, Root, "safe", true, false, false, null);
        op.Start();
        Check(Wait(() => op.IsCompleted) && op.Success && op.Error == null && checkedSize
            && new FileInfo(path).Length == length && !DecodeSaved(op.SavedPath).KeybdAudio.HasData,
            $"RFIX04U 无声保存按文件长度跳过超限的替换录音 success={op.Success} error={op.Error} cleanup={op.CleanupFailed} checked={checkedSize} exists={File.Exists(path)}");
    }
    finally { OnDiscardRead = null; }
}
static void CheckCleanupRetry() {
    var owner = StoppedRecording("locked-cleanup", Wav(2));
    var stopped = owner.KeybdSoundStop;
    string path = stopped.AudioPath;
    bool blocked = false;
    using (var file = File.OpenRead(path)) {
        try { owner.DiscardPendingRecording(); }
        catch (IOException) { blocked = true; }
    }
    var snapshot = owner.SnapshotForSave();
    bool retryable = blocked && owner.KeybdSoundStop == stopped && File.Exists(path)
        && snapshot.KeybdSoundStop == null && snapshot.KeybdSoundFileName == null && snapshot.KeybdSoundHash == null;
    owner.DiscardPendingRecording();
    Check(retryable && owner.KeybdSoundStop == null && !File.Exists(path),
        "RFIX05K 清理被占用后可重试，保存快照不会重新认领已关闭的录音");
}
static void CheckCleanupCollision() {
    var owner = StoppedRecording("discard-restore", Wav(2));
    string path = owner.KeybdSoundStop.AudioPath;
    byte[] first = File.ReadAllBytes(path), second = Wav(9);
    File.WriteAllBytes(path, Wav(7));
    string held = null;
    BeforeWavRestore = (p, h) => { held = h; File.WriteAllBytes(p, second); };
    string detail = null;
    try { owner.DiscardPendingRecording(); }
    catch (IOException ex) { detail = ex.Message; }
    finally { BeforeWavRestore = null; }
    Check(held != null && detail?.Contains(held) == true
        && owner.KeybdSoundStop.AudioPath == held && File.ReadAllBytes(held).SequenceEqual(Wav(7))
        && File.ReadAllBytes(path).SequenceEqual(second),
        $"RFIX05C 恢复时原路径被抢占，报告可找回的 WAV 并保留录音归属 held={held} detail={detail} audioPath={owner.KeybdSoundStop?.AudioPath} pathExists={File.Exists(path)}");
}
static void CheckDeferredDiscard() {
    var owner = StoppedRecording("long-discard", LongWav(2));
    var stop = owner.KeybdSoundStop;
    string path = stop.AudioPath;
    int readThread = 0;
    OnDiscardRead = _ => readThread = Thread.CurrentThread.ManagedThreadId;
    try {
        owner.DiscardPendingRecording();
        Check(Wait(() => stop.AudioPath == null) && !File.Exists(path) && readThread != 0 && readThread != MainId,
            $"RFIX05A 关闭长录音后在后台核对和清理 WAV path={stop.AudioPath} exists={File.Exists(path)} thread={readThread} main={MainId}");
    }
    finally { OnDiscardRead = null; }
}
static void CheckSaveCleanupFailure() {
    var owner = StoppedRecording("save-cleanup", Wav(2));
    var stopped = owner.KeybdSoundStop;
    stopped.SaveQueued = true;
    string path = stopped.AudioPath;
    byte[] second = Wav(11);
    BeforeNew = target => {
        if (Path.GetFileName(target) == "save-cleanup.psprp") File.WriteAllBytes(path, second);
    };
    try {
        var op = new ReplaySaveOperation(owner, Root, "safe", true, true, false, null);
        op.Start();
        bool done = Wait(() => op.IsCompleted);
        op.AllowRetry();
        Check(done && op.Success && op.CleanupFailed && !stopped.SaveQueued
            && File.ReadAllBytes(path).SequenceEqual(second),
            $"RFIX05S 回放已保存但录音清理失败时保留文件并允许后续重试 success={op.Success} cleanup={op.CleanupFailed} queued={stopped.SaveQueued}");
    }
    finally { BeforeNew = null; }
}
static void CheckCancelAfterCollision() {
    string folder = Directory.CreateDirectory(Path.Combine(Root, "cancel-collision")).FullName;
    byte[] audio = Wav(4); audio[20] = 6;
    var owner = StoppedRecording("cancel-collision", audio);
    var op = new ReplaySaveOperation(owner, folder, "safe", true, true, false, null);
    bool collision = false;
    BeforeNew = target => {
        if (Path.GetFileName(target) == "cancel-collision.wav") {
            File.WriteAllBytes(target, Wav(12));
            collision = true;
        }
    };
    OnCollision = () => op.TryCancel();
    try {
        op.Start();
        Check(Wait(() => op.IsCompleted) && collision && op.IsCanceled && !op.Success
            && !File.Exists(Path.Combine(folder, "cancel-collision.psprp")),
            $"RFIX04V 旁挂文件首个候选冲突后仍可取消保存重试 collision={collision} canceled={op.IsCanceled} success={op.Success}");
    }
    finally { BeforeNew = null; OnCollision = null; }
}
static void CheckBodyRace(bool afterEvent) {
    string name = afterEvent ? "event-body" : "backup-body";
    string folder = Directory.CreateDirectory(Path.Combine(Root, name)).FullName;
    string backup = Path.Combine(folder, "backup", name + ".sprp");
    string primary = Path.Combine(folder, name + ".sprp");
    string loaderPath = SpectreReplay.Main.Loader.Path;
    var owner = data = StoppedRecording(name, Wav(5));
    var alternative = NewData(name);
    alternative.KeyEvents[0].KeyCode = 66;
    byte[] other = ReplayCrypto.EncryptCore(ReplayEncoder.Encode(ReplayDecoder.FromReplayData(alternative)));
    bool replaced = false;
    void ReplaceBody(string path) {
        ReplaceExternally(path, other);
        replaced = File.ReadAllBytes(path).SequenceEqual(other);
    }
    int events = Saved.Count;
    Settings.SavePath = SpectreReplay.Main.Loader.Path = folder;
    Settings.CloudSyncOn = Settings.Backup = PendingSave = true;
    debug_no_encryption = false;
    SteamCloud.Body = null;
    if (afterEvent) AfterSaved = ReplaceBody;
    else BeforeNew = target => { if (target == backup) ReplaceBody(primary); };
    try {
        Patch_ConductorUpdate.Postfix();
        var op = owner.SaveOperation;
        bool done = Wait(() => owner.SaveOperation == null);
        bool success = done && op?.Success == true && !op.BackupFailed && replaced
            && Saved.Count == events + 1 && Saved.Last() == op.SavedPath
            && File.ReadAllBytes(primary).SequenceEqual(other);
        if (afterEvent) {
            Check(success && SteamCloud.Body == null && DecodeEncrypted(backup).KeyEvents[0].KeyCode == 65,
                $"RFIX04C 保存事件内主文件被换入时云端拒绝上传，外部写入={replaced}，上传={SteamCloud.Body != null}");
        } else {
            string copy = Path.Combine(folder, "backup", Path.GetFileName(op.SavedPath));
            Check(success && op.SavedPath != primary && DecodeEncrypted(op.SavedPath).KeyEvents[0].KeyCode == 65
                && File.ReadAllBytes(copy).SequenceEqual(File.ReadAllBytes(op.SavedPath)) && !File.Exists(backup)
                && SteamCloud.Body != null && SteamCloud.Body.SequenceEqual(File.ReadAllBytes(copy))
                && SteamCloud.BodyName == "replays/" + Path.GetFileName(copy),
                $"RFIX04T 备份期间主回放被替换，改名重试后本地、备份和云端均为原回放，外部写入={replaced}");
        }
    } finally {
        BeforeNew = AfterSaved = null;
        Settings.SavePath = Root;
        SpectreReplay.Main.Loader.Path = loaderPath;
        Settings.CloudSyncOn = Settings.Backup = PendingSave = false;
        debug_no_encryption = true;
    }
}
static void CheckLegacyOffset(){
    var replay = ReplayDecoder.FromReplayData(NewData("legacy"));
    replay.KeybdPrefs = new KeybdPrefs { HasOffset = true, OffsetMs = 200 };
    byte[] raw = ReplayCompression.Decompress(ReplayEncoder.Encode(replay));
    int at = Array.FindIndex(Enumerable.Range(0, raw.Length - 20).ToArray(),
        i => BitConverter.ToUInt64(raw, i) == ReplayConstants.MagicKeybdPrefs);
    bool oldReader = at >= 0 && BitConverter.ToInt32(raw, at + 8) == 1 && BitConverter.ToInt32(raw, at + 17) == -200;
    // 手工写入旧版的正游标修正值，避免编码器和解码器同向写错却仍能往返。
    BitConverter.GetBytes(200).CopyTo(raw, at + 17);
    var loaded = ReplayDecoder.Decode(ReplayCompression.Compress(raw));
    byte[] saved = ReplayCompression.Decompress(ReplayEncoder.Encode(loaded));
    Check(oldReader && loaded.KeybdPrefs.OffsetMs == -200 && loaded.KeybdPrefs.CursorOffsetMs(0, 0) == 200
        && BitConverter.ToInt32(saved, at + 17) == 200, "RFIX10R 旧版正游标保持提前，新版正延迟也能被旧版正确读取");
}
static void CheckBackupCollision(){
    string backup = Path.Combine(Root, "backup");
    Directory.CreateDirectory(backup);
    string prior = Path.Combine(backup, "unique.psprp");
    byte[] original = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(NewData("unique")));
    File.WriteAllBytes(prior, original);
    string otherWav = Path.Combine(backup, "unique_1.wav");
    File.WriteAllBytes(otherWav, Wav(2));
    var fresh = NewData("unique");
    fresh.KeyEvents[0].KeyCode = 66;
    // 合法哈希但不支持嵌入的 WAV，走实际旁挂分支。
    byte[] sidecar = Wav(3);
    sidecar[20] = 6;
    fresh.KeybdSoundFileName = "unique.wav";
    fresh.KeybdSoundHash = Hash(sidecar);
    fresh.KeybdSoundMemory = sidecar;
    var op = new ReplaySaveOperation(fresh, Root, "safe", true, true, false, backup);
    op.Start();
    Wait(() => op.IsCompleted);
    string copy = Path.Combine(backup, "unique_2.psprp");
    Check(op.Success && !op.BackupFailed && File.Exists(copy) && File.ReadAllBytes(prior).SequenceEqual(original)
        && DecodeSaved(prior).KeyEvents[0].KeyCode == 65 && DecodeSaved(copy).KeyEvents[0].KeyCode == 66
        && File.ReadAllBytes(copy).SequenceEqual(File.ReadAllBytes(op.SavedPath))
        && DecodeSaved(copy).Metadata.KeybdSoundFileName == "unique_2.wav"
        && File.ReadAllBytes(otherWav).SequenceEqual(Wav(2)) && File.ReadAllBytes(op.WavPath).SequenceEqual(sidecar)
        && File.ReadAllBytes(Path.Combine(backup, "unique_2.wav")).SequenceEqual(sidecar),
        "RFIX04 仅备份目录有同名回放和 WAV 时保留两者，主文件和备份共用新后缀");
}
static void CheckReplacedRecording(bool cancel) {
    var owner = data = StoppedRecording(cancel ? "cancel-changed" : "off-changed", Wav(1));
    string source = owner.KeybdSoundStop.AudioPath;
    byte[] other = Wav(7);
    ReplaceExternally(source, other);
    int events = Saved.Count;
    PendingSave = true;
    Settings.KeybdSoundRecordActive = cancel;
    try {
        if (cancel) Patch_CancelSaveKey.Postfix();
        else Patch_ConductorUpdate.Postfix();
        bool completed = Wait(() => owner.SaveOperation == null);
        Check(completed && !PendingSave && File.Exists(source) && File.ReadAllBytes(source).SequenceEqual(other)
            && (cancel ? Saved.Count == events : Saved.Count == events + 1 && !DecodeSaved(Saved.Last()).KeybdAudio.HasData),
            $"RFIX05R 停录后保留外部换入的文件，取消={cancel}，保留={File.Exists(source)}");
    }
    finally { Settings.KeybdSoundRecordActive = true; }
}
static void CheckAbandonedAudio(){
    foreach (bool sealFirst in new[] { false, true }) {
        string raw = Path.Combine(Root, "abandoned.wav");
        File.WriteAllBytes(raw, Wav(1));
        var stop = new RecordingStop();
        data = NewData("abandoned");
        data.KeybdSoundStop = stop;
        if (sealFirst) stop.PreserveAudio(raw);
        PendingSave = LateSaveMode = is_recording = true;
        Patch_CancelSaveKey.Postfix();
        if (!sealFirst) stop.PreserveAudio(raw);
        stop.Complete("done");
        Check(!PendingSave && !LateSaveMode && !is_recording && stop.AudioPath == null
            && Directory.GetFiles(Root, "abandoned.wav*").Length == 0,
            "RFIX05 放弃未认领录音后没有临时文件，先封头=" + sealFirst);
    }
}
public static int Main(string[] args){
 if (args.Length == 2 && args[1] == "interrupt-edit") {
     InterruptPreferenceEdit(args[0]);
     return 1;
 }
 try{Console.OutputEncoding=Encoding.UTF8;RootOverride=args[0];var result=Run();foreach(var line in result.Where(s=>s.StartsWith("✗")))Console.WriteLine(line);
  return Application.QuitAccepted&&result.All(s=>!s.StartsWith("✗"))?0:1;}
 catch(Exception ex){Console.WriteLine(ex);return 1;}}
public static string[] Run(){
 // 退出子进程的文件要留给父进程解码。进程内测试自行回收长录音和备份，包括断言失败时。
 if (RootOverride != null) {
     Root = Directory.CreateDirectory(RootOverride).FullName;
     return RunCases();
 }
 var scratch = Directory.CreateTempSubdirectory("ShippingReplay-");
 Root = scratch.FullName;
 try { return RunCases(); }
 finally { scratch.Delete(recursive: true); }
}
static string[] RunCases(){
 Settings.SavePath=Root;SpectreState.debug_no_encryption=true;
 CheckCancellation();
 CheckPreferences(true);
 CheckPreferences(false);
 CheckConcurrentEdit(true);
 CheckConcurrentEdit(false);
 CheckConcurrentEdit(true, openReader: true);
 CheckConcurrentEdit(false, openReader: true);
 CheckConcurrentSidecar();
 CheckRecordingDisabledBeforeSave();
 if (RootOverride == null) {
     CheckConcurrentEdit(true, atReplace: true);
     CheckConcurrentEdit(false, atReplace: true);
     CheckReplacedRecording(true);
     CheckReplacedRecording(false);
     CheckEventClockJitter();
     CheckLegacyPreferenceTrack();
     CheckPreferenceBudget(replace: false);
     CheckPreferenceBudget(replace: true);
     foreach (bool compact in new[] { false, true }) {
         CheckQuietRecording(compact, silent: false);
         CheckQuietRecording(compact, silent: true);
         CheckQuietLongRecording(compact);
     }
     CheckBlockedPreferenceBackup();
     CheckReadOnlyEdit(true);
     CheckReadOnlyEdit(false);
     CheckEditWithBackupReader();
     CheckBusyBackupRetry();
     CheckRollbackBlocked(false);
     CheckRollbackBlocked(true);
     CheckBackupRace();
     CheckMainWavDuringBackup();
     byte[] longAudio = LongWav();
     CheckLockedPublication(longAudio);
     CheckSidecarPublication(longAudio);
     CheckAudioQuota(longAudio);
     CheckAudioQuota(EmbeddedWav(), embedded: true);
     CheckSourceReplaced();
     CheckSilentCleanup(false);
     CheckSilentCleanup(true);
     CheckEmbeddedCleanup();
     CheckOversizedCleanup();
     CheckCleanupRetry();
     CheckCleanupCollision();
     CheckSaveCleanupFailure();
     CheckCancelAfterCollision();
     CheckDeferredDiscard();
     CheckBodyRace(false);
     CheckBodyRace(true);
     CheckLongRecording(25);
     CheckLongRecording(26);
 }
 CheckLegacyOffset();
 CheckBackupCollision();
 CheckAbandonedAudio();
 var normal=NewData("normal");Saved.Clear();SpectreState.SaveFile(savedData:normal);var op=normal.SaveOperation;
 Wait(()=>Saved.Count==1);
 Check(Saved.Count==1&&Saved[0]==Path.GetFullPath(Path.Combine(Root,"normal.psprp"))&&File.Exists(Saved[0]),"F12 正常保存事件给出实际完整路径与格式后缀");
 Check(op!=null&&op.IsCompleted&&op.WorkerThreadId!=MainId&&EventThreads.All(t=>t==MainId),"F21 容器/键音编码与原子写盘在后台，结果仅主线程发布");
 Saved.Clear();EventThreads.Clear();var retry=NewData("invalid:name");SpectreState.SaveFile(savedData:retry);Wait(()=>Saved.Count==1);
 Check(Saved.Count==1&&Saved[0].EndsWith(".psprp",StringComparison.Ordinal)&&File.Exists(Saved[0])&&Path.GetFileName(Saved[0]).StartsWith("safe",StringComparison.Ordinal),"F12 非法名称失败后只发布安全重试的实际路径");
 Saved.Clear();EventThreads.Clear();
 var collisionFirst=NewData("same-name");collisionFirst.KeyEvents[0].KeyCode=65;collisionFirst.HitSnapshots[0].CurrentFloorID=1;
 SpectreState.SaveFile(savedData:collisionFirst);var collisionFirstOp=collisionFirst.SaveOperation;Wait(()=>collisionFirstOp.IsCompleted);GameObject.TickAll();
 var collisionSecond=NewData("same-name");collisionSecond.KeyEvents[0].KeyCode=66;collisionSecond.HitSnapshots[0].CurrentFloorID=2;
 SpectreState.SaveFile(savedData:collisionSecond);var collisionSecondOp=collisionSecond.SaveOperation;Wait(()=>collisionSecondOp.IsCompleted);GameObject.TickAll();
 Replay collisionFirstReplay=DecodeSaved(collisionFirstOp.SavedPath),collisionSecondReplay=DecodeSaved(collisionSecondOp.SavedPath);
 Check(collisionFirstOp.Success&&collisionSecondOp.Success&&collisionFirstOp.SavedPath!=collisionSecondOp.SavedPath
  &&File.Exists(collisionFirstOp.SavedPath)&&File.Exists(collisionSecondOp.SavedPath)
  &&collisionFirstReplay.KeyEvents[0].KeyCode==65&&collisionFirstReplay.HitSnapshots[0].CurrentFloorID==1
  &&collisionSecondReplay.KeyEvents[0].KeyCode==66&&collisionSecondReplay.HitSnapshots[0].CurrentFloorID==2,
  "F32 same replay filename preserves both snapshots and publishes the suffixed path without replacing the first");
 Saved.Clear();EventThreads.Clear();byte[] first=Wav(1),next=Wav(2);string tmp=Path.Combine(Root,"tmp.wav");File.WriteAllBytes(tmp,first);
 var rec=new Recorder{currentFilePath=tmp,Expected=Hash(first)};var audio=NewData("audio");audio.KeybdSoundFileName="audio.wav";audio.KeybdSoundHash=Hash(first);audio.KeybdSoundStop=rec.LastStop;
 bool accepted=SpectreState.SaveFile(savedData:audio);audio.KeyEvents[0].KeyCode=66;audio.HitSnapshots[0].CurrentFloorID=9;audio.CursorTrack[0].X=0.9f;audio.Reset();rec.Seal();
 bool owned=rec.LastStop.AudioPath!=null&&File.Exists(rec.LastStop.AudioPath)&&!File.Exists(tmp);
 rec.Publish();rec.Publish();File.WriteAllBytes(tmp,next);Wait(()=>Saved.Count==1);Replay saved=Saved.Count==1?DecodeSaved(Saved[0]):null;
 Check(accepted&&owned&&saved!=null&&saved.KeybdAudio.HasData&&File.ReadAllBytes(tmp).SequenceEqual(next),"F21 封头后独占WAV、立即下一局写tmp不串音不误删，重复停止只保存一次");
 Check(saved!=null&&saved.KeyEvents.Count==1&&saved.KeyEvents[0].KeyCode==65&&saved.HitSnapshots[0].CurrentFloorID==1&&saved.CursorTrack[0].X==0.5f,"F21 排队后元素修改/Reset不污染独立保存快照");
 string blocked=Path.Combine(Root,"blocked");File.WriteAllBytes(blocked,new byte[]{1});string failedTmp=Path.Combine(Root,"failed.wav");File.WriteAllBytes(failedTmp,first);
 var failedRec=new Recorder{currentFilePath=failedTmp,Expected=Hash(first)};failedRec.Seal();failedRec.Publish();var failed=NewData("failed");failed.KeybdSoundFileName="failed.wav";failed.KeybdSoundHash=Hash(first);failed.KeybdSoundStop=failedRec.LastStop;
 int before=Saved.Count;SpectreState.SaveFile(savedData:failed,saveDirectory:blocked);var failedOp=failed.SaveOperation;Wait(()=>failedOp==null||failedOp.IsCompleted);GameObject.TickAll();
 Check(failedOp!=null&&!failedOp.Success&&Saved.Count==before&&File.Exists(failedRec.LastStop.AudioPath),"F21 主文件与安全重试均失败时不报成功，保留本局独占音频可重试");
 SpectreState.SaveFile(savedData:failed);Wait(()=>Saved.Count==before+1);
 Check(Saved.Count==before+1&&DecodeSaved(Saved.Last()).KeybdAudio.HasData,"F21 最终失败后仍可再次保存本局音频");
 for(int caller=0;caller<4;caller++){
  Settings.SavePath=blocked;Settings.DontSaveWhenMiss=caller==2;
  var owner=NewData("retry-caller"+caller);SpectreState.data=owner;SpectreState.PendingSave=true;SpectreState.is_recording=true;
  int count=Saved.Count;
  if(caller==0)Patch_ConductorUpdate.Postfix();else if(caller<3)Patch_OnLandOnPortal.Postfix(scrController.instance,(Portal)1,"");else Patch_Fail2Action.Postfix(scrController.instance);
  var rejected=owner.SaveOperation;bool keptQueued=SpectreState.PendingSave;
  Wait(()=>owner.SaveOperation==null);
  Check(keptQueued&&rejected!=null&&rejected.IsCompleted&&!rejected.Success&&SpectreState.PendingSave&&Saved.Count==count,
   "F21R 请求排队和两次写盘失败均保留待保存，真实调用方 "+caller);
  Settings.SavePath=Root;Patch_ConductorUpdate.Postfix();Wait(()=>owner.SaveOperation==null);
  Check(Saved.Count==count+1&&!SpectreState.PendingSave&&File.Exists(Saved.Last()),
   "F21R 修正目录后保存热键可重试，成功完成才清待保存，真实调用方 "+caller);
 }
 Settings.DontSaveWhenMiss=false;
 for(int reset=0;reset<2;reset++){
  var owner=NewData("late-owner"+reset);SpectreState.data=owner;SpectreState.PendingSave=true;
  SpectreState.SaveFile();var late=owner.SaveOperation;
  if(reset==0)SpectreState.data=NewData("next-owner");else owner.Reset();
  SpectreState.PendingSave=true;Wait(()=>late.IsCompleted);GameObject.TickAll();
  Check(late.Success&&SpectreState.PendingSave,"F21R 旧完成不清新会话待保存，替换或原地Reset "+reset);
 }
 var canceled=NewData("canceled-pending");SpectreState.data=canceled;Settings.SavePath=blocked;SpectreState.PendingSave=true;
 SpectreState.SaveFile();var canceledOp=canceled.SaveOperation;SpectreState.PendingSave=false;
 Wait(()=>canceledOp.IsCompleted);GameObject.TickAll();
 Check(!canceledOp.Success&&!SpectreState.PendingSave,"F21R 失败完成不重新开启用户取消的待保存");Settings.SavePath=Root;
 Saved.Clear();EventThreads.Clear();var unloaded=NewData("unloaded");SpectreState.SaveFile(savedData:unloaded);var unloadedOp=unloaded.SaveOperation;
 MainThread.Installed=false;Reenter=true;unloaded.Reset();Wait(()=>Saved.Count==1);GameObject.TickAll();GameObject.TickAll();
 Check(unloadedOp!=null&&unloadedOp.Success&&Saved.Count==1&&EventThreads.Single()==MainId,"F21 模拟卸载主调度泵/会话Reset后，独立观察器完成已接受保存且事件一次");
 string a=Path.Combine(Root,"A"),b=Path.Combine(Root,"B");Directory.CreateDirectory(a);Directory.CreateDirectory(b);File.WriteAllBytes(Path.Combine(a,"old.wav"),first);File.WriteAllBytes(Path.Combine(b,"old.wav"),next);
 var loaded=NewData("old");loaded.KeybdSoundFileName="old.wav";loaded.KeybdSoundHash=Hash(first);ReplayManager.LoadSound(Path.Combine(a,"old.sprp"),loaded);var snap=loaded.SnapshotForSave();loaded.Reset();Settings.SavePath=b;
 bool exported=ReplayManager.ExportKeybdSound(snap,out string exportedPath,out _);
 Check(exported&&File.ReadAllBytes(exportedPath).SequenceEqual(first),"F14 SavePath变更及原会话Reset后，Snapshot仍从已验证来源导出旧WAV而非同名错音频");
 snap.KeybdSoundMemory=null;bool fallback=ReplayManager.ExportKeybdSound(snap,out string fallbackPath,out _);
 Check(fallback&&File.ReadAllBytes(fallbackPath).SequenceEqual(first),"F14 缓存失效仍从已验证原路径读取并校验，不从新目录猜同名音频");
 var invalid=NewData("bad");invalid.KeybdSoundFileName="old.wav";invalid.KeybdSoundHash="bad";invalid.KeybdSoundMemory=first;ReplayManager.LoadSound(Path.Combine(a,"bad.sprp"),invalid);
 Check(invalid.KeybdSoundMemory==null&&!SpectreState.HasKeybdSound,"F14 哈希失败清理旧来源，不把上个会话音频留给导出");
 SpectreReplay.Main.InstallQuitHook();SpectreReplay.Main.InstallQuitHook();Saved.Clear();EventThreads.Clear();SpectreState.debug_no_encryption=false;Settings.SavePath=Root;
 int cloudBefore=CloudReplay.Uploads;
 string quitWav=Path.Combine(Root,"quit-source.wav");File.WriteAllBytes(quitWav,first);
 var quitRecorder=new Recorder{currentFilePath=quitWav,Expected=Hash(first)};
 var quitAudio=NewData("quit-audio");quitAudio.KeybdSoundFileName="quit-audio.wav";quitAudio.KeybdSoundHash=Hash(first);quitAudio.KeybdSoundStop=quitRecorder.LastStop;
 bool quitAcceptedRequest=SpectreState.SaveFile(savedData:quitAudio);var quitAudioOperation=quitAudio.SaveOperation;
 var quitNormal=NewData("quit-normal");
 object saveLock=typeof(ReplaySaveOperation).GetField("SaveLock",BindingFlags.Static|BindingFlags.NonPublic).GetValue(null);
 bool deferred;
  ReplaySaveOperation quitNormalOperation;
  lock(saveLock){SpectreState.SaveFile(savedData:quitNormal);quitNormalOperation=quitNormal.SaveOperation;Application.Quit();Application.Quit();
  deferred=quitAcceptedRequest&&!Application.QuitAccepted&&Application.QuitRequests==2&&ReplaySaveOperation.HasPendingSaves;}
 Wait(()=>quitNormal.SaveOperation==null);
 deferred&=!Application.QuitAccepted&&Application.QuitRequests==2&&ReplaySaveOperation.HasPendingSaves&&Saved.Count==1;
 quitRecorder.Seal();quitRecorder.Publish();Wait(()=>Application.QuitAccepted);
 bool quitFinished=deferred&&Application.QuitAccepted&&Application.QuitRequests==3&&Application.QuitHandlerCalls==3
  &&Saved.Count==2&&CloudReplay.Uploads==cloudBefore+2&&!ReplaySaveOperation.HasPendingSaves
   &&quitNormalOperation.SavedReplay.FileName==Path.GetFileNameWithoutExtension(quitNormalOperation.SavedPath)
   &&quitAudioOperation.SavedReplay.FileName==Path.GetFileNameWithoutExtension(quitAudioOperation.SavedPath)
   &&quitAudioOperation.SavedReplay.KeybdSoundFileName=="quit-audio.wav"
  &&File.Exists(Path.Combine(Root,"quit-normal.sprp"))
  &&ReplayDecoder.Decode(ReplayCrypto.Decrypt(File.ReadAllBytes(Path.Combine(Root,"quit-audio.sprp")))).KeybdAudio.HasData;
 Check(quitFinished,
  "F28 退出等待排队写盘及录音封头，完成事件/云入口后仅重试退出一次，重复装配不重复订阅"
  +(quitFinished?"":$" (deferred={deferred}, quit={Application.QuitAccepted}, requests={Application.QuitRequests}, handlers={Application.QuitHandlerCalls}, saved={Saved.Count}, cloud={CloudReplay.Uploads-cloudBefore}, pending={ReplaySaveOperation.HasPendingSaves}, normal={File.Exists(Path.Combine(Root,"quit-normal.sprp"))}, audio={quitAudioOperation.SavedPath}, audioFailed={quitAudioOperation.AudioFailed}, error={quitAudioOperation.Error})"));
 Application.Reset();GameObject.FailCreate=true;bool queuedFailure=SpectreState.SaveFile(savedData:NewData("queue-failed"));GameObject.FailCreate=false;
 Application.Quit();
 Check(!queuedFailure&&!ReplaySaveOperation.HasPendingSaves&&Application.QuitAccepted,
  "F28 保存排队失败释放退出凭据，不让退出永久等待无法启动的任务");
 Application.Reset();
 var manualQuit=new ReplaySaveOperation(NewData("manual-quit"),Root,"safe",false,false,false,null);
 manualQuit.Accept();Application.Quit();manualQuit.Release();
 Application.Quit(); // 主动重试已经过其它退出处理器；旧自动重试不能再弹一次退出确认。
 int manualRequests=Application.QuitRequests;GameObject.TickAll();
 bool noStaleQuit=Application.QuitRequests==manualRequests;
 manualQuit.Accept();Application.Quit();manualQuit.Release();Application.Quit();
 var nextQuit=new ReplaySaveOperation(NewData("next-quit"),Root,"safe",false,false,false,null);
 nextQuit.Accept();Application.Quit();GameObject.TickAll();bool singleWaiter=GameObject.PendingQuitCount==1;nextQuit.Release();
 int nextRequests=Application.QuitRequests;GameObject.TickAll();
 Check(noStaleQuit&&singleWaiter&&Application.QuitRequests==nextRequests+1&&Application.QuitAccepted,
  "F29 主动退出取代待办自动重试，旧等待器不能在新一轮退出请求中复活");
 return Lines.ToArray();}
}
namespace SpectreReplay{
static class Settings{public static string SavePath;public static bool CloudSyncOn,KeybdSoundCompact,Backup,DontSaveWhenAuto,DontSaveWhenMiss,CompleteSave,LateSave;public static bool AutoSave=true,FailSave=true,KeybdSoundRecordActive=true;public static int KeybdSoundVolume=10,MicrophoneOffset;}
static class Main {
    public static LoaderStub Loader = new();
    internal static void InstallQuitHook() { __QUIT_HOOK__ }
}
class LoaderStub { public string Path = System.IO.Path.GetTempPath(); }
static class MainThread{public static bool Installed=true;public static bool IsMainThread=>Thread.CurrentThread.ManagedThreadId==Fixture.MainId;public static void Run(Action a){if(Installed)a();}}
static class LocalizationManager{public static string GetLocalizedText(string s)=>s;}
static class SpectrePatchHub{public static void EnsureApplied(string s,params Type[] t){}public static void ForceRebuild(Type t){}}
class Patch_Hit{}class Patch_UpdateInputConsumeAsync{}class Patch_PlayerControlUpdate{}class Patch_Won_Update{}
static class SpectreState{public static ReplayData data;public static bool EmptySaveBlocked,DebugMode,debug_skip_Verification,debug_no_encryption,HasKeybdSound,PendingSave,LateSaveMode,is_recording,is_playing;
 public static void Record_kbdstate() { }
 public static int save_button, cancel_save_button;public static int[] HitMarginCounts=new int[1];
 public static class PlayActions{public static void StopRecording(){is_recording=false;}public static void StopPlaying(){is_playing=false;}}
 static int name;static string CreateFileName(bool safe_mode=false)=>(safe_mode?"safe":"name")+(++name);internal static void NotifySaveSkipped(string a,string b){}
 public enum NotifType { Info, Warning }
 public static string LastMessage;
 internal static void TriggerMessage(string s, NotifType type = NotifType.Info) => LastMessage = s;
 __STATE__
}
__CALLERS__
enum States{Fail=5,Fail2=6,Won=7}enum Portal{Exit=1}
class scrController{public static scrController instance=new();public Machine stateMachine=new();public sealed class Machine{public object GetState()=>States.Won;}}
static class Input{public static bool GetKeyDown(int key)=>true;}
static class ManualSaveHotkey{public static bool TryConsume()=>true;}
static class HitMarginCompat{public static int FailCount(int[] counts)=>0;}
static class RDC{public static bool auto;}
static class SceneManager{public static Scene GetActiveScene()=>new();public sealed class Scene{public string name="scene";}}
 class Recorder{public Thread initThread,processingThread;public bool processingFailed;public object bufferLock=new(),hashLock=new();public FileStream fileStream;public List<byte> wavDataBuffer=new();public HashAlgorithm hashAlgorithm;
 public RecordingStop LastStop=new();public string finalizedHash,currentFilePath,Expected;void CloseFileStreamQuietly(){}string FinalizeWavFile()=>Expected;
 __FINALIZE__
 public void Seal()=>FinalizeRecording();public void Publish()=>LastStop.Complete(finalizedHash);}
static class AudioRecorder{
 public static bool VerifyAudioData(byte[] w,string h)=>w!=null&&w.Length>44&&Fixture.Hash(w)==h;
 public static bool IsAudioDataHashMatch(byte[] w, string h) => VerifyAudioData(w, h);
}
static class WavLoader{public static AudioClip LoadFromMemory(byte[] w,string n)=>new();public static void ReplaceLoadedClip(AudioClip c){}}
}
namespace SpectreReplay.API{static class SpectreAPI{public static void RaiseReplaySaved(string p){Fixture.Saved.Add(p);Fixture.EventThreads.Add(Thread.CurrentThread.ManagedThreadId);Fixture.AfterSaved?.Invoke(p);if(Fixture.Reenter){Fixture.Reenter=false;GameObject.TickAll();}}}}
namespace SpectreReplay.Features.Cloud {
    static class CloudReplay {
        public static int Uploads;
        internal const int MaxWavBytes = 48 * 1024 * 1024;
        static void InvalidateStats() { }
        __CLOUD__
    }
    static class SteamCloud {
        public const long MaxFileBytes = 100 * 1024 * 1024;
        public const string RemoteReplayDir = "replays";
        public static bool Ready => true;
        public static byte[] Body;
        public static string BodyName;
        public static bool Exists(string path, bool throwOnError = false) => false;
        public static bool Upload(string path, byte[] payload, out string error) {
            if (path.EndsWith(".sprp")) {
                BodyName = path;
                Body = (byte[])payload.Clone();
            }
            error = null;
            return true;
        }
        public static bool Download(string path, out byte[] buffer, out string error) {
            buffer = null;
            error = null;
            return false;
        }
    }
}
namespace SpectreReplay.Ui{static class Loc{public static string T(string s)=>s;}}
namespace SpectreReplay.Features.Replay{static class ReplayManager{
static void TryLoadKeybdSoundFromBlob(ReplayData d,string p){}public static void LoadSound(string p,ReplayData d)=>TryLoadKeybdSound(p,d);
__MANAGER__
}
static class WavAudioTransform{public static bool TryApply(byte[] w,int v,int o,bool m,out byte[] b,out string error){b=(byte[])w.Clone();error=null;return true;}}}
class Preset{public int inputOffset;}class scrConductor{public static Preset currentPreset=new();}static class ADOBase{public static scrConductor conductor;}
namespace UnityEngine{public class MonoBehaviour{public GameObject gameObject;}public class AudioClip{}
public class GameObject{public static bool FailCreate;public GameObject(string n){if(FailCreate)throw new InvalidOperationException("cannot create observer");}static List<MonoBehaviour> all=new();public T AddComponent<T>() where T:MonoBehaviour{var c=(T)Activator.CreateInstance(typeof(T),true);c.gameObject=this;all.Add(c);return c;}
public static int PendingQuitCount=>all.Count(c=>c.GetType().Name=="PendingQuit");
public static void TickAll(){foreach(var c in all.ToArray())c.GetType().GetMethod("Update",BindingFlags.Instance|BindingFlags.NonPublic)?.Invoke(c,null);}public static void Remove(GameObject o)=>all.RemoveAll(c=>c.gameObject==o);}
public static class Object{public static void DontDestroyOnLoad(GameObject o){}public static void Destroy(GameObject o)=>GameObject.Remove(o);}
public static class Application{public static bool isFocused=true;public static event Func<bool> wantsToQuit;public static int QuitRequests,QuitHandlerCalls;public static bool QuitAccepted;
 public static void Quit(){QuitRequests++;QuitAccepted=true;foreach(Func<bool> handler in wantsToQuit?.GetInvocationList()??Array.Empty<Delegate>()){QuitHandlerCalls++;if(!handler())QuitAccepted=false;}}
 public static void Reset(){QuitRequests=QuitHandlerCalls=0;QuitAccepted=false;}}
public static class Debug{public static void Log(object s){}public static void LogWarning(object s){}public static void LogError(object s){}}}
""";

}
