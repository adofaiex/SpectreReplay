using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SpectreReplay.Features.VideoRender;

namespace UiPreview;

internal static class RenderControlCheck
{
    private static string Exchange(int port, string json)
    {
        using var client = new TcpClient("127.0.0.1", port);
        using NetworkStream stream = client.GetStream();
        stream.ReadTimeout = 10000; stream.WriteTimeout = 5000;
        byte[] bytes = Encoding.UTF8.GetBytes(json + "\n"); stream.Write(bytes, 0, bytes.Length);
        var result = new StringBuilder(); int value;
        while ((value = stream.ReadByte()) >= 0 && value != '\n') result.Append((char)value);
        return result.ToString();
    }
    private static string Request(RenderControlHost host, string command, string id, string job = null, string token = null)
    {
        var json = new JObject { ["version"] = 1, ["token"] = token ?? host.Token, ["command"] = command, ["requestId"] = id };
        if (job != null) json["jobId"] = job;
        return Exchange(host.Port, json.ToString(Formatting.None));
    }

    internal static int Run()
    {
        Console.WriteLine("  ── 本机渲染控制协议 ──");
        int failures = 0;
        void Check(bool ok, string name) { Console.WriteLine("    " + (ok ? "✓ " : "✗ ") + name); if (!ok) failures++; }
        int calls = 0;
        using (var host = new RenderControlHost(a => a(), request => {
            Interlocked.Increment(ref calls);
            return request.Command == "start"
                ? new RenderControlResult { JobId = "job-1", State = "active", Progress = .25, Output = "not-completed.mov" }
                : RenderControlResult.Failure("busy");
        }))
        {
            JObject reply = JObject.Parse(Request(host, "start", "r1"));
            Check((bool)reply["ok"] && (string)reply["jobId"] == "job-1" && reply["output"] == null && calls == 1,
                "RC01 authenticated loopback start dispatches once and never exposes an unfinished output");
            Check(Request(host, "start", "r2", token: "bad").Contains("unauthorized") && calls == 1,
                "RC02 bad token is rejected before dispatch");
            Check(Request(host, "start", "r1").Contains("active") && calls == 1,
                "RC03 duplicate requestId returns the original result without a second start");
            Check(Request(host, "status", "r1").Contains("request_id_conflict") && calls == 1,
                "RC04 requestId cannot be reused for a different command");
            Check(Request(host, "cancel", "r3").Contains("invalid_request") && calls == 1,
                "RC05 cancel requires a jobId");
            Check(Request(host, "cancel", "r3", "job-1").Contains("busy") && calls == 2,
                "RC06 cancel carries the logical jobId and propagates rejection");
            Check(Request(host, "status", "r4").Contains("busy") && calls == 3,
                "RC07 status uses the fixed-command dispatcher");
            Check(Exchange(host.Port, new string('x', 9000)).Contains("invalid_frame"), "RC08 oversized frames fail closed");
            Check(Exchange(host.Port, "{bad").Contains("invalid_json") && calls == 3,
                "RC09 malformed JSON cannot reach the dispatcher");
            string extras = new JObject { ["version"] = 1, ["token"] = host.Token, ["command"] = "start", ["requestId"] = "path", ["path"] = "x" }.ToString(Formatting.None);
            Check(Exchange(host.Port, extras).Contains("invalid_request") && calls == 3, "RC10 unknown/path parameters are rejected");
            try
            {
                string script = Path.Combine(Driver.ProjectDir, "..", "tools", "render-control.ps1");
                var info = new ProcessStartInfo("pwsh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-File", script, "-Port", host.Port.ToString(), "-Command", "start", "-RequestId", "external" }) info.ArgumentList.Add(arg);
                info.Environment["SR_RENDER_TOKEN"] = host.Token;
                using var child = Process.Start(info);
                Task<string> stdout = child.StandardOutput.ReadToEndAsync(), stderr = child.StandardError.ReadToEndAsync();
                bool exited = child.WaitForExit(20000);
                if (!exited) child.Kill(true);
                string text = stdout.GetAwaiter().GetResult();
                Check(exited && child.ExitCode == 0 && text.Contains("job-1") && !text.Contains(host.Token) && calls == 4,
                    "RC11 independent PowerShell client completes a real process-external TCP request");
                if (!exited || child.ExitCode != 0) Console.WriteLine("      client: " + stderr.GetAwaiter().GetResult());
            }
            catch (Exception ex) { Check(false, "RC11 external client: " + ex.Message); }
            int port = host.Port;
            host.Dispose();
            bool closed = false;
            try { using var client = new TcpClient("127.0.0.1", port); }
            catch (SocketException) { closed = true; }
            Check(closed, "RC12 disposed host closes the listener");
        }

        var pump = new ConcurrentQueue<Action>();
        int delayedCalls = 0;
        using (var host = new RenderControlHost(pump.Enqueue, _ => { delayedCalls++; return new RenderControlResult { State = "active" }; }))
        {
            Task<string> late = Task.Run(() => Request(host, "start", "late"));
            bool responded = late.Wait(10000);
            while (pump.TryDequeue(out Action action)) action();
            Check(responded && late.Result.Contains("timeout") && delayedCalls == 0,
                "RC13 expired unclaimed start never runs when the main-thread pump resumes");
            Check(Request(host, "start", "late").Contains("timeout") && delayedCalls == 0,
                "RC14 timed-out requestId stays expired on retry");
            Task<string> stopped = Task.Run(() => Request(host, "start", "stopped"));
            Check(SpinWait.SpinUntil(() => !pump.IsEmpty, 3000), "RC15 request reaches controlled main-thread queue");
            host.Dispose();
            while (pump.TryDequeue(out Action action)) action();
            try { stopped.GetAwaiter().GetResult(); } catch (IOException) { } catch (SocketException) { }
            Check(delayedCalls == 0, "RC16 stop invalidates already-posted generation callbacks");
        }

        string first = RenderControlJobs.Begin(false);
        RenderControlJobs.Finish(first, "failed", "must-not-leak", true);
        Check(RenderControlJobs.Status(first, 0).State == "retrying" && RenderControlJobs.Status(first, 0).Output == null,
            "RC17 failed hardware attempt is retrying without publishing output");
        Check(RenderControlJobs.Begin(true) == first, "RC18 CPU retry retains the logical job identity");
        RenderControlJobs.Finish(first, "completed", "done.mov", false);
        Check(RenderControlJobs.Status(first, 1).Output == "done.mov", "RC19 only completed logical jobs publish output");
        string next = RenderControlJobs.Begin(false);
        RenderControlJobs.Finish(first, "failed", null, false);
        Check(next != first && RenderControlJobs.Status(first, 0).Error == "stale_job" && RenderControlJobs.Status(next, 0).State == "active",
            "RC20 late old completion and stale identities cannot affect the new job");
        RenderControlJobs.CancelRetry();
        RenderControlJobs.Finish(next, "failed", null, true);
        Check(RenderControlJobs.Status(next, 0).State == "canceled", "RC21 cancellation prevents a late failed attempt from reviving retry status");
        string canceling = RenderControlJobs.Begin(false);
        RenderControlJobs.CancelRetry(attemptActive: true);
        Check(RenderControlJobs.Status(canceling, 0).State == "active" && RenderControlJobs.Status(canceling, 0).Output == null,
            "RC22 active cancel waits for physical attempt cleanup before a terminal state");
        RenderControlJobs.Finish(canceling, "failed", "must-not-leak", true);
        Check(RenderControlJobs.Status(canceling, 0).State == "failed" && RenderControlJobs.Status(canceling, 0).Output == null,
            "RC23 canceled attempt honors actual failure and suppresses late retry without output");
        string committed = RenderControlJobs.Begin(false);
        RenderControlJobs.CancelRetry(attemptActive: true);
        RenderControlJobs.Finish(committed, "completed", "committed.mov", false);
        Check(RenderControlJobs.Status(committed, 1).State == "completed" && RenderControlJobs.Status(committed, 1).Output == "committed.mov",
            "RC24 late cancel does not rewrite the attempt's actual committed completion");
        string rejected = RenderControlJobs.Begin(false);
        RenderControlJobs.Finish(rejected, "failed", "must-not-leak", true);
        RenderControlJobs.RetryRejected();
        Check(RenderControlJobs.Status(rejected, 0).State == "failed" && RenderControlJobs.Status(rejected, 0).Output == null,
            "RC25 rejected CPU launch ends retrying as failed without output");
        RenderControlJobs.Begin(false);
        RenderControlJobs.CancelRetry();
        RenderControlJobs.RetryRejected();
        Check(RenderControlJobs.Status(null, 0).State == "canceled", "RC26 retry rejection cannot replace pending-retry cancellation");
        return failures;
    }
}
