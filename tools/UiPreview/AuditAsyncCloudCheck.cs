using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// Execute the shipping coroutine and download state machine; only Steam, decode completion,
// and logging are controlled boundaries. Disk checks/writes use a private temporary directory.
internal static class AuditAsyncCloudCheck
{
    internal static int Run()
    {
        string[] labels = {
            "AC01 restore waits for replay validation before publishing bytes",
            "AC02 invalid replay is rejected without a local file",
            "AC03 canceled validation never publishes or downloads the next entry",
            "AC04 restore preserves a local file created while validation was pending",
            "AC05 unsafe entries and oversized payloads never reach the decoder",
            "AC06 single download rejects pending or invalid validation",
            "AC07 single download preserves newer local bytes after its await",
            "AC08 restoring only a missing WAV counts as a change and refreshes caches",
            "AC09 回填发布瞬间出现本地文件时保留原字节且不计成功/失败",
            "AC10 单份主体发布竞态保留本地内容并报告已存在",
            "AC11 单份 WAV 发布竞态保留本地音频且清理临时文件",
            "AC12 单份下载使用元数据 WAV 名，不下载改名后主体同名的无关音频",
            "AC13 嵌入/缺失/非法键音元数据不触发旁挂下载",
            "AC14 本地回放在异步校验期间消失时下载不报告已在本地",
            "AC15 本地新增不同主体时拒绝使用云快照元数据补拉WAV",
            "AC16 本地主体在异步校验期间被替换时拒绝补拉旧WAV",
            "AC17 快照读取跨帧完成仍刷新回放列表并报告本次下载",
            "AC18 完成旁挂WAV下载后释放回放快照文件句柄",
            "AC19 云端同名WAV哈希不符时拒绝落地",
            "AC20 发布期间出现哈希不符的本地WAV时保留该文件并报告冲突",
            "AC21 云端同名且哈希匹配的WAV正常落地",
            "AC22 云端枚举失败不能报告没有缺失回放"
        };
        try
        {
            var cloud = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir,
                "Features/Cloud/CloudReplay.cs")).GetRoot().DescendantNodes()
                .OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "CloudReplay");
            string[] methods = { "RestoreMissingRoutine", "BeginDownloadOne", "CompleteDownloadOne", "IsPureFileName", "RemoteNameOf", "SidecarWavFileName", "BytesEqual", "ReplayBodyMatches" };
            string[] types = { "RestoreResult", "DownloadOperation" };
            string members = string.Join("\n", cloud.Members.Where(m =>
                m is MethodDeclarationSyntax method && methods.Contains(method.Identifier.ValueText)
                || m is TypeDeclarationSyntax type && types.Contains(type.Identifier.ValueText)));
            string atomic = SrcUtil.Source(Driver.ProjectDir, "State/AtomicFile.cs")
                .Replace("using System.IO;", "using System.IO; using File = RaceFile;", StringComparison.Ordinal);
            string source = "using System; using System.IO; using System.Collections; using System.Collections.Generic; "
                + "using SpectreReplay; using File = RaceFile; public static partial class Subject {" + members + "}";
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
                .Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("CloudAsync_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(source), CSharpSyntaxTree.ParseText(Fixture), CSharpSyntaxTree.ParseText(atomic) }, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var stream = new MemoryStream();
            var result = compilation.Emit(stream);
            if (!result.Success) throw new Exception(string.Join("\n", result.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)));
            var checks = (bool[])Assembly.Load(stream.ToArray()).GetType("Subject")!
                .GetMethod("Probe")!.Invoke(null, null)!;
            if (checks.Length != labels.Length) throw new Exception("Cloud check count mismatch");
            int failed = 0;
            for (int i = 0; i < checks.Length; i++)
            {
                Console.WriteLine("    " + (checks[i] ? "✓ " : "✗ ") + labels[i]);
                if (!checks[i]) failed++;
            }
            return failed;
        }
        catch (Exception ex)
        {
            Console.WriteLine("    ✗ cloud async fixture: " + (ex.InnerException ?? ex));
            return 1;
        }
    }

    private const string Fixture = """
using System;
using System.IO;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SpectreReplay;
using File = RaceFile;
public class ReplayData {
    public string KeybdSoundFileName, KeybdSoundHash;
    public AudioData KeybdAudio;
}
public struct AudioData { public bool HasData; }
namespace SpectreReplay { public static class AudioRecorder { public static bool IsAudioDataHashMatch(byte[] bytes,string hash) => bytes != null && bytes.SequenceEqual(new byte[]{7}) && hash == "hash"; } }
public class ReplayReadOperation {
    public ReplayData Data; public string Error; public byte[] Raw;
    public sealed class FileSnapshot : IDisposable {
        public byte[] Raw; public string Error; public FileStream Source;
        public void Dispose() => Source?.Dispose();
    }
    public static TaskCompletionSource<ReplayReadOperation> Pending;
    public static TaskCompletionSource<FileSnapshot> PendingSnapshot;
    public static bool DeferSnapshot;
    public static readonly List<FileStream> SnapshotSources=new List<FileStream>();
    public static byte[] PendingRaw;
    public static int Starts;
    public static Task<ReplayReadOperation> Start(byte[] raw,string name) {
        Starts++; PendingRaw=raw?.ToArray(); Pending=new TaskCompletionSource<ReplayReadOperation>(); return Pending.Task;
    }
    public static Task<ReplayReadOperation> Start(string path) => Start(File.ReadAllBytes(path),path);
    public static Task<FileSnapshot> ReadSnapshot(string path) {
        if(DeferSnapshot) { PendingSnapshot=new TaskCompletionSource<FileSnapshot>(); return PendingSnapshot.Task; }
        return ReadSnapshot(path,BoundedFile.MaxReplayBytes);
    }
    public static Task<FileSnapshot> ReadSnapshot(string path,int maxBytes) {
        var snapshot=new FileSnapshot();
        try { snapshot.Source=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read); SnapshotSources.Add(snapshot.Source); snapshot.Raw=BoundedFile.Read(snapshot.Source,maxBytes); }
        catch(Exception ex) { snapshot.Dispose(); snapshot.Error=ex.GetType().Name; }
        return Task.FromResult(snapshot);
    }
    public static void FinishSnapshot(string path) {
        PendingSnapshot?.SetResult(ReadSnapshot(path,BoundedFile.MaxReplayBytes).GetAwaiter().GetResult());
    }
    public static ReplayData Metadata(string name = "single.wav") => new ReplayData{KeybdSoundFileName=name,KeybdSoundHash="hash"};
    public static void Finish(bool valid, ReplayData metadata = null) => Pending?.SetResult(new ReplayReadOperation{Data=valid?(metadata??Metadata()):null,Error=valid?null:"decode_failed",Raw=PendingRaw?.ToArray()});
}
public static class BoundedFile {
    public const int MaxReplayBytes=4;
    public static byte[] Read(string path,int maxBytes) {
        byte[] bytes=File.ReadAllBytes(path);
        if(bytes.Length>maxBytes) throw new InvalidDataException("too_large");
        return bytes;
    }
    public static byte[] Read(Stream stream,int maxBytes) {
        using(var output=new MemoryStream()) {
            byte[] buffer=new byte[1024]; int read;
            while((read=stream.Read(buffer,0,buffer.Length))>0) {
                if(output.Length+read>maxBytes) throw new InvalidDataException("too_large");
                output.Write(buffer,0,read);
            }
            return output.ToArray();
        }
    }
}
public static class Settings { public static string SavePath; }
public static class Debug { public static void LogWarning(string s){} }
public static class RaceFile {
    public static string PublishRace;
    public static bool Exists(string path) => System.IO.File.Exists(path);
    public static byte[] ReadAllBytes(string path) => System.IO.File.ReadAllBytes(path);
    public static void WriteAllBytes(string path, byte[] bytes) {
        System.IO.File.WriteAllBytes(path,bytes);
        if (PublishRace != null) {
            string target = PublishRace; PublishRace = null;
            System.IO.File.WriteAllBytes(target,new byte[]{9});
        }
    }
    public static void WriteAllText(string path,string text) => System.IO.File.WriteAllText(path,text);
    public static void Move(string from,string to) => System.IO.File.Move(from,to);
    public static void Copy(string from,string to,bool overwrite) => System.IO.File.Copy(from,to,overwrite);
    public static void Replace(string from,string to,string backup) => System.IO.File.Replace(from,to,backup);
    public static void Delete(string path) => System.IO.File.Delete(path);
}
namespace Pages { public static class Pages { public static int Invalidations; public static void InvalidateReplayList(){Invalidations++;} } }
public static class SteamCloud {
    public static bool Ready=true; public const string RemoteReplayDir="Replays";
    public struct Entry { public string Name; }
    public static readonly Dictionary<string,byte[]> Files=new Dictionary<string,byte[]>();
    public static List<Entry> Entries=new List<Entry>(); public static int Downloads; public static int Owner;
    public static List<Entry> List(string prefix, bool throwOnError=false) =>
        Entries ?? (throwOnError ? throw new IOException("list failed") : new List<Entry>());
    public static bool Download(string path,out byte[] bytes,out string error) {
        if(Thread.CurrentThread.ManagedThreadId!=Owner) throw new Exception("Steam called off owner thread");
        Downloads++; bool ok=Files.TryGetValue(path,out bytes); error=ok?null:"not_found"; return ok;
    }
}
public static partial class Subject {
    const int MaxWavBytes=4; static int Stats;
    static void InvalidateStats(){Stats++;}
    static void Reset(string root,params string[] names) {
        Settings.SavePath=Path.Combine(root,Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Settings.SavePath);
        SteamCloud.Files.Clear(); SteamCloud.Entries=names.Select(n=>new SteamCloud.Entry{Name="Replays/"+n}).ToList();
        foreach(string name in names) SteamCloud.Files["Replays/"+name]=new byte[]{1,2};
        SteamCloud.Downloads=0; SteamCloud.Owner=Thread.CurrentThread.ManagedThreadId;
        ReplayReadOperation.Starts=0; ReplayReadOperation.Pending=null; ReplayReadOperation.PendingRaw=null; ReplayReadOperation.PendingSnapshot=null; ReplayReadOperation.DeferSnapshot=false; RaceFile.PublishRace=null; Pages.Pages.Invalidations=Stats=0;
    }
    static void Drain(IEnumerator routine) { int steps=0; while(routine.MoveNext()) if(++steps>20) throw new Exception("Coroutine did not finish"); }
    static bool CompleteDownload(DownloadOperation operation,out string error,out bool alreadyLocal) {
        for(int attempt=0;attempt<5000;attempt++) {
            if(CompleteDownloadOne(operation,out error,out alreadyLocal)) return true;
            if(error!="still_running") return false;
            Thread.Sleep(1);
        }
        error="timeout"; alreadyLocal=false; return false;
    }
    public static bool[] Probe() {
        var checks=new List<bool>(); string root=Path.Combine(Path.GetTempPath(),"SR-cloud-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            Reset(root,"one.sprp"); RestoreResult result=default; int completed=0;
            var routine=RestoreMissingRoutine(r=>{result=r;completed++;}); string path=Path.Combine(Settings.SavePath,"one.sprp");
            bool pending=routine.MoveNext() && !File.Exists(path) && completed==0 && ReplayReadOperation.Starts==1;
            ReplayReadOperation.Finish(true); Drain(routine);
            checks.Add(pending && File.ReadAllBytes(path).SequenceEqual(new byte[]{1,2}) && result.Restored==1 && completed==1 && Pages.Pages.Invalidations==1);

            Reset(root,"bad.sprp"); result=default; routine=RestoreMissingRoutine(r=>result=r); routine.MoveNext();
            ReplayReadOperation.Finish(false); Drain(routine);
            checks.Add(result.Failed==1 && result.LastError=="decode_failed" && !File.Exists(Path.Combine(Settings.SavePath,"bad.sprp")));

            Reset(root,"cancel.sprp","next.sprp"); bool allowed=true; completed=0;
            routine=RestoreMissingRoutine(r=>completed++,()=>allowed); routine.MoveNext(); allowed=false;
            ReplayReadOperation.Finish(true); Drain(routine);
            checks.Add(Directory.GetFiles(Settings.SavePath).Length==0 && SteamCloud.Downloads==1 && completed==1);

            Reset(root,"race.sprp"); result=default; routine=RestoreMissingRoutine(r=>result=r); routine.MoveNext();
            path=Path.Combine(Settings.SavePath,"race.sprp"); File.WriteAllBytes(path,new byte[]{9});
            ReplayReadOperation.Finish(true); Drain(routine);
            checks.Add(File.ReadAllBytes(path).SequenceEqual(new byte[]{9}) && result.Restored==0);

            Reset(root,"large.sprp"); SteamCloud.Files["Replays/large.sprp"]=new byte[5];
            SteamCloud.Entries.Add(new SteamCloud.Entry{Name="Replays/.."}); result=default;
            Drain(RestoreMissingRoutine(r=>result=r));
            checks.Add(result.LastError=="too_large" && ReplayReadOperation.Starts==0 && SteamCloud.Downloads==1 && Directory.GetFiles(Settings.SavePath).Length==0);

            Reset(root,"single.sprp"); BeginDownloadOne("single.sprp",out var download,out var error,out _);
            bool waits=!CompleteDownloadOne(download,out error,out _) && error=="still_running" && Directory.GetFiles(Settings.SavePath).Length==0;
            ReplayReadOperation.Finish(false);
            checks.Add(waits && !CompleteDownloadOne(download,out error,out _) && error=="decode_failed" && Directory.GetFiles(Settings.SavePath).Length==0);

            Reset(root,"single.sprp"); BeginDownloadOne("single.sprp",out download,out error,out _);
            path=Path.Combine(Settings.SavePath,"single.sprp"); File.WriteAllBytes(path,new byte[]{9}); ReplayReadOperation.Finish(true);
            checks.Add(CompleteDownloadOne(download,out error,out bool exists) && exists && File.ReadAllBytes(path).SequenceEqual(new byte[]{9}));

            Reset(root,"single.wav"); SteamCloud.Files["Replays/single.wav"]=new byte[]{7};
            File.WriteAllBytes(Path.Combine(Settings.SavePath,"single.sprp"),new byte[]{9});
            BeginDownloadOne("single.sprp",out download,out error,out bool earlyExists);
            ReplayReadOperation.Finish(true);
            checks.Add(!earlyExists && CompleteDownload(download,out error,out exists) && !exists && File.Exists(Path.Combine(Settings.SavePath,"single.wav")) && Pages.Pages.Invalidations==1 && Stats==1);

            bool restoreRaces = true;
            foreach (string name in new[]{"publish.sprp","publish.wav"}) {
                Reset(root,name); result=default; routine=RestoreMissingRoutine(r=>result=r);
                path=Path.Combine(Settings.SavePath,name); RaceFile.PublishRace=path;
                if (!name.EndsWith(".wav")) { routine.MoveNext(); ReplayReadOperation.Finish(true); }
                Drain(routine);
                restoreRaces &= File.ReadAllBytes(path).SequenceEqual(new byte[]{9}) && result.Restored==0 && result.Failed==0
                    && Directory.GetFiles(Settings.SavePath).Length==1 && Pages.Pages.Invalidations==0;
            }
            checks.Add(restoreRaces);

            Reset(root,"single.sprp"); BeginDownloadOne("single.sprp",out download,out error,out _);
            ReplayReadOperation.Finish(true); path=Path.Combine(Settings.SavePath,"single.sprp"); RaceFile.PublishRace=path;
            checks.Add(CompleteDownload(download,out error,out exists) && exists && File.ReadAllBytes(path).SequenceEqual(new byte[]{9})
                && Directory.GetFiles(Settings.SavePath).Length==1 && Pages.Pages.Invalidations==0);

            Reset(root,"single.wav"); path=Path.Combine(Settings.SavePath,"single.wav");
            File.WriteAllBytes(Path.Combine(Settings.SavePath,"single.sprp"),new byte[]{1,2});
            BeginDownloadOne("single.sprp",out download,out error,out _);
            ReplayReadOperation.Finish(true,new ReplayData{KeybdSoundFileName="single.wav"}); RaceFile.PublishRace=path;
            checks.Add(CompleteDownload(download,out error,out exists) && exists && File.ReadAllBytes(path).SequenceEqual(new byte[]{9})
                && Directory.GetFiles(Settings.SavePath).Length==2 && Pages.Pages.Invalidations==0);

            Reset(root,"renamed.sprp","original.wav","renamed.wav"); SteamCloud.Files["Replays/original.wav"]=new byte[]{7};
            BeginDownloadOne("renamed.sprp",out download,out error,out _); ReplayReadOperation.Finish(true,ReplayReadOperation.Metadata("original.wav"));
            int sourcesBefore = ReplayReadOperation.SnapshotSources.Count;
            checks.Add(CompleteDownload(download,out error,out exists) && !exists
                && File.Exists(Path.Combine(Settings.SavePath,"original.wav"))
                && File.ReadAllBytes(Path.Combine(Settings.SavePath,"original.wav")).SequenceEqual(new byte[]{7})
                && !File.Exists(Path.Combine(Settings.SavePath,"renamed.wav")) && SteamCloud.Downloads==2);
            var retainedSnapshotSource=ReplayReadOperation.SnapshotSources.Skip(sourcesBefore).FirstOrDefault();

            bool noGuess = true;
            foreach (ReplayData metadata in new[]{new ReplayData(),
                ReplayReadOperation.Metadata("../outside.wav"), ReplayReadOperation.Metadata("notes.sprp"),
                new ReplayData{KeybdSoundFileName="single.wav",KeybdSoundHash="hash",KeybdAudio=new AudioData{HasData=true}}}) {
                Reset(root,"single.sprp","single.wav"); BeginDownloadOne("single.sprp",out download,out error,out _);
                ReplayReadOperation.Finish(true,metadata);
                noGuess &= CompleteDownload(download,out error,out _) && SteamCloud.Downloads==1
                    && !File.Exists(Path.Combine(Settings.SavePath,"single.wav"));
            }
            checks.Add(noGuess);
            Reset(root,"single.sprp");
            path=Path.Combine(Settings.SavePath,"single.sprp");
            File.WriteAllBytes(path,new byte[]{1,2});
            BeginDownloadOne("single.sprp",out download,out error,out _);
            System.IO.File.Delete(path);
            ReplayReadOperation.Finish(true);
            bool downloadCompleted=CompleteDownloadOne(download,out error,out bool reportedLocal);
            checks.Add(!downloadCompleted && error=="local_missing" && !reportedLocal
                && !File.Exists(path) && SteamCloud.Downloads==0);

            Reset(root,"version.sprp");
            SteamCloud.Files["Replays/version.sprp"]=new byte[]{1,2};
            BeginDownloadOne("version.sprp",out download,out error,out _);
            path=Path.Combine(Settings.SavePath,"version.sprp");
            File.WriteAllBytes(path,new byte[]{9});
            ReplayReadOperation.Finish(true,ReplayReadOperation.Metadata("old.wav"));
            bool competingBodyDone=CompleteDownload(download,out error,out bool competingBodyLocal);
            checks.Add(competingBodyDone && competingBodyLocal && File.ReadAllBytes(path).SequenceEqual(new byte[]{9})
                && !File.Exists(Path.Combine(Settings.SavePath,"old.wav")) && SteamCloud.Downloads==1
                && error=="changed");

            Reset(root,"version.wav");
            path=Path.Combine(Settings.SavePath,"version.sprp");
            File.WriteAllBytes(path,new byte[]{1,2});
            BeginDownloadOne("version.sprp",out download,out error,out _);
            File.WriteAllBytes(path,new byte[]{9});
            ReplayReadOperation.Finish(true,ReplayReadOperation.Metadata("old.wav"));
            bool replacedDuringDecodeDone=CompleteDownload(download,out error,out bool replacedDuringDecodeLocal);
            checks.Add(replacedDuringDecodeDone && replacedDuringDecodeLocal && File.ReadAllBytes(path).SequenceEqual(new byte[]{9})
                && !File.Exists(Path.Combine(Settings.SavePath,"old.wav")) && SteamCloud.Downloads==0
                && error=="changed");

            Reset(root,"deferred.sprp");
            BeginDownloadOne("deferred.sprp",out download,out error,out _);
            ReplayReadOperation.Finish(true,new ReplayData());
            ReplayReadOperation.DeferSnapshot=true;
            bool firstCallWaited=!CompleteDownloadOne(download,out error,out bool firstCallLocal)
                && error=="still_running" && !firstCallLocal
                && File.Exists(Path.Combine(Settings.SavePath,"deferred.sprp"))
                && Pages.Pages.Invalidations==0;
            path=Path.Combine(Settings.SavePath,"deferred.sprp");
            ReplayReadOperation.FinishSnapshot(path);
            bool secondCallCompleted=CompleteDownloadOne(download,out error,out bool secondCallLocal);
            checks.Add(firstCallWaited && secondCallCompleted && !secondCallLocal
                && Pages.Pages.Invalidations==1 && Stats==1);
            checks.Add(retainedSnapshotSource != null && !retainedSnapshotSource.CanRead);

            Reset(root,"single.wav");
            SteamCloud.Files["Replays/single.sprp"]=new byte[]{1,2};
            SteamCloud.Files["Replays/single.wav"]=new byte[]{7};
            BeginDownloadOne("single.sprp",out download,out error,out _);
            ReplayData wrongAudio=ReplayReadOperation.Metadata("single.wav");
            wrongAudio.KeybdSoundHash="different";
            ReplayReadOperation.Finish(true,wrongAudio);
            bool wrongAudioDone=CompleteDownload(download,out error,out _);
            checks.Add(wrongAudioDone && error==null && File.Exists(Path.Combine(Settings.SavePath,"single.sprp"))
                && !File.Exists(Path.Combine(Settings.SavePath,"single.wav")) && SteamCloud.Downloads==2);

            Reset(root,"single.wav");
            SteamCloud.Files["Replays/single.sprp"]=new byte[]{1,2};
            SteamCloud.Files["Replays/single.wav"]=new byte[]{7};
            BeginDownloadOne("single.sprp",out download,out error,out _);
            ReplayReadOperation.Finish(true,ReplayReadOperation.Metadata("single.wav"));
            bool bodyReady=AtomicFile.WriteNewAllBytes(download.LocalPath,new byte[]{1,2});
            download.BodyWritten=bodyReady;
            RaceFile.PublishRace=Path.Combine(Settings.SavePath,"single.wav");
            bool localWrongDone=CompleteDownload(download,out error,out _);
            checks.Add(bodyReady && !localWrongDone && error=="local_wav_hash_mismatch" && Pages.Pages.Invalidations==1
                && File.ReadAllBytes(Path.Combine(Settings.SavePath,"single.wav")).SequenceEqual(new byte[]{9}));

            Reset(root,"single.wav");
            SteamCloud.Files["Replays/single.sprp"]=new byte[]{1,2};
            SteamCloud.Files["Replays/single.wav"]=new byte[]{7};
            BeginDownloadOne("single.sprp",out download,out error,out _);
            ReplayReadOperation.Finish(true,ReplayReadOperation.Metadata("single.wav"));
            bool validCloudWavDone=CompleteDownload(download,out error,out _);
            checks.Add(validCloudWavDone && File.Exists(Path.Combine(Settings.SavePath,"single.sprp"))
                && File.ReadAllBytes(Path.Combine(Settings.SavePath,"single.wav")).SequenceEqual(new byte[]{7}));
            SteamCloud.Entries=null; result=default;
            Drain(RestoreMissingRoutine(r=>result=r));
            checks.Add(result.Failed==1 && result.LastError=="IOException");
            return checks.ToArray();
        } finally { foreach(var source in ReplayReadOperation.SnapshotSources) source.Dispose(); ReplayReadOperation.SnapshotSources.Clear(); Directory.Delete(root,true); }
    }
}
""";
}
