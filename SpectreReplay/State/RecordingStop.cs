using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace SpectreReplay;

// 只在主线程消费。后台 WAV 线程结束后，AudioRecorder.Cleanup 才发布结果。
internal sealed class RecordingStop
{
    internal bool IsCompleted { get; private set; }
    internal string Hash { get; private set; }
    internal bool SaveQueued;
    internal bool SaveCompleted;
    private readonly object audioLock = new object();
    internal bool DiscardRequested { get; private set; }
    internal bool IsDiscarding
    {
        get { lock (audioLock) return discarding; }
    }
    private bool discarding;
    private byte[] fileDigest;
    private long fileLength;
    // 封头线程退出前把固定 tmp.wav 转交成每局独占的文件；保存重试/下一局绝不争用。
    private volatile string audioPath;
    internal string AudioPath => audioPath;

    internal void PreserveAudio(string sourcePath)
    {
        if (string.IsNullOrEmpty(sourcePath)) return;
        string owned = sourcePath + ".recording_" + Guid.NewGuid().ToString("N") + ".wav";
        // 后台封头时记录完整 WAV 的指纹，包含未参与 PCM 校验的文件头。
        using (var stream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        using (var sha = SHA256.Create())
        {
            fileLength = stream.Length;
            fileDigest = sha.ComputeHash(stream);
            File.Move(sourcePath, owned);
        }
        // 主线程可在封头期间放弃本局。锁内只交接路径，避免慢磁盘阻塞取消。
        lock (audioLock)
        {
            audioPath = owned;
            if (!DiscardRequested) return;
            discarding = true;
        }
        FinishDiscard(owned);
    }

    internal void DiscardUnclaimedAudio()
    {
        if (SaveQueued) return;
        string owned;
        lock (audioLock)
        {
            DiscardRequested = true;
            owned = AudioPath;
            if (owned == null || discarding) return;
            discarding = true;
        }
        // F10 和录音设置回调运行在主线程。大文件交给后台核对，下一局使用独立路径。
        if (fileLength <= 1024 * 1024)
        {
            FinishDiscard(owned);
            return;
        }
        try
        {
            if (!ThreadPool.QueueUserWorkItem(_ =>
            {
                try { FinishDiscard(owned); }
                catch (Exception ex) { UnityEngine.Debug.LogWarning("[SpectreReplay] WAV cleanup: " + owned + " " + ex.Message); }
            })) throw new InvalidOperationException("Recording cleanup worker could not be queued");
        }
        catch
        {
            lock (audioLock) discarding = false;
            throw;
        }
    }

    private void FinishDiscard(string owned)
    {
        try
        {
            if (DiscardOwnedFile(owned)) audioPath = null;
        }
        finally
        {
            lock (audioLock) discarding = false;
        }
    }

    // 保存作业在后台完成后也使用封头时的完整指纹，避免为清理再次分配整段 WAV。
    internal bool DiscardOwnedFile(string path)
    {
        // 先隔离再校验，避免读完后按原路径误删刚换入的文件。
        string held = path + ".discard." + Guid.NewGuid().ToString("N") + ".wav";
        try { File.Move(path, held); }
        catch (FileNotFoundException) { return true; }
        try
        {
            using var stream = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length != fileLength) return false;
            using var sha = SHA256.Create();
            if (!sha.ComputeHash(stream).AsSpan().SequenceEqual(fileDigest)) return false;
            File.Delete(held);
            return true;
        }
        finally
        {
            if (File.Exists(held))
            {
                try { File.Move(held, path); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    audioPath = held;
                    throw new IOException("Could not restore WAV. Retained recording: " + held, ex);
                }
            }
        }
    }

    private Action<string> completed;

    internal void WhenCompleted(Action<string> callback)
    {
        if (IsCompleted) callback(Hash);
        else completed += callback;
    }

    internal void Complete(string hash)
    {
        if (IsCompleted) return;
        Hash = hash;
        IsCompleted = true;
        Action<string> callback = completed;
        completed = null;
        callback?.Invoke(hash);
    }
}
