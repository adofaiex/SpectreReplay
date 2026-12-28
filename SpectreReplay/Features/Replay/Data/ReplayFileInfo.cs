using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace SpectreReplay.Features.Replay;

/// <summary>
/// 一份回放的「只读摘要」，给回放列表点开时展示用。
///
/// <para><b>为什么单独一个类型，而不是把 <see cref="ReplayData"/> 直接交给界面。</b>
/// 界面要的是**已经算好、可以直接摆的文字**，不是一堆可空字段。让界面去
/// 直接读 <c>SongName</c>／<c>Bpm</c> 这类属性，会把「字段缺失怎么办」「BPM 是 0 怎么办」
/// 这类判断散到 UI 层——而 UI 层每加一行都在 OnGUI 里，抛异常就等于整个设置
/// 面板被 UMM 收掉（见 <see cref="Pages.Pages"/> 的规矩）。所以这里把
/// 取值、缺省、格式化一次做完，界面只负责排版。</para>
///
/// <para><b>能显示什么由「录制时到底写了什么」决定，不是由数据结构有什么决定。</b>
/// 例如 <c>StartTime</c> 在 <see cref="Replay"/> 里有字段、编码器也写了，
/// 但录制侧从来不给它赋值 ⇒ 读出来恒为空。把这种字段摆到界面上，
/// 玩家看到的是一条**永远空着的「录制时间」**，比不显示更糟。
/// 所以这里只暴露确有数据的东西，时间一律用文件时间。</para>
/// </summary>
internal sealed class ReplayFileInfo
{
    internal string FilePath;
    internal string FileName;
    internal bool Encrypted;        // false = .psprp（不加密变体）
    internal long FileBytes;
    internal DateTime FileTime;     // 最后写入时间（本地时区）

    internal string SongName;
    internal string ArtistName;
    internal string JudgeMode;
    internal string LevelPath;
    internal bool IsOfficialLevel;
    internal string InternalLevelName;

    internal int StartTileIndex;
    internal int EndTileIndex;
    internal double BpmValue;
    internal int PitchValue;
    internal double PlaybackSpeed;
    internal string HitMarginLimit;
    internal string ModVersionText;
    internal double PercentXacc;
    /// <summary>普通 Accuracy（由判定分布按官方公式还原；无判定数据时为 -1）。</summary>
    internal double Accuracy;

    /// <summary>
    /// X-Accuracy。**优先由判定分布按官方公式还原**，取不到才退回文件里存的那个值。
    ///
    /// <para>文件里存的值是录制时算的，早期版本的分母用了 <c>hitMargins.Count</c>，
    /// 把中旋 / 多压这类无权重档位也算了进去——一局全完美会被显示成 96%。
    /// 判定分布在文件里，本地重算即可纠正，不用让玩家重录。</para>
    /// </summary>
    internal double Xacc;

    /// <summary>
    /// Legacy（≤3.3.1）口径的 X-Accuracy：同一份判定分布在 r148 官方公式下
    /// 的取值。**只在 3.4.0 本机展示**（3.3.1 本机不展示 3.4.0 口径——
    /// 2026-11-14 用户裁定）；无判定分布时 -1（界面不画，而不是画成 0%）。
    /// </summary>
    internal double CrossXacc = -1.0;

    /// <summary>Legacy（≤3.3.1）口径的 Accuracy。规则与 <see cref="CrossXacc"/> 相同。</summary>
    internal double CrossAccuracy = -1.0;

    internal int KeyCount;
    internal int HitCount;
    /// <summary>回放时长（秒，按键事件的最后时刻）。取不到就是 0。</summary>
    internal double DurationSeconds;

    /// <summary>判定分布，按 <see cref="HitMargin"/> 枚举顺序；解析失败就是 null。</summary>
    internal int[] JudgmentCounts;

    /// <summary>读不出来时的原因（已本地化的短句）。成功为 null。</summary>
    internal string Error;

    internal bool Ok => Error == null;

    /// <summary>
    /// 从磁盘读一份文件并算出摘要。**不装载、不产生任何全局副作用**
    /// （走 <see cref="ReplayManager.ReadReplayData"/>，不碰键盘音）。
    ///
    /// <para>异常一律在内部吃掉并转成 <see cref="Error"/>：这是给界面点的按钮用的，
    /// 抛出去会让整个设置面板消失。</para>
    /// </summary>
    internal static ReplayFileInfo FromFile(string path, ReplayData decoded = null)
    {
        var info = new ReplayFileInfo
        {
            FilePath = path ?? "",
            FileName = string.IsNullOrEmpty(path) ? "" : Path.GetFileNameWithoutExtension(path),
            Encrypted = !(path ?? "").EndsWith(ReplayConstants.ExtensionNoEncrypt,
                StringComparison.OrdinalIgnoreCase),
        };

        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
            {
                info.Error = "file_gone";
                return info;
            }
            info.FileBytes = fi.Length;
            info.FileTime = fi.LastWriteTime;
        }
        catch
        {
            // 文件信息都读不到，后面的解码没有意义。
            info.Error = "io_error";
            return info;
        }

        ReplayData data = decoded;
        try
        {
            if (data == null && !ReplayManager.ReadReplayData(out data, path))
            {
                info.Error = "decode_failed";
                return info;
            }
        }
        catch
        {
            info.Error = "decode_failed";
            return info;
        }

        if (data == null)
        {
            info.Error = "decode_failed";
            return info;
        }

        Apply(info, data);
        return info;
    }

    /// <summary>
    /// 用已经在内存里的一份回放数据算出摘要——**读的是字节，不是文件**。
    ///
    /// <para>给云端列表用：那份文件只存在于 Steam Cloud，本地没有任何路径。
    /// 为了展开详情先把它写到磁盘上，会在玩家存档目录里留副本，且下次
    /// <see cref="CloudReplay.RestoreMissing"/> 会因为「本地已有」而跳过真正该补的文件。
    /// 所以这里只收 <see cref="ReplayData"/>，路径/文件名/大小/时间由调用方给。</para>
    ///
    /// <para><paramref name="error"/> 非空表示「根本没拿到数据」：调用方已经知道
    /// 失败原因（下载失败、名字不合法……），这里不重复猜测，只把文件行填上后返回。</para>
    /// </summary>
    /// <param name="data">已解码的回放；<paramref name="error"/> 非空时可为 null。</param>
    /// <param name="path">展示/日志用路径；云端传空串。</param>
    /// <param name="name">展示用文件名（不含扩展名）。</param>
    /// <param name="bytes">文件字节数；未知传 0。</param>
    /// <param name="time">最后写入时间；未知传 <c>default</c>（界面显示占位）。</param>
    /// <param name="encrypted">是否为加密变体。</param>
    /// <param name="error">失败原因码；成功为 null。</param>
    internal static ReplayFileInfo FromData(ReplayData data, string path, string name,
        long bytes, DateTime time, bool encrypted, string error = null)
    {
        var info = new ReplayFileInfo
        {
            FilePath = path ?? "",
            FileName = name ?? "",
            Encrypted = encrypted,
            FileBytes = bytes,
            FileTime = time,
            Error = error,
        };
        if (data == null) return info;
        Apply(info, data);
        return info;
    }

    /// <summary>
    /// 把 <see cref="ReplayData"/> 映射成可直接排版的字段。
    ///
    /// <para>抽出来是因为本地文件与云端字节是**同一份格式、同一个解码器**，
    /// 两条路径各写一遍取值，迟早有一边漏掉某个字段（而漏掉的恰好是
    /// 玩家盯着的那个数字时，没人看得出是漏了）。</para>
    /// </summary>
    private static void Apply(ReplayFileInfo info, ReplayData data)
    {
        // 缺省值与旧版 Str/Bool/Int/Dbl 四个辅助方法逐字一致：缺字符串记空串，缺数值记 0。
        info.SongName = data.SongName ?? "";
        info.ArtistName = data.ArtistName ?? "";
        info.JudgeMode = data.JudgeMode ?? "";
        info.LevelPath = data.LevelPath ?? "";
        info.InternalLevelName = data.InternalLevelName ?? "";
        info.IsOfficialLevel = data.IsOfficialLevel == true;
        info.HitMarginLimit = data.HitMarginLimit ?? "";
        info.ModVersionText = data.ModVersion ?? "";
        info.StartTileIndex = data.StartTile ?? 0;
        info.EndTileIndex = data.EndTile ?? 0;
        info.BpmValue = data.Bpm ?? 0.0;
        info.PitchValue = data.Pitch ?? 0;
        info.PlaybackSpeed = data.RecordedSpeed();
        info.PercentXacc = data.PercentXacc ?? 0.0;

        info.KeyCount = data.KeyEvents != null ? data.KeyEvents.Count : 0;
        info.HitCount = data.HitSnapshots != null ? data.HitSnapshots.Count : 0;
        info.DurationSeconds = LastKeyPosition(data);
        // 分布下标 = 录制版本的枚举顺序，读取端按当前枚举解释——录制版本跨
        // 重排点（r150）时必须先重排：SpVersion 驱动、无版本戳按桶数判别，
        // 见 HitMarginCompat.RemapJudgments（2026-11-14 用户追问发现的错位）。
        info.JudgmentCounts = SpectreReplay.Features.Compat.HitMarginCompat.RemapJudgments(ParseJudgments(data.JudgmentList ?? ""), data.SpVersion);
        info.Accuracy = SpectreReplay.Features.Compat.HitMarginCompat.Accuracy(info.JudgmentCounts);
        // 判定分布缺失（老文件）时才信文件里存的那个数：它是录制时的口径，
        // 早期版本分母错、全完美局会显示成 96%。能重算就重算。
        double recomputed = SpectreReplay.Features.Compat.HitMarginCompat.XAcc(info.JudgmentCounts);
        // 重算的是「无惩罚分子/分母」——官方口径还要乘 0.9875^checkpointsUsed
        // （scrMarginTracker.cs:216）。次数段在场才乘（新录制才有）；旧回放
        // 不知道次数，维持原样显示（偏高是已知口径缺口，不伪造数据）。
        // 豁免看回放的来源场景，与当前在哪个界面查看无关。
        if (recomputed >= 0.0 && data.SceneName != "scnEditor"
            && data.CheckpointsUsed is int used && used > 0)
            recomputed *= System.Math.Pow(0.9875, used);
        info.Xacc = recomputed >= 0.0 ? recomputed : info.PercentXacc;

        // 跨口径（2026-11-14 用户裁定收敛：只在 3.4.0 本机展示 3.3.1 口径；
        // 3.3.1 本机不展示 3.4.0 口径）。惩罚规则与现役口径行一致（次数在场才乘）。
        if (SpectreReplay.Features.Compat.HitMarginCompat.HasXPerfect)
        {
            info.CrossAccuracy = SpectreReplay.Features.Compat.HitMarginCompat.LegacyAccuracy(
                info.JudgmentCounts);
            double crossX = SpectreReplay.Features.Compat.HitMarginCompat.LegacyXAcc(
                info.JudgmentCounts);
            if (crossX >= 0.0 && data.SceneName != "scnEditor"
                && data.CheckpointsUsed is int crossUsed && crossUsed > 0)
                crossX *= System.Math.Pow(0.9875, crossUsed);
            info.CrossXacc = crossX;
        }
    }

    internal static string FormatSpeed(double speed)
        => speed > 0.0 && !double.IsInfinity(speed)
            ? speed.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) : "?";

    /// <summary>按键流里最晚的那个时间点。没有按键就是 0。</summary>
    private static double LastKeyPosition(ReplayData data)
    {
        if (data.KeyEvents == null || data.KeyEvents.Count == 0)
            return 0.0;
        double max = 0.0;
        // 线性扫：文件本来就已经全读进内存了，这点开销可以忽略，
        // 而排序会改变列表顺序——将来若有人拿它干别的，会踩到意外副作用。
        for (int i = 0; i < data.KeyEvents.Count; i++)
        {
            double p = data.KeyEvents[i].SongPosition;
            if (p > max) max = p;
        }
        return max;
    }

    /// <summary>
    /// 解析录制时写下的 <c>JudgmentList</c>（形如 <c>[0,3,17,…]</c>）。
    /// <para>**下标是录制版本的枚举顺序**，不是当前版本的——重排由
    /// <c>HitMarginCompat.RemapJudgments</c> 负责（见 <see cref="Apply"/>）。</para>
    ///
    /// **必须容错**：这个字符串来自玩家可编辑的文件，缺失、截断、含非数字
    /// 都会出现。解析失败返回 null（界面据此不画判定分布），而不是抛异常
    /// 或者画一排 0——后者看起来像「这局全是 TooEarly」，是错误信息。
    /// </summary>
    internal static int[] ParseJudgments(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        string s = raw.Trim();
        if (s.Length < 2 || s[0] != '[' || s[s.Length - 1] != ']') return null;
        s = s.Substring(1, s.Length - 2);
        if (s.Length == 0) return null;

        string[] parts = s.Split(',');
        var counts = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i].Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int v) || v < 0)
            {
                return null;
            }
            counts[i] = v;
        }
        return counts;
    }

    /// <summary>判定桶总数（排除 Auto 之类不计入的项？不排——玩家要看的是全量分布）。</summary>
    internal int JudgmentTotal()
    {
        if (JudgmentCounts == null) return 0;
        int sum = 0;
        for (int i = 0; i < JudgmentCounts.Length; i++) sum += JudgmentCounts[i];
        return sum;
    }

    private static readonly string[] JudgmentNames =
    {
        "TooEarly", "VeryEarly", "EarlyPerfect", "PerfectMinus",
        "XPerfect", "PerfectPlus", "LatePerfect", "VeryLate", "Perfect",
        "TooLate", "Multipress", "FailMiss", "FailOverload",
        "Auto", "OverPress", "Midspin", "FailedFloor",
    };

    /// <summary>与 <see cref="JudgmentNames"/> 逐项平行的文案键。</summary>
    private static readonly string[] JudgmentLocaleKeys =
    {
        "playback.judge.tooearly", "playback.judge.veryearly",
        "playback.judge.earlyperfect", "playback.judge.perfectminus",
        "playback.judge.xperfect", "playback.judge.perfectplus",
        "playback.judge.lateperfect", "playback.judge.verylate",
        "playback.judge.perfect", "playback.judge.toolate", "playback.judge.multipress",
        "playback.judge.failmiss", "playback.judge.failoverload",
        "playback.judge.auto", "playback.judge.overpress",
        "playback.judge.midspin", "playback.judge.failedfloor",
    };

    /// <summary>能显示多少行（上限；实际只画计数 &gt; 0 的那些）。</summary>
    internal static int JudgmentRowCount => JudgmentNames.Length;

    /// <summary>
    /// 第 <paramref name="row"/> 行该显示什么。返回 false = 这行不画
    /// （计数为 0，或本版游戏根本没有这个判定）。
    /// </summary>
    internal bool JudgmentRow(int row, out string localeKey, out int count)
    {
        localeKey = null;
        count = 0;
        if (JudgmentCounts == null || row < 0 || row >= JudgmentNames.Length)
            return false;
        if (JudgmentNames[row] == "Perfect" && SpectreReplay.Features.Compat.HitMarginCompat.HasXPerfect)
            return false; // 新枚举只显示新桶，不把旧别名重复计入。
        if (!SpectreReplay.Features.Compat.HitMarginCompat.TryResolve(JudgmentNames[row], out var margin))
            return false;   // 本版游戏没这个成员：不画，而不是画一个 0
        int idx = (int)margin;
        if ((uint)idx >= (uint)JudgmentCounts.Length)
            return false;
        count = JudgmentCounts[idx];
        if (count <= 0)
            return false;
        localeKey = JudgmentLocaleKeys[row];
        return true;
    }

    /// <summary>
    /// 带结算面板颜色的版本（给 <c>ReplayInfoPanel.DrawJudgments</c> 用）。
    ///
    /// <para>颜色取自 <c>RDConstants.data.hitMarginColoursUI</c>（游戏自己的
    /// 结算面板配色）。取不到（老版本字段改名、常量未初始化等）时退到
    /// 本项目的静态配色——玩家看到的仍然是"Perfect 绿 / 失败红"这套共识色，
    /// 不会糊成一片白。</para>
    ///
    /// <para>**3.3.1 兼容**：旧版没有 XPerfect / PerfectPlus / PerfectMinus /
    /// Midspin / FailedFloor 这些成员，TryResolve 返回 false，对应桶自动跳过
    /// （与 <see cref="JudgmentRow"/> 同一套逻辑）。老回放的分布按**录制版本**
    /// 的枚举顺序存，<see cref="Apply"/> 已按 SpVersion/桶数把它重排到当前
    /// 枚举（<c>HitMarginCompat.RemapJudgments</c>，2026-11-14 修正——旧注释
    /// 声称"不需要转换"，对下标 0–3 成立、对 4+ 不成立），这里的按名解析
    /// 只在重排后的数组上取值。</para>
    /// </summary>
    internal bool JudgmentRowVisual(int row, out string localeKey, out int count,
        out Color tone)
    {
        tone = Color.white;
        if (!JudgmentRow(row, out localeKey, out count)) return false;
        tone = JudgmentTone(JudgmentNames[row]);
        return true;
    }

    /// <summary>档位 → 结算面板颜色（取不到时退到本项目共识色）。</summary>
    internal static Color JudgmentTone(string name)
    {
        try
        {
            var scheme = RDConstants.data?.hitMarginColoursUI;
            if (scheme != null
                && SpectreReplay.Features.Compat.HitMarginCompat.TryResolve(name, out var margin))
            {
                return scheme.SelectByHitMargin(margin);
            }
        }
        catch
        {
            // 常量未初始化 / 字段缺失：走下面的静态兜底。结算配色是锦上添花，
            // 不能让分布行整个消失。
        }

        // 本项目共识色（深底可读、按档位语义分组）。
        switch (name)
        {
            case "Perfect":
            case "XPerfect":
            case "PerfectMinus":
            case "PerfectPlus":
            case "EarlyPerfect":
            case "LatePerfect":
                return new Color(0.30f, 0.78f, 0.42f);   // 完美系：绿
            case "VeryEarly":
            case "VeryLate":
                return new Color(0.95f, 0.75f, 0.25f);   // 偏差大：黄
            case "TooEarly":
            case "TooLate":
                return new Color(0.90f, 0.45f, 0.20f);   // 偏差更大：橙
            case "FailMiss":
            case "FailOverload":
            case "FailedFloor":
                return new Color(0.92f, 0.30f, 0.30f);   // 失败：红
            case "Midspin":
            case "Multipress":
            case "Auto":
                return new Color(0.45f, 0.55f, 0.95f);   // 特殊：蓝
            default:
                return new Color(0.70f, 0.72f, 0.78f);   // 兜底：灰白
        }
    }

}
