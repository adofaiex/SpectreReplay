using System;
using System.Collections.Generic;

namespace SpectreReplay.Features.Replay;

/// <summary>
/// 回放运行时数据容器（录制 / 播放 / 保存共用）。
/// 值类型字段用可空类型表示"是否有值"，字符串用 null 表示缺失。
/// </summary>
public sealed class ReplayData
{
    #region 字符串字段（旧 strings 字典）
    /// <summary>存档文件名。原键 file_name。</summary>
    public string FileName { get; set; }
    /// <summary>按键音 wav 文件名。原键 keybdsound_file_name。</summary>
    public string KeybdSoundFileName { get; set; }
    /// <summary>按键音 wav 内容哈希。原键 keybdsoundHash。</summary>
    public string KeybdSoundHash { get; set; }
    // 仅录制/保存时使用，不进入回放格式；Reset 后不得影响下一局。
    internal bool KeybdSoundRequested { get; set; }
    internal RecordingStop KeybdSoundStop { get; set; }
    // 成功从内存装载的旁挂 WAV，仅供当前播放会话导出，不进入回放格式。
    internal byte[] KeybdSoundMemory { get; set; }
    internal string KeybdSoundSourcePath { get; set; }
    internal ReplaySaveOperation SaveOperation { get; set; }
    /// <summary>曲名。原键 song_name。</summary>
    public string SongName { get; set; }
    /// <summary>曲师。原键 artist_name。</summary>
    public string ArtistName { get; set; }
    /// <summary>录制时的场景名。原键 scene_name。</summary>
    public string SceneName { get; set; }
    /// <summary>判定模式（Pure / NotPure 等）。原键 judge_mode。</summary>
    public string JudgeMode { get; set; }
    /// <summary>官方关卡的内部关名。原键 internalLevelName。</summary>
    public string InternalLevelName { get; set; }
    /// <summary>关卡文件路径。原键 level_path。</summary>
    public string LevelPath { get; set; }
    /// <summary>命中判定限制（None / PerfectsOnly / PurePerfectOnly）。原键 hitMarginLimit。</summary>
    public string HitMarginLimit { get; set; }
    /// <summary>长按行为设置。原键 holdBehavior。</summary>
    public string HoldBehavior { get; set; }
    /// <summary>录制时加载的 mod 列表。原键 LoadedMods。</summary>
    public string LoadedMods { get; set; }
    /// <summary>设备标识。原键 deviceID。</summary>
    public string DeviceId { get; set; }
    /// <summary>录制端 mod 版本。原键 ModVersion。</summary>
    public string ModVersion { get; set; }
    /// <summary>
    /// 录制时的游戏版本（形如 "r150"）。与 StartTime 同一批补的洞：模型有、
    /// 编码器写、解码器读，ReplayData 上没属性、没人赋值 ⇒ 信息页
    /// 「模组版本 / 游戏版本」的游戏版本恒为空。2026-11-01 起在
    /// TryStartRecording 戳上；旧回放没有就是没有，界面显示为空，不伪造。
    /// </summary>
    public string SpVersion { get; set; }
    /// <summary>判定统计列表（形如 [0,3,17] ）。原键 JudgmentList。</summary>
    public string JudgmentList { get; set; }
    #endregion

    #region 整数字段（旧 ints 字典）
    /// <summary>起点砖块编号。原键 start_tile。</summary>
    public int? StartTile { get; set; }
    /// <summary>停录时所在的砖块编号。原键 end_tile。</summary>
    public int? EndTile { get; set; }
    /// <summary>起录时的练习长度。null 表示旧文件或未知，0 表示非练习，正数表示计划练习的砖数。</summary>
    public int? PracticeLength { get; set; }
    /// <summary>砖块角度表哈希。原键 floor_hash。</summary>
    public int? FloorHash { get; set; }
    /// <summary>速度事件表哈希。原键 speed_hash。</summary>
    public int? SpeedHash { get; set; }
    /// <summary>时间事件表哈希。原键 time_hash。</summary>
    public int? TimeHash { get; set; }
    /// <summary>
    /// 结构校验（2026-11-01 新增，旧回放没有 → null）：按楼层序列拼
    /// 长按/多压/行星数/自由漫游/倒计时 tick 的哈希。楼层校验只盖角度
    /// 数据，这些来自事件表的属性改了它看不出来。
    /// </summary>
    public int? StructureHash { get; set; }

    // ── 稳定哈希（FNV-1a，跨运行时不变）──────────────────────────
    // 旧字段（FloorHash/SpeedHash/TimeHash/StructureHash）存的是运行时
    // string.GetHashCode()——同一游戏构建内稳定，跨 Unity/Mono 升级可能
    // 整体更换，届时存量回放被误判「关卡数据错误」。这四个稳定版随新录制
    // 写入 HashesV2 尾段；播放侧段存在用稳定版，缺席回落旧字段（旧回放
    // 语义不变）。null = 未计算（容器转换时允许缺）。
    /// <summary>楼层角度序列的稳定哈希。与 FloorHash 同一归一化输入。</summary>
    public int? FloorHashS { get; set; }
    /// <summary>速度事件表的稳定哈希。与 SpeedHash 同一归一化输入。</summary>
    public int? SpeedHashS { get; set; }
    /// <summary>时间事件表的稳定哈希。与 TimeHash 同一归一化输入。</summary>
    public int? TimeHashS { get; set; }
    /// <summary>结构（事件表产物）的稳定哈希。与 StructureHash 同一归一化输入。</summary>
    public int? StructureHashS { get; set; }

    /// <summary>
    /// 本局使用的检查点次数（官方 scrController.checkpointsUsed，2026-11-02 新增，
    /// 旧回放没有 → null）。xacc 官方口径带 0.9875^次数 惩罚（scrMarginTracker.
    /// cs:216）——此前只算分子/分母，检查点回放显示偏高（审计 D-F8）。存进
    /// 文件后，事后重算与显示才有依据；null = 不知道（按无惩罚处理）。
    /// </summary>
    public int? CheckpointsUsed { get; set; }
    /// <summary>起录时已使用的检查点次数。失败可能使结算次数再加一。旧文件缺失时为 null。</summary>
    public int? StartCheckpointsUsed { get; set; }
    /// <summary>音高。原键 pitch。</summary>
    public int? Pitch { get; set; }
    /// <summary>关卡 ID。原键 levelID。</summary>
    public int? LevelId { get; set; }
    /// <summary>音频缓冲区大小。原键 audioBufferSize。</summary>
    public int? AudioBufferSize { get; set; }
    /// <summary>录制中同时按下的最大键数。原键 maximumUsedKeys。</summary>
    public int? MaximumUsedKeys { get; set; }
    #endregion

    #region 布尔字段（旧 bools 字典）
    /// <summary>是否为官方关卡。原键 isOfficialLevel。</summary>
    public bool? IsOfficialLevel { get; set; }
    /// <summary>是否开启速度拖尾。原键 SpeedTrailMode。</summary>
    public bool? SpeedTrailMode { get; set; }
    /// <summary>是否变速不变调。原键 QuickPitched。</summary>
    public bool? QuickPitched { get; set; }
    /// <summary>是否无失败模式。原键 if_nofail。</summary>
    public bool? IfNoFail { get; set; }
    #endregion

    #region 浮点字段（旧 doubles 字典）
    /// <summary>BPM。原键 bpm。</summary>
    public double? Bpm { get; set; }
    /// <summary>速度拖尾强度。原键 SpeedTrail。</summary>
    public double? SpeedTrail { get; set; }
    /// <summary>XAcc 百分比。原键 percentXacc。</summary>
    public double? PercentXacc { get; set; }
    /// <summary>播放速度倍率。原键 playbackSpeed。</summary>
    public double? PlaybackSpeed { get; set; }

    // 编辑器和游戏关卡分别保存变速。未开变速时，字段里可能还留着上一次的数值。
    internal double RecordedSpeed()
    {
        if (SceneName == "scnEditor") return QuickPitched == true ? PlaybackSpeed ?? 1.0 : 1.0;
        return SpeedTrailMode == true ? SpeedTrail ?? 1.0 : 1.0;
    }

    /// <summary>
    /// 按键音的起始 tick。原键 keybdsound_start_tick。
    ///
    /// <para><b>tri-state</b>：<c>null</c> = 本机从未起录；<c>NaN</c> = 已起录但这帧
    /// 还没拿到导体（占位，等回填）；其余（含 <b>0 与负数</b>）都是真实基准。</para>
    ///
    /// <para>0 不能当"没记到"的哨兵：录制恰好从歌曲 0 秒起时它也是真值，撞车后
    /// 唯一的出路是把这类回放整段静音。落盘时 null/NaN 统一写 NaN
    /// （<see cref="ReplayConstants.MetadataVersion"/> 3）。</para>
    /// </summary>
    public double? KeybdSoundStartTick { get; set; }
    #endregion

    /// <summary>
    /// 录制开始的墙钟时间（UTC）。原版字段从移植前就没人在录制侧赋值——模型有、
    /// 编码器写、解码器读、信息页显示，唯独没人戳时间 ⇒ 所有回放的「录制开始」
    /// 恒为 (无)。2026-11-01 起在 TryStartRecording 戳上；旧回放没有就是没有，
    /// 界面继续显示 (无)，不伪造。
    /// </summary>
    public DateTimeOffset? StartTime { get; set; }

    /// <summary>按键事件流。旧名 KeyEvent_list。</summary>
    public List<KeyEvent> KeyEvents { get; set; } = [];

    /// <summary>判定上下文流。旧名 HitContext_list。</summary>
    public List<HitSnapshot> HitSnapshots { get; set; } = [];

    /// <summary>
    /// 指针轨迹（可选数据，旧回放没有这一轨）。渲染时按歌曲时间插值出
    /// 「当时指针在哪」，与画面同源；不参与必需字段完整性检查。
    /// </summary>
    public List<CursorSample> CursorTrack { get; set; } = [];

    /// <summary>
    /// 嵌在回放文件里的键盘音（压缩后）。旧回放为 <c>default</c>——此时
    /// <see cref="KeybdAudioBlob.HasData"/> 为 false，播放退回「同目录同名 .wav」
    /// 的老路径。判断「有没有声音」不要直接看这个字段，用
    /// <c>SpectreState.HasKeybdSound</c>（那边已经涵盖了两条来源）。
    /// </summary>
    public KeybdAudioBlob KeybdAudio { get; set; }

    /// <summary>
    /// 这一份回放自带的键盘音播放覆盖值。旧回放为 <c>default</c>——此时
    /// <see cref="KeybdPrefs.HasAny"/> 为 false，播放完全跟随全局设置。
    /// <para>与 <see cref="KeybdAudio"/> 分开存：音频是「有没有声音」，
    /// 覆盖值是「这一份回放怎么放」，两者互不依赖（可以只改音量而不嵌入音频）。</para>
    /// </summary>
    public KeybdPrefs KeybdPrefs { get; set; }

    /// <summary>
    /// 回放元数据是否齐全。等价于旧版对四张必需键字典逐个 ContainsKey，
    /// 供保存前的完整性检查使用（判定指标见 <see cref="FirstMissingRequiredKey"/>）。
    /// </summary>
    public bool HasRequiredMetadata => FirstMissingRequiredKey == null;

    /// <summary>返回第一个缺失的必需字段名；字段齐全时返回 null。</summary>
    public string FirstMissingRequiredKey
    {
        get
        {
            if (SongName == null) return "SongName";
            if (SceneName == null) return "SceneName";
            if (InternalLevelName == null) return "InternalLevelName";
            if (JudgeMode == null) return "JudgeMode";
            if (!IsOfficialLevel.HasValue) return "IsOfficialLevel";
            if (!SpeedTrailMode.HasValue) return "SpeedTrailMode";
            if (!QuickPitched.HasValue) return "QuickPitched";
            if (!FloorHash.HasValue) return "FloorHash";
            if (!TimeHash.HasValue) return "TimeHash";
            if (!SpeedHash.HasValue) return "SpeedHash";
            if (!Pitch.HasValue) return "Pitch";
            if (!StartTile.HasValue) return "StartTile";
            if (!Bpm.HasValue) return "Bpm";
            if (!PlaybackSpeed.HasValue) return "PlaybackSpeed";
            if (!SpeedTrail.HasValue) return "SpeedTrail";
            return null;
        }
    }

    // 仅清理本局还未被保存任务接管的麦克风录音。已载入的回放没有 RecordingStop。
    internal void DiscardPendingRecording()
    {
        var stopped = KeybdSoundStop;
        if (stopped == null || stopped.SaveQueued) return;
        KeybdSoundStartTick = null;
        KeybdSoundFileName = null;
        KeybdSoundHash = null;
        stopped.DiscardUnclaimedAudio();
        if (stopped.AudioPath == null) KeybdSoundStop = null;
    }

    // 旧录制跨帧换算或歌曲时钟重置时会回退。按键泵逐条消费，后一键最早也要等到
    // 前面所有键都到时。沿用这个时刻，既保留按下/抬起顺序，也满足跳转和光标插值的二分前提。
    internal static List<KeyEvent> PlaybackKeys(List<KeyEvent> source)
    {
        var events = new List<KeyEvent>(source.Count);
        double previous = double.NegativeInfinity;
        foreach (var edge in source)
        {
            previous = Math.Max(edge.SongPosition, previous);
            events.Add(new KeyEvent
            {
                KeyCode = edge.KeyCode,
                IsPressed = edge.IsPressed,
                SongPosition = previous,
                RecordedSongPosition = previous != edge.SongPosition ? edge.SongPosition : edge.RecordedSongPosition
            });
        }
        return events;
    }

    internal static List<CursorSample> PlaybackCursor(List<CursorSample> source)
    {
        var track = new List<CursorSample>(source.Count);
        double previous = double.NegativeInfinity;
        foreach (var point in source)
        {
            previous = Math.Max(point.SongPosition, previous);
            track.Add(new CursorSample { SongPosition = previous, X = point.X, Y = point.Y });
        }
        return track;
    }

    // 延迟保存不能持有会被下一局 Reset 清空的列表。文件要保留采集原值，
    // 否则再次加载时无法恢复异步输入的时刻，也无法区分同时按键和跨帧回退。
    internal ReplayData SnapshotForSave()
    {
        var snapshot = (ReplayData)MemberwiseClone();
        // 清理未完成时保留原对象的重试凭据，但保存作业不得重新认领已放弃的录音。
        if (snapshot.KeybdSoundStop?.DiscardRequested == true) snapshot.KeybdSoundStop = null;
        snapshot.KeyEvents = KeyEvents.ConvertAll(edge => new KeyEvent
        {
            KeyCode = edge.KeyCode, IsPressed = edge.IsPressed,
            SongPosition = edge.RecordedSongPosition ?? edge.SongPosition
        });
        snapshot.HitSnapshots = HitSnapshots.ConvertAll(h => new HitSnapshot
        {
            CurrentFloorID = h.CurrentFloorID, CurrAngle = h.CurrAngle,
            OverloadCounter = h.OverloadCounter, NoFailHit = h.NoFailHit, IsAuto = h.IsAuto,
            NextFloorAuto = h.NextFloorAuto, CachedAngle = h.CachedAngle,
            TargetExitAngle = h.TargetExitAngle, MidspinInfiniteMargin = h.MidspinInfiniteMargin,
            RDC_auto = h.RDC_auto, curFreeRoamSection = h.curFreeRoamSection, HitTick = h.HitTick
        });
        snapshot.CursorTrack = CursorTrack.ConvertAll(c => new CursorSample
            { SongPosition = c.SongPosition, X = c.X, Y = c.Y });
        // 后台只持有独立字节；Reset/下一局和外部修改不能改变正在保存的数据。
        snapshot.KeybdSoundMemory = KeybdSoundMemory == null ? null : (byte[])KeybdSoundMemory.Clone();
        var audio = KeybdAudio;
        if (audio.Payload != null) audio.Payload = (byte[])audio.Payload.Clone();
        snapshot.KeybdAudio = audio;
        snapshot.SaveOperation = null;
        return snapshot;
    }

    // Queued renders must detect recording a new run into this same object.
    internal int RecordingGeneration { get; private set; }
    internal string SourceFingerprint { get; private set; }

    internal void IdentifySource(byte[] payload)
        => SourceFingerprint = Fingerprint(payload);

    internal static string Fingerprint(byte[] payload)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        return System.Convert.ToBase64String(sha.ComputeHash(payload));
    }

    /// <summary>清空为"一张空回放"的状态。旧名 reset()。</summary>
    public void Reset()
    {
        RecordingGeneration = unchecked(RecordingGeneration + 1);
        SourceFingerprint = null;
        FileName = null;
        KeybdSoundFileName = null;
        KeybdSoundHash = null;
        KeybdSoundRequested = false;
        KeybdSoundStop = null;
        KeybdSoundMemory = null;
        KeybdSoundSourcePath = null;
        SaveOperation = null;
        SongName = null;
        ArtistName = null;
        SceneName = null;
        JudgeMode = null;
        InternalLevelName = null;
        LevelPath = null;
        HitMarginLimit = null;
        HoldBehavior = null;
        LoadedMods = null;
        DeviceId = null;
        ModVersion = null;
        SpVersion = null;
        JudgmentList = null;
        StartTime = null;
        StartTile = null;
        EndTile = null;
        PracticeLength = null;
        FloorHash = null;
        SpeedHash = null;
        TimeHash = null;
        StructureHash = null;
        FloorHashS = null;
        SpeedHashS = null;
        TimeHashS = null;
        StructureHashS = null;
        CheckpointsUsed = null;
        StartCheckpointsUsed = null;
        Pitch = null;
        LevelId = null;
        AudioBufferSize = null;
        MaximumUsedKeys = null;
        IsOfficialLevel = null;
        SpeedTrailMode = null;
        QuickPitched = null;
        IfNoFail = null;
        Bpm = null;
        SpeedTrail = null;
        PercentXacc = null;
        PlaybackSpeed = null;
        KeybdSoundStartTick = null;
        KeyEvents.Clear();
        HitSnapshots.Clear();
        CursorTrack.Clear();
        KeybdAudio = default;
        // 覆盖值也必须一起清：Reset 之后是「一张新录的回放」，
        // 若残留上一份的音量/静音，下一份保存就会莫名带上前一份的设置。
        KeybdPrefs = default;
    }
}
