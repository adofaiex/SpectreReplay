using System;
using System.IO;

namespace SpectreReplay
{
    /// <summary>
    /// 崩溃安全写入：先写同目录临时文件，再用 <see cref="File.Replace(string,string,string)"/>
    /// 原子替换；旧目标先落到 <c>.rolling.bak</c>。
    ///
    /// **为什么不能直接 File.WriteAllText。** 目标文件在写入过程中被截断；进程崩溃、
    /// 断电或磁盘满时留下的是半个 JSON/半个回放，玩家看到的是「配置全丢了」或
    /// 「回放文件损坏」。临时文件 + 替换把「写坏目标」的窗口缩到替换那一步。
    ///
    /// **为什么保留滚动备份。** `.bak` 留给用户主动恢复前的保全副本，常规
    /// 写盘只能更新 `.rolling.bak`，否则关闭设置窗口就会抹掉恢复前的原配置。
    /// 若替换不可用而走「删旧 + 移动」的回退，回退前会先把旧目标复制成滚动备份，
    /// 这样移动中途失败时还能把旧内容找回来。
    /// </summary>
    internal static class AtomicFile
    {
        private static readonly object WriteLock = new object();

        internal static void WriteAllText(string path, string contents)
            => Write(path, tmp => File.WriteAllText(tmp, contents));

        internal static void WriteAllBytes(string path, byte[] data)
            => Write(path, tmp => File.WriteAllBytes(tmp, data));

        private static bool MatchesFile(string path, byte[] expected)
        {
            using var current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return MatchesStream(current, expected);
        }

        internal static bool MatchesStream(Stream current, byte[] expected)
        {
            if (current.Length != expected.Length) return false;
            byte[] buffer = new byte[65536];
            int offset = 0;
            while (offset < expected.Length)
            {
                int count = current.Read(buffer, 0, Math.Min(buffer.Length, expected.Length - offset));
                if (count == 0 || !buffer.AsSpan(0, count).SequenceEqual(expected.AsSpan(offset, count)))
                    return false;
                offset += count;
            }
            return true;
        }

        // 先移到本次操作独占的名字再核对。回滚期间另一个写入者若已占用原名，
        // File.Move 会保留双方文件，避免按旧路径删除刚被替换的内容。
        internal static bool DiscardIfUnchanged(string path, byte[] expected)
        {
            string held = path + ".rollback." + Guid.NewGuid().ToString("N");
            try { File.Move(path, held); }
            catch (FileNotFoundException) { return true; }
            try
            {
                if (!MatchesFile(held, expected)) return false;
                File.Delete(held);
                return true;
            }
            finally
            {
                if (File.Exists(held)) File.Move(held, path);
            }
        }

        // 备份轮换和回滚都失败，但已确认主文件仍是本次写入的版本。
        internal sealed class ReplacementRetainedException : IOException
        {
            internal ReplacementRetainedException(string originalPath, Exception cause)
                : base("Could not roll back replay edit. Original retained at " + originalPath, cause) { }
        }

        // 只在已载入的文件仍在原处时提交。重编码期间文件可能被同步软件替换。
        internal static bool TryReplaceUnchanged(string path, byte[] original, byte[] replacement)
        {
            string temporary = path + ".edit." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(temporary, replacement);
                lock (WriteLock)
                {
                    string backup = path + ".rolling.bak";
                    if (!File.Exists(path)) return false;
                    // 持有读句柄到提交，阻止原地改写。允许系统替换文件，故还要按路径复核。
                    string displaced = temporary + ".previous";
                    using (var current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    {
                        if (!MatchesStream(current, original)) return false;
                        if (new System.IO.FileInfo(path).IsReadOnly)
                            throw new UnauthorizedAccessException("Read-only replay: " + path);
                        if (!MatchesFile(path, original)) return false;
                        // 按路径替换允许最后一刻换入另一份回放。先单独保全实际换出的版本。
                        File.Replace(temporary, path, displaced);
                    }
                    bool committed = false;
                    try
                    {
                        if (!MatchesFile(displaced, original)) return false;
                        if (!MatchesFile(path, replacement)) return false;
                        if (File.Exists(backup)) File.Replace(displaced, backup, null);
                        else File.Move(displaced, backup);
                        committed = true;
                        return true;
                    }
                    finally
                    {
                        // 恢复也用一次替换，避免退出或占用让原路径消失。再次发生竞争时保全双方。
                        if (!committed && File.Exists(displaced))
                        {
                            bool replacementStillThere = false;
                            try
                            {
                                replacementStillThere = File.Exists(path) && MatchesFile(path, replacement);
                            }
                            catch (IOException) { }
                            catch (UnauthorizedAccessException) { }

                            if (replacementStillThere)
                            {
                                string reverted = temporary + ".reverted";
                                try
                                {
                                    File.Replace(displaced, path, reverted);
                                }
                                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                                {
                                    bool restored = false;
                                    if (!File.Exists(path) && File.Exists(displaced))
                                    {
                                        try { File.Move(displaced, path); }
                                        catch (IOException)
                                        {
                                            if (File.Exists(path)) throw;
                                            File.Copy(displaced, path, false);
                                            File.Delete(displaced);
                                        }
                                        restored = File.Exists(path) && !File.Exists(displaced);
                                    }
                                    if (!restored)
                                    {
                                        // 回滚前后都可能换入外部版本。仅在两份文件仍匹配时更新调用方的指纹。
                                        if (!File.Exists(displaced) || !File.Exists(path)
                                            || !MatchesFile(displaced, original) || !MatchesFile(path, replacement)) throw;
                                        throw new ReplacementRetainedException(displaced, ex);
                                    }
                                }
                                if (MatchesFile(reverted, replacement)) File.Delete(reverted);
                            }
                            else if (!File.Exists(path))
                            {
                                // 外部删除了替换件时，原件仍是唯一可恢复版本，先放回主路径。
                                try { File.Move(displaced, path); }
                                catch (IOException)
                                {
                                    if (File.Exists(path)) throw;
                                    File.Copy(displaced, path, false);
                                    File.Delete(displaced);
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        internal static bool WriteNewAllBytes(string path, byte[] data)
            => WriteNewCore(path, data, false, out _);

        // 在目标名可见前取得读句柄，交给调用者持有到整组文件核对完成。
        internal static bool WriteNewAllBytes(string path, byte[] data, out FileStream published)
            => WriteNewCore(path, data, true, out published);

        private static bool WriteNewCore(string path, byte[] data, bool protectPublication, out FileStream published)
        {
            published = null;
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("path is empty", nameof(path));
            string fullPath = Path.GetFullPath(path);
            string directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory)) throw new ArgumentException("path has no directory", nameof(path));

            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory,
                "." + Path.GetFileName(fullPath) + ".new." + Guid.NewGuid().ToString("N"));
            FileStream guard = null;
            try
            {
                File.WriteAllBytes(temporary, data);
                if (protectPublication)
                    guard = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                try
                {
                    File.Move(temporary, fullPath);
                    published = guard;
                    guard = null;
                    return true;
                }
                catch (IOException) when (File.Exists(fullPath))
                {
                    return false;
                }
            }
            finally
            {
                guard?.Dispose();
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch { }
            }
        }

        private static void Write(string path, Action<string> write)
        {
            lock (WriteLock)
            {
                WriteCore(path, write);
            }
        }

        private static void WriteCore(string path, Action<string> write)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("path is empty", nameof(path));

            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(dir))
            {
                write(path);
                return;
            }

            Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            string bak = path + ".rolling.bak";

            write(tmp);

            if (!File.Exists(path))
            {
                File.Move(tmp, path);
                return;
            }

            try
            {
                if (File.Exists(bak)) File.Delete(bak);
                File.Replace(tmp, path, bak);
            }
            catch
            {
                // File.Replace 在跨卷/只读目标/旧 Mono 上可能不可用。
                // 回退到「删旧 + 移动」；先把旧目标复制成滚动备份，
                // 这样移动中途失败时还能恢复。
                // 保全失败必须中止：此时原目标仍在，不能为了完成本次写入删掉它。
                File.Copy(path, bak, true);
                try
                {
                    File.Delete(path);
                    File.Move(tmp, path);
                }
                catch
                {
                    try { if (File.Exists(bak)) File.Copy(bak, path, true); } catch { }
                    throw;
                }
            }
            // 失败时保留 tmp：里面是这次完整的新内容，排查时可直接看；
            // 旧目标没有被截断，玩家数据仍然可用。
        }
    }
}
