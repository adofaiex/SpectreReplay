using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace SpectreReplay.Features.Replay;

// 一次已接受的保存拥有独立快照和录音文件。只做 System/容器工作，不读 Settings 或 Unity。
// 关闭模组只停止 UI 泵，不撤销已经接受的落盘；主线程完成观察器独立存活到收尾。
internal sealed class ReplaySaveOperation
{
    private const int MaxEmbedPayloadBytes = 4 * 1024 * 1024;
    private static readonly object SaveLock = new object();
    private static readonly object PendingLock = new object();
    private static readonly HashSet<ReplaySaveOperation> Pending = new HashSet<ReplaySaveOperation>();
    private readonly ReplayData data;
    private readonly string directory, safeName, backupDirectory;
    private readonly bool noEncryption, withSound, compact;
    // 取消和首次提交竞争同一处状态转换。编码中仍可放弃，提交后不能再承诺取消。
    private const int Preparing = 0, Canceled = 1, Committing = 2;
    private int phase;
    private int cancelRequested;
    internal bool IsCanceled => Volatile.Read(ref phase) == Canceled;
    internal bool TryCancel()
    {
        if (Interlocked.CompareExchange(ref phase, Canceled, Preparing) == Preparing) return true;
        if (Volatile.Read(ref phase) == Committing)
        {
            Volatile.Write(ref cancelRequested, 1);
            return false;
        }
        return false;
    }
    internal volatile bool IsCompleted;
    internal bool Success { get; private set; }
    internal string SavedPath { get; private set; }
    internal byte[] SavedBytes { get; private set; }
    internal string WavPath { get; private set; }
    internal string Error { get; private set; }
    internal bool AudioFailed { get; private set; }
    internal bool BackupFailed { get; private set; }
    internal bool CleanupFailed { get; private set; }
    internal int WorkerThreadId { get; private set; }
    internal ReplayData SavedReplay => data;

    // 接受请求至主线程发布结果的完整生命周期，不只统计已开始写盘的线程。
    internal static bool HasPendingSaves
    {
        get { lock (PendingLock) return Pending.Count != 0; }
    }

    internal void Accept()
    {
        lock (PendingLock) Pending.Add(this);
    }

    internal void Release()
    {
        lock (PendingLock) Pending.Remove(this);
    }

    internal ReplaySaveOperation(ReplayData snapshot, string directory, string safeName,
        bool noEncryption, bool withSound, bool compact, string backupDirectory)
    {
        data = snapshot;
        this.directory = directory;
        this.safeName = safeName;
        this.noEncryption = noEncryption;
        this.withSound = withSound;
        this.compact = compact;
        this.backupDirectory = backupDirectory;
    }

    internal void Start()
    {
        if (!ThreadPool.QueueUserWorkItem(_ => Run()))
            throw new InvalidOperationException("Replay save worker could not be queued");
    }

    internal void AllowRetry()
    {
        if (Success && data.KeybdSoundStop != null) data.KeybdSoundStop.SaveCompleted = true;
        if ((!Success || CleanupFailed || AudioFailed) && data.KeybdSoundStop != null)
            data.KeybdSoundStop.SaveQueued = false;
    }

    private void Run()
    {
        // AtomicFile 的同目标 .tmp 名固定；跨局排队不能并发争用同一目标。
        lock (SaveLock) RunCore();
    }

    private void RunCore()
    {
        WorkerThreadId = Thread.CurrentThread.ManagedThreadId;
        try
        {
            if (IsCanceled) return;
            bool audioExpected = data.KeybdSoundRequested || data.KeybdSoundStop != null || data.KeybdSoundStartTick.HasValue
                || !string.IsNullOrEmpty(data.KeybdSoundFileName) || data.KeybdAudio.HasData;
            byte[] wav = null;
            if (withSound && !data.KeybdAudio.HasData && !string.IsNullOrEmpty(data.KeybdSoundFileName))
            {
                try
                {
                    string path = data.KeybdSoundStop?.AudioPath ?? data.KeybdSoundSourcePath;
                    wav = data.KeybdSoundMemory ?? (path == null ? null : BoundedFile.Read(path, BoundedFile.MaxWaveBytes));
                    if (wav?.Length > BoundedFile.MaxWaveBytes || !VerifyWav(wav, data.KeybdSoundHash))
                    {
                        wav = null;
                        AudioFailed = true;
                    }
                    else
                    {
                        int quality = compact ? KeybdAudioCodec.QualityExtreme : KeybdAudioCodec.QualityBalanced;
                        var blob = KeybdAudioCodec.Encode(wav, quality, out _, MaxEmbedPayloadBytes);
                        if (quality != KeybdAudioCodec.QualityExtreme && blob.Payload != null
                            && blob.Payload.Length > MaxEmbedPayloadBytes)
                            blob = KeybdAudioCodec.Encode(wav, KeybdAudioCodec.QualityExtreme, out _, MaxEmbedPayloadBytes);
                        if (blob.HasData && blob.Payload.Length <= MaxEmbedPayloadBytes) data.KeybdAudio = blob;
                    }
                }
                catch (Exception ex) { AudioFailed = true; Error = ex.ToString(); }
            }
            if (!withSound)
            {
                data.KeybdAudio = default;
                data.KeybdSoundFileName = null;
                data.KeybdSoundHash = null;
                data.KeybdSoundStartTick = null;
            }
            if (IsCanceled) return;
            byte[] sidecar = withSound && !data.KeybdAudio.HasData ? wav : null;
            if (withSound && !data.KeybdAudio.HasData && sidecar == null)
            {
                // 校验或读取失败时不能让回放指向目录中碰巧同名的录音。
                data.KeybdSoundFileName = null;
                data.KeybdSoundHash = null;
                data.KeybdSoundStartTick = null;
                if (AudioFailed && data.KeybdSoundStop?.AudioPath is string retainedPath)
                    Error += "\nRetained recording: " + retainedPath;
            }
            string originalName = data.FileName;
            if (!TrySavePair(originalName, sidecar))
            {
                if (IsCanceled || (sidecar == null && !data.KeybdAudio.HasData)) return;
                // 内嵌和旁挂都有可能耗尽空间。仅清空作业快照里的音轨，保留原录音供找回。
                AudioFailed = true;
                data.KeybdAudio = default;
                data.KeybdSoundFileName = null;
                data.KeybdSoundHash = null;
                data.KeybdSoundStartTick = null;
                if (!TrySavePair(originalName, null)) return;
                string retained = data.KeybdSoundStop?.AudioPath;
                if (retained != null) Error += "\nRetained recording: " + retained;
            }
            if (withSound && sidecar != null && WavPath != null) AudioFailed = false;
            Success = true;
            string owned = data.KeybdSoundStop?.AudioPath;
            if (owned == null)
            {
                if (withSound && audioExpected && !data.KeybdAudio.HasData && WavPath == null)
                    AudioFailed = true;
                return;
            }
            if (withSound && !data.KeybdAudio.HasData && WavPath == null)
            {
                AudioFailed = true;
                return;
            }
            if (wav == null)
            {
                // 主动无声保存和已嵌入的快照没有读过源 WAV。先确认已有音频确实可用。
                if (withSound && (!string.Equals(data.KeybdSoundHash, data.KeybdSoundStop.Hash, StringComparison.OrdinalIgnoreCase)
                    || !KeybdAudioCodec.TryDecodeToSamples(data.KeybdAudio, out _, out _, out _)))
                {
                    AudioFailed = true;
                    return;
                }
                try
                {
                    if (!data.KeybdSoundStop.DiscardOwnedFile(owned)) CleanupFailed = true;
                }
                catch (Exception ex)
                {
                    CleanupFailed = true;
                    Error = ex.ToString();
                }
                return;
            }
            // 读取后仍可能被同步程序换掉，只回收字节完全相同的文件。
            try
            {
                if (!AtomicFile.DiscardIfUnchanged(owned, wav)) CleanupFailed = true;
            }
            catch (Exception ex)
            {
                CleanupFailed = true;
                Error = ex.ToString();
            }
        }
        catch (Exception ex) { Error = ex.ToString(); }
        finally { IsCompleted = true; }
    }

    private bool TrySavePair(string originalName, byte[] wav)
        => TryWriteUnique(originalName, wav) || (!IsCanceled && TryWriteUnique(safeName, wav));

    private bool TryWriteUnique(string baseName, byte[] wav)
    {
        const int maxNameAttempts = 10000;
        for (int suffix = 0; suffix < maxNameAttempts && !IsCanceled; suffix++)
        {
            string name = suffix == 0 ? baseName : baseName + "_" + suffix;
            if (string.IsNullOrEmpty(name)) return false;

            data.FileName = name;
            if (data.KeybdSoundFileName != null)
                data.KeybdSoundFileName = name + ".wav";

            // 同一后缀用于主文件、备份及其旁挂，确保副本内的 WAV 引用也指向正确的文件。
            bool sidecar = wav != null;
            string extension = noEncryption ? ReplayConstants.ExtensionNoEncrypt : ReplayConstants.Extension;
            if (sidecar && File.Exists(Path.Combine(directory, data.KeybdSoundFileName)))
                continue;
            if (backupDirectory != null && (File.Exists(Path.Combine(backupDirectory, name + extension))
                || (sidecar && File.Exists(Path.Combine(backupDirectory, data.KeybdSoundFileName)))))
                continue;

            if (TryWrite(name, wav, out bool collision)) return true;
            if (collision)
            {
                if (Volatile.Read(ref cancelRequested) != 0) Volatile.Write(ref phase, Canceled);
                else Interlocked.CompareExchange(ref phase, Preparing, Committing);
            }
            if (!collision) return false;
        }
        Error = "No unused replay filename is available for " + baseName;
        return false;
    }

    private bool TryWrite(string name, byte[] wav, out bool collision)
    {
        collision = false;
        string createdWav = null;
        try
        {
            var replay = ReplayDecoder.FromReplayData(data);
            replay.EndTime = DateTimeOffset.UtcNow;
            byte[] bytes = ReplayEncoder.Encode(replay);
            if (!noEncryption) bytes = ReplayCrypto.EncryptCore(bytes);
            string path = Path.GetFullPath(Path.Combine(directory, name)
                + (noEncryption ? ReplayConstants.ExtensionNoEncrypt : ReplayConstants.Extension));
            if (Interlocked.CompareExchange(ref phase, Committing, Preparing) == Canceled) return false;
            // 先原子创建旁挂。预检之后若有人占名，就整组换后缀，绝不发布一份错指录音的回放。
            if (wav != null)
            {
                string candidate = Path.Combine(directory, data.KeybdSoundFileName);
                if (!AtomicFile.WriteNewAllBytes(candidate, wav))
                {
                    collision = true;
                    return false;
                }
                createdWav = candidate;
            }
            // 从校验到主文件和备份提交保持只读句柄。Windows 拒绝并发改写/改名，
            // 允许替换已打开文件的平台还要在发布后按路径再次核对。
            using var audio = createdWav == null ? null : File.OpenRead(createdWav);
            if (audio != null && !AtomicFile.MatchesStream(audio, wav))
            {
                collision = true;
                return false;
            }
            if (!AtomicFile.WriteNewAllBytes(path, bytes, out var published))
            {
                collision = true;
                return false;
            }
            using var replayGuard = published;
            if ((createdWav != null && !MatchesSidecar(createdWav, wav))
                || !MatchesSidecar(path, bytes)
                || (backupDirectory != null && !BackupWithStableAudio(path, createdWav, bytes, wav)))
            {
                AtomicFile.DiscardIfUnchanged(path, bytes);
                collision = true;
                return false;
            }
            SavedPath = path;
            SavedBytes = bytes;
            WavPath = createdWav;
            return true;
        }
        catch (Exception ex) { Error = ex.ToString(); return false; }
        finally
        {
            if (createdWav != null && SavedPath == null)
            {
                // 主文件竞争失败时只回收本次写入的旁挂，保留外部替换的内容。
                try { AtomicFile.DiscardIfUnchanged(createdWav, wav); }
                catch (Exception ex) { Error = ex.ToString(); }
            }
        }
    }

    private static bool MatchesSidecar(string path, byte[] expected)
    {
        try
        {
            using var input = File.OpenRead(path);
            return AtomicFile.MatchesStream(input, expected);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // 备份本身失败只需告警。备份期间主音轨被换掉则整组回滚，让调用方换名重试。
    private bool BackupWithStableAudio(string replayPath, string primaryWav, byte[] bytes, byte[] wav)
    {
        string backupWav = null;
        string backupReplay = null;
        Exception failure = null;
        try
        {
            // 从同一次编码的不可变快照创建备份，避免同步软件换入的文件污染副本。
            if (wav != null)
            {
                string candidate = Path.Combine(backupDirectory, data.KeybdSoundFileName);
                if (!AtomicFile.WriteNewAllBytes(candidate, wav)) throw new IOException("Backup exists: " + candidate);
                backupWav = candidate;
            }
            using var audio = backupWav == null ? null : File.OpenRead(backupWav);
            if (audio != null && !AtomicFile.MatchesStream(audio, wav)) throw new IOException("Backup WAV changed: " + backupWav);
            string path = Path.Combine(backupDirectory, Path.GetFileName(replayPath));
            if (!AtomicFile.WriteNewAllBytes(path, bytes, out var published)) throw new IOException("Backup exists: " + path);
            using var replayGuard = published;
            backupReplay = path;
            if (!MatchesSidecar(path, bytes)) throw new IOException("Backup replay changed: " + path);
            if (backupWav != null && !MatchesSidecar(backupWav, wav)) throw new IOException("Backup WAV changed: " + backupWav);
        }
        catch (Exception ex) { failure = ex; }

        bool mainChanged = (primaryWav != null && !MatchesSidecar(primaryWav, wav))
            || !MatchesSidecar(replayPath, bytes);
        if (!mainChanged && failure == null) return true;
        if (!mainChanged)
        {
            BackupFailed = true;
            Error = failure.ToString();
        }
        try
        {
            if (backupReplay != null) AtomicFile.DiscardIfUnchanged(backupReplay, bytes);
            if (backupWav != null) AtomicFile.DiscardIfUnchanged(backupWav, wav);
        }
        catch (Exception cleanup) { Error += "\n" + cleanup; }
        return !mainChanged;
    }

    private static bool VerifyWav(byte[] wav, string expectedHash)
    {
        if (wav == null || wav.Length <= 44 || string.IsNullOrEmpty(expectedHash)) return false;
        using var sha = SHA256.Create();
        string hash = BitConverter.ToString(sha.ComputeHash(wav, 44, wav.Length - 44))
            .Replace("-", "").ToLowerInvariant();
        return string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase);
    }
}
