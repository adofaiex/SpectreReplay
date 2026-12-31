using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using SpectreReplay.Features.Replay;

namespace UiPreview
{
    /// <summary>
    /// 回放文件格式往返：链接**真实的** Spectre 移植编解码（ReplayEncoder/Decoder）。
    /// 编解码是纯 System 操作，不碰引擎，可以离屏直接跑。
    /// 覆盖：新旧格式往返、空数据、两轨都有数据的形状。
    /// </summary>
    internal static class ReplayCheck
    {
        internal static int Run()
        {
            Console.WriteLine("  ── 回放格式往返（真实编解码源码） ──");
            int fail = 0;
            fail += RoundTrip("⑴ 两轨都有数据的典型局", Sample(3, 3, 5));
            fail += RoundTrip("⑵ 只有键轨（无命中）", Sample(0, 0, 5));
            fail += RoundTrip("⑶ 空回放", Sample(0, 0, 0));
            fail += RoundTrip("⑷ 只有命中无按键", Sample(3, 3, 0));
            fail += RejectsGarbage();
            fail += RejectsInvalidKeyEventTimes();
            fail += RejectsNonFiniteHitSnapshotValues();
            fail += DuplicateHitSnapshotIsReplacedOnlyWithoutJudgementOrAdvance();
            fail += DecodesV1HitSnapshots();
            fail += StartTimeSurvivesReplayDataRoundTrip();
            fail += StructureHashTailRoundTrip();
            fail += HashesV2TailRoundTrip();
            fail += CheckpointsUsedTailRoundTrip();
            fail += PracticeLengthTail();
            if (fail == 0) Console.WriteLine("    ✓ 回放格式往返全部一致");
            return fail;
        }

        /// <summary>
        /// 「录制开始」与「游戏版本」全程往返：ReplayData → FromReplayData →
        /// 编码 → 解码 → ToReplayData，两端必须相等；没有戳（旧回放）的
        /// null 也必须按既有语义原样到达（StartTime → null，SpVersion →
        /// ""，与 DeviceID 的字符串缺失语义一致），不得被半路写成 0 或
        /// Now——信息页那条「录制开始 (无)」是**真实的没有**，不是丢失。
        ///
        /// <para>背景：这两个字段原本整条链都在场（模型有、编码器写、解码器读、
        /// 信息页显示），唯独录制侧从来没人赋值 ⇒ 每份回放恒为 (无)/空。这条钉住
        /// 两侧映射：录制侧的赋值（TryStartRecording）由 ㊹ 另行钉住。</para>
        /// </summary>
        private static int StartTimeSurvivesReplayDataRoundTrip()
        {
            try
            {
                var stamped = new ReplayData();
                stamped.Reset();
                stamped.StartTime = new DateTimeOffset(2026, 11, 1, 0, 11, 24, TimeSpan.Zero);
                stamped.SpVersion = "r150";
                byte[] encoded = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(stamped));
                ReplayData back = ReplayDecoder.ToReplayData(ReplayDecoder.Decode(encoded));
                var bad = new List<string>();
                if (back.StartTime != stamped.StartTime)
                    bad.Add("StartTime 往返不一致 " + back.StartTime?.ToString("O") + " vs "
                        + stamped.StartTime.Value.ToString("O"));
                if (back.SpVersion != stamped.SpVersion)
                    bad.Add("SpVersion 往返不一致 \"" + back.SpVersion + "\" vs \"" + stamped.SpVersion + "\"");
                if (bad.Count > 0)
                {
                    foreach (var p in bad) Console.WriteLine("    ✗ ⑺ " + p);
                    return bad.Count;
                }

                var bare = new ReplayData();
                bare.Reset();
                byte[] encoded2 = ReplayEncoder.Encode(ReplayDecoder.FromReplayData(bare));
                ReplayData back2 = ReplayDecoder.ToReplayData(ReplayDecoder.Decode(encoded2));
                if (back2.StartTime != null)
                {
                    Console.WriteLine("    ✗ ⑺ 无戳回放的 StartTime null 被半路伪造成了 " + back2.StartTime?.ToString("O"));
                    return 1;
                }
                if (back2.SpVersion != "")
                {
                    Console.WriteLine("    ✗ ⑺ 无戳回放的 SpVersion 落盘后应是空串（DeviceID 同语义），实际 \""
                        + back2.SpVersion + "\"");
                    return 1;
                }
                Console.WriteLine("    ✓ ⑺ StartTime/SpVersion 往返保真（有戳/无戳两态）");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("    ✗ ⑺ 抛异常 " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        /// <summary>
        /// 结构校验段（尾部可选段）两态往返：有值 → 编码写段、解码读回相等；
        /// 无值 → 一个字节不写、解码得 null。「段不存在」必须是「没有记录」
        /// 的唯一表示——两态都写出值或都有段都是错的。
        /// </summary>
        private static int StructureHashTailRoundTrip()
        {
            try
            {
                var with = Sample(2, 2, 4);
                with.StructureHash = -12345;
                Replay back = ReplayDecoder.Decode(ReplayEncoder.Encode(with));
                if (back.StructureHash != with.StructureHash)
                {
                    Console.WriteLine("    ✗ ⑻ 有值态往返不一致 " + back.StructureHash?.ToString()
                        + " vs " + with.StructureHash);
                    return 1;
                }

                var without = Sample(2, 2, 4);
                Replay back2 = ReplayDecoder.Decode(ReplayEncoder.Encode(without));
                if (back2.StructureHash != null)
                {
                    Console.WriteLine("    ✗ ⑻ 无值态不该有段，却解出 " + back2.StructureHash);
                    return 1;
                }
                Console.WriteLine("    ✓ ⑻ 结构校验段往返（有值/无值两态）");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("    ✗ ⑻ 抛异常 " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        /// <summary>
        /// 稳定哈希段（尾部可选段）两态往返：四件套齐 → 编码写段、解码读回逐项
        /// 相等；缺任一 → 一个字节不写、解码得 null（段不存在 = 回落旧字段，
        /// 半截段是歧义态，绝不允许出现）。另验 FNV-1a 的已知向量——换运行时
        /// 换机器，值必须恒等，这是整个「跨运行时稳定」卖点的锚。
        /// </summary>
        private static int HashesV2TailRoundTrip()
        {
            try
            {
                // FNV-1a 32 已知向量（规范自证）：空串 2166136261、
                // "a" 0xE40C292C、"foobar" 0xBF9CF968。
                var vectors = new (string s, uint want)[]
                {
                    ("", 2166136261u),
                    ("a", 0xE40C292Cu),
                    ("foobar", 0xBF9CF968u),
                };
                foreach (var (s, want) in vectors)
                {
                    int got = StableHash.Of(s);
                    if ((uint)got != want)
                    {
                        Console.WriteLine("    ✗ ⑽ FNV-1a 已知向量不符 \"" + s + "\": 0x"
                            + ((uint)got).ToString("X8") + " vs 0x" + want.ToString("X8"));
                        return 1;
                    }
                }

                var full = Sample(2, 2, 4);
                full.HashesV2 = new Replay.StableHashes
                {
                    Floor = 123456789, Speed = -987654321, Time = int.MinValue, Structure = 42,
                };
                Replay back = ReplayDecoder.Decode(ReplayEncoder.Encode(full));
                if (back.HashesV2 == null
                    || back.HashesV2.Floor != full.HashesV2.Floor
                    || back.HashesV2.Speed != full.HashesV2.Speed
                    || back.HashesV2.Time != full.HashesV2.Time
                    || back.HashesV2.Structure != full.HashesV2.Structure)
                {
                    Console.WriteLine("    ✗ ⑽ 稳定哈希段往返不一致或有缺项");
                    return 1;
                }

                var none = Sample(2, 2, 4);
                Replay back2 = ReplayDecoder.Decode(ReplayEncoder.Encode(none));
                if (back2.HashesV2 != null)
                {
                    Console.WriteLine("    ✗ ⑽ 无稳定哈希不该有段，却解出了值");
                    return 1;
                }
                Console.WriteLine("    ✓ ⑽ 稳定哈希段（FNV-1a 向量 + 两态往返）");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("    ✗ ⑽ 抛异常 " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        /// <summary>
        /// 检查点次数段（尾部可选段）两态往返：有值 → 编码写段、解码读回相等；
        /// 无值（旧回放）→ 一个字节不写、解码得 null——「不知道次数」只有一种
        /// 表示，显示端据此决定是否乘 0.9875^n 惩罚（审计 D-F8）。
        /// </summary>
        private static int CheckpointsUsedTailRoundTrip()
        {
            try
            {
                var with = Sample(2, 2, 4);
                with.CheckpointsUsed = 3;
                Replay back = ReplayDecoder.Decode(ReplayEncoder.Encode(with));
                if (back.CheckpointsUsed != 3)
                {
                    Console.WriteLine("    ✗ ⑾ 检查点次数往返不一致 " + back.CheckpointsUsed?.ToString());
                    return 1;
                }
                var none = Sample(2, 2, 4);
                Replay back2 = ReplayDecoder.Decode(ReplayEncoder.Encode(none));
                if (back2.CheckpointsUsed != null)
                {
                    Console.WriteLine("    ✗ ⑾ 无值不该有段，却解出 " + back2.CheckpointsUsed);
                    return 1;
                }
                Console.WriteLine("    ✓ ⑾ 检查点次数段（有值/无值两态）");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("    ✗ ⑾ 抛异常 " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        internal static int PracticeLengthTail()
        {
            int failed = 0;
            void Check(bool ok, string label)
            {
                Console.WriteLine((ok ? "    ✓ " : "    ✗ ") + label);
                if (!ok) failed++;
            }

            static bool RejectsValue(Action operation, string reason)
            {
                try { operation(); }
                catch (InvalidDataException error) when (error.Message.StartsWith(reason, StringComparison.Ordinal))
                {
                    return true;
                }
                return false;
            }

            // 直接构造尾段，防止读写两侧同时改变布局仍通过普通往返。
            static byte[] Append(byte[] prefix, int version, int value, string magic = "PractLen")
            {
                using var stream = new MemoryStream();
                using var writer = new BinaryWriter(stream);
                writer.Write(prefix);
                writer.Write(System.Text.Encoding.ASCII.GetBytes(magic));
                writer.Write(version);
                writer.Write(value);
                return stream.ToArray();
            }

            foreach (var (start, length) in new (int, int?)[] { (12, null), (0, 0), (0, 20), (12, 20) })
            {
                var data = new ReplayData { StartTile = start, EndTile = 15, SpeedTrailMode = true,
                    PracticeLength = length, CheckpointsUsed = 3, StructureHash = 42,
                    FloorHashS = 1, SpeedHashS = 2, TimeHashS = 3, StructureHashS = 4 };
                var snapshot = data.SnapshotForSave();
                data.Reset();
                var replay = ReplayDecoder.FromReplayData(snapshot);
                byte[] bytes = ReplayEncoder.Encode(replay);
                var back = ReplayDecoder.ToReplayData(ReplayDecoder.Decode(bytes));
                string value = length?.ToString() ?? "null";
                Check(data.PracticeLength == null && snapshot.PracticeLength == length
                    && back.PracticeLength == length && back.StartTile == start && back.EndTile == 15
                    && back.CheckpointsUsed == 3 && back.StructureHash == 42 && back.StructureHashS == 4,
                    $"PRAC01 起点 {start} 停录砖 15，快照和重载保留练习长度 {value}，下一局已重置");
                var prefix = ReplayCompression.Decompress(bytes);
                int checkpoint = IndexOfBytes(prefix, "ChkCount"u8.ToArray());
                int afterCheckpoint = checkpoint + 16;
                Check(checkpoint >= 0 && afterCheckpoint <= prefix.Length && (length.HasValue
                    ? prefix.AsSpan().SequenceEqual(Append(prefix[..afterCheckpoint], 1, length.Value))
                    : prefix.Length == afterCheckpoint),
                    $"PRAC02 长度 {value} 的练习段仅在已知时紧跟 ChkCount，按 v1 小端布局写入");
            }

            Replay source = Sample(1, 2, 7);
            source.Metadata.StartTile = 12;
            byte[] emptyCursor = ReplayCompression.Decompress(ReplayEncoder.Encode(source));
            int cursor = IndexOfBytes(emptyCursor, "MousePts"u8.ToArray());
            if (cursor < 0) throw new InvalidOperationException("Practice fixture lacks the expected empty cursor section");
            byte[] legacy = emptyCursor[..cursor];
            var old = ReplayDecoder.Decode(ReplayCompression.Compress(legacy));
            var sparse = ReplayDecoder.Decode(ReplayCompression.Compress(Append(legacy, 1, 20)));
            Check(old.PracticeLength == null && sparse.PracticeLength == 20 && sparse.CheckpointsUsed == null
                && sparse.CursorTrack.Count == 0 && sparse.HitSnapshots.Count == 1 && sparse.KeyEvents.Count == 2,
                "PRAC03 无任何前序可选段的旧文件和直接追加练习段的文件均能读取");

            byte[] future = Append(Array.Empty<byte>(), 2, 99);
            byte[] unknown = Append("NewChunk"u8.ToArray(), 1, 17);
            foreach (var (suffix, expected) in new (byte[], int?)[] {
                (future, null), (unknown, null), (future[..10], null), (Append(Array.Empty<byte>(), 1, 20), 20) })
            {
                byte[] raw = new byte[emptyCursor.Length + suffix.Length];
                emptyCursor.CopyTo(raw, 0);
                suffix.CopyTo(raw, emptyCursor.Length);
                bool preserved = true;
                foreach (int offset in new[] { 123, -45 })
                {
                    var edited = ReplayDecoder.Decode(ReplayCompression.Compress(raw));
                    edited.KeybdPrefs = new KeybdPrefs { HasOffset = true, OffsetMs = offset };
                    byte[] saved = ReplayEncoder.Encode(edited);
                    raw = ReplayCompression.Decompress(saved);
                    var reopened = ReplayDecoder.Decode(saved);
                    preserved &= edited.PracticeLength == expected && reopened.PracticeLength == expected
                        && reopened.KeybdPrefs.OffsetMs == offset && raw.AsSpan().EndsWith(suffix)
                        && raw.Length == emptyCursor.Length + 21 + suffix.Length;
                }
                Check(preserved, $"PRAC04 连续写回偏好保留尾段原字节及状态 {Convert.ToHexString(suffix)}");
            }

            foreach (int invalid in new[] { -1, int.MinValue, int.MaxValue })
            {
                source.PracticeLength = invalid;
                byte[] malformed = ReplayCompression.Compress(Append(legacy, 1, invalid));
                const string reason = "Invalid practice length";
                Check(RejectsValue(() => ReplayEncoder.Encode(source), reason) && RejectsValue(() => ReplayDecoder.Decode(malformed), reason),
                    $"PRAC05 编解码均拒绝起点 12 的负长度或终点溢出，长度 {invalid}");
            }

            foreach (var (initial, final) in new (int?, int?)[] { (1, 1), (1, 2), (null, 2), (0, null) })
            {
                var data = new ReplayData { StartCheckpointsUsed = initial, CheckpointsUsed = final,
                    PracticeLength = final.HasValue ? 20 : null };
                var snapshot = data.SnapshotForSave();
                data.Reset();
                var saved = ReplayDecoder.FromReplayData(snapshot);
                var back = ReplayDecoder.ToReplayData(ReplayDecoder.Decode(ReplayEncoder.Encode(saved)));
                Check(data.StartCheckpointsUsed == null && snapshot.StartCheckpointsUsed == initial
                    && back.StartCheckpointsUsed == initial && back.CheckpointsUsed == final
                    && back.PracticeLength == snapshot.PracticeLength,
                    $"PRAC06 起局检查点 {initial?.ToString() ?? "未知"}、结算 {final?.ToString() ?? "未知"} 独立保存，下一局已重置");
            }

            byte[] futureCount = Append(legacy, 2, 7, "ChkStart");
            var editedCount = ReplayDecoder.Decode(ReplayCompression.Compress(futureCount));
            editedCount.KeybdPrefs = new KeybdPrefs { IsMuted = true };
            byte[] rewritten = ReplayCompression.Decompress(ReplayEncoder.Encode(editedCount));
            Check(editedCount.StartCheckpointsUsed == null && rewritten.AsSpan().EndsWith(futureCount.AsSpan(legacy.Length)),
                "PRAC07 未知版本 ChkStart 保持起局次数未知，修改偏好时保留完整尾段");

            const string countReason = "Negative initial checkpoint count";
            byte[] negative = ReplayCompression.Compress(Append(legacy, 1, -1, "ChkStart"));
            Check(RejectsValue(() => ReplayEncoder.Encode(new Replay { StartCheckpointsUsed = -1 }), countReason)
                && RejectsValue(() => ReplayDecoder.Decode(negative), countReason), "PRAC08 编解码均拒绝负起局检查点次数");
            return failed;
        }

        private static int RoundTrip(string name, Replay src)
        {
            try
            {
                byte[] encoded = ReplayEncoder.Encode(src);
                Replay back = ReplayDecoder.Decode(encoded);
                var bad = new List<string>();
                if (back.KeyEvents.Count != src.KeyEvents.Count)
                    bad.Add("KeyEvents 数不符 " + back.KeyEvents.Count + " vs " + src.KeyEvents.Count);
                if (back.HitSnapshots.Count != src.HitSnapshots.Count)
                    bad.Add("HitSnapshots 数不符 " + back.HitSnapshots.Count + " vs " + src.HitSnapshots.Count);
                if (back.Metadata == null || back.Metadata.SongName != src.Metadata.SongName)
                    bad.Add("Metadata.SongName 不一致");
                if (back.Metadata.StartingFloorId != src.Metadata.StartingFloorId)
                    bad.Add("Metadata.StartingFloorId 不一致");
                for (int i = 0; i < src.KeyEvents.Count && i < back.KeyEvents.Count; i++)
                {
                    var a = src.KeyEvents[i]; var b = back.KeyEvents[i];
                    if (a.KeyCode != b.KeyCode || a.IsPressed != b.IsPressed
                        || Math.Abs(a.SongPosition - b.SongPosition) > 1e-9)
                    { bad.Add("KeyEvents[" + i + "] 不一致"); break; }
                }
                for (int i = 0; i < src.HitSnapshots.Count && i < back.HitSnapshots.Count; i++)
                {
                    var a = src.HitSnapshots[i]; var b = back.HitSnapshots[i];
                    if (a.CurrentFloorID != b.CurrentFloorID
                        || Math.Abs(a.CachedAngle - b.CachedAngle) > 1e-9
                        || Math.Abs(a.TargetExitAngle - b.TargetExitAngle) > 1e-9
                        || a.IsAuto != b.IsAuto || a.NoFailHit != b.NoFailHit
                        || a.MidspinInfiniteMargin != b.MidspinInfiniteMargin)
                    { bad.Add("HitSnapshots[" + i + "] 不一致"); break; }
                }
                if (bad.Count == 0) { Console.WriteLine("    ✓ " + name); return 0; }
                foreach (var p in bad) Console.WriteLine("    ✗ " + name + "：" + p);
                return bad.Count;
            }
            catch (Exception ex)
            {
                Console.WriteLine("    ✗ " + name + "：抛异常 " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        /// <summary>
        /// 损坏文件必须被干净拒绝：编码一局真实数据（格式完全合法），
        /// 解压后把 KeyEvents 段的 count 字节改成巨大值再重新压缩——
        /// 只有 ReadCount 的越界防护在位时抛出 InvalidDataException 才算通过；
        /// 其余任何结果（解出成功 / 别的异常）都是防护缺失（红）。
        ///
        /// <para><b>为什么必须核对异常消息（2026-10-19 修）。</b>原先这里是
        /// 「catch (InvalidDataException) 就算通过」，同时用**裸 gzip** 解压生产端数据。
        /// 2026-10-18 压缩层换成 <c>[算法号][长度][Brotli 体]</c> 包装后，裸 gzip 解压
        /// 第一步就抛 InvalidDataException（首字节是算法号不是 gzip 魔数），于是本断言
        /// **再也不会走到 ReadCount**，却因为异常类型恰好相同而始终报绿——MUT-P2
        /// 把 ReadCount 的守卫整个短路掉，它照样绿，这才暴露出来。
        /// 现在解压/压缩都走生产端 <see cref="ReplayCompression"/>，且只认
        /// ReadCount 那条消息；解压阶段的异常会被明确判红。</para>
        /// </summary>
        private static int RejectsGarbage()
        {
            Replay src = Sample(1, 1, 9);
            byte[] full = ReplayEncoder.Encode(src);
            byte[] payload;
            try
            {
                payload = ReplayCompression.Decompress(full);
            }
            catch (Exception ex)
            {
                Console.WriteLine("    ✗ ⑸ 测试自身无效：生产端解压失败 "
                    + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }

            // KeyEvents 段的 magic（小端 0x746E65764579654B = "KeyEvent"）
            byte[] keyMagic = { 0x4B, 0x65, 0x79, 0x45, 0x76, 0x65, 0x6E, 0x74 };
            int at = IndexOfBytes(payload, keyMagic);
            if (at < 0)
            {
                Console.WriteLine("    ✗ ⑸ 找不到 KeyEvents 段，测试无效");
                return 1;
            }
            int countPos = at + 8 + 4; // magic(8) + ver(4) 之后就是 count
            if (countPos + 4 > payload.Length)
            {
                Console.WriteLine("    ✗ ⑸ 流太短，测试无效");
                return 1;
            }
            byte[] huge = BitConverter.GetBytes(0x7FFFFFFF);
            Array.Copy(huge, 0, payload, countPos, 4);

            // 必须走生产端的压缩包装层：裸 gzip 产出的字节首字节是 0x1F，
            // ReplayDecoder 会按「旧布局 gzip」路径解，虽然也能跑到 ReadCount，
            // 但那样测的就不是新格式的实际布局了
            byte[] recompressed = ReplayCompression.Compress(payload);
            try
            {
                var got = ReplayDecoder.Decode(recompressed);
                Console.WriteLine("    ✗ ⑸ 巨大 count 未被拒绝，反而解出了 "
                    + got.KeyEvents.Count + " 个事件");
                return 1;
            }
            catch (InvalidDataException ex)
            {
                // 只认 ReadCount 那条。宽泛地认 InvalidDataException 会让
                // 「解压失败」「魔数不对」「段长越界」等任何更早的拒绝都冒充成功
                string msg = ex.Message ?? "";
                bool fromCountGuard = msg.IndexOf("Record count", StringComparison.OrdinalIgnoreCase) >= 0
                    || msg.IndexOf("exceeds remaining stream", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!fromCountGuard)
                {
                    Console.WriteLine("    ✗ ⑸ 被拒绝但**不是** ReadCount 守卫拒的：" + msg);
                    return 1;
                }
                Console.WriteLine("    ✓ ⑸ 巨大 count 被 ReadCount 守卫干净拒绝");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("    ✗ ⑸ 巨大 count 未被 InvalidDataException 拒绝："
                    + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        private static int RejectsInvalidKeyEventTimes()
        {
            var cases = new (string Name, Action<Replay> Corrupt)[]
            {
                ("NaN", replay => replay.KeyEvents[0].SongPosition = double.NaN),
                ("infinity", replay => replay.KeyEvents[0].SongPosition = double.PositiveInfinity),
                ("negative infinity", replay => replay.KeyEvents[1].SongPosition = double.NegativeInfinity),
            };

            foreach (var test in cases)
            {
                try
                {
                    Replay replay = Sample(0, 2, 31);
                    test.Corrupt(replay);
                    ReplayDecoder.Decode(ReplayEncoder.Encode(replay));
                    Console.WriteLine("    ✗ KEY-TIME-VALIDATION 按键事件时间无效时未拒绝 " + test.Name);
                    return 1;
                }
                catch (InvalidDataException ex)
                {
                    string message = ex.Message ?? "";
                    if (!message.Contains("Key event", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("    ✗ 按键事件时间被其他守卫拒绝，测试无效（" + test.Name + "）：" + message);
                        return 1;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("    ✗ 按键事件时间拒绝方式错误（" + test.Name + "）："
                        + ex.GetType().Name + ": " + ex.Message);
                    return 1;
                }
            }

            try
            {
                Replay replay = Sample(0, 2, 32);
                replay.KeyEvents[0].SongPosition = double.NaN;
                var read = ReplayReadOperation.Start(ReplayEncoder.Encode(replay), "invalid-time.psprp")
                    .GetAwaiter().GetResult();
                if (read.Data != null || string.IsNullOrEmpty(read.Error)
                    || !read.Error.Contains("Key event", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("    ✗ 后台回放读取未将损坏按键时间作为解码失败返回");
                    return 1;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("    ✗ 后台回放读取路径测试自身异常：" + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }

            Console.WriteLine("    ✓ KEY-TIME-VALIDATION 按键时间为 NaN 或正负无穷时拒绝，后台读取返回解码失败");
            return 0;
        }

        private static int DuplicateHitSnapshotIsReplacedOnlyWithoutJudgementOrAdvance()
        {
            var snapshots = new List<HitSnapshot>
            {
                new HitSnapshot { CurrentFloorID = 9, CurrAngle = 90 },
            };
            int[] recordedMargins = { 3 };
            int[] afterPreviousJudgement = { 4 };

            bool firstCallWasDeduplicated = HitSnapshotDeduplicator.ShouldDiscardPrevious(
                snapshots, recordedMargins, afterPreviousJudgement, sameFloor: false);
            if (firstCallWasDeduplicated)
            {
                Console.WriteLine("    ✗ 首次到达新楼层的 Hit 被误认为重复");
                return 1;
            }
            snapshots.Add(new HitSnapshot { CurrentFloorID = 10, CurrAngle = 100 });
            recordedMargins = afterPreviousJudgement;

            // This represents the second Hit call on the same cell. It is the first
            // call that actually produces the judgement and advances the player.
            bool repeatedCall = HitSnapshotDeduplicator.ShouldDiscardPrevious(
                snapshots, recordedMargins, afterPreviousJudgement, sameFloor: true);
            if (!repeatedCall)
            {
                Console.WriteLine("    ✗ 同格且判定计数未变的第二次 Hit 未识别为重复");
                return 1;
            }
            snapshots.RemoveAt(snapshots.Count - 1);
            snapshots.Add(new HitSnapshot { CurrentFloorID = 10, CurrAngle = 200 });

            bool keptRealHit = snapshots.Count == 2 && snapshots[0].CurrentFloorID == 9
                && snapshots[1].CurrentFloorID == 10 && snapshots[1].CurrAngle == 200;
            bool keptJudgedSameCellHit = !HitSnapshotDeduplicator.ShouldDiscardPrevious(
                snapshots, afterPreviousJudgement, new[] { 5 }, sameFloor: true);
            bool keptDifferentCellHit = !HitSnapshotDeduplicator.ShouldDiscardPrevious(
                snapshots, afterPreviousJudgement, afterPreviousJudgement, sameFloor: false);
            if (!keptRealHit || !keptJudgedSameCellHit || !keptDifferentCellHit)
            {
                Console.WriteLine("    ✗ Hit 快照去重误删了实际判定或其它楼层数据");
                return 1;
            }

            Console.WriteLine("    ✓ 同格空转 Hit 的快照由后续实际判定替换，上一格与有效判定保留");
            return 0;
        }

        private static int RejectsNonFiniteHitSnapshotValues()
        {
            var invalidValues = new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity };
            var fields = new (string Name, Action<HitSnapshot, double> SetValue)[]
            {
                (nameof(HitSnapshot.CurrAngle), (snapshot, value) => snapshot.CurrAngle = value),
                (nameof(HitSnapshot.CachedAngle), (snapshot, value) => snapshot.CachedAngle = value),
                (nameof(HitSnapshot.TargetExitAngle), (snapshot, value) => snapshot.TargetExitAngle = value),
                (nameof(HitSnapshot.OverloadCounter), (snapshot, value) => snapshot.OverloadCounter = (float)value),
            };

            foreach (var field in fields)
            foreach (double value in invalidValues)
            {
                Replay replay = Sample(1, 0, 33);
                field.SetValue(replay.HitSnapshots[0], value);
                byte[] bytes = ReplayEncoder.Encode(replay);
                try
                {
                    ReplayDecoder.Decode(bytes);
                    Console.WriteLine("    ✗ 非有限命中字段未被拒绝：" + field.Name);
                    return 1;
                }
                catch (InvalidDataException ex)
                {
                    if (!(ex.Message ?? "").Contains(field.Name, StringComparison.Ordinal))
                    {
                        Console.WriteLine("    ✗ 非有限命中字段被其他解码错误拒绝：" + ex.Message);
                        return 1;
                    }
                }

                var read = ReplayReadOperation.Start(bytes, "non-finite-hit-value.psprp").GetAwaiter().GetResult();
                if (read.Data != null || string.IsNullOrEmpty(read.Error)
                    || !read.Error.Contains(field.Name, StringComparison.Ordinal))
                {
                    Console.WriteLine("    ✗ 后台读取把非有限命中字段作为有效回放发布：" + field.Name);
                    return 1;
                }
            }

            Console.WriteLine("    ✓ 四个回放命中数值字段的 NaN 与正负无穷均被同步及后台解码路径拒绝");
            return 0;
        }

        /// <summary>
        /// v1 旧回放必须仍能解码（2026-10-24 全项目审计修出的回归）。
        ///
        /// <para><b>为什么单独一条。</b>快照段的最短记录长度是 ReadCount 的收敛依据：
        /// v2 记录 42 B（41 B 字段 + 末尾 HitTick 的 1 B 存在标志），v1 记录 41 B。
        /// 早先两版共用一个 42 B 常量，于是 <c>remaining / 42</c> 对任意 N 条都算出
        /// N-1，**每一份 v1 旧回放**（r149 及更早、含上游 Spectre 存量）都在 ReadCount
        /// 里被当成「count 超过流长度」拒绝，报成文件损坏。</para>
        ///
        /// <para>构造方式：用生产端编码一份不含 HitTick 的回放（每条正好 41+1 B），
        /// 再把快照段就地改写成 v1 版式（段版本改 1、每条去掉末尾那 1 B 标志），
        /// 前后两段的字节原样保留。解码成功、条数一致、且 HitTick 为 null 才算通过。</para>
        /// </summary>
        private static int DecodesV1HitSnapshots()
        {
            const string name = "⑹ v1 旧回放（无 HitTick）仍能解码";
            const int v1RecordBytes = 41;
            try
            {
                Replay src = Sample(3, 0, 7);
                foreach (var snap in src.HitSnapshots)
                    snap.HitTick = null;   // 只测 v1 版式：连 v2 的 tick 都不写
                byte[] payload = ReplayCompression.Decompress(ReplayEncoder.Encode(src));

                // 快照段魔数（小端写出即 "HitCtext"）
                byte[] hitMagic = { 0x48, 0x69, 0x74, 0x43, 0x74, 0x65, 0x78, 0x74 };
                int at = IndexOfBytes(payload, hitMagic);
                if (at < 0)
                {
                    Console.WriteLine("    ✗ " + name + "：找不到快照段，测试无效");
                    return 1;
                }
                int countPos = at + 8 + 4;
                int count = BitConverter.ToInt32(payload, countPos);
                if (count != src.HitSnapshots.Count)
                {
                    Console.WriteLine("    ✗ " + name + "：count 读出 " + count + "，与样本 "
                        + src.HitSnapshots.Count + " 不符，测试无效");
                    return 1;
                }
                int recordsPos = countPos + 4;
                int v2RecordBytes = v1RecordBytes + 1;   // 每条都有 1 B 的"有无 tick"标志
                int tailPos = recordsPos + count * v2RecordBytes;
                if (tailPos > payload.Length)
                {
                    Console.WriteLine("    ✗ " + name + "：段长越界，测试无效");
                    return 1;
                }

                var v1 = new List<byte>(payload.Length);
                for (int i = 0; i < at; i++) v1.Add(payload[i]);
                for (int i = 0; i < hitMagic.Length; i++) v1.Add(hitMagic[i]);
                v1.AddRange(BitConverter.GetBytes(1));       // 段版本 = 1
                v1.AddRange(BitConverter.GetBytes(count));
                for (int i = 0; i < count; i++)
                    for (int j = 0; j < v1RecordBytes; j++)
                        v1.Add(payload[recordsPos + i * v2RecordBytes + j]);  // 丢末尾标志
                // **不复制 tailPos 之后的内容。** v1 回放早于「指针轨迹」段，快照段之后
                // 就是 EOF；把新版那 16 B 尾部抄过来会白送 ReadCount 一条余量
                //（139/42 = 3 恰好放行），测出来的就不是真 v1 布局了。

                Replay back = ReplayDecoder.Decode(ReplayCompression.Compress(v1.ToArray()));
                if (back.HitSnapshots.Count != count)
                {
                    Console.WriteLine("    ✗ " + name + "：解出 " + back.HitSnapshots.Count
                        + " 条，期望 " + count);
                    return 1;
                }
                for (int i = 0; i < count; i++)
                {
                    if (back.HitSnapshots[i].HitTick.HasValue)
                    {
                        Console.WriteLine("    ✗ " + name + "：v1 记录不该有 HitTick（第 " + i + " 条）");
                        return 1;
                    }
                    if (back.HitSnapshots[i].CurrentFloorID != src.HitSnapshots[i].CurrentFloorID)
                    {
                        Console.WriteLine("    ✗ " + name + "：第 " + i + " 条 floorID 不一致");
                        return 1;
                    }
                }
                Console.WriteLine("    ✓ " + name);
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("    ✗ " + name + "：抛异常 " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        // 原先这里有一对裸 gzip 的辅助函数。压缩层改包装格式后它们就成了
        // 假断言的来源（见 RejectsGarbage 的注释），已删除——解压/压缩一律
        // 走生产端 ReplayCompression，测试才验得到真实布局。

        private static int IndexOfBytes(byte[] hay, byte[] needle)
        {
            for (int i = 0; i <= hay.Length - needle.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; j++)
                    if (hay[i + j] != needle[j]) { match = false; break; }
                if (match) return i;
            }
            return -1;
        }

        private static Replay Sample(int hits, int keys, int seedBias)
        {
            var r = new Replay
            {
                Metadata = new Replay.ReplayMetadata
                {
                    StartingFloorId = 0,
                    TotalFloorCount = 100,
                    SceneName = "scnGame",
                    SongName = "Sample<" + seedBias + ">",
                    ArtistName = "PortCheck",
                    JudgeMode = "Perfect",
                    HitMarginLimit = "Perfect",
                }
            };
            for (int i = 0; i < keys; i++)
                r.KeyEvents.Add(new KeyEvent
                {
                    KeyCode = (ushort)(65 + i),
                    IsPressed = i % 2 == 0,
                    SongPosition = 0.5 * (i + 1)
                });
            for (int i = 0; i < hits; i++)
                r.HitSnapshots.Add(new HitSnapshot
                {
                    CurrentFloorID = 7 + i,
                    CurrAngle = 31.0 + i,
                    OverloadCounter = 0.15f * (i + 1),
                    NoFailHit = i % 2 == 0,
                    IsAuto = i == 1,
                    NextFloorAuto = i != 1,
                    CachedAngle = 100.5 * (i + 1),
                    TargetExitAngle = -99.25 * (i + 1),
                    MidspinInfiniteMargin = i % 2 == 1,
                    RDC_auto = i == 2,
                    curFreeRoamSection = i == 2 ? 3 : 0,
                    HitTick = i == 1 ? 1234567L : null
                });
            return r;
        }

        internal static int ReplayReadRunsOffCallerThread()
        {
            string path = Path.Combine(Path.GetTempPath(), "SpectreReplay-worker-" + Guid.NewGuid().ToString("N") + ".sprp");
            try
            {
                byte[] plain = ReplayEncoder.Encode(Sample(2, 3, 17));
                byte[] encrypted = ReplayCrypto.Encrypt(plain);
                int callerThread = Thread.CurrentThread.ManagedThreadId;

                var memory = ReplayReadOperation.Start(encrypted, "worker.sprp").GetAwaiter().GetResult();
                File.WriteAllBytes(path, encrypted);
                var file = ReplayReadOperation.Start(path).GetAwaiter().GetResult();
                string fingerprint = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(plain));
                bool pass = memory.Error == null && memory.Data != null
                    && memory.Data.SourceFingerprint == fingerprint && file.Data?.SourceFingerprint == fingerprint
                    && memory.Data.KeyEvents.Count == 3 && memory.Data.HitSnapshots.Count == 2
                    && file.Error == null && file.Data != null
                    && file.Data.KeyEvents.Count == 3 && file.Data.HitSnapshots.Count == 2
                    && memory.WorkerThreadId != callerThread && file.WorkerThreadId != callerThread;
                memory.Data?.Reset();
                pass &= memory.Data?.SourceFingerprint == null;
                Console.WriteLine(pass
                    ? "    ✓ 回放内存/文件解码都在工作线程完成并保留数据"
                    : "    ✗ 回放解码工作线程失败：" + (memory.Error ?? file.Error ?? "caller thread or data mismatch"));
                return pass ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.WriteLine("    ✗ 回放工作线程解码异常：" + ex.Message);
                return 1;
            }
            finally
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }
    }
}
