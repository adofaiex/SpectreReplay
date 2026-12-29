using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using SpectreReplay.Features.Compat;

namespace SpectreReplay.Features.Replay;

// 回放离线误差分析：不进游戏、不回放，直接从已加载回放的 HitSnapshot 还原每次命中的
// 毫秒误差，换算公式：
//   ms = 角差(rad) × 60 / (π × pitch × bpm×speed) × 1000（已乘方向，正 = 晚按）
// 方向与逐砖速度不在回放文件里（HitSnapshot 只存角度），取自当前加载的谱面，
// 因此分析要求关卡已加载——与回放启动的前置条件一致。
// 除误差值外，逐击同步计算该击上下文的原版 Perfect/Pure 窗口宽度（毫秒），
// 供散点图做"按判定窗口归一化"的动态着色。
internal static class ReplayAnalyzer
{
    /// <summary>
    /// 判断回放记录是否属于当前已载入的关卡。时间误差分析把每个命中的楼层
    /// 编号映射到当前楼层表，因此身份证据不足时必须拒绝分析，不能把另一张谱
    /// 面的速度和方向套到旧命中上。
    /// </summary>
    internal static bool LevelIdentityMatches(ReplayData data, bool currentIsOfficial,
        string currentInternalLevelName, string currentLevelPath,
        bool currentHasStableFloorHash, IEnumerable<float> currentAngles,
        IEnumerable<scrFloor> currentFloors)
    {
        if (data == null || !data.IsOfficialLevel.HasValue
            || data.IsOfficialLevel.Value != currentIsOfficial)
            return false;

        if (currentIsOfficial)
        {
            if (string.IsNullOrWhiteSpace(data.InternalLevelName)
                || string.IsNullOrWhiteSpace(currentInternalLevelName)
                || !string.Equals(data.InternalLevelName.Trim(),
                    currentInternalLevelName.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
        }
        else if (!PathsEqual(data.LevelPath, currentLevelPath))
        {
            return false;
        }

        return HasMatchingContentHashes(data, currentIsOfficial,
            currentHasStableFloorHash, currentAngles, currentFloors);
    }

    internal static bool PathsEqual(string recorded, string current)
    {
        if (string.IsNullOrWhiteSpace(recorded) || string.IsNullOrWhiteSpace(current))
            return false;
        try
        {
            string left = Path.GetFullPath(recorded.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string right = Path.GetFullPath(current.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(left, right, PathComparison());
        }
        catch (Exception)
        {
            // A path that cannot be normalized is compared with the same platform rule.
            return string.Equals(recorded.Trim(), current.Trim(),
                PathComparison());
        }
    }

    private static StringComparison PathComparison()
    {
        return Application.platform == RuntimePlatform.WindowsPlayer
            || Application.platform == RuntimePlatform.WindowsEditor
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
    }

    private static bool HasMatchingContentHashes(ReplayData data, bool currentIsOfficial,
        bool currentHasStableFloorHash, IEnumerable<float> currentAngles,
        IEnumerable<scrFloor> currentFloors)
    {
        // Old recordings lack the complete stable hash tuple. A path or official
        // chart name alone cannot prove the floor data stayed unchanged.
        if (!data.FloorHashS.HasValue || !data.SpeedHashS.HasValue
            || !data.TimeHashS.HasValue || !data.StructureHashS.HasValue
            || currentFloors == null)
            return false;

        foreach (scrFloor floor in currentFloors)
            if (floor == null)
                return false;

        if (!currentIsOfficial && (!currentHasStableFloorHash || currentAngles == null))
            return false;

        int floorHash = currentIsOfficial ? 0 : ComputeAngleHashS(currentAngles);
        return data.FloorHashS.Value == floorHash
            && data.SpeedHashS.Value == ComputeSpeedHashS(currentFloors)
            && data.TimeHashS.Value == ComputeTimeHashS(currentFloors)
            && data.StructureHashS.Value == ComputeStructureHashS(currentFloors);
    }

    private static int ComputeAngleHashS(IEnumerable<float> angles)
    {
        var text = new StringBuilder(4096);
        foreach (float angle in angles)
        {
            float normalized = angle >= 0f ? angle % 360f : 360f - -angle % 360f;
            text.Append(normalized.ToString(CultureInfo.InvariantCulture));
        }
        return StableHash.Of(text.ToString());
    }

    private static int ComputeSpeedHashS(IEnumerable<scrFloor> floors)
    {
        var text = new StringBuilder(4096);
        foreach (scrFloor floor in floors)
        {
            float speed = floor.speed * (floor.isCCW ? -1f : 1f);
            text.Append(((double)speed).ToString(CultureInfo.InvariantCulture));
        }
        return StableHash.Of(text.ToString());
    }

    private static int ComputeTimeHashS(IEnumerable<scrFloor> floors)
    {
        var text = new StringBuilder(4096);
        scrFloor previous = null;
        foreach (scrFloor floor in floors)
        {
            if (previous != null)
                text.Append((floor.entryTime - previous.entryTime)
                    .ToString("F4", CultureInfo.InvariantCulture));
            previous = floor;
        }
        return StableHash.Of(text.ToString());
    }

    private static int ComputeStructureHashS(IEnumerable<scrFloor> floors)
    {
        var text = new StringBuilder(4096);
        foreach (scrFloor floor in floors)
        {
            text.Append(floor.holdLength).Append('|')
                .Append(floor.tapsNeeded).Append('|')
                .Append(floor.numPlanets).Append('|')
                .Append(floor.freeroam ? 1 : 0).Append('|')
                .Append(floor.freeroamRegion).Append('|')
                .Append(floor.freeroamEndEarlyBeats).Append('|')
                .Append(floor.countdownTicks).Append('\n');
        }
        return StableHash.Of(text.ToString());
    }

    internal sealed class Report
    {
        internal int TotalHits;      // 回放文件里的命中总数
        internal int AnalyzedHits;   // 纳入统计的命中数
        internal int EarlyCount;
        internal int LateCount;
        internal float MedianMs;
        internal float MeanMs;
        internal float SigmaMs;
        internal float MinMs;
        internal float MaxMs;
        internal List<float> SamplesMs;    // 按命中顺序
        internal List<float> PerfectWinMs; // 与 SamplesMs 平行：该击上下文的 Perfect 窗口宽
        internal List<float> PureWinMs;    // 同上：Pure 窗口宽
    }

    /// <summary>返回 null 时 reason 为本地化键后缀（need_level / no_data）</summary>
    internal static Report Analyze(ReplayData data, out string reason)
    {
        reason = null;
        var floors = ADOBase.lm != null ? ADOBase.lm.listFloors : null;
        scrConductor conductor = ADOBase.conductor;
        if (data == null || data.HitSnapshots.Count == 0)
        {
            reason = "no_data";
            return null;
        }
        if (floors == null || floors.Count == 0 || conductor == null)
        {
            reason = "need_level";
            return null;
        }

        string currentLevelPath = null;
        bool currentHasStableFloorHash = ADOBase.isOfficialLevel;
        IEnumerable<float> currentAngles = null;
        try
        {
            currentLevelPath = ADOBase.levelPath;
            if (!ADOBase.isOfficialLevel)
            {
                var levelData = ADOBase.editor != null
                    ? ADOBase.editor.levelData
                    : ADOBase.customLevel?.levelData;
                currentHasStableFloorHash = levelData != null
                    && !levelData.isOldLevel && levelData.angleData != null;
                if (currentHasStableFloorHash)
                    currentAngles = levelData.angleData;
            }
        }
        catch (Exception)
        {
            // Scene transitions can leave scnGame.instance unavailable. Treat the
            // identity as unknown and skip analysis instead of reading a stale floor
            // table through a half-unloaded scene.
        }
        if (!LevelIdentityMatches(data, ADOBase.isOfficialLevel, GCS.internalLevelName,
            currentLevelPath, currentHasStableFloorHash, currentAngles, floors))
        {
            reason = "need_level";
            return null;
        }
        // 返回编辑态时游戏已重置 song.pitch。楼层 entryTime 不含 pitch，
        // 因此必须按录制时的谱面音高和实际播放模式换算毫秒与判定窗口。
        double bpm = data.Bpm ?? conductor.bpm;
        if (!(bpm > 0) || double.IsInfinity(bpm)) bpm = conductor.bpm;
        bool editor = data.SceneName == "scnEditor";
        float trial = !editor && data.SpeedTrailMode == true ? (float)(data.SpeedTrail ?? 1.0) : 1f;
        double speed = editor && data.QuickPitched == true ? data.PlaybackSpeed ?? 1.0 : trial;
        double chartPitch = data.IsOfficialLevel == true
            ? ADOBase.lm.pitch_forUnityUseOnly
            : (data.Pitch ?? 100) / 100.0;
        if (chartPitch <= 0) chartPitch = 1.0;
        float pitch = (float)(chartPitch * speed);
        if (!(trial > 0f) || float.IsInfinity(trial) || !(pitch > 0f) || float.IsInfinity(pitch)
            || !(bpm > 0) || double.IsInfinity(bpm))
        {
            reason = "no_data";
            return null;
        }

        Difficulty savedDifficulty = GCS.difficulty;
        float savedSpeedTrial = GCS.currentSpeedTrial;
        var samples = new List<float>(data.HitSnapshots.Count);
        var perfectWins = new List<float>(data.HitSnapshots.Count);
        var pureWins = new List<float>(data.HitSnapshots.Count);
        try
        {
            GCS.currentSpeedTrial = trial;
            if (data.JudgeMode is string judgeMode
                && Enum.TryParse(judgeMode, out Difficulty recorded)
                && Enum.IsDefined(typeof(Difficulty), recorded))
                GCS.difficulty = recorded;
            foreach (var hit in data.HitSnapshots)
            {
                // 自动命中与 midspin 无限判定没有时间含义，与实时统计口径一致
                if (hit.IsAuto || hit.MidspinInfiniteMargin)
                    continue;
                if (hit.CurrentFloorID < 0 || hit.CurrentFloorID >= floors.Count)
                    continue;
                scrFloor floor = floors[hit.CurrentFloorID];
                // CurrentFloorID 记录被离开的地板：逼近目标出角期间的角速度由它的 speed 决定
                double bpmTimesSpeed = bpm * floor.speed;
                if (Math.Abs(bpmTimesSpeed) < 1e-6)
                    continue;
                double dir = floor.isCCW ? -1.0 : 1.0;
                double diffRad = (hit.CachedAngle - hit.TargetExitAngle) * dir;
                double ms = diffRad * 60.0 / (Math.PI * pitch * bpmTimesSpeed) * 1000.0;
                if (double.IsNaN(ms) || double.IsInfinity(ms))
                    continue;
                samples.Add((float)ms);
                double degToMs = (Math.PI / 180.0) * 60.0
                    / (Math.PI * pitch * bpmTimesSpeed) * 1000.0;
                // 形状差异（r150 起返回结构体、之前按判定档返回单个 double）由兼容层吸收。
                // 解析不出来时填 0：HitScatterMath.Windows 见非正值会自动退回 25/60ms 兜底，
                // 所以这里不需要让整个分析失败——误差值本身仍然是对的。
                // 判定的是下一块地板；与 scrPlanet.GetHitMargin 的 ScaleMargin 链一致。
                double marginScale = floor.nextfloor != null ? floor.nextfloor.marginScale : 1.0;
                if (GameCompat.AngleBoundary(GCS.difficulty, bpmTimesSpeed, pitch, marginScale,
                        out _, out double perfectDeg, out double pureDeg))
                {
                    perfectWins.Add((float)(perfectDeg * degToMs));
                    pureWins.Add((float)(pureDeg * degToMs));
                }
                else
                {
                    perfectWins.Add(0f);
                    pureWins.Add(0f);
                }
            }
        }
        finally
        {
            GCS.difficulty = savedDifficulty;
            GCS.currentSpeedTrial = savedSpeedTrial;
        }
        if (samples.Count == 0)
        {
            reason = "no_data";
            return null;
        }

        var sorted = samples.OrderBy(x => x).ToList();
        float mean = samples.Average();
        return new Report
        {
            TotalHits = data.HitSnapshots.Count,
            AnalyzedHits = samples.Count,
            EarlyCount = samples.Count(x => x < 0),
            LateCount = samples.Count(x => x >= 0),
            MedianMs = sorted.Count % 2 == 1
                ? sorted[sorted.Count / 2]
                : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) * 0.5f,
            MeanMs = mean,
            SigmaMs = Mathf.Sqrt(samples.Average(x => (x - mean) * (x - mean))),
            MinMs = sorted[0],
            MaxMs = sorted[sorted.Count - 1],
            SamplesMs = samples,
            PerfectWinMs = perfectWins,
            PureWinMs = pureWins,
        };
    }
}
