using System;
using System.IO;

namespace SpectreReplay.Features.Replay;

/// <summary>在分配缓冲前验证同一个已打开文件，且拒绝读取期间增长的输入。</summary>
internal static class BoundedFile
{
    internal const int MaxReplayBytes = 128 * 1024 * 1024;
    internal const int MaxWaveBytes = 128 * 1024 * 1024;

    internal static byte[] Read(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Read(stream, maxBytes);
    }

    internal static byte[] Read(Stream stream, int maxBytes)
    {
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        long length = stream.Length - stream.Position;
        if (length < 0 || length > maxBytes)
            throw new InvalidDataException("Input exceeds byte limit " + maxBytes + ": " + length);
        var data = new byte[(int)length];
        int offset = 0;
        while (offset < data.Length)
        {
            int count = stream.Read(data, offset, data.Length - offset);
            if (count == 0) throw new EndOfStreamException("Input shrank during bounded read");
            offset += count;
        }
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("Input grew during bounded read");
        return data;
    }
}
