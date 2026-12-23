using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace SpectreReplay.Features.Replay;

internal static class ReplayManager
{
    // 回放文件只有两种后缀：.sprp（加密）、.psprp（不加密）。

    internal static string RemoveInvalidPathChars(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;
        char[] invalidPathChars = Path.GetInvalidPathChars();
        StringBuilder sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            bool valid = true;
            if (c < ' ' || c == '\u007f' || c == '/' || c == '\\' || c == ':' || c == '?' || c == '*' || c == '<' || c == '>' || c == '|' || c == '"' || c == '\n')
                valid = false;
            else
            {
                foreach (char ic in invalidPathChars)
                {
                    if (c == ic) { valid = false; break; }
                }
            }
            sb.Append(valid ? c : '_');
        }
        return sb.ToString().Trim();
    }

    internal static readonly string[] ReadableExtensions =
    {
        ReplayConstants.Extension,           // .sprp  加密（默认）
        ReplayConstants.ExtensionNoEncrypt,  // .psprp 不解密
    };

    /// <summary>
    /// 把「这一份回放」的键盘音覆盖值写回它的文件（音量 / 静音 / 偏移）。
    ///
    /// <para><b>为什么覆盖值要写进文件、而不是本地配置。</b>这样它跟着文件走：
    /// 上传 Steam 云、换一台机器、发给别人，调好的偏移都还在。代价是改一次
    /// 就要重新编码整份回放，所以界面上的保存是**显式按钮**，不是每拖一下就写。</para>
    ///
    /// <para>以载入时的内容指纹验证磁盘原件，只改它的覆盖值，保留原始轨迹和结束时间。</para>
    /// </summary>
    /// <param name="filePath">回放本体的完整路径；带不带扩展名都接受。</param>
    internal static bool TrySaveKeybdPrefs(ReplayData replayData, string filePath, out string error)
    {
        error = null;
        if (replayData == null)
        {
            error = "no_replay";
            return false;
        }
        if (string.IsNullOrEmpty(filePath))
        {
            // 云端直接装载的那一份没有本地文件，改不了它的字节。
            error = "no_local_file";
            return false;
        }

        string ext = Path.GetExtension(filePath) ?? "";
        bool noEncryption = string.Equals(ext, ReplayConstants.ExtensionNoEncrypt,
            StringComparison.OrdinalIgnoreCase);
        bool encrypted = string.Equals(ext, ReplayConstants.Extension,
            StringComparison.OrdinalIgnoreCase);
        string target = encrypted || noEncryption ? filePath : filePath + ReplayConstants.Extension;
        if (!File.Exists(target))
        {
            error = "not_found";
            return false;
        }

        try
        {
            byte[] original = BoundedFile.Read(target, BoundedFile.MaxReplayBytes);
            byte[] payload = noEncryption ? original : ReplayCrypto.Decrypt(original);
            if (payload == null || ReplayData.Fingerprint(payload) != replayData.SourceFingerprint)
            {
                error = "changed";
                return false;
            }
            Replay replay = ReplayDecoder.Decode(payload);
            replay.KeybdPrefs = replayData.KeybdPrefs;
            byte[] encoded = ReplayEncoder.Encode(replay);
            byte[] bytes = noEncryption ? encoded : ReplayCrypto.Encrypt(encoded);
            if (bytes == null)
            {
                error = "write_failed";
                return false;
            }
            try
            {
                if (!AtomicFile.TryReplaceUnchanged(target, original, bytes))
                {
                    error = "changed";
                    return false;
                }
            }
            catch (AtomicFile.ReplacementRetainedException ex)
            {
                // 原件另存、主路径仍是本次编码的内容。通知写回失败，同时允许解除占用后重试。
                Debug.LogWarning("[SpectreReplay] " + ex.Message);
                error = "rollback_failed";
            }
            replayData.IdentifySource(encoded);
            if (error != null) return false;
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SpectreReplay] Keyboard settings write failed: " + ex.Message);
            error = "write_failed";
            return false;
        }
        Debug.Log("[SpectreReplay] 键盘音覆盖值已写回回放：" + target);
        return true;
    }

    internal static void UnLoadReplay(out ReplayData replayData)
    {
        replayData = new ReplayData();
        WavLoader.ClearLoadedClip();
        SpectreState.HasKeybdSound = false;
        TimelineController.Clear();
    }

    internal static bool LoadReplay(out ReplayData replayData, string filePath, bool no_encryption = false,
        ReplayData decoded = null)
    {
        replayData = new ReplayData();
        ReplayData loaded = decoded;
        if (loaded == null && !ReadReplayData(out loaded, filePath, no_encryption))
            return false;

        // 只有完整解码成功后才切换会话；失败读取必须保留旧回放/录制与其音频。
        // 替换是外部中断；等待起跑也必须取消，捕获期更不能把 StopPlaying 当成自然耗尽。
        if (SpectreReplay.Features.VideoRender.VideoRender.ReplayInputInUse)
            SpectreReplay.Features.VideoRender.VideoRender.CancelRender();
        SpectreState.PlayActions.StopPlaying();
        SpectreState.PlayActions.StopRecording();
        WavLoader.ClearLoadedClip();
        TryLoadKeybdSound(filePath, loaded);
        TimelineController.Load(loaded, null);
        replayData = loaded;
        Debug.Log("replay load!");
        return true;
    }

    /// <summary>
    /// 只把回放数据读出来，**不产生任何全局副作用**（不碰键盘音、不改 SpectreState）。
    ///
    /// <para>给「点开文件看信息」用：那条路径要拿到元数据，但玩家并没有装载它，
    /// 不该因此改变当前回放的播放状态。</para>
    /// </summary>
    internal static bool ReadReplayData(out ReplayData replayData, string filePath,
        bool no_encryption = false)
    {
        replayData = new ReplayData();
        if (!File.Exists(filePath))
        {
            Debug.LogError("[SpectreReplay] 回放文件不存在: \"" + filePath + "\"");
            return false;
        }
        byte[] raw;
        try
        {
            raw = BoundedFile.Read(filePath, BoundedFile.MaxReplayBytes);
        }
        catch (Exception ex)
        {
            // 落盘路径这里以前会直接把异常抛给调用方；统一成 false + 一行错误，
            // 让「读到一半被占用/权限不足」和「文件不存在」在上层是同一类失败。
            Debug.LogError("[SpectreReplay] 回放文件读取失败: \"" + filePath + "\" —— " + ex.Message);
            return false;
        }
        return ReadReplayData(out replayData, raw, filePath, no_encryption);
    }

    /// <summary>
    /// 与上一个重载同一条解码路径，只是**字节已经在内存里**：云端直接回放、
    /// 以及「下载完立刻播」都走这里，不必先把文件落到磁盘再读一遍。
    ///
    /// <para><paramref name="displayName"/> 只用于日志与是否加密的判定（按扩展名），
    /// 不要求它对应真实存在的文件——云端那条本来就还没落盘。</para>
    /// </summary>
    internal static bool ReadReplayData(out ReplayData replayData, byte[] raw,
        string displayName, bool no_encryption = false)
    {
        replayData = new ReplayData();
        if (!no_encryption && displayName != null
            && displayName.EndsWith(ReplayConstants.ExtensionNoEncrypt, StringComparison.OrdinalIgnoreCase))
        {
            no_encryption = true;
        }
        if (raw != null && raw.Length > BoundedFile.MaxReplayBytes)
        {
            Debug.LogError("[SpectreReplay] replay exceeds byte limit: " + raw.Length);
            return false;
        }
        if (raw == null || raw.Length < 8)
        {
            Debug.LogError("[SpectreReplay] 回放数据过短，不是回放文件: \"" + displayName + "\" ("
                + (raw == null ? 0 : raw.Length) + " B)");
            return false;
        }

        byte[] decrypted;
        if (no_encryption)
            decrypted = raw;
        else
        {
            decrypted = ReplayCrypto.Decrypt(raw);
            if (decrypted == null)
            {
                Debug.LogError("[SpectreReplay] 回放解密失败: \"" + displayName + "\" —— "
                    + "文件可能已损坏、不是回放文件，或是被别的程序的密钥加密过。"
                    + "（本模组的回放不依赖任何外部密钥文件，换机/重装后仍可读）");
                return false;
            }
        }

        Replay replay;
        try
        {
            replay = ReplayDecoder.Decode(decrypted);
        }
        catch (Exception ex)
        {
            // 这一句是「四不像文件」的唯一出口。旧实现在这里会再当旧 JSON 试一次，
            // 于是「不是回放文件」最终被报成「回放文件结构无法识别」，更难懂。
            Debug.LogError("[SpectreReplay] 回放解码失败: \"" + displayName + "\" —— "
                + "文件头不匹配或数据损坏（本模组只认 .sprp / .psprp）: " + ex.Message);
            return false;
        }
        replayData = ReplayDecoder.ToReplayData(replay);
        replayData.IdentifySource(decrypted);
        return true;
    }

    /// <summary>
    /// 与 <see cref="LoadReplay"/> 同义。保留此名是因为界面层与离屏套件按它调用。
    /// </summary>
    internal static bool LoadReplayAuto(out ReplayData replayData, string filePath, bool no_encryption = false,
        ReplayData decoded = null)
        => LoadReplay(out replayData, filePath, no_encryption, decoded);

    /// <summary>
    /// 从内存字节装载回放（云端直接回放、下载后立即回放）。
    ///
    /// <para>与 <see cref="LoadReplay"/> 的唯一差别是「数据从哪来」：这里完全不碰磁盘。
    /// 但它同样会替换键盘音——调用方就是要把它切成当前回放，「只换画面不换声音」
    /// 会让上一份回放的键盘音继续响，那才是真的串音。</para>
    ///
    /// <para><paramref name="wavData"/> 是同名 .wav 的字节，没有就传 null；此时清掉
    /// 旧键盘音，与「读一个没有旁路 wav 的本地文件」结果一致。</para>
    /// </summary>
    internal static bool LoadReplayFromMemory(out ReplayData replayData, byte[] raw,
        string displayName, byte[] wavData = null, bool no_encryption = false,
        ReplayData decoded = null)
    {
        replayData = new ReplayData();
        ReplayData loaded;
        if (decoded != null)
            loaded = decoded;
        else if (!ReadReplayData(out loaded, raw, displayName, no_encryption))
            return false;

        // 与文件装载相同：解码验证成功前不触碰旧会话；成功后才停录放并替换音频。
        if (SpectreReplay.Features.VideoRender.VideoRender.ReplayInputInUse)
            SpectreReplay.Features.VideoRender.VideoRender.CancelRender();
        SpectreState.PlayActions.StopPlaying();
        SpectreState.PlayActions.StopRecording();
        WavLoader.ClearLoadedClip();
        TryLoadKeybdSoundFromMemory(loaded, wavData);
        TimelineController.Load(loaded, null);
        replayData = loaded;
        Debug.Log("replay load (memory)!");
        return true;
    }

    /// <summary>
    /// 内存版的键盘音装载：规矩与 <see cref="TryLoadKeybdSound"/> 完全一致
    /// WAV 由解码器校验，元数据包含哈希时同时验证音频身份。
    /// </summary>
    private static void TryLoadKeybdSoundFromMemory(ReplayData data, byte[] wavData)
    {
        // 该方法也可能用于复用的会话对象；任何失败都不能留下上一次的内存 WAV。
        data.KeybdSoundMemory = null;
        data.KeybdSoundSourcePath = null;

        // **嵌入优先，与磁盘路径同一条规矩。**云端那份回放多半根本没有旁挂 wav
        // （上传时已经跳过了），必须先看体内有没有音频，否则「从云端播」永远静音。
        if (data.KeybdAudio.HasData)
        {
            TryLoadKeybdSoundFromBlob(data, null);
            return;
        }
        if (data.KeybdSoundFileName is not string fileName
            || string.IsNullOrEmpty(fileName))
        {
            SpectreState.HasKeybdSound = false;
            return;
        }
        if (wavData == null || wavData.Length == 0)
        {
            // 回放自称带键盘音，云端却没给同名 wav（上传中断，或单独删掉了）。
            // 不当错误：画面照放，只是没声音。
            Debug.LogWarning("[SpectreReplay] 回放带有键盘音记录，但未取到对应的 wav 数据: " + fileName);
            SpectreState.HasKeybdSound = false;
            return;
        }
        if (!string.IsNullOrEmpty(data.KeybdSoundHash)
            && (!SpectreState.DebugMode || !SpectreState.debug_skip_Verification))
        {
            if (!AudioRecorder.VerifyAudioData(wavData, data.KeybdSoundHash))
            {
                Debug.LogError("[SpectreReplay] 键盘音哈希验证失败（内存）: " + fileName);
                SpectreState.HasKeybdSound = false;
                return;
            }
        }
        AudioClip nextClip = WavLoader.LoadFromMemory(wavData, Path.GetFileNameWithoutExtension(fileName));
        WavLoader.ReplaceLoadedClip(nextClip);
        SpectreState.HasKeybdSound = nextClip != null;
        if (nextClip != null)
        {
            try { data.KeybdSoundMemory = (byte[])wavData.Clone(); }
            catch (Exception ex)
            {
                // 播放已经成功；缓存分配失败只影响随后导出，不应中断回放。
                Debug.LogWarning("[SpectreReplay] 缓存内存键盘音失败: " + ex.Message);
            }
        }
    }

    private static void TryLoadKeybdSound(string filePath, ReplayData data)
    {
        data.KeybdSoundMemory = null;
        data.KeybdSoundSourcePath = null;
        // **嵌入优先**：新回放的音频就在本体里，磁盘上根本没有同名 wav，
        // 先走这条路能省一次文件存在性检查，也让「新格式一定有声音」成立。
        if (data.KeybdAudio.HasData)
        {
            TryLoadKeybdSoundFromBlob(data, filePath);
            return;
        }

        // 旧回放可能只有旁挂文件名而没有哈希。加载时仍由 WAV 解码器验证容器，
        // 哈希存在时再额外验证音频身份。
        if (data.KeybdSoundFileName is string fileName
            && !string.IsNullOrEmpty(fileName)
            && IsPureFileName(fileName))
        {
            string dir = Path.GetDirectoryName(filePath);
            string wavPath = Path.Combine(dir, fileName);
            try
            {
                // 播放、缓存和后续导出使用同一份经过校验的字节，不再从新 SavePath 猜来源。
                byte[] wav = BoundedFile.Read(wavPath, BoundedFile.MaxWaveBytes);
                TryLoadKeybdSoundFromMemory(data, wav);
                if (SpectreState.HasKeybdSound)
                    data.KeybdSoundSourcePath = Path.GetFullPath(wavPath);
            }
            catch (Exception ex)
            {
                SpectreState.HasKeybdSound = false;
                Debug.LogWarning("[SpectreReplay] 读取旁挂键盘音失败: " + ex.Message);
            }
        }
        else
        {
            SpectreState.HasKeybdSound = false;
        }
    }

    /// <summary>
    /// 从回放体内的压缩块装载键盘音。
    ///
    /// <para>解码失败只降级为「没有声音」并记一行日志：画面照放。嵌入数据是回放
    /// 文件的一部分，文件本身能解码说明主体没坏，音频段坏了不该连画面一起拒绝。</para>
    /// </summary>
    private static void TryLoadKeybdSoundFromBlob(ReplayData data, string replayPath)
    {
        byte[] wav = null;
        try
        {
            wav = KeybdAudioCodec.DecodeToWav(data.KeybdAudio);
        }
        catch (Exception ex)
        {
            Debug.LogError("[SpectreReplay] 嵌入键盘音解码异常: " + ex.Message);
        }
        if (wav == null)
        {
            Debug.LogError("[SpectreReplay] 嵌入键盘音解码失败（"
                + data.KeybdAudio.SampleRate + "Hz / " + data.KeybdAudio.SampleCount + " 样本）: " + replayPath);
            SpectreState.HasKeybdSound = false;
            return;
        }
        // **不能用 KeybdSoundHash 校验这一段。** 那个哈希是对原始 wav 的 PCM 算的，
        // 而嵌入的是有损重编码（降采样 + ADPCM），PCM 必然不同——拿它比对
        // 只会让每一份新回放都被判成「校验失败 → 没声音」。
        // 完整性另有保障：.sprp 的 HMAC 覆盖整段密文，且段内的长度/样本数
        // 都在解码时做了越界校验；.psprp 本来就是「玩家自愿不加密」的形态。
        if (data.KeybdAudio.Codec <= 0 || data.KeybdAudio.Channels != 1)
        {
            Debug.LogError("[SpectreReplay] 嵌入键盘音的段头不可信（codec="
                + data.KeybdAudio.Codec + ", ch=" + data.KeybdAudio.Channels + "）: " + replayPath);
            SpectreState.HasKeybdSound = false;
            return;
        }
        string clipName = data.FileName ?? Path.GetFileNameWithoutExtension(replayPath);
        AudioClip nextClip = WavLoader.LoadFromMemory(wav, clipName);
        WavLoader.ReplaceLoadedClip(nextClip);
        SpectreState.HasKeybdSound = nextClip != null;
    }

    /// <summary>纯文件名校验：拒绝空、`.`、`..` 与任何目录成分。</summary>
    private static bool IsPureFileName(string name)
        => !string.IsNullOrEmpty(name)
           && name != "." && name != ".."
           && name == Path.GetFileName(name)
           && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    /// <summary>
    /// 把这份回放携带的键盘音导出成一个 .wav 文件（给「导出为音频」用）。
    ///
    /// <para>两条来源都要支持：新回放的音频在体内（解码出来），旧回放的音频是
    /// 同目录同名 wav（直接复制字节）。玩家不该被要求知道这份回放是哪一代格式。</para>
    ///
    /// <para>导出目录固定在 <c>SavePath/keybdsound/</c>，不弹保存框：这里要的是一个
    /// 「拿得走」的文件，而不是又一条需要玩家填路径的交互路径。</para>
    /// </summary>
    internal static bool ExportKeybdSound(ReplayData source, out string savedPath, out string error)
    {
        savedPath = null;
        error = null;
        if (source == null)
        {
            error = "no_replay";
            return false;
        }

        byte[] wav = null;
        if (source.KeybdAudio.HasData)
        {
            try
            {
                wav = KeybdAudioCodec.DecodeToWav(source.KeybdAudio);
            }
            catch (Exception ex)
            {
                Debug.LogError("[SpectreReplay] 导出键盘音解码异常: " + ex.Message);
            }
            if (wav == null)
            {
                error = "decode_failed";
                return false;
            }
        }
        else if (source.KeybdSoundMemory is byte[] memory && memory.Length > 0)
        {
            // 不让 WAV 变换器或后续调用方持有/修改会话缓存本身。
            wav = (byte[])memory.Clone();
        }
        else if (source.KeybdSoundFileName is string name && IsPureFileName(name))
        {
            string dir0 = Path.GetDirectoryName(source.KeybdSoundSourcePath);
            if (string.IsNullOrEmpty(dir0))
            {
                error = "no_sound";
                return false;
            }
            string src = Path.Combine(dir0, name);
            if (!File.Exists(src))
            {
                error = "no_sound";
                return false;
            }
            try
            {
                wav = BoundedFile.Read(src, BoundedFile.MaxWaveBytes);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpectreReplay] 读取旁挂键盘音失败: " + ex.Message);
                error = "write_failed";
                return false;
            }
        }
        else
        {
            error = "no_sound";
            return false;
        }

        if (!source.KeybdAudio.HasData
            && !string.IsNullOrEmpty(source.KeybdSoundHash)
            && (!SpectreState.DebugMode || !SpectreState.debug_skip_Verification)
            && !AudioRecorder.VerifyAudioData(wav, source.KeybdSoundHash))
        {
            error = "no_sound";
            return false;
        }

        // 导出与实时播放共用同一组有效设置：覆盖值有 Has 标志才替换全局值；
        // 源游标为正时裁头，为负时补静音。
        KeybdPrefs prefs = source.KeybdPrefs;
        int volumeStep = Math.Max(0, Math.Min(10,
            prefs.HasVolume ? prefs.Volume : Settings.KeybdSoundVolume));
        int offsetMs = prefs.CursorOffsetMs(Settings.MicrophoneOffset,
            ADOBase.conductor != null ? scrConductor.currentPreset.inputOffset : 0);
        if (!WavAudioTransform.TryApply(wav, volumeStep, offsetMs, prefs.IsMuted,
            out byte[] adjustedWav, out string transformError))
        {
            Debug.LogWarning("[SpectreReplay] 键盘音导出 WAV 变换失败: " + transformError);
            error = "transform_failed";
            return false;
        }
        wav = adjustedWav;

        try
        {
            string root = Settings.SavePath;
            if (string.IsNullOrEmpty(root))
            {
                error = "no_dir";
                return false;
            }
            string outDir = Path.Combine(root, "keybdsound");
            Directory.CreateDirectory(outDir);

            string baseName = source.FileName ?? "keybdsound";
            baseName = RemoveInvalidPathChars(baseName);
            if (string.IsNullOrEmpty(baseName))
                baseName = "keybdsound";
            string target = Path.Combine(outDir, baseName + ".wav");
            // 重名不覆盖：玩家的用途多半是「再存一份听听」，覆盖上一份等于悄悄毁掉它。
            for (int i = 2; File.Exists(target) && i < 1000; i++)
                target = Path.Combine(outDir, baseName + "_" + i + ".wav");

            AtomicFile.WriteAllBytes(target, wav);
            savedPath = target;
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SpectreReplay] 导出键盘音写文件失败: " + ex.Message);
            error = "write_failed";
            return false;
        }
    }
}
