using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SpectreReplay.Features.VideoRender;

internal sealed class RenderControlRequest
{
    internal readonly string RequestId, Command, JobId;
    internal RenderControlRequest(string requestId, string command, string jobId)
    { RequestId = requestId; Command = command; JobId = jobId; }
}

internal sealed class RenderControlResult
{
    internal string Error, JobId, State, Output;
    internal double Progress;
    internal static RenderControlResult Failure(string error) => new RenderControlResult { Error = error };
}

// This class only owns transport and immutable request/result copies; the supplied dispatcher owns Unity access.
internal sealed class RenderControlHost : IDisposable
{
    private const int TimeoutMs = 5000, MaxFrame = 8192, MaxConnections = 4, MaxPending = 16, MaxRecent = 128;
    private readonly object gate = new object();
    private readonly TcpListener listener;
    private readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
    private readonly Dictionary<string, Work> recent = new Dictionary<string, Work>(StringComparer.Ordinal);
    private readonly Action<Action> post;
    private readonly Func<RenderControlRequest, RenderControlResult> handle;
    private readonly Thread acceptThread;
    private int pending;
    private readonly List<Work> queued = new List<Work>();
    private bool dispatchPosted;
    private bool stopped;
    internal int Port { get; }
    internal string Token { get; }

    private sealed class Work
    {
        internal RenderControlRequest Request;
        internal long Deadline;
        internal int State; // 0 pending, 1 claimed, 2 completed, 3 expired
        internal string Response;
    }

    internal RenderControlHost(Action<Action> post, Func<RenderControlRequest, RenderControlResult> handle)
    {
        this.post = post ?? throw new ArgumentNullException(nameof(post));
        this.handle = handle ?? throw new ArgumentNullException(nameof(handle));
        var secret = new byte[32];
        using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(secret);
        Token = BitConverter.ToString(secret).Replace("-", "").ToLowerInvariant();
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(MaxConnections);
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        acceptThread = new Thread(Accept) { IsBackground = true, Name = "SpectreReplay.RenderControl" };
        try { acceptThread.Start(); }
        catch { listener.Stop(); throw; }
    }

    private static long Deadline() => Stopwatch.GetTimestamp() + TimeoutMs * Stopwatch.Frequency / 1000;
    private static int Remaining(long deadline)
        => (int)Math.Max(0, Math.Min(TimeoutMs, (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency));

    private void Accept()
    {
        while (true)
        {
            TcpClient client;
            try { client = listener.AcceptTcpClient(); }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
            bool accepted;
            lock (gate)
            {
                if (stopped) { client.Close(); return; }
                accepted = clients.Count < MaxConnections;
                if (accepted) clients.Add(client);
            }
            if (accepted) ThreadPool.QueueUserWorkItem(_ => Serve(client));
            else
            {
                try { Write(client, Reply(null, RenderControlResult.Failure("too_many_connections"))); }
                catch (Exception) { }
                finally { client.Close(); }
            }
        }
    }

    private void Serve(TcpClient client)
    {
        try
        {
            string id = null;
            RenderControlRequest request;
            string error;
            try { request = Parse(Read(client), out id, out error); }
            catch (InvalidDataException) { request = null; error = "invalid_frame"; }
            catch (JsonException) { request = null; error = "invalid_json"; }
            catch (DecoderFallbackException) { request = null; error = "invalid_utf8"; }
            if (request == null) { Write(client, Reply(id, RenderControlResult.Failure(error))); return; }
            Work work = null;
            bool schedule = false;
            string rejection = null;
            lock (gate)
            {
                if (stopped) rejection = "disabled";
                else if (recent.TryGetValue(request.RequestId, out work))
                {
                    if (work.Request.Command != request.Command || work.Request.JobId != request.JobId)
                        rejection = "request_id_conflict";
                }
                else if (pending >= MaxPending) rejection = "queue_full";
                else
                {
                    foreach (string key in recent.Where(p => p.Value.State >= 2).Select(p => p.Key).Take(Math.Max(0, recent.Count - MaxRecent + 1)).ToArray())
                        recent.Remove(key);
                    work = new Work { Request = request, Deadline = Deadline() };
                    recent.Add(request.RequestId, work);
                    queued.RemoveAll(w => w.State >= 2);
                    queued.Add(work);
                    pending++;
                    if (!dispatchPosted) { dispatchPosted = true; schedule = true; }
                }
            }
            if (rejection != null) { Write(client, Reply(id, RenderControlResult.Failure(rejection))); return; }
            if (schedule)
            {
                try { post(Drain); }
                catch
                {
                    lock (gate)
                    {
                        dispatchPosted = false;
                        foreach (Work item in queued) Expire(item, "unavailable");
                        queued.Clear();
                    }
                }
            }
            string response;
            lock (gate)
            {
                while (work.Response == null)
                {
                    int remaining = Remaining(work.Deadline);
                    if (remaining == 0)
                    {
                        Expire(work, "timeout");
                        break;
                    }
                    Monitor.Wait(gate, remaining);
                }
                response = work.Response ?? Reply(id, RenderControlResult.Failure("pending"));
            }
            Write(client, response);
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            lock (gate) clients.Remove(client);
            client.Close();
        }
    }

    private void Drain()
    {
        lock (gate)
        {
            var batch = queued.ToArray();
            queued.Clear();
            dispatchPosted = false;
            foreach (Work work in batch) Execute(work);
        }
    }

    private void Execute(Work work)
    {
        // The lock makes stop/generation invalidation and pending->claimed indivisible.
        // Keeping it through the short main-thread handler forbids starts after Dispose has returned.
        lock (gate)
        {
            if (stopped) { Expire(work, "disabled"); return; }
            if (Remaining(work.Deadline) == 0) { Expire(work, "timeout"); return; }
            if (Interlocked.CompareExchange(ref work.State, 1, 0) != 0) return;
            pending--;
            RenderControlResult result;
            try { result = handle(work.Request) ?? RenderControlResult.Failure("internal_error"); }
            catch { result = RenderControlResult.Failure("internal_error"); }
            work.Response = Reply(work.Request.RequestId, result);
            work.State = 2;
            Monitor.PulseAll(gate);
        }
    }

    private void Expire(Work work, string error)
    {
        lock (gate)
        {
            if (Interlocked.CompareExchange(ref work.State, 3, 0) != 0) return;
            pending--;
            work.Response = Reply(work.Request.RequestId, RenderControlResult.Failure(error));
            Monitor.PulseAll(gate);
        }
    }

    private RenderControlRequest Parse(string json, out string id, out string error)
    {
        id = null; error = "invalid_request";
        using var reader = new JsonTextReader(new StringReader(json)) { MaxDepth = 4 };
        var root = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (reader.Read()) return null;
        if (root["token"]?.Type != JTokenType.String || !Authenticate((string)root["token"]))
        { error = "unauthorized"; return null; }
        if (root["requestId"]?.Type != JTokenType.String || !ValidId((string)root["requestId"])) return null;
        id = (string)root["requestId"];
        if (root["version"]?.Type != JTokenType.Integer || (double)root["version"] != 1)
        { error = "unsupported_version"; return null; }
        if (root.Properties().Any(p => p.Name != "token" && p.Name != "requestId" && p.Name != "version" && p.Name != "command" && p.Name != "jobId")) return null;
        if (root["command"]?.Type != JTokenType.String) return null;
        string command = (string)root["command"];
        if (command != "start" && command != "status" && command != "cancel") { error = "unknown_command"; return null; }
        string jobId = null;
        if (root.TryGetValue("jobId", out JToken job))
        {
            if (job.Type != JTokenType.String || !ValidId((string)job) || command == "start") return null;
            jobId = (string)job;
        }
        if (command == "cancel" && jobId == null) return null;
        return new RenderControlRequest(id, command, jobId);
    }

    private bool Authenticate(string token)
    {
        if (token.Length != Token.Length) return false;
        int difference = 0;
        for (int i = 0; i < Token.Length; i++) difference |= Token[i] ^ token[i];
        return difference == 0;
    }
    private static bool ValidId(string id) => id.Length > 0 && id.Length <= 128 && !id.Any(char.IsControl);

    private static string Read(TcpClient client)
    {
        var bytes = new byte[MaxFrame];
        int count = 0;
        bool oversized = false;
        long deadline = Deadline();
        NetworkStream stream = client.GetStream();
        while (true)
        {
            int remaining = Remaining(deadline);
            if (remaining == 0) throw new IOException("Read deadline");
            stream.ReadTimeout = Math.Max(1, remaining);
            int value = stream.ReadByte();
            if (value < 0) throw new InvalidDataException("Missing newline");
            if (value == '\n')
            {
                if (oversized) throw new InvalidDataException("Frame too large");
                return new UTF8Encoding(false, true).GetString(bytes, 0, count);
            }
            if (count == bytes.Length) oversized = true;
            else if (!oversized) bytes[count++] = (byte)value;
        }
    }

    private static void Write(TcpClient client, string reply)
    {
        NetworkStream stream = client.GetStream();
        stream.WriteTimeout = TimeoutMs;
        byte[] bytes = Encoding.UTF8.GetBytes(reply + "\n");
        stream.Write(bytes, 0, bytes.Length);
    }

    private static string Reply(string requestId, RenderControlResult result)
    {
        var json = new JObject { ["version"] = 1, ["requestId"] = requestId, ["ok"] = result.Error == null };
        if (result.Error != null) json["error"] = result.Error;
        if (result.JobId != null) json["jobId"] = result.JobId;
        if (result.State != null) json["state"] = result.State;
        json["progress"] = result.Progress;
        if (result.State == "completed" && result.Output != null) json["output"] = result.Output;
        return json.ToString(Formatting.None);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (stopped) return;
            stopped = true;
            listener.Stop();
            foreach (TcpClient client in clients) client.Close();
            foreach (Work work in recent.Values) Expire(work, "disabled");
            recent.Clear();
        }
    }
}
