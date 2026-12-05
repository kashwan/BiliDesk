using System;
using System.Buffers.Binary;
using System.IO;

namespace BiliDesk.Helpers;

/// <summary>MP4 章节读写共用的底层 IO: 定点读文件 / 大端整数。</summary>
internal static class Mp4Io
{
    public static byte[] ReadAt(string path, int offset, int count)
    {
        var buf = new byte[count];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 64 * 1024, FileOptions.RandomAccess);
        fs.Position = offset;
        var read = 0;
        while (read < count)
        {
            var n = fs.Read(buf, read, count - read);
            if (n <= 0) throw new EndOfStreamException();
            read += n;
        }
        return buf;
    }

    public static byte[] ReadAt(byte[] data, int offset, int count)
    {
        var buf = new byte[count];
        Buffer.BlockCopy(data, offset, buf, 0, count);
        return buf;
    }

    public static uint ReadU32(byte[] data, int offset)
        => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));

    public static ulong ReadU64(byte[] data, int offset)
        => BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(offset, 8));
}
