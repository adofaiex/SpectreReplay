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
            "AC08 restoring only a missing WAV counts as a change and refreshes caches"
        };
        try
        {
            var cloud = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir,
                "Features/Cloud/CloudReplay.cs")).GetRoot().DescendantNodes()
                .OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "CloudReplay");
            string[] methods = { "RestoreMissingRoutine", "BeginDownloadOne", "CompleteDownloadOne", "IsPureFileName", "RemoteNameOf" };
            string[] types = { "RestoreResult", "DownloadOperation" };
            string members = string.Join("\n", cloud.Members.Where(m =>
                m is MethodDeclarationSyntax method && methods.Contains(method.Identifier.ValueText)
                || m is TypeDeclarationSyntax type && types.Contains(type.Identifier.ValueText)));
            string source = "using System; using System.IO; using System.Collections; using System.Collections.Generic; "
                + "public static partial class Subject {" + members + "}";
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
                .Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("CloudAsync_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(source), CSharpSyntaxTree.ParseText(Fixture) }, references,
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
public class ReplayReadOperation {
    public object Data; public string Error;
    public static TaskCompletionSource<ReplayReadOperation> Pending;
    public static int Starts;
    public static Task<ReplayReadOperation> Start(byte[] raw,string name) {
        Starts++; Pending=new TaskCompletionSource<ReplayReadOperation>(); return Pending.Task;
    }
    public static void Finish(bool valid) => Pending?.SetResult(new ReplayReadOperation{Data=valid?new object():null,Error=valid?null:"decode_failed"});
}
public static class BoundedFile { public const int MaxReplayBytes=4; }
public static class Settings { public static string SavePath; }
public static class Debug { public static void LogWarning(string s){} }
public static class AtomicFile { public static void WriteAllBytes(string path,byte[] bytes)=>File.WriteAllBytes(path,bytes); public static bool WriteNewAllBytes(string path,byte[] bytes){if(File.Exists(path))return false;File.WriteAllBytes(path,bytes);return true;} }
namespace Pages { public static class Pages { public static int Invalidations; public static void InvalidateReplayList(){Invalidations++;} } }
public static class SteamCloud {
    public static bool Ready=true; public const string RemoteReplayDir="Replays";
    public struct Entry { public string Name; }
    public static readonly Dictionary<string,byte[]> Files=new Dictionary<string,byte[]>();
    public static List<Entry> Entries=new List<Entry>(); public static int Downloads; public static int Owner;
    public static List<Entry> List(string prefix)=>Entries;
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
        ReplayReadOperation.Starts=0; ReplayReadOperation.Pending=null; Pages.Pages.Invalidations=Stats=0;
    }
    static void Drain(IEnumerator routine) { int steps=0; while(routine.MoveNext()) if(++steps>20) throw new Exception("Coroutine did not finish"); }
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

            Reset(root,"single.wav"); File.WriteAllBytes(Path.Combine(Settings.SavePath,"single.sprp"),new byte[]{9});
            BeginDownloadOne("single.sprp",out download,out error,out _);
            checks.Add(CompleteDownloadOne(download,out error,out exists) && !exists && File.Exists(Path.Combine(Settings.SavePath,"single.wav")) && Pages.Pages.Invalidations==1 && Stats==1);
            return checks.ToArray();
        } finally { Directory.Delete(root,true); }
    }
}
""";
}
