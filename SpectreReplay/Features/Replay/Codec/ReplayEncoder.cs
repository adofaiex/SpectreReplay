using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace SpectreReplay.Features.Replay;

internal static class ReplayEncoder
{
    public static byte[] Encode(Replay replay)
    {
        // 按键与判定不能抽样。超过读取器上限时在发布文件前明确失败。
        if (replay.KeyEvents.Count > ReplayConstants.MaxRecords || replay.HitSnapshots.Count > ReplayConstants.MaxRecords)
            throw new InvalidDataException($"Too many replay records: keys={replay.KeyEvents.Count}, hits={replay.HitSnapshots.Count}, limit={ReplayConstants.MaxRecords}");

        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms))
        {
            writer.Write(ReplayConstants.Magic);
            writer.Write(ReplayConstants.FormatVersion);

            WriteMetadata(writer, replay.Metadata);
            WriteStr(writer, replay.EndTime?.ToString("O") ?? "");
            WriteKeyEvents(writer, replay.KeyEvents);
            WriteHitSnapshots(writer, replay.HitSnapshots);
            long tailStart = ms.Position;
            int count = Math.Min(replay.CursorTrack.Count, ReplayConstants.MaxRecords);
            WriteTail(writer, replay, count);
            long excess = ms.Length - ReplayCompression.MaxDecompressed;
            if (excess > 0)
            {
                // 各段均合法时总量仍可能超标。只减少轨迹样本，按实际尾段大小给音频和偏好留位。
                int dropped = (int)((excess + CursorSample.EncodedBytes - 1) / CursorSample.EncodedBytes);
                if (count - dropped < 2)
                    throw new InvalidDataException("Replay payload exceeds the decompressed size limit");
                ms.SetLength(tailStart);
                WriteTail(writer, replay, count - dropped);
            }
        }
        return ReplayCompression.Compress(ms.ToArray());
    }

    // 播放时可对旧轨迹抽样，修改键盘音偏好时必须逐字节保留原轨迹和其余各段。
    internal static byte[] RewriteKeybdPrefs(byte[] payload, KeybdPrefs prefs)
    {
        ReplayDecoder.DecodeWithPrefsRange(payload, out var previous);
        using var section = new MemoryStream();
        using (var writer = new BinaryWriter(section))
            WriteKeybdPrefs(writer, prefs);
        byte[] replacement = section.ToArray();
        byte[] original = previous.Array;
        int length = original.Length - previous.Count + replacement.Length;
        if (length > ReplayCompression.MaxDecompressed)
            throw new InvalidDataException("Keyboard preferences would exceed the replay size limit");

        var updated = new byte[length];
        int suffix = previous.Offset + previous.Count;
        Buffer.BlockCopy(original, 0, updated, 0, previous.Offset);
        Buffer.BlockCopy(replacement, 0, updated, previous.Offset, replacement.Length);
        Buffer.BlockCopy(original, suffix, updated, previous.Offset + replacement.Length, original.Length - suffix);
        return ReplayCompression.Compress(updated);
    }

    private static void WriteTail(BinaryWriter writer, Replay replay, int cursorCount)
    {
        WriteCursorTrack(writer, replay.CursorTrack, cursorCount);
        // 键盘音段**必须**在指针轨迹之后：它是「更晚出现的尾部段」，
        // 旧构建读完 CursorTrack 就返回，因而完全不会读到这一段。
        // 没有音频时不写——省 32 字节头，也让「有没有声音」在文件里
        // 只有一种表示（段不存在），而不是「段存在但长度为 0」两种。
        WriteKeybdAudio(writer, replay.KeybdAudio);
        // 播放覆盖段必须排在键盘音之后：它是更晚出现的尾部段，旧构建连
        // 音频段都读不到，因而绝不会读到它。没有覆盖值时一个字节都不写——
        // 与音频段同一约定（「段不存在」就是「没有覆盖值」）。
        WriteKeybdPrefs(writer, replay.KeybdPrefs);
        // 结构校验段排在覆盖段之后：更晚出现的尾部段，旧构建读不到。
        // 没有值时（旧数据容器）一个字节都不写——「段不存在」就是
        // 「这份回放没有结构校验」，播放侧跳过比对。
        WriteStructureHash(writer, replay.StructureHash);
        // 稳定哈希段排在结构校验段之后：更晚出现的尾部段。四个稳定哈希
        // 都在才算在场（录制时一起算出），缺任一则整段不写——「段缺席」
        // 就是「回落旧字段比较」，两种表示不并存。
        WriteHashesV2(writer, replay.HashesV2);
        // 检查点次数段排在稳定哈希段之后：更晚出现的尾部段。没有值时
        // 一个字节都不写——「段不存在」就是「不知道」，显示不乘惩罚。
        WriteCheckpointsUsed(writer, replay.CheckpointsUsed);
        if (replay.PracticeLength is int length)
        {
            Replay.ValidatePracticeLength(replay.Metadata.StartTile, length);
            writer.Write(ReplayConstants.MagicPracticeLength);
            writer.Write(ReplayConstants.PracticeLengthVersion);
            writer.Write(length);
        }
        if (replay.StartCheckpointsUsed is int initialCount)
        {
            Replay.ValidateStartCheckpointsUsed(initialCount);
            writer.Write(ReplayConstants.MagicStartCheckpointsUsed);
            writer.Write(ReplayConstants.StartCheckpointsUsedVersion);
            writer.Write(initialCount);
        }
        var tail = replay.UnknownTail;
        if (tail.Count > 0) writer.Write(tail.Array, tail.Offset, tail.Count);
    }

    private static void WriteMetadata(BinaryWriter w, Replay.ReplayMetadata m)
    {
        w.Write(ReplayConstants.MagicMetadata);
        w.Write(ReplayConstants.MetadataVersion);
        w.Write(m.StartingFloorId);
        w.Write(m.TotalFloorCount);
        WriteStr(w, m.SceneName);
        WriteStr(w, m.SongName);
        WriteStr(w, m.ArtistName);
        WriteStr(w, m.FileName);
        WriteStr(w, m.JudgeMode);
        WriteStr(w, m.LevelPath);
        WriteStr(w, m.InternalLevelName);
        WriteStr(w, m.HitMarginLimit);
        WriteStr(w, m.HoldBehavior);
        WriteStr(w, m.LoadedMods);
        WriteStr(w, m.DeviceID);
        WriteStr(w, m.ModVersion);
        WriteStr(w, m.KeybdSoundFileName);
        WriteStr(w, m.KeybdSoundHash);
        w.Write(m.StartTile);
        w.Write(m.FloorHash);
        w.Write(m.SpeedHash);
        w.Write(m.TimeHash);
        w.Write(m.Pitch);
        w.Write(m.LevelID);
        w.Write(m.AudioBufferSize);
        w.Write(m.Bpm);
        w.Write(m.SpeedTrail);
        w.Write(m.PlaybackSpeed);
        w.Write(m.KeybdSoundStartTick);
        w.Write(m.IsOfficialLevel);
        w.Write(m.SpeedTrailMode);
        w.Write(m.QuickPitched);
        w.Write(m.IfNoFail);
        w.Write(m.StartTime?.ToUnixTimeMilliseconds() ?? long.MinValue);
        WriteStr(w, m.SpVersion);
        w.Write(m.PercentXacc);
        w.Write(m.MaximumUsedKeys);
        WriteStr(w, m.JudgmentList);
    }

    private static void WriteStr(BinaryWriter w, string s) => w.Write(s ?? "");

    private static void WriteKeyEvents(BinaryWriter w, List<KeyEvent> events)
    {
        w.Write(ReplayConstants.MagicKeyEvent);
        w.Write(ReplayConstants.KeyEventVersion);
        w.Write(events.Count);
        foreach (var e in events)
        {
            w.Write(e.SongPosition);
            w.Write(e.KeyCode);
            w.Write(e.IsPressed);
        }
    }

    private static void WriteHitSnapshots(BinaryWriter w, List<HitSnapshot> contexts)
    {
        w.Write(ReplayConstants.MagicHitSnapshot);
        w.Write(ReplayConstants.HitSnapshotVersion);
        w.Write(contexts.Count);
        foreach (var h in contexts)
        {
            w.Write(h.CurrentFloorID);
            w.Write(h.CurrAngle);
            w.Write(h.OverloadCounter);
            w.Write(h.NoFailHit);
            w.Write(h.IsAuto);
            w.Write(h.NextFloorAuto);
            w.Write(h.CachedAngle);
            w.Write(h.TargetExitAngle);
            w.Write(h.MidspinInfiniteMargin);
            w.Write(h.RDC_auto);
            w.Write(h.curFreeRoamSection);
            // v2 追加：r150+ 异步输入命中 tick（旧版录制恒 null，写 0 长度标记）
            w.Write(h.HitTick.HasValue);
            if (h.HitTick.HasValue)
                w.Write(h.HitTick.Value);
        }
    }

    private static void WriteCursorTrack(BinaryWriter w, List<CursorSample> track, int count)
    {
        w.Write(ReplayConstants.MagicCursorTrack);
        w.Write(ReplayConstants.CursorTrackVersion);
        // 长局高帧率轨迹按索引均匀抽样并保留首尾，避免成功写出读取器拒绝的条数。
        w.Write(count);
        for (int i = 0; i < count; i++)
        {
            var s = track[CursorSample.SourceIndex(i, track.Count, count)];
            w.Write(s.SongPosition);
            w.Write(s.X);
            w.Write(s.Y);
        }
    }

    /// <summary>
    /// 写结构校验段（尾部可选段，位于键盘音覆盖段之后）。没有值时一个字节
    /// 都不写——「段不存在」就是「没有结构校验」，与音频/覆盖段同一约定。
    /// </summary>
    private static void WriteStructureHash(BinaryWriter w, int? structureHash)
    {
        if (!structureHash.HasValue) return;
        w.Write(ReplayConstants.MagicStructureHash);
        w.Write(ReplayConstants.StructureHashVersion);
        w.Write(structureHash.Value);
    }

    /// <summary>
    /// 写稳定哈希段（尾部可选段，位于结构校验段之后）。四个值齐才写——
    /// 段的存在本身就是「用稳定哈希校验」的开关，半截段是歧义态。
    /// </summary>
    private static void WriteHashesV2(BinaryWriter w, Replay.StableHashes h)
    {
        if (h == null || !h.Floor.HasValue || !h.Speed.HasValue || !h.Time.HasValue || !h.Structure.HasValue)
            return;
        w.Write(ReplayConstants.MagicHashesV2);
        w.Write(ReplayConstants.HashesV2Version);
        w.Write(h.Floor.Value);
        w.Write(h.Speed.Value);
        w.Write(h.Time.Value);
        w.Write(h.Structure.Value);
    }

    /// <summary>写检查点次数段（尾部可选段，位于稳定哈希段之后）。null 不写。</summary>
    private static void WriteCheckpointsUsed(BinaryWriter w, int? checkpointsUsed)
    {
        if (!checkpointsUsed.HasValue) return;
        w.Write(ReplayConstants.MagicCheckpointsUsed);
        w.Write(ReplayConstants.CheckpointsUsedVersion);
        w.Write(checkpointsUsed.Value);
    }

    /// <summary>
    /// 写键盘音段（尾部可选段，位于指针轨迹之后）。
    ///
    /// <para>布局：魔数 / 段版本 / 编码格式 / 采样率 / 声道 / 样本数 / 负载长度 / 负载。
    /// 长度字段必须显式写：负载是压缩数据，长度不能由「读到流尾」推出——
    /// 后面还可能追加更晚的段。</para>
    /// </summary>
    private static void WriteKeybdAudio(BinaryWriter w, KeybdAudioBlob blob)
    {
        if (!blob.HasData)
            return;
        w.Write(ReplayConstants.MagicKeybdAudio);
        w.Write(ReplayConstants.KeybdAudioVersion);
        w.Write(blob.Codec);
        w.Write(blob.SampleRate);
        w.Write(blob.Channels);
        w.Write(blob.SampleCount);
        w.Write(blob.Payload.Length);
        w.Write(blob.Payload);
    }

    /// <summary>
    /// 写键盘音播放覆盖段（尾部可选段，位于键盘音段之后）。
    ///
    /// <para>布局：魔数 / 段版本 / 标志位 / 音量 / 偏移。<b>某一项没有也照写 4 字节</b>
    /// ——布局必须定长，解码端才能靠固定偏移读完整段；「这一项有没有」由标志位
    /// 表达，不是靠字段长短。若按「有才写」做变长布局，读取端遇到未知组合就只能
    /// 猜长度，猜错就是整段错位。</para>
    /// </summary>
    private static void WriteKeybdPrefs(BinaryWriter w, KeybdPrefs prefs)
    {
        if (!prefs.HasAny)
            return;
        w.Write(ReplayConstants.MagicKeybdPrefs);
        w.Write(ReplayConstants.KeybdPrefsVersion);
        byte flags = 0;
        if (prefs.HasVolume) flags |= ReplayConstants.KeybdPrefsFlagHasVolume;
        if (prefs.HasOffset) flags |= ReplayConstants.KeybdPrefsFlagHasOffset;
        if (prefs.IsMuted) flags |= ReplayConstants.KeybdPrefsFlagIsMuted;
        w.Write(flags);
        w.Write(prefs.HasVolume ? prefs.Volume : 0);
        w.Write(prefs.HasOffset ? KeybdPrefs.ReverseOffset(prefs.OffsetMs) : 0);
    }
}
