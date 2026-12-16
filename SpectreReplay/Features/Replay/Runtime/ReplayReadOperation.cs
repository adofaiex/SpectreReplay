using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SpectreReplay.Features.Replay;

// Worker performs only file/crypto/codec work. Unity state is committed by the
// caller after completion. In particular, legacy high-iteration v3 files remain
// readable without running their PBKDF2 loop on the IMGUI thread.
internal sealed class ReplayReadOperation
{
    private static readonly object DecodeLock = new object();
    internal ReplayData Data { get; private set; }
    internal byte[] Raw { get; private set; }
    internal string Error { get; private set; }
    internal int WorkerThreadId { get; private set; }

    // 保持只读句柄直到调用方完成主体/旁挂文件的提交，避免比对后再次被替换。
    internal sealed class FileSnapshot : IDisposable
    {
        internal byte[] Raw;
        internal string Error;
        internal FileStream Source;
        public void Dispose() => Source?.Dispose();
    }

    internal static Task<FileSnapshot> ReadSnapshot(string path)
        => ReadSnapshot(path, BoundedFile.MaxReplayBytes);

    internal static Task<FileSnapshot> ReadSnapshot(string path, int maxBytes) => Task.Run(() =>
    {
        var snapshot = new FileSnapshot();
        try
        {
            snapshot.Source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            snapshot.Raw = BoundedFile.Read(snapshot.Source, maxBytes);
        }
        catch (Exception ex)
        {
            snapshot.Dispose();
            snapshot.Error = ex.GetType().Name;
        }
        return snapshot;
    });

    internal static Task<ReplayReadOperation> Start(string path) => RunOnWorker(() =>
    {
        var result = new ReplayReadOperation();
        result.WorkerThreadId = Thread.CurrentThread.ManagedThreadId;
        try
        {
            byte[] raw = BoundedFile.Read(path, BoundedFile.MaxReplayBytes);
            result.Raw = raw;
            result.Data = Decode(raw, path);
        }
        catch (Exception ex) { result.Error = ex.Message; }
        return result;
    });

    // Cloud APIs must be called on the Unity/Steam thread. The caller downloads
    // bytes there, then hands this immutable snapshot to the same worker decoder.
    internal static Task<ReplayReadOperation> Start(byte[] raw, string sourceName) => RunOnWorker(() =>
    {
        var result = new ReplayReadOperation();
        result.WorkerThreadId = Thread.CurrentThread.ManagedThreadId;
        try
        {
            if (raw == null) throw new InvalidDataException("replay data is missing");
            if (raw.Length > BoundedFile.MaxReplayBytes)
                throw new InvalidDataException("replay exceeds byte limit " + BoundedFile.MaxReplayBytes);
            result.Raw = raw;
            result.Data = Decode(raw, sourceName);
        }
        catch (Exception ex) { result.Error = ex.Message; }
        return result;
    });

    private static Task<ReplayReadOperation> RunOnWorker(Func<ReplayReadOperation> operation)
        => Task.Run(operation);

    private static ReplayData Decode(byte[] raw, string sourceName)
    {
        lock (DecodeLock)
        {
            if (!(sourceName ?? "").EndsWith(ReplayConstants.ExtensionNoEncrypt, StringComparison.OrdinalIgnoreCase))
            {
                string detail = null;
                raw = ReplayCrypto.Decrypt(raw, message => detail = message);
                if (raw == null) throw new InvalidDataException(detail ?? "replay decryption failed");
            }
            var loaded = ReplayDecoder.ToReplayData(ReplayDecoder.Decode(raw));
            loaded.IdentifySource(raw);
            return loaded;
        }
    }
}
