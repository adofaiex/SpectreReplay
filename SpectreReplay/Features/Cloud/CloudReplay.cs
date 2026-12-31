using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using SpectreReplay.Features.Replay;
using SpectreReplay.Features.VideoRender;

namespace SpectreReplay.Features.Cloud
{
    /// <summary>
    /// 回放的 Steam 云同步（业务层）：把 <see cref="SteamCloud"/> 的裸文件操作
    /// 组合成"保存即上云 / 启动时按需回填"两件事。
    ///
    /// 云端布局：<c>SpectreReplay/Replays/&lt;回放文件名&gt;</c>；旁挂键音以回放元数据
    /// 的 <c>KeybdSoundFileName</c> 为准。与游戏自身 Auto-Cloud 的 <c>User/*.sav</c> 完全隔离。
    ///
    /// **上传是"写进本地云缓存"，不是"传完才算成功"。** Steam 客户端在
    /// 游戏退出时统一批量上传（实测日志：HTTP upload ... success → Upload OK）。
    /// 所以这里同步调用不会卡网络，强杀进程也不会丢——缓存里的改动下次启动会补传。
    /// </summary>
    internal static class CloudReplay
    {
        /// <summary>
        /// 键盘音上云的体积上限（48 MB）。
        ///
        /// 不回传太大的理由有二：① Steam 单文件硬上限 100 MiB，长录音会撞上；
        /// ② 这是在保存回放的那一帧同步读+写的，几十 MB 的 wav 会让结算画面
        /// 卡一下。48 MB 覆盖十几分钟的录音，同时离硬上限还留了一倍余量——
        /// 实测玩家的正常录音就在 12～25 MB 这一档，设 24 MB 会把它们挡在外面。
        /// 回放本体是压缩过的几十 KB～几 MB，从来不设限。
        /// </summary>
        internal const int MaxWavBytes = 48 * 1024 * 1024;

        /// <summary>云端体积/数量软阈值（只用于 UI 提醒，不做任何自动删除）。</summary>
        internal const int SoftCount = 300;
        internal const long SoftBytes = 700L * 1024 * 1024;

        /// <summary>
        /// 模组自身配置文件在云端的名字：<c>SpectreReplay/Configs.json</c>。
        ///
        /// 故意**不放在 <c>Replays/</c> 下**：那个目录是「一局回放 + 同名 wav」的
        /// 集合，回放列表/统计/批量补传都按它枚举；配置混进去会被当成一份坏回放
        /// 列出来，或者被「云端已有同名文件」的判据顺手跳过。
        /// </summary>
        internal const string RemoteConfigName = SteamCloud.RemoteRoot + "/Configs.json";

        /// <summary>两次配置上传之间的最小间隔（毫秒）。</summary>
        private const int ConfigUploadIntervalMs = 5000;

        // ── 配置文件上传的去重 / 节流状态 ───────────────────────────────────
        //
        // 设置页每拨一下开关就会调一次 ConfigManager.SaveConfigs，不节流的话拨十下
        // 就是十次「读全文件 + 一次 P/Invoke + 一次字节封送」。三个字段各管一件事：
        //   _configUploaded  上次真正写进云端的那份内容（逐字节比较，相同就整段跳过）
        //   _configUploadTick 上次尝试上传的时刻（失败的也记，坏文件不该被反复重试）
        //   _configPending   因节流窗口被推迟的「最后一次改动」，由补传协程收尾
        private static int _configUploadTick = int.MinValue;
        private static byte[] _configUploaded;
        private static bool _configPending;
        private static bool _configPumpActive;
        // 补传协程的启动时刻：仅用于「泵被销毁、finally 没跑到」时的自愈判定
        private static int _configPumpStartTick;
        // 「启动时从云端恢复配置」是否已给出结论。未落定前一律不上传：
        // 否则「本地配置缺失 + Steam 比设置页晚就绪 + 玩家先改了一项」会把
        // 云端那份还没读过的备份用一份近乎默认的配置覆盖掉，之后再也恢复不回来。
        private static bool _configRestoreSettled;
        private static bool _configRestoreWindowActive;
        private static bool _configRestoreScheduled;
        private static bool _configLocalMissingAtStartup;
        private static bool _configCanSnapshotDefaults;
        private static bool _configInitializing;
        private static bool _configApplyingRestore;
        private static byte[] _configStartupGenerated;
        private static int _restoreGeneration;
        private static bool _startupRestoreEnabled;

        /// <summary>云端回放统计（UI 每帧要读，必须缓存）。</summary>
        internal struct Stats
        {
            internal bool Ready;       // steam_api64 可用
            internal bool AppEnabled;  // 本游戏的云同步在客户端里开着
            internal int Files;        // 云端回放相关文件数（含 wav）
            internal int Replays;      // 其中回放本体数
            internal long Bytes;
        }

        private static Stats _stats;
        private static int _statsTick = int.MinValue;

        /// <summary>上传结果。</summary>
        internal struct UploadResult
        {
            internal int Uploaded;
            internal int Skipped;
            internal int Failed;
            internal string LastError;
        }

        /// <summary>恢复结果。</summary>
        internal struct RestoreResult
        {
            internal int Restored;
            internal int Failed;
            internal string LastError;
        }

        internal sealed class DownloadOperation : IDisposable
        {
            internal bool IsDisposed { get; private set; }
            internal string LocalPath;
            internal string LocalWavPath;
            internal string WavName;
            internal byte[] Body;
            internal byte[] Wav;
            internal bool BodyExisted;
            internal bool BodyWritten;
            internal System.Threading.Tasks.Task<ReplayReadOperation.FileSnapshot> LocalSnapshot;
            internal ReplayReadOperation.FileSnapshot Snapshot;
            internal bool WavDownloadFailed;
            internal string WavError;
            internal System.Threading.Tasks.Task<bool> WavHashValidation;
            internal bool WavHashValidated;
            internal System.Threading.Tasks.Task<ReplayReadOperation.FileSnapshot> LocalWavSnapshotTask;
            internal ReplayReadOperation.FileSnapshot LocalWavSnapshot;
            internal System.Threading.Tasks.Task<bool> LocalWavHashValidation;
            internal System.Threading.Tasks.Task<ReplayReadOperation> Validation;

            // 下载协程、完成轮询及模组卸载均由主线程驱动。后台只负责读盘与校验。
            public void Dispose()
            {
                if (IsDisposed) return;
                IsDisposed = true;
                ReleaseSnapshot(Snapshot, LocalSnapshot);
                ReleaseSnapshot(LocalWavSnapshot, LocalWavSnapshotTask);
                Snapshot = null;
                LocalWavSnapshot = null;
                if (BodyWritten)
                {
                    Pages.Pages.InvalidateReplayList();
                    InvalidateStats();
                }
            }

            private static void ReleaseSnapshot(ReplayReadOperation.FileSnapshot snapshot,
                System.Threading.Tasks.Task<ReplayReadOperation.FileSnapshot> task)
            {
                if (snapshot != null)
                {
                    snapshot.Dispose();
                    return;
                }
                if (task == null) return;
                // 取消时读盘可能还在工作线程上，完成后仍必须接管并释放它的文件句柄。
                task.ContinueWith(completed =>
                {
                    if (completed.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                        completed.Result?.Dispose();
                }, System.Threading.CancellationToken.None,
                    System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously,
                    System.Threading.Tasks.TaskScheduler.Default);
            }
        }

        internal sealed class DeleteOperation
        {
            internal string Name;
            internal byte[] Body;
            internal System.Threading.Tasks.Task<ReplayReadOperation> Validation;
        }

        internal sealed class UploadOperation
        {
            // 同步开启时发起的任务受开关约束。原本就关闭时的显式手动请求仍可执行。
            private readonly bool startedWithSync = Settings.CloudSyncOn;
            private readonly int generation = UploadGeneration;
            internal bool IsCanceled => generation != UploadGeneration || (startedWithSync && !Settings.CloudSyncOn);

            internal string LocalPath;
            internal bool BodyUploaded;
            internal bool CloudChanged;
            internal bool ExistingCloudBodyChecked;
            internal bool WaitedForAsyncValidation;
            internal System.Threading.Tasks.Task<(byte[] Raw, string Error)> WavSnapshotTask;
            internal System.Threading.Tasks.Task<bool> WavHashValidation;
            internal System.Threading.Tasks.Task<bool> ExistingCloudWavHashValidation;
            internal byte[] ExistingCloudWavSnapshot;
            internal System.Threading.Tasks.Task<ReplayReadOperation> Validation;

            // 上传只用读出的字节。读完就关句柄，即使协程已随宿主销毁也无需等下一帧来接管。
            internal static async System.Threading.Tasks.Task<(byte[] Raw, string Error)> ReadWav(string path)
            {
                using var snapshot = await ReplayReadOperation.ReadSnapshot(path, MaxWavBytes).ConfigureAwait(false);
                return (snapshot.Raw, snapshot.Error);
            }
        }

        /// <summary>云端一局回放（列表用；只有 UI 需要的三样东西）。</summary>
        internal struct CloudEntry
        {
            internal string Name;       // 云端文件名（纯文件名，不含目录）
            internal int Size;          // 回放本体字节数（不含配套 wav）
            /// <summary>
            /// Steam 记录的写入时间（RTime32，unix 秒）；0 = 不知道。
            ///
            /// <para>文件名虽然以 <c>yyyyMMddHHmmss</c> 开头，但那是**录制端**的
            /// 本地时间，跨时区、跨机器都对不上；详情面板要显示「什么时候录的」，
            /// 应该用云端自己的时间戳。</para>
            /// </summary>
            internal uint Timestamp;
        }

        /// <summary>取云端统计（默认 2 秒缓存：OnGUI 一帧要跑好几趟）。</summary>
        internal static Stats GetStats(bool force = false)
        {
            if (!force && _statsTick != int.MinValue
                && (uint)(Environment.TickCount - _statsTick) < 2000u)
            {
                return _stats;
            }

            var s = new Stats
            {
                Ready = SteamCloud.Ready,
                AppEnabled = SteamCloud.AppCloudEnabled,
            };
            if (s.Ready)
            {
                List<SteamCloud.Entry> list = SteamCloud.List(SteamCloud.RemoteReplayDir + "/");
                s.Files = list.Count;
                foreach (var e in list)
                {
                    s.Bytes += e.Size;
                    if (!e.Name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) s.Replays++;
                }
            }

            _stats = s;
            _statsTick = Environment.TickCount;
            return s;
        }

        /// <summary>统计作废（刚写过云端后调用，让 UI 立刻反映新数字）。</summary>
        internal static void InvalidateStats()
        {
            _statsTick = int.MinValue;
            // 列表与统计是同一份云端文件的两种看法：写过云端后两者一起作废，
            // 否则会出现「状态行说 3 个回放、列表里还是 2 行」的自相矛盾。
            _listTick = int.MinValue;
        }

        private static List<CloudEntry> _listCache;
        private static int _listTick = int.MinValue;

        /// <summary>
        /// 一局回放保存成功后调用。用保存作业的元数据验证旁挂音频，并先写音频再写引用它的回放。
        /// 返回回放是否已在云端或本次写入，供保存提示使用。
        ///
        /// 绝不抛异常——本地回放已经保存成功，云同步失败不能改报本地保存失败。
        /// </summary>
        internal static bool OnReplaySaved(string replayFullPath, string wavFullPath, ReplayData savedReplay, byte[] savedBytes)
        {
            if (!Settings.CloudSyncOn) return false;
            try
            {
                if (!SteamCloud.Ready || savedReplay == null
                    || string.IsNullOrEmpty(replayFullPath) || !File.Exists(replayFullPath))
                    return false;

                string replayFileName = Path.GetFileName(replayFullPath);
                string replayName = Path.GetFileNameWithoutExtension(replayFileName);
                if (!string.Equals(savedReplay.FileName, replayName, StringComparison.Ordinal))
                {
                    Debug.LogWarning("[SpectreReplay] 云同步跳过：保存元数据与回放文件名不一致：" + replayFullPath);
                    return false;
                }

                long replayLength = new FileInfo(replayFullPath).Length;
                if (replayLength > SteamCloud.MaxFileBytes) return false;
                byte[] replayBytes = File.ReadAllBytes(replayFullPath);
                if (replayBytes.Length > SteamCloud.MaxFileBytes) return false;
                // 保存事件可重入。先核对将要上传的完整文件，再发布任何旁挂或回放。
                if (!BytesEqual(replayBytes, savedBytes))
                {
                    Debug.LogWarning("[SpectreReplay] 保存后回放已变更，跳过本次云同步：" + replayFullPath);
                    return false;
                }

                string remoteReplay = RemoteNameOf(replayFileName);
                bool replayAlreadyCloud = SteamCloud.Exists(remoteReplay, throwOnError: true);
                if (replayAlreadyCloud)
                {
                    if (!SteamCloud.Download(remoteReplay, out byte[] cloudReplay, out string readError)
                        || !BytesEqual(replayBytes, cloudReplay))
                    {
                        Debug.LogWarning("[SpectreReplay] 云端已有同名但内容不同的回放，保留云端版本并跳过本次键音补传：" + replayFileName
                            + "（" + (readError ?? "changed") + "）");
                        return false;
                    }
                }

                string wavName = SidecarWavFileName(savedReplay);
                byte[] wavBytes = null;
                if (wavName != null)
                {
                    if (string.IsNullOrEmpty(wavFullPath)
                        || !string.Equals(Path.GetFileName(wavFullPath), wavName, StringComparison.OrdinalIgnoreCase)
                        || !File.Exists(wavFullPath))
                    {
                        Debug.LogWarning("[SpectreReplay] 回放引用的旁挂键音不存在或文件名不匹配，跳过云同步：" + replayFileName);
                        return false;
                    }

                    long wavLength = new FileInfo(wavFullPath).Length;
                    if (wavLength <= 0 || wavLength > MaxWavBytes) return false;
                    wavBytes = File.ReadAllBytes(wavFullPath);
                    if (wavBytes.Length == 0 || wavBytes.Length > MaxWavBytes
                        || (!string.IsNullOrEmpty(savedReplay.KeybdSoundHash)
                            && !SpectreReplay.AudioRecorder.IsAudioDataHashMatch(wavBytes, savedReplay.KeybdSoundHash)))
                    {
                        Debug.LogWarning("[SpectreReplay] 旁挂键音内容与回放元数据不符，跳过云同步：" + wavFullPath);
                        return false;
                    }

                    string remoteWav = RemoteNameOf(wavName);
                    if (SteamCloud.Exists(remoteWav, throwOnError: true))
                    {
                        if (!SteamCloud.Download(remoteWav, out byte[] cloudWav, out string wavError))
                        {
                            Debug.LogWarning("[SpectreReplay] 读取云端同名键音失败，跳过本次回放保存："
                                + wavName + "（" + wavError + "）");
                            return false;
                        }
                        if (cloudWav == null || cloudWav.Length == 0 || cloudWav.Length > MaxWavBytes)
                        {
                            Debug.LogWarning("[SpectreReplay] 云端同名键音无效，保留云端文件并跳过本次保存：" + wavName);
                            return false;
                        }
                        bool matches = string.IsNullOrEmpty(savedReplay.KeybdSoundHash)
                            ? BytesEqual(cloudWav, wavBytes)
                            : SpectreReplay.AudioRecorder.IsAudioDataHashMatch(cloudWav, savedReplay.KeybdSoundHash);
                        if (!matches)
                        {
                            Debug.LogWarning("[SpectreReplay] 云端已有同名键音与回放元数据不符，保留云端文件并跳过本次保存："
                                + wavName + "（hash_mismatch）");
                            return false;
                        }
                    }
                    else if (!SteamCloud.Upload(remoteWav, wavBytes, out string wavUploadError))
                    {
                        Debug.LogWarning("[SpectreReplay] 键盘音上传云端失败（" + wavUploadError + "）：" + wavFullPath);
                        return false;
                    }
                }

                if (!replayAlreadyCloud && !SteamCloud.Upload(remoteReplay, replayBytes, out string replayError))
                {
                    Debug.LogWarning("[SpectreReplay] 回放上传云端失败（" + replayError + "）：" + replayFullPath);
                    return false;
                }

                InvalidateStats();
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpectreReplay] 云同步异常（不影响本地保存）：" + ex.Message);
                return false;
            }
        }

        internal static int UploadGeneration { get; private set; }

        // 关停后立即重开也不能复活旧请求，包含尚在主线程队列里等待的批次。
        internal static void CancelUploads() => UploadGeneration++;

        /// <summary>
        /// 把本地回放目录里所有**云端还没有**的回放（含同名 wav）传上去。
        /// 用于"装了 Cloud 功能之前的存量回放"一次性铺上去。
        /// </summary>
        internal static System.Collections.IEnumerator UploadAllLocalRoutine(Action<UploadResult> completed)
        {
            var result = new UploadResult();
            bool changed = false;
            if (!SteamCloud.Ready)
            {
                result.Failed++;
                result.LastError = "not_available";
                completed?.Invoke(result);
                yield break;
            }
            string directory = Settings.SavePath;
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                result.Failed++;
                result.LastError = "no_dir";
                completed?.Invoke(result);
                yield break;
            }

            var files = new List<string>();
            foreach (string extension in ReplayManager.ReadableExtensions)
            {
                try { files.AddRange(Directory.GetFiles(directory, "*" + extension)); }
                catch (Exception ex)
                {
                    result.Failed++;
                    result.LastError = ex.GetType().Name;
                    Debug.LogWarning("[SpectreReplay] 批量上传枚举回放失败：" + ex.Message);
                }
            }

            foreach (string path in files)
            {
                if (!BeginUploadOne(path, out UploadOperation operation, out string error))
                {
                    result.Failed++;
                    result.LastError = error;
                    continue;
                }
                bool operationComplete = false;
                while (!operationComplete)
                {
                    if (CompleteUploadOne(operation, out error, out _, reportChange: false))
                    {
                        operationComplete = true;
                    }
                    else if (error == "cloud_off")
                    {
                        // 整批取消，后续文件不能被当成关闭后新发起的手动上传。
                        if (changed) InvalidateStats();
                        yield break;
                    }
                    else if (string.Equals(error, "still_running", StringComparison.Ordinal))
                    {
                        yield return null;
                    }
                    else
                    {
                        result.Failed++;
                        result.LastError = error;
                        break;
                    }
                }
                changed |= operation.CloudChanged;
                if (!operationComplete) continue;
                if (operation.CloudChanged) result.Uploaded++;
                else result.Skipped++;
            }

            if (changed)
            {
                InvalidateStats();
                LogQuotaHint();
            }
            completed?.Invoke(result);
        }

        /// <summary>从回放元数据解析唯一有效的旁挂 WAV 名；嵌入音频不应另猜文件。</summary>
        private static string SidecarWavFileName(ReplayData replay)
        {
            if (replay == null || replay.KeybdAudio.HasData) return null;
            string name = replay.KeybdSoundFileName;
            return IsPureFileName(name)
                && string.Equals(Path.GetExtension(name), ".wav", StringComparison.OrdinalIgnoreCase)
                ? name : null;
        }

        /// <summary>
        /// 列出云端现有的回放，按文件名**从新到旧**排。
        ///
        /// <para>排序放在这里而不是 UI：文件名以 <c>yyyyMMddHHmmss</c> 开头，
        /// 降序就是最新在前——这是业务事实，写死一次比每处调用各排一次可靠。</para>
        ///
        /// <para>云端名字是外部数据：只接受纯文件名，且只认
        /// <see cref="ReplayManager.ReadableExtensions"/> 里的扩展名，否则配套的
        /// <c>.wav</c> 与别的杂文件都会被当成回放列出来。</para>
        ///
        /// <para>不抛异常：它跑在 OnGUI 里，异常会让 UMM 收掉整个设置面板。</para>
        /// </summary>
        internal static List<CloudEntry> ListCloudReplays()
        {
            // 2 秒缓存，与 GetStats 同一档：OnGUI 一帧要画好几趟，而
            // SteamCloud.List 是一次 P/Invoke 全量枚举 + 逐项 UTF8 封送。
            // 返回的是缓存本体，**调用方只许读、不要改**。
            if (_listCache != null
                && (uint)(Environment.TickCount - _listTick) < 2000u)
            {
                return _listCache;
            }

            var result = new List<CloudEntry>();
            if (Settings.CloudSyncOn && SteamCloud.Ready)
            {
                try
                {
                    // 重名不该出现，但云端是共享存储：真出现时只列一次。
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var e in SteamCloud.List(SteamCloud.RemoteReplayDir + "/"))
                    {
                        string name = Path.GetFileName(e.Name);
                        if (!IsReplayFile(name) || !seen.Add(name)) continue;
                        result.Add(new CloudEntry { Name = name, Size = e.Size, Timestamp = e.Timestamp });
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[SpectreReplay] 读取云端回放列表失败：" + ex.Message);
                }
            }

            result.Sort((a, b) => string.Compare(b.Name, a.Name, StringComparison.OrdinalIgnoreCase));
            _listCache = result;
            _listTick = Environment.TickCount;
            return result;
        }

        /// <summary>
        /// 云端文件名是否是一个纯文件名：非空、无目录成分、不是 . 或 ..、不含非法文件名字符。
        /// 云端名字是外部数据（别的机器写的/手改过的），这里是唯一的防线。
        ///
        /// <para><b>为什么要单独判 <c>.</c> 与 <c>..</c>：</b><c>Path.GetFileName("..")</c>
        /// 返回 <c>".."</c>、<c>Path.GetFileName(".")</c> 返回 <c>"."</c>，两者都等于自身，
        /// 光靠「取到的文件名与入参相等」这条根本挡不住。放过去的话
        /// <see cref="RemoteNameOf"/> 会拼出 <c>.../Replays/..</c>，
        /// 于是「拒绝任何路径成分」的承诺是假的。</para>
        /// </summary>
        private static bool IsPureFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name == "." || name == "..") return false;
            if (name != Path.GetFileName(name)) return false;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            return true;
        }

        /// <summary>
        /// 云端文件名是否是一份回放：纯文件名 + 可读扩展名。
        ///
        /// 与 <see cref="LoadFromCloud"/> 里的校验同源——列表在这儿把不可播的挡掉，
        /// 那边再挡一次，因为播放请求可能来自缓存下来的旧列表。
        ///
        /// <para>入参在 <see cref="ListCloudReplays"/> 里已经过 <see cref="Path.GetFileName(System.String)"/>，
        /// 本来就该是纯文件名；这里用 <see cref="IsPureFileName"/> 而不是再写一遍
        /// 相等判断，是为了让 <c>"."</c> / <c>".."</c> 这类边界只维护一份。</para>
        /// </summary>
        private static bool IsReplayFile(string name)
        {
            if (!IsPureFileName(name)) return false;
            foreach (string ext in ReplayManager.ReadableExtensions)
            {
                if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>
        /// 从云端读取回放元数据，但不装载到游戏、不写入磁盘，也不下载配套 WAV。
        /// Steam 读取留在主线程；解密和编解码交给工作线程，供详情面板使用。
        /// </summary>
        /// <param name="remoteFileName">云端文件名（不含目录），必须是纯文件名。</param>
        /// <param name="error">启动读取失败时的原因；成功启动则为 null。</param>
        // Steam access stays on the caller's main thread; crypto/codec work does not.
        internal static System.Threading.Tasks.Task<ReplayReadOperation> BeginRead(string remoteFileName, out string error)
        {
            error = null;
            if (!Settings.CloudSyncOn) { error = "cloud_off"; return null; }
            if (!SteamCloud.Ready) { error = "not_available"; return null; }
            if (!IsPureFileName(remoteFileName)) { error = "bad_name"; return null; }
            if (!SteamCloud.Download(RemoteNameOf(remoteFileName), out byte[] raw, out error)) return null;
            return ReplayReadOperation.Start(raw, remoteFileName);
        }

        /// <summary>
        /// 直接从云端装载一局回放并立即切换过去——**不落地任何文件**。
        ///
        /// <para>与 <see cref="RestoreMissing"/> 的区别是意图：那个是「把文件补回磁盘」，
        /// 这个是「我要现在看这一局」。后者不该为了播放而在玩家存档目录里留下副本，
        /// 否则云回放看得越多，本地目录越脏，且下次 <see cref="RestoreMissing"/> 会
        /// 因为「本地已有」而跳过真正该补的文件。</para>
        ///
        /// <para>失败不抛异常：调用方是 UI 点击，错误用 <paramref name="error"/> 带回去显示。</para>
        ///
        /// <para><b>键盘音同样校验。</b>云端那份是外部数据——可能是别的机器上传的、
        /// 被截断的、或旧版本写的。不校验的话坏音频会一路播成噪音，而那时没人会
        /// 想到是哈希不对。</para>
        ///
        /// <para><b>与 <see cref="PeekReplay"/> 的分工：</b>这里会装载、会改全局状态；
        /// 只想看详情就别用这个，否则「展开一行」等于把玩家正在看的回放顶掉。</para>
        /// </summary>
        /// <param name="replayData">装载结果；失败时为默认值。</param>
        /// <param name="remoteFileName">云端文件名（不含目录）。会做纯文件名校验。</param>
        /// <param name="error">失败原因；成功时为 null。</param>
        /// <param name="keybdSoundLost">
        /// 成功时：这局本来带键盘音，但最终没能播出来（云端缺文件、超限、
        /// 或哈希对不上）。画面照放，UI 需要就这一点说一句话——否则玩家
        /// 只会觉得「怎么没声音」，而原因在云端。
        /// </param>
        internal static bool LoadFromCloud(out ReplayData replayData, string remoteFileName,
            out string error, out bool keybdSoundLost, ReplayData decoded = null)
        {
            replayData = new ReplayData();
            error = null;
            keybdSoundLost = false;

            if (!Settings.CloudSyncOn)
            {
                error = "cloud_off";
                return false;
            }
            if (!SteamCloud.Ready)
            {
                error = "not_available";
                return false;
            }

            // 云端名字是外部数据：只接受纯文件名，拒绝任何路径成分
            // （与 RestoreMissing 同一条底线，否则 "../../xxx" 能越出目录）。
            if (!IsPureFileName(remoteFileName))
            {
                error = "bad_name";
                return false;
            }
            string name = remoteFileName;

            byte[] raw = null;
            if (decoded == null && !SteamCloud.Download(RemoteNameOf(name), out raw, out error))
            {
                return false;
            }

            // 先只解码、不产生任何全局副作用：拿到 KeybdAudio / KeybdSoundFileName
            // 才知道该不该去下载 wav。这一步失败就直接退出，不会留下半装载状态。
            ReplayData meta = decoded;
            if (meta == null && !ReplayManager.ReadReplayData(out meta, raw, name))
            {
                error = "decode_failed";
                return false;
            }

            byte[] wav = null;
            // 音频已经嵌在回放体内时，云端**没有也不需要**同名 .wav。
            // 照旧去下载只会白跑一次 P/Invoke（Steam 那边还会记一条「文件不存在」），
            // 再在下面打一条误导性的 warning——而这份回放其实一点都不缺声音。
            if (meta.KeybdAudio.HasData)
            {
                Debug.Log("[SpectreReplay] 键盘音来自回放体内，跳过 wav 下载：" + name);
            }
            else if (meta.KeybdSoundFileName is string wavName && !string.IsNullOrEmpty(wavName))
            {
                // 与主回放同一个判据：`".."` / `"."` 能穿过「与自身相等」那种写法，
                // 这里必须用 IsPureFileName 才能真的挡住。
                if (IsPureFileName(wavName))
                {
                    byte[] wavData;
                    string wavErr;
                    if (SteamCloud.Download(RemoteNameOf(wavName), out wavData, out wavErr))
                    {
                        if (wavData != null && wavData.Length <= MaxWavBytes)
                        {
                            wav = wavData;
                        }
                        else
                        {
                            Debug.LogWarning("[SpectreReplay] 云端键盘音过大或为空，跳过播放：" + wavName);
                        }
                    }
                    else
                    {
                        // wav 缺失不是致命错误：画面照放，只是没声音。
                        Debug.LogWarning("[SpectreReplay] 云端键盘音缺失（" + wavErr + "）：" + wavName);
                    }
                }
                else
                {
                    Debug.LogWarning("[SpectreReplay] 云端回放记录的键盘音文件名不合法，已忽略：" + wavName);
                }
            }

            if (!ReplayManager.LoadReplayFromMemory(out replayData, raw, name, wav, decoded: meta))
            {
                error = "load_failed";
                return false;
            }

            // 「本该有键盘音、最后却没有」才算丢失。用 HasKeybdSound 而不是
            // wav != null：引擎还会校验哈希，wav 下回来了但和元数据对不上时
            // 同样等于没声音，而那种情况不看这里根本不会有人发现。
            //
            // 「本该有」有两种来源：元数据记了 wav 文件名（旧格式，靠云端那份 .wav），
            // 或者音频已经嵌在回放体内（新格式，不需要任何额外文件）。后者若仍按
            // 「没 wav 就算丢」来判，会给嵌入型回放报一条假提示——它的声音一直都在。
            // 而嵌入型一旦真的解不出声音（HasKeybdSound == false），那是回放体本身
            // 出了问题，不是「云端缺 wav」，所以也不归到这条提示上。
            bool expectedKeybdSound = !string.IsNullOrEmpty(meta.KeybdSoundFileName)
                || meta.KeybdAudio.HasData;
            keybdSoundLost = expectedKeybdSound
                && !meta.KeybdAudio.HasData
                && !SpectreState.HasKeybdSound;
            return true;
        }

        /// <summary>
        /// 把云端的**一份**回放（连配套键盘音）下载到本地保存目录。
        ///
        /// <para>与 <see cref="RestoreMissing"/> 是同一件事的两个粒度：那个是「把丢的
        /// 都补回来」，这个是「我就要这一份」。**同样不覆盖本地已有文件**——本地那份是
        /// 玩家实际在用的，云端那份可能来自另一台机器；真要覆盖就先删本地再下。</para>
        ///
        /// <para>回放本体落地之后，键盘音失败只记日志、不算整次下载失败：画面能看，
        /// 只是没声音，这与 <see cref="LoadFromCloud"/> 对同一件事的处理保持一致。</para>
        /// </summary>
        internal static bool BeginDownloadOne(string remoteName, out DownloadOperation operation,
            out string error, out bool alreadyLocal)
        {
            operation = null;
            error = null;
            alreadyLocal = false;
            try
            {
                if (!SteamCloud.Ready) { error = "not_available"; return false; }
                if (!IsPureFileName(remoteName)) { error = "bad_name"; return false; }
                string dir = Settings.SavePath;
                if (string.IsNullOrEmpty(dir)) { error = "no_dir"; return false; }
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                string localPath = Path.Combine(dir, remoteName);
                bool bodyExisted = File.Exists(localPath);
                bool wavBody = remoteName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);
                byte[] body = null;
                System.Threading.Tasks.Task<ReplayReadOperation> validation = null;
                if (!bodyExisted)
                {
                    if (!SteamCloud.Download(RemoteNameOf(remoteName), out body, out error)) return false;
                    if (body == null || body.Length == 0) { error = "empty_file"; return false; }
                    int maxBodyBytes = wavBody ? MaxWavBytes : BoundedFile.MaxReplayBytes;
                    if (body.Length > maxBodyBytes) { error = "too_large"; return false; }
                    if (!wavBody) validation = ReplayReadOperation.Start(body, remoteName);
                }
                else if (!wavBody)
                {
                    // 元数据而非云文件名决定旁挂 WAV；异步读取现有本体，避免在界面线程二次解码。
                    validation = ReplayReadOperation.Start(localPath);
                }

                operation = new DownloadOperation
                {
                    LocalPath = localPath,
                    Body = body,
                    BodyExisted = bodyExisted,
                    Validation = validation
                };
                // 是否实际补到 WAV 要等解码完成后才知道，由 CompleteDownloadOne 给最终结论。
                alreadyLocal = bodyExisted && validation == null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name;
                return false;
            }
        }

        internal static bool CompleteDownloadOne(DownloadOperation operation,
            out string error, out bool alreadyLocal)
        {
            error = null;
            alreadyLocal = false;
            if (operation == null) { error = "not_available"; return false; }
            if (operation.IsDisposed) { error = "canceled"; return false; }
            try
            {
                ReplayData replay = null;
                ReplayReadOperation validation = null;
                if (operation.Validation != null)
                {
                    if (!operation.Validation.IsCompleted)
                    {
                        error = "still_running";
                        return false;
                    }
                    validation = operation.Validation.GetAwaiter().GetResult();
                    if (validation.Data == null) { error = "decode_failed"; return false; }
                    replay = validation.Data;
                }
                bool localExists = File.Exists(operation.LocalPath);
                if (operation.BodyExisted && !localExists)
                {
                    error = "local_missing";
                    return false;
                }

                // Never pair metadata from the cloud snapshot with a different local body
                // that appeared while validation was pending. Read the final candidate on a
                // worker so large replay files do not stall the game/UI thread.
                byte[] expectedBody = operation.Body ?? validation?.Raw;
                if (!localExists && operation.Body != null)
                {
                    operation.BodyWritten = AtomicFile.WriteNewAllBytes(operation.LocalPath, operation.Body);
                    operation.BodyExisted = true;
                }
                if (expectedBody != null)
                {
                    operation.BodyExisted = true;
                    operation.LocalSnapshot ??= ReplayReadOperation.ReadSnapshot(operation.LocalPath);
                    if (!operation.LocalSnapshot.IsCompleted)
                    {
                        error = "still_running";
                        return false;
                    }
                    try { operation.Snapshot = operation.LocalSnapshot.GetAwaiter().GetResult(); }
                    catch (Exception ex)
                    {
                        error = ex.GetType().Name;
                        return false;
                    }
                    if (operation.Snapshot == null || operation.Snapshot.Raw == null)
                    {
                        error = operation.Snapshot?.Error ?? "read_failed";
                        return false;
                    }
                    if (!BytesEqual(expectedBody, operation.Snapshot.Raw))
                    {
                        error = "changed";
                        // 新写出的本体被换掉时不能报告下载成功。已有同名文件仍按本地优先处理。
                        if (operation.BodyWritten) return false;
                        replay = null;
                    }
                }
                bool wavFetched = false;
                operation.WavName = SidecarWavFileName(replay);
                if (operation.WavName != null)
                {
                    operation.LocalWavPath = Path.Combine(Path.GetDirectoryName(operation.LocalPath), operation.WavName);
                    try
                    {
                        // 解码完成后才按元数据取音频；Steam 调用仍留在主线程。
                        if (operation.LocalWavSnapshotTask != null || File.Exists(operation.LocalWavPath))
                        {
                            operation.LocalWavSnapshotTask ??= ReplayReadOperation.ReadSnapshot(operation.LocalWavPath, MaxWavBytes);
                            if (!operation.LocalWavSnapshotTask.IsCompleted)
                            {
                                error = "still_running";
                                return false;
                            }
                            operation.LocalWavSnapshot = operation.LocalWavSnapshotTask.GetAwaiter().GetResult();
                            if (operation.LocalWavSnapshot?.Raw == null)
                            {
                                error = operation.LocalWavSnapshot?.Error ?? "read_failed";
                                return false;
                            }
                            if (!string.IsNullOrEmpty(replay.KeybdSoundHash))
                            {
                                byte[] localWav = operation.LocalWavSnapshot.Raw;
                                operation.LocalWavHashValidation ??= System.Threading.Tasks.Task.Run(() =>
                                    SpectreReplay.AudioRecorder.IsAudioDataHashMatch(
                                        localWav, replay.KeybdSoundHash));
                                if (!operation.LocalWavHashValidation.IsCompleted)
                                {
                                    error = "still_running";
                                    return false;
                                }
                                if (!operation.LocalWavHashValidation.GetAwaiter().GetResult())
                                {
                                    error = "local_wav_hash_mismatch";
                                    return false;
                                }
                            }
                        }
                        else
                        {
                            if (operation.Wav == null
                                && !SteamCloud.Download(RemoteNameOf(operation.WavName), out operation.Wav, out operation.WavError))
                            {
                                operation.WavDownloadFailed = !string.Equals(operation.WavError, "not_found", StringComparison.Ordinal);
                            }
                            if (operation.Wav != null)
                            {
                                if (operation.Wav.Length == 0 || operation.Wav.Length > MaxWavBytes)
                                {
                                    operation.WavDownloadFailed = true;
                                    operation.WavError = operation.Wav.Length == 0 ? "empty_file" : "too_large";
                                }
                                else if (!string.IsNullOrEmpty(replay.KeybdSoundHash) && !operation.WavHashValidated)
                                {
                                    operation.WavHashValidation ??= System.Threading.Tasks.Task.Run(() =>
                                        SpectreReplay.AudioRecorder.IsAudioDataHashMatch(operation.Wav, replay.KeybdSoundHash));
                                    if (!operation.WavHashValidation.IsCompleted)
                                    {
                                        error = "still_running";
                                        return false;
                                    }
                                    operation.WavHashValidated = operation.WavHashValidation.GetAwaiter().GetResult();
                                    if (!operation.WavHashValidated)
                                    {
                                        operation.WavDownloadFailed = true;
                                        operation.WavError = "hash_mismatch";
                                    }
                                }
                                if (!operation.WavDownloadFailed)
                                {
                                    wavFetched = AtomicFile.WriteNewAllBytes(operation.LocalWavPath, operation.Wav);
                                    if (!wavFetched)
                                    {
                                        operation.LocalWavSnapshotTask = ReplayReadOperation.ReadSnapshot(operation.LocalWavPath, MaxWavBytes);
                                        error = "still_running";
                                        return false;
                                    }
                                }
                            }
                            else if (!operation.WavDownloadFailed && operation.WavError == null)
                            {
                                operation.WavDownloadFailed = true;
                                operation.WavError = "read_failed";
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        operation.WavDownloadFailed = true;
                        operation.WavError = ex.GetType().Name;
                        Debug.LogWarning("[SpectreReplay] 云端键盘音补拉失败：" + operation.LocalWavPath + " " + ex.Message);
                    }
                }
                if (operation.WavDownloadFailed)
                    Debug.LogWarning("[SpectreReplay] 云端键盘音下载失败：" + operation.WavName + " " + operation.WavError);
                if (wavFetched && !operation.BodyWritten)
                {
                    Pages.Pages.InvalidateReplayList();
                    InvalidateStats();
                }
                alreadyLocal = operation.BodyExisted && !operation.BodyWritten && !wavFetched;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name;
                Debug.LogWarning("[SpectreReplay] 云端单份下载失败：" + ex.Message);
                return false;
            }
            finally
            {
                // Keep the no-write-sharing handle until WAV and cache commits finish.
                // A still-running operation retains it for the next UI tick.
                if (error != "still_running") operation.Dispose();
            }
        }

        /// <summary>把云端一个文件写进本地路径（单份下载的公共半步）。</summary>
        private static bool DownloadTo(string remoteFileName, string localPath, out string error)
        {
            if (!SteamCloud.Download(RemoteNameOf(remoteFileName), out byte[] data, out error))
            {
                return false;
            }
            if (data == null || data.Length == 0) { error = "empty_file"; return false; }
            // 存储层允许合法空文件；回放业务层还要拒绝截断/坏容器，不发布坏本体。
            if (!remoteFileName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
                && !ReplayManager.ReadReplayData(out _, data, remoteFileName))
            {
                error = "decode_failed";
                return false;
            }
            if (!AtomicFile.WriteNewAllBytes(localPath, data))
            {
                error = "exists";
                return false;
            }
            return true;
        }

        /// <summary>
        /// 从云端删除一份回放本体，只动云端，本地文件原样保留。
        /// 外部 WAV 可能被其他回放共享，因此始终保留。
        /// 回放元数据解码在工作线程完成；Steam 检查和删除留在调用方主线程。
        /// </summary>
        internal static bool BeginDeleteOne(string remoteName, out DeleteOperation operation, out string error)
        {
            operation = null;
            error = null;
            try
            {
                if (!SteamCloud.Ready) { error = "not_available"; return false; }
                if (!IsPureFileName(remoteName)) { error = "bad_name"; return false; }
                bool isReplay = false;
                foreach (string extension in ReplayManager.ReadableExtensions)
                    if (remoteName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) { isReplay = true; break; }
                if (!isReplay) { error = "bad_name"; return false; }
                if (!SteamCloud.TryGetEntry(RemoteNameOf(remoteName), out var entry, out error)) return false;
                // Size and RTime32 timestamp cannot distinguish two same-size replacements
                // made in the same second. If the body exceeds SteamCloud.Download's cap,
                // fail closed instead of deleting a file whose identity cannot be checked.
                if (entry.Size > SteamCloud.MaxFileBytes)
                {
                    error = "too_large_to_verify";
                    return false;
                }
                if (!SteamCloud.Download(RemoteNameOf(remoteName), out byte[] replayBytes, out error)) return false;
                operation = new DeleteOperation
                {
                    Name = remoteName,
                    Body = replayBytes,
                    Validation = replayBytes != null && replayBytes.Length > 0
                        && replayBytes.Length <= BoundedFile.MaxReplayBytes
                        ? ReplayReadOperation.Start(replayBytes, remoteName)
                        : null
                };
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name;
                Debug.LogWarning("[SpectreReplay] 云端单份删除准备失败：" + ex.Message);
                return false;
            }
        }

        internal static bool CompleteDeleteOne(DeleteOperation operation, out string error, out bool wavDeleted)
        {
            error = null;
            wavDeleted = false;
            if (operation == null) { error = "not_available"; return false; }
            try
            {
                if (operation.Validation != null && !operation.Validation.IsCompleted)
                {
                    error = "still_running";
                    return false;
                }
                if (operation.Validation != null)
                    _ = operation.Validation.GetAwaiter().GetResult();
                if (!SteamCloud.Download(RemoteNameOf(operation.Name), out byte[] currentBody, out error)) return false;
                if (!BytesEqual(operation.Body, currentBody)) { error = "changed"; return false; }
                if (!SteamCloud.Delete(RemoteNameOf(operation.Name), out error)) return false;
                // Sidecar names may be shared by other replays. Keep cloud audio files
                // because this API has no reliable ownership index to prove exclusivity.
                InvalidateStats();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name;
                Debug.LogWarning("[SpectreReplay] 云端单份删除失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 把本地**一份**回放（连配套键盘音）传到云端。
        ///
        /// <para>与 <see cref="UploadAllLocalRoutine"/> 的关系只是粒度：那个是「存量一次性铺上去」，
        /// 这个是「我刚录的这一份」。完成阶段如实区分「云端已有」与「刚补传」，
        /// **不覆盖**——与批量上传同一条判据：云端内容以先到者为准，模组不做强制覆盖同步。</para>
        /// </summary>
        internal static bool BeginUploadOne(string localPath, out UploadOperation operation, out string error)
        {
            operation = null;
            error = null;
            try
            {
                if (!SteamCloud.Ready) { error = "not_available"; return false; }
                if (string.IsNullOrEmpty(localPath) || !File.Exists(localPath)) { error = "not_found"; return false; }
                operation = new UploadOperation
                {
                    LocalPath = Path.GetFullPath(localPath),
                    Validation = ReplayReadOperation.Start(localPath)
                };
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name;
                Debug.LogWarning("[SpectreReplay] 云端上传准备失败：" + ex.Message);
                return false;
            }
        }

        internal static bool CompleteUploadOne(UploadOperation operation, out string error, out bool alreadyCloud,
            bool reportChange = true)
        {
            error = null;
            alreadyCloud = false;
            if (operation == null) { error = "not_available"; return false; }
            if (operation.IsCanceled) { error = "cloud_off"; return false; }
            if (!operation.Validation.IsCompleted) { error = "still_running"; return false; }
            try
            {
                string localPath = operation.LocalPath;
                var validation = operation.Validation.GetAwaiter().GetResult();
                ReplayData replay = validation.Data;
                if (replay == null) { error = "decode_failed"; return false; }
                byte[] replayBytes = validation.Raw;
                if (replayBytes == null) { error = "read_failed"; return false; }

                string remoteName = Path.GetFileName(localPath);
                string remoteReplay = RemoteNameOf(remoteName);
                if (!operation.ExistingCloudBodyChecked)
                {
                    if (!ValidateCloudReplayBody(remoteReplay, replayBytes, "body_conflict", out error))
                        return false;
                    operation.ExistingCloudBodyChecked = true;
                }

                string wavName = SidecarWavFileName(replay);
                string wavRemote = null;
                byte[] wavBytes = null;
                bool uploadWav = false;
                if (wavName != null)
                {
                    string wavPath = Path.Combine(Path.GetDirectoryName(localPath), wavName);
                    wavRemote = RemoteNameOf(wavName);
                    string expectedHash = replay.KeybdSoundHash;
                    if (operation.WavSnapshotTask != null || File.Exists(wavPath))
                    {
                        operation.WavSnapshotTask ??= UploadOperation.ReadWav(wavPath);
                        if (!operation.WavSnapshotTask.IsCompleted)
                        {
                            operation.WaitedForAsyncValidation = true;
                            error = "still_running";
                            return false;
                        }
                        var snapshot = operation.WavSnapshotTask.GetAwaiter().GetResult();
                        wavBytes = snapshot.Raw;
                        if (wavBytes == null || wavBytes.Length == 0)
                        {
                            error = snapshot.Error ?? "empty_file";
                            return false;
                        }
                        if (!string.IsNullOrEmpty(expectedHash))
                        {
                            operation.WavHashValidation ??= System.Threading.Tasks.Task.Run(() =>
                                SpectreReplay.AudioRecorder.IsAudioDataHashMatch(wavBytes, expectedHash));
                            if (!operation.WavHashValidation.IsCompleted)
                            {
                                operation.WaitedForAsyncValidation = true;
                                error = "still_running";
                                return false;
                            }
                            if (!operation.WavHashValidation.GetAwaiter().GetResult())
                            {
                                error = "hash_mismatch";
                                return false;
                            }
                        }
                    }

                    if (SteamCloud.Exists(wavRemote, throwOnError: true))
                    {
                        if (string.IsNullOrEmpty(expectedHash))
                        {
                            // 老回放只记录文件名。同名 WAV 可能属于另一局，不能把它配给新本体。
                            if (!SteamCloud.Download(wavRemote, out byte[] existingWav, out error)) return false;
                            if (wavBytes == null || !BytesEqual(existingWav, wavBytes))
                            {
                                error = "cloud_wav_conflict";
                                return false;
                            }
                        }
                        else
                        {
                            if (operation.ExistingCloudWavHashValidation == null)
                            {
                                if (!SteamCloud.Download(wavRemote, out byte[] cloudWav, out error)) return false;
                                if (cloudWav == null || cloudWav.Length == 0 || cloudWav.Length > MaxWavBytes)
                                {
                                    error = "cloud_wav_invalid";
                                    return false;
                                }
                                operation.ExistingCloudWavSnapshot = cloudWav;
                                operation.ExistingCloudWavHashValidation = System.Threading.Tasks.Task.Run(() =>
                                    SpectreReplay.AudioRecorder.IsAudioDataHashMatch(cloudWav, expectedHash));
                            }
                            if (!operation.ExistingCloudWavHashValidation.IsCompleted)
                            {
                                operation.WaitedForAsyncValidation = true;
                                error = "still_running";
                                return false;
                            }
                            if (!operation.ExistingCloudWavHashValidation.GetAwaiter().GetResult())
                            {
                                error = "cloud_wav_hash_mismatch";
                                return false;
                            }
                            if (!SteamCloud.Download(wavRemote, out byte[] currentCloudWav, out error)) return false;
                            if (!BytesEqual(operation.ExistingCloudWavSnapshot, currentCloudWav))
                            {
                                error = "changed";
                                return false;
                            }
                        }
                    }
                    else if (wavBytes != null)
                    {
                        uploadWav = true;
                    }
                    else if (!string.IsNullOrEmpty(expectedHash))
                    {
                        error = "not_found";
                        return false;
                    }
                }

                if (operation.WaitedForAsyncValidation)
                {
                    if (!ValidateCloudReplayBody(remoteReplay, replayBytes, "changed", out error)) return false;
                    operation.WaitedForAsyncValidation = false;
                }

                if (uploadWav)
                {
                    // Publish the validated audio before publishing a body that references it.
                    if (!SteamCloud.Upload(wavRemote, wavBytes, out error)) return false;
                    operation.CloudChanged = true;
                }

                // 上传校验用的同一份快照，避免路径上的本体被替换后错配音频。
                if (!SteamCloud.Exists(remoteReplay, throwOnError: true))
                {
                    if (!SteamCloud.Upload(remoteReplay, replayBytes, out error)) return false;
                    operation.BodyUploaded = true;
                    operation.CloudChanged = true;
                }

                alreadyCloud = !operation.CloudChanged;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name;
                Debug.LogWarning("[SpectreReplay] 云端单份上传失败：" + ex.Message);
                return false;
            }
            finally
            {
                if (error != "still_running" && reportChange && operation.CloudChanged)
                {
                    InvalidateStats();
                    LogQuotaHint();
                }
            }
        }

        private static bool ValidateCloudReplayBody(string remoteReplay, byte[] replayBytes,
            string mismatchError, out string error)
        {
            error = null;
            if (!SteamCloud.Exists(remoteReplay, throwOnError: true)) return true;
            if (!SteamCloud.Download(remoteReplay, out byte[] cloudReplay, out error)) return false;
            if (BytesEqual(replayBytes, cloudReplay)) return true;
            error = mismatchError;
            return false;
        }

        /// <summary>
        /// 把云端有、本地没有的回放（含 wav）写回本地保存目录。
        ///
        /// **只回填缺失的，绝不覆盖本地已有文件**：本地那份是玩家实际在用的，
        /// 而云端那份可能是另一台机器上的旧版本。回填目标是"文件没丢"，
        /// 不是"以云端为准做同步"——后者在没有冲突 UI 的情况下会静默吃掉本地进度。
        /// </summary>
        internal static RestoreResult RestoreMissing()
        {
            var r = new RestoreResult();
            try
            {
                if (!SteamCloud.Ready) { r.Failed++; r.LastError = "not_available"; return r; }

                string dir = Settings.SavePath;
                if (string.IsNullOrEmpty(dir))
                {
                    r.Failed++;
                    r.LastError = "no_dir";
                    return r;
                }
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                var list = SteamCloud.List(SteamCloud.RemoteReplayDir + "/", throwOnError: true);
                foreach (var e in list)
                {
                    string name = Path.GetFileName(e.Name);
                    // 云端名字是外部数据：只接受纯文件名，拒绝任何路径成分。
                    // 这里用与 LoadFromCloud / DownloadOne / DeleteOne 同一个判据（能挡 "." / ".."）；
                    // 再叠一条「取最后一个 / 之后的部分必须与 basename 相等」是**故意保留**的：
                    // Windows 上 Path.GetFileName 会把带反斜杠的名字截成 basename，只靠
                    // IsPureFileName 会把这类畸形条目悄悄改名落盘；严格相等则跳过它们。
                    if (!IsPureFileName(name)
                        || name != e.Name.Substring(e.Name.LastIndexOf('/') + 1))
                    {
                        continue;
                    }

                    string localPath = Path.Combine(dir, name);
                    if (File.Exists(localPath)) continue;   // 本地已有：不覆盖

                    try
                    {
                        if (DownloadTo(name, localPath, out string err)) r.Restored++;
                        else if (err != "exists") { r.Failed++; r.LastError = err; }
                    }
                    catch (Exception ex)
                    {
                        r.Failed++;
                        r.LastError = ex.GetType().Name;
                        Debug.LogWarning("[SpectreReplay] 云回放写回本地失败：" + localPath + " " + ex.Message);
                    }
                }

                if (r.Restored > 0)
                {
                    // 回放列表缓存要作废，否则新回填的文件在界面上要等一秒才出现
                    Pages.Pages.InvalidateReplayList();
                    InvalidateStats();
                }
            }
            catch (Exception ex)
            {
                r.Failed++;
                r.LastError = ex.GetType().Name;
                Debug.LogWarning("[SpectreReplay] 云端恢复失败：" + ex.Message);
            }
            return r;
        }

        internal static IEnumerator RestoreMissingRoutine(Action<RestoreResult> completed, Func<bool> canContinue = null)
        {
            var result = new RestoreResult();
            string dir;
            List<SteamCloud.Entry> list;
            try
            {
                if (!SteamCloud.Ready) throw new InvalidOperationException("not_available");
                dir = Settings.SavePath;
                if (string.IsNullOrEmpty(dir)) throw new InvalidOperationException("no_dir");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                list = SteamCloud.List(SteamCloud.RemoteReplayDir + "/", throwOnError: true);
            }
            catch (Exception ex)
            {
                result.Failed++;
                result.LastError = ex.Message == "not_available" || ex.Message == "no_dir"
                    ? ex.Message : ex.GetType().Name;
                completed?.Invoke(result);
                yield break;
            }

            try
            {
                foreach (var entry in list)
                {
                    if (canContinue != null && !canContinue()) yield break;
                    string name = Path.GetFileName(entry.Name);
                    if (!IsPureFileName(name)
                        || name != entry.Name.Substring(entry.Name.LastIndexOf('/') + 1)) continue;
                    string path = Path.Combine(dir, name);
                    if (File.Exists(path)) continue;
                    byte[] bytes;
                    string error;
                    bool downloaded;
                    try
                    {
                        downloaded = SteamCloud.Download(RemoteNameOf(name), out bytes, out error);
                    }
                    catch (Exception ex)
                    {
                        result.Failed++;
                        result.LastError = ex.GetType().Name;
                        Debug.LogWarning("[SpectreReplay] 云回放下载失败：" + name + " " + ex.Message);
                        continue;
                    }
                    if (!downloaded) { result.Failed++; result.LastError = error; continue; }
                    if (bytes == null || bytes.Length == 0) { result.Failed++; result.LastError = "empty_file"; continue; }

                    bool isWav = name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);
                    int maxBytes = isWav ? MaxWavBytes : BoundedFile.MaxReplayBytes;
                    if (bytes.Length > maxBytes) { result.Failed++; result.LastError = "too_large"; continue; }
                    if (!isWav)
                    {
                        var validation = ReplayReadOperation.Start(bytes, name);
                        while (!validation.IsCompleted) yield return null;
                        if (canContinue != null && !canContinue()) yield break;
                        if (validation.GetAwaiter().GetResult().Data == null)
                        {
                            result.Failed++;
                            result.LastError = "decode_failed";
                            continue;
                        }
                    }
                    if (File.Exists(path)) continue;
                    try
                    {
                        if (AtomicFile.WriteNewAllBytes(path, bytes)) result.Restored++;
                    }
                    catch (Exception ex)
                    {
                        result.Failed++;
                        result.LastError = ex.GetType().Name;
                        Debug.LogWarning("[SpectreReplay] 云回放写回本地失败：" + path + " " + ex.Message);
                    }
                }
                if (result.Restored > 0)
                {
                    Pages.Pages.InvalidateReplayList();
                    InvalidateStats();
                }
            }
            finally
            {
                completed?.Invoke(result);
            }
        }

        /// <summary>
        /// 配置文件（Configs.json）写盘成功之后调用：把这份配置写进云端缓存。
        ///
        /// <para>三件事依次发生：① 内容与上次传上去的逐字节相同 → 直接返回，连
        /// P/Invoke 都不打（设置页连拨两个开关、关窗与退出各写一次都会撞上）；
        /// ② 距上次尝试不足 5 秒 → 只记「待传」，由补传协程在窗口结束时收尾；
        /// ③ 其余情况立即上传。</para>
        ///
        /// <para><b>绝不抛异常，也绝不把失败传回去。</b>调用点在
        /// <see cref="ConfigManager.SaveConfigs"/> 的成功路径上：那里一旦抛出，玩家会
        /// 看到「设置没存上」，而本地文件其实已经写好了；返回值只是给排查用的，
        /// 保存方不该因为云同步失败而改口说本地保存失败。</para>
        /// </summary>
        /// <returns>这份内容是否已经（刚才或此前）写进云端缓存。</returns>
        internal static bool OnConfigSaved(string localPath)
        {
            // 初始化归一化不是玩家编辑；它生成的默认文件仍可被启动恢复替换。
            if (_configInitializing || _configApplyingRestore) return false;
            _configStartupGenerated = null;
            if (!Settings.CloudSyncOn || !Settings.CloudRestoreOnLoad)
            {
                _restoreGeneration++;
                _configRestoreScheduled = false;
            }
            if (!Settings.CloudSyncOn) return false;
            try
            {
                if (string.IsNullOrEmpty(localPath) || !File.Exists(localPath)) return false;

                // SteamAPI 与 Unity 协程都只该在主线程碰。SpectreAPI.SaveSettings 是
                // 对外 API，别的 mod 完全可能从后台线程调；这里转一手再干活，
                // 调用方立刻拿到返回（不为了云同步去阻塞别人的线程）。
                if (!MainThread.IsMainThread)
                {
                    MainThread.Run(() => OnConfigSaved(localPath));
                    return true;
                }

                // 启动时未开启同步/回填的会话，也可在玩家稍后启用并保存时安排恢复。
                // 窗口快照已在启动时记录，不能把这次保存产生的文件误认作启动前已有。
                ScheduleStartupRestore();
                if (!SteamCloud.Ready) return false;   // 非 Steam 版/离线：静默跳过

                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(localPath);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[SpectreReplay] 读取配置文件失败，跳过云同步（不影响本地保存）：" + ex.Message);
                    return false;
                }
                return UploadConfigBytes(localPath, bytes);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpectreReplay] 配置文件云同步异常（不影响设置保存）：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 退出前把云同步整个失能（<see cref="Main.OnQuitting"/> 在 FlushConfig 之前调用）。
        ///
        /// <para>**为什么退出路径不能再碰 Steam。** 退出时序里游戏自己的
        /// <c>SteamClient.Shutdown()</c>（scrController.OnApplicationQuit）跑在
        /// Application.quitting 事件之前——编辑器 ExitPlayMode 的崩溃栈实证：
        /// <c>Internal_ApplicationQuit → OnQuitting</c> 执行时 Steam 上下文已销毁。
        /// FlushConfig → SaveConfigs → OnConfigSaved 若在此时上传，会拿悬空的
        /// RemoteStorage 句柄调 FileWrite，原生访问违例崩掉整个进程，
        /// 托管 try/catch 拦不住（Editor.log 里只有原生栈、没有 Managed Stacktrace）。
        /// 正常 Steam 版同样存在这个窗口，只是退出时配置内容通常与运行中最后
        /// 一次上传相同、被指纹去重短路遮住了。</para>
        ///
        /// <para>退出瞬间写进云缓存的文件也来不及上传：Steam 客户端在进程退出后
        /// 才批量同步本地缓存。砍掉这次上传的代价是配置备份最多滞后一个会话——
        /// 下次会话 <c>_configUploaded</c> 从 null 起步，第一次写盘就全量补传。</para>
        /// </summary>
        internal static void PrepareForExit()
        {
            CancelStartupRestore();
            SteamCloud.Disable("quitting");
        }

        /// <summary>
        /// 现在允许上传配置吗。
        ///
        /// <para><b>为什么要有这道闸。</b>启动时有一次「从云端恢复配置」。在它给出
        /// 结论之前上传，就可能把云端那份还没读过的备份覆盖成本机的近默认配置：
        /// 触发条件是「本地配置缺失（换机）＋ Steam 比设置页晚就绪 ＋ 玩家先改了
        /// 一项」——那一下 SaveConfigs 会先让本地文件存在，恢复流程随后看到文件
        /// 已存在就永久跳过，云备份就没了。</para>
        ///
        /// <para>超时不是恢复完成；云端备份尚未确认时继续关闭自动上传，
        /// 只由安全恢复分支或用户手动上传落定。</para>
        /// </summary>
        private static bool ConfigUploadAllowedNow()
        {
            if (_configRestoreSettled) return true;
            // 关闭/取消恢复不等于读过云端备份，不能绕过缺失启动会话的冲突锁。
            // 不能用超时强行放行：本地缺失期间写出的设置可能已经与云端备份冲突，
            // 超时上传仍会把那份尚未读过的备份覆盖掉。由手动上传或安全恢复分支落定。
            Debug.Log("[SpectreReplay] 云端配置恢复尚未完成，暂不上传（避免覆盖还没读过的备份）");
            return false;
        }

        /// <summary>
        /// 按「内容指纹 + 节流窗口」决定现在传、稍后传还是不传。
        /// <paramref name="bytes"/> 为 null 时表示手头没有内容（退化到让
        /// <see cref="SteamCloud.UploadFile"/> 自己读盘）。
        /// </summary>
        private static bool UploadConfigBytes(string localPath, byte[] bytes)
        {
            if (!ConfigUploadAllowedNow()) return false;

            // ① 内容没变：整段跳过。设置页的「读-改-写」里，同一份内容被写回
            //    好几次是常态（拨开关后在别的页翻一下、关窗、退出各写一次）。
            if (bytes != null && _configUploaded != null && BytesEqual(bytes, _configUploaded))
            {
                return true;
            }

            // ② 节流：窗口内只记待传，由补传协程在窗口过去后补上最后一份。
            //    _configUploaded == null 表示这还是本次会话第一次上传，放行。
            if (_configUploaded != null
                && (uint)(Environment.TickCount - _configUploadTick) < (uint)ConfigUploadIntervalMs)
            {
                _configPending = true;
                StartConfigUploadPump();
                return false;
            }

            return UploadConfigNow(localPath, bytes);
        }

        /// <summary>
        /// 手动把当前配置上传到云端（玩家点界面上那颗按钮）。
        ///
        /// <para><b>为什么手动这条要绕开自动那条的三道关。</b>去重、节流、「启动恢复
        /// 还没落定」都是为了拦住**自动行为**误伤；一个人明确点了「上传」，这三道
        /// 关就都成了阻力：点了没反应比点了覆盖更难理解。</para>
        /// </summary>
        internal static bool UploadConfigManual(out string error)
        {
            error = null;
            if (!Settings.CloudSyncOn) { error = "cloud_off"; return false; }
            if (!SteamCloud.Ready) { error = "not_available"; return false; }

            string localPath = LocalConfigPath();
            if (string.IsNullOrEmpty(localPath) || !File.Exists(localPath))
            {
                error = "no_config";
                return false;
            }

            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(localPath);
            }
            catch (Exception ex)
            {
                error = "read_failed";
                Debug.LogWarning("[SpectreReplay] 读取本地配置失败，无法手动上传：" + ex.Message);
                return false;
            }
            if (bytes == null || bytes.Length == 0)
            {
                error = "empty_config";
                return false;
            }

            if (!SteamCloud.Upload(RemoteConfigName, bytes, out string err))
            {
                error = err ?? "upload_failed";
                Debug.LogWarning("[SpectreReplay] 手动上传配置失败（" + error + "）：" + localPath);
                return false;
            }

            // 记成「已上传」：否则紧接着的任何一次自动保存都会把同一份内容再推一遍。
            _configUploaded = bytes;
            _configUploadTick = Environment.TickCount;
            // 玩家已经明确选择「以本机这份为准」，启动恢复的闸门没必要再挡自动备份。
            FinishConfigRestore(localPath);
            // 手动这份比任何挂起的自动补传都新，清掉待传避免它反把旧内容推上去。
            _configPending = false;
            Debug.Log("[SpectreReplay] 已手动上传配置到 Steam 云（" + bytes.Length + " 字节）");
            return true;
        }

        /// <summary>
        /// 手动从云端取回配置，**覆盖本地**。
        ///
        /// <para><b>覆盖前先留一份本地备份</b>（同名 + .bak）：这是整个模组里少数
        /// 会主动推翻本地文件的地方，玩家点错一次就得能救回来。</para>
        /// </summary>
        internal static bool RestoreConfigManual(out string error)
        {
            error = null;
            if (!Settings.CloudSyncOn) { error = "cloud_off"; return false; }
            if (!SteamCloud.Ready) { error = "not_available"; return false; }

            string localPath = LocalConfigPath();
            if (string.IsNullOrEmpty(localPath))
            {
                error = "no_config_path";
                return false;
            }
            // Download already checks existence and preserves errors from the Steam query.
            if (!SteamCloud.Download(RemoteConfigName, out byte[] data, out string err)
                || data == null || data.Length == 0)
            {
                error = string.IsNullOrEmpty(err) ? "empty_config" : err;
                Debug.LogWarning("[SpectreReplay] 手动取回配置失败（" + error + "）");
                return false;
            }

            if (!ConfigManager.ValidateConfigData(data, out error))
            {
                Debug.LogWarning("[SpectreReplay] 云端配置结构无效，保留本地配置：" + error);
                return false;
            }

            bool backedUp = false;
            if (File.Exists(localPath))
            {
                try
                {
                    File.Copy(localPath, localPath + ".bak", true);
                    backedUp = true;
                    Debug.Log("[SpectreReplay] 已备份本地配置到 " + localPath + ".bak");
                }
                catch (Exception ex)
                {
                    error = "backup_failed";
                    Debug.LogWarning("[SpectreReplay] 备份本地配置失败，已中止云端恢复：" + ex.Message);
                    return false;
                }
            }

            try
            {
                AtomicFile.WriteNewAllBytes(localPath + ".restore-pending", new byte[] { 1 });
                _configRestoreSettled = false;
                _configLocalMissingAtStartup = true;
                _configStartupGenerated = null;
                _configPending = false;
                AtomicFile.WriteAllBytes(localPath, data);
            }
            catch (Exception ex)
            {
                error = "write_failed";
                Debug.LogWarning("[SpectreReplay] 写入云端配置失败：" + ex.Message);
                return false;
            }

            if (!ApplyRestoredConfig(localPath))
            {
                error = "apply_failed";
                try
                {
                    // Keep the pre-restore backup intact across retries. Never use a
                    // stale .bak if this attempt started without a local file.
                    if (backedUp)
                    {
                        AtomicFile.WriteAllBytes(localPath, File.ReadAllBytes(localPath + ".bak"));
                        ApplyRestoredConfig(localPath);
                    }
                    else File.Delete(localPath);
                }
                catch (Exception ex)
                {
                    error = "write_failed";
                    Debug.LogWarning("[SpectreReplay] Config rollback failed: " + ex.Message);
                }
                return false;
            }
            _configUploaded = data;
            FinishConfigRestore(localPath);
            _configPending = false;
            _configStartupGenerated = null;
            Debug.Log("[SpectreReplay] 已从 Steam 云手动取回配置（" + data.Length + " 字节）");
            return true;
        }

        /// <summary>
        /// 云端配置备份的元信息（有没有 / 多大 / 什么时候），给界面显示用。
        /// 任何一步失败都只返回 false，不抛异常。
        /// </summary>
        internal static bool TryGetConfigBackupInfo(out int size, out uint timestampUnix)
        {
            size = 0;
            timestampUnix = 0;
            if (!SteamCloud.Ready) return false;
            try
            {
                List<SteamCloud.Entry> list = SteamCloud.List(RemoteConfigName);
                if (list == null) return false;
                foreach (var e in list)
                {
                    // List 是前缀匹配，云端若存在 Configs.json.bak 之类会一并回来，这里只认全等。
                    if (!string.Equals(e.Name, RemoteConfigName, StringComparison.Ordinal)) continue;
                    size = e.Size;
                    timestampUnix = e.Timestamp;
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpectreReplay] 读取云端配置信息失败：" + ex.Message);
            }
            return false;
        }

        /// <summary>真正打一次云端写入（调用方已判过开关、就绪与节流）。</summary>
        private static bool UploadConfigNow(string localPath, byte[] bytes)
        {
            // 唯一的写入点，闸门放在这里才是真的拦住所有路径（补传协程也走这里）。
            if (!ConfigUploadAllowedNow()) return false;
            // 先盖时间戳再动手：失败（比如云端配额满、名字被拒）时也不该被
            // 下一次写盘立刻重试——那等于把节流绕过去了。
            _configUploadTick = Environment.TickCount;
            string err;
            try
            {
                if (bytes != null)
                {
                    // 直接用刚写下去的那串字节，不再读一次盘：中间若又被写了一次，
                    // 读盘会拿到更新的内容，而时间戳已经记在这次上传上，容易对不上。
                    if (!SteamCloud.Upload(RemoteConfigName, bytes, out err))
                    {
                        Debug.LogWarning("[SpectreReplay] 配置上传云端失败（" + err + "）：" + localPath);
                        return false;
                    }
                }
                else if (!SteamCloud.UploadFile(RemoteConfigName, localPath, out err))
                {
                    Debug.LogWarning("[SpectreReplay] 配置上传云端失败（" + err + "）：" + localPath);
                    return false;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpectreReplay] 配置上传云端异常（不影响设置保存）：" + ex.Message);
                return false;
            }

            _configUploaded = bytes;
            Debug.Log("[SpectreReplay] 配置已写入 Steam 云缓存（退出游戏时由客户端上传）："
                + (bytes != null ? bytes.Length : 0) + " 字节");
            return true;
        }

        /// <summary>
        /// 起一个短协程，在节流窗口过去后把「最后一次」配置补传上去。
        ///
        /// <para>没有这一步，节流就等于「丢掉窗口内的最后一次改动」：玩家连拨两个
        /// 开关，第二下被跳过后可能再没有新的写盘（设置页就这么关着），云端于是
        /// 永远停在第一个开关的状态——而这正是玩家换机器后会发现的差异。</para>
        ///
        /// <para>泵没装（极早期 / 关模组之后）时没有推迟能力，直接放弃这一次：
        /// 下一次写盘会重新走一遍，不会永久丢；这条路径是正常的，不打日志。</para>
        /// </summary>
        private static void StartConfigUploadPump()
        {
            // 自愈：关模组会把 MainThread 的泵整体销毁，正在等的协程的 finally
            // **不保证**跑到（Unity 停协程不一定 Dispose 迭代器）。这时
            // _configPumpActive 会永久卡在 true，之后每一次被节流的补传都不会再
            // 被安排。超过「窗口 + 3 秒余量」还挂着「在跑」，就当它已经死了；
            // 真有两条同时活着也无害——它们都在主线程上跑，先跑的那条清掉
            // _configPending 并上传，后跑的那条看到它已为 false 会立刻退出。
            if (_configPumpActive
                && (uint)(Environment.TickCount - _configPumpStartTick)
                    < (uint)(ConfigUploadIntervalMs + 3000))
            {
                return;
            }
            _configPumpActive = true;
            _configPumpStartTick = Environment.TickCount;
            try
            {
                MainThread.Run(() =>
                {
                    if (MainThread.StartCoroutine(UploadConfigWhenAllowed()) == null)
                    {
                        _configPumpActive = false;
                        _configPending = false;
                    }
                });
            }
            catch (Exception ex)
            {
                _configPumpActive = false;
                _configPending = false;
                Debug.LogWarning("[SpectreReplay] 配置延迟上传安排失败（不影响设置保存）：" + ex.Message);
            }
        }

        /// <summary>节流窗口一过就补传最后一份配置（只在 <see cref="_configPending"/> 时跑）。</summary>
        private static System.Collections.IEnumerator UploadConfigWhenAllowed()
        {
            try
            {
                while (_configPending)
                {
                    uint elapsed = (uint)(Environment.TickCount - _configUploadTick);
                    if (elapsed >= (uint)ConfigUploadIntervalMs) break;
                    float wait = (ConfigUploadIntervalMs - elapsed) / 1000f;
                    // WaitForSecondsRealtime 不受 timeScale 影响：设置页可能是暂停的
                    yield return new WaitForSecondsRealtime(wait < 0.25f ? 0.25f : wait);
                }

                if (!_configPending) yield break;
                _configPending = false;

                // 窗口期内开关可能被关掉、Steam 也可能掉线：那就什么都不做，
                // 下一次写盘会重新走完整判据。
                if (!Settings.CloudSyncOn || !SteamCloud.Ready) yield break;

                string path = LocalConfigPath();
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) yield break;

                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(path);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[SpectreReplay] 读取配置文件失败，放弃这次延迟上传：" + ex.Message);
                    yield break;
                }

                // 窗口期内玩家可能又把开关拨回去了（内容回到上次传上去的那份）：
                // 这时补传是纯粹的重复写，按同一份指纹判据跳过。
                if (_configUploaded != null && BytesEqual(bytes, _configUploaded)) yield break;

                UploadConfigNow(path, bytes);
            }
            finally
            {
                _configPumpActive = false;
            }
        }

        /// <summary>
        /// 启动时把云端那份 Configs.json 取回本地——**只补「本地没有」这一种情况**。
        ///
        /// <para>与 <see cref="RestoreMissing"/> 同一条底线：本地那份是玩家正在用的，
        /// 云端那份可能来自另一台机器（甚至是同账号下别的存档环境同步上来的旧配置），
        /// 自动覆盖等于静默吃掉玩家刚调好的设置。所以本地文件存在就什么都不做。</para>
        ///
        /// <para><b>取回后必须同时装进内存。</b>只写盘不生效的话，会被退出时的自动落盘
        /// 立刻盖掉：Main.OnQuitting → FlushConfig 无条件把内存设置写回同一路径，而
        /// 内存里此刻还是「文件缺失 → 默认值」那一份。结果不只是找回白做，还会顺着
        /// 上传把云端那份备份也改成默认值。所以写盘成功后走
        /// <see cref="ApplyRestoredConfig"/>（载入 → 归一化 → 刷新补丁开关），
        /// 与设置页保存后的收尾同一条管线。</para>
        ///
        /// <para>启动缺失事实早于 Settings.check 捕获；仅初始化产生且尚未被玩家保存过的
        /// 默认文件可按缺失恢复。任何之后的保存都会清除此豁免，继续走冲突锁。</para>
        ///
        /// <para>绝不抛异常：它挂在启动路径上，没网/Steam 未就绪都是常见情况。</para>
        /// </summary>
        /// <returns>是否真的从云端取回并写回了本地。</returns>
        internal static bool RestoreConfigIfMissing()
        {
            try
            {
                if (!SteamCloud.Ready) return false;

                string localPath = LocalConfigPath();
                if (string.IsNullOrEmpty(localPath))
                {
                    Debug.Log("[SpectreReplay] 云端配置取回跳过：拿不到本地配置路径");
                    return false;
                }
                if (File.Exists(localPath) && (!_configLocalMissingAtStartup
                    || _configStartupGenerated == null
                    || !BytesEqual(File.ReadAllBytes(localPath), _configStartupGenerated)))
                {
                    if (!_configLocalMissingAtStartup)
                    {
                        _configRestoreSettled = true;
                        return false;   // 启动前已有：绝不覆盖
                    }

                    // 启动时没有本地文件、恢复窗口内却出现了文件：这是玩家先保存了
                    // 本地改动。若云端同名文件存在，不能把它当成「本地已有」直接放行，
                    // 否则下一次自动保存就会覆盖尚未读过的云端备份。
                    if (SteamCloud.Exists(RemoteConfigName, throwOnError: true))
                    {
                        Debug.LogWarning("[SpectreReplay] 启动恢复期间本地配置先被写入，检测到云端备份；保留本地改动，等待手动上传确认本地为准");
                        return false;
                    }

                    FinishConfigRestore(localPath);
                    return false;   // 云端没有同名备份，本地改动可安全成为新备份
                }

                if (!SteamCloud.Exists(RemoteConfigName, throwOnError: true))
                {
                    Debug.Log("[SpectreReplay] 本地配置缺失，云端也没有 Configs.json（本次用默认设置）");
                    FinishConfigRestore(localPath);
                    return false;
                }

                byte[] data;
                string err;
                if (!SteamCloud.Download(RemoteConfigName, out data, out err))
                {
                    Debug.LogWarning("[SpectreReplay] 云端配置下载失败（" + err + "）：" + localPath);
                    return false;
                }
                if (data == null || data.Length == 0)
                {
                    Debug.LogWarning("[SpectreReplay] 云端配置为空，已忽略：" + RemoteConfigName);
                    return false;
                }

                if (!ConfigManager.ValidateConfigData(data, out string validationError))
                {
                    Debug.LogWarning("[SpectreReplay] 云端配置结构无效，已忽略：" + validationError);
                    return false;
                }
                string dir = Path.GetDirectoryName(localPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                AtomicFile.WriteAllBytes(localPath, data);

                // 本地这份现在与云端逐字节一致：记下来，免得紧接着的一次写盘
                // 把同一份内容再往云端重复写一遍。
                _configRestoreSettled = false;

                // **只写盘不生效的话，这次找回会在一分钟后被自己抹掉。**
                // 内存里此刻还是「配置缺失 → 默认值」那一份，而退出时
                // Main.OnQuitting → FlushConfig 会**无条件**把内存设置重写回同一路径；
                // 于是玩家一退游戏，刚找回的配置就被默认值盖掉（还会顺着上传把云端
                // 那份也改成默认值）。所以这里走与设置页保存完全相同的收尾管线
                // （见 Pages.SaveNow：载入/归一化/刷新补丁开关）。
                //
                // 原先不存在，或仍与初始化默认快照一致且未经玩家保存：不覆盖玩家改动。
                if (!ApplyRestoredConfig(localPath)) return false;
                _configUploaded = data;
                FinishConfigRestore(localPath);
                _configStartupGenerated = null;

                Debug.Log("[SpectreReplay] 已从 Steam 云取回配置文件（" + data.Length
                    + " 字节）并应用：" + localPath);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpectreReplay] 云端配置取回失败（不影响启动）：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 把刚取回的配置装进内存——否则退出时的自动落盘会用默认值把它盖掉（见
        /// <see cref="RestoreConfigIfMissing"/> 的说明）。
        ///
        /// <para>三步与「设置页保存」之后的收尾同源（见 Pages.SaveNow）：
        /// 载入 → <see cref="Settings.check"/> 归一化（键表 / 热键 / 语言）→ 刷新补丁开关。
        /// 任一步失败记日志并返回 false，调用方保持上传锁，不把未生效报告成成功。</para>
        /// </summary>
        private static bool ApplyRestoredConfig(string localPath)
        {
            bool syncWasOn = Settings.CloudSyncOn;
            _configApplyingRestore = true;
            try
            {
                // 保存仍按旧配置完成，不能先换保存路径/策略再收尾旧会话。
                if (SpectreReplay.Features.VideoRender.VideoRender.CaptureInProgress)
                    SpectreReplay.Features.VideoRender.VideoRender.CancelRender();
                SpectreState.PlayActions.StopPlaying();
                SpectreState.PlayActions.StopRecording();
                if (!ConfigManager.TryLoadConfigs(localPath, out string loadError))
                    throw new InvalidOperationException(loadError ?? "load_failed");

                string modPath = Main.Loader != null ? Main.Loader.Path : null;
                Settings.check(modPath ?? "");
                // 与去特效页关闭路径同源：仅回滚未编辑对象，编辑历史保护仍由 owner 判定。
                if (!Settings.EffectRemoverOn)
                {
                    SpectreReplay.Features.EffectRemover.EffectRemover.RestoreOriginalLevelData();
                    SpectreReplay.Features.EffectRemover.EffectRemover.RestoreEditorSaveButtons();
                }
                else SpectreReplay.Features.EffectRemover.EffectRemover.RefreshEditorSaveButtons();
                SpectreState.SetGetKeyAsyncEnabled(Settings.ReplayOn && Settings.GetDataFromAsyncInput);
                PatchShared.SpectrePatchHub.Refresh();
                Ui.OnGui.RefreshAfterConfigRestore();
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpectreReplay] 云端配置应用失败，自动上传继续关闭：" + ex.Message);
                return false;
            }
            finally
            {
                _configApplyingRestore = false;
                if (syncWasOn && !Settings.CloudSyncOn) CancelUploads();
            }
        }

        /// <summary>
        /// 本地配置文件的绝对路径：优先用 <see cref="ConfigManager.configPath"/>
        /// （与写盘同源，SaveConfigs 每次都会更新它）；没跑过 Load 时按模组目录兜底。
        /// </summary>
        private static string LocalConfigPath()
        {
            string path = ConfigManager.configPath;
            if (!string.IsNullOrEmpty(path)) return path;
            try
            {
                var loader = Main.Loader;
                if (loader != null && !string.IsNullOrEmpty(loader.Path))
                    return Path.Combine(loader.Path, "Configs.json");
            }
            catch (Exception) { }
            return null;
        }

        /// <summary>逐字节比较（配置只有几 KB，比哈希更直接、没有碰撞也没有额外分配）。</summary>
        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        /// <summary>
        /// 启动时自动回填（由 Main.OnToggle 调用）。只在开关打开时做事。
        ///
        /// 回填两样东西：模组自己的配置文件（本地缺失才取回，见
        /// <see cref="RestoreConfigIfMissing"/>）与云端有、本地没有的回放。
        ///
        /// **不能立即执行。** 模组的 OnToggle 比游戏打印
        /// "Startup: Initialize Steam SDK" 更早——那一刻 SteamAPI 还没初始化，
        /// 访问器返回空指针（实测：日志顺序 补丁挂载 → Initialize Steam SDK）。
        /// 所以这里起一个协程，每秒问一次"就绪了吗"，最多等 60 秒；就绪后
        /// 才真正回填。等不到就只记一行日志，绝不影响游戏启动。
        /// </summary>
        // Main.Load 在任何载入/归一化保存前调用；仅真正的新 Load 重建缺失快照。
        // UMM 同进程禁用/重启只取消协程，不把初始缺失/后写冲突洗成「原来就有」。
        internal static void CaptureStartupConfigState(string localPath)
        {
            CancelStartupRestore();
            _configInitializing = true;
            _configStartupGenerated = null;
            _configUploaded = null;
            _configPending = false;
            _configPumpActive = false;
            _configUploadTick = int.MinValue;
            _configRestoreWindowActive = true;
            TrackConfigRestore(localPath);
        }

        // 退出时可能写出默认配置。跨进程保留冲突锁，但绝不把上次写出的
        // 文件当成本次可替换的默认快照（其中可能已有玩家编辑）。
        private static void TrackConfigRestore(string localPath)
        {
            _configLocalMissingAtStartup = string.IsNullOrEmpty(localPath) || !File.Exists(localPath);
            _configCanSnapshotDefaults = _configLocalMissingAtStartup;
            _configRestoreSettled = false;
            if (string.IsNullOrEmpty(localPath)) return;
            string marker = localPath + ".restore-pending";
            if (!_configLocalMissingAtStartup)
            {
                _configRestoreSettled = !File.Exists(marker);
                _configLocalMissingAtStartup = !_configRestoreSettled;
                return;
            }
            try { AtomicFile.WriteNewAllBytes(marker, new byte[] { 1 }); }
            catch (Exception ex) { Debug.LogWarning("[SpectreReplay] Cannot persist config restore lock: " + ex.Message); }
        }

        private static void FinishConfigRestore(string localPath)
        {
            try { File.Delete(localPath + ".restore-pending"); }
            catch (Exception ex) { Debug.LogWarning("[SpectreReplay] Cannot remove config restore lock: " + ex.Message); }
            _configRestoreSettled = true;
            _configLocalMissingAtStartup = false;
        }

        internal static void CompleteStartupConfigInitialization()
        {
            try
            {
                string path = LocalConfigPath();
                if (_configCanSnapshotDefaults && !string.IsNullOrEmpty(path) && File.Exists(path))
                    _configStartupGenerated = File.ReadAllBytes(path);
            }
            catch (Exception ex)
            {
                // 不能证明是刚生成的默认文件时按冲突处理，绝不冒险覆盖。
                Debug.LogWarning("[SpectreReplay] 启动默认配置快照失败，保留本地配置：" + ex.Message);
            }
            finally { _configInitializing = false; }
        }

        internal static void CancelStartupRestore()
        {
            _restoreGeneration++;
            _startupRestoreEnabled = false;
            _configRestoreScheduled = false;
        }

        internal static void RestoreOnStartup()
        {
            _restoreGeneration++;
            _startupRestoreEnabled = true;
            _configRestoreScheduled = false;
            try
            {
                BeginConfigRestoreWindow();
                ScheduleStartupRestore();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpectreReplay] 启动时云回填安排失败（不影响启动）：" + ex.Message);
            }
        }

        private static bool StartupRestoreAllowed(int generation)
            => generation == _restoreGeneration && _startupRestoreEnabled
                && Settings.CloudSyncOn && Settings.CloudRestoreOnLoad;

        private static void ScheduleStartupRestore()
        {
            if (!_configRestoreWindowActive || _configRestoreScheduled || _configInitializing
                || !StartupRestoreAllowed(_restoreGeneration)) return;
            _configRestoreScheduled = true;
            // 泵没装（极早期/异常）时动作为 null：退化成「现在就试一次」。
            if (MainThread.StartCoroutine(RestoreWhenReady(_restoreGeneration)) == null)
            {
                _configRestoreScheduled = false;
                Debug.LogWarning("[SpectreReplay] 主线程协程泵尚未就绪，跳过本次自动云恢复");
            }
        }

        private static void BeginConfigRestoreWindow()
        {
            if (_configRestoreWindowActive) return;
            _configRestoreWindowActive = true;
            try
            {
                string localPath = LocalConfigPath();
                TrackConfigRestore(localPath);
            }
            catch
            {
                _configLocalMissingAtStartup = true;
                _configRestoreSettled = false;
            }
        }

        private static System.Collections.IEnumerator RestoreWhenReady(int generation)
        {
            float deadline = Time.realtimeSinceStartup + 60f;
            while (Time.realtimeSinceStartup < deadline)
            {
                // 先查开关/代际再碰 Steam；关闭后的旧协程不能借新会话就绪复活。
                if (!StartupRestoreAllowed(generation))
                {
                    if (generation == _restoreGeneration) _configRestoreScheduled = false;
                    yield break;
                }
                if (SteamCloud.Ready) break;
                yield return new WaitForSecondsRealtime(1f);
            }
            if (!StartupRestoreAllowed(generation))
            {
                if (generation == _restoreGeneration) _configRestoreScheduled = false;
                yield break;
            }
            if (!SteamCloud.Ready)
            {
                Debug.Log("[SpectreReplay] Steam 云 60 秒内未就绪（原因：" + SteamCloud.Reason
                    + "），本次跳过云回填");
                Debug.LogWarning("[SpectreReplay] 云端配置恢复超时，自动上传继续关闭，需手动上传确认本地配置");
                if (generation == _restoreGeneration) _configRestoreScheduled = false;
                yield break;
            }
            yield return DoRestoreOnceAsync(generation);
        }

        private static void DoRestoreOnce()
        {
            int generation = _restoreGeneration;
            if (!StartupRestoreAllowed(generation)) return;
            try
            {
                RestoreConfigIfMissing();
                // 取回的配置本身也可能关闭云同步/启动恢复。
                if (!StartupRestoreAllowed(generation)) return;
                RestoreResult r = RestoreMissing();
                if (r.Restored > 0)
                {
                    Debug.Log("[SpectreReplay] 已从 Steam 云回填 " + r.Restored + " 个回放文件"
                        + (r.Failed > 0 ? "（" + r.Failed + " 个失败）" : ""));
                }
                else if (r.Failed > 0)
                {
                    Debug.LogWarning("[SpectreReplay] 云回填有 " + r.Failed + " 个失败：" + r.LastError);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpectreReplay] 启动时云回填失败（不影响启动）：" + ex.Message);
            }
        }

        private static IEnumerator DoRestoreOnceAsync(int generation)
        {
            if (!StartupRestoreAllowed(generation))
            {
                if (generation == _restoreGeneration) _configRestoreScheduled = false;
                yield break;
            }
            string configError = null;
            try { RestoreConfigIfMissing(); }
            catch (Exception ex) { configError = ex.Message; }
            if (configError != null)
            {
                Debug.LogWarning("[SpectreReplay] Startup cloud config restore failed: " + configError);
                if (generation == _restoreGeneration) _configRestoreScheduled = false;
                yield break;
            }
            // Configuration conflict only blocks replacing/uploading Configs.json. Replay
            // restoration is an independent file operation and should still repopulate the
            // replay directory while preserving the player's local settings.
            if (!StartupRestoreAllowed(generation))
            {
                if (generation == _restoreGeneration) _configRestoreScheduled = false;
                yield break;
            }
            int restoreFailures = 0;
            yield return RestoreMissingRoutine(r =>
            {
                restoreFailures = r.Failed;
                if (r.Restored > 0)
                    Debug.Log("[SpectreReplay] Startup cloud restore: " + r.Restored
                        + " replay files; failed=" + r.Failed);
                else if (r.Failed > 0)
                    Debug.LogWarning("[SpectreReplay] Startup cloud restore failed: " + r.LastError);
            }, () =>
            {
                bool allowed = StartupRestoreAllowed(generation);
                if (!allowed && generation == _restoreGeneration) _configRestoreScheduled = false;
                return allowed;
            });
            if (generation == _restoreGeneration && (restoreFailures > 0 || !_configRestoreSettled))
                _configRestoreScheduled = false;
        }

        private static string RemoteNameOf(string localFileName)
            => SteamCloud.RemoteReplayDir + "/" + localFileName;

        /// <summary>超出软阈值时只在日志里说一句（UI 自己会显示当前占用）。</summary>
        private static void LogQuotaHint()
        {
            try
            {
                Stats s = GetStats(true);
                if (s.Files > SoftCount || s.Bytes > SoftBytes)
                {
                    Debug.Log("[SpectreReplay] Steam 云回放占用偏高：" + s.Files + " 个文件，"
                        + (s.Bytes / 1024 / 1024) + " MB（软阈值 " + SoftCount + " 个 / "
                        + (SoftBytes / 1024 / 1024) + " MB）");
                }
            }
            catch (Exception) { }
        }
    }
}
