using System;
using System.Collections.Generic;

namespace SpectreReplay.Features.Replay;

public class Replay
{
    public ReplayMetadata Metadata { get; set; } = new();
    public List<KeyEvent> KeyEvents { get; set; } = [];
    public List<HitSnapshot> HitSnapshots { get; set; } = [];
    /// <summary>指针轨迹（容器尾部的可选段；旧文件没有 → 空表）。</summary>
    public List<CursorSample> CursorTrack { get; set; } = [];
    /// <summary>
    /// 嵌入的键盘音（容器尾部的可选段；旧文件没有 → <c>HasData == false</c>）。
    ///
    /// <para>与 <see cref="CursorTrack"/> 同一套扩展方式：追加在最后一段之后，
    /// 旧构建读到未知魔数就停止，不会因此读坏文件。</para>
    /// </summary>
    public KeybdAudioBlob KeybdAudio { get; set; }
    /// <summary>
    /// 这一份回放自带的键盘音播放覆盖值（容器尾部的可选段；旧文件没有 →
    /// 全默认，<see cref="KeybdPrefs.HasAny"/> 为 false，播放完全跟随全局设置）。
    ///
    /// <para>**刻意不放进 metadata**：metadata 是定长顺序结构，往里加字段会让
    /// 旧构建从第一个新字段起整体错位——那正是「不做版本号也能兼容」的反例。
    /// 尾部可选段则相反：旧构建读到 CursorTrack 就返回，永远看不到它。</para>
    /// </summary>
    public KeybdPrefs KeybdPrefs { get; set; }
    /// <summary>
    /// 结构校验（容器尾部的可选段；旧文件没有 → null，播放侧跳过校验）。
    ///
    /// <para>楼层校验（FloorHash）只盖 angleData——角度序列。而长按（SetHold 的
    /// duration）、多压（taps）、自由漫游（freeroam 区）、行星数、倒计时 tick
    /// 全部来自**事件表**（游戏载入路径 scnGame.cs:498/717/586 等），不在角度
    /// 数据里：只改事件不动角度的谱面改动，楼层校验看不出来，回放会照播而
    /// 楼层结构已经变了。本哈希按楼层序列拼这些事件产物，补上这个盲区。</para>
    /// </summary>
    public int? StructureHash { get; set; }
    /// <summary>
    /// 稳定哈希四件套（尾部可选段；旧文件没有 → null，播放侧回落旧字段比较）。
    /// FNV-1a 跨运行时稳定版：<see cref="StableHash"/> 的说明。四个值在录制时
    /// 一起算出，段层面全体在场或全体缺席。
    /// </summary>
    public StableHashes HashesV2 { get; set; }
    /// <summary>
    /// 本局使用的检查点次数（尾部可选段；旧文件没有 → null）。xacc 官方口径
    /// 的 0.9875^n 惩罚次数，见 <see cref="ReplayData.CheckpointsUsed"/>。
    /// </summary>
    public int? CheckpointsUsed { get; set; }
    /// <summary>起录时已使用的检查点次数。旧文件缺段时为 null。</summary>
    public int? StartCheckpointsUsed { get; set; }
    /// <summary>起录时的练习长度。null 表示未知，0 表示明确未开启练习。</summary>
    public int? PracticeLength { get; set; }

    // 修改键盘音偏好会重编码原文件。未识别的尾部按原字节附回，不猜测段长。
    internal ArraySegment<byte> UnknownTail { get; set; }

    internal static void ValidatePracticeLength(int startTile, int length)
    {
        // r152 先用 int 计算起点加长度，再按谱面末砖截短。
        if (length < 0 || (long)startTile + length > int.MaxValue)
            throw new System.IO.InvalidDataException($"Invalid practice length {length} for start tile {startTile}");
    }

    internal static void ValidateStartCheckpointsUsed(int count)
    {
        if (count < 0) throw new System.IO.InvalidDataException($"Negative initial checkpoint count: {count}");
    }

    public class StableHashes
    {
        public int? Floor;
        public int? Speed;
        public int? Time;
        public int? Structure;
    }
    /// <summary>
    /// When this replay ended (UTC). Must be serialized in <see cref="ReplayEncoder"/> and <see cref="ReplayDecoder"/>
    /// to persist across save/load. Written as an ISO 8601 string in metadata.
    /// </summary>
    public DateTimeOffset? EndTime { get; set; }

    public class ReplayMetadata
    {
        public int StartingFloorId;
        public int TotalFloorCount;
        public string SceneName = "";
        public string SongName = "";
        public string ArtistName = "";
        public string FileName = "";
        public string JudgeMode = "";
        public string LevelPath = "";
        public string InternalLevelName = "";
        public string HitMarginLimit = "";
        public string HoldBehavior = "";
        public string LoadedMods = "";
        public string DeviceID = "";
        public string ModVersion = "";
        public string KeybdSoundFileName = "";
        public string KeybdSoundHash = "";

        public int StartTile;
        public int FloorHash;
        public int SpeedHash;
        public int TimeHash;
        public int Pitch;
        public int LevelID;
        public int AudioBufferSize;

        public double Bpm;
        public double SpeedTrail;
        public double PlaybackSpeed;
        /// <summary>
        /// 键盘音在歌曲时间轴上的起点。**NaN = 没有基准**（写入端把 <c>null</c> 落成 NaN，
        /// 0 与负数都是合法值）。解码端按 MetadataVersion 迁移旧文件里的 0 哨兵。
        /// </summary>
        public double KeybdSoundStartTick;

        public bool IsOfficialLevel;
        public bool SpeedTrailMode;
        public bool QuickPitched;
        public bool IfNoFail;

        public double PercentXacc;
        public int MaximumUsedKeys;
        public string JudgmentList = "";

        public DateTimeOffset? StartTime;
        public string SpVersion = "";
    }
}
