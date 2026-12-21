using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Security.Cryptography;
using System.Text;
using ThreadPriority = System.Threading.ThreadPriority;
using Object = UnityEngine.Object;
using UnityEngine;

namespace SpectreReplay;

public class AudioRecorder : MonoBehaviour
{
    private static AudioRecorder _instance;
    private static string _lastDeviceWarning;

    [Header("录制配置")]
    [SerializeField]
    private int recordingFrequency = 44100;

    [SerializeField]
    private int maxRecordingLength = 10;

    [SerializeField]
    private int chunkSize = 4096;

    private HashAlgorithm hashAlgorithm;

    private readonly object hashLock = new object();

    private bool isHashFinalized = false;

    // 跨线程标志：主线程在 StopRecording 与 Cleanup 里置 false，
    // 处理线程在 StreamProcessingLoop 的 while 条件里读。**必须 volatile**——
    // 非 volatile 的字段读可以被 JIT 缓存/重排，处理线程可能迟迟看不到停止标志，
    // 于是 Join(1000) 超时后主线程还得干等它。
    //
    // volatile 不代替互斥：后台封头线程先等采集/初始化退出，再持 bufferLock
    // 收尾。磁盘 Write/Flush 没有耗时上界，主线程只能限时 Join，不能再等锁。
    private volatile bool isRecording = false;

    // 同理：主线程赋值，处理线程在循环里判空后调用 GetData
    internal volatile AudioClip recordingClip;
    private static MethodInfo _getDataMethod;

    private string microphoneDevice;
    private static string[] _validatedDeviceSnapshot;

    private Thread processingThread;

    private Thread initThread;
    private Thread finalizeThread;
    private volatile string finalizedHash;

    // 完成通知只在主线程发布，早于释放 cleanupPending；保存方因此能消费
    // 完整 WAV，下一局才获准删除/覆盖 tmp.wav。
    internal RecordingStop LastStop { get; private set; }

    // 超时的线程仍可能读取 clip 或写入缓冲区；清理完成前不得开始下一次录音。
    private bool cleanupPending;

    private bool WorkersRunning => (processingThread != null && processingThread.IsAlive)
        || (initThread != null && initThread.IsAlive)
        || (finalizeThread != null && finalizeThread.IsAlive);

    private readonly object bufferLock = new object();

    private List<byte> wavDataBuffer = new List<byte>();

    // 复用缓冲区，避免后台音频线程每 chunk 分配（反射 Invoke 调用方式保持不变）
    private float[] _sampleBuffer;
    private byte[] _byteBuffer;
    private readonly object[] _getDataArgs = new object[2];

    private FileStream fileStream;

    private string currentFilePath;

    private long wavDataSizePosition;

    internal static AudioRecorder Instance
    {
        get
        {
            if (_instance == null)
            {
                GameObject val = new GameObject("AudioRecorder");
                _instance = val.AddComponent<AudioRecorder>();
                Object.DontDestroyOnLoad(val);
            }
            return _instance;
        }
    }

    internal string AudioHash { get; private set; }

    internal float ProcessingLatency { get; private set; }

    internal bool IsRecording => isRecording;

    internal bool IsCleanupPending => cleanupPending;

    private void Awake()
    {
        if (_instance != null && _instance != this)
        {
            Object.Destroy(this.gameObject);
        }
        else
        {
            _instance = this;
        }
    }

    internal bool StartRecording(string filePath = null, string deviceName = null, int duration = 10, int frequency = 44100)
    {
        if (cleanupPending)
        {
            Debug.LogWarning("[AudioRecorder] 上次录音线程仍在收尾，本次录音未启动");
            return false;
        }
        if (isRecording)
        {
            Debug.Log("已经在录制中");
            return false;
        }
        string[] devices = Microphone.devices;
        string selectedDevice = ResolveConfiguredDevice(deviceName, devices, persist: true);
        if (string.IsNullOrEmpty(selectedDevice))
            return false;
        try
        {
            try { LastStop?.DiscardUnclaimedAudio(); }
            catch (Exception ex) { Debug.LogWarning("[AudioRecorder] 清理未保存录音失败: " + ex.Message); }
            LastStop = null;
            if (!string.Equals(selectedDevice, microphoneDevice, StringComparison.Ordinal))
            {
                if (!string.IsNullOrEmpty(microphoneDevice) && Microphone.IsRecording(microphoneDevice))
                    Microphone.End(microphoneDevice);
                microphoneDevice = selectedDevice;
            }
            lock (bufferLock)
            {
                wavDataBuffer.Clear();
                // 丢弃旧的 WAV 流之前必须先关闭：InitializeWavFile 用 FileShare.Read 打开
                // （不含 Delete），直接置 null 会让句柄泄漏——那个文件此后删不掉
                // （Windows 上 File.Delete 抛 IOException）、也写不进去。
                // 走到这里说明上一次录音没走正常的 FinalizeWavFile/Cleanup 收尾
                // （例如 StartRecording 中途失败后重试、或异常中断）。
                if (fileStream != null)
                {
                    try
                    {
                        fileStream.Close();
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[AudioRecorder] 关闭上一次残留的 WAV 流失败"
                            + "（旧的 tmp.wav 可能删不掉，本次录音会覆盖写入）: " + ex.Message);
                    }
                    fileStream = null;
                }
            }
            bool prewarmed = Microphone.IsRecording(microphoneDevice);
            currentFilePath = filePath;
            if (!prewarmed)
            {
                recordingFrequency = frequency;
                maxRecordingLength = duration;
            }
            if (!prewarmed)
            {
                Debug.Log("未能预先开始录制，可能存在卡顿");
                startMicrophone(microphoneDevice);
            }
            if (!Microphone.IsRecording(microphoneDevice))
            {
                Debug.Log("开始录制失败！");
                // 麦克风启动失败时仍需先完成已创建资源的收尾，避免残留句柄让下次
                // StartRecording 撞上无法删除的 tmp.wav。
                WaitForInitThread();
                Cleanup();
                return false;
            }
            if (recordingClip != null && recordingClip.frequency > 0)
                recordingFrequency = recordingClip.frequency;
            if (!string.IsNullOrEmpty(filePath))
            {
                initThread = new Thread(InitializeWavFile)
                {
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal
                };
                initThread.Start(filePath);
            }
            isRecording = true;
            processingThread = new Thread(StreamProcessingLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            processingThread.Start();
            // 打实际生效的采样率而非形参：预热路径下形参被忽略，打 frequency 会误导排查
            Debug.Log($"[AudioRecorder] 流式录制开始 - 设备: {microphoneDevice}, 采样率: {recordingFrequency}Hz");
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
            StopAllCoroutines();
            Cleanup();
            return false;
        }
    }

    private void StreamProcessingLoop()
    {
        // tempBuffer removed: reuse _sampleBuffer in ProcessRange
        AudioClip clip = recordingClip;
        int channels = ((clip == null) ? 1 : clip.channels);
        int lastPosition = -1;
        // 本线程是**后台线程**且没有外层兜底：未捕获的异常会一路逃出线程入口，
        // 按 CLR 语义直接终止进程 —— 一次采集期的偶发异常就会让游戏崩溃。
        // 这里兜住并退出循环（录音本来就该在 isRecording 变 false 时结束）。
        try
        {
            while (isRecording && recordingClip != null)
            {
                DateTime now = DateTime.Now;
                int position = Microphone.GetPosition(microphoneDevice);
                ProcessAvailableSamples(ref lastPosition, position, recordingClip.samples, channels);
                ProcessingLatency = (float)(DateTime.Now - now).TotalMilliseconds;
                Thread.Sleep(10);
            }

            // StopRecording 先关循环，再由封头线程 Join 本线程。趁麦克风仍在录，
            // 最后读一次环形缓冲位置，写入最近一次轮询之后到停止瞬间的样本。
            // End_microphone 的请求由 Cleanup 延后到本线程退出后执行，避免此处
            // 与主线程的 Microphone.End 竞争或在停止设备后读到无效位置。
            AudioClip finalClip = recordingClip;
            if (finalClip != null)
            {
                int finalPosition = Microphone.GetPosition(microphoneDevice);
                ProcessAvailableSamples(ref lastPosition, finalPosition, finalClip.samples, channels);
            }
        }
        catch (Exception ex)
        {
            Debug.LogError("[AudioRecorder] 音频采集线程异常，采集提前结束: " + ex);
        }
    }

    private struct SampleRanges
    {
        internal int FirstStart;
        internal int FirstEnd;
        internal int SecondStart;
        internal int SecondEnd;
    }

    // Microphone.GetPosition 返回环形 AudioClip 中的帧位置。回绕时拆成两段，
    // 其它时刻至多处理一段；无效位置不推进基线，以便后续有效采样继续接上。
    private static SampleRanges GetSampleRanges(int lastPosition, int position, int sampleCount)
    {
        if (lastPosition < 0 || position < 0 || sampleCount <= 0
            || lastPosition >= sampleCount || position >= sampleCount)
            return default;

        if (position > lastPosition)
            return new SampleRanges { FirstStart = lastPosition, FirstEnd = position };
        if (position < lastPosition)
            return new SampleRanges
            {
                FirstStart = lastPosition,
                FirstEnd = sampleCount,
                SecondStart = 0,
                SecondEnd = position
            };
        return default;
    }

    private void ProcessAvailableSamples(ref int lastPosition, int position, int sampleCount, int channels)
    {
        if (position < 0 || position >= sampleCount) return;
        if (lastPosition >= 0)
        {
            SampleRanges ranges = GetSampleRanges(lastPosition, position, sampleCount);
            if (ranges.FirstEnd > ranges.FirstStart)
                ProcessRange(ranges.FirstStart, ranges.FirstEnd, channels);
            if (ranges.SecondEnd > ranges.SecondStart)
                ProcessRange(ranges.SecondStart, ranges.SecondEnd, channels);
        }
        lastPosition = position;
    }

    private void ProcessRange(int startSample, int endSample, int channels)
    {
        int remaining = endSample - startSample;
        if (remaining > 0)
        {
            int sampleStart = startSample;
            while (remaining > 0)
            {
                int chunkLength = Mathf.Min(chunkSize, remaining);
                int needed = chunkLength * channels;
                if (_sampleBuffer == null || _sampleBuffer.Length < needed)
                    _sampleBuffer = new float[needed];
                if (_byteBuffer == null || _byteBuffer.Length < needed * 2)
                    _byteBuffer = new byte[needed * 2];
                if (_getDataMethod == null)
                    _getDataMethod = typeof(AudioClip).GetMethod("GetData", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(float[]), typeof(int) }, null);
                var clip = recordingClip;
                if (clip == null) break;
                _getDataArgs[0] = _sampleBuffer;
                _getDataArgs[1] = sampleStart;
                _getDataMethod.Invoke(clip, _getDataArgs);
                ProcessAudioChunk(_sampleBuffer, needed, channels);
                sampleStart += chunkLength;
                remaining -= chunkLength;
            }
        }
    }

    private void ProcessAudioChunk(float[] samples, int sampleCount, int channels)
    {
        byte[] bytes = _byteBuffer;
        // **必须下混成单声道。** 文件头由 CreateWAVHeader(1, ...) 固定声明为单声道，
        // 而 samples 是 AudioClip.GetData 出来的交织数据（channels 由麦克风决定）。
        // 原实现按 sampleCount 逐样本写盘，立体声设备下就产出"头是单声道、数据是
        // 双声道"的文件：播放时长只有一半（听感像 2 倍速）、音调被拉高。
        // 这里统一取各声道均值，让头部声明与落盘数据一致。
        // _byteBuffer 只增不减，实际有效字节以本次帧数为准；
        // 若按 bytes.Length 写盘/哈希，缓冲被大块撑大后每块都会把上一块的陈旧编码灌进文件
        if (channels < 1) channels = 1;
        int frames = sampleCount / channels;
        int byteCount = frames * 2;
        for (int f = 0; f < frames; f++)
        {
            int baseIndex = f * channels;
            float value;
            if (channels == 1)
            {
                value = samples[baseIndex];
            }
            else
            {
                float sum = 0f;
                for (int c = 0; c < channels; c++) sum += samples[baseIndex + c];
                value = sum / channels;
            }
            short sample = (short)Mathf.Clamp(value * 32767f, -32768f, 32767f);
            bytes[f * 2] = (byte)(sample & 0xFF);
            bytes[f * 2 + 1] = (byte)((sample >> 8) & 0xFF);
        }
        lock (bufferLock)
        {
            if (fileStream != null && fileStream.CanWrite)
            {
                if (wavDataBuffer.Count != 0)
                {
                    byte[] buffered = wavDataBuffer.ToArray();
                    fileStream.Write(buffered, 0, buffered.Length);
                    lock (hashLock)
                    {
                        if (hashAlgorithm != null && !isHashFinalized)
                        {
                            hashAlgorithm.TransformBlock(buffered, 0, buffered.Length, null, 0);
                        }
                    }
                    wavDataBuffer.Clear();
                }
                fileStream.Write(bytes, 0, byteCount);
                lock (hashLock)
                {
                    if (hashAlgorithm != null && !isHashFinalized)
                    {
                        hashAlgorithm.TransformBlock(bytes, 0, byteCount, null, 0);
                    }
                }
            }
            else
            {
                // 文件未就绪的暂存路径同样只收有效字节
                //（此路径仅持续到 init 线程发布 fileStream，通常一两个块，按字节 Add 可接受）
                for (int i = 0; i < byteCount; i++) wavDataBuffer.Add(bytes[i]);
            }
        }
    }

    private void InitializeWavFile(object obj)
    {
        // 本方法跑在后台线程上，且下面全是会抛的文件系统操作（路径非法 / 目录无权限 /
        // FileMode.Create 撞上被占用的文件）。未捕获的异常逃出线程入口会按 CLR 语义
        // **终止整个进程**——即"录不上音"会变成"游戏直接崩"。
        // stream 必须在 try 外声明：它在 try 内创建（下方 new FileStream 那行），
        // 若之后的 CreateWAVHeader / Write 抛异常，未关闭的句柄会以 FileShare.Read
        // 占住文件 ——Windows 上 File.Delete 对这种句柄直接失败，"清理陈旧 tmp.wav"会连带失效。
        FileStream stream = null;
        try
        {
            if (obj is string)
            {
                string path = (string)obj;
                string directoryName = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directoryName) && !Directory.Exists(directoryName))
                {
                    Directory.CreateDirectory(directoryName);
                }
                stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                lock (hashLock)
                {
                    hashAlgorithm = SHA256.Create();
                    isHashFinalized = false;
                    AudioHash = null;
                }
                byte[] header = CreateWAVHeader(1, recordingFrequency, 16, 0);
                stream.Write(header, 0, header.Length);
                wavDataSizePosition = stream.Position - 4;
                // 44 字节头写完后再发布 fileStream：采集线程在 bufferLock 下读它，
                // 保证 PCM 数据不会先于文件头落盘
                lock (bufferLock)
                {
                    fileStream = stream;
                }
                // 所有权已转交给 fileStream（由 Cleanup / CloseFileStreamQuietly 负责）
                stream = null;
            }
        }
        catch (Exception ex)
        {
            // 只走到这里说明"已创建但尚未交接"——必须自己关掉，否则句柄泄漏
            if (stream != null)
            {
                try { stream.Close(); }
                catch { /* 关闭失败无可挽回，日志已由下面这行记录 */ }
            }
            // 记录并放弃本次初始化：fileStream 保持 null，采集线程会走"暂存到
            // wavDataBuffer"的分支，录音流程本身继续（只是这一段音频不会落盘）。
            Debug.LogError("[AudioRecorder] WAV 文件初始化失败，本次录音将不落盘: " + ex);
        }
    }

    /// <summary>
    /// 等 init 线程收尾（它会打开 WAV 流并发布到 fileStream）。失败路径上必须先等它
    /// 结束再关流，否则关的是一个还没被赋值的 null，真正的流仍会泄漏。
    /// </summary>
    private void WaitForInitThread()
    {
        Thread t = initThread;
        if (t == null || !t.IsAlive) return;
        try
        {
            // 有界等待：init 线程只做建目录 + 写 44 字节头，正常是毫秒级；
            // 极端情况下（网络盘/杀毒软件拦截）不拖死调用方
            t.Join(2000);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[AudioRecorder] 等待 WAV 初始化线程失败"
                + "（该次初始化的结果未知，录音可能不落盘）: " + ex.Message);
        }
        finally
        {
            // Join 超时仍保留引用，由 Cleanup 的延迟回收器等待真正结束。
            if (!t.IsAlive) initThread = null;
        }
    }

    private void CloseFileStreamQuietly()
    {
        lock (bufferLock)
        {
            if (fileStream == null) return;
            try
            {
                fileStream.Close();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[AudioRecorder] 关闭 WAV 流失败（可能残留文件占用）: " + ex.Message);
            }
            fileStream = null;
        }
    }

    internal string StopRecording(bool End_microphone = false)
    {
        if (!isRecording)
        {
            return null;
        }
        isRecording = false;
        var stopped = new RecordingStop();
        LastStop = stopped;
        finalizedHash = null;
        try
        {
            finalizeThread = new Thread(FinalizeRecording)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            finalizeThread.Start();
            if (!finalizeThread.Join(1000))
                Debug.LogWarning("[AudioRecorder] 录音仍在后台封头，回放保存将等待完整音频");
        }
        catch (Exception ex)
        {
            Debug.Log(("停止录制出错: " + ex.Message));
        }
        finally
        {
            Cleanup(End_microphone);
        }
        return stopped.Hash;
    }

    private void FinalizeRecording()
    {
        try
        {
            // 只有这个后台线程可以无界等磁盘；主线程不再争抢 bufferLock。
            initThread?.Join();
            processingThread?.Join();
            lock (bufferLock)
            {
                // 初始化期间积压的最后一块也必须落盘，不能只封已有的前缀。
                if (fileStream != null && wavDataBuffer.Count > 0)
                {
                    byte[] buffered = wavDataBuffer.ToArray();
                    fileStream.Write(buffered, 0, buffered.Length);
                    lock (hashLock)
                        hashAlgorithm?.TransformBlock(buffered, 0, buffered.Length, null, 0);
                    wavDataBuffer.Clear();
                }
                finalizedHash = FinalizeWavFile();
                if (!string.IsNullOrEmpty(finalizedHash))
                    LastStop.PreserveAudio(currentFilePath);
            }
        }
        catch (Exception ex)
        {
            finalizedHash = null;
            Debug.LogError("[AudioRecorder] 音频收尾失败，回放将不附带该段录音: " + ex);
        }
        finally
        {
            // 封头失败后的 Close 也可能触发磁盘 Flush，仍由后台线程负责。
            CloseFileStreamQuietly();
        }
    }

    private string FinalizeWavFile()
    {
        if (fileStream == null)
        {
            return null;
        }
        // Length 取的是**逻辑长度**（FileStream 在 Write 时就已推进内部长度，
        // 不依赖缓冲区是否落盘），所以这里不是为了"让 Length 变准"。
        // 先 Flush 的理由是：回填头部要 seek 到文件头再写，若此时缓冲区里还压着
        // 未落盘的 PCM，后续任一步抛异常就会留下"长度字段没回填、数据也被截断"的
        // 文件；先落盘至少保证内容是完整的前缀。
        fileStream.Flush();
        long fileLength = fileStream.Length;
        long dataSizeLong = fileLength - 44;
        // RIFF 的两个长度字段是 32 位，读取端（WavLoader.ParseHeader）按有符号 int
        // 解析、负数直接判为"无效的块大小"。(int) 强转在超过 2GB 时会静默回绕成
        // 负数，等于把一个内容完好的文件写成损坏文件。这里显式夹住并报错：
        // 真正的 4GB+ 支持要换 RF64，不在本方法职责内，截断至少保证前 2GB 可读。
        if (dataSizeLong > int.MaxValue)
        {
            Debug.LogError($"[AudioRecorder] WAV 数据超过 32 位长度字段上限（{dataSizeLong} 字节），" +
                "头部按 2GB 截断，超出部分不会被加载器读取");
        }
        int dataSize = (int)Math.Min(Math.Max(0L, dataSizeLong), int.MaxValue);
        int riffSize = (int)Math.Min(Math.Max(0L, fileLength - 8), int.MaxValue);
        fileStream.Position = 4L;
        byte[] riffSizeBytes = BitConverter.GetBytes(riffSize);
        fileStream.Write(riffSizeBytes, 0, 4);
        fileStream.Position = 40L;
        byte[] dataSizeBytes = BitConverter.GetBytes(dataSize);
        fileStream.Write(dataSizeBytes, 0, 4);
        fileStream.Close();
        fileStream = null;
        lock (hashLock)
        {
            if (hashAlgorithm != null && !isHashFinalized)
            {
                hashAlgorithm.TransformFinalBlock(new byte[0], 0, 0);
                byte[] hash = hashAlgorithm.Hash;
                AudioHash = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
                isHashFinalized = true;
                Debug.Log($"[AudioRecorder] WAV文件已保存: {currentFilePath}, 大小: {dataSize}字节, SHA256: {AudioHash}");
                return AudioHash;
            }
        }
        return "";
    }

    /// <summary>WAV 头长度：录制的哈希只覆盖其后的 PCM 数据。</summary>
    private const int WavHeaderSize = 44;

    /// <summary>
    /// 算出「跳过前 44 字节 WAV 头」的 SHA256，文件版与内存版共用这一个实现。
    ///
    /// <para>抽出来的唯一理由就是别让两处各算一遍：哈希覆盖的范围一旦有一边
    /// 写错（比如谁顺手把头部也算进去），云端回放会**永远**校验失败，而现象只是
    /// 「键盘音没声」，几乎不可能联想到是哈希范围不一致。</para>
    ///
    /// <para>数据不足一个头时返回 false，由调用方决定怎么报错。</para>
    /// </summary>
    private static bool TryComputePcmHash(Stream stream, out string actualHash)
    {
        actualHash = null;
        if (stream == null || stream.Length <= WavHeaderSize)
        {
            return false;
        }
        stream.Position = WavHeaderSize;
        using SHA256 sha = SHA256.Create();
        byte[] buffer = new byte[65536];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            sha.TransformBlock(buffer, 0, read, null, 0);
        }
        sha.TransformFinalBlock(new byte[0], 0, 0);
        actualHash = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        return true;
    }

    public static bool VerifyAudioFile(string filePath, string expectedHash)
    {
        if (!File.Exists(filePath))
        {
            Debug.LogError(("[AudioRecorder] 文件不存在: " + filePath));
            return false;
        }
        if (string.IsNullOrEmpty(expectedHash))
        {
            Debug.LogError("[AudioRecorder] 预期哈希值为空");
            return false;
        }
        try
        {
            using FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            if (!TryComputePcmHash(fs, out string actualHash))
            {
                Debug.LogError("[AudioRecorder] 文件太小，不包含音频数据: " + filePath);
                return false;
            }
            bool matched = actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
            if (SpectreState.DebugMode)
            {
                Debug.Log(("[AudioRecorder] 文件验证: " + filePath + ", " + $"大小: {fs.Length - WavHeaderSize}字节, " + "预期: " + expectedHash + ", 实际: " + actualHash + ", " + $"匹配: {matched}"));
            }
            return matched;
        }
        catch (Exception ex)
        {
            Debug.LogError(("[AudioRecorder] 验证文件时出错: " + ex.Message));
            return false;
        }
    }

    /// <summary>
    /// 校验「内存里的那份 wav」是否与录制时记下的哈希一致。
    ///
    /// <para>云端直接回放要在**不落盘**的前提下拿到键盘音：先 Download 成 byte[]，
    /// 再喂给 <c>WavLoader</c>。但校验这一步不能省——云端那份同样是外部数据：可能
    /// 是别的机器上传的、被截断的、或是旧版本写的。少了校验，坏音频会一路播到
    /// 「键盘音听起来像噪音」才被发现，而那时没人会想到是哈希不对。</para>
    ///
    /// <para>首 44 字节（WAV 头）不参与哈希——与 <see cref="VerifyAudioFile"/> 一致，
    /// 因为录制端就是这么算的（只哈希 PCM 数据）。两边算的范围一旦不同，
    /// 云端回放会永远校验失败。</para>
    /// </summary>
    internal static bool VerifyAudioData(byte[] wavData, string expectedHash)
    {
        if (wavData == null || wavData.Length == 0)
        {
            Debug.LogError("[AudioRecorder] 音频数据为空");
            return false;
        }
        if (string.IsNullOrEmpty(expectedHash))
        {
            Debug.LogError("[AudioRecorder] 预期哈希值为空");
            return false;
        }
        try
        {
            using var ms = new MemoryStream(wavData, writable: false);
            if (!TryComputePcmHash(ms, out string actualHash))
            {
                Debug.LogError("[AudioRecorder] 音频数据太小，不包含 PCM 数据: " + wavData.Length + " B");
                return false;
            }
            bool matched = actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
            if (SpectreState.DebugMode)
            {
                Debug.Log("[AudioRecorder] 云端音频校验: " + (wavData.Length - WavHeaderSize)
                    + " 字节, 预期: " + expectedHash + ", 实际: " + actualHash
                    + ", 匹配: " + matched);
            }
            return matched;
        }
        catch (Exception ex)
        {
            Debug.LogError("[AudioRecorder] 校验音频数据时出错: " + ex.Message);
            return false;
        }
    }

    // Pure helper for worker-thread cloud validation. Keep logging and Unity state
    // access in VerifyAudioData, while this method only hashes the supplied bytes.
    internal static bool IsAudioDataHashMatch(byte[] wavData, string expectedHash)
    {
        if (wavData == null || wavData.Length == 0 || string.IsNullOrEmpty(expectedHash)) return false;
        try
        {
            using var ms = new MemoryStream(wavData, writable: false);
            return TryComputePcmHash(ms, out string actualHash)
                && actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    internal static string ResolveConfiguredDevice(string requested, bool persist)
        => ResolveConfiguredDevice(requested, Microphone.devices, persist);

    internal static string ResolveConfiguredDevice(string requested, string[] devices, bool persist)
    {
        string selected = MicrophoneDevicePolicy.Resolve(requested, devices, out bool usedFallback);
        if (string.IsNullOrEmpty(selected))
        {
            string missingKey = "<none>";
            if (!string.Equals(_lastDeviceWarning, missingKey, StringComparison.Ordinal))
            {
                Debug.LogWarning("[AudioRecorder] 没有可用的麦克风设备；不会假报告录音已启动");
                _lastDeviceWarning = missingKey;
            }
            _validatedDeviceSnapshot = devices;
            return null;
        }

        string warningKey = (requested ?? "") + "=>" + selected;
        if (usedFallback)
        {
            if (!string.Equals(_lastDeviceWarning, warningKey, StringComparison.Ordinal))
            {
                Debug.LogWarning("[AudioRecorder] 配置的麦克风不可用，已回退到设备: " + selected);
                _lastDeviceWarning = warningKey;
            }
        }
        else
        {
            _lastDeviceWarning = null;
        }
        _validatedDeviceSnapshot = devices;
        if (persist && !string.Equals(Settings.MicrophoneDeviceName, selected, StringComparison.Ordinal))
        {
            Settings.MicrophoneDeviceName = selected;
            Settings.CommitSafe();
        }
        return selected;
    }

    internal bool ValidateDevice(string deviceName)
    {
        // 现有预热补丁先调用 ValidateDevice，再调用 startMicrophone。这里返回“有
        // 可用设备即可回退”，而不是把旧名失效误判成“完全没有设备”。
        return !string.IsNullOrEmpty(ResolveConfiguredDevice(deviceName, persist: false));
    }

    private void Cleanup(bool End_microphone = false)
    {
        isRecording = false;
        if (WorkersRunning)
        {
            // OnDestroy 可能在初次 Cleanup 已安排延迟回收后才请求结束设备。
            // 用静态请求位把这个后到的请求交给现有泵，避免再建第二个回收器。
            if (End_microphone) PendingCleanup.RequestedEndMicrophone = true;
            if (!cleanupPending)
            {
                cleanupPending = true;
                // 独立于模组的 MainThread 泵：关闭模组或销毁录音器之后，仍需等线程
                // 退出，再在 Unity 主线程销毁 clip。不能丢弃活线程或提前销毁其输入。
                var go = new GameObject("SpectreReplay.AudioCleanup");
                Object.DontDestroyOnLoad(go);
                PendingCleanup.RequestedEndMicrophone = End_microphone;
                go.AddComponent<PendingCleanup>().Owner = this;
                PendingCleanup.RequestedEndMicrophone = false;
                Debug.LogWarning("[AudioRecorder] 录音线程尚未退出，资源将在退出后回收");
            }
            return;
        }
        if (End_microphone && !string.IsNullOrEmpty(microphoneDevice))
        {
            Microphone.End(microphoneDevice);
        }
        // Join/IsAlive 确认后台线程已结束后，在主线程发布保存通知。期间保持
        // cleanupPending，防止通知尚未消费 tmp.wav 时下一局开始录音。
        try { LastStop?.Complete(finalizedHash); }
        catch (Exception ex) { Debug.LogError("[AudioRecorder] 延迟保存失败: " + ex); }
        lock (hashLock)
        {
            if (hashAlgorithm != null)
            {
                if (!isHashFinalized)
                {
                    try
                    {
                        hashAlgorithm.TransformFinalBlock(new byte[0], 0, 0);
                    }
                    catch
                    {
                    }
                }
                hashAlgorithm.Dispose();
                hashAlgorithm = null;
            }
        }
        // 在 bufferLock 下关流：采集线程写盘（ProcessAudioChunk）也持这把锁。
        // 不加锁时它可能在 fileStream.CanWrite 检查通过之后、Write 之前被关掉，
        // 采集线程就撞 ObjectDisposedException。CloseFileStreamQuietly 内部已加锁并二次判空。
        CloseFileStreamQuietly();
        if (recordingClip != null)
        {
            UnityEngine.Object.Destroy(recordingClip);
            recordingClip = null;
        }
        lock (bufferLock)
        {
            wavDataBuffer.Clear();
        }
        processingThread = null;
        initThread = null;
        finalizeThread = null;
        cleanupPending = false;
    }

    private sealed class PendingCleanup : MonoBehaviour
    {
        internal static bool RequestedEndMicrophone;
        internal AudioRecorder Owner;
        internal bool EndMicrophone = RequestedEndMicrophone;

        private void Update()
        {
            // Unity 的 == null 会把已销毁的录音器判空，但其托管字段和 clip 仍需收尾。
            AudioRecorder owner = Owner;
            if (!ReferenceEquals(owner, null))
            {
                if (owner.WorkersRunning) return;
                bool endMicrophone = EndMicrophone || RequestedEndMicrophone;
                RequestedEndMicrophone = false;
                owner.Cleanup();
                if (endMicrophone && !string.IsNullOrEmpty(owner.microphoneDevice))
                    Microphone.End(owner.microphoneDevice);
                Owner = null;
            }
            Object.Destroy(gameObject);
        }
    }

    private byte[] CreateWAVHeader(int channels, int sampleRate, int bitDepth, int dataLength)
    {
        byte[] header = new byte[44];
        int byteRate = sampleRate * channels * (bitDepth / 8);
        int blockAlign = channels * (bitDepth / 8);
        Encoding.ASCII.GetBytes("RIFF").CopyTo(header, 0);
        BitConverter.GetBytes(36 + dataLength).CopyTo(header, 4);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(header, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(header, 12);
        BitConverter.GetBytes(16).CopyTo(header, 16);
        BitConverter.GetBytes((short)1).CopyTo(header, 20);
        BitConverter.GetBytes((short)channels).CopyTo(header, 22);
        BitConverter.GetBytes(sampleRate).CopyTo(header, 24);
        BitConverter.GetBytes(byteRate).CopyTo(header, 28);
        BitConverter.GetBytes((short)blockAlign).CopyTo(header, 32);
        BitConverter.GetBytes((short)bitDepth).CopyTo(header, 34);
        Encoding.ASCII.GetBytes("data").CopyTo(header, 36);
        BitConverter.GetBytes(dataLength).CopyTo(header, 40);
        return header;
    }

    internal void startMicrophone(string deviceName = null)
    {
        if (cleanupPending)
        {
            Debug.LogWarning("[AudioRecorder] 上次录音线程仍在收尾，麦克风预热已延后");
            return;
        }
        string[] devices = _validatedDeviceSnapshot;
        string selected = null;
        if (devices != null)
            selected = MicrophoneDevicePolicy.Resolve(deviceName, devices, out _);
        if (string.IsNullOrEmpty(selected))
            selected = ResolveConfiguredDevice(deviceName, persist: true);
        _validatedDeviceSnapshot = null;
        if (string.IsNullOrEmpty(selected))
            return;
        microphoneDevice = selected;
        if (!Microphone.IsRecording(selected))
        {
            recordingClip = Microphone.Start(selected, true, maxRecordingLength, recordingFrequency);
            Debug.Log(("[AudioRecorder] 麦克风预热: " + selected));
        }
        if (!Microphone.IsRecording(selected))
        {
            Debug.LogWarning("[AudioRecorder] 麦克风预热失败: " + selected);
        }
    }

    internal static void StopAllMicrophones()
    {
        if (Microphone.devices.Length == 0)
        {
            return;
        }
        string[] devices = Microphone.devices;
        foreach (string device in devices)
        {
            if (Microphone.IsRecording(device))
            {
                Microphone.End(device);
                Debug.Log(("[AudioRecorder] 已停止麦克风: " + device));
            }
        }
    }

    private void OnDestroy()
    {
        if (isRecording)
        {
            StopRecording(End_microphone: true);
        }
        else
        {
            Cleanup(End_microphone: true);
        }
    }
}
